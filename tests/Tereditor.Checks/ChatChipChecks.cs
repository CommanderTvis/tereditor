using System.Reflection;
using System.Text.Json;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;
using Tereditor.Plugins.Acp;
using Tereditor.Plugins.Acp.UI;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Chat;
using Tereditor.Plugins.Chat.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.ClaudeCode.UI.Chat;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Pi.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

namespace Tereditor.Checks;

/// <summary>
/// The chips under a chat's input, per agent (<c>--chat-chips</c>): each agent's popup lists only the chips its chats can show, a chip it does not
/// declare never shows, and each agent keeps its own choice in its plugin's settings, which the host stores and broadcasts to every chat of
/// that agent (ACP: one choice per configured agent).
/// </summary>
internal static partial class ClaudeChatUiChecks
{
    internal static void RunChips(string root)
    {
        T(nameof(ChipsPerAgent), ChipsPerAgent);
        T(nameof(PopupsAboveTheComposer), PopupsAboveTheComposer);
        T(nameof(ChipMenuStaysPut), ChipMenuStaysPut);
        T(nameof(ChipStripsShareTheirSurface), () => ChipStripsShareTheirSurface(root));
        T(nameof(AcpChipsFollowLateAgent), AcpChipsFollowLateAgent);
        T(nameof(ChipChoiceWritesItsMemberAlone), ChipChoiceWritesItsMemberAlone);
        T(nameof(ChipChoicesInHostState), () => ChipChoicesInHostState(root));
        Console.WriteLine("PASS chat chips per agent");
    }

    // The popups above the composer (the slash menu and the Skills list) share its left and right edges and sit one gap above it, at two
    // window widths, resized while open and zoomed. The empty message is one row with the same inset on all four sides.
    private static void PopupsAboveTheComposer()
    {
        var header = new ChatHeader(ChatStatus.Idle) { Commands = [new ChatCommand("review", "Review the changes") { Source = "skill" }, new ChatCommand("compact", "Compact the conversation")] };
        var chat = new FakeChat { Header = header };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
        var view = new ChatView(new ChatEnvironment(chat, TestAgent), Workspace, Chat);
        var window = new Window { Width = 900, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window); Frame(window);
            var shell = view.GetVisualDescendants().OfType<Border>().First(border => border.Name == "ChatComposerShell");
            Rect In(Visual visual, Visual? target = null) => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(target ?? window)!.Value);
            void Settle() { for (var i = 0; i < 4; i++) Frame(window); }
            void Aligned(Control popup, string when)
            {
                var (above, box) = (In(popup), In(shell));
                Require(Math.Abs(above.Left - box.Left) <= 0.5 && Math.Abs(above.Right - box.Right) <= 0.5, $"{when}: the popup has the composer's edges ({above.Left:0.#}..{above.Right:0.#}, composer {box.Left:0.#}..{box.Right:0.#}).");
                Require(Math.Abs(box.Top - above.Bottom - ChatPopup.AnchorGap * view.Zoom) <= 0.6, $"{when}: the popup sits one gap above the composer ({box.Top - above.Bottom:0.#}).");
            }
            Thickness Insets(TextBlock text)
            {
                var (inner, outer) = (In(text, view.MenuFrame), view.MenuFrame.Bounds.Size);
                return new Thickness(inner.Left, inner.Top, outer.Width - inner.Right, outer.Height - inner.Bottom);
            }
            TextBlock MenuText(string text) => view.Menu.GetVisualDescendants().OfType<TextBlock>().First(block => block.Text == text);
            void Type(string text)
            {
                view.Input.Text = text;
                view.Input.CaretIndex = text.Length;
                E2eWorkspace.Until(() => view.MenuOpen);
                Settle();
            }
            void Empty(string when)
            {
                var insets = Insets(MenuText("NO MATCHING COMMANDS"));
                Require(Math.Abs(insets.Top - insets.Bottom) <= 0.5 && Math.Abs(insets.Left - insets.Top) <= 0.5 && Math.Abs(insets.Right - insets.Left) <= 0.5, $"{when}: the empty message has the same space on all four sides ({insets}).");
                Aligned(view.MenuFrame, when);
            }
            view.Input.Focus();
            foreach (var width in new[] { 900, 520 })
            {
                // The first width opens the menu at its size; the second also resizes it while it is open.
                window.Width = width;
                Settle();
                Type("/mcp");
                Empty($"Empty menu at {width}");
                window.Width = width + 300;
                Settle();
                Empty($"Empty menu resized from {width}");
                window.Width = width;
                Settle();
                Type("/");
                var insets = Insets(MenuText("CONTEXT"));
                Require(Math.Abs(insets.Left - insets.Top) <= 0.5, $"List at {width}: the first title is as far from the top as from the side ({insets}).");
                Aligned(view.MenuFrame, $"List at {width}");
                view.Input.Text = "";
                Settle();
            }
            view.SetZoom(1.25);
            Settle();
            Type("/mcp");
            Aligned(view.MenuFrame, "Zoomed");
            view.Input.Text = "";
            view.SetZoom(1);
            Settle();

            view.ShowSkills();
            var flyout = ChatPopup.Shown[^1];
            var panel = (Control)flyout.Content!;
            Settle();
            Aligned(panel, "Skills");
            var filter = panel.GetVisualDescendants().OfType<TextBox>().Single();
            filter.Text = "nothing matches this";
            Settle();
            var bottom = panel.Bounds.Height - In(filter, panel).Bottom;
            var side = In(filter, panel).Left;
            Require(Math.Abs(bottom - side) <= 0.5, $"With no skill, the space under the filter equals the side inset ({bottom:0.#}, {side:0.#}).");
            Aligned(panel, "Empty Skills");
            flyout.Hide();

            view.SetZoom(1.25);
            Settle();
            view.ShowSkills();
            Settle();
            Aligned((Control)ChatPopup.Shown[^1].Content!, "Zoomed Skills");
            ChatPopup.CloseAll();
        }
        finally { view.SetZoom(1); ChatPopup.CloseAll(); window.Close(); }
    }

    // The strip behind the chips has no color of its own: its pixels are the surface around it (the chat page, or the terminal's canvas), in both
    // themes, for every agent's chat. The chips keep their fill. Pictures of the footer go to the artifacts folder.
    private static void ChipStripsShareTheirSurface(string root)
    {
        var header = new ChatHeader(ChatStatus.Idle)
        {
            Model = "m",
            PermissionMode = "default",
            Cwd = "/work/project",
            Chrome = true,
            PermissionModes = [new ChatMode("default", "Ask", ""), new ChatMode("auto", "Auto", "")],
            Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 }
        };
        var original = Ui.Theme;
        var misses = new List<string>();
        void Expect(bool ok, string message) { if (!ok) misses.Add(message); }
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                foreach (var agent in new[] { TestAgent, PiChat.Agent, AcpChat.Agent })
                {
                    var chat = new FakeChat { Header = header };
                    chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
                    var choices = ChatChipChoices.InMemory();
                    _ = choices.SaveAsync(Workspace, Chat, []);
                    var view = new ChatView(new ChatEnvironment(chat, agent) { ChipChoices = choices }, Workspace, Chat);
                    var window = new Window { Width = 1000, Height = 600, Content = view, Background = Ui.Surface, RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark };
                    window.Show();
                    try
                    {
                        Frame(window); Frame(window); Frame(window);
                        var strip = view.GetVisualDescendants().OfType<WrapPanel>().Single(panel => panel.Name == "ChatChips");
                        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The chat did not render.");
                        var path = CheckRoot.Artifact("chat-footer", $"{agent.Name.Replace(' ', '-')}-{theme}.png");
                        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                        Console.WriteLine("RENDER " + path);
                        var first = strip.Children.First(child => child.IsVisible && child.Bounds.Width > 0);
                        var gap = first.TranslatePoint(new Point(first.Bounds.Width + 2, first.Bounds.Height / 2), window)!.Value;
                        var page = Pixel(frame, 2, (int)gap.Y);
                        var between = Pixel(frame, (int)gap.X, (int)gap.Y);
                        Expect(between == page, $"{agent.Name} ({theme}): the strip behind the chips is {between}, the page around it {page}.");
                        Expect(NoFill(strip.Background), $"{agent.Name} ({theme}): the chip strip has a fill of its own.");
                        var onChip = first.TranslatePoint(new Point(first.Bounds.Width / 2, 2), window)!.Value;
                        Expect(Pixel(frame, (int)onChip.X, (int)onChip.Y) != page, $"{agent.Name} ({theme}): the chips lost their own fill.");
                    }
                    finally { window.Close(); }
                }
                TerminalStripMatchesCanvas(theme, Expect);
            }
        }
        finally { Ui.Apply(original); }
        Require(misses.Count == 0, string.Join(Environment.NewLine, misses));
        Console.WriteLine("PASS chat chip strips: no color of their own in light and dark");
    }

    private static bool NoFill(Avalonia.Media.IBrush? brush) => brush is null or Avalonia.Media.ISolidColorBrush { Color.A: 0 };

    // The terminal's accessory rows (Claude Code, Codex and the environment chips all mount there) sit on the strip, which is the terminal's own canvas.
    private static void TerminalStripMatchesCanvas(string theme, Action<bool, string> Expect)
    {
        using var terminal = new Tereditor.UI.Terminal.TerminalView(_ => new FileDropChecks.RecordingTerminal(), new("/tmp", "strip-probe", "", "strip-client"));
        var window = new Window { Width = 900, Height = 400, Content = terminal, Background = Ui.Surface };
        window.Show();
        try
        {
            var row = new WrapPanel { Margin = new Thickness(8, 0) };
            row.SetValue(TerminalChips.KindsProperty, TerminalFacts.Kinds("model"));
            var chip = TerminalChips.Tag(TerminalFacts.FactChip("model", "opus", "model"), "model");
            chip.Margin = Chips.Gap;
            row.Children.Add(chip);
            terminal.Accessories.Children.Add(new ContentControl { Content = row });
            terminal.ShowChips([]);
            Frame(window); Frame(window);
            var strip = terminal.FindControl<Border>("TerminalAccessoriesStrip")!;
            var expected = ((Avalonia.Media.ISolidColorBrush)Ui.Terminal).Color;
            Expect(strip.Background is Avalonia.Media.ISolidColorBrush { Color: var color } && color == expected, $"Terminal strip ({theme}): not the terminal canvas color.");
            Expect(NoFill(row.Background), $"Terminal chip row ({theme}): the row has a fill of its own.");
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The terminal did not render.");
            var at = chip.TranslatePoint(new Point(0, chip.Bounds.Height / 2), window)!.Value;
            at = new Point(window.Width - 20, at.Y);
            var seen = Pixel(frame, (int)at.X, (int)at.Y);
            Expect(seen == (expected.R, expected.G, expected.B), $"Terminal strip ({theme}): the pixels beside the chip at {at} are {seen}, the canvas {expected}.");
        }
        finally { window.Close(); }
    }

    // The gear's popup opens by its gear and inside the window, and stays where it opened while toggles add and remove chips and so move the
    // gear: at 100% and 125% interface zoom, in a narrow and a wide chat, and with the chat's own zoom.
    private static void ChipMenuStaysPut()
    {
        var header = new ChatHeader(ChatStatus.Idle)
        {
            Model = "m",
            PermissionMode = "default",
            Cwd = "/work/project",
            Chrome = true,
            PermissionModes = [new ChatMode("default", "Ask", "")],
            Usage = new ChatUsage { Input = 1200, Output = 300, ContextTokens = 40_000, ContextWindow = 200_000 }
        };
        var moved = false;
        try
        {
            foreach (var (zoom, chatZoom) in new[] { (1.0, 1.0), (1.25, 1.0), (1.0, 1.25) })
                foreach (var width in new[] { 320, 900 })
                    moved |= Place(zoom, chatZoom, width);
        }
        finally { InterfaceZoom.Apply(Application.Current!, 1); }
        Require(moved, "At least one toggle moved the gear, so the popup had a reason to move.");
        Console.WriteLine("PASS chat chip menu: opens by its gear and inside the window at 100% and 125% zoom, 320 and 900 px, and stays put while chips are toggled");

        bool Place(double zoom, double chatZoom, int width)
        {
            var what = $"zoom {zoom}, chat zoom {chatZoom}, {width} px";
            InterfaceZoom.Apply(Application.Current!, zoom);
            var chat = new FakeChat { Header = header };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
            var choices = ChatChipChoices.InMemory();
            _ = choices.SaveAsync(Workspace, Chat, []);
            var view = new ChatView(new ChatEnvironment(chat, TestAgent) { ChipChoices = choices }, Workspace, Chat);
            var page = new LayoutTransformControl { Child = view, LayoutTransform = new Avalonia.Media.ScaleTransform(zoom, zoom) };
            var window = new Window { Width = width, Height = 700, Content = page, Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window); Frame(window); Frame(window);
                view.SetZoom(chatZoom);
                Frame(window); Frame(window);
                Rect InWindow(Visual control) => new(control.TranslatePoint(default, window)!.Value, control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), window)!.Value);
                var gear = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatChipSettings");
                void Press() => gear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Press();
                Frame(window); Frame(window); Frame(window);
                var flyout = view.ChipSettingsFlyout!;
                var list = (Control)flyout.Content!;
                var menu = InWindow(list);
                var at = InWindow(gear);
                var where = $"{what}: popup {menu}, gear {at}";
                Require(menu.Left >= -1 && menu.Top >= -1 && menu.Right <= window.ClientSize.Width + 1 && menu.Bottom <= window.ClientSize.Height + 1, "The popup stays inside the window. " + where);
                Require(at.Top - menu.Bottom is >= -0.5 and <= 8, "The popup opens over its gear. " + where);
                var gearMoved = false;
                foreach (var key in new[] { "ide", "cwd", "permission", "attach", "chrome", "usage" })
                    foreach (var on in new[] { false, true })
                    {
                        var box = list.GetLogicalDescendants().OfType<CheckBox>().SingleOrDefault(item => item.Name == "ChatChipToggle_" + key);
                        if (box is null) continue;
                        box.IsChecked = on;
                        Frame(window); Frame(window);
                        gearMoved |= Point.Distance(InWindow(gear).TopLeft, at.TopLeft) > 2;
                        var now = InWindow(list);
                        Require(flyout.IsOpen && Point.Distance(now.TopLeft, menu.TopLeft) <= 1 && Point.Distance(now.BottomRight, menu.BottomRight) <= 1,
                            $"The open popup stays put while chips are toggled. {what}, {key} {on}: {menu} against {now}");
                    }
                if (Environment.GetEnvironmentVariable("TEREDITOR_CHECKS_KEEP") == "1" && chatZoom == 1)
                    foreach (var theme in new[] { "light", "dark" })
                    {
                        var (variant, original) = (Application.Current!.RequestedThemeVariant, Ui.Theme);
                        Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                        Application.Current.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
                        Frame(window);
                        using (var frame = window.CaptureRenderedFrame())
                        {
                            var path = CheckRoot.Artifact("chat-chip-menu", $"menu-{width}-{zoom * 100}-{theme}.png");
                            frame?.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                            Console.WriteLine("RENDER " + path);
                        }
                        Ui.Apply(original); Application.Current.RequestedThemeVariant = variant;
                    }
                Press();
                Frame(window);
                Require(!flyout.IsOpen, "A second click on the gear closes its popup. " + what);
                return gearMoved;
            }
            finally { window.Close(); }
        }
    }

    private static (int R, int G, int B) Pixel(Avalonia.Media.Imaging.WriteableBitmap frame, int x, int y)
    {
        using var buffer = frame.Lock();
        var bytes = new byte[4];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address + y * buffer.RowBytes + x * 4, bytes, 0, 4);
        return buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888 ? (bytes[0], bytes[1], bytes[2]) : (bytes[2], bytes[1], bytes[0]);
    }

    private static readonly string[] PiChips = [ChatChips.Environment, ChatChips.Cwd, ChatChips.Ide, ChatChips.Attach, ChatChips.Context, ChatChips.Usage];
    private static readonly string[] AcpChips = [ChatChips.Environment, ChatChips.Cwd, ChatChips.Ide, ChatChips.Attach, ChatChips.Mode, ChatChips.Context, ChatChips.Usage];

    private static bool Shows(ChatView view, string name) => view.GetVisualDescendants().OfType<Control>().Any(control => control.Name == name && control.IsVisible);

    private static List<string> PopupToggles(ChatView view, Window window)
    {
        var gear = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ChatChipSettings");
        gear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Frame(window); Frame(window);
        var flyout = view.ChipSettingsFlyout ?? throw new InvalidOperationException("The gear opened no chip popup.");
        var names = ((Control)flyout.Content!).GetLogicalDescendants().OfType<CheckBox>().Select(box => box.Name!["ChatChipToggle_".Length..]).ToList();
        flyout.Hide();
        Frame(window);
        return names;
    }

    // A Pi or ACP chat offers toggles only for chips that can show there, and never shows Claude's launch facts or (Pi) a mode picker, even with
    // every chip turned on and a header that carries them.
    private static void ChipsPerAgent()
    {
        var header = new ChatHeader(ChatStatus.Idle)
        {
            Model = "m",
            PermissionMode = "default",
            Cwd = "/work/project",
            Chrome = true,
            PermissionModes = [new ChatMode("default", "Ask", ""), new ChatMode("auto", "Auto", "")],
            Usage = new ChatUsage { Input = 1200, Output = 300, CostUsd = 0.5, ContextTokens = 40_000, ContextWindow = 200_000 }
        };
        void Expect(ChatAgent agent, string[] offered, bool modePicker)
        {
            var chat = new FakeChat { Header = header };
            chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
            var choices = ChatChipChoices.InMemory();
            _ = choices.SaveAsync(Workspace, Chat, []);
            var view = new ChatView(new ChatEnvironment(chat, agent) { ChipChoices = choices }, Workspace, Chat);
            var window = new Window { Width = 1400, Height = 700, Content = view, Background = Ui.Surface };
            window.Show();
            try
            {
                Frame(window); Frame(window); Frame(window);
                var toggles = PopupToggles(view, window);
                Require(toggles.SequenceEqual(offered), $"{agent.Name}: the chip popup lists {string.Join(",", offered)}, not {string.Join(",", toggles)}.");
                Require(Shows(view, "TerminalAgentFact_chrome") == offered.Contains(ChatChips.Chrome),
                    $"{agent.Name}: the Chrome fact shows only where the agent declares it.");
                Require(Shows(view, "TerminalAgentFact_permission") == modePicker, $"{agent.Name}: the mode picker shows only where the agent declares it.");
                Require(Shows(view, "TerminalAgentFact_cwd") && Shows(view, "TerminalIdeContextToggle") && Shows(view, "TerminalAttachFile"), $"{agent.Name}: the declared chips the user turned on show.");
                // A chip the agent does not declare cannot be turned on.
                view.SetChipShown(ChatChips.Chrome, true);
                Frame(window);
                Require(Shows(view, "TerminalAgentFact_chrome") == offered.Contains(ChatChips.Chrome), $"{agent.Name}: an undeclared chip stays off.");
            }
            finally { window.Close(); }
        }
        Expect(TestAgent, [.. ChatChips.All], true);
        Expect(PiChat.Agent, PiChips, false);
        Expect(AcpChat.Agent, AcpChips, true);
        Console.WriteLine("PASS chat chips per agent: each popup lists only the chips its agent can show");
    }

    // An ACP chat whose agent this client does not know yet (a restored tab, or one started elsewhere) shows the defaults, asks the host, and then
    // follows that agent's own choice; a save never lands under another agent.
    private static void AcpChipsFollowLateAgent()
    {
        var settings = new AcpSettings { ChatHiddenChips = new Dictionary<string, IReadOnlyList<string>> { ["Gemini.CLI_2"] = [ChatChips.Usage], ["junie"] = [ChatChips.Environment] } };
        var asked = 0;
        var writes = new List<string>();
        var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
        ((PiChecks.Stub)(object)context).Handle = (method, args) =>
        {
            switch (method.Name)
            {
                case nameof(IPluginUIContext.Settings): return settings;
                case nameof(IPluginUIContext.UpdateSettingsAsync):
                    var written = PluginJson.SerializeToElement((System.Text.Json.Nodes.JsonObject)args![0]!);
                    writes.Add(string.Join(",", written.EnumerateObject().Select(member => member.Name)));
                    settings = settings with { ChatHiddenChips = PluginJson.Convert<AcpSettings>(written).ChatHiddenChips };
                    return ValueTask.CompletedTask;
                case nameof(IPluginUIContext.RequestAsync):
                    Interlocked.Increment(ref asked);
                    return Activator.CreateInstance(method.ReturnType, new AcpChatAgents(new Dictionary<string, string> { [Chat] = "Gemini.CLI_2" }));
            }
            if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
            return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
        };
        var icons = new AcpTabIcons();
        var agent = AcpChat.For(new AcpChipChoices(context, icons));
        var header = new ChatHeader(ChatStatus.Idle) { Model = "m", Cwd = "/work/project", Usage = new ChatUsage { Input = 1200, Output = 300 } };
        var chat = new FakeChat { Header = header };
        chat.Snapshot.Add(new ChatHeaderPush(Workspace, Chat, header));
        var view = new ChatView(new ChatEnvironment(chat, agent) { ChipChoices = agent.ChipChoices! }, Workspace, Chat);
        var window = new Window { Width = 1400, Height = 700, Content = view, Background = Ui.Surface };
        window.Show();
        try
        {
            Frame(window);
            E2eWorkspace.Until(() => icons.AgentOf(Workspace, Chat) == "Gemini.CLI_2");
            Frame(window); Frame(window);
            Require(asked == 1, $"The chat asked the host for its agent once ({asked}).");
            Require(Shows(view, "TerminalAgentFact_cwd") && !view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Name == "ChatHint" && text.IsVisible),
                "Once the host names the agent, the chat follows that agent's choice (gemini shows the folder and hides the spending).");
            view.SetChipShown(ChatChips.Ide, false);
            Frame(window);
            Require(settings.ChatHiddenChips["Gemini.CLI_2"].SequenceEqual([ChatChips.Usage, ChatChips.Ide]) && settings.ChatHiddenChips["junie"].SequenceEqual([ChatChips.Environment]),
                "A toggle changes that agent's choice and keeps the other agent's.");
            Require(writes.SequenceEqual([ChatChips.SettingsMember]), $"A toggle writes the chip member alone: {string.Join(" / ", writes)}.");
            Require(!Shows(view, "TerminalIdeContextToggle"), "The toggle applies at once.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS ACP chips: a chat whose agent arrives late follows that agent's choice");
    }

    // A Claude or Pi toggle sends only the chip member, so it cannot put back another client's older command, model or mode.
    private static void ChipChoiceWritesItsMemberAlone()
    {
        _ = ClaudeCodeContract.Contract; _ = PiContract.Contract;
        static List<string> Writes<TSettings>(TSettings settings, Func<IPluginUIContext, ChatAgent> agent) where TSettings : class
        {
            var writes = new List<string>();
            var context = DispatchProxy.Create<IPluginUIContext, PiChecks.Stub>();
            ((PiChecks.Stub)(object)context).Handle = (method, args) =>
            {
                switch (method.Name)
                {
                    case nameof(IPluginUIContext.Settings): return settings;
                    case nameof(IPluginUIContext.UpdateSettingsAsync):
                        var written = PluginJson.SerializeToElement((System.Text.Json.Nodes.JsonObject)args![0]!);
                        writes.Add(string.Join(",", written.EnumerateObject().Select(member => member.Name + "=" + member.Value.GetRawText())));
                        return ValueTask.CompletedTask;
                }
                if (method.ReturnType == typeof(IDisposable)) return Stream.Null;
                return method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
            };
            agent(context).ChipChoices!.SaveAsync(Workspace, Chat, [ChatChips.Usage]).GetAwaiter().GetResult();
            return writes;
        }
        var expected = $"{ChatChips.SettingsMember}=[\"{ChatChips.Usage}\"]";
        var claude = Writes(new ClaudeCodeSettings { Command = "/opt/claude", Model = "opus" }, ClaudeChat.Agent);
        var pi = Writes(new PiSettings { Command = "/opt/pi", Model = "anthropic/x" }, PiChat.For);
        Require(claude.SequenceEqual([expected]) && pi.SequenceEqual([expected]), $"A toggle writes the chip member alone: Claude {string.Join(" / ", claude)}, Pi {string.Join(" / ", pi)}.");
        Console.WriteLine("PASS chat chips: a toggle writes the chip member alone");
    }

    // The choices live in each agent plugin's settings in host state: a toggle in a Pi chat changes Pi's namespace alone and reaches another open
    // Pi chat through the host's broadcast; Claude and each ACP agent keep their own.
    private static void ChipChoicesInHostState(string root)
    {
        _ = ClaudeCodeContract.Contract; _ = PiContract.Contract; _ = AcpContract.Contract;
        using var app = new E2eWorkspace(Path.Combine(root, "chat-chips"), openFiles: false);
        var loader = app.Workbench.PluginLoader!;
        PluginUIContext Context(string id)
        {
            var entry = loader.Registry.Entry(id) ?? throw new InvalidOperationException($"No roster entry for {id}.");
            return new PluginUIContext(loader, entry, new PluginActivation(entry));
        }
        var claude = Context(ClaudeCodeContract.Id);
        var pi = Context(PiManifest.Id);
        var acp = Context(AcpManifest.Id);
        JsonElement? Space(string id) => app.Workbench.State.Current.PluginSettings.TryGetValue(id, out var space) ? space : null;
        bool Holds(string id, string member) => Space(id) is { ValueKind: JsonValueKind.Object } space && space.TryGetProperty(member, out _);
        string[]? Stored(string id) => Space(id) is { ValueKind: JsonValueKind.Object } space && space.TryGetProperty("chatHiddenChips", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(item => item.GetString()!)] : null;
        var commandBefore = claude.Settings<ClaudeCodeSettings>().Command;
        // Pi and ACP run, so the host checks each write against the plugin's settings type as it does in a real chat; ACP's host knows no chats here.
        _ = app.Workbench.State.ChangeAsync(Tereditor.Host.Abstractions.HostStateChange.PluginEnabled(PiManifest.Id, true), Tereditor.Host.Abstractions.HostStateChange.PluginEnabled(AcpManifest.Id, true));
        E2eWorkspace.Until(() => app.Workbench.PluginRegistry.Active.Contains(PiManifest.Id) && app.Workbench.PluginRegistry.Active.Contains(AcpManifest.Id));

        var icons = new AcpTabIcons();
        icons.SetAgent(app.Root, "acp-junie", "junie");
        icons.SetAgent(app.Root, "acp-gemini", "Gemini.CLI_2");
        var notes = new List<string>();
        var header = new ChatHeader(ChatStatus.Idle) { Model = "m", PermissionMode = "default", Cwd = app.Root, Usage = new ChatUsage { Input = 1200, Output = 300 } };
        ChatView View(IPluginUIContext context, ChatAgent agent, string chatId)
        {
            var chat = new FakeChat { Header = header };
            chat.Snapshot.Add(new ChatHeaderPush(app.Root, chatId, header));
            var env = ChatDocuments.Environment(context, chat, agent, (_, _) => Task.FromResult(""), app.Root, new ChatDocuments.SelectionSource()) with
            {
                Notify = (_, title, text) => notes.Add(title + ": " + text)
            };
            return new ChatView(env, app.Root, chatId);
        }
        var piOne = View(pi, PiChat.For(pi), "pi-1");
        var piTwo = View(pi, PiChat.For(pi), "pi-2");
        var claudeView = View(claude, ClaudeChat.Agent(claude), "claude-1");
        var acpAgent = AcpChat.For(new AcpChipChoices(acp, icons));
        var junie = View(acp, acpAgent, "acp-junie");
        var gemini = View(acp, acpAgent, "acp-gemini");
        var stranger = View(acp, acpAgent, "acp-unknown");
        var panel = new StackPanel();
        foreach (var view in new[] { piOne, piTwo, claudeView, junie, gemini, stranger }) panel.Children.Add(view);
        var window = new Window { Width = 1400, Height = 2400, Content = new ScrollViewer { Content = panel }, Background = Ui.Surface };
        window.Show();
        try
        {
            void Pump() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Pump();
            Require(new[] { piOne, piTwo, claudeView, junie, gemini, stranger }.All(view => !Shows(view, "TerminalAgentFact_cwd")), "Every agent starts from the defaults: no folder chip.");

            piOne.SetChipShown(ChatChips.Cwd, true);
            E2eWorkspace.Until(() => Stored(PiManifest.Id) is { } hidden && !hidden.Contains(ChatChips.Cwd));
            E2eWorkspace.Until(() => Shows(piTwo, "TerminalAgentFact_cwd"));
            Require(Shows(piOne, "TerminalAgentFact_cwd"), "The Pi chat that toggled shows its folder chip.");
            Require(!Holds(ClaudeCodeContract.Id, "chatHiddenChips") && !Shows(claudeView, "TerminalAgentFact_cwd"), "A Pi toggle leaves Claude's choice alone.");

            claudeView.SetChipShown(ChatChips.Chrome, false);
            claudeView.SetChipShown(ChatChips.Usage, true);
            E2eWorkspace.Until(() => Stored(ClaudeCodeContract.Id) is { } hidden && hidden.Contains(ChatChips.Chrome) && !hidden.Contains(ChatChips.Usage));
            Require(claude.Settings<ClaudeCodeSettings>().Command == commandBefore, "A Claude toggle keeps the Claude settings it did not touch.");
            Require(Stored(PiManifest.Id) is { } piHidden && !piHidden.Contains(ChatChips.Chrome) && piHidden.Contains(ChatChips.Usage), "A Claude toggle leaves Pi's choice alone.");

            junie.SetChipShown(ChatChips.Cwd, true);
            E2eWorkspace.Until(() => acp.Settings<AcpSettings>().ChatHiddenChips.TryGetValue("junie", out var hidden) && !hidden.Contains(ChatChips.Cwd));
            Pump();
            Require(Shows(junie, "TerminalAgentFact_cwd") && !Shows(gemini, "TerminalAgentFact_cwd"), "Each ACP agent keeps its own choice.");
            Require(!acp.Settings<AcpSettings>().ChatHiddenChips.ContainsKey("Gemini.CLI_2"), "Gemini's choice stays unset.");

            // The host does not know this chat's agent, so the save is refused rather than stored under another agent.
            stranger.SetChipShown(ChatChips.Cwd, true);
            E2eWorkspace.Until(() => notes.Count > 0);
            Require(notes[0].StartsWith("Couldn't save the chip choice", StringComparison.Ordinal) && acp.Settings<AcpSettings>().ChatHiddenChips.Keys.SequenceEqual(["junie"]),
                $"A chat with no known agent saves nothing: {string.Join(" / ", notes)}.");
            Pump();
            Require(!Shows(stranger, "TerminalAgentFact_cwd"), "The refused choice does not show.");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS chat chips in host state: one choice per agent, applied on the broadcast");
    }
}