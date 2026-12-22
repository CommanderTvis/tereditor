using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Tereditor.Plugins.Chat;

namespace Tereditor.Plugins.Acp.Host;

/// <summary>The steps of an ACP chat that can fail, as the details name them.</summary>
internal static class AcpStep
{
    public const string Starting = "starting", Initialize = "initialize", New = "session/new", Load = "session/load", Resume = "session/resume", Prompt = "session/prompt", Running = "running";
}

/// <summary>
/// What is known about a failed ACP step, for every agent: a short line for the banner and the chat, and the details behind it (the step,
/// the JSON-RPC code and message, the error's <c>data</c>, the exit code and the last lines of the agent's error output). Everything passes
/// through <see cref="ChatSecrets"/> with the values tereditor handed the agent, so neither part shows a credential.
/// </summary>
internal sealed record AcpFailure(string Step, string Line, string Detail)
{
    private const int MaxLine = 300, MaxData = 4000, MaxStderrLine = 500;

    /// <summary>The keys under which agents put the reason inside <c>data</c>, in the order they are tried.</summary>
    private static readonly string[] ReasonKeys = ["details", "detail", "message", "reason", "error", "description"];

    public static AcpFailure Describe(string step, Exception error, string? agent, int? exitCode, string stderr, IEnumerable<string> secrets)
    {
        var known = secrets.Where(value => value.Length > 0).ToArray();
        string Mask(string text) => ChatSecrets.Mask(text, known);
        var stderrLines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Mask(line.Length > MaxStderrLine ? line[..MaxStderrLine] + "…" : line)).ToArray();
        var acp = error as AcpException;
        var data = acp?.ErrorData?.DeepClone();
        ChatSecrets.Redact(data, Mask);
        if (data is JsonValue plain && plain.TryGetValue<string>(out var said)) data = Mask(said);
        var reason = Reason(error, data, exitCode, stderrLines, Mask);
        var line = OneLine(What(step) + ": " + reason);

        var detail = new StringBuilder();
        detail.Append("Step: ").Append(step).Append('\n');
        if (agent is { Length: > 0 }) detail.Append("Agent: ").Append(agent).Append('\n');
        detail.Append("Error: ").Append(Mask(error.Message)).Append('\n');
        if (acp is not null) detail.Append("Code: ").Append(acp.Code).Append(CodeName(acp.Code) is { } name ? " (" + name + ")" : "").Append('\n');
        else if (error is not AcpClosedException) detail.Append("Kind: ").Append(error.GetType().Name).Append('\n');
        if (data is not null)
        {
            var text = data is JsonValue value && value.TryGetValue<string>(out var s) ? s : data.ToJsonString(Pretty);
            detail.Append("Data:\n").Append(text.Length > MaxData ? text[..MaxData] + "\n… (" + (text.Length - MaxData) + " more characters)" : text).Append('\n');
        }
        if (exitCode is { } code) detail.Append("Exit code: ").Append(code).Append('\n');
        if (stderrLines.Length > 0) detail.Append("Agent error output (last lines):\n").AppendJoin('\n', stderrLines).Append('\n');
        return new AcpFailure(step, line, detail.ToString().TrimEnd('\n'));
    }

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>JSON as the agent wrote it, for searching its words: quotes and other signs are not escaped as code points.</summary>
    internal static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>What was being done, as the start of the line.</summary>
    private static string What(string step) => step switch
    {
        AcpStep.Starting => "Couldn't start the agent",
        AcpStep.Initialize => "The agent failed to initialize",
        AcpStep.New => "The agent couldn't start a conversation",
        AcpStep.Load or AcpStep.Resume => "The agent couldn't open the earlier conversation",
        AcpStep.Prompt => "The turn failed",
        AcpStep.Running => "The agent exited",
        _ => "The agent failed at " + step
    };

    private static string Reason(Exception error, JsonNode? data, int? exitCode, string[] stderr, Func<string, string> mask)
    {
        if (error is AcpClosedException)
            return (exitCode is { } code ? "exit code " + code : "it closed the connection") + (stderr.Length > 0 ? ". " + stderr[^1] : ".");
        if (error is System.ComponentModel.Win32Exception native)
            return native.NativeErrorCode == 2 ? "the agent program was not found." : "the agent program could not run. " + mask(native.Message);
        var message = mask(error.Message).Trim();
        if (DataReason(data) is { Length: > 0 } inner && !message.Contains(inner, StringComparison.Ordinal))
            return (message.Length > 0 ? message.TrimEnd('.') + ": " : "") + inner;
        return message.Length > 0 ? message : "no reason given.";
    }

    /// <summary>The first readable line in <c>data</c>: the string itself, or the first string under a reason key (one level deep).</summary>
    private static string? DataReason(JsonNode? data)
    {
        if (data is JsonValue value && value.TryGetValue<string>(out var text)) return FirstLine(text);
        if (data is not JsonObject obj) return null;
        foreach (var key in ReasonKeys)
        {
            if (obj[key] is JsonValue found && found.TryGetValue<string>(out var reason) && FirstLine(reason) is { Length: > 0 } first) return first;
            if (obj[key] is JsonObject nested && DataReason(nested) is { Length: > 0 } deeper) return deeper;
        }
        return null;
    }

    // A Python traceback's last line is its reason; any other text leads with it.
    private static string? FirstLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return null;
        return lines[0].StartsWith("Traceback", StringComparison.Ordinal) ? lines[^1] : lines[0];
    }

    private static string OneLine(string text)
    {
        var flat = string.Join(' ', text.Split((char[])['\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flat.Length > MaxLine ? flat[..MaxLine] + "…" : flat;
    }

    private static string? CodeName(int code) => code switch
    {
        -32700 => "parse error",
        -32600 => "invalid request",
        AcpException.MethodNotFound => "method not found",
        AcpException.InvalidParams => "invalid params",
        AcpException.Internal => "internal error",
        AcpException.AuthRequired => "authentication required",
        _ => null
    };
}