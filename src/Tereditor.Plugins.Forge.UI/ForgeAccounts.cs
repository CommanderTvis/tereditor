using System.Collections.Concurrent;

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The accounts section of a forge's settings page: one row per login with its state, Sign in again on a refused one, Sign out… with a
/// confirmation, and the button that opens the sign-in form (<see cref="ForgeSignInForm"/>). Signing in again happens inside the login's row,
/// every other sign-in by that button, one form at a time. It reads the logins when shown, after every change and every half minute while
/// visible; a redraw keeps each row, so an open form keeps its text, its focus and its running sign-in. Another place opens the page with a form
/// filled in through <see cref="Open"/>.
/// </summary>
public sealed class ForgeAccounts : StackPanel
{
    // A form asked for from another place, per forge scheme, until the page of that forge takes it.
    private static readonly ConcurrentDictionary<string, ForgeSignInRequest> Asked = new();
    private static event Action<string>? Arrived;

    private readonly IPluginUIContext context;
    private readonly ForgeDefinition forge;
    private readonly ForgeSignInOptions options;
    private readonly StackPanel rows = new() { Name = "ForgeLogins", Spacing = 12 };
    private readonly TextBlock message = Ui.Note("Checking…", Ui.Muted, 13);
    private readonly TextBlock note = Ui.Note("", Ui.Muted, 13);
    private readonly Button install;
    private readonly Button add;
    private readonly Border form = new() { IsVisible = false };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? lifetime;
    private IDisposable? changes;
    private readonly Dictionary<string, LoginRow> byId = new(StringComparer.Ordinal);
    private ForgeLogins? shown;
    // The row that holds the open form; null when the form is by the add button or there is none.
    private LoginRow? open;
    // A form for a login whose row is not there yet: it opens after the next reading of the logins.
    private ForgeSignInRequest? pending;
    // What the last sign-in or sign-out said, and the login it is about ("" for none).
    private (string Id, string Text) said = ("", "");
    private string confirming = "", leaving = "";
    private int generation;

    public ForgeAccounts(IPluginUIContext context, ForgeDefinition forge)
    {
        this.context = context; this.forge = forge;
        options = forge.SignIn ?? throw new ArgumentException("This forge has no sign-in.", nameof(forge));
        Name = "ForgeAccounts";
        Spacing = 12;
        add = Ui.Button(options.AddFirst, () => ShowForm(new()));
        add.Name = "ForgeAddLogin"; add.HorizontalAlignment = HorizontalAlignment.Left; add.IsVisible = false;
        note.Name = "ForgeLoginNote"; note.IsVisible = false;
        install = Install(options); install.IsVisible = false;
        rows.Children.Add(message);
        form.Classes.Add("settings-row");
        Children.Add(rows); Children.Add(note); Children.Add(add); Children.Add(form);
        poll.Tick += async (_, _) => await LoadAsync();
        AttachedToVisualTree += async (_, _) =>
        {
            lifetime = new();
            poll.Start();
            changes = context.Subscribe(ForgeMethods.RemotesChanged, change => { _ = LoadAsync(); });
            Arrived += Take;
            Take(forge.Scheme);
            await LoadAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Arrived -= Take;
            poll.Stop(); lifetime?.Cancel(); changes?.Dispose(); changes = null;
            pending = null;
            CloseForm();
        };
    }

    /// <summary>Opens the forge's settings page with the sign-in form for a request. Called on the UI thread, by a click.</summary>
    public static void Open(IPluginUIContext context, ForgeDefinition forge, ForgeSignInRequest request)
    {
        Asked[forge.Scheme] = request;
        context.OpenSettings(UiPages.PluginSection(context.Id));
        Arrived?.Invoke(forge.Scheme);
    }

    private void Take(string scheme)
    {
        if (scheme == forge.Scheme && Asked.TryRemove(scheme, out var request)) Show(request);
    }

    // Signing in again belongs to one login's row. Adding a server and allowing a permission belong to no row.
    private static bool ForLogin(ForgeSignInRequest request) => request.LoginId.Length > 0 && request.Scope.Length == 0;

    private void Show(ForgeSignInRequest request)
    {
        if (ForLogin(request) && !byId.ContainsKey(request.LoginId))
        {
            pending = request;
            _ = LoadAsync();
        }
        else ShowForm(request);
    }

    private void ShowForm(ForgeSignInRequest request)
    {
        pending = null;
        var row = ForLogin(request) ? byId.GetValueOrDefault(request.LoginId) : null;
        // The row's form is already open: keep it, and with it what was typed and what runs.
        if (row is not null && row == open) { BringForward(row); return; }
        CloseForm();
        said = ("", "");
        if (leaving.Length == 0) confirming = "";
        var made = new ForgeSignInForm(context, forge, request, finished =>
        {
            CloseForm();
            Say(row?.Id ?? "", finished.Length > 0 ? finished : request.Scope.Length > 0 ? "The permission is allowed." : "You are signed in.");
            _ = LoadAsync();
        }, CancelForm, row is not null);
        open = row;
        var place = row?.Form ?? form;
        place.Child = made;
        place.IsVisible = true;
        Render();
        // With nothing to fill in, the click that opened the form is the click that starts it.
        if (!options.ServerChoice) made.Start(request.Scope.Length > 0 ? ForgeSignInWays.Access : ForgeSignInWays.Browser);
        BringForward(place);
    }

    private static void BringForward(Control place) => Dispatcher.UIThread.Post(() => place.BringIntoView(), DispatcherPriority.Loaded);

    // Removing the form from the tree ends its sign-in and drops its token.
    private void CloseForm()
    {
        var row = open;
        open = null;
        form.Child = null; form.IsVisible = false;
        if (row is not null) { row.Form.Child = null; row.Form.IsVisible = false; }
        Render();
    }

    // The user's Cancel: the row's buttons come back, with the keyboard on the one that opened the form.
    private void CancelForm()
    {
        var row = open;
        CloseForm();
        row?.Actions.Children.FirstOrDefault()?.Focus();
    }

    private void Say(string id, string text) { said = (id, text); Notes(); }

    // A result stands at its login's row, and below the list when there is no such row.
    private void Notes()
    {
        var at = said.Text.Length > 0 && said.Id.Length > 0 ? byId.GetValueOrDefault(said.Id) : null;
        foreach (var row in byId.Values) { row.Said.Text = row == at ? said.Text : ""; row.Said.IsVisible = row == at; }
        note.Text = at is null ? said.Text : "";
        note.IsVisible = note.Text.Length > 0;
    }

    internal async Task LoadAsync()
    {
        var mine = ++generation;
        var token = lifetime?.Token ?? CancellationToken.None;
        ForgeLogins answer;
        try { answer = await Task.Run(async () => await context.RequestAsync(ForgeSignInMethods.Logins, new ForgeLoginsQuery(), token).AsTask(), token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is not OutOfMemoryException) { answer = new([], error.Message); }
        if (mine != generation || token.IsCancellationRequested) return;
        // The same answer keeps the rows, and with them the focus.
        if (shown is not { } old || old.Problem != answer.Problem || old.ToolMissing != answer.ToolMissing || !old.Logins.SequenceEqual(answer.Logins))
        {
            shown = answer;
            Render();
        }
        if (pending is { } asked) ShowForm(asked);
    }

    // Changes the rows in place. The row with the open form is never taken out of the tree: that would end its sign-in.
    private void Render()
    {
        if (shown is not { } answer) return;
        var logins = answer.Logins.DistinctBy(l => l.Id).ToList();
        message.Text = answer.Problem ?? (logins.Count == 0 ? "You are not signed in." : "");
        message.Foreground = Ui.TextBrush;
        message.IsVisible = message.Text.Length > 0;
        install.IsVisible = answer.ToolMissing;
        var before = rows.Children.OfType<LoginRow>().ToList();
        var next = new List<LoginRow>(logins.Count + 1);
        foreach (var login in logins)
        {
            if (!byId.TryGetValue(login.Id, out var row)) byId[login.Id] = row = new(login);
            row.Login = login; row.Gone = false;
            next.Add(row);
        }
        // A login that went while its form is open keeps its row, so nothing half done is lost.
        if (open is not null && !next.Contains(open))
        {
            open.Gone = answer.Problem is null;
            next.Insert(Math.Min(before.IndexOf(open), next.Count), open);
        }
        foreach (var row in before.Where(r => !next.Contains(r))) byId.Remove(row.Id);
        if (leaving.Length == 0 && confirming.Length > 0 && !byId.ContainsKey(confirming)) confirming = "";
        foreach (var row in next) Fill(row);
        Arrange([message, install, .. next]);
        add.Content = Ui.Text(logins.Count == 0 ? options.AddFirst : options.AddMore, Ui.TextBrush);
        AutomationProperties.SetName(add, logins.Count == 0 ? options.AddFirst : options.AddMore);
        add.IsVisible = !answer.ToolMissing && form.Child is null;
        Notes();
    }

    // Puts the children in order. The row with the form, or else the one with the focus, stays where it is and the others move around it.
    private void Arrange(IReadOnlyList<Control> wanted)
    {
        var children = rows.Children;
        for (var i = children.Count - 1; i >= 0; i--)
            if (!wanted.Contains(children[i])) children.RemoveAt(i);
        var stays = open ?? wanted.FirstOrDefault(c => c is LoginRow { IsKeyboardFocusWithin: true });
        for (var i = 0; i < wanted.Count; i++)
        {
            var want = wanted[i];
            if (i < children.Count && children[i] == want) continue;
            if (want == stays && children.Contains(want))
                while (children[i] != want) { var other = children[i]; children.RemoveAt(i); children.Add(other); }
            else { children.Remove(want); children.Insert(i, want); }
        }
    }

    /// <summary>The button for a missing tool: its install page in the browser. Nothing is downloaded.</summary>
    public static Button Install(ForgeSignInOptions options)
    {
        var install = Ui.WebLink("Install " + options.Tool, () => ForgeSignInForm.OpenPage(options.InstallPage));
        install.Name = "ForgeInstallTool";
        ToolTip.SetTip(install, options.InstallPage);
        return install;
    }

    private void Fill(LoginRow row)
    {
        var login = row.Login;
        var asking = confirming == login.Id && row != open;
        row.Title.Text = login.Title;
        row.Detail.Text = row.Gone ? "This login is no longer in the list." : login.Detail;
        row.Detail.Foreground = login.Refused && !row.Gone ? Ui.Danger : Ui.Muted;
        row.Ask.Text = asking ? $"Sign out of {login.Title}? {options.Tool} forgets this login, also for your terminals." : "";
        row.Ask.IsVisible = asking;
        // New buttons only when they differ: a redraw leaves the focus on them.
        var buttons = (row == open, asking, asking ? leaving : "", login.Refused, login.CanSignOut, login.Title);
        if (row.Buttons.Equals(buttons)) return;
        row.Buttons = buttons;
        var actions = row.Actions.Children;
        actions.Clear();
        if (asking)
        {
            var yes = Ui.Button(leaving == login.Id ? "Signing out…" : "Sign out", () => _ = SignOutAsync(row.Login)); yes.Name = "ForgeSignOutConfirm"; yes.Classes.Add("primary"); yes.IsEnabled = leaving.Length == 0;
            var no = Ui.Button("Cancel", () => { confirming = ""; Render(); }); no.Name = "ForgeSignOutCancel"; no.IsEnabled = leaving.Length == 0;
            actions.Add(yes); actions.Add(no);
        }
        else if (row != open)
        {
            if (login.Refused)
            {
                var again = Ui.Button("Sign in again", () => ShowForm(new(row.Login.Address, row.Id))); again.Name = "ForgeSignInAgain";
                AutomationProperties.SetName(again, "Sign in again: " + login.Title);
                actions.Add(again);
            }
            if (login.CanSignOut)
            {
                var leave = Ui.Button("Sign out…", () => { confirming = row.Id; said = ("", ""); Render(); }); leave.Name = "ForgeSignOut";
                AutomationProperties.SetName(leave, "Sign out: " + login.Title);
                actions.Add(leave);
            }
        }
        row.Actions.IsVisible = actions.Count > 0;
    }

    private async Task SignOutAsync(ForgeLogin login)
    {
        if (leaving.Length > 0) return;
        leaving = login.Id; said = ("", ""); Render();
        ForgeChangeResult result;
        try { result = await Task.Run(async () => await context.RequestAsync(ForgeSignInMethods.SignOut, new ForgeSignOutParams(login.Id)).AsTask()); }
        catch (Exception error) when (error is not OutOfMemoryException) { result = new(false, "tereditor's host did not answer. Try again."); }
        await LoadAsync();
        leaving = "";
        if (confirming == login.Id) confirming = "";
        said = (login.Id, result.Ok ? "Signed out of " + login.Title + "." : result.Problem ?? "The sign-out did not finish.");
        Render();
    }

    private sealed class LoginRow : StackPanel
    {
        public readonly string Id;
        public readonly TextBlock Title = Ui.Note("", Ui.TextBrush, 13);
        public readonly TextBlock Detail = Ui.Note("", Ui.Muted, 13);
        public readonly TextBlock Ask = Ui.Note("", Ui.TextBrush, 13);
        public readonly WrapPanel Actions = new() { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        public readonly Border Form = new() { IsVisible = false };
        public readonly TextBlock Said = Ui.Note("", Ui.Muted, 13);
        public ForgeLogin Login;
        public bool Gone;
        // What the buttons were made for.
        public (bool, bool, string, bool, bool, string) Buttons;

        public LoginRow(ForgeLogin login)
        {
            Login = login; Id = login.Id;
            Name = "ForgeLogin"; Tag = login.Id; Spacing = 4;
            Title.FontWeight = FontWeight.SemiBold;
            Detail.Name = "ForgeLoginDetail";
            Said.Name = "ForgeLoginRowNote"; Said.IsVisible = false;
            Children.AddRange([Title, Detail, Ask, Actions, Form, Said]);
        }
    }
}