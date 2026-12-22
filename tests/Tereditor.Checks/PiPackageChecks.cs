using System.Reflection;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.Host;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// Pi's package changes ask first, with the confirmation omp's Capabilities tab uses: the pane over the real Pi host and a fake <c>pi</c> that logs
/// each call. A refused source opens no dialog; Cancel runs nothing; only Install or Remove in the dialog starts Pi, with the exact words the
/// dialog named; a running install stops on Cancel; and the host refuses an option-like source and a removal the settings do not list.
/// </summary>
internal static class PiPackageChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("pi packages: " + message);
    }

    private static ValueTask<T> Forward<T>(PluginRuntime runtime, string method, object parameters) =>
        new(Task.Run(async () => PluginJson.Convert<T>(await runtime.CallAsync(new("pi", method, parameters, "package-check")))));

    internal static void Run(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        UiChecks.EnsureHeadlessApp();
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var directory = Path.Combine(root, "pi-packages");
        Directory.CreateDirectory(directory);
        var fake = Path.Combine(directory, "pi");
        var calls = Path.Combine(directory, "calls.txt");
        File.WriteAllText(fake, """
            #!/bin/sh
            if [ "$1" = "--version" ]; then echo "1.7.0"; exit 0; fi
            echo "$*" >> "$(dirname "$0")/calls.txt"
            if [ "$2" = "hang-source" ]; then sleep 293; fi
            if [ "$2" = "fail-source" ]; then echo "npm error 404 Not Found"; exit 3; fi
            echo "done $1 $2"
            """);
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var agent = Path.Combine(directory, "agent");
        Directory.CreateDirectory(agent);
        File.WriteAllText(Path.Combine(agent, "settings.json"), """{ "packages": ["npm:@user/pkg"] }""");
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        string Calls() => File.Exists(calls) ? File.ReadAllText(calls) : "";
        var previous = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", agent);
        var stateDirectory = Path.Combine(directory, "state");
        var state = new HostStateStore(stateDirectory);
        var runtime = new PluginRuntime(new()
        {
            StateDirectory = stateDirectory,
            State = state,
            Builtins = [(PiManifest.Manifest, new PiHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, _, _) => { }
        });
        static void Off(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();
        T Call<P, T>(PluginMethod<P, T> method, P parameters) where P : notnull =>
            Task.Run(async () => PluginJson.Convert<T>(await runtime.CallAsync(new("pi", method.Name, parameters, "package-check")))).GetAwaiter().GetResult();
        var forward = typeof(PiPackageChecks).GetMethod(nameof(Forward), BindingFlags.Static | BindingFlags.NonPublic)!;
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            if (method.Name == nameof(IPluginUIContext.RequestAsync))
                return forward.MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [runtime, ((PluginMethodSpec)args![0]!).Name, args[1]!]);
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            return null;
        };
        Window? window = null;
        try
        {
            Off(async () =>
            {
                await state.ChangeAsync([HostStateChange.OpenProject(project)]);
                await runtime.Start();
                await state.ChangeAsync([HostStateChange.PluginSettings("pi", JsonSerializer.Serialize(new { enabled = true, command = fake }))]);
                await runtime.Schedule();
            });

            // The host refuses on its own what the pane would never send.
            Require(Call(PiContract.PackageInstall, new PiPackageParams(project, "-x", false)) is { Ok: false } && Call(PiContract.PackageInstall, new PiPackageParams(project, "a b", false)) is { Ok: false },
                "the host refuses an option-like or two-word source");
            Require(Call(PiContract.PackageRemove, new PiPackageParams(project, "npm:not-listed", false)) is { Ok: false } refused && refused.Output.Contains("not in the list", StringComparison.Ordinal),
                "the host removes only a package the settings list");
            Require(Call(PiContract.PackageRemove, new PiPackageParams(project, "npm:@user/pkg", true)) is { Ok: false }, "a user package is not removed as a project one");
            Require(Calls().Length == 0, "refused changes start no Pi");

            var panel = new PiConfigPanel(context, project);
            panel.ShowTab(AgentPaneTab.Capabilities);
            window = new Window { Width = 360, Height = 900, Content = panel };
            window.Show();
            var shown = window;
            void Wait(Func<bool> ready, string what)
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (true)
                {
                    Dispatcher.UIThread.RunJobs();
                    shown.UpdateLayout();
                    if (ready()) return;
                    Require(DateTime.UtcNow < deadline, what);
                    Thread.Sleep(10);
                }
            }
            T Named<T>(string name) where T : Control => panel.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            DialogWindow? Dialog(string tag) => DialogWindow.On(shown).OfType<DialogWindow>().FirstOrDefault(dialog => Equals(dialog.Tag, tag));
            string Words(DialogWindow dialog) => string.Join("\n", ((Control?)dialog.Surface ?? dialog).GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            void Press(string tag, string name)
            {
                var dialog = Dialog(tag)!;
                Click(((Control?)dialog.Surface ?? dialog).GetVisualDescendants().OfType<Button>().Single(button => button.Name == name));
            }
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Wait(() => panel.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "PiPackageRow" && Equals(control.Tag, "npm:@user/pkg")), "the listed package shows");
            var result = Named<SelectableTextBlock>("PiPackageResult");
            var cancel = Named<Button>("PiPackageCancel");
            T InDialog<T>(string name) where T : Control => (((Control?)Dialog("PiPackageDialog")!.Surface ?? Dialog("PiPackageDialog")!).GetVisualDescendants().OfType<T>()).Single(control => control.Name == name);
            bool Idle() => !Named<Button>("PiPackageCancel").IsVisible && AgentConsistencyChecks.Entry(panel, "PiPackageAdd", "PiPackageAdd_package").IsEnabled;
            // Opens the add dialog from the title row's menu; the box starts with what was typed before.
            void Open(string startsWith)
            {
                AgentConsistencyChecks.Choose(panel, "PiPackageAdd", "PiPackageAdd_package");
                Wait(() => Dialog("PiPackageDialog") is not null, "Package… opens the add dialog");
                Require((InDialog<TextBox>("PiPackageSource").Text ?? "") == startsWith, "the add dialog starts with \"" + startsWith + "\", not " + InDialog<TextBox>("PiPackageSource").Text);
            }
            Require(Equals(AgentConsistencyChecks.Entry(panel, "PiPackageAdd", "PiPackageAdd_package").Header, "Package…") && Equals(AgentConsistencyChecks.Entry(panel, "PiPackageMenu", "PiPackageRemove").Header, "Remove…"),
                "both actions end with an ellipsis, since a dialog opens");
            Wait(Idle, "Package… is available once the status is read");

            // An option-like source is refused before any dialog.
            Open("");
            Require(InDialog<Button>("PiPackageInstall").GetVisualDescendants().OfType<TextBlock>().Single().Text == "Install…", "Install… asks before it runs");
            var hint = InDialog<TextBlock>("PiPackageHint");
            Require(hint.Text!.StartsWith("Installs with pi install.", StringComparison.Ordinal) && hint.TextWrapping == Avalonia.Media.TextWrapping.Wrap && hint.TextTrimming == Avalonia.Media.TextTrimming.None, "the hint is whole and wraps");
            InDialog<TextBox>("PiPackageSource").Text = "--force";
            Click(InDialog<Button>("PiPackageInstall"));
            Wait(() => InDialog<TextBlock>("PiPackageProblem") is { IsVisible: true } problem && problem.Text!.Contains("option", StringComparison.Ordinal), "an option-like source is refused in the add dialog");
            Require(Dialog("PiInstallDialog") is null && Calls().Length == 0, "a refused source opens no dialog and runs nothing");

            // The dialog names the source, the command, where it lands and the risk; Cancel runs nothing.
            InDialog<TextBox>("PiPackageSource").Text = "npm:@s/p";
            InDialog<CheckBox>("PiPackageLocal").IsChecked = true;
            Click(InDialog<Button>("PiPackageInstall"));
            Wait(() => Dialog("PiInstallDialog") is not null, "Install… asks first");
            var words = Words(Dialog("PiInstallDialog")!);
            Require(words.Contains("Source: npm:@s/p", StringComparison.Ordinal) && words.Contains("Runs: pi install npm:@s/p -l", StringComparison.Ordinal) &&
                words.Contains("runs its code on this computer", StringComparison.Ordinal) && words.Contains("Settings: " + Path.Combine(project, ".pi", "settings.json"), StringComparison.Ordinal),
                "the confirmation names the source, the command, the settings file and the risk: " + words);
            Require(Calls().Length == 0, "nothing runs while the dialog is open");
            Press("PiInstallDialog", AgentConfirm.CancelName);
            Wait(() => Dialog("PiInstallDialog") is null, "Cancel closes the dialog");
            for (var pass = 0; pass < 20; pass++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
            Require(Calls().Length == 0, "Cancel installs nothing");

            // Install in the confirmation runs exactly what it named. The add dialog kept the source and the scope.
            Open("npm:@s/p");
            Require(InDialog<CheckBox>("PiPackageLocal").IsChecked == true, "the add dialog keeps Project settings");
            Click(InDialog<Button>("PiPackageInstall"));
            Wait(() => Dialog("PiInstallDialog") is not null, "Install… asks again");
            Press("PiInstallDialog", AgentConfirm.AcceptName);
            Wait(() => result.Text?.Contains("done install npm:@s/p", StringComparison.Ordinal) == true && Idle(), "the confirmed install runs");
            Require(Calls() == "install npm:@s/p -l\n" && result.Text!.Contains("Start a new Pi session", StringComparison.Ordinal),
                "the confirmed install ran pi install with the source and -l only: " + Calls());

            // A failure is shown in red with Pi's words.
            Open("");
            Require(InDialog<CheckBox>("PiPackageLocal").IsChecked == false, "a finished install clears the add dialog");
            InDialog<TextBox>("PiPackageSource").Text = "fail-source";
            Click(InDialog<Button>("PiPackageInstall"));
            Wait(() => Dialog("PiInstallDialog") is not null, "Install… asks first");
            Press("PiInstallDialog", AgentConfirm.AcceptName);
            Wait(() => result.Text?.Contains("404 Not Found", StringComparison.Ordinal) == true && Idle(), "Pi's error is shown");
            Require(result.Foreground == Ui.Danger, "a failure reads as an error");

            // Cancel stops a running install from the pane.
            Open("fail-source");
            InDialog<TextBox>("PiPackageSource").Text = "hang-source";
            Click(InDialog<Button>("PiPackageInstall"));
            Wait(() => Dialog("PiInstallDialog") is not null, "Install… asks first");
            Press("PiInstallDialog", AgentConfirm.AcceptName);
            Wait(() => cancel.IsVisible && !Idle() && Calls().Contains("hang-source", StringComparison.Ordinal), "the install runs and offers Cancel");
            Click(cancel);
            Wait(() => result.Text == "Canceled." && Idle() && !cancel.IsVisible, "Cancel stops the install");
            Require(!PiChecks.SleepRuns("sleep 293"), "the canceled Pi's process tree is gone");

            // Remove… asks first and names the package, the command and the settings file.
            var before = Calls();
            Control Row() => panel.GetLogicalDescendants().OfType<Control>().Single(control => control.Name == "PiPackageRow" && Equals(control.Tag, "npm:@user/pkg"));
            AgentConsistencyChecks.Choose(Row(), "PiPackageMenu", "PiPackageRemove");
            Wait(() => Dialog("PiRemoveDialog") is not null, "Remove… asks first");
            var removal = Words(Dialog("PiRemoveDialog")!);
            Require(removal.Contains("Package: npm:@user/pkg", StringComparison.Ordinal) && removal.Contains("Runs: pi remove npm:@user/pkg", StringComparison.Ordinal) &&
                removal.Contains("Settings: " + Path.Combine(agent, "settings.json"), StringComparison.Ordinal), "the removal names the package, the command and the file: " + removal);
            Press("PiRemoveDialog", AgentConfirm.CancelName);
            Wait(() => Dialog("PiRemoveDialog") is null, "Cancel closes the dialog");
            Require(Calls() == before, "Cancel removes nothing");
            AgentConsistencyChecks.Choose(Row(), "PiPackageMenu", "PiPackageRemove");
            Wait(() => Dialog("PiRemoveDialog") is not null, "Remove… asks again");
            Press("PiRemoveDialog", AgentConfirm.AcceptName);
            Wait(() => Calls().EndsWith("remove npm:@user/pkg\n", StringComparison.Ordinal) && Idle(), "the confirmed removal runs pi remove");
            Console.WriteLine("PASS pi packages: host refusals, add dialog, refused source, confirmation words, cancel runs nothing, install, error, cancel of a running install, remove with confirmation");
        }
        finally
        {
            window?.Close();
            Off(async () => await runtime.DisposeAsync());
            Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", previous);
        }
    }

    private static string? AutomationName(Control control) => Avalonia.Automation.AutomationProperties.GetName(control);
}