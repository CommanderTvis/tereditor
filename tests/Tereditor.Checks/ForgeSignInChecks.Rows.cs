using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;

using Tereditor.Plugins.Forge.UI;
using Tereditor.Plugins.Gitea;
using Tereditor.Plugins.Gitea.Host;
using Tereditor.Plugins.Gitea.UI;
using Tereditor.Plugins.GitHub;
using Tereditor.Plugins.GitHub.Host;
using Tereditor.Plugins.GitHub.UI;

namespace Tereditor.Checks;

/// <summary>Signing in again happens inside the login's own row, and a redraw of the rows leaves the open form alone.</summary>
internal static partial class ForgeSignInChecks
{
    private static Control[] Rows(Control page) => [.. page.GetLogicalDescendants().OfType<Control>().Where(c => c.Name == "ForgeLogin")];
    private static Control Row(Control page, string id) => Rows(page).SingleOrDefault(row => (string?)row.Tag == id) ?? throw new InvalidOperationException("No row " + id + " in: " + string.Join(" | ", ForgeChecks.Words(page)));
    private static bool HasRow(Control page, string id) => Rows(page).Any(row => (string?)row.Tag == id);
    private static Control[] Forms(Control page) => [.. page.GetLogicalDescendants().OfType<Control>().Where(c => c is ForgeSignInForm)];

    /// <summary>The page's one sign-in form stands inside the login's row, above the row after it.</summary>
    private static Control FormIn(Window window, Control page, string id)
    {
        ForgeChecks.Frame(window);
        var forms = Forms(page);
        Require(forms.Length == 1, "One sign-in form at a time, found " + forms.Length);
        var row = Row(page, id);
        Require(forms[0].GetLogicalAncestors().Contains(row), "The form stands inside the row of " + id);
        var rows = Rows(page);
        var after = Array.IndexOf(rows, row) + 1;
        if (after < rows.Length)
            Require(forms[0].TranslatePoint(new Point(0, forms[0].Bounds.Height), window)!.Value.Y <= rows[after].TranslatePoint(default, window)!.Value.Y, "The form of " + id + " stands above the next row");
        return forms[0];
    }

    // What two polls do: read the logins and redraw. The host shares a reading that already runs, which may have started before the change the
    // check just made, so only the second one is sure to see it. A broadcast may supersede either, so the rows are then waited for.
    private static void Reload(Window window, Control page, Func<bool> followed, string what)
    {
        for (var poll = 0; poll < 2; poll++)
        {
            var load = ((ForgeAccounts)ForgeChecks.Named(page, "ForgeAccounts")!).LoadAsync();
            ForgeChecks.Pump(() => load.IsCompleted, "a reading of the logins");
        }
        ForgeChecks.Pump(followed, what);
        ForgeChecks.Frame(window);
    }

    private static void GiteaRows()
    {
        using var tools = new FakeSignInTools();
        using var server = new FakeGiteaServer();
        server.Tokens[Bearer] = (200, "{\"login\":\"alice\"}"); tools.TokenUser("alice");
        tools.TeaLogin("a-first", server.Root, "alice", refused: true);
        tools.TeaLogin("b-second", server.Root, "bob", refused: true);
        tools.TeaLogin("c-third", server.Root, "carol", isDefault: true);
        var (rig, page, window) = Settings(new GiteaHost(), new GiteaUI(), GiteaContract.Id, [("origin", server.Root + "/alice/demo.git")]);
        ForgeChecks.Pump(() => Rows(page).Length == 3 && Shown(Row(page, "a-first"), "ForgeSignInAgain"), "three rows");
        Require((string?)Rows(page)[0].Tag == "a-first", "The refused login is the first row");

        // Sign in again: in the row, under its name and problem, in place of its buttons, with no title and no address.
        Click(window, Row(page, "a-first"), "ForgeSignInAgain");
        var form = FormIn(window, page, "a-first");
        Require(!Shown(form, "ForgeSignInAddress") && !Says(form, "Server address") && !Says(form, "Sign in again"), "In its row the form needs no title and no address: " + string.Join(" | ", ForgeChecks.Words(form)));
        Require(!Shown(Row(page, "a-first"), "ForgeSignInAgain") && !Shown(Row(page, "a-first"), "ForgeSignOut") && Shown(Row(page, "b-second"), "ForgeSignInAgain") && Shown(page, "ForgeAddLogin"), "The form takes the place of its own row's buttons only");
        Require(Button(form, "ForgeSignInBrowser").IsFocused, "The keyboard goes on in the form");
        Save(window, "gitea-row-form");
        Click(window, form, "ForgeSignInClose");
        Require(Button(Row(page, "a-first"), "ForgeSignInAgain").IsFocused, "Cancel gives the keyboard back to the button");
        Require(Forms(page).Length == 0 && Shown(Row(page, "a-first"), "ForgeSignInAgain") && Shown(Row(page, "a-first"), "ForgeSignOut"), "Cancel brings the buttons back");

        // A redraw with other logins keeps the form, the half typed token and the focus.
        Click(window, Row(page, "a-first"), "ForgeSignInAgain");
        form = FormIn(window, page, "a-first");
        Click(window, form, "ForgeSignInUseToken");
        var field = (TextBox)ForgeChecks.Named(form, "ForgeSignInToken")!;
        field.Focus(); field.Text = "half typed";
        tools.TeaLogin("0-earlier", server.Root, "dora");
        Reload(window, page, () => HasRow(page, "0-earlier"), "a new row above the form");
        Require(ReferenceEquals(FormIn(window, page, "a-first"), form) && field.Text == "half typed" && field.IsFocused, "A redraw keeps the form, its text and the focus");

        // The same for a running sign-in, also when the login itself goes away meanwhile.
        Click(window, form, "ForgeSignInBrowser");
        ForgeChecks.Pump(() => Shown(form, "ForgeSignInOpen") && tools.Waits("tea"), "the wait for the browser in the row");
        File.Delete(Path.Combine(tools.Root, "tea", "logins", "0-earlier"));
        tools.TeaLogin("d-later", server.Root, "dan");
        Reload(window, page, () => !HasRow(page, "0-earlier") && HasRow(page, "d-later"), "the rows to follow");
        Require(ReferenceEquals(FormIn(window, page, "a-first"), form) && tools.Waits("tea") && Shown(form, "ForgeSignInCancel"), "A redraw does not cancel a running sign-in");
        Save(window, "gitea-row-waiting");
        File.Delete(Path.Combine(tools.Root, "tea", "logins", "a-first"));
        Reload(window, page, () => Says(Row(page, "a-first"), "no longer in the list"), "the gone login to be said");
        Require(ReferenceEquals(FormIn(window, page, "a-first"), form) && tools.Waits("tea"), "A login that goes keeps its row while the form is open");
        Click(window, form, "ForgeSignInCancel");
        ForgeChecks.Pump(() => !tools.Waits("tea"), "tea to stop");
        Click(window, form, "ForgeSignInClose");
        Require(!HasRow(page, "a-first") && Forms(page).Length == 0, "Its row goes with the form");
        tools.TeaLogin("a-first", server.Root, "alice");
        Reload(window, page, () => HasRow(page, "a-first"), "the login to be back");

        // Another row takes the form over, and its sign-in ends.
        Click(window, Row(page, "a-first"), "ForgeSignInAgain");
        Click(window, Forms(page)[0], "ForgeSignInBrowser");
        ForgeChecks.Pump(() => tools.Waits("tea"), "tea to wait");
        Click(window, Row(page, "b-second"), "ForgeSignInAgain");
        form = FormIn(window, page, "b-second");
        Require(Shown(Row(page, "a-first"), "ForgeSignInAgain"), "The first row has its buttons again");
        ForgeChecks.Pump(() => !tools.Waits("tea"), "the first sign-in to end");

        // Sign out on another row asks there and leaves the form; a failed one says so at that row.
        Click(window, Row(page, "c-third"), "ForgeSignOut");
        Require(Shown(Row(page, "c-third"), "ForgeSignOutConfirm") && ReferenceEquals(FormIn(window, page, "b-second"), form), "Sign out asks in its row and the form stays");
        var locked = Path.Combine(tools.Root, "tea", "locked");
        File.WriteAllText(locked, "");
        Click(window, Row(page, "c-third"), "ForgeSignOutConfirm");
        ForgeChecks.Pump(() => Shown(Row(page, "c-third"), "ForgeSignOut"), "the failed sign-out");
        Require(Shown(Row(page, "c-third"), "ForgeLoginRowNote") && !Shown(page, "ForgeLoginNote") && ReferenceEquals(FormIn(window, page, "b-second"), form), "The result of a sign-out stands at its row");
        File.Delete(locked);
        Click(window, Row(page, "c-third"), "ForgeSignOut");
        Require(!Shown(Row(page, "c-third"), "ForgeLoginRowNote"), "A new question drops the old result");
        Click(window, Row(page, "c-third"), "ForgeSignOutConfirm");
        ForgeChecks.Pump(() => !HasRow(page, "c-third") && Says(page, "Signed out of carol"), "the row to go and the result to stay");
        Require(Shown(page, "ForgeLoginNote"), "Without a row the result stands below the list");

        // A form for no login takes over too, at its usual place.
        Click(window, page, "ForgeAddLogin");
        Require(Forms(page) is [var added] && !Rows(page).Any(row => added.GetLogicalAncestors().Contains(row)) && Shown(added, "ForgeSignInAddress") && Says(added, "Add a server")
            && Shown(Row(page, "a-first"), "ForgeSignInAgain") && Shown(Row(page, "b-second"), "ForgeSignInAgain"), "Add a server stands by its button, alone");
        Click(window, page, "ForgeSignInClose");

        // The result of a sign-in stands at its row.
        Click(window, Row(page, "a-first"), "ForgeSignInAgain");
        form = FormIn(window, page, "a-first");
        Click(window, form, "ForgeSignInUseToken");
        ((TextBox)ForgeChecks.Named(form, "ForgeSignInToken")!).Text = Secret;
        Click(window, form, "ForgeSignInSendToken");
        ForgeChecks.Pump(() => Forms(page).Length == 0 && HasRow(page, "a-first") && Says(Row(page, "a-first"), "You are signed in.") && !Shown(Row(page, "a-first"), "ForgeSignInAgain"), "the result at the row");
        Require(!Shown(page, "ForgeLoginNote"), "Nothing is said below the list");
        Save(window, "gitea-row-done");
        NoCommand(page, "The Gitea rows");
        window.Close();

        // Asked from another place before the logins are read: the form lands in the row.
        ForgeAccounts.Open(rig.Context, GiteaUI.Definition, new(server.Root, "b-second"));
        var other = Page(rig, out var otherWindow);
        ForgeChecks.Pump(() => Forms(other).Length == 1, "the asked form");
        FormIn(otherWindow, other, "b-second");
        // And on a page that is open, also for a login it has not read yet.
        tools.TeaLogin("e-new", server.Root, "eve", refused: true);
        ForgeAccounts.Open(rig.Context, GiteaUI.Definition, new(server.Root, "e-new"));
        ForgeChecks.Pump(() => HasRow(other, "e-new") && Forms(other) is [var f] && f.GetLogicalAncestors().Contains(Row(other, "e-new")), "the form in the new login's row");
        // An address that is not encrypted still needs the user's word, in the row.
        tools.TeaLogin("f-plain", "http://git.example.com", "fay", refused: true);
        ForgeAccounts.Open(rig.Context, GiteaUI.Definition, new("http://git.example.com", "f-plain"));
        ForgeChecks.Pump(() => HasRow(other, "f-plain") && Forms(other) is [var f] && f.GetLogicalAncestors().Contains(Row(other, "f-plain")) && Shown(f, "ForgeSignInAllowHttp"), "the warning in the row");
        Save(otherWindow, "gitea-row-unencrypted");
        Click(otherWindow, Forms(other)[0], "ForgeSignInBrowser");
        Require(Says(Forms(other)[0], "tick the box"), "Nothing starts without the tick");
        // No such login: the usual place, with the title and the address.
        ForgeAccounts.Open(rig.Context, GiteaUI.Definition, new(server.Root, "nobody"));
        ForgeChecks.Pump(() => Forms(other) is [var f] && !Rows(other).Any(row => f.GetLogicalAncestors().Contains(row)) && Shown(f, "ForgeSignInAddress") && Says(f, "Sign in again"), "the form at the usual place");
        otherWindow.Close();
        Clean(rig, tools);
        Task.Run(async () => await rig.DisposeAsync()).GetAwaiter().GetResult();
    }

    private static void GitHubRows()
    {
        using var tools = new FakeSignInTools();
        tools.GhAccount("ann");
        tools.GhAccount("carol", active: false, refused: true);
        var (rig, page, window) = Settings(new GitHubHost(), new GitHubUI(), GitHubContract.Id, [("origin", "https://github.com/o/r.git")]);
        ForgeChecks.Pump(() => Rows(page).Length == 2 && Shown(Row(page, "carol"), "ForgeSignInAgain"), "two accounts");
        Click(window, Row(page, "carol"), "ForgeSignInAgain");
        var form = FormIn(window, page, "carol");
        ForgeChecks.Pump(() => ForgeChecks.Named(form, "ForgeSignInCode") is SelectableTextBlock { Text: "AB12-CD34" }, "the one-time code in the row");
        Require(!Says(form, "Sign in to GitHub"), "In its row the form needs no title");
        tools.GhAccount("bea", active: false);
        Reload(window, page, () => HasRow(page, "bea"), "a third account");
        Require(ReferenceEquals(FormIn(window, page, "carol"), form) && tools.Waits("gh"), "A redraw keeps the code and gh");
        Save(window, "github-row-code");
        tools.Approve("gh", "carol");
        ForgeChecks.Pump(() => Forms(page).Length == 0 && Says(Row(page, "carol"), "You are signed in.") && !Shown(Row(page, "carol"), "ForgeSignInAgain"), "the result at the row");
        NoCommand(page, "The GitHub rows");
        window.Close();
        Clean(rig, tools);
        Task.Run(async () => await rig.DisposeAsync()).GetAwaiter().GetResult();
    }
}