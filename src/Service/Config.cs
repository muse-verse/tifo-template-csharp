// SPDX-License-Identifier: MIT-0
using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Service;

public sealed class ConfigException : Exception
{
    public ConfigException()
    {
    }

    public ConfigException(string message)
        : base(message)
    {
    }

    public ConfigException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed partial record ServiceConfig(
    int Port,
    string LogLevel,
    string LogFormat,
    string Name,
    string Version,
    TimeSpan ShutdownTimeout,
    TimeSpan HeaderTimeout,
    TimeSpan ReadTimeout,
    TimeSpan WriteTimeout,
    TimeSpan IdleTimeout,
    int MaxHeaderBytes,
    long MaxBodyBytes)
{
    private static readonly string[] AllowedLevels = ["debug", "info", "warn", "error"];
    private static readonly string[] AllowedFormats = ["json", "text"];

    public static ServiceConfig LoadFromEnvironment()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
            {
                env[key] = entry.Value as string;
            }
        }

        return Load(env);
    }

    public static ServiceConfig Load(IReadOnlyDictionary<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(env);

        var headerTimeout = ParseDuration(env, "HTTP_READ_HEADER_TIMEOUT", TimeSpan.FromSeconds(5));
        var readTimeout = ParseDuration(env, "HTTP_READ_TIMEOUT", TimeSpan.FromSeconds(15));
        if (headerTimeout > readTimeout)
        {
            throw new ConfigException("HTTP_READ_HEADER_TIMEOUT must not exceed HTTP_READ_TIMEOUT");
        }

        return new ServiceConfig(
            Port: ParseInt(env, "PORT", 8080, 65_535),
            LogLevel: ParseChoice(env, "LOG_LEVEL", "info", AllowedLevels),
            LogFormat: ParseChoice(env, "LOG_FORMAT", "json", AllowedFormats),
            Name: NonEmptyOrDefault(env, "SERVICE_NAME", "service"),
            Version: NonEmptyOrDefault(env, "SERVICE_VERSION", "0.0.0-dev"),
            ShutdownTimeout: ParseDuration(env, "SHUTDOWN_TIMEOUT", TimeSpan.FromSeconds(10)),
            HeaderTimeout: headerTimeout,
            ReadTimeout: readTimeout,
            WriteTimeout: ParseDuration(env, "HTTP_WRITE_TIMEOUT", TimeSpan.FromSeconds(30)),
            IdleTimeout: ParseDuration(env, "HTTP_IDLE_TIMEOUT", TimeSpan.FromSeconds(60)),
            MaxHeaderBytes: ParseInt(env, "HTTP_MAX_HEADER_BYTES", 16_384, 1_048_576),
            MaxBodyBytes: ParseLong(env, "HTTP_MAX_BODY_BYTES", 1_048_576, 2_147_483_647));
    }

    private static string NonEmptyOrDefault(
        IReadOnlyDictionary<string, string?> env,
        string name,
        string fallback)
    {
        return env.TryGetValue(name, out var raw) && !string.IsNullOrEmpty(raw)
            ? raw
            : fallback;
    }

    private static int ParseInt(
        IReadOnlyDictionary<string, string?> env,
        string name,
        int fallback,
        int max)
    {
        var value = ParseLong(env, name, fallback, max);
        return (int)value;
    }

    private static long ParseLong(
        IReadOnlyDictionary<string, string?> env,
        string name,
        long fallback,
        long max)
    {
        if (!env.TryGetValue(name, out var raw) || string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        if (!DigitsRegex().IsMatch(raw)
            || !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < 1
            || value > max)
        {
            throw new ConfigException($"{name} must be an integer from 1 to {max.ToString(CultureInfo.InvariantCulture)}");
        }

        return value;
    }

    private static TimeSpan ParseDuration(
        IReadOnlyDictionary<string, string?> env,
        string name,
        TimeSpan fallback)
    {
        if (!env.TryGetValue(name, out var raw) || string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        var match = DurationRegex().Match(raw);
        if (!match.Success
            || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            || amount < 1)
        {
            throw new ConfigException($"{name} must be a positive duration, such as 10s");
        }

        long multiplier = match.Groups[2].Value switch
        {
            "m" => 60_000,
            "s" => 1_000,
            _ => 1,
        };

        if (amount > 2_147_483_647L / multiplier)
        {
            throw new ConfigException($"{name} must be a positive duration, such as 10s");
        }

        return TimeSpan.FromMilliseconds(amount * multiplier);
    }

    private static string ParseChoice(
        IReadOnlyDictionary<string, string?> env,
        string name,
        string fallback,
        string[] options)
    {
        if (!env.TryGetValue(name, out var raw) || string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        foreach (var option in options)
        {
            if (string.Equals(raw, option, StringComparison.OrdinalIgnoreCase))
            {
                return option;
            }
        }

        throw new ConfigException($"{name} must be one of: {string.Join(", ", options)}");
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"^(\d+)(ms|s|m)$")]
    private static partial Regex DurationRegex();
}
