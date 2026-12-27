using System.Net;
using System.Text.Json;
using System.Threading.Channels;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.Host;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.Blueprint;
using Tereditor.Plugins.Blueprint.Host;
using Tereditor.Plugins.UI.Kit.Markdown;

using static Tereditor.Checks.E2E.E2eWorkspace;
using static Tereditor.Checks.E2E.WorkspaceFixture;

namespace Tereditor.Checks;

internal static class BlueprintChecks
{
    /// <summary>A plan with one single and one multiple choice, its words as tereditor writes them.</summary>
    internal const string Document = """
        ```yaml
        surfaceId: plan
        components:
          - id: language
            component: ChoicePicker
            label: Language
            options:
              - {label: Python — most conventional, value: python}
              - {label: Haskell — strongest types, value: haskell}
            value: {"@path": /language}
          - id: deploy_as
            component: ChoicePicker
            label: Deploy as
            variant: multipleSelection
            options:
              - {label: Docker image — most portable, value: docker}
              - {label: Nix flake — most reproducible, value: nix}
            value: {"@path": /deploy_as}
        dataModel:
          language: [python]   # the author's pick
          deploy_as: [docker]
        ```

        Intro.

        <!-- A2UI object ref language

        Language: choice between
        Python — most conventional,
        Haskell — strongest types
        Chosen: Python — most conventional
        -->

        <!-- A2UI object ref deploy_as

        Deploy as: any of
        Docker image — most portable,
        Nix flake — most reproducible
        Chosen: Docker image — most portable
        -->

        """;

    private static string WithIntro(string intro) => Document.Replace("Intro.", intro, StringComparison.Ordinal);

    private static void WriteFile(string project, string text) => File.WriteAllText(Path.Combine(project, BlueprintContract.File), text);
    private static string ReadFile(string project) => File.ReadAllText(Path.Combine(project, BlueprintContract.File));

    private static UserControl[] Components(UserControl pane) => [.. pane.GetLogicalDescendants().OfType<UserControl>().Where(control => control.Name == "BlueprintComponent")];
    private static ToggleButton[] Options(UserControl pane, string component) =>
        [.. Components(pane).Where(view => Equals(view.Tag, component)).SelectMany(view => view.GetLogicalDescendants().OfType<ToggleButton>()).Where(button => button.Classes.Contains("a2ui-option"))];

    private static string Yaml(string components, string data) => $"```yaml\nsurfaceId: plan\ncomponents:\n{components}dataModel:\n{data}```\n\n";

    /// <summary>The companion at 160 to 700 px: text wraps instead of trimming, the toolbar wraps onto lines, nothing is clipped or scrolls sideways.</summary>
    private static void Narrow(E2eWorkspace app, UserControl pane, string project)
    {
        var longText = string.Concat(Enumerable.Repeat("Declarative flow definitions run by a small generic engine. ", 4))[..200];
        WriteFile(project, Yaml($"  - {{id: generality, component: ChoicePicker, label: Generality, options: [{{label: {longText}, value: a}}, {{label: Short, value: b}}], value: {{\"@path\": /g}}}}\n", "  g: [a]\n") + "Intro.\n\n<!-- A2UI object ref generality -->\n");
        Until(() => Options(pane, "generality").Length == 2);
        var scroll = pane.GetLogicalDescendants().OfType<StackPanel>().First(panel => panel.Name == "Document").GetLogicalAncestors().OfType<ScrollViewer>().First();
        foreach (var width in new double[] { 160, 220, 320, 480, 700 })
        {
            var previous = pane.Width; pane.Width = width; pane.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            app.Window.UpdateLayout(); pane.UpdateLayout();
            foreach (var block in pane.GetLogicalDescendants().OfType<TextBlock>().Where(block => block.IsEffectivelyVisible && block is not SelectableTextBlock && block.Name is "Brief" or "Phase" or "EditCount" or "ChangeCount"))
                Require(block.TextTrimming == TextTrimming.None && block.TextWrapping == TextWrapping.Wrap, $"Blueprint text {block.Name} trims at {width} px.");
            foreach (var button in pane.GetLogicalDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible && button.Name is "Raw" or "OutlineToggle" or "Confirm" or "Discard"))
            {
                var box = button.TranslatePoint(default, pane)!.Value;
                Require(box.X >= -0.5 && box.X + button.Bounds.Width <= width + 0.5, $"Button {button.Name} leaves the pane at {width} px ({box.X}, {button.Bounds.Width}).");
            }
            foreach (var block in pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Where(block => block.IsEffectivelyVisible))
                Require(block.TranslatePoint(default, pane)!.Value.X + block.Bounds.Width <= width + 0.5, $"“{block.Text}” runs past the pane at {width} px.");
            var words = Options(pane, "generality")[0].GetLogicalDescendants().OfType<SelectableTextBlock>().Single();
            Require(words.Bounds.Height > words.FontSize * 2.5 && words.Bounds.Width >= width * 0.4, $"A long option wraps and uses the row at {width} px ({words.Bounds}).");
            Require(scroll.Extent.Width <= scroll.Viewport.Width + 0.5, $"Blueprint scrolls sideways at {width} px (extent {scroll.Extent.Width}, viewport {scroll.Viewport.Width}).");
            pane.Width = previous;
        }
        WriteFile(project, Document);
        Until(() => Components(pane).Length == 2 && Options(pane, "deploy_as").Length == 2);
        app.Window.UpdateLayout();
        Console.WriteLine("PASS Blueprint wraps its text and toolbar at 160 to 700 px");
    }

    private const string FourOptions = """
          - id: signatures
            component: ChoicePicker
            label: Signature_algorithms
            variant: multipleSelection
            options:
              - {label: "Ed25519 — small, fast keys that are hard to misuse and widely supported by modern tools", value: ed}
              - {label: ECDSA P-256 — needed for older hardware tokens, value: ec}
              - {label: RSA 3072 — works almost everywhere, value: rsa}
              - {label: ML-DSA — resists future quantum attacks but support is still new, value: ml}
            value: {"@path": /signatures}

        """;

    /// <summary>Mod+F opens the shared find bar over a Blueprint document, from a text field too: it counts, steps, marks and scrolls to matches in option text, and Escape gives focus back.</summary>
    private static void Find(E2eWorkspace app, UserControl pane, string project)
    {
        var filler = string.Join("\n\n", Enumerable.Range(0, 40).Select(index => $"Passage {index} is plain filler text for the page."));
        WriteFile(project, Yaml(FourOptions + "  - {id: owner, component: TextField, label: Owner, value: {\"@path\": /owner}}\n", "  signatures: [ed, ml]\n  owner: Ada\n") + filler + "\n\n<!-- A2UI object ref signatures -->\n\n<!-- A2UI object ref owner -->\n");
        Until(() => Options(pane, "signatures").Length == 4);
        app.Window.UpdateLayout(); pane.UpdateLayout();
        var scroll = pane.GetLogicalDescendants().OfType<StackPanel>().First(panel => panel.Name == "Document").GetLogicalAncestors().OfType<ScrollViewer>().First();
        var bar = pane.GetLogicalDescendants().OfType<Tereditor.Plugins.UI.Kit.FindBar>().Single();
        var input = bar.GetLogicalDescendants().OfType<TextBox>().Single();
        var count = bar.GetLogicalDescendants().OfType<TextBlock>().Single(block => block.Name == "FindCount");
        void Type(string text) { input.Text = text; Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        Require(!bar.IsVisible, "The Blueprint find bar starts closed.");
        var first = Options(pane, "signatures")[0];
        Require(first.Focus(), "A Blueprint option takes focus.");
        Press(first, Key.F, RawInputModifiers.Control);
        Require(bar.IsVisible && input.IsFocused, "Mod+F opens the Blueprint find bar and focuses its field.");
        Type("support");
        string Selected() => string.Concat(pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Select(block => block.SelectedText));
        Require(count.Text == "1/2" && Selected() == "support", $"Find counts the matches in option text and marks the first: {count.Text}, '{Selected()}'.");
        var marked = () => pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(block => block.SelectedText.Length > 0);
        Require(marked().Text!.Contains("widely supported", StringComparison.Ordinal), "The first match is in the first option.");
        Press(input, Key.Enter);
        app.Window.UpdateLayout();
        Require(count.Text == "2/2" && marked().Text!.Contains("support is still new", StringComparison.Ordinal), "Enter steps to the next match.");
        var top = marked().TranslatePoint(default, scroll)!.Value.Y;
        Require(scroll.Offset.Y > 0 && top >= 0 && top + marked().Bounds.Height <= scroll.Viewport.Height + 1, $"Find scrolls the match into view (offset {scroll.Offset.Y}, top {top}, viewport {scroll.Viewport.Height}).");
        Press(input, Key.Enter, RawInputModifiers.Shift);
        Require(count.Text == "1/2", "Shift+Enter steps back.");
        Press(input, Key.G, RawInputModifiers.Control);
        Require(count.Text == "2/2", "Mod+G steps to the next match.");
        Press(input, Key.G, RawInputModifiers.Control | RawInputModifiers.Shift);
        Require(count.Text == "1/2", "Mod+Shift+G steps back.");
        Type("Signature_");
        Require(count.Text == "1/1" && marked().Text == "Signature_algorithms", $"Find also matches a component's label: {count.Text}, '{Selected()}'.");
        Type("zzz");
        Require(count.Text == "0/0" && bar.Missed && Selected().Length == 0, "A query with no match shows 0/0 and marks nothing.");
        Press(input, Key.Escape);
        Require(!bar.IsVisible && ReferenceEquals(app.Window.FocusManager?.GetFocusedElement(), first), "Escape closes find and returns focus to where it was.");
        var field = Components(pane).Single(view => Equals(view.Tag, "owner")).GetLogicalDescendants().OfType<TextBox>().Single();
        Require(field.Focus(), "A Blueprint text field takes focus.");
        Press(field, Key.F, RawInputModifiers.Control);
        Require(bar.IsVisible && input.IsFocused, "Mod+F inside a Blueprint text field opens the document find.");
        Press(input, Key.Escape);
        WriteFile(project, Document);
        Until(() => Components(pane).Length == 2 && Options(pane, "deploy_as").Length == 2);
        Console.WriteLine("PASS Blueprint find: Mod+F opens the shared bar, finds option text, steps, scrolls, marks and Escape closes");
    }

    /// <summary>Every catalog component shows live in the pane, values reach the file, and nothing loads from the web without a click. The Visualize plugin is off.</summary>
    private static void Gallery(E2eWorkspace app, UserControl pane, string project)
    {
        Require(!app.Workbench.PluginRegistry.Active.Contains("visualize"), "The Visualize plugin is off in this check.");
        WriteFile(project, BlueprintFormatChecks.Everything() + "\n![web](https://example.invalid/picture.png)\n");
        Until(() => Components(pane).Length == BlueprintFormatChecks.Kinds.Length);
        app.Window.UpdateLayout();
        foreach (var view in Components(pane))
        {
            Require(view.GetLogicalDescendants().OfType<Tereditor.A2ui.Avalonia.A2uiSurfaceView>().Count() == 1, $"{view.Tag} shows live.");
            Require(!view.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Classes.Contains("a2ui-placeholder") && block.IsEffectivelyVisible), $"{view.Tag} shows no placeholder.");
        }
        Require(pane.GetLogicalDescendants().OfType<Button>().Any(button => button.Name == "MarkdownWebImage"), "A web image in the text waits for a click.");
        Require(Components(pane).Single(view => Equals(view.Tag, "photo")).GetLogicalDescendants().OfType<Button>().Any(button => Equals(button.Content, "Load image")), "A web image in a component waits for a click.");

        T In<T>(string component) where T : Control => Components(pane).Single(view => Equals(view.Tag, component)).GetLogicalDescendants().OfType<T>().First();
        var before = ReadFile(project);
        // Text waits until the user leaves the field; the field keeps its text and focus while the file and the state change.
        var box = In<TextBox>("project");
        Require(box.Focus(), "The text field takes focus.");
        box.Text = "Clinic: north";
        Require(ReadFile(project) == before, "Typing alone does not write the file.");
        Require(In<Slider>("budget").Focus(), "The slider takes focus.");
        Until(() => ReadFile(project).Contains("Project: text field, Clinic: north", StringComparison.Ordinal));
        Require(ReadFile(project) == before.Replace("  project: Clinic\n", "  project: \"Clinic: north\"\n", StringComparison.Ordinal).Replace("Project: text field, Clinic\n", "Project: text field, Clinic: north\n", StringComparison.Ordinal), "Text changes its value and its words only.");
        In<Slider>("budget").Value = 7;
        app.Click(In<CheckBox>("docker"));
        Until(() => ReadFile(project).Contains("Docker: checkbox, not checked", StringComparison.Ordinal) && ReadFile(project).Contains("  budget: 7\n", StringComparison.Ordinal));
        In<CalendarDatePicker>("launch").SelectedDate = new DateTime(2027, 4, 2);
        In<TextBox>("project").Focus();
        Until(() => ReadFile(project).Contains("  launch: 2027-04-02\n", StringComparison.Ordinal) && ReadFile(project).Contains("Launch: date, 2027-04-02", StringComparison.Ordinal));
        Require(ReferenceEquals(box, In<TextBox>("project")) && box.Text == "Clinic: north", "The field is the same control after every update.");

        // A press on the words of a button or of a dialog's trigger works them, once, with mouse and touch.
        foreach (var touch in new[] { false, true })
        {
            var clicks = 0;
            void Count(object? sender, Avalonia.Interactivity.RoutedEventArgs args) => clicks++;
            var save = In<Button>("save");
            save.Click += Count;
            save.BringIntoView();
            Settle();
            A2uiRenderChecks.Press(app.Window, A2uiRenderChecks.Words(save, "Leaf A"), touch);
            Require(clicks == 1, $"A press on the button's label fires it once ({(touch ? "touch" : "mouse")}), got {clicks}.");
            save.Click -= Count;
            var ask = In<Tereditor.A2ui.Avalonia.A2uiSurfaceView>("ask");
            ask.BringIntoView();
            Settle();
            bool Shows() => ask.GetVisualDescendants().OfType<Button>().Any(button => button.Classes.Contains("a2ui-modal-close") && button.IsEffectivelyVisible);
            A2uiRenderChecks.Press(app.Window, A2uiRenderChecks.Words(ask, "Leaf A"), touch);
            Require(Shows(), $"A press on the trigger's words opens the dialog ({(touch ? "touch" : "mouse")}).");
            ask.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("a2ui-modal-close")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle();
            Require(!Shows(), "The dialog closes.");
        }

        // A rewrite by the agent does not take back what the user is typing.
        box.Text = "Clinic: north and south";
        WriteFile(project, ReadFile(project).Replace("Last words.", "Words of the agent.", StringComparison.Ordinal));
        Until(() => PaneText(pane).Contains("Words of the agent.", StringComparison.Ordinal));
        Require(box.Text == "Clinic: north and south", "An update from the file keeps the text being typed: " + box.Text);
        In<Slider>("budget").Focus();
        Until(() => ReadFile(project).Contains("Project: text field, Clinic: north and south", StringComparison.Ordinal));
        Require(ReadFile(project).Contains("Words of the agent.", StringComparison.Ordinal), "The agent's words stay in the file.");

        // A tree that cannot be read says so once, and the text still shows.
        WriteFile(project, ReadFile(project).Replace("surfaceId: everything", "surfaceId: [", StringComparison.Ordinal));
        Until(() => pane.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "TreeProblem").IsVisible);
        Require(PaneText(pane).Contains("Words of the agent.", StringComparison.Ordinal) && Components(pane).All(view => !view.GetLogicalDescendants().OfType<Tereditor.A2ui.Avalonia.A2uiSurfaceView>().Any()), "The text shows without the components.");
        WriteFile(project, Document);
        Until(() => Components(pane).Length == 2 && Options(pane, "deploy_as").Length == 2);
        Console.WriteLine("PASS Blueprint shows every A2UI component without the Visualize plugin, writes values back and keeps text being typed");
    }

    /// <summary>A realistic plan in the pane, light, dark and narrow, as PNGs in the check artifacts. Set TEREDITOR_BLUEPRINT_SHOTS to write them to a folder.</summary>
    private static void Shots(E2eWorkspace app, UserControl pane, string project)
    {
        WriteFile(project, RichPlan);
        Until(() => Components(pane).Length == 6);
        Require(BlueprintFormat.Read(RichPlan) is { Notes.Count: 0 }, "The rich plan is valid: " + string.Join("\n", BlueprintFormat.Read(RichPlan).Notes));
        var original = Tereditor.Plugins.UI.Kit.Ui.Theme;
        var folder = Environment.GetEnvironmentVariable("TEREDITOR_BLUEPRINT_SHOTS");
        if (folder is not null) Directory.CreateDirectory(folder);
        var scroll = pane.GetLogicalDescendants().OfType<StackPanel>().First(panel => panel.Name == "Document").GetLogicalAncestors().OfType<ScrollViewer>().First();
        var (windowWidth, windowHeight, variant) = (app.Window.Width, app.Window.Height, app.Window.RequestedThemeVariant);
        (app.Window.Width, app.Window.Height) = (3000, 1000);
        // A fixed theme of the window, so its own controls follow it like in the app.
        var (mode, chosen) = (app.Window.Preferences.ThemeMode, app.Window.Preferences.Theme);
        app.Window.Preferences.ThemeMode = "fixed";
        foreach (var (theme, width) in new[] { ("light", 700.0), ("dark", 700.0), ("light", 260.0) })
        {
            app.Window.Preferences.Theme = theme;
            app.Window.RequestedThemeVariant = theme == "light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
            Tereditor.Plugins.UI.Kit.Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
            var previous = pane.Width; pane.Width = width; pane.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            for (var page = 0; page < 3; page++)
            {
                scroll.Offset = new Vector(0, page * scroll.Viewport.Height * 0.9);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                app.Window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                using var capture = app.Window.CaptureRenderedFrame()!;
                var room = pane.GetVisualAncestors().OfType<Control>().Min(ancestor => ancestor.TranslatePoint(new(ancestor.Bounds.Width, 0), app.Window)!.Value.X) - pane.TranslatePoint(default, app.Window)!.Value.X;
                Require(pane.Bounds.Width >= width - 1 && room >= width, $"The plan shows whole at {width} px: it has {room} px.");
                var name = $"blueprint-plan-{theme}-{width}-{page + 1}.png";
                capture.Save(folder is null ? CheckRoot.Artifact("blueprint-plan", name) : Path.Combine(folder, name), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            }
            pane.Width = previous;
        }
        (app.Window.Preferences.ThemeMode, app.Window.Preferences.Theme) = (mode, chosen);
        Tereditor.Plugins.UI.Kit.Ui.Apply(original);
        (app.Window.Width, app.Window.Height, app.Window.RequestedThemeVariant) = (windowWidth, windowHeight, variant);
        WriteFile(project, Document);
        Until(() => Components(pane).Length == 2 && Options(pane, "deploy_as").Length == 2);
    }

    /// <summary>The Markdown preview of the file outside Blueprint: the tree is a closed line, the comments do not show, and other YAML blocks stay open.</summary>
    private static void Preview()
    {
        static MarkdownPreview Show(string text)
        {
            var preview = new MarkdownPreview(text, "BLUEPRINT.md", new MarkdownContext((_, _) => ValueTask.FromResult<byte[]?>(null), (_, _) => { }, 14, 100, true));
            var window = new Window { Width = 600, Height = 500, Content = preview };
            window.Show();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            return preview;
        }
        // A hidden body never builds its visual tree, so its text is judged by the parents it was given.
        static string Shown(MarkdownPreview preview) => string.Join("\n", preview.GetLogicalDescendants().OfType<TextBlock>().Where(block => block.GetLogicalAncestors().OfType<Control>().All(parent => parent.IsVisible))
            .Select(block => block.Inlines is { Count: > 0 } inlines ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text)) : block.Text));
        static void Close(MarkdownPreview preview) { var window = (Window)TopLevel.GetTopLevel(preview)!; preview.Dispose(); window.Close(); }

        var plan = Show(Document);
        Require(Shown(plan) is var closed && closed.Contains("Components and values (YAML)", StringComparison.Ordinal) && closed.Contains("Intro.", StringComparison.Ordinal), "The preview shows the text and one line for the tree: " + closed);
        Require(!closed.Contains("surfaceId", StringComparison.Ordinal) && !closed.Contains("A2UI object ref", StringComparison.Ordinal) && !closed.Contains("choice between", StringComparison.Ordinal), "The preview hides the tree and the comments: " + closed);
        plan.GetLogicalDescendants().OfType<Button>().Single(button => button.Classes.Contains("html-summary")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Require(Shown(plan).Contains("surfaceId: plan", StringComparison.Ordinal), "A click opens the tree.");
        Close(plan);

        var other = Show("```yaml\nname: build\n```\n\nText.\n");
        Require(Shown(other).Contains("name: build", StringComparison.Ordinal), "Another YAML block at the top stays open.");
        Close(other);
        var later = Show("Text.\n\n" + Document);
        Require(Shown(later).Contains("surfaceId: plan", StringComparison.Ordinal), "Only the first block of a file is its tree.");
        Close(later);
        Console.WriteLine("PASS Blueprint in the Markdown preview: the tree is closed, the comments are hidden, other YAML blocks are unchanged");
    }

    private static readonly string RichPlan = BlueprintFormat.Describe(BlueprintFormat.Read("""
        ```yaml
        surfaceId: clinic_booking
        components:
          - id: database
            component: ChoicePicker
            label: Database
            options:
              - {label: SQLite — zero setup, value: sqlite}
              - {label: Postgres — concurrent writers, value: postgres}
              - {label: DynamoDB — cheapest at idle, value: dynamo}
            value: {"@path": /database}
          - {id: rollout, component: Card, child: rollout_fields}
          - {id: rollout_fields, component: Column, children: [rollout_title, regions, reminders, clinics]}
          - {id: rollout_title, component: Text, text: "**First rollout**"}
          - id: regions
            component: ChoicePicker
            label: First regions
            variant: multipleSelection
            options:
              - {label: Europe — our first clinics, value: eu}
              - {label: North America — needs HIPAA first, value: na}
            value: {"@path": /regions}
          - {id: reminders, component: CheckBox, label: Send reminders by text message, value: {"@path": /reminders}}
          - {id: clinics, component: Slider, label: Clinics in the pilot, min: 1, max: 20, value: {"@path": /clinics}}
          - id: hosting
            component: Tabs
            tabs:
              - {title: Costs, child: costs}
              - {title: Risks, child: risks}
          - {id: costs, component: Text, text: "| Part | Monthly |\n| --- | --- |\n| Server | $40 |\n| Messages | $15 |"}
          - {id: risks, component: Text, text: One server is one point of failure.}
          - {id: launch, component: Row, children: [launch_date, owner]}
          - {id: launch_date, component: DateTimeInput, label: Launch, enableDate: true, value: {"@path": /launch}}
          - {id: owner, component: TextField, label: Owner, value: {"@path": /owner}, weight: 1}
          - {id: logo, component: Image, url: https://example.com/logo.png, description: Clinic logo}
          - {id: approve, component: Button, variant: primary, child: approve_label, action: {event: {name: approve_plan, context: {database: {"@path": /database}}}}}
          - {id: approve_label, component: Text, text: Approve this plan}
        dataModel:
          database: [sqlite]
          regions: [eu]
          reminders: true
          clinics: 5
          launch: 2027-03-01
          owner: Ada
        ```

        # Clinic booking

        ## Goal

        Small clinics take bookings online instead of by phone. Patients pick a time, and the clinic confirms it with one click.

        ## Decisions

        One server runs everything, so the database runs on it too.

        <!-- A2UI object ref database -->

        We start where our first clinics are.

        <!-- A2UI object ref rollout -->

        > [!NOTE]
        > Prices are from the provider's public list.

        <!-- A2UI object ref hosting -->

        ## Launch

        The date depends on the pilot.

        <!-- A2UI object ref launch -->

        <!-- A2UI object ref logo -->

        <!-- A2UI object ref approve -->

        """)).Text;

    // A change is typed into the author's terminal only while its agent waits at an empty prompt.
    private sealed class Author(string workspace) : IAgentPromptTarget
    {
        public string WorkspaceId => workspace;
        public string TabKey => "blueprint-author";
        public string AgentName => "Claude Code";
        public bool Serves => true;
        public AgentInputStatus Status { get; set; } = AgentInputStatus.Dialog;
        public bool QueuesWhileBusy => false;
        public List<string> Sent { get; } = [];
        public Task<PromptState> ReadPromptAsync() => Task.FromResult(PromptState.Empty);
        public IDisposable HoldInput() => new MemoryStream();
        public Task SubmitAsync(string text) { Sent.Add(text); return Task.CompletedTask; }
        public void Insert(string text, bool afterDraft) => throw new InvalidOperationException("Nothing is left unsent in an idle agent's prompt.");
    }

    private static void Delivery(E2eWorkspace app, UserControl pane, string project)
    {
        var author = new Author(app.Root);
        using var registered = AgentPrompts.Register(author);
        TextBlock Note() => pane.GetLogicalDescendants().OfType<TextBlock>().Single(block => block.Name == "DeliveryNote");
        app.Click(Options(pane, "language")[1]);
        Until(() => ReadFile(project).Contains("  language: [haskell]", StringComparison.Ordinal) && Note().IsEffectivelyVisible);
        Require(author.Sent.Count == 0 && Note().Text == "Claude Code is asking you something. It hears of your change after you answer.", $"A change waits while the agent shows a dialog: {Note().Text}");
        author.Status = AgentInputStatus.Busy;
        Until(() => Note().Text == "Claude Code is working. It hears of your change when it is done.");
        Require(author.Sent.Count == 0, "Nothing is typed into a busy agent.");
        author.Status = AgentInputStatus.Idle;
        Until(() => author.Sent.Count == 1 && !Note().IsEffectivelyVisible);
        Require(author.Sent[0].StartsWith("I changed BLUEPRINT.md from the panel:", StringComparison.Ordinal), "The idle agent gets the held message once.");
        WriteFile(project, Document);
        Until(() => ReadFile(project) == Document && !pane.GetLogicalDescendants().OfType<Border>().Single(border => border.Name == "Edits").IsVisible);
        Console.WriteLine("PASS Blueprint starts no agent by itself, shows the pencil on hover and types into its agent only when that is idle");
    }

    private static string PaneText(UserControl pane) => string.Concat(pane.GetLogicalDescendants().OfType<SelectableTextBlock>()
        .SelectMany(block => block.Inlines?.OfType<Avalonia.Controls.Documents.Run>() ?? []).Select(run => run.Text));

    public static void RunUi(string root)
    {
        Preview();
        var project = Path.Combine(root, "blueprint-ui");
        Directory.CreateDirectory(project);
        WriteFile(project, Document);
        using var app = new E2eWorkspace(project);
        Until(() => app.Workbench.PluginRegistry.Active.Contains("blueprint"));
        // Blueprint stands alone: its components show with the plugin that shows agents' forms off.
        _ = app.Workbench.State.ChangeAsync(HostStateChange.PluginEnabled("visualize", false));
        Until(() => !app.Workbench.PluginRegistry.Active.Contains("visualize"));
        app.Workbench.PluginRegistry.AddLauncher("fixture", new("claude", "Claude Code", "terminal", _ => ":", () => new(true)));
        var opening = app.Window.OpenDocumentAsync("BLUEPRINT.md", true);
        Until(() => opening.IsCompleted); opening.GetAwaiter().GetResult();
        Until(() => app.Window.GetLogicalDescendants().OfType<Control>().Any(control => control.Name == "Blueprint"));
        var pane = app.Find<UserControl>("Blueprint");
        Until(() => Components(pane).Length == 2 && Options(pane, "language").Length == 2);
        // Opening the file shows the plan and starts no agent; the pane's button does.
        Settle();
        bool Author() => app.Window.Layout.State.Groups.SelectMany(group => app.Window.Layout.Tabs(group.Id)).Any(tab => tab.Kind == "terminal" && tab.Id == "blueprint-author");
        Require(!Author(), "Opening BLUEPRINT.md started an agent nobody asked for.");
        app.Click(pane.GetLogicalDescendants().OfType<Button>().Single(button => button is { Name: "StartAgent", IsEffectivelyVisible: true, Content: "Start Claude Code" }));
        Until(() => Author() && !app.Window.Layout.Tabs(app.Center).Any(tab => tab.Path == "BLUEPRINT.md")
            && app.Window.GetLogicalDescendants().OfType<Control>().Count(control => control.Name == "Blueprint") == 1);
        pane = app.Find<UserControl>("Blueprint");
        Until(() => Components(pane).Length == 2 && Options(pane, "language").Length == 2);
        Require(!pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "StartAgent").IsVisible, "The pane offers no start while the author's terminal is open.");
        Settle();
        var hovered = pane.GetLogicalDescendants().OfType<UserControl>().First(control => control.Name == "BlueprintProse");
        var pencil = hovered.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "Edit");
        app.Window.MouseMove(default);
        Settle();
        Require(pencil.Opacity == 0, "The pencil shows without the pointer.");
        app.Window.MouseMove(hovered.TranslatePoint(new Point(hovered.Bounds.Width / 2, hovered.Bounds.Height / 2), app.Window)!.Value);
        Settle();
        Require(pencil.Opacity == 1, "The pencil shows while the pointer is over its passage.");
        Delivery(app, pane, project);
        var passage = pane.GetLogicalDescendants().OfType<UserControl>().First(control => control.Name == "BlueprintProse");
        app.Click(passage.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "Edit"));
        var input = passage.GetLogicalDescendants().OfType<TextBox>().Single();
        input.Text = "Edited through the reader's panel.";
        input.Focus();
        Require(ReferenceEquals(app.Window.FocusManager?.GetFocusedElement(), input), "The Blueprint text field owns keyboard focus while editing.");
        Press(input, Key.Enter, RawInputModifiers.Control);
        Until(() => pane.GetLogicalDescendants().OfType<Border>().Any(control => control.Name == "Edits" && control.IsVisible));
        Require(ReadFile(project) == Document, "A UI passage edit is staged.");
        Require(ReferenceEquals(pane, app.Find<UserControl>("Blueprint")), "A state update keeps the companion pane mounted.");
        app.Click(pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Confirm"));
        Until(() => ReadFile(project) == WithIntro("Edited through the reader's panel."));
        app.Click(Options(pane, "deploy_as")[1]);
        Until(() => ReadFile(project).Contains("  deploy_as: [docker, nix]\n", StringComparison.Ordinal) && ReadFile(project).Contains("Chosen: Docker image — most portable, Nix flake — most reproducible\n", StringComparison.Ordinal));
        app.Click(Options(pane, "language")[1]);
        Until(() => ReadFile(project).Contains("  language: [haskell]   # the author's pick\n", StringComparison.Ordinal));
        // blueprint-watch.spec.ts: a terminal author writes the file itself; only the host's watcher can bring it to the pane.
        WriteFile(project, WithIntro("An author that reports to nobody."));
        Until(() => PaneText(pane).Contains("An author that reports to nobody.", StringComparison.Ordinal));
        // The user's choice was taken back by that rewrite; the notice says so.
        Until(() => pane.GetLogicalDescendants().OfType<WrapPanel>().Single(panel => panel.Name == "ChangeList").GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Text == "Language · Haskell — strongest types → Python — most conventional · you had set this"));
        WriteFile(project, WithIntro("An author that reports to nobody, twice."));
        Until(() => PaneText(pane).Contains("An author that reports to nobody, twice.", StringComparison.Ordinal));
        // A passage that changes under the user's rewrite is not overwritten, and the rewrite is not lost.
        passage = pane.GetLogicalDescendants().OfType<UserControl>().First(control => control.Name == "BlueprintProse");
        app.Click(passage.GetLogicalDescendants().OfType<Button>().Single(control => control.Name == "Edit"));
        input = passage.GetLogicalDescendants().OfType<TextBox>().Single();
        input.Text = "My own rewrite.";
        input.Focus();
        WriteFile(project, WithIntro("The agent was faster."));
        Until(() => app.Find<UserControl>("Blueprint").GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Name == "ChangeCount" && block.IsEffectivelyVisible));
        Press(input, Key.Enter, RawInputModifiers.Control);
        Until(() => pane.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(block => block.Name == "ConflictText") is { IsEffectivelyVisible: true, Text: "My own rewrite." });
        Require(!pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Confirm").IsVisible && ReadFile(project) == WithIntro("The agent was faster."), "A rewrite without a place cannot be confirmed.");
        app.Click(pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Discard"));
        Until(() => pane.GetLogicalDescendants().OfType<Border>().Any(control => control.Name == "Edits" && !control.IsVisible));
        Require(ReferenceEquals(pane, app.Find<UserControl>("Blueprint")), "An external write updates the mounted pane in place.");
        Narrow(app, pane, project);
        Gallery(app, pane, project);
        Find(app, pane, project);
        Shots(app, pane, project);
        Console.WriteLine("PASS fork plugins/blueprint/blueprint-watch.spec.ts (pane): a terminal author's write reaches the pane through the watcher alone");
        app.Click(pane.GetLogicalDescendants().OfType<Button>().Single(button => button.Name == "Raw"));
        Until(() => app.Window.Layout.Tabs(app.Center).Any(tab => tab.Path == "BLUEPRINT.md" && tab.Kind != "viewer"));
        Require(app.Window.Layout.State.Groups.SelectMany(group => app.Window.Layout.Tabs(group.Id)).Any(tab => tab.Kind == "terminal" && tab.Id == "blueprint-author"),
            "Blueprint keeps a visible author terminal beside its raw source.");
        Console.WriteLine("PASS Blueprint UI: file redirects to author/companion, staged prose, confirm, choices, conflict, raw source and kept pane identity");
        BlueprintStartChecks.Run(root);
        BlueprintLargeIdeaChecks.Run(root);
        BlueprintStartChecks.ClaudeGate(root);
        BlueprintRecoveryChecks.Run(root);
        BlueprintWorktreeStartChecks.Run(root);
        BlueprintWithoutGitChecks.Run(root);
    }

    public static async Task Run(string root)
    {
        BlueprintFormatChecks.Run();
        var directory = Path.Combine(root, "blueprint");
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var terminals = new CapturedTerminals();
        Require(!BlueprintContract.Manifest.EnabledByDefault, "Blueprint is a builtin that stays off until enabled.");
        await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
        PluginRuntime Create() => new(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = terminals,
            Builtins = [(BlueprintContract.Manifest, new BlueprintHost())],
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([])
        });
        await using (var runtime = Create())
        {
            await runtime.Start();
            async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(
                await runtime.CallAsync(new("blueprint", method.Name, parameters, "client")));
            var opened = await Call(BlueprintContract.Open, new(project, new BlueprintIdea("  an app to sell cats  "), BlueprintAgentId.Codex));
            Require(opened.State is { Phase: BlueprintPhase.Awaiting, AgentId: BlueprintAgentId.Codex, Author: null, Brief: "an app to sell cats" } && opened.State.Doc.Blocks.Count == 0,
                "A new blueprint is awaiting the author with its normalized brief.");
            Require(opened.Opening.Contains("an app to sell cats", StringComparison.Ordinal) && opened.SystemPrompt.Contains("<!-- A2UI object ref database", StringComparison.Ordinal),
                "Opening carries the exact Blueprint instructions and interactive syntax.");
            await using var frames = new Frames(runtime.SubscribeAsync(new("blueprint", "changed", new BlueprintScope(project), "client")));
            File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), Document);
            var formatPath = Path.GetFullPath(Directory.GetFiles(Path.Combine(directory, "state"), "blueprint-format.md", SearchOption.AllDirectories).Single());
            var tail = opened.SystemPrompt[opened.SystemPrompt.IndexOf("The file is Markdown with one addition", StringComparison.Ordinal)..];
            Require(File.Exists(formatPath) && File.ReadAllText(formatPath).EndsWith(tail + "\n", StringComparison.Ordinal) && File.ReadAllText(formatPath).Contains("<!-- A2UI object ref", StringComparison.Ordinal),
                "Activation writes the format specification, whose text is the one the session appendix is built from.");
            Require(runtime.PromptTexts("claude-code", PromptPlacement.Section).Any(text => text.Contains(formatPath, StringComparison.Ordinal) && text.Contains("blueprint_check", StringComparison.Ordinal)),
                "The composed prompt names the absolute path of the format file.");
            await Call(BlueprintContract.SetAuthor, new(project, new BlueprintTerminalAuthor("author")));
            var ready = await frames.Next(frame => frame.State?.Phase == BlueprintPhase.Ready);
            Require(ready.State!.Changes.Count == 0 && References(ready.State).SequenceEqual(["language", "deploy_as"]), "First sight of the file is ready without spurious changes.");
            static BlueprintValue Value(string path, string json) => new(path, JsonDocument.Parse(json).RootElement);
            var told = await Call(BlueprintContract.Set, new(project, [Value("/language", "[\"haskell\"]")]));
            var selected = await frames.Next(frame => Data(frame.State!, "language") == "[\"haskell\"]");
            var chosen = Document.Replace("language: [python]", "language: [haskell]", StringComparison.Ordinal).Replace("Chosen: Python — most conventional", "Chosen: Haskell — strongest types", StringComparison.Ordinal);
            Require(ReadFile(project) == chosen && selected.State!.Changes.Count == 0, "A choice changes its value and its words in the file, and is not reported as the agent's change.");
            Require(told == new BlueprintAck(true, "I changed BLUEPRINT.md from the panel:\n- language is now \"Haskell — strongest types\"\n\nRe-read the file and bring the rest of the document back into line with that. Keep those changes exactly as they are, keep every component id byte-identical, and write the result back to BLUEPRINT.md. Answer here in one line — do not paste the document.") && terminals.Writes.Count == 0,
                "The host answers with the exact reconciliation text for the author and types nothing itself.");
            await Call(BlueprintContract.Set, new(project, [Value("/deploy_as", "[\"docker\",\"nix\"]")]));
            await frames.Next(frame => Data(frame.State!, "deploy_as") == "[\"docker\",\"nix\"]");
            Require(await Call(BlueprintContract.Set, new(project, [Value("/deploy_as", "[\"docker\",\"nix\"]")])) is { Ok: true, Message: null }, "A value the file already has tells the agent nothing.");

            // A change is applied to the file as it is now, also when the watcher has not seen the agent's write yet.
            WriteFile(project, ReadFile(project).Replace("Intro.", "Intro.\n\nWritten by the agent just now.", StringComparison.Ordinal));
            await Call(BlueprintContract.Set, new(project, [Value("/language", "[\"python\"]")]));
            Require(ReadFile(project).Contains("Written by the agent just now.", StringComparison.Ordinal) && ReadFile(project).Contains("language: [python]   # the author's pick", StringComparison.Ordinal), "The agent's write and the user's choice are both in the file.");
            WriteFile(project, ReadFile(project).Replace("\n\nWritten by the agent just now.", "", StringComparison.Ordinal).Replace("language: [python]", "language: [haskell]", StringComparison.Ordinal));
            var taken = await frames.Next(frame => frame.State!.Changes.OfType<BlueprintValueChanged>().Any());
            Require(taken.State!.Changes.OfType<BlueprintValueChanged>().Single() is { ComponentId: "language", Title: "Language", From: "Python — most conventional", To: "Haskell — strongest types", YouSet: true }, "A rewrite that takes back the user's choice says so.");

            async Task Refused(BlueprintValue value, string part)
            {
                var file = ReadFile(project);
                try { await Call(BlueprintContract.Set, new(project, [value])); }
                catch (Exception error) when (error.Message.Contains(part, StringComparison.Ordinal)) { Require(ReadFile(project) == file, "A refused value writes nothing."); return; }
                throw new InvalidOperationException($"{value} was not refused with '{part}'.");
            }
            await Refused(Value("/unknown", "true"), "no longer has an input for /unknown");
            await Refused(Value("/language", "\"python\""), "wrong type");
            await Refused(Value("/language", "null"), "wrong type");

            WriteFile(project, chosen);
            await frames.Next(frame => Data(frame.State!, "deploy_as") == "[\"docker\"]");

            await Call(BlueprintContract.Edit, new(project, "prose-0", "Intro.", "We are shipping this on Nix."));
            var staged = await frames.Next(frame => frame.State?.PendingEdits.Count == 1);
            Require(staged.State!.Doc.Blocks.OfType<BlueprintProse>().First().Text == "We are shipping this on Nix." && ReadFile(project) == chosen, "Text is staged without writing the file.");
            await Call(BlueprintContract.Edit, new(project, "prose-0", "We are shipping this on Nix.", "We are shipping this on Nix and Docker."));
            var restaged = await frames.Next(frame => frame.State?.PendingEdits.FirstOrDefault()?.After.EndsWith("Docker.", StringComparison.Ordinal) == true);
            Require(restaged.State!.PendingEdits.Single() is { Before: "Intro.", Conflict: false }, "Repeated edits preserve the original text.");
            // The passage moves in the file; the staged text follows it.
            WriteFile(project, chosen.Replace("Intro.", "# Title\n\nIntro.", StringComparison.Ordinal).Replace("# Title\n\nIntro.", "Intro.", StringComparison.Ordinal) + "\nOne more passage.\n");
            await frames.Next(frame => frame.State!.Doc.Blocks.OfType<BlueprintProse>().Count() == 2);
            told = await Call(BlueprintContract.ConfirmEdits, new(project));
            await frames.Next(frame => frame.State?.PendingEdits.Count == 0);
            Require(ReadFile(project) == chosen.Replace("Intro.", "We are shipping this on Nix and Docker.", StringComparison.Ordinal) + "\nOne more passage.\n", "Confirm writes the staged text and nothing else.");
            Require(told.Message!.Contains("a passage now reads: We are shipping this on Nix and Docker.", StringComparison.Ordinal), "Confirm answers with the passage change.");
            await Call(BlueprintContract.Edit, new(project, "prose-0", "We are shipping this on Nix and Docker.", "Throw this away."));
            await frames.Next(frame => frame.State?.PendingEdits.Count == 1);
            await Call(BlueprintContract.DiscardEdits, new(project));
            var reverted = await frames.Next(frame => frame.State?.PendingEdits.Count == 0);
            Require(reverted.State!.Doc.Blocks.OfType<BlueprintProse>().First().Text == "We are shipping this on Nix and Docker.", "Revert rereads disk.");

            // A button tells the agent; a control character in the file cannot reach its terminal.
            WriteFile(project, Yaml("  - {id: go, component: Button, child: words, action: {event: {name: go}}}\n  - {id: words, component: Text, text: Go}\n", "  x: 1\n") + "<!-- A2UI object ref go -->\n");
            var pressed = JsonDocument.Parse("""{"name":"go","context":{"note":"a\u001b[31mb"},"userMessage":"Go\u001b]0;x\u0007 now"}""").RootElement;
            told = await Call(BlueprintContract.Act, new(project, "go", pressed));
            Require(told.Ok, "The author takes the action.");
            var press = told.Message ?? "";
            Require(press.StartsWith("I pressed the button go in BLUEPRINT.md. It sends \"go\" with {", StringComparison.Ordinal) && press.EndsWith(" now", StringComparison.Ordinal) && !press.Contains('\u001b') && !press.Contains('\u0007'), "The action reaches the author as plain text: " + press);

            File.WriteAllBytes(Path.Combine(project, "shot.png"), [1, 2, 3]);
            Require((await Call(BlueprintContract.Media, new(project, "shot.png"))).Base64 == "AQID" && (await Call(BlueprintContract.Media, new(project, "../state/plugin-state.json"))) is { Base64: null, Error.Length: > 0 }, "An image loads from the workspace and from nowhere outside it.");
            File.Delete(Path.Combine(project, "shot.png"));
            WriteFile(project, chosen);
            var check = runtime.McpTools(null, project).Single(tool => tool.Name == "blueprint_check");
            var report = await check.Call(new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);
            Require(!report.Error && report.Text.Contains("2 components in the text, 0 problems", StringComparison.Ordinal), "The Blueprint tool reports the components.");
            var reference = await check.Call(new System.Text.Json.Nodes.JsonObject { ["reference"] = true }, CancellationToken.None);
            Require(!reference.Error && reference.Text == File.ReadAllText(formatPath), "blueprint_check reference=true returns the format file's text, one source.");
            terminals.Lifecycle!(new TerminalAgentChanged(new(project, "author"), new("claude", "claude") { SessionId = "conversation-1" }));
            await frames.Next(frame => frame.State?.Author is BlueprintTerminalAuthor { AgentSessionId: "conversation-1" });
            state.SetTerminalAgent(new(project, "author"), new("claude", "claude") { SessionId = "conversation-1" });
            Require(terminals.RevivePrefill!(new(project, "author")) is { Submit: true }, "The recorded author contributes submit-on-revival.");
            await state.ChangeAsync([HostStateChange.PluginEnabled(BlueprintContract.Id, false)]);
            await runtime.Schedule();
            Require(!runtime.PromptTexts("claude-code", PromptPlacement.Section).Any(text => text.Contains(formatPath, StringComparison.Ordinal)), "A disabled Blueprint plugin still names its format file.");
            await state.ChangeAsync([HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
            await runtime.Schedule();
            Require(runtime.PromptTexts("claude-code", PromptPlacement.Section).Any(text => text.Contains(formatPath, StringComparison.Ordinal)), "Enabling Blueprint again did not restore the format section.");
        }
        await using (var restored = Create())
        {
            await restored.Start();
            async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(
                await restored.CallAsync(new("blueprint", method.Name, parameters, "client")));
            var resumed = await Call(BlueprintContract.Get, new(project));
            Require(resumed.State is { AgentId: BlueprintAgentId.Codex, Brief: "an app to sell cats", Author: BlueprintTerminalAuthor { AgentSessionId: "conversation-1" } },
                "The author session and brief survive a host restart.");
            await Call(BlueprintContract.Close, new(project));
            Require((await Call(BlueprintContract.Get, new(project))).State is null && File.Exists(Path.Combine(project, "BLUEPRINT.md")),
                "Close forgets the blueprint while leaving the file.");
            File.Delete(Path.Combine(project, "BLUEPRINT.md"));
            await BlueprintLargeIdeaChecks.Host(async open => PluginJson.Convert<BlueprintOpened>(await restored.CallAsync(new("blueprint", BlueprintContract.Open.Name, open, "client"))),
                idea => new(project, new BlueprintIdea(idea), BlueprintAgentId.Claude), project);
            var refused = false;
            try { await Call(BlueprintContract.Open, new(project, new BlueprintIdea(BlueprintLargeIdeaChecks.Idea(BlueprintContract.MaxIdeaLength + 1)), BlueprintAgentId.Claude)); }
            catch (Exception error) when (error.Message.Contains("200,000", StringComparison.Ordinal)) { refused = true; }
            Require(refused, "The host refuses an idea over the limit with the plain message.");
            File.Delete(Path.Combine(project, BlueprintContract.IdeaFile));
        }
        Console.WriteLine("PASS fork Blueprint sessions: awaiting, author, selection, staged text, confirm, revert, tool, persistence and close");
        Concurrent(Path.Combine(directory, "concurrent"));
        await Alone(Path.Combine(directory, "alone"));
        await Remote(Path.Combine(directory, "remote"));
    }

    // The whole builtin roster over a profile that still holds a flag for a plugin this build no longer has, and a project whose only document is its blueprint.
    private static async Task Alone(string directory)
    {
        const string removed = "spec-dialect";
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        WriteFile(project, WithIntro("# Cattery\n\nIntro."));
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(removed, true), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
        var problems = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Terminals = new CapturedTerminals(),
            Builtins = BuiltinPlugins.All,
            Worktrees = (_, _) => Task.FromResult<IReadOnlyList<WorktreeInfo>>([]),
            Log = (_, message, _) => { if (message.Contains(removed, StringComparison.Ordinal)) problems.Enqueue(message); }
        });
        await runtime.Start();
        await runtime.Schedule();
        var roster = await runtime.ListAsync();
        Require(roster.Single(entry => entry.Id == BlueprintContract.Id) is { Status: PluginStatus.Active, DependsOn.Count: 0 }, "Blueprint runs with no other plugin behind it.");
        Require(roster.All(entry => entry.Id != removed) && problems.IsEmpty, "A stored flag for an unknown plugin is ignored: " + string.Join("; ", problems));
        var loaded = PluginJson.Convert<BlueprintChangedPayload>(await runtime.CallAsync(new(BlueprintContract.Id, BlueprintContract.Get.Name, new BlueprintScope(project), "client"))).State;
        Require(loaded is { Phase: BlueprintPhase.Ready } && loaded.Brief == "Cattery" && References(loaded).Length == 2,
            "A blueprint loads in a project that has no other document.");
        var report = await runtime.McpTools(null, project).Single(tool => tool.Name == "blueprint_check").Call(new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);
        Require(!report.Error && report.Text.StartsWith("BLUEPRINT.md — 2 components in the text, 0 problems.", StringComparison.Ordinal) && report.Text.EndsWith("): Docker image — most portable", StringComparison.Ordinal),
            "blueprint_check reports the components and nothing else: " + report.Text);
        Console.WriteLine("PASS Blueprint alone: a BLUEPRINT.md loads and checks in a project with no other document, and a stored flag for an unknown plugin is ignored");
    }

    private static async Task Remote(string directory)
    {
        var project = Path.Combine(directory, "project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "BLUEPRINT.md"), Document);
        await using var server = RemoteServer.Create(project, IPAddress.Loopback, 0, "blueprint", Path.Combine(directory, "state"));
        await server.StartAsync();
        try
        {
            var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var state = new RemoteStateAdapter(address, "blueprint");
            using var plugins = new RemotePluginAdapter(address, "blueprint");
            await state.ChangeAsync([HostStateChange.OpenProject(project), HostStateChange.PluginEnabled(BlueprintContract.Id, true)]);
            var runtime = server.Services.GetRequiredService<PluginRuntime>();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!(await plugins.ListAsync()).Any(entry => entry is { Id: "blueprint", Status: PluginStatus.Active }) && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            Require((await plugins.ListAsync()).Any(entry => entry is { Id: "blueprint", Status: PluginStatus.Active }), "The remote Blueprint activates.");
            async Task<T> Call<P, T>(PluginMethod<P, T> method, P parameters) => PluginJson.Convert<T>(await plugins.CallAsync(new("blueprint", method.Name, parameters, "client")));
            var opened = await Call(BlueprintContract.Open, new(project, new BlueprintProduct(), BlueprintAgentId.Codex));
            Require(opened.State.Phase == BlueprintPhase.Ready, "An existing blueprint opens through WebSocket RPC.");
            await Call(BlueprintContract.SetAuthor, new(project, new BlueprintTerminalAuthor("author", "remote-session")));
            await Call(BlueprintContract.Set, new(project, [new("/language", JsonDocument.Parse("[\"haskell\"]").RootElement)]));
            await Call(BlueprintContract.Edit, new(project, "prose-0", "Intro.", "Written over the wire."));
            await Call(BlueprintContract.ConfirmEdits, new(project));
            var remote = await Call(BlueprintContract.Get, new(project));
            var local = PluginJson.Convert<BlueprintChangedPayload>(await runtime.CallAsync(new("blueprint", "get", new BlueprintScope(project), "client")));
            Require(JsonSerializer.Serialize(remote, PluginJson.Options) == JsonSerializer.Serialize(local, PluginJson.Options) &&
                Data(remote.State!, "language") == "[\"haskell\"]" && ReadFile(project).Contains("Written over the wire.", StringComparison.Ordinal), "Polymorphic edits and state match local answers over WebSocket RPC.");
        }
        finally { await server.StopAsync(); }
        Console.WriteLine("PASS Blueprint transport: polymorphic authors, sources, edits and snapshots over WebSocket RPC");
    }

    private sealed class CapturedTerminals : IPluginTerminalSeams
    {
        public List<(TerminalRef Terminal, string Text)> Writes { get; } = [];
        public Func<TerminalRef, IReadOnlyDictionary<string, string>>? EnvironmentContributor { get; set; }
        public Func<TerminalRef, CancellationToken, ValueTask>? EnvironmentPreparer { get; set; }
        public Action<TerminalEvent>? Lifecycle { get; set; }
        public Func<TerminalRef, TerminalPrefill?>? RevivePrefill { get; set; }
        public Func<TerminalRef, TerminalPrefill, Action?>? ReviveGate { get; set; }
        public Action<string, TerminalRef?>? SessionClosed { get; set; }
        public string Token(TerminalRef terminal) => "fixture-token";
        public TerminalRef? ForToken(string token) => null;
        public void Write(TerminalRef terminal, string data) => Writes.Add((terminal, data));
        public IReadOnlyList<TerminalProcess> List() => [];
        public string? WorkspaceForProcess(int pid) => null;
    }

    private static string[] References(BlueprintState state) => [.. state.Doc.Blocks.OfType<BlueprintReference>().Where(block => block.Problem is null).Select(block => block.ComponentId)];

    /// <summary>A value of the tree's data model as JSON.</summary>
    private static string? Data(BlueprintState state, string key) => state.Doc.Surface is { } surface ? System.Text.Json.Nodes.JsonNode.Parse(surface)!["surfaces"]![0]!["dataModel"]![key]?.ToJsonString() : null;

    /// <summary>Another writer that saves between the moment the host reads the file and the moment it writes: neither change is lost.</summary>
    private static void Concurrent(string project)
    {
        Directory.CreateDirectory(project);
        WriteFile(project, Document);
        var between = new Queue<Action>();
        var records = new Dictionary<string, PersistedBlueprint>();
        var sessions = new BlueprintSessions(() => records, next => records = next, _ => { }) { Writing = () => { if (between.TryDequeue(out var write)) write(); } };
        sessions.Open("w", project, new BlueprintProduct(), BlueprintAgentId.Claude);
        BlueprintValue[] haskell = [new("/language", JsonDocument.Parse("[\"haskell\"]").RootElement)];
        between.Enqueue(() => WriteFile(project, WithIntro("One.")));
        between.Enqueue(() => WriteFile(project, WithIntro("Two.").Replace("[docker]", "[docker, nix]", StringComparison.Ordinal)));
        Require(sessions.Set("w", haskell) is not null && between.Count == 0, "The choice is written after two writes of the agent.");
        var both = ReadFile(project);
        Require(both.Contains("Two.", StringComparison.Ordinal) && both.Contains("language: [haskell]", StringComparison.Ordinal) && both.Contains("deploy_as: [docker, nix]", StringComparison.Ordinal) && BlueprintFormat.Read(both).Notes.Count == 0, "The agent's text and value and the user's choice are all in the file: " + both);

        // The agent removes the question while the user answers it: its file stays, and the user hears why.
        WriteFile(project, Document);
        between.Enqueue(() => WriteFile(project, Document.Replace("/language}", "/lang}", StringComparison.Ordinal).Replace("  language: [", "  lang: [", StringComparison.Ordinal)));
        var refused = "";
        try { sessions.Set("w", haskell); }
        catch (InvalidOperationException error) { refused = error.Message; }
        Require(refused.Contains("no longer has an input", StringComparison.Ordinal) && ReadFile(project).Contains("  lang: [python]", StringComparison.Ordinal), "A value without its input is refused: " + refused);

        // A writer that never stops wins; the user is told to try again.
        WriteFile(project, Document);
        for (var turn = 0; turn < 20; turn++) { var text = $"Turn {turn}."; between.Enqueue(() => WriteFile(project, WithIntro(text))); }
        try { sessions.Set("w", haskell); refused = ""; }
        catch (InvalidOperationException error) { refused = error.Message; }
        Require(refused.Contains("keeps writing", StringComparison.Ordinal) && ReadFile(project) == WithIntro("Turn 9."), "The host gives up without overwriting: " + refused);
        between.Clear();

        // The file keeps what it is: its mode and the link that leads to it.
        if (!OperatingSystem.IsWindows())
        {
            var target = Path.Combine(project, "real.md");
            File.WriteAllText(target, Document);
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            File.Delete(Path.Combine(project, BlueprintContract.File));
            File.CreateSymbolicLink(Path.Combine(project, BlueprintContract.File), target);
            sessions.Set("w", haskell);
            Require(File.ReadAllText(target).Contains("language: [haskell]", StringComparison.Ordinal) && new FileInfo(Path.Combine(project, BlueprintContract.File)).LinkTarget == target
                && File.GetUnixFileMode(target) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead), "Writing keeps the link and the file's mode.");
        }
        Console.WriteLine("PASS Blueprint writes: a write in between is merged, a lost question is refused, and the file keeps its mode and link");
    }

    private sealed class Frames : IAsyncDisposable
    {
        private readonly Channel<BlueprintChangedPayload> frames = Channel.CreateUnbounded<BlueprintChangedPayload>();
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;
        public Frames(IAsyncEnumerable<object?> source) => pump = Pump(source);
        private async Task Pump(IAsyncEnumerable<object?> source)
        {
            try { await foreach (var frame in source.WithCancellation(stop.Token)) frames.Writer.TryWrite(PluginJson.Convert<BlueprintChangedPayload>(frame)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        public async Task<BlueprintChangedPayload> Next(Func<BlueprintChangedPayload, bool> accepts)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true) { var frame = await frames.Reader.ReadAsync(timeout.Token); if (accepts(frame)) return frame; }
        }
        public async ValueTask DisposeAsync() { await stop.CancelAsync(); await pump; stop.Dispose(); }
    }
}