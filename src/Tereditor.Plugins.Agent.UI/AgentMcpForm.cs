using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>What the MCP server form describes: a name, how it runs ("stdio", "http" or "sse") and that form's fields.</summary>
public sealed record AgentMcpDraft(string Name, string Transport)
{
    public string Command { get; init; } = "";
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public string Url { get; init; } = "";
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// The fields that describe one MCP server, shared by the agents that let the user add one (Claude Code, ACP): the name, How it runs
/// (Command, HTTP, SSE), the command and its arguments one per line, or the URL and headers as <c>Name: value</c> lines, and the environment as
/// <c>KEY=value</c> lines. The owner puts <see cref="Fields"/> in its dialog and adds its own where and what-next text. Control names come
/// from a prefix: <c>{prefix}Name</c>, <c>{prefix}Transport_{stdio|http|sse}</c>, <c>{prefix}Command</c>, <c>{prefix}Args</c>, <c>{prefix}Url</c>,
/// <c>{prefix}Headers</c> and <c>{prefix}Env</c>.
/// </summary>
public sealed class AgentMcpForm
{
    private readonly TextBox name, command, args, url, headers, env;
    private readonly StackPanel stdioFields, remoteFields, envField, transports;
    private readonly bool envWithRemote;
    private string transport;

    /// <param name="prefix">The control names' prefix.</param>
    /// <param name="initial">The server being edited, or null for a new one.</param>
    /// <param name="envWithRemote">True shows the environment for HTTP and SSE too (Claude Code keeps it); false shows it for a command only.</param>
    public AgentMcpForm(string prefix, AgentMcpDraft? initial = null, bool envWithRemote = true)
    {
        this.envWithRemote = envWithRemote;
        transport = initial?.Transport ?? "stdio";
        name = Input(prefix + "Name", "git", initial?.Name);
        command = Input(prefix + "Command", "uvx", initial?.Command);
        args = Input(prefix + "Args", "mcp-server-git\n--repository\n.", initial is null ? null : string.Join('\n', initial.Args), multiline: true);
        url = Input(prefix + "Url", "https://example.com/mcp", initial?.Url);
        headers = Input(prefix + "Headers", "Authorization: Bearer …", initial is null ? null : string.Join('\n', initial.Headers.Select(pair => pair.Key + ": " + pair.Value)), multiline: true);
        env = Input(prefix + "Env", "GIT_AUTHOR_NAME=you", initial is null ? null : string.Join('\n', initial.Env.Select(pair => pair.Key + "=" + pair.Value)), multiline: true);
        stdioFields = new StackPanel { Spacing = 12 };
        stdioFields.Children.Add(Field("Command", command));
        stdioFields.Children.Add(Field("Arguments", args, "One per line."));
        remoteFields = new StackPanel { Spacing = 12 };
        remoteFields.Children.Add(Field("URL", url));
        remoteFields.Children.Add(Field("Headers", headers, "One per line, as Name: value."));
        envField = Field("Environment", env, "One per line, as KEY=value.");
        transports = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8 };
        foreach (var (value, label) in new[] { ("stdio", "Command"), ("http", "HTTP"), ("sse", "SSE") })
        {
            var segment = Ui.Segment(prefix + "Transport_" + value, label);
            segment.Tag = value;
            segment.Click += (_, _) => { transport = value; Show(); Changed?.Invoke(); };
            transports.Children.Add(segment);
        }
        foreach (var box in new[] { name, command, url, headers, env }) box.TextChanged += (_, _) => Changed?.Invoke();
        Fields = [Field("Name", name), Field("How it runs", transports), stdioFields, remoteFields, envField];
        Show();
    }

    /// <summary>The fields, in order, for the owner's dialog.</summary>
    public IReadOnlyList<Control> Fields { get; }

    /// <summary>Raised when a field or How it runs changes, so the owner can check again.</summary>
    public event Action? Changed;

    /// <summary>"stdio", "http" or "sse".</summary>
    public string Transport => transport;

    /// <summary>The first thing that keeps the server from being added, or null.</summary>
    public string? Problem()
    {
        var server = name.Text?.Trim() ?? "";
        if (server.Length == 0) return "A name is needed.";
        if (server.Any(char.IsWhiteSpace)) return "A server name cannot contain spaces.";
        if (transport == "stdio" && string.IsNullOrWhiteSpace(command.Text)) return "A command is needed.";
        if (transport != "stdio" && string.IsNullOrWhiteSpace(url.Text)) return "A URL is needed.";
        if (transport != "stdio" && BadLine(headers.Text, ":") is { } header) return $"Header line {header} is not Name: value.";
        if ((transport == "stdio" || envWithRemote) && BadLine(env.Text, "=") is { } variable) return $"Environment line {variable} is not KEY=value.";
        return null;
    }

    /// <summary>The server as typed; only the fields of the chosen form are filled.</summary>
    public AgentMcpDraft Draft()
    {
        var draft = new AgentMcpDraft(name.Text?.Trim() ?? "", transport);
        draft = transport == "stdio"
            ? draft with { Command = command.Text?.Trim() ?? "", Args = Lines(args.Text) }
            : draft with { Url = url.Text?.Trim() ?? "", Headers = Pairs(headers.Text, ":") };
        return transport == "stdio" || envWithRemote ? draft with { Env = Pairs(env.Text, "=") } : draft;
    }

    /// <summary>The non-blank lines of a field, trimmed.</summary>
    public static IReadOnlyList<string> Lines(string? text) =>
        [.. (text ?? "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];

    /// <summary>KEY=value or Name: value lines as pairs; a later line wins and a line without the separator is skipped (see <see cref="Problem"/>).</summary>
    public static Dictionary<string, string> Pairs(string? text, string separator)
    {
        var pairs = new Dictionary<string, string>();
        foreach (var line in Lines(text))
        {
            var at = line.IndexOf(separator, StringComparison.Ordinal);
            if (at <= 0) continue;
            pairs[line[..at].Trim()] = line[(at + separator.Length)..].Trim();
        }
        return pairs;
    }

    private static int? BadLine(string? text, string separator)
    {
        var lines = Lines(text);
        for (var index = 0; index < lines.Count; index++)
            if (lines[index].IndexOf(separator, StringComparison.Ordinal) <= 0) return index + 1;
        return null;
    }

    private void Show()
    {
        stdioFields.IsVisible = transport == "stdio";
        remoteFields.IsVisible = !stdioFields.IsVisible;
        envField.IsVisible = transport == "stdio" || envWithRemote;
        foreach (var segment in transports.Children.OfType<Avalonia.Controls.Primitives.ToggleButton>()) segment.IsChecked = (string?)segment.Tag == transport;
    }

    private static StackPanel Field(string label, Control input, string? hint = null)
    {
        var field = new StackPanel { Spacing = 4 };
        field.Children.Add(Ui.Text(label, Ui.Muted, 12));
        field.Children.Add(input);
        if (input is TextBox box) AutomationProperties.SetName(box, label);
        if (hint is not null)
        {
            var line = Ui.Text(hint, Ui.Hint, 12);
            line.TextWrapping = TextWrapping.Wrap;
            line.TextTrimming = TextTrimming.None;
            field.Children.Add(line);
        }
        return field;
    }

    private static TextBox Input(string name, string placeholder, string? text, bool multiline = false) => new()
    {
        Name = name,
        Text = text,
        PlaceholderText = placeholder,
        FontFamily = Ui.CodeFont,
        AcceptsReturn = multiline,
        TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
        MinHeight = multiline ? 64 : 0
    };
}