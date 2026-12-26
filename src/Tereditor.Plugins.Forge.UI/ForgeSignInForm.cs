using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>What a sign-in form is opened for: a server address, the login it replaces, or the one permission to allow.</summary>
public sealed record ForgeSignInRequest(string Address = "", string LoginId = "", string Scope = "");

/// <summary>
/// The one sign-in form of every forge: the server address (when the forge has several), browser sign-in with its one-time code, or an access
/// token, then the progress with Cancel and a plain reason on failure. The settings page and a dialog show the same form; in a login's own row it
/// has no title and no address field, since the row names the server. The token field is
/// masked and emptied the moment it is sent; the form asks the host half how the sign-in is going and cancels it when it is closed.
/// </summary>
public sealed class ForgeSignInForm : StackPanel
{
    /// <summary>Opens a page in this computer's browser; a check replaces it, so no check opens one.</summary>
    internal static Action<string> OpenPage { get; set; } = url => _ = Task.Run(() =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    });

    internal static TimeSpan Ask { get; set; } = TimeSpan.FromMilliseconds(800);

    private readonly IPluginUIContext context;
    private readonly ForgeDefinition forge;
    private readonly ForgeSignInOptions options;
    private readonly ForgeSignInRequest request;
    private readonly Action<string> done;
    private readonly bool local;

    private readonly StackPanel entry = new() { Spacing = 8 };
    private readonly StackPanel progress = new() { Name = "ForgeSignInProgress", Spacing = 8, IsVisible = false };
    private readonly TextBox address = new() { Name = "ForgeSignInAddress", PlaceholderText = "https://git.example.com" };
    private readonly CheckBox allowHttp = new() { Name = "ForgeSignInAllowHttp", IsVisible = false };
    private readonly StackPanel tokenPart = new() { Spacing = 8 };
    private readonly TextBox token = new() { Name = "ForgeSignInToken", PasswordChar = '•', PlaceholderText = "Access token" };
    private readonly TextBlock problem = Ui.Note("", Ui.Danger, 13);
    private CancellationTokenSource? running;
    private string flow = "";

    /// <param name="context">The forge's UI context.</param>
    /// <param name="forge">The forge; it must have <see cref="ForgeDefinition.SignIn"/>.</param>
    /// <param name="request">What the form is opened for.</param>
    /// <param name="done">Called with the note of a finished sign-in, or an empty text.</param>
    /// <param name="cancel">Called when the user closes the form; null shows no Cancel button beside the ways to sign in.</param>
    /// <param name="inRow">The form stands in the row of the login it signs in again: it shows no title and no address field.</param>
    public ForgeSignInForm(IPluginUIContext context, ForgeDefinition forge, ForgeSignInRequest request, Action<string> done, Action? cancel, bool inRow = false)
    {
        this.context = context; this.forge = forge; this.request = request; this.done = done;
        options = forge.SignIn ?? throw new ArgumentException("This forge has no sign-in.", nameof(forge));
        local = context.RevealLabel() is not null;
        Name = "ForgeSignInForm";
        Spacing = 8;
        var again = request.LoginId.Length > 0;
        var title = Ui.Note(request.Scope.Length > 0 ? "Allow the " + request.Scope + " permission"
            : options.ServerChoice ? again ? "Sign in again" : "Add a server"
            : "Sign in to " + options.Place, Ui.TextBrush, 14);
        title.FontWeight = FontWeight.SemiBold;
        if (!inRow) Children.Add(title);
        problem.Name = "ForgeSignInProblem"; problem.IsVisible = false;
        if (options.ServerChoice)
        {
            AutomationProperties.SetName(address, "Server address");
            address.Text = request.Address;
            // A login belongs to its server: signing in again never sends anything to another one.
            address.IsReadOnly = again;
            address.TextChanged += (_, _) => { problem.IsVisible = false; Sync(); };
            address.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; if (BrowserOffered) Start(ForgeSignInWays.Browser); else ShowToken(); } };
            // In a row the address is only what is sent: the login's own.
            if (!inRow) { entry.Children.Add(Ui.Note("Server address", Ui.TextBrush, 13)); entry.Children.Add(address); }
            allowHttp.Content = new TextBlock { Text = "This address is not encrypted. Others on the network could read your login. Sign in anyway.", TextWrapping = TextWrapping.Wrap };
            entry.Children.Add(allowHttp);
        }
        var ways = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        if (BrowserOffered)
        {
            var browser = Ui.Button(request.Scope.Length > 0 ? "Allow in browser" : "Sign in with browser", () => Start(request.Scope.Length > 0 ? ForgeSignInWays.Access : ForgeSignInWays.Browser));
            browser.Name = "ForgeSignInBrowser"; browser.Classes.Add("primary");
            ways.Children.Add(browser);
        }
        else
        {
            var why = Ui.Note($"Browser sign-in is not offered here. {options.Tool} waits for the browser on the computer that runs tereditor's host, and that is another computer. Use an access token.", Ui.Muted, 13);
            why.Name = "ForgeSignInNoBrowser";
            entry.Children.Add(why);
        }
        if (options.TokenPage is not null && request.Scope.Length == 0)
        {
            BuildToken();
            tokenPart.IsVisible = !BrowserOffered;
            if (BrowserOffered)
            {
                var useToken = Ui.Button("Use an access token", ShowToken);
                useToken.Name = "ForgeSignInUseToken";
                ways.Children.Add(useToken);
            }
        }
        if (cancel is not null)
        {
            var close = Ui.Button("Cancel", () => { token.Text = ""; cancel(); });
            close.Name = "ForgeSignInClose";
            ways.Children.Add(close);
        }
        entry.Children.Add(ways);
        if (options.TokenPage is not null) entry.Children.Add(tokenPart);
        Children.Add(entry);
        Children.Add(progress);
        Children.Add(problem);
        AttachedToVisualTree += (_, _) =>
        {
            if (options.ServerChoice && !again) address.Focus();
            // The button that opened a form in a row is gone, so the keyboard goes on in the form.
            else if (inRow) Dispatcher.UIThread.Post(() => this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible)?.Focus(), DispatcherPriority.Loaded);
        };
        DetachedFromVisualTree += (_, _) => { token.Text = ""; Cancel(); };
        Sync();
    }

    private bool BrowserOffered => local || !options.BrowserOnHost;

    private void BuildToken()
    {
        AutomationProperties.SetName(token, "Access token");
        token.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; Start(ForgeSignInWays.Token); } };
        var page = Ui.WebLink("Open the server's token page", OpenTokenPage);
        page.Name = "ForgeSignInTokenPage";
        var send = Ui.Button("Sign in with token", () => Start(ForgeSignInWays.Token));
        send.Name = "ForgeSignInSendToken"; send.HorizontalAlignment = HorizontalAlignment.Left;
        if (!BrowserOffered) send.Classes.Add("primary");
        tokenPart.Children.Add(page);
        tokenPart.Children.Add(Ui.Note(options.TokenPermissions, Ui.Muted, 13));
        tokenPart.Children.Add(token);
        tokenPart.Children.Add(send);
    }

    private void ShowToken() { tokenPart.IsVisible = true; token.Focus(); }

    private void OpenTokenPage()
    {
        if (Root() is { } root) OpenPage(options.TokenPage!(root));
    }

    // The typed address when it is one; else its problem shows and the answer is null.
    private string? Root()
    {
        var (root, wrong) = ForgeAddress.Parse(address.Text);
        if (wrong is null) return root;
        Fail(wrong);
        return null;
    }

    private void Sync()
    {
        var (root, wrong) = ForgeAddress.Parse(address.Text);
        allowHttp.IsVisible = options.ServerChoice && wrong is null && ForgeAddress.Unencrypted(root);
        if (!allowHttp.IsVisible) allowHttp.IsChecked = false;
    }

    private void Fail(string text) { problem.Text = text; problem.IsVisible = text.Length > 0; }

    /// <summary>Starts a sign-in with one of <see cref="ForgeSignInWays"/>. A click calls it, and a page opened by a click that already asked for it.</summary>
    public void Start(string way)
    {
        if (running is not null) return;
        var root = "";
        if (options.ServerChoice)
        {
            if (Root() is not { } typed) return;
            root = typed;
            if (allowHttp.IsVisible && allowHttp.IsChecked != true) { Fail("This address is not encrypted. Use https, or tick the box to sign in anyway."); return; }
        }
        var secret = "";
        if (way == ForgeSignInWays.Token)
        {
            secret = (token.Text ?? "").Trim();
            token.Text = "";
            if (secret.Length == 0) { Fail("Paste an access token first."); return; }
        }
        var start = new ForgeStartSignIn(way) { Address = root, LoginId = request.LoginId, Token = secret, AllowHttp = allowHttp.IsChecked == true, Scope = request.Scope };
        Fail("");
        running = new();
        _ = FollowAsync(start, running);
    }

    /// <summary>Ends a running sign-in here and on the host.</summary>
    private void Cancel()
    {
        if (running is not { } stop) return;
        running = null;
        stop.Cancel();
        if (flow.Length > 0)
        {
            var id = flow;
            flow = "";
            _ = Task.Run(async () =>
            {
                try { await context.RequestAsync(ForgeSignInMethods.Flow, new ForgeSignInFlowQuery(id, Cancel: true)); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            });
        }
        progress.IsVisible = false; entry.IsVisible = true;
    }

    private async Task FollowAsync(ForgeStartSignIn start, CancellationTokenSource stop)
    {
        Progress(new("", ForgeSignInFlow.Working), start.Way);
        ForgeSignInFlow state;
        try
        {
            state = await Task.Run(async () => await context.RequestAsync(ForgeSignInMethods.Start, start));
            start = start with { Token = "" };
            // Canceled before the host answered: the sign-in it started must end too.
            flow = state.Id;
            if (stop.IsCancellationRequested) { running = stop; Cancel(); return; }
            var shown = state;
            while (!state.Ended)
            {
                await Task.Delay(Ask, stop.Token);
                var id = state.Id;
                state = await Task.Run(async () => await context.RequestAsync(ForgeSignInMethods.Flow, new ForgeSignInFlowQuery(id), stop.Token), stop.Token);
                if (stop.IsCancellationRequested) return;
                if (state != shown) Progress(shown = state, start.Way);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is not OutOfMemoryException) { state = new("", ForgeSignInFlow.Failed, "tereditor's host did not answer. Try again."); }
        if (running != stop) return;
        running = null; flow = "";
        progress.IsVisible = false; entry.IsVisible = true;
        if (state.State == ForgeSignInFlow.Done) done(state.Message);
        else if (state.State == ForgeSignInFlow.Failed) Fail(state.Message);
    }

    private void Progress(ForgeSignInFlow state, string way)
    {
        entry.IsVisible = false; progress.IsVisible = true;
        progress.Children.Clear();
        var stop = Ui.Button("Cancel", Cancel); stop.Name = "ForgeSignInCancel";
        if (state.State != ForgeSignInFlow.Waiting)
        {
            progress.Children.Add(Line(way == ForgeSignInWays.Token ? "Checking the token…" : "Starting the browser sign-in…"));
            stop.HorizontalAlignment = HorizontalAlignment.Left;
            progress.Children.Add(stop);
            return;
        }
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        if (state.Code.Length > 0)
        {
            progress.Children.Add(Line("Copy this one-time code. Then open the page and enter it there."));
            var code = Ui.SelectableText(state.Code, Ui.TextBrush, 22);
            code.Name = "ForgeSignInCode"; code.FontFamily = Ui.CodeFont;
            var copy = Ui.Button("Copy code", () => context.CopyText(state.Code, "Copied the code")); copy.Name = "ForgeSignInCopy";
            progress.Children.Add(new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 12, LineSpacing = 8, Children = { code, copy } });
            var open = Ui.Button("Open " + options.Place, () => OpenPage(state.Page)); open.Name = "ForgeSignInOpen"; open.Classes.Add("primary");
            buttons.Children.Add(open);
        }
        else
        {
            progress.Children.Add(Line($"Finish the sign-in in your browser. {options.Tool} opened the page there."));
            var open = Ui.WebLink("Open the page again", () => OpenPage(state.Page)); open.Name = "ForgeSignInOpen";
            buttons.Children.Add(open);
        }
        buttons.Children.Add(stop);
        progress.Children.Add(buttons);
        progress.Children.Add(Ui.Note(("Waiting for the browser… " + options.BrowserNote).TrimEnd(), Ui.Muted, 13));
    }

    private static TextBlock Line(string text) => Ui.Note(text, Ui.TextBrush, 13);
}