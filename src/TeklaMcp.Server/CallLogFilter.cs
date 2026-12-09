using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TeklaMcp.Server;

/// <summary>
/// Opt-in audit log of tool calls as JSON Lines: TEKLA_MCP_CALL_LOG=1 writes to
/// %LOCALAPPDATA%\TeklaMcp\logs\calls.jsonl, any other value is taken as the file path.
/// One line per call: time (UTC), tool, duration, error flag, arguments (truncated). Never throws.
/// </summary>
internal static class CallLogFilter
{
    public const string Variable = "TEKLA_MCP_CALL_LOG";
    private const int MaxArgumentChars = 4000;
    private static readonly object Gate = new object();

    public static string? ResolvePath()
    {
        var raw = Environment.GetEnvironmentVariable(Variable)?.Trim();
        if (string.IsNullOrEmpty(raw) || raw == "0" || raw!.Equals("false", StringComparison.OrdinalIgnoreCase)) return null;
        if (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeklaMcp", "logs", "calls.jsonl");
        return raw;
    }

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Create(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next, string path) =>
        async (context, cancellationToken) =>
        {
            var watch = Stopwatch.StartNew();
            CallToolResult? result = null;
            string? failure = null;
            try
            {
                result = await next(context, cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name + ": " + ex.Message;
                throw;
            }
            finally
            {
                Append(path, context.Params?.Name, context.Params?.Arguments, watch.ElapsedMilliseconds,
                    failure is not null || result?.IsError == true, failure);
            }
        };

    private static void Append(string path, string? tool, object? arguments, long ms, bool isError, string? failure)
    {
        try
        {
            string args;
            try { args = arguments is null ? "{}" : JsonSerializer.Serialize(arguments); }
            catch { args = "\"(unserializable)\""; }
            var truncated = args.Length > MaxArgumentChars;
            var sb = new StringBuilder(256);
            sb.Append("{\"ts\":").Append(JsonSerializer.Serialize(DateTime.UtcNow.ToString("o")));
            sb.Append(",\"tool\":").Append(JsonSerializer.Serialize(tool ?? ""));
            sb.Append(",\"ms\":").Append(ms);
            sb.Append(",\"error\":").Append(isError ? "true" : "false");
            if (failure is not null) sb.Append(",\"failure\":").Append(JsonSerializer.Serialize(failure));
            if (truncated) sb.Append(",\"args\":").Append(JsonSerializer.Serialize(args.Substring(0, MaxArgumentChars)))
                             .Append(",\"argsTruncated\":true");
            else sb.Append(",\"args\":").Append(args);
            sb.Append('}');
            lock (Gate)
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(path, sb.ToString() + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[call-log] " + ex.Message); // stderr: stdout is the protocol
        }
    }
}
