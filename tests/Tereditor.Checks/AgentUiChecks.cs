using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Codex.UI;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Omp.UI;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Checks;

/// <summary>
/// The parts the Pi and omp plugins draw with the same code (<c>Tereditor.Plugins.Agent.UI</c>): the settings pages, which ask the host to
/// download only on a click on Download, and the first row of their panes.
/// </summary>
internal static class AgentUiChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("agent ui: " + message);
    }

    internal static void PiSettings()
    {
        var host = new Fake<PiSettings>(new(), new PiStatus(false, "managed") { Source = PiSources.Managed, PinnedVersion = "1.0.0" });
        PiStatus? status = null;
        var page = new PiSettingsView(host.Context, () => status, read => status = read);
        Settings(page, host, "Pi", PiContract.Status.Name, PiContract.Install.Name, settings => settings.Command, new() { Source = PiSources.Managed });
    }

    // Settings › Pi › Presentation is the shared choice Claude Code's page uses: Terminal and Chat cards, Chat by default. A host whose Pi runs in the
    // browser tab drops the Terminal card and says why; a saved terminal choice stays saved.
    internal static void PiPresentation()
    {
        foreach (var noTerminal in new[] { "", "Pi runs inside this browser tab, and a browser tab has no terminal for it. Here Pi always opens as a chat." })
        {
            var host = new Fake<PiSettings>(new() { Presentation = noTerminal.Length > 0 ? PiPresentations.Terminal : PiPresentations.Chat }, new PiStatus(true, "pi") { NoTerminal = noTerminal });
            PiStatus? status = null;
            var page = new PiSettingsView(host.Context, () => status, read => status = read);
            var window = new Window { Width = 600, Height = 1400, Content = new ScrollViewer { Content = page } };
            window.Show();
            try
            {
                for (var pass = 0; pass < 3; pass++) Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                T Named<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
                var cards = Named<OptionCards>("PiPresentation");
                var note = Named<TextBlock>("PiPresentationNote");
                if (noTerminal.Length == 0)
                {
                    Require(cards.Options.Select(option => option.Id).SequenceEqual([PresentationChoice.Terminal, PresentationChoice.Chat]) && cards.SelectedId == PresentationChoice.Chat && !note.IsVisible,
                        "Pi offers Terminal and Chat, with today's chat view chosen.");
                    Named<Button>("PiPresentation_Terminal").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (var pass = 0; pass < 3; pass++) Dispatcher.UIThread.RunJobs();
                    Require(host.Settings.Presentation == PiPresentations.Terminal && host.Saved == 1, "Picking Terminal saves it.");
                    host.Change(host.Settings with { Presentation = PiPresentations.Chat });
                    Require(cards.SelectedId == PresentationChoice.Chat && host.Saved == 1, "A settings broadcast shows the choice and saves nothing.");
                }
                else
                {
                    Require(cards.Options.Select(option => option.Id).SequenceEqual([PresentationChoice.Chat]) && cards.SelectedId == PresentationChoice.Chat,
                        "Without a terminal for Pi only Chat is offered.");
                    Require(note.IsVisible && note.Text == noTerminal && host.Saved == 0 && host.Settings.Presentation == PiPresentations.Terminal,
                        "The page says why in plain words and keeps the saved choice.");
                }
            }
            finally { window.Close(); }
        }
    }

    // A download button that cannot act is not shown: downloaded, not downloaded, update available and downloading.
    internal static void ManagedButtons()
    {
        var settings = new PiSettings { Source = PiSources.Managed };
        var host = new Fake<PiSettings>(settings, new PiStatus(false, "managed") { Source = PiSources.Managed, PinnedVersion = "1.0.0" });
        PiStatus? status = null;
        var page = new PiSettingsView(host.Context, () => status, read => status = read);
        var window = new Window { Width = 600, Height = 1400, Content = new ScrollViewer { Content = page } };
        window.Show();
        try
        {
            void Pump() { for (var pass = 0; pass < 3; pass++) Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Pump();
            T Named<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            void Show(PiStatus next) { status = next; host.Change(settings); Pump(); }
            var download = Named<Button>("ManagedDownload");
            var remove = Named<Button>("ManagedRemove");
            void Expect(string state, bool downloadShown, bool removeShown, string label)
            {
                Require(download.IsVisible == downloadShown && remove.IsVisible == removeShown && (!downloadShown || download.IsEnabled && download.Content as string == label) && (!removeShown || remove.IsEnabled),
                    $"{state}: Download shown {download.IsVisible} (want {downloadShown}), Remove shown {remove.IsVisible} (want {removeShown}), every shown button works.");
            }
            Show(new PiStatus(false, "managed") { PinnedVersion = "1.0.0" });
            Expect("not downloaded", true, false, "Download");
            Show(new PiStatus(true, "managed") { PinnedVersion = "1.0.0", ManagedVersion = "1.0.0" });
            Expect("downloaded", false, true, "Download");
            Show(new PiStatus(true, "managed") { PinnedVersion = "1.1.0", ManagedVersion = "1.0.0" });
            Expect("update available", true, true, "Update");
            download.Focus();
            Pump();
            Show(new PiStatus(true, "managed") { PinnedVersion = "1.1.0", ManagedVersion = "1.0.0", Installing = true, Progress = "Downloading Pi…" });
            Expect("downloading", false, false, "");
            var cancel = Named<Button>("DownloadCancel");
            Require(cancel.IsVisible && cancel.IsEnabled, "downloading: Cancel is in place of the buttons.");
            Require(TopLevel.GetTopLevel(page)!.FocusManager!.GetFocusedElement() is not { } focused || focused == cancel || ((Control)focused).IsEffectivelyVisible,
                "downloading: keyboard focus is not left on a hidden button.");
            Show(new PiStatus(true, "managed") { PinnedVersion = "1.1.0", ManagedVersion = "1.1.0" });
            Expect("downloaded again", false, true, "Download");
        }
        finally { window.Close(); }
    }

    internal static void OmpSettings()
    {
        var host = new Fake<OmpSettings>(new(), new OmpStatus(false, "omp") { Source = OmpSources.Managed, PinnedVersion = "1.0.0" });
        OmpStatus? status = null;
        var page = new OmpSettingsView(host.Context, () => status, read => status = read);
        Settings(page, host, "Omp", OmpContract.Status.Name, OmpContract.Install.Name, settings => settings.Command, new() { Source = OmpSources.Managed });
    }

    private static void Settings<TSettings>(Control page, Fake<TSettings> host, string prefix, string status, string install,
        Func<TSettings, string> command, TSettings managed) where TSettings : class
    {
        var window = new Window { Width = 600, Height = 1400, Content = new ScrollViewer { Content = page } };
        window.Show();
        try
        {
            void Pump()
            {
                for (var pass = 0; pass < 3; pass++) Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            T Named<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Require(host.Asked.Count > 0 && host.Asked.All(method => method == status), prefix + ": showing the page only reads the state.");
            var badge = page.GetVisualDescendants().OfType<Border>().Single(border => border.Child is TextBlock { Text: "Early support" });
            Require(badge.CornerRadius.TopLeft == 4 && badge.Padding.Left == 4 && badge.Bounds.Height < 20, prefix + $": the settings page wears the compact badge: {badge.Bounds}.");
            var cards = Named<OptionCards>("Source");
            Require(cards.Options.Count == 2, prefix + ": the source is a choice of two cards.");

            var box = Named<TextBox>("CommandInput");
            box.Text = "  ";
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();
            Require(command(host.Settings) == prefix.ToLowerInvariant() && host.Saved == 0, prefix + ": a blank command stands for the default command.");
            box.Text = " /opt/agent ";
            box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Pump();
            Require(command(host.Settings) == "/opt/agent", prefix + ": Enter saves the trimmed command.");

            host.Change(managed);
            Pump();
            var panel = Named<StackPanel>("ManagedPanel");
            Require(panel.IsVisible && !Named<StackPanel>("CommandPanel").IsVisible, prefix + ": the managed source shows the download in place of the command.");
            Require(Named<TextBlock>("ManagedLine").Text!.EndsWith("is pinned and not downloaded yet. Press Download to get it.", StringComparison.Ordinal),
                prefix + ": the page says that only Download gets the pinned copy: " + Named<TextBlock>("ManagedLine").Text);
            Require(host.Asked.All(method => method == status), prefix + ": choosing the managed source downloads nothing.");
            host.RuntimeProblem = "Bun could not be downloaded: offline.";
            Click(Named<Button>("ManagedDownload"));
            Pump();
            Require(host.Asked.Contains("runtime:bun") && !host.Asked.Contains(install), prefix + ": a click on Download gets Bun first, and a Bun that fails stops the download.");
            Require(Named<TextBlock>("ManagedError").IsVisible && Named<TextBlock>("ManagedError").Text == host.RuntimeProblem && Named<Button>("ManagedDownload").IsVisible,
                prefix + ": the page shows why Bun failed and keeps Download: " + Named<TextBlock>("ManagedError").Text);
            host.RuntimeProblem = "";
            Click(Named<Button>("ManagedDownload"));
            Pump();
            Require(host.Asked.Count(method => method == install) == 1 && host.Asked.Count(method => method == "runtime:bun") == 2
                && host.Asked.IndexOf(install) > host.Asked.LastIndexOf("runtime:bun") && host.Asked.All(method => method == status || method == install || method == "runtime:bun"),
                prefix + ": a click on Download gets Bun, then asks for the agent once.");
        }
        finally { window.Close(); }
    }

    // Every agent settings page with an effort, reasoning or thinking level shows it with the one shared drop-down list: the same
    // label, box and description, the agent's own levels, a saved value the list lacks kept, keyboard choice saved once through the
    // host and a broadcast saving nothing. With a checks root kept, the pages are captured in light and dark, closed and open.
    internal static void EffortPickers()
    {
        var claude = new Fake<ClaudeCodeSettings>(new(), new object());
        var codex = new Fake<CodexSettings>(new(), new object());
        var pi = new Fake<PiSettings>(new(), new PiStatus(true, "pi"));
        PiStatus? piStatus = null;
        var pages = new (string Agent, Control Page, Func<string> Saved, Func<int> Saves, Action<string> Broadcast, string[] Levels)[]
        {
            ("Claude Code", new ClaudeCodeSettingsSection(claude.Context), () => claude.Settings.Effort, () => claude.Saved,
                level => claude.Change(claude.Settings with { Effort = level }), ["", .. ClaudeValues.EffortLevels]),
            ("Codex", new CodexSettingsView(codex.Context), () => codex.Settings.Effort, () => codex.Saved,
                level => codex.Change(codex.Settings with { Effort = level }), ["", .. CodexConfigDocs.EnumValues("model_reasoning_effort") ?? []]),
            ("Pi", new PiSettingsView(pi.Context, () => piStatus, read => piStatus = read), () => pi.Settings.Thinking, () => pi.Saved,
                level => pi.Change(pi.Settings with { Thinking = level }), ["", .. PiSources.ThinkingLevels.Select(level => level.Id)])
        };
        Require(pages[1].Levels.Length > 1, "Codex's docs list its reasoning levels.");
        var shown = new List<(EffortPicker Picker, Window Window)>();
        try
        {
            foreach (var (agent, page, saved, saves, broadcast, levels) in pages)
            {
                var window = new Window { Width = 600, Height = 1600, Content = new ScrollViewer { Content = page } };
                window.Show();
                void Pump()
                {
                    for (var pass = 0; pass < 3; pass++) Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                }
                Pump();
                var pickers = page.GetVisualDescendants().OfType<EffortPicker>().ToList();
                Require(pickers.Count == 1, $"{agent}: the level is one shared effort picker, found {pickers.Count}.");
                var picker = pickers[0];
                shown.Add((picker, window));
                Require(!page.GetVisualDescendants().OfType<OptionCards>().Any(cards => cards.Options.Any(option => levels.Skip(1).Contains(option.Id))),
                    $"{agent}: no cards offer the levels.");
                Require(picker.Levels.Select(level => level.Id).SequenceEqual(levels), $"{agent}: the list keeps the agent's own levels: {string.Join(",", picker.Levels.Select(level => level.Id))}.");
                Require(picker.Levels[0] is { Id: "", Label: "Default", Description.Length: > 0 }, $"{agent}: the agent's own default comes first and says what it does.");
                Require(picker.SelectedId == "" && picker.Box.SelectedItem is ComboBoxItem { Tag: "" }, $"{agent}: a fresh profile shows the default.");
                Require(picker.Box.Items.OfType<ComboBoxItem>().All(item => item.Content is string), $"{agent}: each item is one line of text.");
                var children = picker.Children.ToList();
                Require(children.Count == 4 && children[0] is TextBlock && ReferenceEquals(children[1], picker.Box) && children[2] is TextBlock && children[3] is TextBlock,
                    $"{agent}: label, box, the level's description, then the page's note.");
                var description = (TextBlock)children[2];
                Require(description.IsVisible && description.Text == picker.Levels[0].Description, $"{agent}: the default's description shows under the box.");
                Require(saves() == 0, $"{agent}: showing the page saves nothing.");

                // Keyboard: the focused box takes Down and the host gets one save with the next level.
                picker.Box.Focus();
                picker.Box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down });
                Pump();
                Require(saves() == 1 && saved() == levels[1], $"{agent}: Down picks the next level and saves it once: {saves()} saves, '{saved()}'.");
                Require(description.IsVisible == !string.IsNullOrEmpty(picker.Levels[1].Description) && description.Text == picker.Levels[1].Description,
                    $"{agent}: the description follows the selected level.");

                // A broadcast from the host shows the level and saves nothing, also for a value this list does not have.
                broadcast(levels[^1]);
                Pump();
                Require(saves() == 1 && picker.SelectedId == levels[^1] && Equals((picker.Box.SelectedItem as ComboBoxItem)?.Tag, levels[^1]), $"{agent}: a broadcast shows the level and saves nothing.");
                broadcast("turbo");
                Pump();
                Require(saves() == 1 && picker.Levels[^1] is { Id: "turbo", Description: { } kept } && kept.StartsWith("Set earlier.", StringComparison.Ordinal) &&
                    Equals((picker.Box.SelectedItem as ComboBoxItem)?.Tag, "turbo"), $"{agent}: a saved level the list lacks keeps an item of its own.");
                broadcast("");
                Pump();
                Require(saves() == 1 && picker.SelectedId == "" && picker.Levels.Select(level => level.Id).SequenceEqual(levels),
                    $"{agent}: back to the default without a save, and the extra item is gone.");
            }

            // The same look on every page: label type, box size and place, description type.
            TextBlock Label(EffortPicker picker) => (TextBlock)picker.Children[0];
            var first = shown[0].Picker;
            foreach (var (picker, _) in shown)
            {
                var label = Label(picker);
                var note = (TextBlock)picker.Children[3];
                Require(label.FontSize == 13 && label.FontWeight == FontWeight.Normal && ReferenceEquals(label.Foreground, Ui.TextBrush), $"{picker.Label}: the label is body text: {label.FontSize} {label.FontWeight}.");
                Require(note.FontSize == 12 && ReferenceEquals(note.Foreground, Ui.Muted) && note.IsVisible, $"{picker.Label}: the note is muted detail text.");
                Require(Math.Abs(picker.Box.Bounds.Width - first.Box.Bounds.Width) < 0.5 && Math.Abs(picker.Box.Bounds.Height - first.Box.Bounds.Height) < 0.5 && picker.Box.Bounds.Width > 500,
                    $"{picker.Label}: the box fills the page as on the others: {picker.Box.Bounds} versus {first.Box.Bounds}.");
                Require(Math.Abs(picker.Box.Bounds.Y - first.Box.Bounds.Y) < 0.5, $"{picker.Label}: the box sits under its label as on the others.");
            }

            if (Environment.GetEnvironmentVariable("TEREDITOR_CHECKS_KEEP") == "1") Capture(shown);
        }
        finally
        {
            foreach (var (_, window) in shown) window.Close();
        }
        Console.WriteLine("PASS agent effort pickers: Claude Code, Codex and Pi share one drop-down for the level");
    }

    // Light and dark, the list closed and open, into the checks root's artifacts, for a person to look at.
    private static void Capture(List<(EffortPicker Picker, Window Window)> shown)
    {
        var original = Ui.Theme;
        var application = Application.Current!;
        var variant = application.RequestedThemeVariant;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                application.RequestedThemeVariant = theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                foreach (var (picker, window) in shown)
                {
                    window.Background = Ui.Surface;
                    var name = picker.BoxName + "-" + theme;
                    picker.BringIntoView();
                    Dispatcher.UIThread.RunJobs();
                    using (var closed = window.CaptureRenderedFrame()) closed?.Save(CheckRoot.Artifact("effort-pickers", name + ".png"), PngBitmapEncoderOptions.Default);
                    picker.Box.IsDropDownOpen = true;
                    Dispatcher.UIThread.RunJobs();
                    using (var open = window.CaptureRenderedFrame()) open?.Save(CheckRoot.Artifact("effort-pickers", name + "-open.png"), PngBitmapEncoderOptions.Default);
                    picker.Box.IsDropDownOpen = false;
                    Dispatcher.UIThread.RunJobs();
                }
            }
        }
        finally
        {
            Ui.Apply(original);
            application.RequestedThemeVariant = variant;
        }
    }

    // Pi's pane reads again on its reload button, which shares the first row with the title and the badge.
    internal static void PiPaneHeader()
    {
        var host = new Fake<PiSettings>(new(), new PiStatus(true, "pi"));
        var panel = new PiConfigPanel(host.Context, "workspace");
        var window = new Window { Width = 260, Height = 400, Content = panel };
        window.Show();
        try
        {
            void Until(Func<bool> ready, string message)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!ready())
                {
                    Require(DateTime.UtcNow < deadline, message);
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
            int Reads(string method) { lock (host.Asked) return host.Asked.Count(asked => asked == method); }
            Until(() => Reads(PiContract.Config.Name) == 1, "The pane reads the workspace when it is shown.");
            var button = panel.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "PiRefresh");
            var heading = panel.GetVisualDescendants().OfType<StackPanel>().Single(control => control.Name == "PiHeading");
            var top = button.TranslatePoint(default, panel)!.Value;
            var row = heading.TranslatePoint(default, panel)!.Value;
            Require(top.Y < row.Y + heading.Bounds.Height && top.Y + button.Bounds.Height > row.Y && top.X >= row.X + heading.Bounds.Width && top.X + button.Bounds.Width <= 260,
                "The reload button shares the first row, at its right end.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => Reads(PiContract.Config.Name) == 2 && Reads(PiContract.Status.Name) == 2, "The reload button reads the workspace and the version again.");
            lock (host.Asked) Require(host.Asked.All(method => method == PiContract.Config.Name || method == PiContract.Status.Name), "The pane downloads nothing.");
        }
        finally { window.Close(); }
    }

    // A stand-in for the app: it holds the settings, records the methods asked for and answers each with one status or an empty snapshot.
    private sealed class Fake<TSettings> where TSettings : class
    {
        private Action<TSettings>? changed;

        internal Fake(TSettings settings, object status)
        {
            Settings = settings;
            var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
            ((PiChecks.Stub)(object)context).Handle = (method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IPluginUIContext.Settings):
                        return Settings;
                    case nameof(IPluginUIContext.OnSettings):
                        changed = (Action<TSettings>)args![0]!;
                        return Stream.Null;
                    case nameof(IPluginUIContext.UpdateSettingsAsync):
                        Saved++;
                        Settings = (TSettings)args![0]!;
                        return ValueTask.CompletedTask;
                    case nameof(IPluginUIContext.TurnOnRuntimeAsync):
                        lock (Asked) Asked.Add("runtime:" + (string)args![0]!);
                        return ValueTask.FromResult(RuntimeProblem);
                    case nameof(IPluginUIContext.RequestAsync):
                        var name = ((PluginMethodSpec)args![0]!).Name;
                        lock (Asked) Asked.Add(name);
                        var result = method.ReturnType.GetGenericArguments()[0];
                        var answer = result.IsInstanceOfType(status) ? status : new PiConfigSnapshot("/work", "/agent", "trusted", "/agent/trust.json", [], [], [], false);
                        return Activator.CreateInstance(method.ReturnType, answer);
                }
                if (method.ReturnType == typeof(Control)) return new Control();
                if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
                return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
            };
            Context = context;
        }

        internal IPluginUIContext Context { get; }
        internal TSettings Settings { get; private set; }
        internal List<string> Asked { get; } = [];
        internal int Saved { get; private set; }

        /// <summary>What turning on a runtime answers: empty when it is ready, else the sentence that says what went wrong.</summary>
        internal string RuntimeProblem { get; set; } = "";

        /// <summary>The host's settings changed, as another client or the saved choice would report it.</summary>
        internal void Change(TSettings settings)
        {
            Settings = settings;
            changed!(settings);
        }
    }
}