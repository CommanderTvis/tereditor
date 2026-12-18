using System.Text.Json;

using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Checks.E2E;
using Tereditor.Host.Core;

using Switch = Tereditor.Plugins.UI.Kit.Switch;

namespace Tereditor.Checks;

/// <summary>Settings › Processes in a headless workbench: the memory guard's switch, limits and protected programs read and write the plugin's settings.</summary>
internal static class ProcessesSettingsUiChecks
{
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static T Find<T>(Control scope, string name) where T : Control
    {
        Dispatcher.UIThread.RunJobs(); (TopLevel.GetTopLevel(scope) ?? scope).UpdateLayout();
        return scope.GetLogicalDescendants().OfType<T>().Single(item => item.Name == name);
    }

    private static JsonElement Stored(HostStateStore state) => state.Current.PluginSettings.GetValueOrDefault("processes");

    private static string[] Labels(Control scope, string name) => Find<ComboBox>(scope, name).ItemsSource as string[] ?? [];

    internal static void Run(string root)
    {
        var workspace = Path.Combine(root, "processes-settings-ui", "workspace");
        var profile = Path.Combine(root, "processes-settings-ui", "profile");
        Directory.CreateDirectory(workspace);
        // The host that runs the terminals has its own memory size, unlike this machine's, and answers only when the check lets it.
        var host = new PtyTerminalService("/bin/sh");
        using var answer = new ManualResetEventSlim(false);
        long physical = 7L << 30;
        var asked = 0;
        host.PhysicalBytes = () => { answer.Wait(); Interlocked.Increment(ref asked); return Interlocked.Read(ref physical); };
        try
        {
            using var app = new E2eWorkspace(workspace, profileRoot: profile, terminals: new E2eTerminals(host));
            Check(app, answer, value => Interlocked.Exchange(ref physical, value), () => Volatile.Read(ref asked));
        }
        finally
        {
            answer.Set();
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static Tereditor.UI.Panels.SettingsView Open(E2eWorkspace app)
    {
        var window = app.Window;
        window.ShowSettings("Plugins");
        E2eWorkspace.Until(() => window.OpenSettingsViews.Any());
        var settings = window.OpenSettingsViews.Single();
        E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<Control>().Any(item => item.Name == "Settings_plugin_processes_processes"));
        settings.ShowSection("plugin:processes:processes");
        E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<Control>().Any(item => item.Name == "SettingsProcesses" && item.IsEffectivelyVisible));
        return settings;
    }

    private static void Check(E2eWorkspace app, ManualResetEventSlim answer, Action<long> setPhysical, Func<int> asked)
    {
        E2eWorkspace.Until(() => app.Window.WorkspaceMounted);
        var state = app.State!;
        var settings = Open(app);

        // Until the host has answered, the automatic choice is a neutral label, never a guess from this machine.
        Require(Labels(settings, "ProcessesMemoryPerTerminal") is ["Automatic", "2 GB", "4 GB", "8 GB", "16 GB", "32 GB", "64 GB"] && Labels(settings, "ProcessesMemoryTotal")[0] == "Automatic",
            "Before the host answers, the automatic choice says only 'Automatic': " + string.Join(" | ", Labels(settings, "ProcessesMemoryPerTerminal")));
        answer.Set();
        // A 7 GB host: a third is under the 4 GB minimum, which the label says in words; fixed sizes over the host's memory are marked.
        E2eWorkspace.Until(() => Labels(settings, "ProcessesMemoryPerTerminal")[0] != "Automatic");
        var perTerminalLabels = Labels(settings, "ProcessesMemoryPerTerminal");
        Require(perTerminalLabels is ["Automatic: 4 GB, the minimum (a third of 7 GB is only 2.3 GB)", "2 GB", "4 GB", "8 GB (more than this host's 7 GB)", "16 GB (more than this host's 7 GB)", "32 GB (more than this host's 7 GB)", "64 GB (more than this host's 7 GB)"],
            "The per-terminal choices name the host's real numbers: " + string.Join(" | ", perTerminalLabels));
        E2eWorkspace.Until(() => Labels(settings, "ProcessesMemoryTotal")[0] != "Automatic");
        var totalLabels = Labels(settings, "ProcessesMemoryTotal");
        Require(totalLabels is ["Automatic: 4.2 GB (60% of 7 GB)", "8 GB (more than this host's 7 GB)", "16 GB (more than this host's 7 GB)", "32 GB (more than this host's 7 GB)", "64 GB (more than this host's 7 GB)", "128 GB (more than this host's 7 GB)", "Off"],
            "The total choices name the host's real numbers: " + string.Join(" | ", totalLabels));
        Require(Find<ComboBox>(settings, "ProcessesMemoryPerTerminal").SelectedIndex == 0 && Find<ComboBox>(settings, "ProcessesMemoryTotal").SelectedIndex == 0
            && !(Stored(state) is { ValueKind: JsonValueKind.Object } stored && (stored.TryGetProperty("perTerminalMb", out _) || stored.TryGetProperty("totalMb", out _))),
            "New labels keep the automatic choice selected and save nothing the user did not choose.");

        var guard = Find<Switch>(settings, "ProcessesMemoryGuard");
        var limits = Find<StackPanel>(settings, "ProcessesMemoryLimits");
        Require(guard.IsChecked != true && !limits.IsVisible, "The memory guard is off by default, with its limits hidden.");
        guard.Request(true);
        E2eWorkspace.Until(() => Stored(state) is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("memoryGuard", out var on) && on.GetBoolean());
        E2eWorkspace.Until(() => limits.IsVisible);
        guard.Request(false);
        E2eWorkspace.Until(() => Stored(state) is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("memoryGuard", out var off) && !off.GetBoolean());
        E2eWorkspace.Until(() => !limits.IsVisible);
        guard.Request(true);
        E2eWorkspace.Until(() => limits.IsVisible);

        var perTerminal = Find<ComboBox>(settings, "ProcessesMemoryPerTerminal");
        perTerminal.SelectedIndex = 2;
        E2eWorkspace.Until(() => Stored(state).TryGetProperty("perTerminalMb", out var megabytes) && megabytes.GetInt32() == 4096);
        var total = Find<ComboBox>(settings, "ProcessesMemoryTotal");
        total.SelectedIndex = 1;
        E2eWorkspace.Until(() => Stored(state).TryGetProperty("totalMb", out var megabytes) && megabytes.GetInt32() == 8192);

        var protect = Find<TextBox>(settings, "ProcessesMemoryProtect");
        protect.Focus();
        E2eWorkspace.Until(() => protect.IsFocused);
        protect.Text = "postgres, my-database";
        guard.Focus();
        E2eWorkspace.Until(() => !protect.IsFocused);
        E2eWorkspace.Until(() => Stored(state).TryGetProperty("protect", out var names) && names.GetArrayLength() == 2 && names[1].GetString() == "my-database");

        // What the host holds is what the controls show again after a reopen; a 200 GB host meets the 32 GB maximum, which the label says.
        setPhysical(200L << 30);
        settings.Close();
        settings = Open(app);
        E2eWorkspace.Until(() => Labels(settings, "ProcessesMemoryPerTerminal")[0] != "Automatic");
        Require(Labels(settings, "ProcessesMemoryPerTerminal") is ["Automatic: 32 GB, the maximum (a third of 200 GB would be 67 GB)", "2 GB", "4 GB", "8 GB", "16 GB", "32 GB", "64 GB"],
            "A big host names the bound that applies, and no fixed size is marked: " + string.Join(" | ", Labels(settings, "ProcessesMemoryPerTerminal")));
        E2eWorkspace.Until(() => Labels(settings, "ProcessesMemoryTotal")[0] == "Automatic: 120 GB (60% of 200 GB)");
        Require(Find<ComboBox>(settings, "ProcessesMemoryPerTerminal").SelectedIndex == 2 && Find<TextBox>(settings, "ProcessesMemoryProtect").Text == "postgres, my-database", "The controls show the stored settings.");

        // A host that does not know its memory leaves the neutral label.
        setPhysical(0);
        var before = asked();
        settings.Close();
        settings = Open(app);
        E2eWorkspace.Until(() => asked() > before);
        for (var i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
        Require(Labels(settings, "ProcessesMemoryPerTerminal")[0] == "Automatic" && Labels(settings, "ProcessesMemoryTotal")[0] == "Automatic" && Labels(settings, "ProcessesMemoryTotal")[1] == "8 GB",
            "Unknown memory keeps 'Automatic' and marks nothing.");
        Console.WriteLine("PASS processes settings: the memory guard's switch, limits and protected programs are the plugin's settings, shown and saved from Settings › Processes, and the automatic limits name the host's real numbers");
    }
}