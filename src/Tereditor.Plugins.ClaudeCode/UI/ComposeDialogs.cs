using System.Text.RegularExpressions;

using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>An edit composed by a dialog, with the title its review dialog wears.</summary>
internal sealed record PendingEdit(ClaudeEdit Edit, string Title, string? Note = null)
{
    /// <summary>The one scope the edit may go to, chosen already: removing a denial changes the file that holds it.</summary>
    public ClaudeWritableScope? Scope { get; init; }
}

/// <summary>
/// The dialogs that describe a capability before anything is asked about where it goes: an MCP server, a skill, a hook
/// and a plugin. Each validates as it is typed and hands back the edit for the review dialog.
/// </summary>
internal static partial class ComposeDialogs
{
    private static async Task<PendingEdit?> ShowAsync(Window owner, string name, string title, double width, IEnumerable<Control> fields, string? note,
        Func<string?> problem, Func<PendingEdit> compose, Action<Action> watch)
    {
        var window = DialogWindow.Create(title, width);
        window.Tag = name + "Dialog";
        var panel = window.FindControl<StackPanel>("DialogFields")!;
        foreach (var field in fields) panel.Children.Add(field);
        if (note is not null) panel.Children.Add(ClaudeParts.Wrapped(note));
        var problemText = ClaudeParts.Wrapped("", Ui.Warning);
        problemText.Name = name + "Problem";
        panel.Children.Add(problemText);
        var actions = window.FindControl<StackPanel>("DialogActions")!;
        PendingEdit? result = null;
        actions.Children.Add(Ui.Button("Cancel", () => window.Close()));
        var submit = ClaudeParts.Primary(Ui.Button("Review the change", () => { }));
        submit.Name = name + "Continue";
        submit.Click += (_, _) =>
        {
            if (problem() is not null) return;
            result = compose();
            window.Close();
        };
        actions.Children.Add(submit);
        void Validate()
        {
            var reason = problem();
            problemText.Text = reason ?? "";
            problemText.IsVisible = reason is not null;
            submit.IsEnabled = reason is null;
        }
        watch(Validate);
        Validate();
        window.Opened += (_, _) => panel.Children.OfType<StackPanel>().SelectMany(field => field.Children.OfType<TextBox>()).FirstOrDefault()?.Focus();
        await window.ShowDialog(owner);
        return result;
    }

    private static StackPanel Segments(string prefix, IReadOnlyList<(string Value, string Label)> options, Func<string> current, Action<string> choose)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void Render()
        {
            row.Children.Clear();
            foreach (var (value, label) in options)
            {
                var segment = Ui.Segment(prefix + value, label);
                segment.IsChecked = current() == value;
                segment.Click += (_, _) => { choose(value); Render(); };
                row.Children.Add(segment);
            }
        }
        Render();
        return row;
    }

    public static Task<PendingEdit?> McpServerAsync(Window owner)
    {
        // The fields are the shared form's (Agent.UI), which ACP's Capabilities tab uses too.
        var form = new AgentMcpForm("ClaudeMcp");
        PendingEdit Compose()
        {
            var typed = form.Draft();
            var transport = Enum.Parse<ClaudeMcpTransport>(typed.Transport, ignoreCase: true);
            var draft = transport == ClaudeMcpTransport.Stdio
                ? new ClaudeMcpServerDraft(transport) { Command = typed.Command, Args = typed.Args }
                : new ClaudeMcpServerDraft(transport) { Url = typed.Url, Headers = typed.Headers };
            return new(new McpAddEdit(typed.Name, draft with { Env = typed.Env }), $"Add the MCP server \"{typed.Name}\"");
        }
        return ShowAsync(owner, "ClaudeMcp", "Add an MCP server", 576, form.Fields,
            "A secret typed here is written to a configuration file in the scope you choose next, and the diff you approve will show it. Prefer an environment variable the server reads for itself.",
            form.Problem, Compose, changed => form.Changed += changed);
    }

    public static Task<PendingEdit?> SkillAsync(Window owner)
    {
        var name = ClaudeParts.Input("ClaudeSkillName", "reviewing-a-migration");
        var description = ClaudeParts.Input("ClaudeSkillDescription", "Use when a change moves data between schema versions.", multiline: true);
        description.FontFamily = Ui.InterfaceFont;
        string? Problem() =>
            string.IsNullOrWhiteSpace(name.Text) ? "A name is needed."
            : string.IsNullOrWhiteSpace(description.Text) ? "A description is needed — it is the whole of what Claude reads when deciding to use a skill."
            : null;
        return ShowAsync(owner, "ClaudeSkill", "Create a skill", 544,
            [ClaudeParts.Field("Name", name, "Becomes the directory name, lowercased and hyphenated."),
                ClaudeParts.Field("Description", description, "When Claude should reach for it, in one sentence.")],
            "This writes the skill's SKILL.md with its frontmatter and a heading. What it should actually do, you write in the file.",
            Problem,
            () => new(new SkillCreateEdit(name.Text!.Trim(), description.Text!.Trim()), $"Create the skill \"{name.Text!.Trim()}\""),
            changed => { name.TextChanged += (_, _) => changed(); description.TextChanged += (_, _) => changed(); });
    }

    // Only these events take a tool matcher; for the rest the field would be a control that does nothing.
    private static readonly ClaudeHookEvent[] MatchedEvents = [ClaudeHookEvent.PreToolUse, ClaudeHookEvent.PostToolUse];

    public static Task<PendingEdit?> HookAsync(Window owner)
    {
        var chosen = ClaudeHookEvent.PreToolUse;
        var events = new ComboBox { Name = "ClaudeHookEvent", ItemsSource = ClaudeValues.HookEvents.Select(item => item.ToString()).ToArray(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var matcher = ClaudeParts.Input("ClaudeHookMatcher", "Edit|Write");
        var matcherField = ClaudeParts.Field("For which tools", matcher, "A regex over tool names; empty means every tool.");
        var command = ClaudeParts.Input("ClaudeHookCommand", "$CLAUDE_PROJECT_DIR/.claude/hooks/format.sh");
        events.SelectionChanged += (_, _) =>
        {
            chosen = ClaudeValues.HookEvents[Math.Max(0, events.SelectedIndex)];
            matcherField.IsVisible = MatchedEvents.Contains(chosen);
        };
        return ShowAsync(owner, "ClaudeHook", "Add a hook", 544,
            [ClaudeParts.Field("When it runs", events), matcherField, ClaudeParts.Field("Command", command)],
            "A hook is a shell command Claude Code runs on your machine, with your permissions, every time the event fires.",
            () => string.IsNullOrWhiteSpace(command.Text) ? "A command is needed." : null,
            () => new(new HookEdit(chosen, MatchedEvents.Contains(chosen) ? matcher.Text?.Trim() ?? "" : "", command.Text!.Trim()), $"Add a {chosen} hook"),
            changed => command.TextChanged += (_, _) => changed());
    }

    [GeneratedRegex(@"^[^/\s]+/[^/\s]+$")]
    private static partial Regex OwnerRepo();

    public static Task<PendingEdit?> PluginAsync(Window owner)
    {
        var kind = "github";
        var repo = ClaudeParts.Input("ClaudePluginRepo", "anthropics/claude-code");
        var path = ClaudeParts.Input("ClaudePluginPath");
        var marketplace = ClaudeParts.Input("ClaudePluginMarketplace", "claude-code-plugins");
        var plugin = ClaudeParts.Input("ClaudePluginName", "typescript-lsp");
        var repoField = ClaudeParts.Field("Repository", repo);
        var pathField = ClaudeParts.Field("Path", path, "An absolute path to the marketplace directory.");
        pathField.IsVisible = false;
        Action validate = () => { };
        var sources = Segments("ClaudePluginSource_", [("github", "GitHub"), ("directory", "Directory")], () => kind, value =>
        {
            kind = value;
            repoField.IsVisible = kind == "github";
            pathField.IsVisible = !repoField.IsVisible;
            validate();
        });
        string? Problem() =>
            string.IsNullOrWhiteSpace(marketplace.Text) ? "A marketplace name is needed — it is what the plugin's id is scoped by."
            : string.IsNullOrWhiteSpace(plugin.Text) ? "A plugin name is needed."
            : kind == "github" && !OwnerRepo().IsMatch(repo.Text?.Trim() ?? "") ? "A GitHub marketplace is owner/repo."
            : kind == "directory" && string.IsNullOrWhiteSpace(path.Text) ? "A path is needed."
            : null;
        PendingEdit Compose()
        {
            ClaudeMarketplaceSource source = kind == "github" ? new GithubMarketplaceSource(repo.Text!.Trim()) : new DirectoryMarketplaceSource(path.Text!.Trim());
            return new(new PluginAddEdit(marketplace.Text!.Trim(), source, plugin.Text!.Trim()), $"Add \"{plugin.Text!.Trim()}\" from \"{marketplace.Text!.Trim()}\"");
        }
        return ShowAsync(owner, "ClaudePlugin", "Add a plugin", 544,
            [ClaudeParts.Field("Where it comes from", sources), repoField, pathField,
                ClaudeParts.Field("Marketplace name", marketplace, "How the entry is keyed, and what scopes the plugin id."), ClaudeParts.Field("Plugin", plugin)],
            "A plugin brings its own hooks, skills and MCP servers, which run with your permissions. Claude Code fetches it on next start; this only records that you want it.",
            Problem, Compose,
            changed =>
            {
                validate = changed;
                foreach (var box in new[] { repo, path, marketplace, plugin }) box.TextChanged += (_, _) => changed();
            });
    }
}