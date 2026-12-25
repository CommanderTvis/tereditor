using System.Text.Json.Nodes;

using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.Visualize;
using Tereditor.UI.Panels;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

/// <summary>
/// The Visualize plugin turned off in Settings › Plugins leaves no trace: none of its five tools listed or accepted, no companion,
/// no settings section, no chat renderer (chats show the payload as text). Turned on again, all of it returns without a
/// restart.
/// </summary>
internal static class A2uiToggleE2E
{
    private const string Form = """
        [{"version":"1.0","createSurface":{"surfaceId":"toggle","catalogId":"https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json"}},
         {"version":"1.0","updateComponents":{"surfaceId":"toggle","components":[{"id":"root","component":"Text","text":"Toggle form"}]}}]
        """;

    internal static void Run(string root)
    {
        var workspace = Path.Combine(root, "a2ui-toggle");
        Directory.CreateDirectory(workspace);
        using var app = new E2eWorkspace(workspace, pluginTerminals: true);
        Until(() => app.Window.WorkspaceMounted);
        var window = app.Window;
        var runtime = app.PluginRuntime!;
        var registry = app.Workbench.PluginLoader.Registry;
        var id = VisualizeContract.Manifest.Id;
        Until(() => registry.Active.Contains(id));
        Require(VisualizeContract.Manifest.DependsOn.Count == 0, "Visualize depends on no other plugin.");

        var before = TerminalsE2E.TerminalTabs(app).Select(tab => tab.Id).ToHashSet();
        window.Layout.NewTerminal(window.Layout.View.FocusedCenter);
        Until(() => TerminalsE2E.TerminalTabs(app).Any(tab => !before.Contains(tab.Id)));
        var terminal = TerminalsE2E.View(app, TerminalsE2E.TerminalTabs(app).Single(tab => !before.Contains(tab.Id)));
        var owner = new TerminalRef(terminal.Launch.WorkspaceRoot, terminal.Launch.TabKey);
        var shell = app.Terminals.Views.Last(view => view.SessionId == terminal.Launch.SessionId);
        Until(() => shell.Started.IsCompletedSuccessfully);

        // The companion strip beside the terminal: present while the tab has a surface and the plugin is on.
        bool Strip() => terminal.GetLogicalDescendants().OfType<Border>().Any(control => control.Name == "TerminalCompanion_visualize_visualization" && control.IsVisible);
        string[] Tools() => [.. runtime.McpTools(owner, owner.WorkspaceId).Select(tool => tool.Name).Where(name => name.StartsWith("a2ui", StringComparison.Ordinal) || name.StartsWith("visualize", StringComparison.Ordinal))];
        (string Text, bool Error) Call(McpServer.McpTool tool)
        {
            var answer = Task.Run(async () => await tool.Call(new JsonObject { ["messages"] = JsonNode.Parse(Form) }, CancellationToken.None));
            Until(() => answer.IsCompleted);
            return answer.IsFaulted ? (answer.Exception!.GetBaseException().Message, true) : answer.Result;
        }
        bool On() =>
            Tools().Order().SequenceEqual(["a2ui", "a2ui_read", "visualize", "visualize_clear", "visualize_read"]) && ChatInlineRenderers.A2ui is not null
            && registry.SettingsSections.Any(row => row.PluginId == id) && registry.Companions.Any(row => row.PluginId == id);
        bool Off() =>
            Tools().Length == 0 && ChatInlineRenderers.A2ui is null
            && !registry.SettingsSections.Any(row => row.PluginId == id) && !registry.Companions.Any(row => row.PluginId == id);

        void SetEnabled(bool enabled)
        {
            window.ShowSettings("Plugins");
            Until(() => window.OpenSettingsViews.Any());
            var settings = window.OpenSettingsViews.Single();
            var card = settings.GetLogicalDescendants().OfType<PluginsSettings>().Single().Card(id)!;
            card.GetLogicalDescendants().OfType<Switch>().Single(control => control.Name == "PluginToggle").Request(enabled);
            Until(() => registry.Active.Contains(id) == enabled);
            settings.Close();
        }

        // On: the tools, the companion with the surface, the settings section and the chat renderer.
        Until(On);
        var tool = runtime.McpTools(owner, owner.WorkspaceId).Single(tool => tool.Name == "a2ui");
        var first = Call(tool);
        Require(!first.Error, "The tool takes a form while the plugin is on: " + first.Text);
        Until(Strip);

        // Off: nothing is listed, a tool handle taken earlier is refused, and the companion, section and renderer are gone.
        SetEnabled(false);
        Until(() => Off() && !Strip() && terminal.Companion is null);
        var refused = Call(tool);
        Require(refused.Error, "A tool handle from before is refused while the plugin is off: " + refused.Text);
        Require(!Strip() && terminal.Companion is null, "A refused call shows no companion.");

        // On again, without a restart: everything returns and a new call brings the companion back.
        SetEnabled(true);
        Until(On);
        Until(Strip, "the stored surface returns with the plugin, before any new call");
        var again = Call(runtime.McpTools(owner, owner.WorkspaceId).Single(tool => tool.Name == "a2ui"));
        Require(!again.Error, "The tool works again after the plugin is turned back on: " + again.Text);
        Until(Strip);
        Console.WriteLine("PASS a2ui toggle: off lists and accepts no tools and removes the companion, settings section and chat renderer; on restores them without a restart");
    }
}