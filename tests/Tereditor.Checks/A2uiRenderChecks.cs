using System.Text.Json.Nodes;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.A2ui;
using Tereditor.A2ui.Avalonia;
using Tereditor.Plugins.UI.Kit;

using static Tereditor.Checks.E2E.E2eWorkspace;

namespace Tereditor.Checks;

/// <summary>
/// The A2UI Avalonia renderer: every basic catalog component and function is handled (a new catalog entry fails here
/// until the renderer draws it), every official example draws without placeholders, a streaming update patches the
/// controls (focus, caret and the control instances stay), web media waits for a click, an agent's link shows its
/// address before it opens, and hostile input is bounded. With TEREDITOR_A2UI_GALLERY set, the examples are also saved
/// as light, dark and narrow PNGs there.
/// </summary>
internal static class A2uiRenderChecks
{
    private const string Catalog = A2uiProtocol.BasicCatalogId;

    internal static void Run()
    {
        Components();
        Functions();
        Examples();
        Streaming();
        Media();
        ImageZoom();
        Links();
        LinkMenu();
        TextLinks();
        Presses();
        TabHeaders();
        TextTables();
        TextCode();
        TextCodeSelection();
        SurfaceSelection();
        TextMermaid();
        Hostile();
        Theme();
        Gallery();
        Console.WriteLine("PASS a2ui render");
    }

    internal sealed class FakeHost : IA2uiViewHost
    {
        public List<JsonObject> Sent { get; } = [];
        public List<(string Path, JsonNode? Value)> Edits { get; } = [];
        public List<string> Loads { get; } = [];
        public List<string> Opened { get; } = [];
        public bool LoadWebMediaAutomatically { get; set; }
        public byte[]? Bytes { get; set; }

        /// <summary>For each sent message, whether it came from the user's own press of a Button.</summary>
        public List<bool> UserAction { get; } = [];

        public void Send(IReadOnlyList<JsonObject> messages, bool userAction)
        {
            Sent.AddRange(messages);
            UserAction.AddRange(messages.Select(_ => userAction));
        }
        public void Edited(string surfaceId, string path, JsonNode? value) => Edits.Add((path, value));

        public Task<A2uiMediaBytes?> LoadMediaAsync(string surfaceId, string url, CancellationToken token)
        {
            Loads.Add(url);
            return Task.FromResult(Bytes is null ? null : new A2uiMediaBytes(Bytes, "image/png"));
        }

        public void OpenUrl(string url) => Opened.Add(url);
        public void OpenMedia(string surfaceId, string url) => Opened.Add(url);
    }

    private static string Fixture(params string[] parts) => Path.Combine([AppContext.BaseDirectory, "Fixtures", "a2ui", .. parts]);

    private static JsonObject Create(string surface) => new() { ["version"] = "1.0", ["createSurface"] = new JsonObject { ["surfaceId"] = surface, ["catalogId"] = Catalog } };

    private static JsonObject Components(string surface, params JsonObject[] components) =>
        new() { ["version"] = "1.0", ["updateComponents"] = new JsonObject { ["surfaceId"] = surface, ["components"] = new JsonArray([.. components]) } };

    private static JsonObject Data(string surface, string path, JsonNode? value) =>
        new() { ["version"] = "1.0", ["updateDataModel"] = new JsonObject { ["surfaceId"] = surface, ["path"] = path, ["value"] = value } };

    private static JsonObject Node(string json) => JsonNode.Parse(json)!.AsObject();

    private static (Window Window, A2uiSurfaceView View) Show(A2uiSession session, string surface, FakeHost host, double width = 480, double height = 640)
    {
        var view = new A2uiSurfaceView(session, surface, host);
        var window = new Window { Width = width, Height = height, Content = view, Background = Ui.Surface };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    private static List<string> Placeholders(Control view) =>
        [.. view.GetVisualDescendants().OfType<TextBlock>().Where(block => block.Classes.Contains("a2ui-placeholder") && block.IsVisible).Select(block => block.Text ?? "")];

    // Every component in the basic catalog has a control, not the unknown-component placeholder.
    private static void Components()
    {
        var minimal = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Text"] = """{"text":"Hello"}""",
            ["Image"] = """{"url":"data:image/png;base64,AAAA"}""",
            ["Icon"] = """{"name":"home"}""",
            ["Video"] = """{"url":"https://example.com/a.mp4"}""",
            ["AudioPlayer"] = """{"url":"https://example.com/a.mp3"}""",
            ["Row"] = """{"children":["leaf"]}""",
            ["Column"] = """{"children":["leaf"]}""",
            ["List"] = """{"children":["leaf"]}""",
            ["Card"] = """{"child":"leaf"}""",
            ["Tabs"] = """{"tabs":[{"title":"One","child":"leaf"}]}""",
            ["Modal"] = """{"trigger":"leaf","content":"leaf2"}""",
            ["Divider"] = "{}",
            ["Button"] = """{"child":"leaf","action":{"event":{"name":"go"}}}""",
            ["TextField"] = """{"label":"Name","value":{"@path":"/name"}}""",
            ["CheckBox"] = """{"label":"Agree","value":{"@path":"/agree"}}""",
            ["ChoicePicker"] = """{"options":[{"label":"A","value":"a"}],"value":{"@path":"/pick"}}""",
            ["Slider"] = """{"min":0,"max":10,"value":{"@path":"/level"}}""",
            ["DateTimeInput"] = """{"value":{"@path":"/when"},"enableDate":true,"enableTime":true}""",
        };
        var missing = A2uiCatalog.Basic.Components.Keys.Where(type => !minimal.ContainsKey(type)).ToArray();
        Require(missing.Length == 0, $"The render checks have no sample for basic components: {string.Join(", ", missing)}.");
        foreach (var (type, props) in minimal)
        {
            var session = new A2uiSession();
            var root = Node(props);
            root["id"] = "root";
            root["component"] = type;
            var errors = session.Process([Create("s"), Components("s", root, Node("""{"id":"leaf","component":"Text","text":"Leaf"}"""), Node("""{"id":"leaf2","component":"Text","text":"Inside"}"""))])
                .Where(message => message["error"] is not null).ToArray();
            Require(errors.Length == 0, $"{type}: the sample is valid, got {(errors.Length > 0 ? A2uiProtocol.Json(errors[0]) : "")}.");
            var (window, view) = Show(session, "s", new FakeHost());
            Require(Placeholders(view).Count == 0, $"{type}: the renderer draws it, got placeholders {string.Join("; ", Placeholders(view))}.");
            Require(view.ControlFor("root") is { } control && !control.Classes.Contains("a2ui-placeholder"), $"{type}: the root has a control.");
            window.Close();
        }
    }

    // Every basic catalog function runs in the renderer's evaluator.
    private static void Functions()
    {
        var samples = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["required"] = """{"value":"x"}""",
            ["regex"] = """{"value":"abc","pattern":"^a"}""",
            ["length"] = """{"value":"abc","min":1}""",
            ["numeric"] = """{"value":3,"min":1}""",
            ["email"] = """{"value":"a@b.co"}""",
            ["formatString"] = """{"value":"Hi ${/name}"}""",
            ["formatNumber"] = """{"value":3.14159,"decimals":2}""",
            ["formatCurrency"] = """{"value":3,"currency":"USD"}""",
            ["formatDate"] = """{"value":"2026-01-02T03:04:05Z","format":"yyyy-MM-dd"}""",
            ["pluralize"] = """{"value":2,"one":"item","other":"items"}""",
            ["openUrl"] = """{"url":"https://example.com"}""",
            ["and"] = """{"values":[true,true]}""",
            ["or"] = """{"values":[false,true]}""",
            ["not"] = """{"value":false}""",
        };
        var missing = A2uiCatalog.Basic.Functions.Keys.Where(name => !samples.ContainsKey(name)).ToArray();
        Require(missing.Length == 0, $"The render checks have no sample for basic functions: {string.Join(", ", missing)}.");
        var session = new A2uiSession();
        session.Process([Create("f"), Data("f", "/name", "Ada")]);
        foreach (var (name, args) in samples)
        {
            var call = new JsonObject { ["@call"] = name, ["args"] = Node(args) };
            var context = new A2uiContext(session.Surface("f")!.Data, null, Catalog).WithActivation();
            try { session.Evaluator.Call(call, context, Catalog); }
            catch (A2uiException error) { throw new InvalidOperationException($"Basic function '{name}' does not run: {error.Message}"); }
        }
    }

    private static string[] ExampleFiles() => [.. Directory.GetFiles(Fixture("examples"), "*.json").Order(StringComparer.Ordinal)];

    private static A2uiSession Example(string file)
    {
        var session = new A2uiSession();
        session.Process(JsonNode.Parse(File.ReadAllText(file))!["messages"]!.AsArray().Select(message => message?.DeepClone()));
        return session;
    }

    // Every official example draws without a placeholder and without a reported error.
    private static void Examples()
    {
        foreach (var file in ExampleFiles())
        {
            var session = Example(file);
            session.TakeOutbox();
            foreach (var surface in session.Surfaces)
            {
                var host = new FakeHost();
                var (window, view) = Show(session, surface.Id, host);
                var name = Path.GetFileNameWithoutExtension(file);
                Require(Placeholders(view).Count == 0, $"example {name}: no placeholders, got {string.Join("; ", Placeholders(view))}.");
                var errors = host.Sent.Where(message => message["error"] is not null).Select(message => A2uiProtocol.Json(message)).ToArray();
                Require(errors.Length == 0, $"example {name}: rendering reports no errors, got {string.Join("; ", errors)}.");
                window.Close();
            }
        }
    }

    // A streaming update patches: the focused field keeps focus, caret and text; untouched controls are not recreated.
    private static void Streaming()
    {
        var session = new A2uiSession();
        session.Process([Create("s"), Data("s", "/name", "Ada"), Components("s",
            Node("""{"id":"root","component":"Column","children":["title","name","status"]}"""),
            Node("""{"id":"title","component":"Text","text":"Profile"}"""),
            Node("""{"id":"name","component":"TextField","label":"Name","value":{"@path":"/name"}}"""),
            Node("""{"id":"status","component":"Text","text":{"@path":"/status"}}"""))]);
        var host = new FakeHost();
        var (window, view) = Show(session, "s", host);
        var box = view.ControlFor("name")!.GetVisualDescendants().OfType<TextBox>().Single();
        box.Focus();
        box.CaretIndex = 2;
        Dispatcher.UIThread.RunJobs();
        Require(box.IsFocused, "The name field takes focus.");
        var created = view.Created;
        var title = view.ControlFor("title");

        // The user types: the session and host see it, the field keeps its caret.
        box.Text = "Adaa";
        box.CaretIndex = 3;
        Dispatcher.UIThread.RunJobs();
        Require(session.Surface("s")!.Data["name"]?.GetValue<string>() == "Adaa", "Typing writes the bound path.");
        Require(host.Edits.Any(edit => edit.Path == "/name"), "Typing reports the edit to the host.");

        // The agent streams more: a new status, a changed title, a new component.
        for (var step = 0; step < 5; step++)
        {
            session.Process([Data("s", "/status", $"Saving {step}"), Components("s",
                Node($$"""{"id":"title","component":"Text","text":"Profile {{step}}"}"""),
                Node("""{"id":"root","component":"Column","children":["title","name","status","note"]}"""),
                Node("""{"id":"note","component":"Text","text":"Saved"}"""))]);
            Dispatcher.UIThread.RunJobs();
        }
        var after = view.ControlFor("name")!.GetVisualDescendants().OfType<TextBox>().Single();
        Require(ReferenceEquals(after, box), "A streaming update keeps the same text box.");
        Require(box.IsFocused, "A streaming update keeps focus in the field.");
        Require(box.CaretIndex == 3 && box.Text == "Adaa", $"A streaming update keeps caret and text, got {box.CaretIndex} '{box.Text}'.");
        Require(ReferenceEquals(view.ControlFor("title"), title), "A changed text patches its control.");
        Require(view.Created == created + 1, $"Only the new component gets a control, got {view.Created - created}.");
        Require(Avalonia.Automation.AutomationProperties.GetName(view.ControlFor("title")!) == "Profile 4", "The patched title shows.");

        // An agent data change to the focused field's path shows without moving focus.
        session.Process([Data("s", "/name", "Grace")]);
        Dispatcher.UIThread.RunJobs();
        Require(box.Text == "Grace" && box.IsFocused, "An agent value reaches the focused field and keeps focus.");
        window.Close();
    }

    // Web media waits for a click unless the setting allows it; data: shows at once; disallowed schemes never load.
    private static void Media()
    {
        var png = Png();
        var session = new A2uiSession();
        session.Process([Create("m"), Components("m",
            Node("""{"id":"root","component":"Column","children":["web","data","bad","local"]}"""),
            Node("""{"id":"web","component":"Image","url":"https://example.com/cat.png"}"""),
            Node($$"""{"id":"data","component":"Image","url":"data:image/png;base64,{{Convert.ToBase64String(png)}}"}"""),
            Node("""{"id":"bad","component":"Image","url":"javascript:alert(1)"}"""),
            Node("""{"id":"local","component":"Image","url":"file:///tmp/cat.png"}"""))]);
        var host = new FakeHost { Bytes = png };
        var (window, view) = Show(session, "m", host);
        Until(() => view.MediaFor("data")?.Loaded == true);
        Require(view.MediaFor("web")?.Gated == true, "A web image waits for a click.");
        Require(!host.Loads.Contains("https://example.com/cat.png"), "A web image is not fetched before the click.");
        Require(view.MediaFor("bad") is (false, false) && !host.Loads.Any(url => url.StartsWith("javascript", StringComparison.Ordinal)), "A javascript: image is refused.");
        Until(() => view.MediaFor("local")?.Loaded == true);
        Require(host.Loads.Contains("/tmp/cat.png"), $"A local image loads through the host at once as a path, got {string.Join(", ", host.Loads)}.");
        view.ClickMedia("web");
        Until(() => view.MediaFor("web")?.Loaded == true);
        Require(host.Loads.Contains("https://example.com/cat.png"), "A clicked web image loads through the host.");
        window.Close();

        var always = new FakeHost { Bytes = png, LoadWebMediaAutomatically = true };
        var (second, auto) = Show(session, "m", always);
        Until(() => auto.MediaFor("web")?.Loaded == true);
        Require(!auto.MediaFor("web")?.Gated == true, "With the setting on, a web image loads at once.");
        second.Close();
    }

    private static byte[] Png(int width = 4, int height = 4)
    {
        using var bitmap = new WriteableBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    // Images in A2UI use the available width (never upscaling rasters beyond natural size; vector SVGs fill width and
    // stay sharp), reuse PanZoomView for pointer-anchored Ctrl/Cmd+wheel, trackpad and touch pinch, drag pan, double-click
    // fit/zoom toggle, plain wheel scrolling of the surface, and opening large in the existing preview dialog.
    private static void ImageZoom()
    {
        const string SvgGraph = """
            <!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd">
            <svg xmlns="http://www.w3.org/2000/svg" width="300" height="120" viewBox="0 0 300 120">
              <script>alert(1)</script>
              <rect x="4" y="4" width="120" height="40" fill="none" stroke="currentColor"/>
              <text x="16" y="28" fill="currentColor">Task A</text>
              <rect x="170" y="4" width="120" height="40" fill="none" stroke="currentColor"/>
              <text x="182" y="28" fill="currentColor">Task B</text>
            </svg>
            """;
        var svgBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(SvgGraph));
        var svgInline = "data:image/svg+xml," + Uri.EscapeDataString("""<svg xmlns="http://www.w3.org/2000/svg" width="240" height="80"><rect width="240" height="80" fill="#4f7cff"/><text x="10" y="40" fill="#fff">Inline</text></svg>""");
        var smallPng = Convert.ToBase64String(Png(120, 60));
        var largePng = Convert.ToBase64String(Png(1200, 400));
        var filler = string.Join("\n\n", Enumerable.Range(0, 14).Select(i => $"Filler paragraph {i} so the surface scrolls."));

        var session = new A2uiSession();
        session.Process([Create("iz"), Components("iz",
            Node("""{"id":"root","component":"Column","children":["card","inlineSvg","small","large","icon","avatar","btn","filler"]}"""),
            Node("""{"id":"card","component":"Card","child":"svg"}"""),
            Node($$"""{"id":"svg","component":"Image","url":"data:image/svg+xml;base64,{{svgBase64}}","description":"Task graph"}"""),
            Node($$"""{"id":"inlineSvg","component":"Image","url":"{{svgInline}}"}"""),
            Node($$"""{"id":"small","component":"Image","url":"data:image/png;base64,{{smallPng}}"}"""),
            Node($$"""{"id":"large","component":"Image","url":"data:image/png;base64,{{largePng}}"}"""),
            Node($$"""{"id":"icon","component":"Image","url":"data:image/png;base64,{{smallPng}}","variant":"icon"}"""),
            Node($$"""{"id":"avatar","component":"Image","url":"data:image/png;base64,{{smallPng}}","variant":"avatar"}"""),
            Node("""{"id":"btn","component":"Button","child":"btnImg","action":{"event":{"name":"pic"}}}"""),
            Node($$"""{"id":"btnImg","component":"Image","url":"data:image/png;base64,{{smallPng}}"}"""),
            new JsonObject { ["id"] = "filler", ["component"] = "Text", ["text"] = filler })]);

        var host = new FakeHost();
        var (window, view) = Show(session, "iz", host, 720, 520);
        try
        {
            foreach (var key in new[] { "svg", "inlineSvg", "small", "large", "icon", "avatar", "btnImg" })
                Until(() => view.MediaFor(key)?.Loaded == true);
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();

            static T FindNamed<T>(Control scope, string name) where T : Control =>
                scope.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

            // 1. SVG in a wide card fills available width, stays vector (not rasterized), and keeps selectable text.
            var svgRoot = view.ControlFor("svg")!;
            var svgPan = svgRoot.GetVisualDescendants().OfType<Tereditor.Plugins.UI.Kit.Visualization.PanZoomView>().Single();
            var svgImg = FindNamed<Image>(svgPan, "DiagramImage");
            var svgViewer = FindNamed<ScrollViewer>(svgPan, "MermaidPanZoom");
            var svgLevel = FindNamed<TextBlock>(svgPan, "MermaidZoomLevel");
            Require(view.IsVectorMedia("svg") && svgImg.Source is Avalonia.Svg.Skia.SvgImage, "An SVG Image stays vector content (SvgImage), never rasterized.");
            Require(svgImg.Bounds.Width > 600, $"An SVG Image in a wide card fills the available width, got {svgImg.Bounds.Width}.");
            Require(svgPan.Text.Text(0, svgPan.Text.Length).Contains("Task A", StringComparison.Ordinal), "An SVG Image's text is readable.");
            Require(view.IsVectorMedia("inlineSvg"), "A non-base64 data:image/svg+xml URL also decodes as vector.");

            // 2. Small raster never upscales beyond natural size; large raster fills available width.
            var smallImg = FindNamed<Image>(view.ControlFor("small")!, "DiagramImage");
            var largeImg = FindNamed<Image>(view.ControlFor("large")!, "DiagramImage");
            Require(Math.Abs(smallImg.Bounds.Width - 120) < 1 && Math.Abs(smallImg.Bounds.Height - 60) < 1,
                $"A small raster (120x60) must never upscale beyond natural size, got {smallImg.Bounds.Size}.");
            Require(largeImg.Bounds.Width > 600 && largeImg.Bounds.Width <= 720,
                $"A large raster (1200x400) uses the available width, got {largeImg.Bounds.Width}.");

            // 3. Compact variants and images inside Buttons stay plain without PanZoomView toolbars.
            Require(!view.ControlFor("icon")!.GetVisualDescendants().OfType<Tereditor.Plugins.UI.Kit.Visualization.PanZoomView>().Any()
                && Math.Abs(view.ControlFor("icon")!.Bounds.Width - 24) < 1, "An icon variant stays 24x24 without a zoom toolbar.");
            Require(!view.ControlFor("avatar")!.GetVisualDescendants().OfType<Tereditor.Plugins.UI.Kit.Visualization.PanZoomView>().Any()
                && Math.Abs(view.ControlFor("avatar")!.Bounds.Width - 40) < 1, "An avatar variant stays 40x40 without a zoom toolbar.");
            Require(!view.ControlFor("btnImg")!.GetVisualDescendants().OfType<Tereditor.Plugins.UI.Kit.Visualization.PanZoomView>().Any(),
                "An Image inside a Button stays plain so clicking activates the button.");

            // 4. Plain wheel over the inline image scrolls the enclosing surface without zooming.
            var surfaceScroll = view.Children.OfType<ScrollViewer>().Single();
            Require(surfaceScroll.Extent.Height > surfaceScroll.Viewport.Height, "The test surface is tall enough to scroll.");
            var anchorLocal = new Point(svgViewer.Bounds.Width * 0.75, svgViewer.Bounds.Height * 0.5);
            var anchorWin = svgViewer.TranslatePoint(anchorLocal, window)!.Value;
            window.MouseWheel(anchorWin, new Vector(0, -3));
            Dispatcher.UIThread.RunJobs();
            Require(svgLevel.Text == "100%" && surfaceScroll.Offset.Y > 0,
                $"Plain wheel scrolls the surface without zooming the image: level={svgLevel.Text}, surfaceY={surfaceScroll.Offset.Y}.");
            surfaceScroll.Offset = default;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // 5. Ctrl+wheel zooms at the pointer and Cmd+wheel reverses it.
            anchorWin = svgViewer.TranslatePoint(anchorLocal, window)!.Value;
            var widthBefore = svgImg.Bounds.Width;
            window.MouseWheel(anchorWin, new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            Require(svgLevel.Text == "113%" && svgImg.Bounds.Width > widthBefore * 1.1 && svgViewer.Offset.X > 0 && surfaceScroll.Offset.Y == 0,
                $"Ctrl+wheel zooms at pointer without scrolling the surface: level={svgLevel.Text}, offset={svgViewer.Offset}, surfaceY={surfaceScroll.Offset.Y}.");
            window.MouseWheel(anchorWin, new Vector(0, -1), RawInputModifiers.Meta);
            Dispatcher.UIThread.RunJobs();
            Require(svgLevel.Text == "100%" && svgViewer.Offset == default, "Cmd+wheel reverses zoom back to fit.");

            // 6. Trackpad magnify and touch pinch (PinchGestureRecognizer + PinchEvent) zoom at the pointer.
            Require(svgViewer.GestureRecognizers.OfType<PinchGestureRecognizer>().Any(),
                "PanZoomView registers a PinchGestureRecognizer for touch pinch on Android and browser.");
            var magnify = new PointerDeltaEventArgs(InputElement.PointerTouchPadGestureMagnifyEvent, svgViewer,
                new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, anchorWin, 0,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None, new Vector(0.5, 0.5));
            svgViewer.RaiseEvent(magnify);
            Require(magnify.Handled && svgLevel.Text == "150%" && svgViewer.Offset.X > 0, "Trackpad pinch zooms at the pointer.");
            FindNamed<Button>(svgPan, "MermaidZoomReset").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var pinch = new PinchEventArgs(2.0, anchorLocal);
            svgViewer.RaiseEvent(pinch);
            Require(pinch.Handled && svgLevel.Text == "200%" && svgViewer.Offset.X > 0, "Touch pinch zooms at the pinch origin.");
            svgViewer.RaiseEvent(new PinchEndedEventArgs());

            // 7. Drag pans the zoomed image.
            var offsetBeforeDrag = svgViewer.Offset;
            var grab = svgViewer.TranslatePoint(new Point(svgViewer.Bounds.Width / 2, svgViewer.Bounds.Height / 2), window)!.Value;
            window.MouseMove(grab);
            window.MouseDown(grab, MouseButton.Left);
            window.MouseMove(grab - new Point(30, 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(grab - new Point(30, 20), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(svgViewer.Offset.X > offsetBeforeDrag.X + 20, $"Drag pans the zoomed image: before={offsetBeforeDrag}, after={svgViewer.Offset}.");

            // 8. Double-click toggles between zoomed and fit (and from fit to 200% at pointer).
            svgViewer.RaiseEvent(new PointerPressedEventArgs(svgViewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, anchorWin, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Require(svgLevel.Text == "100%" && svgViewer.Offset == default, "Double-click while zoomed resets to fit.");
            svgViewer.RaiseEvent(new PointerPressedEventArgs(svgViewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, anchorWin, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Require(svgLevel.Text == "200%" && svgViewer.Offset.X > 0 && svgImg.Source is Avalonia.Svg.Skia.SvgImage,
                "Double-click from fit zooms to 200% at the pointer and keeps vector sharpness.");
            svgViewer.RaiseEvent(new PointerPressedEventArgs(svgViewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, anchorWin, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Require(svgLevel.Text == "100%", "Second double-click returns to fit.");

            // 9. Full-screen button opens the image large in the app's existing preview viewer (vector and raster).
            foreach (var (control, expectVector) in new[] { (view.ControlFor("svg")!, true), (view.ControlFor("large")!, false) })
            {
                var beforeDialogs = DialogWindow.On(window).Count;
                FindNamed<Button>(control, "MermaidFullscreen").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Until(() => DialogWindow.On(window).Count > beforeDialogs);
                var dialog = DialogWindow.On(window)[^1];
                Until(() => dialog.GetVisualDescendants().OfType<Image>().Any(image => image.Name == "DiagramImage" && image.Source is not null));
                var shown = dialog.GetVisualDescendants().OfType<Image>().Single(image => image.Name == "DiagramImage");
                Require(expectVector ? shown.Source is Avalonia.Svg.Skia.SvgImage : shown.Source is Bitmap,
                    $"The large viewer preserves {(expectVector ? "vector" : "raster")} content.");
                dialog.Close();
                Until(() => DialogWindow.On(window).Count == beforeDialogs);
            }
        }
        finally { window.Close(); }
    }

    // An action's openUrl shows the address first; only the user's Open reaches the host. Other schemes never do.
    private static void Links()
    {
        var session = new A2uiSession();
        session.Process([Create("l"), Components("l",
            Node("""{"id":"root","component":"Column","children":["go","bad"]}"""),
            Node("""{"id":"go","component":"Button","child":"goText","action":{"functionCall":{"@call":"openUrl","args":{"url":"https://example.com/docs"}}}}"""),
            Node("""{"id":"goText","component":"Text","text":"Docs"}"""),
            Node("""{"id":"bad","component":"Button","child":"badText","action":{"functionCall":{"@call":"openUrl","args":{"url":"file:///etc/passwd"}}}}"""),
            Node("""{"id":"badText","component":"Text","text":"Bad"}"""))]);
        var host = new FakeHost();
        var (window, view) = Show(session, "l", host);
        Click(view, "go");
        Require(view.PendingLink == "https://example.com/docs" && host.Opened.Count == 0, "An agent link waits with its address shown.");
        view.FollowLink(true);
        Require(host.Opened.SequenceEqual(["https://example.com/docs"]), "Open sends the shown address to the host.");
        Click(view, "bad");
        Require(view.PendingLink is null && host.Opened.Count == 1, "A file: link never opens.");
        Require(host.Sent.Any(message => message["error"] is not null), "A refused link reports an error to the agent.");
        window.Close();
    }

    // Tab headers match the app's other tab strips (12 px text, a 28 px row) and stay one row: seven tabs in a narrow pane scroll sideways.
    private static void TabHeaders()
    {
        var titles = new[] { "Overview", "Merged", "Open", "Closed", "Reviews", "Releases", "Settings" };
        var tabs = string.Join(",", titles.Select((title, index) => $"{{\"title\":\"{title}\",\"child\":\"leaf{index}\"}}"));
        var parts = new List<JsonObject> { Node($$"""{"id":"root","component":"Tabs","tabs":[{{tabs}}]}""") };
        parts.AddRange(titles.Select((title, index) => Node($$"""{"id":"leaf{{index}}","component":"Text","text":"Body {{title}}"}""")));
        var session = new A2uiSession();
        session.Process([Create("tb"), Components("tb", [.. parts])]);
        var (window, view) = Show(session, "tb", new FakeHost(), 260, 300);
        var control = (TabControl)view.ControlFor("root")!;
        var items = control.GetVisualDescendants().OfType<TabItem>().ToArray();
        Require(items.Length == titles.Length, $"tabs: every title has a header, got {items.Length}.");
        foreach (var item in items)
        {
            var text = item.GetVisualDescendants().OfType<TextBlock>().First();
            Require(item.Bounds.Height <= 30, $"tabs: a header is at most 30 px tall, got {item.Bounds.Height}.");
            Require(text.FontSize <= 13, $"tabs: header text is at most 13 px, got {text.FontSize}.");
        }
        Require(items.Select(item => item.Bounds.Top).Distinct().Count() == 1, "tabs: seven tabs stay on one row.");
        var scroller = control.GetVisualDescendants().OfType<ScrollViewer>().First(candidate => candidate.Name == "A2uiTabScroll");
        Require(scroller.Extent.Width > scroller.Viewport.Width && scroller.Viewport.Width <= 260, "tabs: the strip scrolls sideways when the tabs do not fit.");
        Require(items.All(item => item.IsEffectivelyVisible), "tabs: every header is reachable.");
        window.Close();
    }

    // A GFM table in Text draws as a table in the Markdown preview's style (light and dark), scrolls sideways in a narrow pane without
    // clipped cells, keeps A2UI's links and selection in its cells, and a patch keeps the control instances. The Markdown stays raw
    // without a delimiter row, and a hostile table stays prose.
    private static void TextTables()
    {
        const string Table = "Intro line.\n\n| dir | merged | [docs](https://example.com/docs) |\n|:---|---:|:-:|\n| alpha | 12 | **bold** |\n| beta | 7 | x |\n\nAfter the table.";
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var session = new A2uiSession();
                session.Process([Create("tt"), Components("tt",
                    Node("""{"id":"root","component":"Column","children":["body"]}"""),
                    new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = Table })]);
                var host = new FakeHost();
                var (window, view) = Show(session, "tt", host, 260, 360);
                Dispatcher.UIThread.RunJobs();
                var texts = view.GetVisualDescendants().OfType<SelectableTextBlock>().Select(block => block.Inlines?.Text ?? block.Text ?? "").ToArray();
                Require(!texts.Any(text => text.Contains("---", StringComparison.Ordinal) || text.Contains("| dir", StringComparison.Ordinal)), $"{theme}: no raw pipes show, got {string.Join(" / ", texts)}.");
                Require(texts.Contains("alpha") && texts.Contains("After the table.") && texts.Any(text => text.StartsWith("Intro", StringComparison.Ordinal)), $"{theme}: the prose and the cells show.");
                var table = view.GetVisualDescendants().OfType<Panel>().Single(panel => panel.Name == "MarkdownTable");
                var scroller = table.GetVisualDescendants().OfType<ScrollViewer>().First();
                Require(scroller.Extent.Width > scroller.Viewport.Width + 1 && table.Bounds.Width <= 260, $"{theme}: a wide table scrolls sideways inside the pane (extent {scroller.Extent.Width}, viewport {scroller.Viewport.Width}).");
                var cells = table.GetVisualDescendants().OfType<Border>().Where(border => border.Child is SelectableTextBlock).ToArray();
                Require(cells.Length == 9 && cells.All(cell => cell.Bounds.Width >= 99 && ((SelectableTextBlock)cell.Child!).Bounds.Width > 0), $"{theme}: nine cells with room, none clipped.");
                Require(ReferenceEquals(cells[0].Background, Ui.Elevated) && cells[0].BorderBrush == Ui.BorderBrush, $"{theme}: the header takes the preview's header fill and borders.");
                Require(ReferenceEquals(cells[3].Background, Ui.Sidebar) && ReferenceEquals(cells[6].Background, Ui.Surface), $"{theme}: body rows alternate like the preview's.");
                Require(((SelectableTextBlock)cells[0].Child!).Inlines!.OfType<Run>().All(run => run.FontWeight == FontWeight.SemiBold) && ((SelectableTextBlock)cells[4].Child!).TextAlignment == TextAlignment.Right,
                    $"{theme}: the header is semibold and the column alignment holds.");
                // A link in a cell asks first, like a link in other A2UI text.
                var linkCell = cells.Select(cell => (SelectableTextBlock)cell.Child!).First(block => block.Inlines!.OfType<Run>().Any(run => run.GetValue(A2uiText.UrlProperty) is not null));
                linkCell.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                var rect = linkCell.TextLayout.HitTestTextPosition(1);
                var at = linkCell.TranslatePoint(new Point(rect.X + 2, rect.Y + rect.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Require(view.PendingLink == "https://example.com/docs" && host.Opened.Count == 0, $"{theme}: a click on a link in a cell asks before it opens.");
                view.FollowLink(false);
                var alpha = cells.Select(cell => (SelectableTextBlock)cell.Child!).First(block => block.Inlines!.Text == "alpha");
                alpha.SelectAll();
                Require(alpha.SelectedText == "alpha", $"{theme}: cell text is selectable.");
                // A patch that changes only the closing line keeps the table and the instances.
                var instance = view.ControlFor("body");
                session.Process([Components("tt", new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = Table.Replace("After the table.", "After it.", StringComparison.Ordinal) })]);
                Dispatcher.UIThread.RunJobs();
                Require(ReferenceEquals(view.ControlFor("body"), instance) && table.GetVisualAncestors().Contains(view) && alpha.SelectedText == "alpha", $"{theme}: a patch keeps the Text control, the table and its selection.");
                // A text with no table becomes one and goes back, on the same control.
                session.Process([Components("tt", new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = "Just text | with a pipe\n--- not a table" })]);
                Dispatcher.UIThread.RunJobs();
                Require(ReferenceEquals(view.ControlFor("body"), instance) && !view.GetVisualDescendants().OfType<Panel>().Any(panel => panel.Name == "MarkdownTable"), $"{theme}: without a delimiter row the Markdown stays text.");
                var rows = string.Join("\n", Enumerable.Range(0, 300).Select(index => $"| r{index} | v |"));
                session.Process([Components("tt", new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = "| a | b |\n|---|---|\n" + rows })]);
                Dispatcher.UIThread.RunJobs();
                Require(!view.GetVisualDescendants().OfType<Panel>().Any(panel => panel.Name == "MarkdownTable"), $"{theme}: a table with too many rows stays text.");
                window.Close();
            }
        }
        finally { Ui.Apply(original); }
    }

    // A fenced code block in Text (the user's screenshot: a ```text tree) draws as code: the code font, its lines and indents kept, no
    // stray backticks, sideways scrolling in a narrow pane instead of reflowing, selectable and part of the selection the agent reads.
    // An unclosed fence runs to the end, ~~~ fences work, and inline `code` and a ``` inside a line stay inline.
    private static void TextCode()
    {
        const string Tree = "Status: **unreachable**\n\n```text\nMac (tsh / kubectl)\n  └── Teleport Proxy (portal.example.com)\n      ├── portal / neon-pages / seed\n      └── Kubernetes Cluster: outer-k3s with a long line that must not wrap\n```\nAfter `the` tree.";
        var parts = A2uiText.Parts(Tree);
        Require(parts.Count == 3 && parts[1] is A2uiText.Code { Language: "text" } code && code.Text.StartsWith("Mac (tsh", StringComparison.Ordinal) && code.Text.Contains("\n  └── Teleport", StringComparison.Ordinal) && !code.Text.Contains('`', StringComparison.Ordinal),
            "code: the fence becomes one code part with its language and its lines, indents kept.");
        Require(A2uiText.Parts("~~~\na\n~~~").Single() is A2uiText.Code { Language: "", Text: "a" } && A2uiText.Parts("x\n```py\nopen") is [A2uiText.Prose, A2uiText.Code { Language: "py", Text: "open" }]
            && A2uiText.Parts("use ```inline``` here").Single() is A2uiText.Prose && A2uiText.Parts("```\na\n~~~\nb\n```").Single() is A2uiText.Code { Text: "a\n~~~\nb" },
            "code: ~~~ fences, an unclosed fence, a fence inside a line and a closing fence of the other kind behave as in GFM.");
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var session = new A2uiSession();
                session.Process([Create("tc"), Components("tc",
                    Node("""{"id":"root","component":"Column","children":["body"]}"""),
                    new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = Tree })]);
                var (window, view) = Show(session, "tc", new FakeHost(), 260, 400);
                Dispatcher.UIThread.RunJobs();
                var frame = view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "A2uiCode");
                var block = frame.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
                Require(block.FontFamily == Ui.CodeFont && block.TextWrapping == TextWrapping.NoWrap && (block.Inlines?.Text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Contains("  └── Teleport", StringComparison.Ordinal),
                    $"{theme}: the code shows in the code font, unwrapped, indents kept.");
                Require(ReferenceEquals(frame.Background, Ui.Elevated), $"{theme}: the code box takes the preview's code fill.");
                var texts = view.GetVisualDescendants().OfType<SelectableTextBlock>().Select(text => text.Inlines?.Text ?? text.Text ?? "").ToArray();
                Require(!texts.Any(text => text.Contains('`', StringComparison.Ordinal)), $"{theme}: no backticks show, got {string.Join(" / ", texts)}.");
                var scroller = frame.GetVisualDescendants().OfType<ScrollViewer>().First();
                Require(scroller.Extent.Width > scroller.Viewport.Width + 1 && frame.Bounds.Width <= 260, $"{theme}: a long line scrolls sideways inside the pane (extent {scroller.Extent.Width}, viewport {scroller.Viewport.Width}).");
                block.SelectAll();
                var selection = view.ReadSelection();
                Require(selection.Text.Contains("Teleport Proxy", StringComparison.Ordinal) && selection.Transcript.Contains("Kubernetes Cluster", StringComparison.Ordinal), $"{theme}: code is selectable and part of what the agent reads.");
                window.Close();
            }
        }
        finally { Ui.Apply(original); }
    }

    // One drag selects across text components, headings, lists, tables, code, cards and columns, in reading order; Select All
    // takes the whole surface; copy and the reported selection hold the same lines. Buttons and inputs keep their own input.
    private static void SurfaceSelection()
    {
        var session = new A2uiSession();
        session.Process([Create("all"), Components("all",
            Node("""{"id":"root","component":"Column","children":["title","row","card","field","go"]}"""),
            Node("""{"id":"title","component":"Text","text":"# Heading"}"""),
            Node("""{"id":"row","component":"Row","children":["left","right"]}"""),
            Node("""{"id":"left","component":"Column","weight":1,"children":["l1","l2"]}"""),
            Node("""{"id":"right","component":"Column","weight":1,"children":["r1"]}"""),
            Node("""{"id":"l1","component":"Text","text":"Left one"}"""),
            Node("""{"id":"l2","component":"Text","text":"Left two"}"""),
            Node("""{"id":"r1","component":"Text","text":"Right one"}"""),
            Node("""{"id":"card","component":"Card","child":"body"}"""),
            new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = "- item\n\n| a | b |\n|---|---|\n| c | d |\n\n```sh\nls `x`\n```\n\nLast words" },
            Node("""{"id":"field","component":"TextField","label":"Name","value":{"@path":"/name"}}"""),
            Node("""{"id":"go","component":"Button","child":"goText","action":{"event":{"name":"go"}}}"""),
            Node("""{"id":"goText","component":"Text","text":"Press"}""")),
            Data("all", "/name", "typed")]);
        const string All = "Heading\nLeft one\nLeft two\nRight one\n• item\na\nb\nc\nd\nls `x`\nLast words";
        var host = new FakeHost();
        var (window, view) = Show(session, "all", host, 480, 700);
        SelectableTextBlock Block(string text) => view.GetVisualDescendants().OfType<SelectableTextBlock>()
            .Single(block => (block.Inlines is { Count: > 0 } inlines ? inlines.Text : block.Text) == text);
        Point At(SelectableTextBlock block, int index, double right = 1)
        {
            var cell = block.TextLayout.HitTestTextPosition(index);
            return block.TranslatePoint(new Point(cell.X + right, cell.Y + cell.Height / 2), window)!.Value;
        }
        void Drag(Point from, Point to)
        {
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        void Key(PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.Control);
            window.KeyReleaseQwerty(key, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
        }
        string? Clipboard() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult()?.ReplaceLineEndings("\n");

        var (title, last) = (Block("Heading"), Block("Last words"));
        Drag(At(title, 0), At(last, 4));
        var selection = view.ReadSelection();
        Require(selection.Text == All[..^6], $"A drag selects every block between, in reading order, got '{selection.Text}'.");
        Require(selection.StartLine == 1 && selection.EndLine == 11, $"The reported lines cover the blocks, got {selection.StartLine}-{selection.EndLine}.");
        Key(PhysicalKey.C);
        Until(() => Clipboard() == All[..^6]);

        // Backwards, from the right column into the left one.
        Drag(At(Block("Right one"), 5), At(Block("Left one"), 5));
        Require(view.ReadSelection().Text == "one\nLeft two\nRight", $"A backward drag across columns selects in reading order, got '{view.ReadSelection().Text}'.");

        // Into the left column's second block, though the right column's block above it comes later in reading order.
        Drag(At(title, 0), At(Block("Left two"), 4));
        Require(view.ReadSelection().Text == "Heading\nLeft one\nLeft", $"The block under the pointer ends the selection, got '{view.ReadSelection().Text}'.");

        // Shift+click extends from where the selection began.
        var there = At(Block("Right one"), 5);
        window.MouseDown(there, MouseButton.Left, RawInputModifiers.Shift);
        window.MouseUp(there, MouseButton.Left, RawInputModifiers.Shift);
        Dispatcher.UIThread.RunJobs();
        Require(view.ReadSelection().Text == "Heading\nLeft one\nLeft two\nRight", $"Shift+click extends the selection, got '{view.ReadSelection().Text}'.");

        // Select All from a focused text block takes the surface, not the words of the button or the input.
        Key(PhysicalKey.A);
        Require(view.ReadSelection().Text == All, $"Select All takes the whole surface, got '{view.ReadSelection().Text}'.");
        Require(Block("Press").SelectionStart == Block("Press").SelectionEnd, "A button's words are not selected.");
        Key(PhysicalKey.C);
        Until(() => Clipboard() == All);

        // The block's own menu Copy copies the whole selection too.
        Block("Left two").Copy();
        Dispatcher.UIThread.RunJobs();
        Until(() => Clipboard() == All);

        // A click beside the words clears the selection, and Select All there selects again.
        var beside = view.TranslatePoint(new Point(view.Bounds.Width - 3, view.Bounds.Height - 3), window)!.Value;
        window.MouseDown(beside, MouseButton.Left);
        window.MouseUp(beside, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Require(view.ReadSelection().Text.Length == 0, $"A click beside the text clears it, got '{view.ReadSelection().Text}'.");
        Key(PhysicalKey.A);
        Require(view.ReadSelection().Text == All, "Select All works from beside the words.");

        // An input keeps its own Select All and typing, and focus moving there keeps one selection whole.
        var box = view.GetVisualDescendants().OfType<TextBox>().Single(input => input.IsEffectivelyVisible);
        Drag(At(title, 0), At(Block("Left one"), 4));
        box.Focus();
        Dispatcher.UIThread.RunJobs();
        Require(view.ReadSelection().Text == "Heading\nLeft", $"The selection outlives focus, got '{view.ReadSelection().Text}'.");
        Key(PhysicalKey.A);
        Require(box.SelectedText == "typed" && view.ReadSelection().Text == "Heading\nLeft", "Select All in an input selects the input's text.");

        // The button still answers a click.
        var button = view.GetVisualDescendants().OfType<Button>().Single(control => control.IsEffectivelyVisible && control.Classes.Contains("a2ui-button"));
        var press = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(press, MouseButton.Left);
        window.MouseUp(press, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Require(host.Sent.Count == 1, $"The button still acts, sent {host.Sent.Count}.");
        window.Close();

        // A drag starting inside the first character's left sidebearing (left of the glyph's ink, as FreeType hits on Linux
        // headings) still starts on the text block and selects across blocks.
        var narrow = new A2uiSession();
        narrow.Process([Create("sb"), Components("sb",
            Node("""{"id":"root","component":"Column","children":["head","tail"]}"""),
            Node("""{"id":"head","component":"Text","text":"# .Heading"}"""),
            Node("""{"id":"tail","component":"Text","text":"Tail words"}"""))]);
        var (sbWindow, sbView) = Show(narrow, "sb", new FakeHost(), 480, 300);
        try
        {
            sbWindow.FontFamily = Ui.CodeFont;
            sbWindow.UpdateLayout();
            var head = sbView.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => (block.Inlines?.Text ?? block.Text) == ".Heading");
            var tail = sbView.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => (block.Inlines?.Text ?? block.Text) == "Tail words");
            var ink = head.TextLayout.TextLines[0].TextRuns.OfType<Avalonia.Media.TextFormatting.ShapedTextRun>().First().GlyphRun.InkBounds;
            Require(ink.Left > 1, $"The sidebearing check needs ink starting past x=1, got {ink}.");
            Point In(SelectableTextBlock block, int index)
            {
                var cell = block.TextLayout.HitTestTextPosition(index);
                return block.TranslatePoint(new Point(cell.X + 1, cell.Y + cell.Height / 2), sbWindow)!.Value;
            }
            sbWindow.MouseDown(In(head, 0), MouseButton.Left);
            sbWindow.MouseMove(In(tail, 4), RawInputModifiers.LeftMouseButton);
            sbWindow.MouseUp(In(tail, 4), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Require(sbView.ReadSelection().Text == ".Heading\nTail", $"A drag from a character's left sidebearing selects across blocks, got '{sbView.ReadSelection().Text}'.");
        }
        finally { sbWindow.Close(); }
    }

    // Selecting over inline code paints like selecting ordinary words: the selection covers the code's fill on every line the
    // code wraps to, and the selected, copied and reported text keep the code's characters without the backticks.
    private static void TextCodeSelection()
    {
        const string Code = "cd ~/Projects/agents/antigravity-remote && agy --remote-agent --workspace /srv/checkouts/tereditor";
        const string Shown = "Run " + Code + " and then wait.";
        var session = new A2uiSession();
        session.Process([Create("ts"), Components("ts", Node("""{"id":"root","component":"Column","children":["body"]}"""),
            new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = "Run `" + Code + "` and then wait." })]);
        var original = Ui.Theme;
        try
        {
            foreach (var theme in Tereditor.UI.Rendering.Themes.All)
            {
                Ui.Apply(theme);
                var (window, view) = Show(session, "ts", new FakeHost(), 260, 500);
                var block = view.GetVisualDescendants().OfType<SelectableTextBlock>().Single(text => text.Classes.Contains("a2ui-text"));
                var lines = block.TextLayout.HitTestTextRange(4, Code.Length).Count();
                Require(lines > 2, $"{theme.Id}: the sample's code wraps over several lines, got {lines}.");
                var plain = Backgrounds(window, block, Shown.Length);

                // A drag from the words before the code to the words after it.
                Point At(int index)
                {
                    var cell = block.TextLayout.HitTestTextPosition(index);
                    return block.TranslatePoint(new Point(cell.X + 1, cell.Y + cell.Height / 2), window)!.Value;
                }
                var (from, to) = (1, Shown.Length - 3);
                window.MouseDown(At(from), MouseButton.Left);
                window.MouseMove(At(to), RawInputModifiers.LeftMouseButton);
                window.MouseUp(At(to), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                var expected = Shown[from..to];
                Require(block.SelectedText == expected, $"{theme.Id}: the drag selects across the code, got '{block.SelectedText}'.");
                Require(view.ReadSelection() is { StartLine: 1, EndLine: 1 } selection && selection.Text == expected && selection.Transcript == Shown + "\n",
                    $"{theme.Id}: the reported selection is the shown text, got '{view.ReadSelection().Text}'.");
                block.Copy();
                Dispatcher.UIThread.RunJobs();
                Require(window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == expected, $"{theme.Id}: copy takes the selected characters.");

                var marked = Backgrounds(window, block, Shown.Length);
                var ordinary = marked[2];
                Require(ordinary != plain[2], $"{theme.Id}: selected ordinary text changes color.");
                for (var index = from; index < to; index++)
                    Require(Shown[index] == ' ' && (index < 4 || index >= 4 + Code.Length) || marked[index] == ordinary,
                        $"{theme.Id}: selected character {index} '{Shown[index]}' shows {marked[index]}, not the selection color {ordinary}.");
                Require(marked[to] == plain[to], $"{theme.Id}: text after the selection stays as it was.");

                // Half of the code: the rest keeps the code's own fill.
                block.SelectionStart = 4;
                block.SelectionEnd = 4 + Code.Length / 2;
                Dispatcher.UIThread.RunJobs();
                var half = Backgrounds(window, block, Shown.Length);
                Require(half[4] == ordinary && half[^2] == plain[^2], $"{theme.Id}: a part of the code takes the selection color.");
                Require(half[4 + Code.Length - 1] == plain[4 + Code.Length - 1] && plain[4] != plain[0], $"{theme.Id}: code that is not selected keeps its fill.");
                window.Close();
            }
        }
        finally { Ui.Apply(original); }
    }

    // The color behind each character of a text block: the most common one in the strip above the glyphs of the character's
    // cell in the rendered frame.
    private static List<(int R, int G, int B)> Backgrounds(Window window, SelectableTextBlock block, int length)
    {
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
        using var buffer = frame.Lock();
        var origin = block.TranslatePoint(default, window)!.Value;
        var rgba = buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888;
        var colors = new List<(int, int, int)>(length);
        var bytes = new byte[4];
        for (var index = 0; index < length; index++)
        {
            var cell = block.TextLayout.HitTestTextRange(index, 1).First().Translate(new Vector(origin.X, origin.Y));
            var seen = new Dictionary<(int, int, int), int>();
            // Skip the edge pixels, which blend with the neighbors; a narrow cell (a proportional font's 't' or 'i') has no inner
            // pixel to skip, so it reads the pixel at its center.
            var (first, last) = ((int)Math.Ceiling(cell.Left) + 1, (int)cell.Right - 1);
            if (last <= first) (first, last) = ((int)cell.Center.X, (int)cell.Center.X + 1);
            for (var y = (int)Math.Ceiling(cell.Top); y < (int)Math.Ceiling(cell.Top) + 2; y++)
                for (var x = first; x < last; x++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(buffer.Address + y * buffer.RowBytes + x * 4, bytes, 0, 4);
                    var color = rgba ? (bytes[0], bytes[1], bytes[2]) : ((int)bytes[2], (int)bytes[1], (int)bytes[0]);
                    seen[color] = seen.GetValueOrDefault(color) + 1;
                }
            colors.Add(seen.Count == 0 ? default : seen.MaxBy(pair => pair.Value).Key);
        }
        return colors;
    }

    // A ```mermaid block in Text draws as a diagram through the app's own renderer (no network), fitted to a narrow pane, with zoom and
    // full screen; it renders again in the other theme's colors when the theme changes while it shows. A broken diagram says why and
    // shows its source as code.
    private static void TextMermaid()
    {
        if (Tereditor.Plugins.UI.Kit.Visualization.MermanNative.Version is null) throw new InvalidOperationException("mermaid: the Merman library must load for this check.");
        const string Text = "Topology:\n\n```mermaid\ngraph TD\n  Mac --> Proxy\n  Proxy --> Cluster\n  Proxy --> Portal\n```\n\nBroken:\n\n```mermaid\nnot a diagram at all\n```";
        var original = Ui.Theme;
        try
        {
            Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve("light"));
            var session = new A2uiSession();
            session.Process([Create("tm"), Components("tm",
                Node("""{"id":"root","component":"Column","children":["body"]}"""),
                new JsonObject { ["id"] = "body", ["component"] = "Text", ["text"] = Text })]);
            var (window, view) = Show(session, "tm", new FakeHost(), 240, 700);
            var blocks = view.GetVisualDescendants().OfType<Tereditor.Plugins.UI.Kit.Visualization.MermaidBlock>().ToArray();
            Require(blocks.Length == 2, $"mermaid: both fences become diagram blocks, got {blocks.Length}.");
            var renders = 0;
            blocks[0].Rendered += () => renders++;
            void Settle(Func<bool> done, string what)
            {
                var deadline = DateTime.UtcNow.AddSeconds(20);
                while (!done() && DateTime.UtcNow < deadline) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
                Require(done(), "mermaid: " + what);
            }
            Control? Named(Control root, string name) => root.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == name);
            Settle(() => Named(blocks[0], "MermaidInline") is not null && Named(blocks[1], "MermaidError") is not null, "the diagram renders and the broken one fails.");
            Settle(() => Named(blocks[0], "MermaidInline")!.Bounds.Width > 0, "the diagram is laid out.");
            Require(Named(blocks[0], "MermaidInline")!.Bounds.Width <= 240 && Named(blocks[0], "MermaidFullscreen") is not null && Named(blocks[0], "MermaidZoomIn") is not null,
                "mermaid: the diagram fits the narrow pane and offers zoom and full screen.");
            var mermaidViewer = (ScrollViewer)Named(blocks[0], "MermaidInline")!;
            var mermaidLevel = (TextBlock)Named(blocks[0], "MermaidZoomLevel")!;
            var mermaidAnchor = new Point(mermaidViewer.Bounds.Width * 0.6, mermaidViewer.Bounds.Height * 0.5);
            var mermaidAnchorWin = mermaidViewer.TranslatePoint(mermaidAnchor, window)!.Value;
            Require(mermaidViewer.GestureRecognizers.OfType<PinchGestureRecognizer>().Any(),
                "mermaid: block supports touch pinch.");
            var mermaidPinch = new PinchEventArgs(1.5, mermaidAnchor);
            mermaidViewer.RaiseEvent(mermaidPinch);
            Require(mermaidPinch.Handled && mermaidLevel.Text == "150%" && mermaidViewer.Offset.X > 0, "mermaid: touch pinch zooms at pointer.");
            mermaidViewer.RaiseEvent(new PinchEndedEventArgs());
            mermaidViewer.RaiseEvent(new PointerPressedEventArgs(mermaidViewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, mermaidAnchorWin, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Require(mermaidLevel.Text == "100%" && mermaidViewer.Offset == default, "mermaid: double-click resets zoomed block to fit.");
            mermaidViewer.RaiseEvent(new PointerPressedEventArgs(mermaidViewer, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true), window, mermaidAnchorWin, 0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, clickCount: 2));
            Dispatcher.UIThread.RunJobs();
            Require(mermaidLevel.Text == "200%" && mermaidViewer.Offset.X > 0, "mermaid: double-click from fit zooms to 200% at pointer.");
            var broken = Named(blocks[1], "MermaidError")!;
            Require(broken.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.StartsWith("Diagram failed to render", StringComparison.Ordinal) == true)
                && Named(broken, "A2uiCode")?.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Inlines?.Text?.Contains("not a diagram at all", StringComparison.Ordinal) == true,
                "mermaid: a broken diagram says why and shows its source as code.");
            Require(!view.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => (text.Inlines?.Text ?? text.Text ?? "").Contains("```", StringComparison.Ordinal)), "mermaid: no fence shows as text.");
            var before = renders;
            Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve("dark"));
            Settle(() => renders > before && Named(blocks[0], "MermaidInline") is not null, "a theme change renders the diagram again in the new colors.");
            window.Close();
        }
        finally { Ui.Apply(original); }
    }

    // Markdown links inside a Text component are real links, light and dark, with real pointer events: a click asks first (the
    // second line's link too), a right click offers Copy link and Open link, a drag still selects text, and a link that is not
    // http(s) stays a plain label.
    private static void TextLinks()
    {
        var session = new A2uiSession();
        session.Process([Create("t"), Components("t",
            Node("""{"id":"root","component":"Column","children":["body"]}"""),
            Node("""{"id":"body","component":"Text","text":"First line.\nSee [the docs](https://example.com/docs?a=1) and [local](file:///etc/passwd) now."}"""))]);
        var original = Ui.Theme;
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var host = new FakeHost();
                var (window, view) = Show(session, "t", host, 420, 160);
                Dispatcher.UIThread.RunJobs();
                var block = view.GetVisualDescendants().OfType<SelectableTextBlock>().First(b => b.Classes.Contains("a2ui-text"));
                var inlines = block.Inlines!.OfType<Run>().ToArray();
                var docs = inlines.Single(run => run.Text == "the docs");
                Require(docs.GetValue(A2uiText.UrlProperty) == "https://example.com/docs?a=1" && inlines.Single(run => run.Text == "local").GetValue(A2uiText.UrlProperty) is null,
                    $"{theme}: an http label is a link and a file: label is not.");
                // The label's position: ask the text layout for the rectangle of its first character.
                var offset = "First line.".Length + Environment.NewLine.Length + "See ".Length + 2;
                var rect = block.TextLayout.HitTestTextPosition(offset);
                var at = block.TranslatePoint(new Point(rect.X + 2, rect.Y + rect.Height / 2), window)!.Value;
                Require(A2uiText.LinkAt(block, new Point(rect.X + 2, rect.Y + rect.Height / 2)) == "https://example.com/docs?a=1", $"{theme}: the point sits on the link.");
                window.MouseMove(at);
                Require(block.Cursor is not null, $"{theme}: the pointer is a hand over a link.");
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Require(view.PendingLink == "https://example.com/docs?a=1" && host.Opened.Count == 0, $"{theme}: a click on the link asks before it opens.");
                view.FollowLink(false);
                window.MouseDown(at, MouseButton.Right);
                window.MouseUp(at, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Require(view.LinkMenu?.Items.OfType<MenuItem>().Select(item => item.Header as string).SequenceEqual(["Copy link", "Open link"]) == true, $"{theme}: a right click offers Copy link and Open link.");
                Require(view.PendingLink is null && host.Opened.Count == 0, $"{theme}: a right click does not follow the link.");
                view.LinkMenu!.Items.OfType<MenuItem>().First().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Until(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == "https://example.com/docs?a=1");
                view.LinkMenu.Close();
                // Selection: a drag across the first line selects it and does not ask to open anything.
                var first = block.TranslatePoint(new Point(2, block.TextLayout.HitTestTextPosition(0).Height / 2), window)!.Value;
                var end = block.TranslatePoint(new Point(block.TextLayout.HitTestTextPosition(5).X + 1, first.Y - block.TranslatePoint(new Point(0, 0), window)!.Value.Y), window)!.Value;
                window.MouseDown(first, MouseButton.Left);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                window.MouseUp(end, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Require(block.SelectionStart != block.SelectionEnd && view.PendingLink is null, $"{theme}: a drag still selects text.");
                // A drag that starts on the link selects and does not open it.
                block.ClearSelection();
                var dragEnd = new Point(at.X + 20, at.Y);
                window.MouseDown(at, MouseButton.Left);
                window.MouseMove(dragEnd, RawInputModifiers.LeftMouseButton);
                window.MouseUp(dragEnd, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Require(view.PendingLink is null, $"{theme}: a drag from a link does not open it.");
                if (Environment.GetEnvironmentVariable("TEREDITOR_A2UI_GALLERY") is { Length: > 0 } folder)
                {
                    Directory.CreateDirectory(folder);
                    using var frame = window.CaptureRenderedFrame();
                    frame?.Save(Path.Combine(folder, $"text-link-{theme}.png"), PngBitmapEncoderOptions.Default);
                }
                window.Close();
            }
        }
        finally { Ui.Apply(original); }
    }

    // A right click on a link button offers Copy link and Open link, light and dark; Copy link puts the address on the clipboard,
    // Open link asks first, and a button that is not an openable link keeps no menu. Frames are saved when TEREDITOR_A2UI_GALLERY is set.
    private static void LinkMenu()
    {
        var session = new A2uiSession();
        session.Process([Create("m"), Components("m",
            Node("""{"id":"root","component":"Column","children":["go","plain","bad"]}"""),
            Node("""{"id":"go","component":"Button","variant":"borderless","child":"goText","action":{"functionCall":{"@call":"openUrl","args":{"url":"https://example.com/a?b=1#top"}}}}"""),
            Node("""{"id":"goText","component":"Text","text":"Docs link"}"""),
            Node("""{"id":"plain","component":"Button","child":"plainText","action":{"event":{"name":"go"}}}"""),
            Node("""{"id":"plainText","component":"Text","text":"Plain"}"""),
            Node("""{"id":"bad","component":"Button","child":"badText","action":{"functionCall":{"@call":"openUrl","args":{"url":"file:///etc/passwd"}}}}"""),
            Node("""{"id":"badText","component":"Text","text":"Bad"}"""))]);
        var original = Ui.Theme;
        var frames = new List<byte[]>();
        try
        {
            foreach (var theme in new[] { "light", "dark" })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                var host = new FakeHost();
                var (window, view) = Show(session, "m", host, 360, 200);
                Dispatcher.UIThread.RunJobs();
                var link = (Control)view.ControlFor("go")!;
                var inner = link.GetVisualDescendants().OfType<SelectableTextBlock>().First();
                var args = new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = inner };
                inner.RaiseEvent(args);
                Dispatcher.UIThread.RunJobs();
                Require(args.Handled, $"{theme}: the link answers a right click with its own menu.");
                var menu = view.LinkMenu?.Items.OfType<MenuItem>().ToArray() ?? [];
                Require(menu.Select(item => item.Header as string).SequenceEqual(["Copy link", "Open link"]), $"{theme}: a right click on a link offers Copy link and Open link, got [{string.Join(", ", menu.Select(item => item.Header))}].");
                Require(host.Opened.Count == 0 && view.PendingLink is null, $"{theme}: a right click does not follow the link.");
                menu[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Until(() => window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult() == "https://example.com/a?b=1#top");
                menu[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Require(view.PendingLink == "https://example.com/a?b=1#top" && host.Opened.Count == 0, $"{theme}: Open link waits for the user's confirmation.");
                view.FollowLink(false);
                var linkMenuBefore = view.LinkMenu;
                foreach (var key in new[] { "plain", "bad" })
                {
                    var other = (Control)view.ControlFor(key)!;
                    var text = other.GetVisualDescendants().OfType<SelectableTextBlock>().First();
                    var otherArgs = new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = text };
                    text.RaiseEvent(otherArgs);
                    Require(!otherArgs.Handled || ReferenceEquals(view.LinkMenu, linkMenuBefore), $"{theme}: '{key}' is not a link and keeps its own menu.");
                }
                Click(view, "go");
                view.FollowLink(false);
                using var frame = window.CaptureRenderedFrame();
                Require(frame is not null, $"{theme}: no frame.");
                using var stream = new MemoryStream();
                frame!.Save(stream, PngBitmapEncoderOptions.Default);
                frames.Add(stream.ToArray());
                if (Environment.GetEnvironmentVariable("TEREDITOR_A2UI_GALLERY") is { Length: > 0 } folder)
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllBytes(Path.Combine(folder, $"link-menu-{theme}.png"), frames[^1]);
                }
                window.Close();
            }
        }
        finally { Ui.Apply(original); }
        Require(!frames[0].SequenceEqual(frames[1]), "The link draws differently in light and dark.");
    }

    /// <summary>Presses and releases at the middle of a control as a mouse or a finger does; the platform decides what is under the point.</summary>
    internal static void Press(Window window, Control target, bool touch, double? x = null)
    {
        window.UpdateLayout();
        // Hit testing answers from the last rendered scene.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var at = target.TranslatePoint(new Point(x ?? target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        Require(target.IsEffectivelyVisible && new Rect(window.ClientSize).Contains(at), $"The press at {at} is inside the window.");
        if (touch) window.TouchEnd(window.TouchBegin(at, RawInputModifiers.None), at, RawInputModifiers.None);
        else
        {
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The text block that shows these words.</summary>
    internal static SelectableTextBlock Words(Visual holder, string words) =>
        holder.GetVisualDescendants().OfType<SelectableTextBlock>().First(block => (block.Inlines is { Count: > 0 } inlines ? inlines.Text : block.Text) == words);

    // A press on the words of a clickable control is a press on the control, once, with mouse and touch: buttons (plain, with a link, a
    // table or code as their label, with an icon beside it), modal triggers, checkbox labels, options and tab headers. A disabled button
    // stays silent. Words outside such a control, a card's too, stay selectable, and a label that moves out of a button becomes so.
    private static void Presses()
    {
        foreach (var touch in new[] { false, true })
        {
            var how = touch ? "touch" : "mouse";
            var session = new A2uiSession();
            session.Process([Create("p"),
                Components("p",
                    Node("""{"id":"root","component":"Column","children":["go","link","table","code","pair","off","agree","one","chips","tabs","ask","askButton","askOff","card"]}"""),
                    Node("""{"id":"go","component":"Button","child":"goText","action":{"event":{"name":"go"}}}"""),
                    Node("""{"id":"goText","component":"Text","text":"Send it"}"""),
                    Node("""{"id":"link","component":"Button","child":"linkText","action":{"event":{"name":"link"}}}"""),
                    Node("""{"id":"linkText","component":"Text","text":"[Linked label](https://example.com/a)"}"""),
                    Node("""{"id":"table","component":"Button","child":"tableText","action":{"event":{"name":"table"}}}"""),
                    Node("""{"id":"tableText","component":"Text","text":"| head |\n|---|\n| cell |"}"""),
                    Node("""{"id":"code","component":"Button","child":"codeText","action":{"event":{"name":"code"}}}"""),
                    Node("""{"id":"codeText","component":"Text","text":"```\nmake all\n```"}"""),
                    Node("""{"id":"pair","component":"Button","variant":"borderless","child":"pairRow","action":{"event":{"name":"pair"}}}"""),
                    Node("""{"id":"pairRow","component":"Row","children":["pairIcon","pairText"]}"""),
                    Node("""{"id":"pairIcon","component":"Icon","name":"home"}"""),
                    Node("""{"id":"pairText","component":"Text","text":"Go home"}"""),
                    Node("""{"id":"off","component":"Button","child":"offText","@checks":[{"condition":{"@path":"/ready"},"message":"Not ready"}],"action":{"event":{"name":"off"}}}"""),
                    Node("""{"id":"offText","component":"Text","text":"Not yet"}"""),
                    Node("""{"id":"agree","component":"CheckBox","label":"I agree","value":{"@path":"/agree"}}"""),
                    Node("""{"id":"one","component":"ChoicePicker","variant":"mutuallyExclusive","options":[{"label":"Alpha","value":"a"},{"label":"Beta","value":"b"}],"value":{"@path":"/one"}}"""),
                    Node("""{"id":"chips","component":"ChoicePicker","variant":"multipleSelection","displayStyle":"chips","options":[{"label":"Red","value":"r"},{"label":"Blue","value":"b"}],"value":{"@path":"/chips"}}"""),
                    Node("""{"id":"tabs","component":"Tabs","tabs":[{"title":"First tab","child":"tabOne"},{"title":"Second tab","child":"tabTwo"}]}"""),
                    Node("""{"id":"tabOne","component":"Text","text":"In the first"}"""),
                    Node("""{"id":"tabTwo","component":"Text","text":"In the second"}"""),
                    Node("""{"id":"ask","component":"Modal","trigger":"askText","content":"askBody"}"""),
                    Node("""{"id":"askText","component":"Text","text":"Tell me more"}"""),
                    Node("""{"id":"askBody","component":"Text","text":"More words"}"""),
                    Node("""{"id":"askButton","component":"Modal","trigger":"opener","content":"openerBody"}"""),
                    Node("""{"id":"opener","component":"Button","child":"openerText","action":{"event":{"name":"opener"}}}"""),
                    Node("""{"id":"openerText","component":"Text","text":"Open the box"}"""),
                    Node("""{"id":"openerBody","component":"Text","text":"Box words"}"""),
                    Node("""{"id":"askOff","component":"Modal","trigger":"offOpener","content":"offBody"}"""),
                    Node("""{"id":"offOpener","component":"Button","child":"offOpenerText","@checks":[{"condition":{"@path":"/ready"},"message":"Not ready"}],"action":{"event":{"name":"offOpener"}}}"""),
                    Node("""{"id":"offOpenerText","component":"Text","text":"Closed box"}"""),
                    Node("""{"id":"offBody","component":"Text","text":"Hidden words"}"""),
                    Node("""{"id":"card","component":"Card","child":"cardText"}"""),
                    Node("""{"id":"cardText","component":"Text","text":"Words in a card"}""")),
                Data("p", "/ready", JsonValue.Create(false)), Data("p", "/agree", JsonValue.Create(false)),
                Data("p", "/one", new JsonArray("a")), Data("p", "/chips", new JsonArray())]);
            var host = new FakeHost();
            var (window, view) = Show(session, "p", host, 480, 1100);
            try
            {
                string[] Names() => [.. host.Sent.Select(message => message["action"]?["name"]?.GetValue<string>() ?? "")];
                bool Modal() => view.GetVisualDescendants().OfType<Button>().Any(button => button.Classes.Contains("a2ui-modal-close") && button.IsEffectivelyVisible);
                void CloseModal()
                {
                    Press(window, view.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("a2ui-modal-close")), touch);
                    Require(!Modal(), $"{how}: the modal closes.");
                }

                foreach (var (name, label) in new[] { ("go", "Send it"), ("link", "Linked label"), ("table", "cell"), ("code", "make all"), ("pair", "Go home") })
                {
                    host.Sent.Clear();
                    host.UserAction.Clear();
                    var words = Words(view, label);
                    Press(window, words, touch);
                    Require(Names().SequenceEqual([name]) && host.UserAction.SequenceEqual([true]), $"{how}: a press on the label of '{name}' fires it once, got [{string.Join(", ", Names())}].");
                    Require(words.SelectedText is null or "" && view.PendingLink is null, $"{how}: the press on '{name}' selects nothing and opens no link of its own.");
                }
                host.Sent.Clear();
                Press(window, (Control)view.ControlFor("go")!, touch, x: 3);
                Require(Names().SequenceEqual(["go"]), $"{how}: a press on the button's edge fires it once too.");
                host.Sent.Clear();
                Press(window, Words(view, "Not yet"), touch);
                Require(host.Sent.Count == 0, $"{how}: a disabled button stays silent.");

                Press(window, Words(view, "I agree"), touch);
                Require(host.Edits.Select(edit => $"{edit.Path}={edit.Value?.ToJsonString()}").SequenceEqual(["/agree=true"]), $"{how}: a press on a checkbox label checks it once.");
                host.Edits.Clear();
                Press(window, Words(view, "Beta"), touch);
                Require(host.Edits.Select(edit => $"{edit.Path}={edit.Value?.ToJsonString()}").SequenceEqual(["/one=[\"b\"]"]), $"{how}: a press on an option's words chooses it once.");
                host.Edits.Clear();
                Press(window, Words(view, "Red"), touch);
                Require(host.Edits.Select(edit => $"{edit.Path}={edit.Value?.ToJsonString()}").SequenceEqual(["/chips=[\"r\"]"]), $"{how}: a press on a chip's words chooses it once.");
                var tabs = (TabControl)view.ControlFor("tabs")!;
                Press(window, tabs.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == "Second tab"), touch);
                Require(tabs.SelectedIndex == 1 && Words(view, "In the second").IsEffectivelyVisible, $"{how}: a press on a tab's title opens the tab.");

                host.Sent.Clear();
                Press(window, Words(view, "Tell me more"), touch);
                Require(Modal() && Words(view, "More words").IsEffectivelyVisible && Words(view, "Tell me more").SelectedText is null or "", $"{how}: a press on a trigger's words opens the modal.");
                CloseModal();
                Press(window, (Control)view.ControlFor("ask")!, touch, x: 300);
                Require(Modal(), $"{how}: a press beside a trigger's words opens the modal.");
                Require(Words(view, "More words").IsHitTestVisible && ((Control)view.ControlFor("askBody")!).IsHitTestVisible, $"{how}: the modal's own words stay selectable.");
                CloseModal();
                Press(window, Words(view, "Open the box"), touch);
                Require(Modal() && Words(view, "Box words").IsEffectivelyVisible && Names().SequenceEqual(["opener"]), $"{how}: a trigger's button opens the modal and fires its action once, got [{string.Join(", ", Names())}].");
                CloseModal();
                host.Sent.Clear();
                Press(window, Words(view, "Closed box"), touch);
                Require(!Modal() && host.Sent.Count == 0, $"{how}: a trigger's disabled button opens nothing.");

                // Words outside a clickable control: a drag selects them, in a card too. A drag over a button's label selects nothing.
                bool Selects(SelectableTextBlock words)
                {
                    var from = words.TranslatePoint(new Point(1, words.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(from, MouseButton.Left);
                    window.MouseMove(from + new Vector(30, 0), RawInputModifiers.LeftMouseButton);
                    window.MouseUp(from + new Vector(30, 0), MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    return words.SelectedText is { Length: > 0 };
                }
                Require(Selects(Words(view, "Words in a card")) && host.Sent.Count == 0, $"{how}: words in a card stay selectable.");
                Require(Selects(Words(view, "In the second")), $"{how}: words in a tab stay selectable.");
                Require(!Selects(Words(view, "Send it")), $"{how}: a drag over a button's label selects nothing.");

                // The same component moves out of its button, and back in: the control is kept, and who takes the press follows.
                session.Process([Components("p", Node("""{"id":"card","component":"Card","child":"goText"}"""), Node("""{"id":"go","component":"Button","child":"cardText","action":{"event":{"name":"go"}}}"""))]);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Require(Selects(Words(view, "Send it")), $"{how}: a label that moved out of a button is selectable.");
                host.Sent.Clear();
                Press(window, Words(view, "Words in a card"), touch);
                Require(Names().SequenceEqual(["go"]), $"{how}: words that moved into a button press it.");
            }
            finally { window.Close(); }
        }
    }

    private static void Click(A2uiSurfaceView view, string key)
    {
        var button = (Button)view.ControlFor(key)!;
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    // Hostile input stays bounded: a huge text, a deep tree and an endless list render without hanging.
    private static void Hostile()
    {
        var session = new A2uiSession();
        var deep = new List<JsonObject> { Node("""{"id":"root","component":"Column","children":["d0","big","many"]}""") };
        for (var level = 0; level < 80; level++) deep.Add(Node($$"""{"id":"d{{level}}","component":"Column","children":["d{{level + 1}}"]}"""));
        deep.Add(Node("""{"id":"d80","component":"Text","text":"bottom"}"""));
        deep.Add(Node($$"""{"id":"big","component":"Text","text":"{{new string('x', 200_000)}}"}"""));
        deep.Add(Node("""{"id":"many","component":"List","children":{"path":"/items","componentId":"item"}}"""));
        deep.Add(Node("""{"id":"item","component":"Text","text":{"@path":"name"}}"""));
        var items = new JsonArray([.. Enumerable.Range(0, 20_000).Select(index => (JsonNode)new JsonObject { ["name"] = $"Item {index}" })]);
        session.Process([Create("h"), Data("h", "/items", items), Components("h", [.. deep])]);
        var started = Environment.TickCount64;
        var (window, view) = Show(session, "h", new FakeHost());
        Require(Environment.TickCount64 - started < 30_000, "A hostile surface renders in bounded time.");
        Require(Placeholders(view).Any(text => text == "Too many components to show"),
            $"A too-deep or too-large tree shows a limit placeholder, got {string.Join("; ", Placeholders(view).Take(3))}.");
        window.Close();
    }

    // Text and icons take the app's text token in a dark theme, not the window's own default text color.
    private static void Theme()
    {
        var original = Ui.Theme;
        try
        {
            Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve("dark"));
            var session = new A2uiSession();
            var errors = session.Process([Create("theme"), Components("theme",
                Node("""{"id":"root","component":"Column","children":["title","glyph"]}"""),
                Node("""{"id":"title","component":"Text","text":"Title","variant":"caption"}"""),
                Node("""{"id":"glyph","component":"Icon","name":"home"}"""))]).Where(message => message["error"] is not null).ToArray();
            Require(errors.Length == 0, $"The theme sample is valid, got {(errors.Length > 0 ? A2uiProtocol.Json(errors[0]) : "")}.");
            var (window, view) = Show(session, "theme", new FakeHost());
            var text = view.GetVisualDescendants().OfType<SelectableTextBlock>().Single(block => block.Classes.Contains("a2ui-text"));
            var glyph = view.GetVisualDescendants().OfType<Control>().Single(control => control.GetType().Name == "A2uiGlyph");
            Require(text.Foreground is ISolidColorBrush shown && shown.Color == Ui.TextBrush.Color, $"Text in a dark theme draws in the text token, got {text.Foreground}.");
            Require(TextElement.GetForeground(glyph) is ISolidColorBrush drawn && drawn.Color == Ui.TextBrush.Color, "An icon in a dark theme draws in the text token.");
            window.Close();
        }
        finally { Ui.Apply(original); }
    }

    // Light, dark and narrow PNGs of every example, for review; only when asked.
    private static void Gallery()
    {
        if (Environment.GetEnvironmentVariable("TEREDITOR_A2UI_GALLERY") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        var original = Ui.Theme;
        try
        {
            foreach (var (label, theme, width) in new[] { ("light", "light", 560d), ("dark", "dark", 560d), ("narrow", "dark", 320d) })
            {
                Ui.Apply(Tereditor.UI.Rendering.Themes.Resolve(theme));
                foreach (var file in ExampleFiles())
                {
                    var session = Example(file);
                    var surface = session.Surfaces[0].Id;
                    var (window, view) = Show(session, surface, new FakeHost(), width, 760);
                    Dispatcher.UIThread.RunJobs();
                    using var frame = window.CaptureRenderedFrame();
                    Require(frame is not null, "No rendered gallery frame.");
                    frame!.Save(Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(file)}-{label}.png"), PngBitmapEncoderOptions.Default);
                    window.Close();
                }
            }
        }
        finally { Ui.Apply(original); }
    }
}