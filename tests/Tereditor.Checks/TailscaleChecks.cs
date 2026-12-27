using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Client;
using Tereditor.Host.Core;
using Tereditor.Host.Core.Plugins;
using Tereditor.Host.Protocol;
using Tereditor.Host.Remote;
using Tereditor.Plugins.Api;
using Tereditor.Plugins.Tailscale;
using Tereditor.Plugins.Tailscale.Host;
using Tereditor.Plugins.Tailscale.UI;
using Tereditor.UI;
using Tereditor.UI.Panels;
using Tereditor.UI.State;

namespace Tereditor.Checks;

internal static class TailscaleChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task Run(string root)
    {
        await BrowserTailscaleChecks.Run();
        Registry();
        RenewedDevice();
        Addresses();
        await BootstrapValidation();
        await ClientPolling();
        await PairingFailures();
        await CliText(Path.Combine(root, "tailscale-cli"));
        await Transport(Path.Combine(root, "tailscale"));
        await SecretBoundToSource(Path.Combine(root, "tailscale-source"));
        await BesideAnotherListener(Path.Combine(root, "tailscale-beside"));
        await LateConnection(Path.Combine(root, "tailscale-late"));
        Console.WriteLine("PASS Tailscale pairing: identity, approval, expiry, bounds, persistence, revocation and local/remote authentication");
    }

    internal static void RunUi(string root)
    {
        var directory = Path.Combine(root, "tailscale-ui");
        Directory.CreateDirectory(directory);
        var profile = new ProfileStore(Path.Combine(directory, "profile"));
        var store = profile.OpenState();
        var roster = new PluginRosterEntry("tailscale", "Tailscale", "global-line", "0.1.0", 1, PluginOrigin.Builtin, PluginStatus.Disabled)
        {
            Channels = new Dictionary<string, PluginRosterChannel> { ["status"] = new(PluginChannelKind.State, "status", []) }
        };
        var fake = new FakePluginHost(new LocalStateAdapter(store), store.Current, roster);
        var device = new TailscaleDevice(new string('a', 64), "phone.tailnet.ts.net", "me@example.test", "A1B2C3D4");
        var pending = new TailscaleStatus("Ready to pair.", "host.tailnet.ts.net", [device], []);
        fake.Replies["status"] = pending;
        using var workbench = new Workbench(profile, new SharedState(fake, profile.Data.Preferences), E2eTerminals.Plain, false, () => new LocalProjectAdapter(new ProjectServices(directory, store)), fake);
        var window = workbench.Open(profile.Data.Windows[0], "");
        window.Width = 1200; window.Height = 800; window.Show();
        var peer = workbench.Open(new WindowProfile(), "");
        peer.Show();
        static Border? Prompt(WorkbenchWindow owner, TailscaleDevice device) => owner.GetLogicalDescendants().OfType<Border>()
            .FirstOrDefault(card => card.Name == "Toast" && card.Tag is Toast { Code: var code } && code == device.Code);
        static Button Choice(Border card, string label) => card.GetLogicalDescendants().OfType<Button>()
            .Single(button => button.IsVisible && (button.Content as string ?? (button.Content as TextBlock)?.Text) == label);
        static void Press(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        try
        {
            _ = workbench.State.ChangeAsync(HostStateChange.PluginEnabled("tailscale", true));
            E2eWorkspace.Until(() => workbench.PluginRegistry.Active.Contains("tailscale"));
            E2eWorkspace.Until(() => Prompt(window, device) is not null && Prompt(peer, device) is not null);
            var card = Prompt(window, device)!;
            var shown = (Toast)card.Tag!;
            Require(!window.OpenSettingsViews.Any() && shown.Message.Contains(device.Name, StringComparison.Ordinal) &&
                shown.Message.Contains(device.User, StringComparison.Ordinal) &&
                card.GetLogicalDescendants().OfType<SelectableTextBlock>().Single(text => text.Name == "ToastCode").FontFamily == Ui.CodeFont,
                "An incoming pairing shows its identity and its comparison code in the code font in every window, even when Settings is closed.");
            Require(shown.Lifetime is null && Choice(card, "Approve").Classes.Contains("primary") && Choice(card, "Decline").IsVisible &&
                Choice(card, "Open Tailscale settings").Classes.Contains("toast-action"),
                "The prompt does not expire and offers Approve (primary), Decline and a link to Tailscale settings.");
            E2eWorkspace.Settle((int)ToastQueue.DefaultDuration.TotalMilliseconds + 500);
            Require(Prompt(window, device) is not null, "The prompt stays past the default toast lifetime while the request is pending.");
            // No decide reply yet, so the host refuses the call.
            Press(Choice(card, "Decline"));
            E2eWorkspace.Until(() => card.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Name == "ToastError" && text.IsVisible &&
                text.Text?.Contains("no method decide", StringComparison.Ordinal) == true));
            Require(fake.Calls.Last(call => call.Method == "decide").Params is TailscaleDecision { Allow: false } && Prompt(window, device) is not null &&
                Choice(card, "Approve").IsEnabled, "Decline answers through the host, and a failure stays inline with the choices usable again.");
            Press(Choice(card, "Open Tailscale settings"));
            // Settings opens in the active window, which may be either.
            E2eWorkspace.Until(() => workbench.Windows.Any(owner => owner.OpenSettingsViews.Any()));
            Require(Prompt(window, device) is not null, "Opening settings from the prompt keeps it until the request is answered.");
            var settings = workbench.Windows.SelectMany(owner => owner.OpenSettingsViews).Single();
            T Find<T>(string name) where T : Control => settings.GetLogicalDescendants().OfType<T>().Single(control => control.Name == name);
            E2eWorkspace.Until(() => Find<TextBlock>("PairingName").Text?.Contains("host.tailnet.ts.net", StringComparison.Ordinal) == true);
            E2eWorkspace.Until(() => fake.Subscriptions > 0 && settings.GetLogicalDescendants().OfType<Button>().Any(button => Equals(button.Content, "Approve")));
            Require(settings.GetLogicalDescendants().OfType<TextBlock>().Any(text => text.Text == device.Code), "The approval UI shows the comparison code.");
            Require(Find<TextBlock>("PairingPendingHeading").IsVisible, "The pending heading shows with one pending request.");
            var rows = Find<ItemsControl>("PairingPending").ItemsSource;
            window.Notify(false, "Unrelated notification");
            fake.Push("tailscale", "status", pending);
            E2eWorkspace.Settle(50);
            Require(ReferenceEquals(rows, Find<ItemsControl>("PairingPending").ItemsSource), "Unchanged polling retains approval controls and pointer targets.");
            Require(window.GetLogicalDescendants().OfType<Border>().Count(other => other.Name == "Toast" && other.Tag is Toast { Code: not null }) == 1,
                "Repeated status polls do not repeat an approval prompt.");
            var approved = pending with { Pending = [], Approved = [device] };
            fake.Replies["decide"] = approved;
            Press(Choice(card, "Approve"));
            E2eWorkspace.Until(() => fake.Calls.Count(call => call.Method == "decide") == 2);
            Require(fake.Calls.Last(call => call.Method == "decide").Params is TailscaleDecision { Id: var id, Allow: true } && id == device.Id,
                "Approve on the prompt answers the matching pending request through the same plugin RPC as Settings.");
            E2eWorkspace.Until(() => Prompt(window, device) is null && Prompt(peer, device) is null);
            fake.Push("tailscale", "status", approved);
            static bool IsRevoke(Button button) => button.Name == "RevokeAccess" && Avalonia.Automation.AutomationProperties.GetName(button) == "Revoke access";
            E2eWorkspace.Until(() => settings.GetLogicalDescendants().OfType<Button>().Any(IsRevoke));
            Require(Find<TextBlock>("PairingPendingHeading").IsVisible == false && Find<TextBlock>("PairingApprovedHeading").IsVisible,
                "The pending heading hides with nothing pending; remembered devices show.");
            var revokeButton = settings.GetLogicalDescendants().OfType<Button>().Single(IsRevoke);
            var revokeRow = revokeButton.GetLogicalAncestors().OfType<Border>().First();
            Require(revokeRow.Bounds.Height is > 0 and < 36 && revokeRow.GetLogicalDescendants().OfType<TextBlock>().Single().Bounds.Height < 24,
                "A remembered device is one dense line under 36 px.");
            fake.Replies["revoke"] = pending with { Pending = [], Approved = [] };
            settings.GetLogicalDescendants().OfType<Button>().Single(IsRevoke).Command!.Execute(null);
            E2eWorkspace.Until(() => fake.Calls.Any(call => call.Method == "revoke"));
            E2eWorkspace.Until(() => !Find<TextBlock>("PairingApprovedHeading").IsVisible);
            settings.Close();
            E2eWorkspace.Until(() => fake.Subscriptions == 1);
            Require(fake.Subscriptions == 1, "The activation subscription continues to surface approvals with Settings closed.");
            var another = device with { Id = new string('b', 64), Code = "B2C3D4E5" };
            fake.Push("tailscale", "status", pending with { Pending = [another], Approved = [] });
            E2eWorkspace.Until(() => Prompt(window, another) is not null && Prompt(peer, another) is not null);
            fake.Push("tailscale", "status", pending with { Pending = [], Approved = [] });
            E2eWorkspace.Until(() => Prompt(window, another) is null && Prompt(peer, another) is null);
            Require(fake.Calls.Count(call => call.Method == "decide") == 2, "A request answered elsewhere or expired on the host takes its prompt down in every window.");
            var picker = new TailscaleConnectView(Path.Combine(directory, "client.json"));
            var pickerWindow = new Window { Content = picker, Width = 460, Height = 540 };
            try
            {
                pickerWindow.Show();
                Require(picker.FindControl<Button>("TailscalePair")!.MinHeight == 40 &&
                    picker.FindControl<Button>("TailscalePair")!.HorizontalContentAlignment == Avalonia.Layout.HorizontalAlignment.Center &&
                    picker.FindControl<Button>("TailscalePair")!.VerticalContentAlignment == Avalonia.Layout.VerticalAlignment.Center,
                    "Pairing buttons share the Android connect action size and centered text.");
                picker.FindControl<TextBox>("TailscaleHost")!.Text = "127.0.0.1";
                picker.FindControl<Button>("TailscalePair")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                E2eWorkspace.Until(() => picker.FindControl<TextBlock>("TailscaleProgress")!.Text?.StartsWith("Could not pair", StringComparison.Ordinal) == true);
                Require(picker.FindControl<Button>("TailscalePair")!.IsEnabled && !File.Exists(Path.Combine(directory, "client.json")),
                    "Invalid hosts leave the picker usable and never save credentials.");
            }
            finally { pickerWindow.Close(); }
            var rememberedPath = Path.Combine(directory, "remembered-picker.json");
            var rememberedPairing = TailscaleClient.NewPairing("saved.tailnet.ts.net");
            TailscaleClient.Save(rememberedPath, rememberedPairing);
            var privateNetwork = new PickerNetwork();
            var choose = new TailscaleConnectView(rememberedPath, network: privateNetwork, restorePairing: false);
            TailscaleConnection? chosen = null;
            choose.Connected += connection => chosen = connection;
            var chooseWindow = new Window { Content = choose, Width = 460, Height = 540 };
            try
            {
                chooseWindow.Show();
                E2eWorkspace.Until(() => choose.FindControl<TextBlock>("TailscaleProgress")!.Text?.StartsWith("No hosts found", StringComparison.Ordinal) == true);
                Require(privateNetwork.BootstrapCalls == 0 && chosen is null &&
                    choose.FindControl<TextBox>("TailscaleHost")!.Text == rememberedPairing.Host,
                    "Opening the host chooser must permit changing host or signing out instead of immediately reconnecting the remembered host.");
                choose.FindControl<Button>("TailscalePair")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                E2eWorkspace.Until(() => chosen is not null);
                Require(privateNetwork.BootstrapCalls == 1 && chosen!.Token == rememberedPairing.Token,
                    "Explicitly connecting the remembered host reuses its own approved pairing secret through the injected network.");
            }
            finally { chooseWindow.Close(); }
            foreach (var (peers, expected, text) in new (TailscalePeer[], string, string)[]
            {
                ([new("other", "100.70.1.5"), new("saved", "100.70.1.9")], "saved", rememberedPairing.Host),
                ([new("alpha", "100.70.1.5"), new("beta", "100.70.1.6")], "alpha", rememberedPairing.Host),
                ([new("solo", "100.70.1.7")], "solo", rememberedPairing.Host)
            })
            {
                var defaulted = new TailscaleConnectView(rememberedPath, network: new PickerNetwork { Peers = peers }, restorePairing: false);
                var defaultedWindow = new Window { Content = defaulted, Width = 460, Height = 540 };
                try
                {
                    defaultedWindow.Show();
                    E2eWorkspace.Until(() => defaulted.FindControl<TextBlock>("TailscaleProgress")!.Text?.StartsWith("Found", StringComparison.Ordinal) == true);
                    var selected = defaulted.FindControl<ComboBox>("TailscaleHosts")!.SelectedItem as TailscalePeer;
                    Require(selected?.Name == expected && !defaulted.FindControl<TextBox>("TailscaleHost")!.IsVisible && defaulted.FindControl<Button>("TailscaleManual")!.IsVisible &&
                        (expected == "saved" ? defaulted.FindControl<TextBox>("TailscaleHost")!.Text == text : defaulted.FindControl<TextBox>("TailscaleHost")!.Text == selected!.Address),
                        "Discovery selects the remembered peer (kept as is), else the first peer, and the embedded picker hides the host-name field behind manual entry.");
                }
                finally { defaultedWindow.Close(); }
            }
        }
        finally { peer.Close(); window.Close(); }
        Console.WriteLine("PASS Tailscale UI: bootstrap picker, actionable pairing prompt in every window, approval identity/code, RPC commands, retained rows and subscription teardown");
    }

    private static void Registry()
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<ApprovedDevice> persisted = [];
        var registry = new PairingRegistry([], next => persisted = next, () => now);
        var token = TailscaleClient.NewPairing("host").Token;
        Require(registry.Request("bad", "node", "phone", "me") == "invalid", "Malformed pairing tokens are refused.");
        Require(registry.Request(token, "node", "phone", "me") == "pending" && registry.ApprovedNode(token) is null, "New devices never authenticate before approval.");
        Require(registry.Request(token, "other-node", "impostor", "other") == "denied", "A pending token cannot move to another Tailscale node.");
        var pending = registry.Status("ready", "host").Pending.Single();
        Require(pending.Code == PairingRegistry.Hash(token)[..8].ToUpperInvariant(), "Host and client compare the token fingerprint.");
        registry.Decide(pending.Id, true);
        Require(registry.ApprovedNode(token) is not null, "Approval grants the client token.");
        Require(registry.Request(token, "other-node", "impostor", "other") == "denied", "Remembered pairing is bound to its original node.");
        var restarted = new PairingRegistry(persisted, next => persisted = next);
        Require(restarted.ApprovedNode(token) is not null, "The grant survives host restart.");
        var secondToken = TailscaleClient.NewPairing("host").Token;
        restarted.Request(secondToken, "node", "renamed-phone", "me");
        restarted.Decide(PairingRegistry.Hash(secondToken), true);
        Require(restarted.Status("ready", "host").Approved.Count == 1 && restarted.ApprovedNode(token) is not null && restarted.ApprovedNode(secondToken) is not null,
            "A second approved client secret on the same verified node keeps existing sessions and displays one device.");
        restarted = new PairingRegistry(persisted, next => persisted = next);
        Require(restarted.Status("ready", "host").Approved.Count == 1, "Persisted duplicate device grants also display one device after restart.");
        Require(!JsonSerializer.Serialize(persisted).Contains(token, StringComparison.Ordinal), "Host state stores hashes, never client secrets.");
        restarted.Revoke(pending.Id);
        Require(restarted.ApprovedNode(token) is null && restarted.ApprovedNode(secondToken) is null && persisted.Count == 0, "Revoking the device removes every persisted grant for that node.");
        var expiring = TailscaleClient.NewPairing("host").Token;
        registry.Request(expiring, "node", "phone", "me");
        now = now.AddMinutes(3);
        Require(registry.Status("ready", "host").Pending.Count == 0, "Unapproved requests expire.");
        try { registry.Decide(PairingRegistry.Hash(expiring), true); throw new Exception("Expired approval succeeded."); }
        catch (InvalidOperationException) { }
        registry.Request(expiring, "node", "phone", "me");
        registry.Decide(PairingRegistry.Hash(expiring), false);
        Require(registry.Request(expiring, "node", "phone", "me") == "denied", "Declining does not recreate the request on the next poll.");
        var bounded = new PairingRegistry([], _ => { });
        for (var index = 0; index < 32; index++) bounded.Request(TailscaleClient.NewPairing("host").Token, "node", "phone", "me");
        Require(bounded.Request(TailscaleClient.NewPairing("host").Token, "node", "phone", "me") == "busy", "Pending requests have a hard bound.");
    }

    private static void RenewedDevice()
    {
        const string Old = "tereditor-android.tailba8684.ts.net";
        Require(PairingRegistry.StableName("Tereditor-Android-2.tailba8684.ts.net") == Old && PairingRegistry.StableName("phone-2") == "phone" && PairingRegistry.StableName("node-a") == "node-a" && PairingRegistry.StableName("x-") == "x-",
            "Tailscale's automatic numeric suffix is ignored when matching a device name.");
        IReadOnlyList<ApprovedDevice> persisted = [];
        var registry = new PairingRegistry([], next => persisted = next);
        var first = TailscaleClient.NewPairing("host").Token;
        registry.Request(first, "node-1", Old, "me@example.com");
        Require(registry.Status("ready", "host").Pending.Single().Note is null, "A first-time device has no known-device note.");
        registry.Decide(PairingRegistry.Hash(first), true);
        var renewed = TailscaleClient.NewPairing("host").Token;
        Require(registry.Request(renewed, "node-2", "tereditor-android-2.tailba8684.ts.net", "ME@example.com") == "pending" && registry.ApprovedNode(renewed) is null, "A known name on a new node and key is never trusted before approval.");
        var note = registry.Status("ready", "host").Pending.Single().Note;
        Require(note is not null && note.StartsWith("Known device with a new key.", StringComparison.Ordinal) && note.Contains("replaces", StringComparison.Ordinal), "The request explains that it replaces a known device.");
        Require(registry.Status("ready", "host").Approved.Count == 1 && registry.ApprovedNode(first) is not null, "The old record stays valid until the new key is approved.");
        registry.Decide(PairingRegistry.Hash(renewed), true);
        var approved = registry.Status("ready", "host").Approved.Single();
        Require(registry.ApprovedNode(renewed) is not null && registry.ApprovedNode(first) is null && persisted.Count == 1 && persisted[0].NodeId == "node-2" && approved.Name.StartsWith("tereditor-android-2", StringComparison.Ordinal),
            "Approving replaces the remembered record instead of keeping a duplicate.");
        var other = TailscaleClient.NewPairing("host").Token;
        registry.Request(other, "node-3", Old, "someone@example.com");
        Require(registry.Status("ready", "host").Pending.Single().Note is null, "A different Tailscale user with the same device name is not a known device.");
        registry.Decide(PairingRegistry.Hash(other), true);
        Require(registry.Status("ready", "host").Approved.Count == 2 && registry.ApprovedNode(renewed) is not null, "A different user's device never replaces another user's record.");
        var sameNode = TailscaleClient.NewPairing("host").Token;
        registry.Request(sameNode, "node-2", "tereditor-android-2.tailba8684.ts.net", "me@example.com");
        Require(registry.Status("ready", "host").Pending.Single().Note == "Known device with a new key.", "A known node with a new key says so without announcing a replacement.");
    }

    private static void Addresses()
    {
        foreach (var address in new[] { "100.64.0.1", "100.127.255.254", "fd7a:115c:a1e0::1" })
            Require(TailscaleCli.IsTailnetAddress(IPAddress.Parse(address)), "Tailnet addresses are recognized.");
        foreach (var address in new[] { "127.0.0.1", "192.168.1.2", "100.63.255.255", "100.128.0.1", "::1", "fd7a:115c:a1e1::1" })
            Require(!TailscaleCli.IsTailnetAddress(IPAddress.Parse(address)), "Non-tailnet addresses are excluded.");
        using var status = JsonDocument.Parse("""{"Peer":{"a":{"Online":true,"DNSName":"host.tailnet.ts.net.","TailscaleIPs":["100.70.1.2"]},"b":{"Online":false,"DNSName":"offline.","TailscaleIPs":["100.70.1.3"]},"c":{"Online":true,"DNSName":"lan.","TailscaleIPs":["192.168.1.2"]}}}""");
        Require(TailscaleCli.Peers(status.RootElement).SequenceEqual([new TailscalePeer("host.tailnet.ts.net", "100.70.1.2")]), "Discovery probes only online tailnet peers.");
    }

    private static async Task BootstrapValidation()
    {
        foreach (var host in new[] { "127.0.0.1", "192.168.1.2", "example.com/path", "host:123", "user@host", "host?query" })
        {
            try { await TailscaleClient.BootstrapAsync(host, CancellationToken.None); throw new Exception("Unsafe bootstrap address accepted: " + host); }
            catch (IOException) { }
        }
        try { await TailscaleClient.BootstrapAsync("tereditor-pairing-test.invalid", CancellationToken.None); throw new Exception("Unknown bootstrap hostname accepted."); }
        catch (IOException error)
        {
            Require(error.InnerException is SocketException && error.Message.Contains("Turn on Tailscale", StringComparison.Ordinal) &&
                error.Message.Contains("host name and MagicDNS", StringComparison.Ordinal), "DNS failures explain connection checks without asserting Tailscale is definitely off.");
        }
    }

    private sealed class PairingHandler(Func<int, TailscalePairReply> reply) : HttpMessageHandler
    {
        public readonly List<string> Tokens = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Require(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/tereditor/pair", "The client uses the bootstrap pairing route.");
            Tokens.Add(request.Headers.GetValues("X-tereditor-Pairing").Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply(Tokens.Count), options: PluginJson.Options) });
        }
    }

    private sealed class PickerHandler(PickerNetwork network) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker pairing = new(new PairingHandler(_ => new("approved", "http://100.70.1.2:54123/")));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/tereditor" &&
                network.Peers.FirstOrDefault(peer => peer.Address == request.RequestUri.Host) is { } found)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new TailscaleHostInfo(found.Name), options: PluginJson.Options) });
            return pairing.SendAsync(request, cancellationToken);
        }
    }

    private sealed class PickerNetwork : ITailscaleClientNetwork
    {
        public int BootstrapCalls;
        public IReadOnlyList<TailscalePeer> Peers = [];
        public HttpMessageHandler CreateHandler() => new PickerHandler(this);
        public Task<Uri> BootstrapAsync(string host, CancellationToken cancellationToken)
        {
            BootstrapCalls++;
            return Task.FromResult(new Uri(Peers.Any(peer => peer.Address == host) ? "http://" + host + ":54124/" : "http://100.70.1.2:54124/"));
        }
        public Task<IReadOnlyList<TailscalePeer>> PeersAsync(CancellationToken cancellationToken) => Task.FromResult(Peers);
    }

    private static async Task ClientPolling()
    {
        var pairing = TailscaleClient.NewPairing("host");
        var handler = new PairingHandler(attempt => attempt == 1 ? new("pending") : new("approved", "http://100.70.1.2:60000/"));
        using var client = new TailscaleClient(handler, (_, _) => Task.FromResult(new Uri("http://100.70.1.2:54124/")));
        string? progress = null;
        var connected = await client.PairAsync(pairing, text => progress = text, CancellationToken.None);
        Require(connected == new TailscaleConnection("http://100.70.1.2:60000/", pairing.Token) && handler.Tokens.SequenceEqual([pairing.Token, pairing.Token]),
            "The client polls with one secret and follows the approved listener's actual port.");
        Require(progress?.Contains(PairingRegistry.Hash(pairing.Token)[..8].ToUpperInvariant(), StringComparison.Ordinal) == true,
            "The client displays the host's comparison fingerprint.");
        foreach (var address in new[] { "http://192.168.1.2:1234", "http://100.70.1.3:1234", "https://100.70.1.2:1234", "http://100.70.1.2:1234/path" })
        {
            using var invalid = new TailscaleClient(new PairingHandler(_ => new("approved", address)), (_, _) => Task.FromResult(new Uri("http://100.70.1.2:54124/")));
            try { await invalid.PairAsync(pairing, null, CancellationToken.None); throw new Exception("Invalid approval endpoint accepted: " + address); }
            catch (IOException) { }
        }
        using var cancellation = new CancellationTokenSource();
        using var waiting = new TailscaleClient(new PairingHandler(_ => { cancellation.Cancel(); return new("pending"); }), (_, _) => Task.FromResult(new Uri("http://100.70.1.2:54124/")));
        try { await waiting.PairAsync(pairing, null, cancellation.Token); throw new Exception("Pairing ignored cancellation."); }
        catch (OperationCanceledException) { }
    }

    private sealed class FailingHandler(Func<HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(reply());
    }

    private static async Task<string> PairingFailure(HttpMessageHandler handler, Uri bootstrap, TailscaleRemembered pairing, CancellationToken cancellationToken)
    {
        using var client = new TailscaleClient(handler, (_, _) => Task.FromResult(bootstrap));
        try { await client.PairAsync(pairing, null, cancellationToken); }
        catch (IOException error) { return error.Message; }
        throw new InvalidOperationException("Pairing was expected to fail.");
    }

    /// <summary>A CLI that prints plain text where JSON is expected shows its own short text, never a parser error.</summary>
    private static async Task CliText(string directory)
    {
        if (OperatingSystem.IsWindows()) return; // the fake CLI is a shell script
        Directory.CreateDirectory(directory);
        var fake = Path.Combine(directory, "tailscale");
        var saved = TailscaleCli.ExecutableOverride;
        try
        {
            TailscaleCli.ExecutableOverride = fake;
            foreach (var (script, expected) in new[]
            {
                ("echo 'Tailscale is stopped.'", "Tailscale is stopped. Open the Tailscale app and sign in."),
                ("echo 'Tailscale is stopped.'; exit 1", "Tailscale is stopped. Open the Tailscale app and sign in."),
                ("echo 'The Tailscale daemon is not running' >&2; exit 1", "The Tailscale daemon is not running."),
                ("echo 'Tailscale ' \"$(printf 'x%.0s' $(seq 200))\"", "Tailscale is unavailable. Check that it is installed and connected."),
                ("exit 0", "Tailscale is unavailable. Check that it is installed and connected.")
            })
            {
                File.WriteAllText(fake, "#!/bin/sh\n" + script + "\n");
                File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                string message;
                try { using var _ = await TailscaleCli.RunAsync("status", null, CancellationToken.None); throw new InvalidOperationException("Plain text was parsed as JSON."); }
                catch (IOException error) { message = error.Message; }
                Require(message == expected, "Plain CLI output (" + script + ") shows '" + expected + "', not: " + message);
            }
            File.WriteAllText(fake, "#!/bin/sh\necho '{\"BackendState\":\"Running\"}'\n");
            using var good = await TailscaleCli.RunAsync("status", null, CancellationToken.None);
            Require(good.RootElement.GetProperty("BackendState").GetString() == "Running", "JSON output still parses.");
        }
        finally { TailscaleCli.ExecutableOverride = saved; }
    }

    private static async Task PairingFailures()
    {
        var pairing = TailscaleClient.NewPairing("host");
        foreach (var (reply, expected) in new (Func<HttpResponseMessage>, string)[]
        {
            (() => new(HttpStatusCode.ServiceUnavailable), "Open Settings › Tailscale on the host"),
            (() => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("<html>") }, "Open Settings › Tailscale on the host"),
            (() => new(HttpStatusCode.Forbidden), "same tailnet"),
            (() => new(HttpStatusCode.NotFound), "Tailscale plugin is on"),
            (() => new(HttpStatusCode.InternalServerError), "HTTP 500"),
            (() => new(HttpStatusCode.OK) { Content = new StringContent("<html>") }, "Update tereditor"),
            (() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new TailscalePairReply("busy"), options: PluginJson.Options) }, "Approve or decline them"),
            (() => throw new HttpRequestException("Connection refused"), "Check that tereditor is running"),
            (() => throw new TaskCanceledException(), "Check that tereditor is running")
        })
        {
            var message = await PairingFailure(new FailingHandler(reply), new Uri("http://100.70.1.2:54124/"), pairing, CancellationToken.None);
            Require(message.Contains(expected, StringComparison.Ordinal) && !message.Contains("Response status code", StringComparison.Ordinal),
                "A failed pairing says what to do (" + expected + "): " + message);
        }
    }

    // 127.0.0.1 stands for the tailnet address and ::1 for a listener the tailnet cannot reach, as the loopback one Serve on start opens.
    // A kernel without IPv6 (some Linux containers) cannot bind ::1; there 127.0.0.2 is that listener, since Linux routes all of 127/8 to loopback.
    private static readonly IPAddress Unreachable = Socket.OSSupportsIPv6 || !OperatingSystem.IsLinux() ? IPAddress.IPv6Loopback : IPAddress.Parse("127.0.0.2");

    private static async Task BesideAnotherListener(string directory)
    {
        Directory.CreateDirectory(directory);
        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var bootstrapPort = ((IPEndPoint)reserved.LocalEndpoint).Port;
        reserved.Stop();
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var bridge = new TailscaleServing();
        var network = new Network();
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Builtins = [(TailscaleContract.Manifest with { EnabledByDefault = true }, new TailscaleHost(bridge) { Network = network, PairingPort = bootstrapPort })]
        });
        await using var listener = new HostListener(directory, state, null, runtime);
        listener.ConfigureTailscale(bridge);
        await runtime.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<TailscaleStatus> Status() => PluginJson.Convert<TailscaleStatus>(await runtime.CallAsync(new("tailscale", "status", new TailscaleStatusParams(), "fixture"), timeout.Token));
        while (!(await Status()).Detail.StartsWith("Ready", StringComparison.Ordinal)) await Task.Delay(20, timeout.Token);
        var bootstrap = new Uri($"http://127.0.0.1:{bootstrapPort}/");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = bootstrap };
        var token = TailscaleClient.NewPairing("fixture").Token;
        async Task<TailscalePairReply> Pair()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "tereditor/pair");
            request.Headers.Add("X-tereditor-Pairing", token);
            using var response = await http.SendAsync(request, timeout.Token);
            Require(response.IsSuccessStatusCode, "An approved device pairs whatever else the host serves: HTTP " + (int)response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<TailscalePairReply>(PluginJson.Options, timeout.Token))!;
        }
        async Task Rejected(string address, string credential, string message)
        {
            using var client = new RemoteStateAdapter(new Uri(address), credential);
            try { await client.GetHandshakeAsync(timeout.Token); }
            catch (RpcException) { return; }
            throw new InvalidOperationException(message);
        }
        Require((await Pair()).State == "pending", "A new device waits for approval.");
        await runtime.CallAsync(new("tailscale", "decide", new TailscaleDecision(PairingRegistry.Hash(token), true), "fixture"), timeout.Token);

        var changes = 0;
        listener.Changed += () => Interlocked.Increment(ref changes);
        // A refused credential would not tell a stopped listener from a running one; a free port does.
        void Stopped(string address, string message)
        {
            Require(listener.TailnetEndpoint is null, message);
            using var freed = new TcpListener(IPAddress.Loopback, new Uri(address).Port);
            freed.Start();
        }
        // Serve on start is on but has not started yet: pairing must leave the shared listener's place to it.
        await state.ChangeAsync([HostStateChange.Setting("serve-on-start", "true")], timeout.Token);
        var early = await Pair();
        Require(early.State == "approved" && listener.Endpoint is null, "With Serve on start on, pairing serves beside the shared listener.");
        Require(listener.TailnetEndpoint?.ToString() == early.Address && changes == 1, "Pairing's own listener is announced with its address.");
        Require((await Pair()).Address == early.Address && changes == 1, "Pairing again keeps the one listener.");
        await listener.StopAsync(timeout.Token);
        Require(changes > 1, "Stopping pairing's own listener is announced.");
        Stopped(early.Address!, "Stop listening stops pairing's listener when nothing else listens.");
        await Pair();
        await listener.StartOnLaunchAsync(0);
        Require(listener.Endpoint is not null && listener.StartFailure is null, "Serve on start still starts after a device paired first.");
        Require(listener.TailnetEndpoint is not null, "Pairing's listener is still known after the shared one starts.");
        await listener.StopAsync(timeout.Token);

        await listener.StartAsync(Unreachable, 0, listener.Token, timeout.Token);
        var shared = listener.Endpoint!;
        var ready = await Pair();
        Require(ready.State == "approved" && listener.TailnetEndpoint?.ToString() == ready.Address && listener.Endpoint == shared,
            "A listener the tailnet cannot reach stays as it is, and pairing opens its own.");
        using (var paired = new RemoteStateAdapter(new Uri(ready.Address!), token))
            Require((await paired.GetStateAsync(timeout.Token)).ConnectedThroughTailscale, "The paired secret connects to the pairing listener.");
        await Rejected(ready.Address!, listener.Token, "The pairing listener accepts paired devices only, not the shared listener's token.");
        await listener.StopAsync(timeout.Token);
        Require(listener.Endpoint is null, "Stop listening stops the shared listener.");
        Stopped(ready.Address!, "Stop listening stops pairing's listener beside the shared one.");

        await listener.StartAsync(Unreachable, 0, listener.Token, timeout.Token);
        shared = listener.Endpoint!;
        ready = await Pair();
        await state.ChangeAsync([HostStateChange.PluginEnabled("tailscale", false)], timeout.Token);
        // The plugin reads Disabled at once; its disposer stops pairing's listener after that.
        while ((await runtime.ListAsync(timeout.Token)).Single().Status != PluginStatus.Disabled || listener.TailnetEndpoint is not null) await Task.Delay(20, timeout.Token);
        Stopped(ready.Address!, "Disabling the plugin stops pairing's listener.");
        Require(listener.Endpoint == shared, "Disabling the plugin leaves the user's listener serving.");

        await state.ChangeAsync([HostStateChange.PluginEnabled("tailscale", true)], timeout.Token);
        while ((await runtime.ListAsync(timeout.Token)).Single().Status != PluginStatus.Active || !(await Status()).Detail.StartsWith("Ready", StringComparison.Ordinal)) await Task.Delay(20, timeout.Token);
        // A host that cannot serve the approved device says why on both sides, without sending its own exception text.
        var serve = bridge.EnsureListening!;
        async Task<string> Refusal() => await PairingFailure(new SocketsHttpHandler { UseProxy = false }, bootstrap, new("fixture", token), timeout.Token);
        bridge.EnsureListening = (_, _) => throw new IOException("private host detail");
        var message = await Refusal();
        Require(message.Contains("could not accept the connection", StringComparison.Ordinal) && message.Contains("Settings › Tailscale", StringComparison.Ordinal) &&
            !message.Contains("private host detail", StringComparison.Ordinal), "The client learns the host approved it but cannot serve it: " + message);
        Require((await Status()).Detail.Contains("private host detail", StringComparison.Ordinal), "The host's own settings page shows the cause.");
        bridge.EnsureListening = (_, _) => throw new TailscaleServingException("Start the host with TEREDITOR_BIND set to its Tailscale address.");
        message = await Refusal();
        Require(message.Contains("TEREDITOR_BIND", StringComparison.Ordinal), "A reason worded for the device reaches it: " + message);
        bridge.EnsureListening = serve;
        Require((await Pair()).State == "approved" && (await Status()).Detail.StartsWith("Ready", StringComparison.Ordinal), "A later successful connection clears the problem.");
        network.Failure = "private identity detail";
        message = await Refusal();
        Require(message.Contains("Open Settings › Tailscale on the host", StringComparison.Ordinal) && !message.Contains("private", StringComparison.Ordinal) &&
            (await Status()).Detail.Contains("private identity detail", StringComparison.Ordinal), "A failed identity check shows its cause on the host only: " + message);
        var last = listener.TailnetEndpoint!.ToString();
        await listener.DisposeAsync();
        Stopped(last, "Quitting stops pairing's listener.");
    }

    private sealed class Network : TailscaleNetwork
    {
        public bool Allow = true;
        public string NodeId = "phone-node";
        public string? Failure;
        internal override Task<TailscaleLocal> SelfAsync(CancellationToken cancellationToken) => Task.FromResult(new TailscaleLocal(IPAddress.Loopback, "fixture.tailnet.ts.net"));
        internal override Task<TailscaleIdentity?> PeerAsync(IPAddress address, CancellationToken cancellationToken) => Failure is { } failure ? throw new IOException(failure) :
            Task.FromResult(Allow ? new TailscaleIdentity(NodeId, "phone.tailnet.ts.net", "fixture@example.test") : null);
    }

    private sealed class FlippingNetwork : TailscaleNetwork
    {
        public volatile bool Connected;
        public int Detections;
        internal override Task<TailscaleLocal> SelfAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Detections);
            return Connected ? Task.FromResult(new TailscaleLocal(IPAddress.Loopback, "late.tailnet.ts.net")) : throw new IOException("Connect this host to Tailscale first.");
        }
    }

    private static async Task LateConnection(string directory)
    {
        Directory.CreateDirectory(directory);
        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var port = ((IPEndPoint)reserved.LocalEndpoint).Port;
        reserved.Stop();
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var bridge = new TailscaleServing();
        var network = new FlippingNetwork();
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Builtins = [(TailscaleContract.Manifest with { EnabledByDefault = true }, new TailscaleHost(bridge) { Network = network, PairingPort = port })]
        });
        await using var listener = new HostListener(directory, state, null, runtime);
        listener.ConfigureTailscale(bridge);
        await runtime.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task<TailscaleStatus> Call(PluginMethod<TailscaleStatusParams, TailscaleStatus> method) =>
            PluginJson.Convert<TailscaleStatus>(await runtime.CallAsync(new("tailscale", method.Name, new TailscaleStatusParams(), "fixture"), timeout.Token));
        async Task Until(Func<TailscaleStatus, bool> done, PluginMethod<TailscaleStatusParams, TailscaleStatus> method)
        {
            while (!done(await Call(method))) await Task.Delay(20, timeout.Token);
        }
        await Until(TailscaleContract.IsUnavailable, TailscaleContract.Status);
        var detections = network.Detections;
        await Task.Delay(200, timeout.Token);
        Require(network.Detections == detections, "An unavailable host does not poll Tailscale by itself.");
        await Until(TailscaleContract.IsUnavailable, TailscaleContract.Refresh);
        Require((await Call(TailscaleContract.Status)).HostName is null, "Refreshing while still disconnected stays unavailable.");
        network.Connected = true;
        await Until(status => status.Detail.StartsWith("Ready", StringComparison.Ordinal), TailscaleContract.Refresh);
        Require((await Call(TailscaleContract.Status)).HostName == "late.tailnet.ts.net", "Connecting after launch makes pairing available after a refresh.");
    }

    // A device secret works only on a connection from the device's own node, at every connect, and only while the device is approved.
    private static async Task SecretBoundToSource(string directory)
    {
        Directory.CreateDirectory(directory);
        const string Forwarding = "ASPNETCORE_FORWARDEDHEADERS_ENABLED";
        var serving = new TailscaleServing();
        var state = new HostStateStore(Path.Combine(directory, "state"));
        await using var runtime = new PluginRuntime(new() { StateDirectory = Path.Combine(directory, "state"), State = state, Builtins = [] });
        await using var listener = new HostListener(directory, state, null, runtime);
        listener.ConfigureTailscale(serving);
        var forwarding = Environment.GetEnvironmentVariable(Forwarding);
        Environment.SetEnvironmentVariable(Forwarding, "true");
        // The listener starts before the plugin, as Serve on start does.
        try { await listener.StartAsync(IPAddress.Loopback, 0, listener.Token); }
        finally { Environment.SetEnvironmentVariable(Forwarding, forwarding); }

        var registry = new PairingRegistry([], _ => { });
        var token = TailscaleClient.NewPairing("host").Token;
        registry.Request(token, "phone", "phone", "me");
        registry.Decide(PairingRegistry.Hash(token), true);
        var asked = new System.Collections.Concurrent.ConcurrentQueue<IPAddress>();
        Func<string?> source = () => "phone";
        serving.ApprovedNode = registry.ApprovedNode;
        serving.NodeAt = (address, _) => { asked.Enqueue(address); return Task.FromResult(source()); };

        async Task<RpcPeer> Connect()
        {
            var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.AddSubProtocol(RpcWire.Subprotocol);
            socket.Options.SetRequestHeader("X-Forwarded-For", "100.64.0.9");
            await socket.ConnectAsync(new UriBuilder(listener.Endpoint!) { Scheme = "ws", Path = "/rpc" }.Uri, CancellationToken.None);
            return new RpcPeer(socket);
        }
        async Task<StatusCode> Call(RpcPeer peer, string credential)
        {
            try
            {
                await using var call = await peer.Open("IStateRpc/HandshakeAsync", LocalBrowserConnectionChecks.Context(credential));
                await call.Send(new HandshakeRequest());
                await call.End();
                await foreach (var _ in call.Read<HandshakeReply>()) { }
                return StatusCode.OK;
            }
            catch (RpcException error) { return error.StatusCode; }
        }
        async Task<StatusCode> Once(string credential)
        {
            await using var peer = await Connect();
            return await Call(peer, credential);
        }

        await using var device = await Connect();
        Require(await Call(device, token) == StatusCode.OK && await Call(device, token) == StatusCode.OK, "The paired device's own connection is refused.");
        Require(asked.Count == 1 && asked.TryPeek(out var seen) && IPAddress.IsLoopback(seen), "Tailscale is asked once per connection, about the real source address and never a forwarded one: " + string.Join(", ", asked));
        source = () => "laptop";
        Require(await Once(token) == StatusCode.Unauthenticated, "A device secret works from another Tailscale node.");
        source = () => null;
        Require(await Once(token) == StatusCode.Unauthenticated, "A device secret works from an address that is no Tailscale node.");
        source = () => throw new IOException("no answer");
        Require(await Once(token) == StatusCode.Unavailable, "A device is told its secret is wrong while Tailscale does not answer.");
        var before = asked.Count;
        Require(await Once(listener.Token) == StatusCode.OK && await Once(TailscaleClient.NewPairing("host").Token) == StatusCode.Unauthenticated && asked.Count == before, "The host token or an unknown one depends on Tailscale.");

        // The real network: an address outside Tailscale's ranges, loopback included, is no node, and the tailscale program is not run for it.
        var executable = TailscaleCli.ExecutableOverride;
        TailscaleCli.ExecutableOverride = Path.Combine(directory, "missing-tailscale");
        try
        {
            foreach (var address in new[] { "127.0.0.1", "::1", "192.168.1.5", "10.0.0.2" })
                Require(await new TailscaleNetwork().PeerAsync(IPAddress.Parse(address), CancellationToken.None) is null, address + " passes for a Tailscale node.");
        }
        finally { TailscaleCli.ExecutableOverride = executable; }

        await using var owner = await Connect();
        Require(await Call(owner, listener.Token) == StatusCode.OK && device.IsAlive, "The connections are open before the device is revoked.");
        registry.Revoke(PairingRegistry.Hash(token));
        Require(await Call(device, token) == StatusCode.Unauthenticated, "A revoked device is not told why.");
        try { await device.Completion.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException) { throw new InvalidOperationException("Revoking a device leaves its idle connection open."); }
        Require(owner.IsAlive && await Call(owner, listener.Token) == StatusCode.OK, "Revoking a device ends another connection.");
        await listener.StopAsync();
    }

    private static async Task Transport(string directory)
    {
        Directory.CreateDirectory(directory);
        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var bootstrapPort = ((IPEndPoint)reserved.LocalEndpoint).Port;
        reserved.Stop();
        var state = new HostStateStore(Path.Combine(directory, "state"));
        var bridge = new TailscaleServing();
        var network = new Network();
        var module = new TailscaleHost(bridge) { Network = network, PairingPort = bootstrapPort };
        await using var runtime = new PluginRuntime(new()
        {
            StateDirectory = Path.Combine(directory, "state"),
            State = state,
            Builtins = [(TailscaleContract.Manifest with { EnabledByDefault = true }, module)]
        });
        await using var listener = new HostListener(directory, state, null, runtime);
        listener.ConfigureTailscale(bridge);
        await runtime.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task<TailscaleStatus> Status() => PluginJson.Convert<TailscaleStatus>(await runtime.CallAsync(new("tailscale", "status", new TailscaleStatusParams(), "fixture"), timeout.Token));
        while (!(await Status()).Detail.StartsWith("Ready", StringComparison.Ordinal)) await Task.Delay(20, timeout.Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{bootstrapPort}/") };
        var discovery = await http.GetStringAsync("tereditor", timeout.Token);
        Require(discovery.Contains("fixture.tailnet.ts.net", StringComparison.Ordinal) && !discovery.Contains("token", StringComparison.OrdinalIgnoreCase), "Discovery reveals only the host name.");
        network.Allow = false;
        using (var denied = await http.GetAsync("tereditor", timeout.Token)) Require(denied.StatusCode == HttpStatusCode.Forbidden, "Unverified identities cannot even discover the host.");
        network.Allow = true;
        var token = TailscaleClient.NewPairing("fixture").Token;
        async Task<TailscalePairReply> Pair()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "tereditor/pair");
            request.Headers.Add("X-tereditor-Pairing", token);
            using var response = await http.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<TailscalePairReply>(PluginJson.Options, timeout.Token))!;
        }
        var waiting = await Pair();
        Require(waiting is { State: "pending", Address: null } && listener.Endpoint is null, "Pending requests reveal no endpoint and do not start serving.");
        var device = (await Status()).Pending.Single();
        await runtime.CallAsync(new("tailscale", "decide", new TailscaleDecision(device.Id, true), "fixture"), timeout.Token);
        var ready = await Pair();
        Require(ready.State == "approved" && ready.Address == listener.Endpoint!.ToString(), "Approval starts the embedded listener and returns its actual port.");
        var firstAddress = ready.Address;
        await state.ChangeAsync([HostStateChange.PluginEnabled("tailscale", false)], timeout.Token);
        // The plugin reads Disabled at once; its disposer drops authentication and the listener after in-flight calls drain.
        while ((await runtime.ListAsync(timeout.Token)).Single().Status != PluginStatus.Disabled || bridge.ApprovedNode is not null || listener.Endpoint is not null)
            await Task.Delay(20, timeout.Token);
        Require(bridge.ApprovedNode is null && listener.Endpoint is null, "Stopping the plugin drops its authentication and listener.");
        using var previousPort = new TcpListener(IPAddress.Loopback, new Uri(firstAddress!).Port);
        previousPort.Start();
        await state.ChangeAsync([HostStateChange.PluginEnabled("tailscale", true)], timeout.Token);
        while ((await runtime.ListAsync(timeout.Token)).Single().Status != PluginStatus.Active || !(await Status()).Detail.StartsWith("Ready", StringComparison.Ordinal)) await Task.Delay(20, timeout.Token);
        ready = await Pair();
        Require(ready.State == "approved" && (await Status()).Pending.Count == 0 && ready.Address != firstAddress,
            "Reactivation restores the grant without approval and advertises the new ephemeral port.");
        previousPort.Stop();
        using var paired = new RemoteStateAdapter(new Uri(ready.Address!), token);
        await paired.GetHandshakeAsync(timeout.Token);
        await BrowserTailscaleChecks.StreamRoutes(bootstrapPort, token, new Uri(ready.Address!), timeout.Token);
        using var ordinary = new RemoteStateAdapter(new Uri(ready.Address!), listener.Token);
        await ordinary.GetHandshakeAsync(timeout.Token);
        using var remotePlugins = new RemotePluginAdapter(new Uri(ready.Address!), listener.Token);
        Require(PluginJson.Convert<TailscaleStatus>(await remotePlugins.CallAsync(new("tailscale", "status", new TailscaleStatusParams(), "remote"), timeout.Token)).Approved.Single().Id == device.Id,
            "Approved devices have local/remote plugin parity.");
        Require((await paired.GetStateAsync(timeout.Token)).ConnectedThroughTailscale && !(await ordinary.GetStateAsync(timeout.Token)).ConnectedThroughTailscale,
            "The host tags a Tailscale-paired connection, and only that one, as depending on Tailscale.");
        try { await paired.ChangeAsync([HostStateChange.PluginEnabled("tailscale", false)], timeout.Token); throw new Exception("A Tailscale client turned Tailscale off."); }
        catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition && error.Message == TailscaleDependence.Refusal) { }
        try { await paired.ChangeAsync([HostStateChange.PluginSettings("tailscale", null)], timeout.Token); throw new Exception("A Tailscale client reset Tailscale off."); }
        catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition) { }
        Require((await runtime.ListAsync(timeout.Token)).Single().Status == PluginStatus.Active, "A refused disable leaves Tailscale running.");
        Require(TailscaleDependence.Protected([new PluginRosterEntry("tailscale", "Tailscale", "", "1", 1, PluginOrigin.Builtin, PluginStatus.Active) { DependsOn = ["net"] },
            new PluginRosterEntry("net", "Net", "", "1", 1, PluginOrigin.Builtin, PluginStatus.Active) { DependsOn = ["base"] }]).SetEquals(["tailscale", "net", "base"])
            && TailscaleDependence.TurnsOff(HostStateChange.PluginEnabled("base", false), [new PluginRosterEntry("tailscale", "Tailscale", "", "1", 1, PluginOrigin.Builtin, PluginStatus.Active) { DependsOn = ["base"] }])
            && !TailscaleDependence.TurnsOff(HostStateChange.PluginEnabled("other", false), [])
            && !TailscaleDependence.TurnsOff(HostStateChange.PluginEnabled("tailscale", true), []),
            "Tailscale's dependencies, transitively, get the same guard; enabling and unrelated plugins are not guarded.");
        network.NodeId = "different-node";
        Require((await Pair()).State == "denied", "Another verified node cannot reuse a remembered pairing secret.");
        await LocalBrowserConnectionChecks.Handshake(new Uri(ready.Address!), token, null, allowed: false);
        network.NodeId = "phone-node";
        await runtime.CallAsync(new("tailscale", "revoke", new TailscaleRevoke(device.Id), "fixture"), timeout.Token);
        try { await paired.GetHandshakeAsync(timeout.Token); throw new Exception("Revoked token authenticated."); }
        catch (RpcException error) when (error.StatusCode == StatusCode.Unauthenticated) { }
        var freshToken = TailscaleClient.NewPairing("fixture").Token;
        using (var request = new HttpRequestMessage(HttpMethod.Post, "tereditor/pair"))
        {
            request.Headers.Add("X-tereditor-Pairing", freshToken);
            using var reply = await http.SendAsync(request, timeout.Token);
            reply.EnsureSuccessStatusCode();
        }
        var freshId = PairingRegistry.Hash(freshToken);
        await runtime.CallAsync(new("tailscale", "decide", new TailscaleDecision(freshId, true), "fixture"), timeout.Token);
        using var streaming = new RemoteStateAdapter(new Uri(ready.Address!), freshToken);
        await using var frames = streaming.WatchAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        Require(await frames.MoveNextAsync(), "Approved clients can stream state.");
        var nextFrame = frames.MoveNextAsync().AsTask();
        await runtime.CallAsync(new("tailscale", "revoke", new TailscaleRevoke(freshId), "fixture"), timeout.Token);
        try { await nextFrame.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("Revoked stream remained open."); }
        catch (RpcException) { }
        // A client connected another way may still turn Tailscale off.
        await ordinary.ChangeAsync([HostStateChange.PluginEnabled("tailscale", false)], timeout.Token);
        ordinary.Dispose();
        // The listener drains the requesting client's own connection before it reports stopped.
        while ((await runtime.ListAsync(timeout.Token)).Single().Status != PluginStatus.Disabled || listener.Endpoint is not null) await Task.Delay(20, timeout.Token);
        Require(bridge.ApprovedNode is null && listener.Endpoint is null, "Disabling pairing drops authentication and its owned listener.");
        var clientPath = Path.Combine(directory, "client.json");
        var remembered = new TailscaleRemembered("fixture", token);
        TailscaleClient.Save(clientPath, remembered);
        Require(TailscaleClient.Load(clientPath) == remembered, "The client remembers host name and its own token.");
        if (!OperatingSystem.IsWindows()) Require(File.GetUnixFileMode(clientPath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "Client credentials are private to the OS user.");
        TailscaleClient.Forget(clientPath, "different-token");
        Require(TailscaleClient.Load(clientPath) == remembered, "Forgetting another connection preserves this pairing.");
        TailscaleClient.Forget(clientPath, token);
        Require(TailscaleClient.Load(clientPath) is null, "Disconnect forgets the matching pairing secret.");
    }
}