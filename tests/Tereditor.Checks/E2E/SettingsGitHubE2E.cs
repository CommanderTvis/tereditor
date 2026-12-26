using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;

using Tereditor.Plugins.GitHub.Host;
using Tereditor.UI.Panels;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks.E2E;

internal static class SettingsGitHubE2E
{
    internal static void Run(string root)
    {
        var large = SettingsView.FitSize(new Avalonia.Size(1920, 1056));
        Require(large.Width == 1600 && Math.Abs(large.Height - 950.4) < .001,
            "Settings must use 90% of a large window, up to its maximum.");
        var medium = SettingsView.FitSize(new Avalonia.Size(1000, 700));
        Require(Math.Abs(medium.Width - 900) < .001 && Math.Abs(medium.Height - 630) < .001, "Settings must use 90% of a medium window.");
        var small = SettingsView.FitSize(new Avalonia.Size(600, 300));
        Require(small == new Avalonia.Size(600, 300), "Settings minimum size must yield to a smaller window.");
        using var app = new E2eWorkspace(Path.Combine(root, "settings-github"), openFiles: false);
        Settle(800);
        var emptyPath = Path.Combine(root, "settings-github-empty-path");
        Directory.CreateDirectory(emptyPath);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", emptyPath);
        try
        {
            app.OpenSettings();
            Until(() => app.Window.OpenSettingsViews.Any());
            var settings = app.Window.OpenSettingsViews.Single();
            app.Click(settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Settings_plugin_github_github"));
            Require(settings.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text?.StartsWith("tereditor works with GitHub through the GitHub command-line tool gh", StringComparison.Ordinal) == true),
                "Settings must show the GitHub description.");
            // There is no Refresh button: the page reads the accounts when shown and after each change.
            Require(!settings.GetLogicalDescendants().OfType<Button>().Any(IsRefresh), "The GitHub page must have no Refresh button.");
            // Without gh on the PATH the account list stops checking, shows no login and says why.
            Until(() => AccountReason(settings) is not null, "the account list to say why there is no login");
            var reason = AccountReason(settings)!;
            Require(!AccountLines(settings).Contains("Checking…"), "The account list must stop saying Checking….");
            Require(!settings.GetLogicalDescendants().OfType<StackPanel>().Any(panel => panel.Name == "ForgeLogin"), "The account list must show no login.");
            if (reason == GitHubAccess.NotInstalled)
                Require(settings.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "ForgeInstallTool" && control.IsEffectivelyVisible),
                    "A missing gh must offer its install button.");
            settings.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Settle();
            Require(!settings.IsVisible, "Escape must close Settings.");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
        Console.WriteLine("PASS upstream settings.spec.ts: settings shows the GitHub accounts and degrades gh gracefully");
        PreferencesChord(app);
    }

    private const string GitHubSwitchedOff = "GitHub is switched off for this session.";

    // The texts of the account list (ForgeLogins) that are not rows: the checking note, the reason, the sign-in notes.
    private static string[] AccountLines(Control settings) => settings.GetLogicalDescendants().OfType<StackPanel>()
        .Where(panel => panel.Name == "ForgeLogins")
        .SelectMany(panel => panel.Children.OfType<TextBlock>())
        .Select(text => text.Text ?? "").ToArray();

    // The plain reason the list gives in place of a login, or null while it still checks or shows nothing of the kind.
    private static string? AccountReason(Control settings) => AccountLines(settings).FirstOrDefault(line => line is GitHubAccess.NotInstalled or GitHubSwitchedOff);

    private static bool IsRefresh(Button button) =>
        (button.Name ?? "").Contains("Refresh", StringComparison.OrdinalIgnoreCase) || button.Content is "Refresh" || button.Content is TextBlock { Text: "Refresh" };

    private static void PreferencesChord(E2eWorkspace app)
    {
        SettingsView[] Open() => app.Window.OpenSettingsViews.Where(window => window.IsVisible).ToArray();
        void Press(RawInputModifiers modifiers)
        {
            app.Window.Focus();
            app.Window.KeyPress(Key.OemComma, modifiers, PhysicalKey.Comma, ",");
            app.Window.KeyRelease(Key.OemComma, modifiers, PhysicalKey.Comma, ",");
            Settle();
        }
        Press(RawInputModifiers.Control);
        Require(Open().Length == 0, "Ctrl+, must stay unbound on every platform.");
        Press(RawInputModifiers.Meta);
        if (!OperatingSystem.IsMacOS())
        {
            Require(Open().Length == 0, "Cmd+, must not open Settings off macOS.");
            Console.WriteLine("PASS upstream settings.spec.ts: macOS opens settings with its own Preferences chord, and other platforms do not");
            return;
        }
        Until(() => Open().Length == 1);
        var settings = Open()[0];
        app.Click(settings.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Settings_Projects"));
        settings.Close(); Until(() => !settings.IsVisible);
        Press(RawInputModifiers.Meta | RawInputModifiers.Shift);
        Require(Open().Length == 0, "No other modifier may ride along with the Preferences chord.");
        Press(RawInputModifiers.Meta);
        Until(() => Open().Length == 1);
        settings = Open()[0];
        Require(settings.Section == "Projects" && settings.GetLogicalDescendants().OfType<StackPanel>().Any(list => list.Name == "RecentProjects"),
            "Settings must reopen on the section it was left on.");
        settings.Close(); Until(() => !settings.IsVisible);
        Console.WriteLine("PASS upstream settings.spec.ts: macOS opens settings with its own Preferences chord, and other platforms do not");
    }
}