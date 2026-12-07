// SPDX-License-Identifier: MIT-0
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;

namespace Service;

public sealed class ReadinessState
{
    private int _accepting;
    private int _draining;

    public bool IsReady => Volatile.Read(ref _accepting) == 1 && Volatile.Read(ref _draining) == 0;

    public bool IsDraining => Volatile.Read(ref _draining) == 1;

    public void MarkReady()
    {
        if (Volatile.Read(ref _draining) == 0)
        {
            Volatile.Write(ref _accepting, 1);
        }
    }

    public void BeginDrain()
    {
        Volatile.Write(ref _draining, 1);
        Volatile.Write(ref _accepting, 0);
    }
}

public static partial class ServiceApp
{
    private const string RequestIdKey = "tifo.request_id";

    public static WebApplication Build(
        ServiceConfig config,
        TextWriter? logOutput = null,
        Action<WebApplication>? configureRoutes = null,
        IPAddress? bindAddress = null,
        int? portOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        builder.Services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = config.ShutdownTimeout;
        });

        var address = bindAddress ?? IPAddress.Any;
        var port = portOverride ?? config.Port;

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.RequestHeadersTimeout = config.HeaderTimeout;
            kestrel.Limits.KeepAliveTimeout = config.IdleTimeout;
            kestrel.Limits.MaxRequestHeadersTotalSize = config.MaxHeaderBytes;
            kestrel.Limits.MaxRequestBodySize = config.MaxBodyBytes;
            kestrel.Listen(address, port);
        });

        var logger = new ServiceLogger(config, logOutput);
        var readiness = new ReadinessState();
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(logger);
        builder.Services.AddSingleton(readiness);

        var app = builder.Build();

        app.Lifetime.ApplicationStarted.Register(readiness.MarkReady);
        app.Lifetime.ApplicationStopping.Register(readiness.BeginDrain);

        app.Use(async (context, next) =>
        {
            var stopwatch = Stopwatch.StartNew();
            var requestId = ResolveRequestId(context.Request.Headers["X-Request-Id"].ToString());
            context.Items[RequestIdKey] = requestId;
            context.TraceIdentifier = requestId;
            context.Response.Headers["X-Request-Id"] = requestId;
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";

            if (readiness.IsDraining && !IsProbePath(context.Request.Path))
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "server is shutting down").ConfigureAwait(false);
                LogCompletion(context, logger, requestId, stopwatch.Elapsed.TotalMilliseconds);
                return;
            }

            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadlineCts.CancelAfter(config.WriteTimeout);
            var originalAborted = context.RequestAborted;
            context.RequestAborted = deadlineCts.Token;

            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                context.RequestAborted = originalAborted;
                LogCompletion(context, logger, requestId, stopwatch.Elapsed.TotalMilliseconds);
            }
        });

        app.UseExceptionHandler(exceptionApp =>
        {
            exceptionApp.Run(async context =>
            {
                var feature = context.Features.Get<IExceptionHandlerFeature>();
                var error = feature?.Error;
                var requestId = context.Items[RequestIdKey] as string ?? context.TraceIdentifier;

                int status;
                string message;
                if (error is BadHttpRequestException badRequest)
                {
                    status = badRequest.StatusCode is >= 400 and < 600
                        ? badRequest.StatusCode
                        : StatusCodes.Status400BadRequest;
                    message = status == StatusCodes.Status413PayloadTooLarge
                        ? "request body too large"
                        : "invalid request";
                }
                else if (error is JsonException)
                {
                    status = StatusCodes.Status400BadRequest;
                    message = "invalid request";
                }
                else
                {
                    status = StatusCodes.Status500InternalServerError;
                    message = "server error";
                }

                if (status >= StatusCodes.Status500InternalServerError)
                {
                    logger.LogRequestFailed(requestId, error?.GetType().Name ?? "Exception");
                }

                if (!context.Response.HasStarted)
                {
                    context.Response.Headers["X-Request-Id"] = requestId;
                    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    await WriteJsonErrorAsync(context, status, message).ConfigureAwait(false);
                }
            });
        });

        app.MapMethods("/healthz", ["GET", "HEAD"], static async (HttpContext context) =>
        {
            await WriteProbeAsync(context, StatusCodes.Status200OK, "ok\n").ConfigureAwait(false);
        });

        app.MapMethods("/readyz", ["GET", "HEAD"], async (HttpContext context, ReadinessState state) =>
        {
            if (state.IsReady)
            {
                await WriteProbeAsync(context, StatusCodes.Status200OK, "ok\n").ConfigureAwait(false);
                return;
            }

            await WriteProbeAsync(context, StatusCodes.Status503ServiceUnavailable, "not ready\n").ConfigureAwait(false);
        });

        configureRoutes?.Invoke(app);

        app.Use(async (context, next) =>
        {
            await next(context).ConfigureAwait(false);
            if (!context.Response.HasStarted && context.Response.StatusCode == StatusCodes.Status405MethodNotAllowed)
            {
                if (IsProbePath(context.Request.Path))
                {
                    context.Response.Headers.Allow = "GET, HEAD";
                }

                await WriteJsonErrorAsync(context, StatusCodes.Status405MethodNotAllowed, "method not allowed").ConfigureAwait(false);
            }
            else if (!context.Response.HasStarted && context.Response.StatusCode == StatusCodes.Status404NotFound)
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "not found").ConfigureAwait(false);
            }
        });

        return app;
    }

    private static bool IsProbePath(PathString path)
    {
        return path.Equals("/healthz", StringComparison.Ordinal)
            || path.Equals("/readyz", StringComparison.Ordinal);
    }

    private static string ResolveRequestId(string candidate)
    {
        return !string.IsNullOrEmpty(candidate) && RequestIdRegex().IsMatch(candidate)
            ? candidate
            : Guid.NewGuid().ToString("D");
    }

    private static async Task WriteProbeAsync(HttpContext context, int statusCode, string body)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private static async Task WriteJsonErrorAsync(HttpContext context, int statusCode, string error)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = JsonSerializer.Serialize(new ErrorResponse(error));
        await context.Response.WriteAsync(payload).ConfigureAwait(false);
    }

    private static void LogCompletion(HttpContext context, ServiceLogger logger, string requestId, double durationMs)
    {
        var endpoint = context.GetEndpoint() as RouteEndpoint;
        var route = endpoint?.RoutePattern.RawText ?? "unmatched";
        logger.LogRequestCompleted(requestId, route, context.Response.StatusCode, durationMs);
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,128}$")]
    private static partial Regex RequestIdRegex();

    private sealed record ErrorResponse([property: JsonPropertyName("error")] string Error);
}
