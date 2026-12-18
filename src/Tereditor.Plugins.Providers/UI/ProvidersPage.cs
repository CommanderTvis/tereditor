using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Providers.UI;

/// <summary>
/// Settings › Plugins › Model providers: a list of providers on the left (<see cref="MasterDetail"/>, in ProviderOrder, under Set up and Not set up) and the selected
/// provider's pane on the right: what it works with, the key buttons, and the blocks other plugins fill (OpenAI sign-in, JetBrains AI, Bedrock, Vertex) for the
/// provider they name. An Add a custom provider button under the list opens the form in the pane. Keys are typed into masked fields, sent once and never shown again.
/// </summary>
internal sealed class ProvidersPage : Grid
{
    private readonly IPluginUIContext context;
    private readonly ModelSourceLaunch launch;
    private readonly MasterDetail master = new("ModelProviders");
    private readonly ContentControl catalog = new() { Name = "ModelProviderPane" };
    private readonly StackPanel blockHost = new() { Name = "ModelProviderBlocks" };
    private readonly List<(string Slot, Control View)> slots = [];
    private ModelProvidersReport? report;
    private string? selectedId;
    private string? paneId;
    private bool paneIsBlock;
    private string? adding;
    private bool custom, focusNew;
    private int generation;

    // One entry of the list: a provider of the report, a plugin block that names one, or a plugin block on its own.
    private sealed record Entry(string Id, string Name, int Rank, ModelProviderRow? Row, Control? Block, string? Works = null);

    public ProvidersPage(IPluginUIContext context, ModelSourceLaunch launch)
    {
        this.context = context;
        this.launch = launch;
        Name = "SettingsModelProviders";
        RowDefinitions = new RowDefinitions("Auto,*");
        var intro = Ui.Text("Add the providers you use. Each agent's own settings page chooses which one it takes. An agent only sees a provider that speaks an API it accepts.", Ui.Muted, 12);
        intro.TextWrapping = TextWrapping.Wrap;
        Children.Add(new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 24), Children = { Ui.Text("Model providers", Ui.TextBrush, 15), intro } });
        SetRow(master, 1);
        Children.Add(master);
        SettingsBody.FillHeight(this);
        master.Selected += id => { selectedId = id; custom = false; adding = null; RenderList(); };
        master.Detail.Content = new StackPanel { Spacing = 8, Children = { catalog, blockHost } };
        // The slot views live as long as the page, hidden inside the pane. A plugin fills or empties one while the page is open, which changes the list.
        foreach (var slot in new[] { ProvidersSlots.JetBrainsAi, ProvidersSlots.Hyperscalers, ProvidersSlots.Other })
        {
            var view = context.SlotView(slot);
            if (view is Panel panel) panel.Children.CollectionChanged += (_, _) => RenderList();
            slots.Add((slot, view));
            blockHost.Children.Add(view);
        }
        AttachedToVisualTree += (_, _) =>
        {
            launch.Reported += Reported;
            Load(() => context.RequestAsync(ProvidersContract.Models, new ModelProvidersParams()).AsTask());
        };
        DetachedFromVisualTree += (_, _) => launch.Reported -= Reported;
        Render();
    }

    /// <summary>The label of an API kind, as the pages show it.</summary>
    internal static string Label(string kind) => kind switch
    {
        ModelApiKinds.AnthropicMessages => "Anthropic Messages",
        ModelApiKinds.OpenAiResponses => "OpenAI Responses",
        ModelApiKinds.OpenAiChat => "OpenAI Chat",
        ModelApiKinds.GoogleGenerative => "Google Gemini",
        ModelApiKinds.Vertex => "Vertex AI",
        ModelApiKinds.Bedrock => "Bedrock",
        _ => kind
    };

    /// <summary>What a provider is for, as the page reads it: the agents it works with (not its API kinds).</summary>
    private string WorksWith(ProviderDefinition provider)
    {
        var agents = ProviderMatching.AgentNames(provider, context.Host().Roster.Where(entry => entry.AgentRouting is not null).Select(entry => (entry.Id, entry.Label, entry.AgentRouting)));
        return agents.Count == 0 ? "No agent takes it yet" : "Works with " + string.Join(", ", agents);
    }

    private void Load(Func<Task<ModelProvidersReport>> request)
    {
        var mine = ++generation;
        _ = Run();
        async Task Run()
        {
            try
            {
                var next = await request();
                if (mine != generation) return;
                if (focusNew)
                {
                    focusNew = false;
                    var known = (report?.Providers ?? []).Select(row => row.Provider.Id).ToHashSet();
                    if (next.Providers.FirstOrDefault(row => !known.Contains(row.Provider.Id)) is { } added) selectedId = added.Provider.Id;
                }
                report = next;
                launch.Update(next);
                Render();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (mine == generation) context.Notify(PluginNotificationKind.Error, "Couldn't change the provider", error.Message);
            }
        }
    }

    // The host pushed a report (another half changed something): the list shows it; the pane being typed in stays as it is.
    private void Reported(ModelProvidersReport next)
    {
        report = next;
        RenderList();
    }

    private void Render()
    {
        master.Footer.Children.Clear();
        master.Footer.Children.Add(Ui.Button(custom ? "Hide the custom provider form" : "Add a custom provider", () =>
        {
            custom = !custom;
            adding = null;
            if (custom) selectedId = null;
            RenderList(true);
        }));
        RenderList(true);
    }

    // The provider a plugin block stands for: the provider it names ("ModelProvider-<id>", or "<Id>Component"), else the block alone.
    private static string BlockId(Control block, string slot, int index)
    {
        var controls = block.GetLogicalDescendants().Prepend(block).OfType<Control>().ToList();
        var named = controls.Select(control => control.Name).FirstOrDefault(name => name?.StartsWith("ModelProvider-", StringComparison.Ordinal) == true);
        if (named is not null) return named[14..];
        // The slot wraps each block in its plugin's mount (PluginMount_<id>), so the block's own name is the view inside it.
        var component = controls.Select(control => control.Name).FirstOrDefault(name => name is { Length: > 9 } && name.EndsWith("Component", StringComparison.Ordinal));
        if (component is not null) return component[..^9].ToLowerInvariant();
        if (block.Name is { Length: > 0 } own) return own;
        return "slot:" + slot + ":" + index;
    }

    // What a block that no provider of the report backs says about itself: its accessible name is the provider's name, its help text the "Works with" line.
    private static Control Described(Control block) =>
        block.GetLogicalDescendants().Prepend(block).OfType<Control>().FirstOrDefault(control => AutomationProperties.GetName(control) is { Length: > 0 } && control.Name?.EndsWith("Component", StringComparison.Ordinal) == true) ?? block;

    private List<Entry> Entries()
    {
        var blocks = new Dictionary<string, (string Slot, Control Block)>();
        foreach (var (slot, view) in slots)
            if (view is Panel panel)
                for (var at = 0; at < panel.Children.Count; at++) blocks[BlockId(panel.Children[at], slot, at)] = (slot, panel.Children[at]);
        var entries = new List<Entry>();
        foreach (var row in report?.Providers ?? [])
        {
            var id = row.Provider.Id;
            entries.Add(new(id, row.Provider.Name, ProviderOrder.Rank(id), row, blocks.GetValueOrDefault(id).Block));
            blocks.Remove(id);
        }
        foreach (var (id, (slot, block)) in blocks)
        {
            var described = Described(block);
            var name = AutomationProperties.GetName(described) is { Length: > 0 } given ? given : id.StartsWith("slot:", StringComparison.Ordinal) ? "Provider component" : id;
            entries.Add(new(id, name, Math.Min(ProviderOrder.Rank(id), ProviderOrder.SlotRank(slot)), null, block, AutomationProperties.GetHelpText(described) is { Length: > 0 } works ? works : null));
        }
        return [.. entries.OrderBy(entry => entry.Rank).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Fills the list and shows the selected provider's pane. <paramref name="rebuild"/> builds the pane again; a plugin block that fills in or empties leaves the pane being typed in alone.</summary>
    private void RenderList(bool rebuild = false)
    {
        var entries = Entries();
        var rows = new List<Control>();
        foreach (var (title, ready) in new[] { ("Set up", true), ("Not set up", false) })
        {
            var group = entries.Where(entry => SetUp(entry) == ready).ToList();
            if (group.Count == 0) continue;
            rows.Add(MasterDetail.Group(ready ? "SetUp" : "NotSetUp", title));
            rows.AddRange(group.Select(ListRow));
        }
        master.SetRows(rows, selectedId, none: custom);
        var previous = selectedId;
        selectedId = custom ? null : master.SelectedId;
        ShowPane(entries, rebuild || previous != selectedId || paneId != selectedId);
    }

    /// <summary>One plain sentence when an agent uses the provider as its model source while the provider has no key; null otherwise. A provider nobody uses is not a problem.</summary>
    private string? Problem(Entry entry)
    {
        if (entry.Row is not { Ready: false } || report is null) return null;
        var roster = context.Host().Roster;
        var names = report.Sources.Where(choice => choice.ProviderId == entry.Id)
            .Select(choice => roster.FirstOrDefault(agent => agent.Id == choice.AgentId)?.Label ?? choice.AgentId).Distinct().ToList();
        return names.Count == 0 ? null : string.Join(" and ", names) + (names.Count == 1 ? " uses" : " use") + " this provider, but its key is missing.";
    }

    // A provider is set up with a key or none needed, or while its own sign-in is active (shown only; a sign-in never makes it ready for a launch).
    private static bool SetUp(Entry entry) => entry.Row is { } row && (row.Ready || row.SignIn is { SignedIn: true });

    private Control ListRow(Entry entry)
    {
        Control? mark = null;
        if (entry.Row is null) mark = new TextBlock { Text = "Not set up", FontSize = 11, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center };
        else if (entry.Row is { } row)
        {
            if (row.Ready || row.SignIn is { SignedIn: true })
            {
                mark = Ui.Icon("check", Ui.Success);
                var signedIn = !row.Ready;
                ToolTip.SetTip(mark, signedIn ? "Signed in" : row.Provider.NeedsKey ? "Key set" : "Ready");
                AutomationProperties.SetName(mark, signedIn ? "signed in" : row.Provider.NeedsKey ? "key set" : "ready");
            }
            else mark = new TextBlock { Text = "Not set up", FontSize = 11, Foreground = Ui.Muted, VerticalAlignment = VerticalAlignment.Center };
        }
        return MasterDetail.Row(entry.Id, null, entry.Name, null, entry.Row is null ? entry.Works : WorksWith(entry.Row.Provider), Problem(entry), mark);
    }

    private void ShowPane(List<Entry> entries, bool rebuild)
    {
        var entry = custom ? null : entries.FirstOrDefault(candidate => candidate.Id == selectedId);
        // A plugin block shows through its own slot view: only the block of the selected provider is visible.
        foreach (var (_, view) in slots)
        {
            if (view is not Panel panel) continue;
            foreach (var block in panel.Children) block.IsVisible = entry?.Block == block;
            view.IsVisible = entry?.Block is not null && panel.Children.Contains(entry.Block);
        }
        var showBlock = entry?.Block is not null;
        if (!rebuild && paneId == selectedId && paneIsBlock == showBlock && (custom || catalog.Content is not null || showBlock)) return;
        (paneId, paneIsBlock) = (selectedId, showBlock);
        catalog.Content = custom ? CustomForm() : entry is { Block: null, Row: { } row } ? new Border { Name = "ModelProviderDetail_" + entry.Id, Padding = new Thickness(8, 4, 8, 12), Child = Detail(row) }
            : entry is null ? Ui.Text("Choose a provider in the list.", Ui.Muted, 12) : null;
    }

    /// <summary>The pane of a provider that has no block of its own: its name, the agents it works with, why a sign-in is not offered, and the key buttons.</summary>
    private Control Detail(ModelProviderRow row)
    {
        var provider = row.Provider;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = provider.Name, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Ui.TextBrush });
        var stored = row.Ready && provider.NeedsKey;
        var links = new WrapPanel { Name = "ModelProviderLinks" };
        foreach (var (label, url) in LinksOf(provider, stored)) links.Children.Add(Link(label, url));
        if (links.Children.Count > 0) panel.Children.Add(links);
        var works = Ui.Text(WorksWith(provider), Ui.Muted, 12);
        works.Name = "ModelProviderWorksWith";
        panel.Children.Add(works);
        if (Problem(new(provider.Id, provider.Name, 0, row, null)) is { } problem)
        {
            var warning = Ui.Text(problem + " Add a key to fix it.", Ui.Danger, 12);
            warning.Name = "ModelProviderProblem";
            warning.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(warning);
        }
        if (provider.Apis.Count > 0) panel.Children.Add(ApiUrls(provider));
        var column = new ApiKeyRow(provider.Name,
            secret => Load(() => context.RequestAsync(ProvidersContract.SaveModelKey, new SaveModelKeyParams(provider.Id, secret)).AsTask()),
            () => Load(() => context.RequestAsync(ProvidersContract.RemoveModelKey, new ModelProviderParams(provider.Id)).AsTask()))
        { Name = "ModelProvider-" + provider.Id };
        if (provider.Custom && provider.Contributor is null) column.ExtraActions.Add(("Remove provider", () => Load(() => context.RequestAsync(ProvidersContract.RemoveCustomProvider, new ModelProviderParams(provider.Id)).AsTask())));
        if (provider.Note is { } note) column.Hints.Add(note);
        if (provider.OAuth is { Allowed: false, ReasonIfNot: { } reason }) column.Hints.Add(reason);
        if (!stored && provider.Links?.KeyUrl is { } keyUrl && IsHttps(keyUrl, out _)) column.KeyHelp = Link(KeyLabel, keyUrl, quiet: true);
        column.Show(row.Ready ? provider.NeedsKey ? "Key stored" : "Ready" : provider.NeedsKey ? "No key yet" : "Not ready", stored);
        column.Open = adding == provider.Id;
        column.OpenChanged = open => adding = open ? provider.Id : null;
        panel.Children.Add(column);
        if (provider.Id == "anthropic") panel.Children.Add(Credits(ProviderCatalog.AnthropicCredits, ProviderCatalog.AnthropicCreditsUrl, "About API credits for subscribers"));
        else if (provider.Id == "google") panel.Children.Add(Credits(ProviderCatalog.GoogleCredits, ProviderCatalog.GoogleCreditsUrl, "About Google credits"));
        return panel;
    }

    private const string KeyLabel = "Get an API key";

    /// <summary>How a link opens: the system browser through the window's launcher. A check swaps it to see which address a click opens.</summary>
    internal static Action<Control, Uri> OpenLink { get; set; } = (from, uri) => _ = TopLevel.GetTopLevel(from)?.Launcher.LaunchUriAsync(uri);

    private static bool IsHttps(string url, out Uri uri) => Uri.TryCreate(url, UriKind.Absolute, out uri!) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>
    /// The links a provider's pane shows, as label and https address: Website and Docs from the catalog, and Get an API key once a key is stored (before that it sits beside Add key).
    /// A custom provider has only its first base URL. Anything that is not https is dropped.
    /// </summary>
    internal static IReadOnlyList<(string Label, string Url)> LinksOf(ProviderDefinition provider, bool keyStored)
    {
        List<(string, string?)> all = [];
        if (provider.Links is { } links) all = [("Website", links.Website), ("Docs", links.Docs), (KeyLabel, keyStored ? links.KeyUrl : null)];
        else if (provider.Custom && provider.Contributor is null && provider.Apis.FirstOrDefault(api => api.Kind is not (ModelApiKinds.Bedrock or ModelApiKinds.Vertex)) is { } first) all = [("Base URL", first.BaseUrl)];
        return [.. all.Where(link => link.Item2 is { } url && IsHttps(url, out _)).Select(link => (link.Item1, link.Item2!))];
    }

    private static Button Link(string label, string url, bool quiet = false)
    {
        var button = new Button { Content = label + " ↗", Classes = { "link" }, Margin = quiet ? default : new Thickness(0, 0, 16, 0), Name = "ModelProviderLink_" + label.Replace(' ', '_') };
        ToolTip.SetTip(button, url);
        button.Click += (_, _) => { if (IsHttps(url, out var uri)) OpenLink(button, uri); };
        return button;
    }

    // One address per API, each with its own label. A custom provider's addresses can be edited here (Enter or leaving the field saves); others are shown as read-only text.
    private Control ApiUrls(ProviderDefinition provider)
    {
        var list = new StackPanel { Name = "ModelProviderApiUrls", Spacing = 4 };
        foreach (var api in provider.Apis.Where(api => api.Kind is not (ModelApiKinds.Bedrock or ModelApiKinds.Vertex)))
        {
            var label = Ui.Text(Label(api.Kind), Ui.Muted, 12);
            if (!(provider.Custom && provider.Contributor is null))
            {
                var shown = Ui.Text(api.BaseUrl, Ui.TextBrush, 12);
                shown.Name = "ModelProviderApiUrl_" + api.Kind;
                shown.TextWrapping = TextWrapping.Wrap;
                list.Children.Add(label);
                list.Children.Add(shown);
                continue;
            }
            var box = new TextBox { Text = api.BaseUrl, Name = "ModelProviderApiUrl_" + api.Kind };
            AutomationProperties.SetName(box, Label(api.Kind) + " address");
            void Save()
            {
                var text = (box.Text ?? "").Trim();
                if (text.Length == 0 || text == api.BaseUrl) { box.Text = api.BaseUrl; return; }
                Load(() => context.RequestAsync(ProvidersContract.SetCustomApiUrl, new SetCustomApiUrlParams(provider.Id, api.Kind, text)).AsTask());
            }
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Save(); };
            box.LostFocus += (_, _) => Save();
            list.Children.Add(label);
            list.Children.Add(box);
        }
        return list;
    }

    // Where a subscriber gets API credit: a plain note with a link right under it that opens in the system browser.
    private static Control Credits(string note, string url, string label)
    {
        var text = Ui.Text(note, Ui.Muted, 12);
        text.TextWrapping = TextWrapping.Wrap;
        Button link = null!;
        link = Ui.WebLink(label, () => OpenLink(link, new Uri(url)));
        link.Name = "ModelProviderCreditsLink";
        ToolTip.SetTip(link, url);
        return new StackPanel { Name = "ModelProviderCredits", Children = { text, link } };
    }

    private static readonly string[] CustomKinds = [ModelApiKinds.AnthropicMessages, ModelApiKinds.OpenAiResponses, ModelApiKinds.OpenAiChat, ModelApiKinds.GoogleGenerative];

    private Control CustomForm()
    {
        var panel = new StackPanel { Spacing = 6, Name = "ModelProviderCustom" };
        var name = new TextBox { PlaceholderText = "name, such as My gateway", Name = "CustomProviderName" };
        var url = new TextBox { PlaceholderText = "base URL, such as https://llm.example.com/v1", Name = "CustomProviderUrl" };
        var key = new TextBox { PasswordChar = '•', PlaceholderText = "API key (leave empty if none)", Name = "CustomProviderKey" };
        AutomationProperties.SetName(key, "API key for the custom provider");
        panel.Children.Add(name);
        panel.Children.Add(url);
        panel.Children.Add(Ui.Text("The APIs it speaks. Each has its own address; it starts as the one above.", Ui.Muted, 12));
        var boxes = CustomKinds.Select(kind => new CheckBox { Content = Label(kind), Tag = kind, Name = "CustomKind-" + kind }).ToList();
        var addresses = new Dictionary<string, TextBox>();
        var edited = new HashSet<string>();
        foreach (var box in boxes)
        {
            var kind = (string)box.Tag!;
            var address = new TextBox { Name = "CustomUrl-" + kind, IsVisible = false, Margin = new Thickness(24, 0, 0, 0), PlaceholderText = "address of the " + Label(kind) + " API" };
            AutomationProperties.SetName(address, Label(kind) + " address");
            address.TextChanged += (_, _) => { if (address.IsFocused) edited.Add(kind); };
            addresses[kind] = address;
            box.IsCheckedChanged += (_, _) => address.IsVisible = box.IsChecked == true;
            panel.Children.Add(box);
            panel.Children.Add(address);
        }
        // An address the user has not typed in follows the main one.
        url.TextChanged += (_, _) => { foreach (var (kind, address) in addresses) if (!edited.Contains(kind)) address.Text = url.Text; };
        panel.Children.Add(key);
        void Add()
        {
            var secret = key.Text ?? "";
            key.Text = "";
            var kinds = boxes.Where(box => box.IsChecked == true).Select(box => (string)box.Tag!).ToList();
            custom = false;
            focusNew = true;
            Load(() => context.RequestAsync(ProvidersContract.AddCustomProvider, new AddCustomProviderParams(name.Text ?? "", url.Text ?? "", kinds)
            {
                Key = secret.Length > 0 ? secret : null,
                Urls = [.. kinds.Select(kind => new ProviderApiUrl(kind, (addresses[kind].Text ?? "").Trim())).Where(entry => entry.BaseUrl.Length > 0 && entry.BaseUrl != (url.Text ?? "").Trim())]
            }).AsTask());
        }
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Ui.Button("Add provider", Add) } });
        return panel;
    }
}