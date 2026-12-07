// SPDX-License-Identifier: MIT-0
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Service;

public sealed class ServiceLogger
{
    private readonly Lock _gate = new();
    private readonly TextWriter _output;
    private readonly string _serviceName;
    private readonly string _serviceVersion;
    private readonly string _format;
    private readonly int _minRank;

    public ServiceLogger(ServiceConfig config, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _output = output ?? Console.Out;
        _serviceName = config.Name;
        _serviceVersion = config.Version;
        _format = config.LogFormat;
        _minRank = LevelRank(config.LogLevel);
    }

    public void LogRequestCompleted(string requestId, string route, int status, double durationMs)
    {
        if (LevelRank("info") < _minRank)
        {
            return;
        }

        WriteRecord("info", "request completed", writer =>
        {
            writer.WriteString("request_id", requestId);
            writer.WriteString("route", route);
            writer.WriteNumber("status", status);
            writer.WriteNumber("duration_ms", Math.Round(durationMs, 3));
        });
    }

    public void LogRequestFailed(string requestId, string errorType)
    {
        if (LevelRank("error") < _minRank)
        {
            return;
        }

        WriteRecord("error", "request failed", writer =>
        {
            writer.WriteString("request_id", requestId);
            writer.WriteString("error_type", errorType);
        });
    }

    public void LogEvent(string level, string message)
    {
        if (LevelRank(level) < _minRank)
        {
            return;
        }

        WriteRecord(level, message, static _ => { });
    }

    private void WriteRecord(string level, string message, Action<Utf8JsonWriter> writeFields)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("time", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            writer.WriteString("level", level);
            writer.WriteString("service_name", _serviceName);
            writer.WriteString("service_version", _serviceVersion);
            if (!string.Equals(_format, "text", StringComparison.Ordinal))
            {
                writer.WriteString("msg", message);
            }

            writeFields(writer);
            writer.WriteEndObject();
        }

        var json = Encoding.UTF8.GetString(buffer.ToArray());
        var line = string.Equals(_format, "text", StringComparison.Ordinal)
            ? $"{message} {json}"
            : json;

        lock (_gate)
        {
            _output.WriteLine(line);
            _output.Flush();
        }
    }

    private static int LevelRank(string level)
    {
        return level switch
        {
            "debug" => 0,
            "info" => 1,
            "warn" => 2,
            "error" => 3,
            _ => 1,
        };
    }
}
