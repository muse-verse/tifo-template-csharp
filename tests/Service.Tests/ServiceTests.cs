// SPDX-License-Identifier: MIT-0
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Service;
using Xunit;

namespace Service.Tests;

public sealed partial class ServiceTests
{
    [Fact]
    public void ValidatesStartupSettingsWithoutExposingValues()
    {
        var defaults = ServiceConfig.Load(new Dictionary<string, string?>());
        Assert.Equal(8080, defaults.Port);
        Assert.Equal("info", defaults.LogLevel);
        Assert.Equal("json", defaults.LogFormat);

        var custom = ServiceConfig.Load(new Dictionary<string, string?>
        {
            ["PORT"] = "9000",
            ["HTTP_IDLE_TIMEOUT"] = "1500ms",
            ["LOG_LEVEL"] = "WARN",
            ["LOG_FORMAT"] = "TEXT",
        });
        Assert.Equal(9000, custom.Port);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), custom.IdleTimeout);
        Assert.Equal("warn", custom.LogLevel);
        Assert.Equal("text", custom.LogFormat);

        var portEx = Assert.Throws<ConfigException>(() =>
            ServiceConfig.Load(new Dictionary<string, string?> { ["PORT"] = "super-secret" }));
        Assert.StartsWith("PORT ", portEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", portEx.Message, StringComparison.Ordinal);

        var levelEx = Assert.Throws<ConfigException>(() =>
            ServiceConfig.Load(new Dictionary<string, string?> { ["LOG_LEVEL"] = "super-secret" }));
        Assert.StartsWith("LOG_LEVEL ", levelEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", levelEx.Message, StringComparison.Ordinal);

        var headerEx = Assert.Throws<ConfigException>(() =>
            ServiceConfig.Load(new Dictionary<string, string?> { ["HTTP_READ_HEADER_TIMEOUT"] = "20s" }));
        Assert.Contains("HTTP_READ_HEADER_TIMEOUT", headerEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServesProbesAndBoundsBodiesAndErrors()
    {
        var config = ServiceConfig.Load(new Dictionary<string, string?>
        {
            ["LOG_LEVEL"] = "error",
            ["HTTP_MAX_BODY_BYTES"] = "16",
        });

        using var logs = new StringWriter();
        await using var app = ServiceApp.Build(
            config,
            logOutput: logs,
            configureRoutes: static routes =>
            {
                routes.MapPost("/test-body", async (HttpContext context) =>
                {
                    var payload = await JsonSerializer.DeserializeAsync<NamePayload>(
                        context.Request.Body,
                        cancellationToken: context.RequestAborted).ConfigureAwait(false);
                    if (payload is null || string.IsNullOrWhiteSpace(payload.Name))
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await context.Response.WriteAsJsonAsync(new { error = "invalid request" }).ConfigureAwait(false);
                        return;
                    }

                    await context.Response.WriteAsJsonAsync(new { ok = true }).ConfigureAwait(false);
                });

                routes.MapGet("/test-error", static (HttpContext _) =>
                    Task.FromException(new InvalidOperationException("internal-secret-value")));
            },
            bindAddress: IPAddress.Loopback,
            portOverride: 0);

        var readiness = app.Services.GetRequiredService<ReadinessState>();
        Assert.False(readiness.IsReady);

        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            Assert.True(readiness.IsReady);
            using var client = CreateClient(app);

            using var live = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.Equal("ok\n", await live.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal("no-store", live.Headers.CacheControl?.ToString());
            Assert.Equal("text/plain; charset=utf-8", live.Content.Headers.ContentType?.ToString());
            Assert.Equal("nosniff", live.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.False(live.Headers.Contains("Server"));

            using var headReady = await client.SendAsync(
                new HttpRequestMessage(HttpMethod.Head, "/readyz"),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, headReady.StatusCode);
            Assert.Equal(string.Empty, await headReady.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            using var ready = await client.GetAsync("/readyz", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            Assert.Equal("ok\n", await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            using var missing = await client.GetAsync("/missing", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            using var methodNotAllowed = await client.PostAsync(
                "/healthz",
                new StringContent(string.Empty),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, methodNotAllowed.StatusCode);
            Assert.Contains("GET", methodNotAllowed.Content.Headers.Allow);
            Assert.Contains("HEAD", methodNotAllowed.Content.Headers.Allow);

            using var invalidBody = await client.PostAsync(
                "/test-body",
                new StringContent("{}", Encoding.UTF8, "application/json"),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidBody.StatusCode);

            using var oversized = await client.PostAsync(
                "/test-body",
                new StringContent("{\"name\":\"1234567890\"}", Encoding.UTF8, "application/json"),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);

            using var chunked = new HttpRequestMessage(HttpMethod.Post, "/test-body")
            {
                Content = new ChunkedStreamContent("{\"name\":\"", "0123456789", "\"}"),
            };
            using var chunkedResponse = await client.SendAsync(chunked, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunkedResponse.StatusCode);

            using var serverError = await client.GetAsync("/test-error", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.InternalServerError, serverError.StatusCode);
            var errorBody = await serverError.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("internal-secret-value", errorBody, StringComparison.Ordinal);
            Assert.Contains("server error", errorBody, StringComparison.Ordinal);
            Assert.Contains("InvalidOperationException", logs.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("internal-secret-value", logs.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CorrelatesConcurrentRequestsAndOmitsSensitiveData()
    {
        var config = ServiceConfig.Load(new Dictionary<string, string?>
        {
            ["SERVICE_NAME"] = "orders-api",
            ["SERVICE_VERSION"] = "1.2.3",
        });

        using var logs = new StringWriter();
        await using var app = ServiceApp.Build(
            config,
            logOutput: logs,
            bindAddress: IPAddress.Loopback,
            portOverride: 0);

        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var client = CreateClient(app);

            using var firstReq = new HttpRequestMessage(HttpMethod.Get, "/healthz?token=super-secret");
            firstReq.Headers.Add("X-Request-Id", "test-id");
            firstReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "super-secret");

            using var secondReq = new HttpRequestMessage(HttpMethod.Get, "/healthz");
            secondReq.Headers.Add("X-Request-Id", "invalid id");

            var responses = await Task.WhenAll(
                client.SendAsync(firstReq, TestContext.Current.CancellationToken),
                client.SendAsync(secondReq, TestContext.Current.CancellationToken));

            using var first = responses[0];
            using var second = responses[1];

            Assert.Equal("test-id", first.Headers.GetValues("X-Request-Id").Single());
            var generatedId = second.Headers.GetValues("X-Request-Id").Single();
            Assert.Matches(UuidRegex(), generatedId);

            var rawLogs = logs.ToString();
            Assert.DoesNotContain("super-secret", rawLogs, StringComparison.Ordinal);
            Assert.DoesNotContain("invalid id", rawLogs, StringComparison.Ordinal);

            var records = rawLogs
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static line => JsonDocument.Parse(line).RootElement)
                .ToList();

            var matched = Assert.Single(records, static item =>
                item.TryGetProperty("request_id", out var id)
                && string.Equals(id.GetString(), "test-id", StringComparison.Ordinal));
            Assert.Equal("/healthz", matched.GetProperty("route").GetString());
            Assert.Equal(200, matched.GetProperty("status").GetInt32());
            Assert.Equal("orders-api", matched.GetProperty("service_name").GetString());
            Assert.Equal("1.2.3", matched.GetProperty("service_version").GetString());
            Assert.True(matched.GetProperty("duration_ms").GetDouble() >= 0);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task WithdrawsReadinessAndLetsInFlightRequestFinishOnShutdown()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var config = ServiceConfig.Load(new Dictionary<string, string?>
        {
            ["LOG_LEVEL"] = "error",
            ["SHUTDOWN_TIMEOUT"] = "5s",
        });

        await using var app = ServiceApp.Build(
            config,
            logOutput: TextWriter.Null,
            configureRoutes: routes =>
            {
                routes.MapGet("/test-drain", async () =>
                {
                    started.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                    return "finished";
                });
            },
            bindAddress: IPAddress.Loopback,
            portOverride: 0);

        var readiness = app.Services.GetRequiredService<ReadinessState>();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = CreateClient(app);
        var inFlight = client.GetAsync("/test-drain", TestContext.Current.CancellationToken);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var stopTask = app.StopAsync(CancellationToken.None);
            Assert.False(readiness.IsReady);

            release.TrySetResult();
            using var response = await inFlight;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("finished", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            await stopTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task StopsWaitingWhenInFlightRequestExceedsShutdownDeadline()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var config = ServiceConfig.Load(new Dictionary<string, string?>
        {
            ["LOG_LEVEL"] = "error",
            ["SHUTDOWN_TIMEOUT"] = "150ms",
        });

        await using var app = ServiceApp.Build(
            config,
            logOutput: TextWriter.Null,
            configureRoutes: routes =>
            {
                routes.MapGet("/test-stuck", async () =>
                {
                    started.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                    return "finished";
                });
            },
            bindAddress: IPAddress.Loopback,
            portOverride: 0);

        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = CreateClient(app);
        var stuckRequest = client.GetAsync("/test-stuck", CancellationToken.None);

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            using var shutdownCts = new CancellationTokenSource(config.ShutdownTimeout);
            await app.StopAsync(shutdownCts.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(shutdownCts.IsCancellationRequested);
        }
        finally
        {
            release.TrySetResult();
            try
            {
                using var ignored = await stuckRequest;
            }
            catch (HttpRequestException)
            {
                // Expected when Kestrel aborts an in-flight connection after shutdown timeout.
            }
        }
    }

    [Fact]
    public async Task EmitsTextLogsWhenConfigured()
    {
        var config = ServiceConfig.Load(new Dictionary<string, string?>
        {
            ["LOG_FORMAT"] = "text",
        });

        using var logs = new StringWriter();
        await using var app = ServiceApp.Build(
            config,
            logOutput: logs,
            bindAddress: IPAddress.Loopback,
            portOverride: 0);

        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var client = CreateClient(app);
            using var response = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("request completed {", logs.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private static HttpClient CreateClient(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var baseAddress = addresses?.Addresses.First()
            ?? throw new InvalidOperationException("Server address is not available.");
        return new HttpClient { BaseAddress = new Uri(baseAddress) };
    }

    [GeneratedRegex(@"^[a-f0-9-]{36}$")]
    private static partial Regex UuidRegex();

    private sealed record NamePayload(string? Name);

    private sealed class ChunkedStreamContent(params string[] chunks) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var chunk in chunks)
            {
                var bytes = Encoding.UTF8.GetBytes(chunk);
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
