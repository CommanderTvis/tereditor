using System.Text.Json;

using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Docking;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The leaks the memory soak found, each held to a count rather than a heap size: a closed overlay dialog lets go of its
/// never-shown window (which otherwise stays subscribed app-wide with its whole card), a closed tab leaves no tab tail behind
/// (which kept the strip it was drawn in), and chats opened and closed leave no plugin subscription behind (the
/// environment chips kept every closed chat view). Settings with every page visited, and closed documents, leave none of
/// their controls alive: an app-wide style that named an ancestor by class kept each whole Settings page that held a check box.
/// </summary>
internal static class MemoryLeakChecks
{
    internal static void Run(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(root, "memory-leaks");
        var previous = new Dictionary<string, string?>();
        foreach (var (name, path) in new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = Path.Combine(directory, "claude-home"),
            ["TEREDITOR_STATE_DIR"] = Path.Combine(directory, "state"),
            [ClaudeCodeContract.PluginDirectoryVariable] = Path.Combine(AppContext.BaseDirectory, "plugins", ClaudeCodeContract.Id, "assets", "marketplace", "claude-plugin")
        })
        {
            previous[name] = Environment.GetEnvironmentVariable(name);
            Directory.CreateDirectory(path);
            Environment.SetEnvironmentVariable(name, path);
        }
        try { RunIn(directory); }
        finally { foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value); }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void RunIn(string directory)
    {
        var fake = Path.Combine(directory, "fake", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
        File.WriteAllText(fake, ClaudeChatChecks.FakeClaude.Replace("\r\n", "\n"));
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var app = new E2eWorkspace(Path.Combine(directory, "project"), openFiles: false, pluginTerminals: true);
        Dialogs(app);
        Tails(app);
        Chats(app, fake);
        SettingsPages(app);
        Documents(app);
    }

    // Surfaces are visited and closed in methods of their own: nothing left on this frame's stack may name one of their controls.
    private static void Released(string what, ViewCensus census)
    {
        var alive = census.Alive();
        // The retention path is in the heap dump, when one is asked for (TEREDITOR_SOAK_DUMPS, scripts/README.md).
        if (alive.Count > 0) MemorySoak.Dump("alive-" + what.Replace(' ', '-'));
        Require(alive.Count == 0, $"Closing {what} leaves {alive.Count} of its {census.Count} controls alive: {ViewCensus.Summary(alive)}");
    }

    private static void SettingsPages(E2eWorkspace app)
    {
        var census = new ViewCensus();
        VisitSettings(app, census);
        app.UntilDialogsGone();
        Settle(300);
        Released("settings", census);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void VisitSettings(E2eWorkspace app, ViewCensus census)
    {
        app.OpenSettings();
        Until(() => app.Window.OpenSettingsViews.Any());
        var settings = app.Window.OpenSettingsViews.Single();
        foreach (var section in settings.Sections)
        {
            settings.ShowSection(section);
            Settle(150);
            census.Take(settings);
        }
        settings.Close();
        Until(() => !app.Window.OpenSettingsViews.Any());
    }

    private static void Documents(E2eWorkspace app)
    {
        var census = new ViewCensus();
        VisitDocuments(app, census);
        Settle(300);
        Released("documents", census);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void VisitDocuments(E2eWorkspace app, ViewCensus census)
    {
        app.ShowTool("files");
        string[] Open() => [.. app.Window.Layout.State.Groups.SelectMany(group => app.Window.Layout.Tabs(group.Id)).Select(tab => tab.Id)];
        var before = Open().ToHashSet();
        foreach (var path in new[] { "README.md", "notes.txt", "LARGE.md", "DIAGRAM.md", "LINKS.md" })
        {
            app.Open(path, keep: true);
            Settle(300);
            var shown = app.Window.OpenDocumentControls().ToArray();
            foreach (var control in shown) census.Take(control);
        }
        foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
            foreach (var tab in app.Window.Layout.Tabs(group).Where(tab => !before.Contains(tab.Id)).ToArray()) app.Window.Layout.Close(group, tab.Id);
        Until(() => Open().All(before.Contains));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Dialogs(E2eWorkspace app)
    {
        for (var round = 0; round < 3; round++)
        {
            var dialog = DialogWindow.Create("Leak check", 400);
            var closed = 0;
            dialog.Closed += (_, _) => closed++;
            var shown = dialog.ShowDialog(app.Window);
            Until(() => DialogWindow.On(app.Window).Contains(dialog));
            Require(dialog.InOverlay && dialog.PlatformImpl is not null, "The dialog shows as a card over the window.");
            dialog.Close();
            Until(() => shown.IsCompleted);
            app.UntilDialogsGone();
            Require(dialog.PlatformImpl is null, "A closed overlay dialog lets go of the window behind its card, which kept it and its card alive.");
            Require(closed == 1, $"A closed overlay dialog reports its closing once (heard {closed}).");
        }
    }

    private static void Tails(E2eWorkspace app)
    {
        string[] Open() => [.. app.Window.Layout.State.Groups.SelectMany(group => app.Window.Layout.Tabs(group.Id)).Select(tab => tab.Id)];
        for (var round = 0; round < 4; round++)
        {
            var id = "terminal:leak-" + round;
            app.Window.Layout.NewTerminal(app.Center, id);
            Until(() => app.Window.TabTailIds.Contains(id));
            app.Window.Layout.Close(app.Center, id);
            Until(() => { app.ConfirmDialog("TerminalCloseBusyConfirm"); return !Open().Contains(id); });
            app.UntilDialogsGone("TerminalCloseBusyConfirm");
            Settle(100);
            var stale = app.Window.TabTailIds.Except(Open()).ToArray();
            Require(stale.Length == 0, "Closed tabs keep no tab tail, which held the tab strip they were drawn in: " + string.Join(", ", stale));
        }
    }

    private static void Chats(E2eWorkspace app, string fake)
    {
        Until(() => app.Workbench.PluginLoader!.Registry.Entry("claude-code") is not null);
        StateWrites.Wait(() => app.State!.ChangeAsync([HostStateChange.PluginSettings("claude-code", JsonSerializer.Serialize(new { enabled = true, command = fake, mode = "Chat" }))]));
        Until(() => app.Window.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "NewClaude" && button.IsEffectivelyVisible));
        Settle(300);
        app.UntilDialogsGone();
        var loader = app.Workbench.PluginLoader!;
        string[] Plugins() => [.. loader.Registry.Active];
        int Observers() => Plugins().Sum(loader.Observers);
        DockTab[] ChatTabs() => [.. app.Window.Layout.State.Workspaces.Values.SelectMany(item => item.Documents.Values.SelectMany(tabs => tabs)).Where(tab => tab.Kind == "plugin")];
        ChatView? View() => app.Window.GetLogicalDescendants().OfType<ChatView>().LastOrDefault();
        void Cycle()
        {
            app.Click(app.Window.GetVisualDescendants().OfType<Button>().First(button => button.Name == "NewClaude" && button.IsEffectivelyVisible), freshGesture: false);
            Until(() => ChatTabs().Length == 1 && View() is { Transcript.Header.Status: ChatStatus.Idle });
            var view = View()!;
            view.Input.Text = "tool";
            var sent = view.Submit();
            Until(() => sent.IsCompleted && View() is { Transcript.Header.Status: ChatStatus.Idle } && view.Transcript.Rows.Count > 2);
            var tab = ChatTabs().Single();
            foreach (var group in app.Window.Layout.State.Groups.Select(item => item.Id).ToArray())
                if (app.Window.Layout.Tabs(group).Any(item => item.Id == tab.Id)) app.Window.Layout.Close(group, tab.Id);
            Until(() => ChatTabs().Length == 0);
            Settle(300);
        }
        // The first chat starts what stays for the app's life (the agent's channels, its model list).
        Cycle();
        var baseline = Plugins().ToDictionary(id => id, loader.Observers);
        for (var round = 0; round < 5; round++) Cycle();
        var grown = Plugins().Where(id => loader.Observers(id) > baseline.GetValueOrDefault(id)).Select(id => $"{id} {baseline.GetValueOrDefault(id)} to {loader.Observers(id)}").ToArray();
        Require(grown.Length == 0, $"Five chats opened and closed left plugin subscriptions behind, each keeping its closed chat view: {string.Join(", ", grown)} (all {Observers()}).");
    }
}