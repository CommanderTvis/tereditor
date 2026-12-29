using System.Reflection;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.AirGateway;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.ClaudeCode;
using Tereditor.Plugins.Codex;
using Tereditor.Plugins.Omp;
using Tereditor.Plugins.Pi;
using Tereditor.Plugins.Providers;
using Tereditor.Plugins.Providers.Host;
using Tereditor.Plugins.Providers.UI;
using Tereditor.UI.Plugins;

namespace Tereditor.Checks;

// Settings › Plugins › Model providers and the model source slot, headless over a fake plugin context backed by the real service: the provider rail in popularity order with its Set up and Not set up groups, the selected provider's pane and key states,
// contributed components placed in that list, adding a key and a custom provider, the slot's choice per agent filtered by the agent's
// declaration and recorded, and the slot with Model providers off, which is only a hint.
internal static class ProvidersUiChecks
{
    private const string Sentinel = "sk-ui-sentinel-71d2";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("providers-ui: " + message);
    }

    internal static void Run(string root)
    {
        var state = Path.Combine(root, "providers-ui");
        Directory.CreateDirectory(state);
        List<ProviderDefinition> custom = [];
        List<ModelSourceChoice> sources = [];
        var service = new ModelProvidersService(new ProviderKeyStore(state), new ModelProviderState(() => custom, next => custom = [.. next], () => sources, next => sources = [.. next]));
        var registry = new PluginRegistry();
        var manifests = new[] { ClaudeCodeManifest.Manifest, CodexManifest.Manifest, PiManifest.Manifest, OmpManifest.Manifest };
        var roster = manifests.Select(manifest => new PluginRosterEntry(manifest.Id, manifest.Label, manifest.Icon, manifest.Version, 1, PluginOrigin.Builtin, PluginStatus.Active) { AgentRouting = manifest.AgentRouting }).ToArray();
        var context = Fake.Create(service, registry, roster);
        var window = new Window { Width = 700, Height = 900 };
        var host = new StackPanel();
        window.Content = new ScrollViewer { Content = host };
        window.Show();
        void Settle() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
        try
        {
            // Model providers off: an agent page's slot is only the hint, and the Providers page is not there at all.
            var off = UiSlots.ModelSourceView(context, "claude-code");
            host.Children.Add(off);
            Settle();
            Require(Find<TextBlock>(off, "PluginSlotHint").SingleOrDefault()?.Text == UiSlots.ModelSourceHint && Find<ComboBox>(off, "ModelSourceChoice").Count == 0, "with Model providers off the slot shows only the hint");
            Require(registry.SettingsSections.Count == 0, "with Model providers off there is no page");

            // On: the plugin registers its page and a section for every agent.
            registry.SetActive(ProvidersManifest.Id, true);
            new ProvidersUI().Activate(context);
            Settle();
            Require(registry.SettingsSections.Count == 1 && registry.SlotSections.Count == 4, "Model providers registers its page and one model source section per agent");
            // The Codex seam on the UI half: nothing before the first report, nothing with no source, the contribution once Codex has one.
            Require(Fake.Launch?.Invoke("codex") is null, "before a report the UI half adds nothing to the Codex launch");
            Fake.Push!(service.Report());
            Require(Fake.Launch!("codex") is null, "with no source chosen the UI half adds nothing to the Codex launch");
            service.SaveKey(new("openrouter", Sentinel));
            Fake.Push!(service.SetSource(new("codex", "openrouter")));
            Require(Fake.Launch!("codex") is { Arguments.Count: > 0 } && Fake.Launch!("claude") is null, "a chosen source reaches the Codex launch from the UI half only");
            Fake.Push!(service.SetSource(new("codex", null)));
            service.RemoveKey(new("openrouter"));
            Require(Fake.Launch!("codex") is null, "clearing the source clears the contribution");
            Require(Find<ComboBox>(off, "ModelSourceChoice").Count == 1 && Find<TextBlock>(off, "PluginSlotHint").Count == 0, "turning it on fills the slot already on screen, no hint left");

            var page = registry.SettingsSections.Single().Value.Create();
            host.Children.Add(page);
            Settle();
            // The page is a master-detail: a rail of providers and the pane of the selected one, with the first provider selected.
            var rail = Find<ListBox>(page, "ModelProvidersRail").Single();
            string[] Order() => [.. ((IEnumerable<Control>)rail.ItemsSource!).Select(item => item.Tag as string).OfType<string>()];
            void Select(string id) { rail.SelectedItem = ((IEnumerable<Control>)rail.ItemsSource!).First(item => item.Tag as string == id); Settle(); }
            Require(!Texts(page).Any(text => text.Contains("Cloud platforms", StringComparison.Ordinal)), "the page has no Cloud platforms heading");
            Require(Find<TextBlock>(page, "MasterGroup_NotSetUp").Count == 1 && Find<TextBlock>(page, "MasterGroup_SetUp").Count == 0, "with no key set the rail has only the Not set up heading");
            Require(Order() is ["openai", "anthropic", "openrouter", "together", "fireworks", ..], "the rail follows the popularity order, OpenAI and Anthropic first, then the routers");
            Require(Texts(Find<Grid>(page, "MasterRow_openrouter").Single()).Any(text => text.StartsWith("Works with ", StringComparison.Ordinal)), "a rail row says which agents the provider works with");
            Require(rail.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Text?.StartsWith("Works with ", StringComparison.Ordinal) == true).ToArray() is { Length: > 5 } works
                && works.All(text => !text.TextLayout.TextLines.Any(line => line.HasCollapsed)), "a rail row shows every agent the provider works with, uncut");
            Require(Find<StackPanel>(page, "ModelProvider-openai").Single().IsVisible && Find<StackPanel>(page, "ModelProvider-openrouter").Count == 0, "only the selected provider has its pane");
            Select("anthropic");
            Require(Texts(Find<Border>(page, "ModelProviderDetail_anthropic").Single()).Any(text => text.Contains("does not allow a Claude subscription", StringComparison.Ordinal)), "Anthropic shows why a subscription sign-in is not offered");
            Require(Texts(page).Contains("No key yet") && Buttons(page).Contains("Add key") && !Buttons(page).Contains("Remove key") && Find<TextBlock>(page, "ModelProviderWorksWith").Single().Text!.StartsWith("Works with Claude Code", StringComparison.Ordinal), "an Anthropic pane with no key says so, offers Add key and names the agents it works with");

            Require(Find<StackPanel>(page, "ModelProviderCredits").Single() is var credits && Texts(credits).Contains(ProviderCatalog.AnthropicCredits) && Buttons(credits).Contains("About API credits for subscribers ↗"), "the Anthropic pane tells Max and Team subscribers where their API credits are");
            // It only opens a web page, so it is a link, not a button: the link style with a hand cursor, keyboard reachable, right under the note.
            var creditsLink = Find<Button>(page, "ModelProviderCreditsLink").Single();
            Require(creditsLink.Classes.Contains("link") && creditsLink.BorderThickness == default && creditsLink.Cursor is not null && creditsLink.Focusable && creditsLink.IsTabStop
                && credits.Children.IndexOf(creditsLink) == 1 && credits.Children[0] is TextBlock, "the credits address is a link right under the note, with a hand cursor, reachable from the keyboard");

            // Links: Website and Docs under the name, Get an API key beside Add key while there is no key, and a click opens exactly that https address.
            var opened = new List<Uri>();
            var openLink = ProvidersPage.OpenLink;
            ProvidersPage.OpenLink = (_, uri) => opened.Add(uri);
            try
            {
                var anthropic = Find<WrapPanel>(page, "ModelProviderLinks").Single();
                Require(Buttons(anthropic).SequenceEqual(["Website ↗", "Docs ↗"]), "a provider with no key shows Website and Docs in one wrapping row");
                Require(Buttons(page).Contains("Get an API key ↗") && Find<Button>(page, "ModelProviderLink_Get_an_API_key").Single().Parent is not WrapPanel, "Get an API key sits beside Add key while no key is stored");
                void Press(string name) { Find<Button>(page, name).Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Settle(); }
                Press("ModelProviderLink_Website");
                Press("ModelProviderLink_Get_an_API_key");
                Press("ModelProviderLink_Docs");
                Press("ModelProviderCreditsLink");
                Require(opened[^1].AbsoluteUri == ProviderCatalog.AnthropicCreditsUrl, "the credits link opens the credits page the same way");
                opened.RemoveAt(opened.Count - 1);
                Require(opened.Select(uri => uri.AbsoluteUri).SequenceEqual(["https://claude.com/platform/api", "https://platform.claude.com/settings/keys", "https://platform.claude.com/docs/en/api/overview"]), "a click opens the catalog address: " + string.Join(", ", opened));
                Require(ProvidersPage.LinksOf(new("x", "X", ProviderGroup.Other, []) { Links = new("http://insecure.example", "javascript:alert(1)", "https://ok.example/docs") }, true).Select(link => link.Url).SequenceEqual(["https://ok.example/docs"]), "a link that is not https is dropped");
            }
            finally { ProvidersPage.OpenLink = openLink; }

            // A contributed component takes its place in the list: JetBrains AI after Anthropic, before the routers.
            registry.SetActive("air-gateway", true);
            registry.AddSlotSection("air-gateway", new(ProvidersSlots.JetBrainsAi, _ => new TextBlock { Name = "ModelProvider-jetbrains-ai", Text = "Central sign-in" }));
            Settle();
            Require(Order() is ["openai", "anthropic", "jetbrains-ai", "openrouter", ..], "a contributed JetBrains AI component sits between Anthropic and the routers");
            Select("jetbrains-ai");
            Require(Find<TextBlock>(page, "ModelProvider-jetbrains-ai").Single().IsVisible && Find<StackPanel>(page, "ModelProviderBlocks").Single().IsVisible, "selecting the component shows it in the pane");
            Select("anthropic");
            Require(!Find<TextBlock>(page, "ModelProvider-jetbrains-ai").Single().IsEffectivelyVisible, "selecting another provider hides the component");

            // A plugin block named like a bundled provider replaces that provider's row, so the page lists it once.
            Select("openai");
            Require(Find<StackPanel>(page, "ModelProvider-openai").Single().IsVisible, "the bundled OpenAI API pane shows while no plugin fills in for it");
            registry.AddSlotSection("air-gateway", new(ProvidersSlots.Other, _ => new StackPanel { Name = "ModelProvider-openai" }));
            Settle();
            Require(Find<StackPanel>(page, "ModelProvider-openai").Count(entry => entry.IsEffectivelyVisible) == 1 && Order()[0] == "openai" && Order().Count(id => id == "openai") == 1, "a plugin block for OpenAI replaces the bundled OpenAI API pane, with one row that stays first");
            registry.AddSlotSection("air-gateway", new(ProvidersSlots.Hyperscalers, _ => new StackPanel { Name = "ModelProvider-bedrock" }));
            Settle();
            Require(Array.IndexOf(Order(), "bedrock") > Array.IndexOf(Order(), "fireworks") && Array.IndexOf(Order(), "bedrock") < Array.IndexOf(Order(), "deepseek"), "a cloud platform block sits after the routers and before the rest of the catalog");

            // A platform component no provider backs yet (not set up) is listed under its own name, never under its mount's name.
            registry.AddSlotSection("air-gateway", new(ProvidersSlots.Hyperscalers, _ =>
            {
                var component = new StackPanel { Name = "VertexComponent" };
                AutomationProperties.SetName(component, "Google Vertex AI");
                AutomationProperties.SetHelpText(component, "Works with Claude Code");
                return component;
            }));
            Settle();
            Require(Order().Contains("vertex") && Order().All(id => !id.StartsWith("PluginMount_", StringComparison.Ordinal)) && !Texts(page).Any(text => text.Contains("PluginMount_", StringComparison.Ordinal)), "a platform component is listed by its id, never by a mount name");
            Require(Texts(Find<Grid>(page, "MasterRow_vertex").Single()) is var vertexTexts && vertexTexts.Contains("Google Vertex AI") && vertexTexts.Contains("Works with Claude Code") && !vertexTexts.Contains("Not set up"), "the platform row has its display name and a Works with line, and leaves Not set up to its heading");

            // Add a key: the form takes it masked, clears it, and nothing on the page shows it.
            Select("openrouter");
            Require(Texts(page).Contains("No key yet"), "a provider with no key says so");
            Click(page, "Add key", Find<StackPanel>(page, "ModelProvider-openrouter").Single());
            Settle();
            var key = Find<TextBox>(page, "ModelProviderKey").Single();
            Require(key.PasswordChar == '•', "the key field is masked");
            foreach (var width in new double[] { 700, 260 })
            {
                var form = (Panel)key.Parent!;
                var column = Find<StackPanel>(page, "ModelProvider-openrouter").Single();
                column.Width = width == 700 ? double.NaN : width;
                Settle();
                Rect Box(Control c) => new(c.TranslatePoint(default, page) ?? default, c.Bounds.Size);
                var boxes = new Control[] { key }.Concat(form.Children.OfType<Button>()).Select(Box).ToArray();
                Require(boxes.Length == 3 && boxes.All(b => b.Width > 0 && Box(column).Contains(b) && Box(form).Contains(b)), "the key field, Save and Cancel lie inside the content column at width " + width);
                Require(!boxes[0].Intersects(boxes[1]) && !boxes[0].Intersects(boxes[2]) && !boxes[1].Intersects(boxes[2]), "the key field, Save and Cancel do not overlap at width " + width);
                Require(boxes[0].Width >= 200 && Math.Abs(boxes[0].X - Box(column).X) < 1, "the key field starts at the content column and keeps its minimum width at width " + width);
                Require(width > 400 ? boxes[1].Y < boxes[0].Bottom : boxes[1].Y >= boxes[0].Bottom, "Save sits beside the field when wide and under it when narrow at width " + width);
            }
            Find<StackPanel>(page, "ModelProvider-openrouter").Single().Width = double.NaN;
            Settle();
            key.Text = Sentinel;
            Click(page, "Save", page);
            Settle();
            Require(Find<TextBox>(page, "ModelProviderKey").Count == 0 && Texts(page).Contains("Key stored") && Buttons(page).Contains("Replace key") && Buttons(page).Contains("Remove key"), "a saved key makes the provider ready and the form goes");
            Require(Find<TextBlock>(page, "MasterGroup_SetUp").Count == 1 && Order()[0] == "openrouter" && Find<Grid>(page, "MasterRow_openrouter").Single().GetLogicalDescendants().OfType<Control>().Any(mark => ToolTip.GetTip(mark) is "Key set") && Find<ListBox>(page, "ModelProvidersRail").Single().SelectedItem is Control { Tag: "openrouter" }, "the provider moves under Set up with a key mark and stays selected");
            Require(!AllText(page).Contains("sentinel", StringComparison.Ordinal), "no control shows the key");

            // Add a custom provider.
            Click(page, "Add a custom provider", page);
            Settle();
            Require(rail.SelectedItem is null && Find<TextBox>(page, "CustomProviderName").Count == 1, "the custom provider form opens in the pane with no provider selected");
            Find<TextBox>(page, "CustomProviderName").Single().Text = "Test gateway";
            Find<TextBox>(page, "CustomProviderUrl").Single().Text = "https://llm.example.com/v1";
            Require(Find<TextBox>(page, "CustomUrl-" + ModelApiKinds.AnthropicMessages).Single() is { IsVisible: false }, "an API's address stays hidden until the API is ticked");
            Find<CheckBox>(page, "CustomKind-" + ModelApiKinds.AnthropicMessages).Single().IsChecked = true;
            Find<CheckBox>(page, "CustomKind-" + ModelApiKinds.OpenAiChat).Single().IsChecked = true;
            Settle();
            Require(Find<TextBox>(page, "CustomUrl-" + ModelApiKinds.AnthropicMessages).Single() is { IsVisible: true, Text: "https://llm.example.com/v1" } && Find<TextBox>(page, "CustomUrl-" + ModelApiKinds.OpenAiChat).Single().Text == "https://llm.example.com/v1", "a ticked API's address starts as the main one");
            Find<TextBox>(page, "CustomUrl-" + ModelApiKinds.AnthropicMessages).Single().Text = "https://llm.example.com/anthropic";
            Click(page, "Add provider", page);
            Settle();
            Require(rail.SelectedItem is Control { Tag: "custom-test-gateway" } && Find<TextBox>(page, "CustomProviderName").Count == 0, "the new custom provider is selected and the form is gone");
            var row = Find<Border>(page, "ModelProviderDetail_custom-test-gateway").Single();
            Require(Buttons(Find<WrapPanel>(row, "ModelProviderLinks").Single()).SequenceEqual(["Base URL ↗"]) && !Buttons(row).Contains("Get an API key ↗"), "a custom provider links only its https base URL");
            Require(Texts(row).Any(text => text.Contains("Works with Claude Code", StringComparison.Ordinal) && !text.Contains("Anthropic Messages", StringComparison.Ordinal)) && Buttons(row).Contains("Remove provider"), "the custom provider is listed with the agents it works with, not its API kinds, and can be removed");

            var apiUrls = (ModelProviderRow r) => r.Provider.Apis.ToDictionary(api => api.Kind, api => api.BaseUrl);
            Require(apiUrls(service.Report().Providers.Single(r => r.Provider.Id == "custom-test-gateway")) is { Count: 2 } stored && stored[ModelApiKinds.AnthropicMessages] == "https://llm.example.com/anthropic" && stored[ModelApiKinds.OpenAiChat] == "https://llm.example.com/v1", "each API of the new provider keeps its own address");
            Require(Find<TextBox>(row, "ModelProviderApiUrl_" + ModelApiKinds.AnthropicMessages).Single().Text == "https://llm.example.com/anthropic" && Find<TextBox>(row, "ModelProviderApiUrl_" + ModelApiKinds.OpenAiChat).Single().Text == "https://llm.example.com/v1", "the pane lists each API with its address");
            var edit = Find<TextBox>(row, "ModelProviderApiUrl_" + ModelApiKinds.OpenAiChat).Single();
            edit.Text = "https://llm.example.com/openai/v1";
            edit.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            Settle();
            Require(apiUrls(service.Report().Providers.Single(r => r.Provider.Id == "custom-test-gateway")) is { } edited && edited[ModelApiKinds.OpenAiChat] == "https://llm.example.com/openai/v1" && edited[ModelApiKinds.AnthropicMessages] == "https://llm.example.com/anthropic", "editing one address in the pane changes only that API");
            Require(Find<ListBox>(page, "ModelProvidersRail").Single().ContainerFromIndex(0) is ListBoxItem { IsHitTestVisible: false, Focusable: false }, "the Set up and Not set up headings take no pointer and no focus");

            // The red dot: only a provider an agent uses while it has no key. A provider nobody uses and with no key is just Not set up.
            Require(Find<Avalonia.Controls.Shapes.Ellipse>(page, "MasterProblem_anthropic").Count == 0 && Find<Avalonia.Controls.Shapes.Ellipse>(page, "MasterProblem_together").Count == 0, "a provider with no key that nobody uses has no red dot");
            host.Children.Remove(page);
            sources = [new("codex", "together")];
            var second = registry.SettingsSections.Single().Value.Create();
            host.Children.Add(second);
            Settle();
            var dot = Find<Avalonia.Controls.Shapes.Ellipse>(second, "MasterProblem_together").Single();
            Require(ToolTip.GetTip(dot) is "Codex uses this provider, but its key is missing." && Find<Avalonia.Controls.Shapes.Ellipse>(second, "MasterProblem_anthropic").Count == 0 && Find<Avalonia.Controls.Shapes.Ellipse>(second, "MasterProblem_openrouter").Count == 0, "a provider an agent uses without a key has a red dot that says why, and no other row has one");
            var secondRail = Find<ListBox>(second, "ModelProvidersRail").Single();
            secondRail.SelectedItem = ((IEnumerable<Control>)secondRail.ItemsSource!).First(item => item.Tag as string == "together");
            Settle();
            Require(Find<TextBlock>(second, "ModelProviderProblem").Single().Text!.StartsWith("Codex uses this provider, but its key is missing.", StringComparison.Ordinal) && Buttons(second).Contains("Add key"), "the pane of that provider repeats the sentence and offers Add key");
            host.Children.Remove(second);
            sources = [];
            Settle();

            // The slot: own provider first, then the user's providers that fit the agent.
            ComboBox Choice(string agent)
            {
                var view = UiSlots.ModelSourceView(context, agent);
                host.Children.Add(view);
                Settle();
                return Find<ComboBox>(view, "ModelSourceChoice").Single();
            }
            string[] Names(ComboBox box) => [.. box.Items.OfType<ComboBoxItem>().Select(item => (string)item.Content!)];
            var claude = Choice("claude-code");
            Require(Names(claude).SequenceEqual(["Use the agent's own provider", "OpenRouter", "Test gateway"]) && claude.SelectedIndex == 0, "Claude Code is offered providers that speak the Anthropic API, with its own provider chosen by default: " + string.Join(", ", Names(claude)));
            var codex = Choice("codex");
            Require(Names(codex).SequenceEqual(["Use the agent's own provider", "OpenRouter"]), "Codex is not offered a provider that speaks only the Anthropic API: " + string.Join(", ", Names(codex)));
            claude.SelectedIndex = 2;
            Settle();
            Require(sources is [{ AgentId: "claude-code", ProviderId: "custom-test-gateway" }], "choosing a provider records it for the agent");
            claude.SelectedIndex = 0;
            Settle();
            Require(sources.Count == 0, "choosing the agent's own provider clears the record");

            // A provider its contributor wires to agents itself is offered to exactly those agents, and no other.
            service.Contribute(new("air-gateway", [AirLaunch.Provider]));
            foreach (var wired in new[] { "claude-code", "codex", "pi" }) Require(Names(Choice(wired)).Contains("JetBrains (Air Gateway)"), wired + " is offered JetBrains (Air Gateway)");
            Require(!Names(Choice("omp")).Contains("JetBrains (Air Gateway)"), "omp is not offered JetBrains (Air Gateway)");
            service.Withdraw(new("air-gateway"));

            ScrollLayout(registry, () => { Dispatcher.UIThread.RunJobs(); Dispatcher.UIThread.RunJobs(); });

            // Off again: the slot goes back to the hint alone, and the record of what was chosen stays in the plugin's own state.
            claude.SelectedIndex = 1;
            Settle();
            registry.SetActive(ProvidersManifest.Id, false);
            Settle();
            Require(Find<ComboBox>(off, "ModelSourceChoice").Count == 0 && Find<TextBlock>(off, "PluginSlotHint").SingleOrDefault()?.Text == UiSlots.ModelSourceHint, "turning Model providers off leaves only the hint in the agent's slot");
            Require(sources is [{ AgentId: "claude-code", ProviderId: "openrouter" }], "the recorded source stays with the plugin that owns it");
        }
        finally { window.Close(); }
        ModelSourceFirst();
        Console.WriteLine("PASS providers-ui: master-detail rail in popularity order, contributed component, key and custom provider forms, model source slot, Providers off, Model source first on agent pages");
    }

    // Convention: Model source is the first setting of every agent page, right after the page's heading block.
    private static void ModelSourceFirst()
    {
        if (BoundaryChecks.Checkout() is not { } checkout) { Console.WriteLine("SKIP model source order: no source checkout"); return; }
        foreach (var page in new[] { "ClaudeCode/UI/ClaudeCodeSettingsSection.axaml", "Codex/UI/CodexSettingsView.axaml", "Pi/UI/PiSettingsView.axaml", "Omp/UI/OmpSettingsView.axaml" })
        {
            var text = File.ReadAllText(Path.Combine(checkout, "src", "Tereditor.Plugins." + page.Replace('/', Path.DirectorySeparatorChar)));
            var host = text.IndexOf("x:Name=\"ModelSourceHost\"", StringComparison.Ordinal);
            Require(host > 0, page + " embeds the model source");
            var inputs = new[] { "<TextBox", "<ComboBox", "<CheckBox", "<AutoCompleteBox", "<Button" };
            Require(inputs.All(input => text.IndexOf(input, StringComparison.Ordinal) is var at && (at < 0 || at > host)), page + ": Model source comes before every other setting");
        }
    }

    // The page in a short settings body: one page, no outer scroll, a rail and a pane that scroll on their own under headers that stay visible, nothing cut at the top.
    private static void ScrollLayout(PluginRegistry registry, Action settle)
    {
        var body = new ScrollViewer { Padding = new Thickness(24) };
        var frame = new Window { Width = 900, Height = 480, Content = body };
        frame.Show();
        try
        {
            var page = registry.SettingsSections.Single().Value.Create();
            body.Content = page;
            frame.UpdateLayout();
            settle();
            frame.UpdateLayout();
            settle();
            var rail = Find<ListBox>(page, "ModelProvidersRail").Single();
            Rect In(Control control) => new(control.TranslatePoint(default, frame) ?? default, control.Bounds.Size);
            var viewport = new Rect(default, frame.ClientSize);
            Require(body.Extent.Height <= body.Viewport.Height + 1, "the page fits the settings body, so there is no scroll bar around the rail and the pane: extent " + body.Extent.Height + ", viewport " + body.Viewport.Height);
            var first = (Control)rail.ContainerFromIndex(1)!;
            Require(In(first).Top >= In(rail).Top - 0.5 && In(first).Top >= 0, "the first provider row is not cut off at the top");
            var add = page.GetLogicalDescendants().OfType<Button>().First(button => string.Concat(Texts(button)) == "Add a custom provider");
            Require(viewport.Contains(In(add)), "the Add a custom provider button is inside the window without scrolling");
            var railScroll = rail.GetVisualDescendants().OfType<ScrollViewer>().First();
            Require(railScroll.Extent.Height > railScroll.Viewport.Height, "the rail scrolls on its own");
            var detail = Find<ScrollViewer>(page, "ModelProvidersDetailScroll").Single();
            Require(In(detail).Bottom <= frame.ClientSize.Height + 0.5 && detail.Viewport.Height > 100, "the pane has its own scroll area inside the window");
            // Add a custom provider: the form's first field is reachable and not clipped.
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            settle();
            frame.UpdateLayout();
            var name = Find<TextBox>(page, "CustomProviderName").Single();
            Require(In(name).Top >= In(detail).Top - 0.5 && viewport.Contains(In(name)), "the custom provider form's first field is not clipped");
            Require(body.Extent.Height <= body.Viewport.Height + 1, "opening the form adds no scroll bar around the page");
        }
        finally { frame.Close(); }
        SettingsCardLayout.Check("providers-ui", registry.SettingsSections.Single().Value.Create(), "Add a custom provider", "ModelProvidersRail", settle);
    }

    private static List<T> Find<T>(Control root, string name) where T : Control => [.. root.GetLogicalDescendants().Prepend(root).OfType<T>().Where(control => control.Name == name)];

    private static IEnumerable<string> Texts(ILogical root) => root.GetLogicalDescendants().Prepend(root).OfType<TextBlock>().Select(block => block.Text ?? "");

    private static string AllText(Control root) => string.Join('\n', Texts(root).Concat(root.GetLogicalDescendants().OfType<TextBox>().Select(box => box.Text ?? "")));

    private static IEnumerable<string> Buttons(Control root) => root.GetLogicalDescendants().OfType<Button>().Select(button => string.Concat(Texts(button)));

    private static void Click(Control page, string label, Control scope)
    {
        var button = scope.GetLogicalDescendants().OfType<Button>().FirstOrDefault(candidate => string.Concat(Texts(candidate)) == label) ?? throw new InvalidOperationException("providers-ui: no button " + label);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    // A fake plugin UI context: the calls the page and the slot make, answered by the real service, and the registry the app would hold.
    public class Fake : DispatchProxy
    {
        private static ModelProvidersService service = null!;
        private static PluginRegistry registry = null!;
        private static IReadOnlyList<PluginRosterEntry> roster = [];
        internal static Func<string, AgentLaunchContribution?>? Launch { get; private set; }
        internal static Action<ModelProvidersReport>? Push { get; private set; }

        internal static IPluginUIContext Create(ModelProvidersService backing, PluginRegistry plugins, IReadOnlyList<PluginRosterEntry> entries)
        {
            (service, registry, roster) = (backing, plugins, entries);
            return Create<IPluginUIContext, Fake>();
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_Id": return ProvidersManifest.Id;
                case "Launchers": return Array.Empty<AgentLauncher>();
                case "Host":
                    return new PluginHostProjection([], new Dictionary<string, IReadOnlyList<HostWorkspace>>(), null, null, null, new PluginAppSettings("t", false, 80, false, 80, false, []),
                        new Dictionary<string, IReadOnlyList<TerminalTabInfo>>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, int>(), roster, null);
                case "Subscribe": Push = (Action<ModelProvidersReport>)args![1]!; return new Stop();
                case "OnLaunchersChanged":
                case "WatchHost": return new Stop();
                case "SettingsSection": registry.AddSettingsSection(ProvidersManifest.Id, (SettingsSectionRegistration)args![0]!); return null;
                case "AgentLaunch":
                    // The page registers Pi's and omp's contribution and Codex's in turn; the Codex one is read back by the check below.
                    Launch = (Func<string, AgentLaunchContribution?>)args![0]!;
                    registry.AddLaunchContributor(ProvidersManifest.Id, Launch);
                    return null;
                case "SlotSection": registry.AddSlotSection(ProvidersManifest.Id, (SlotSectionRegistration)args![0]!); return null;
                case "SlotView": return new PluginSlot(registry, (string)args![0]!, (string?)args[1], bare: true, (string?)args[2]);
                case "Notify": throw new InvalidOperationException("providers-ui: the page reported an error: " + string.Join(" / ", args!.OfType<string>()));
                case "RequestAsync":
                    {
                        object? result = ((PluginMethodSpec)args![0]!).Name switch
                        {
                            "models" => service.Report(),
                            "saveModelKey" => service.SaveKey((SaveModelKeyParams)args[1]!),
                            "removeModelKey" => service.RemoveKey((ModelProviderParams)args[1]!),
                            "addCustomProvider" => service.AddCustom((AddCustomProviderParams)args[1]!),
                            "removeCustomProvider" => service.RemoveCustom((ModelProviderParams)args[1]!),
                            "setCustomApiUrl" => service.SetCustomApiUrl((SetCustomApiUrlParams)args[1]!),
                            "setModelSource" => service.SetSource((SetModelSourceParams)args[1]!),
                            var other => throw new NotSupportedException(other)
                        };
                        return Activator.CreateInstance(method.ReturnType, result);
                    }
                default: throw new NotSupportedException(method.Name);
            }
        }

        private sealed class Stop : IDisposable
        {
            public void Dispose() { }
        }
    }
}