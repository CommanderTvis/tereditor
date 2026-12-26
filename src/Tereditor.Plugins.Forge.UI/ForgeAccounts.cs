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
/// confirmation, and the button that opens the sign-in form (<see cref="ForgeSignInForm"/>). It reads the logins when shown, after every change
/// and every half minute while visible. Another place opens the page with a form filled in through <see cref="Open"/>.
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
    private readonly TextBlock note = Ui.Note("", Ui.Muted, 13);
    private readonly Button add;
    private readonly Border form = new() { IsVisible = false };
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(30) };
    private CancellationTokenSource? lifetime;
    private IDisposable? changes;
    private ForgeLogins? shown;
    private string confirming = "", leaving = "";
    private int generation;

    public ForgeAccounts(IPluginUIContext context, ForgeDefinition forge)
    {
        this.context = context; this.forge = forge;
        options = forge.SignIn ?? throw new ArgumentException("This forge has no sign-in.", nameof(forge));
        Name = "ForgeAccounts";
        Spacing = 12;
        add = Ui.Button(options.AddFirst, () => Show(new()));
        add.Name = "ForgeAddLogin"; add.HorizontalAlignment = HorizontalAlignment.Left; add.IsVisible = false;
        note.Name = "ForgeLoginNote"; note.IsVisible = false;
        rows.Children.Add(Ui.Note("Checking…", Ui.Muted, 13));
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
            Close();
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

    private void Show(ForgeSignInRequest request)
    {
        note.IsVisible = false;
        var made = new ForgeSignInForm(context, forge, request, finished =>
        {
            Close();
            Say(finished.Length > 0 ? finished : request.Scope.Length > 0 ? "The permission is allowed." : "You are signed in.");
            _ = LoadAsync();
        }, Close);
        form.Child = made;
        form.IsVisible = true;
        add.IsVisible = false;
        // With nothing to fill in, the click that opened the form is the click that starts it.
        if (!options.ServerChoice) made.Start(request.Scope.Length > 0 ? ForgeSignInWays.Access : ForgeSignInWays.Browser);
        Dispatcher.UIThread.Post(() => form.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void Close() { form.Child = null; form.IsVisible = false; add.IsVisible = shown is { ToolMissing: false }; }

    private void Say(string text) { note.Text = text; note.IsVisible = text.Length > 0; }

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
        if (shown is { } old && old.Problem == answer.Problem && old.ToolMissing == answer.ToolMissing && old.Logins.SequenceEqual(answer.Logins)) return;
        shown = answer;
        Render();
    }

    private void Render()
    {
        if (shown is not { } answer) return;
        rows.Children.Clear();
        if (answer.Problem is { } problem) rows.Children.Add(Ui.Note(problem, Ui.TextBrush, 13));
        else if (answer.Logins.Count == 0) rows.Children.Add(Ui.Note("You are not signed in.", Ui.TextBrush, 13));
        if (answer.ToolMissing) rows.Children.Add(Install(options));
        foreach (var login in answer.Logins) rows.Children.Add(Row(login));
        add.Content = Ui.Text(answer.Logins.Count == 0 ? options.AddFirst : options.AddMore, Ui.TextBrush);
        AutomationProperties.SetName(add, answer.Logins.Count == 0 ? options.AddFirst : options.AddMore);
        add.IsVisible = !answer.ToolMissing && form.Child is null;
    }

    /// <summary>The button for a missing tool: its install page in the browser. Nothing is downloaded.</summary>
    public static Button Install(ForgeSignInOptions options)
    {
        var install = Ui.WebLink("Install " + options.Tool, () => ForgeSignInForm.OpenPage(options.InstallPage));
        install.Name = "ForgeInstallTool";
        ToolTip.SetTip(install, options.InstallPage);
        return install;
    }

    private Control Row(ForgeLogin login)
    {
        var row = new StackPanel { Name = "ForgeLogin", Tag = login.Id, Spacing = 4 };
        var title = Ui.Note(login.Title, Ui.TextBrush, 13);
        title.FontWeight = FontWeight.SemiBold;
        row.Children.Add(title);
        var detail = Ui.Note(login.Detail, login.Refused ? Ui.Danger : Ui.Muted, 13);
        detail.Name = "ForgeLoginDetail";
        row.Children.Add(detail);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        if (confirming == login.Id)
        {
            row.Children.Add(Ui.Note($"Sign out of {login.Title}? {options.Tool} forgets this login, also for your terminals.", Ui.TextBrush, 13));
            var yes = Ui.Button(leaving == login.Id ? "Signing out…" : "Sign out", () => _ = SignOutAsync(login)); yes.Name = "ForgeSignOutConfirm"; yes.Classes.Add("primary"); yes.IsEnabled = leaving.Length == 0;
            var no = Ui.Button("Cancel", () => { confirming = ""; Render(); }); no.Name = "ForgeSignOutCancel"; no.IsEnabled = leaving.Length == 0;
            actions.Children.Add(yes); actions.Children.Add(no);
        }
        else
        {
            if (login.Refused)
            {
                var again = Ui.Button("Sign in again", () => Show(new(login.Address, login.Id))); again.Name = "ForgeSignInAgain";
                AutomationProperties.SetName(again, "Sign in again: " + login.Title);
                actions.Children.Add(again);
            }
            if (login.CanSignOut)
            {
                var leave = Ui.Button("Sign out…", () => { confirming = login.Id; Say(""); Render(); }); leave.Name = "ForgeSignOut";
                AutomationProperties.SetName(leave, "Sign out: " + login.Title);
                actions.Children.Add(leave);
            }
        }
        if (actions.Children.Count > 0) row.Children.Add(actions);
        return row;
    }

    private async Task SignOutAsync(ForgeLogin login)
    {
        if (leaving.Length > 0) return;
        leaving = login.Id; note.IsVisible = false; Render();
        ForgeChangeResult result;
        try { result = await Task.Run(async () => await context.RequestAsync(ForgeSignInMethods.SignOut, new ForgeSignOutParams(login.Id)).AsTask()); }
        catch (Exception error) when (error is not OutOfMemoryException) { result = new(false, "tereditor's host did not answer. Try again."); }
        leaving = ""; confirming = "";
        Render();
        Say(result.Ok ? "Signed out of " + login.Title + "." : result.Problem ?? "The sign-out did not finish.");
        await LoadAsync();
    }
}