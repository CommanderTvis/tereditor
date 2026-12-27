using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.GitHub.UI;

/// <summary>Problem is pushAuth, missing or unauthenticated; the compare link is offered when the host built one.</summary>
internal sealed record GitHubSetup(string Problem, string CompareUrl = "");

internal enum GitHubSetupChoice { Closed, Retry, Compare }

internal static class GitHubDialogs
{
    /// <summary>
    /// Merge PR (ThinkRail #776): offers only the methods the repository allows, starting from the remembered one, and
    /// whether to delete the remote branch afterwards. Returns null when cancelled.
    /// </summary>
    private static Button Primary(Button button)
    {
        button.Classes.Add("primary");
        return button;
    }

    public static async Task<(string Method, bool DeleteBranch)?> MergeAsync(Window owner, int number, IReadOnlyList<string> methods, string method, bool deleteBranch)
    {
        var window = DialogWindow.Create($"Merge PR #{number}", 460);
        window.Tag = "PrMergeDialog";
        var fields = window.FindControl<StackPanel>("DialogFields")!;
        var chosen = methods.Contains(method) ? method : methods[0];
        foreach (var option in methods)
        {
            var radio = new RadioButton
            {
                Name = "PrMergeMethod_" + option,
                GroupName = "merge-method",
                Content = option switch { "squash" => "Squash and merge", "rebase" => "Rebase and merge", _ => "Create a merge commit" },
                IsChecked = option == chosen
            };
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) chosen = option; };
            fields.Children.Add(radio);
        }
        var delete = new CheckBox { Name = "PrMergeDeleteBranch", Content = "Delete the remote branch after merging", IsChecked = deleteBranch };
        fields.Children.Add(delete);
        (string, bool)? answer = null;
        var buttons = window.FindControl<StackPanel>("DialogActions")!;
        buttons.Children.Add(Ui.Button("Cancel", () => window.Close()));
        var confirm = Primary(Ui.Button("Merge", () => { answer = (chosen, delete.IsChecked == true); window.Close(); }));
        confirm.Name = "PrMergeConfirm"; confirm.IsDefault = true;
        buttons.Children.Add(confirm);
        await window.ShowDialog(owner);
        return answer;
    }

    /// <summary>
    /// Edits the title and description before anything is pushed. <paramref name="submit"/> answers whether the dialog
    /// may close; a failure keeps it open with the edits. Returns false when the user cancelled.
    /// </summary>
    public static async Task<bool> ComposeAsync(Window owner, RepoPrDraft draft, bool titleEdited, bool asDraft, bool updating, Func<RepoPrRequest, Task<bool>> submit)
    {
        var action = updating ? "Push updates" : asDraft ? "Open draft PR" : "Open PR";
        var window = DialogWindow.Create(action, 640);
        window.Tag = "PrComposeDialog";
        var explanation = window.FindControl<TextBlock>("DialogExplanation")!;
        explanation.Text = updating
            ? "Review the refreshed description before you push. It replaces the open PR's description."
            : "Review the title and description before the PR is created.";
        explanation.IsVisible = true;
        var fields = window.FindControl<StackPanel>("DialogFields")!;
        var title = new TextBox { Name = "PrComposeTitle", Text = draft.Title };
        var body = new TextBox
        {
            Name = "PrComposeBody",
            Text = draft.Body,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 240,
            FontFamily = Ui.CodeFont,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        AutomationProperties.SetName(title, "Title");
        AutomationProperties.SetName(body, "Description");
        fields.Children.Add(Ui.Text("Title", size: 12)); fields.Children.Add(title);
        fields.Children.Add(Ui.Text("Description", size: 12)); fields.Children.Add(body);
        var busy = false;
        Button accept = null!;
        void Sync()
        {
            accept.IsEnabled = !busy && !string.IsNullOrWhiteSpace(title.Text);
            ((TextBlock)accept.Content!).Text = busy ? "Pushing…" : action;
        }
#pragma warning disable TDT001 // The dialog submit button; nothing awaits it, so a failure reaches the UI error guard.
        accept = Primary(Ui.Button(action, async () =>
#pragma warning restore TDT001
        {
            busy = true; Sync();
            bool close;
            try
            {
                close = await submit(new(title.Text ?? "", titleEdited || (title.Text ?? "").Trim() != draft.Title.Trim(), body.Text ?? "", asDraft));
            }
            finally { busy = false; Sync(); }
            if (close) window.Close(true);
        }));
        accept.Name = "PrComposeSubmit";
        title.TextChanged += (_, _) => Sync();
        var actions = window.FindControl<StackPanel>("DialogActions")!;
        actions.Children.Add(Ui.Button("Cancel", () => window.Close(false)));
        actions.Children.Add(accept);
        // A push in flight cannot be abandoned by closing the dialog under it.
        window.Closing += (_, e) => e.Cancel = busy;
        window.Opened += (_, _) => { Sync(); title.Focus(); };
        return await window.ShowDialog<bool>(owner);
    }

    /// <summary>
    /// Explains a fixable setup gap and offers what fixes it: signing in to GitHub in the dialog, the install page of gh, or, for a push Git
    /// could not sign in to, the SSH command and a button that lets Git use the GitHub login. <paramref name="platform"/> is the host's (darwin,
    /// linux, win32) or null when unknown, which gets the generic command rather than one platform's.
    /// </summary>
    public static async Task<GitHubSetupChoice> SetupAsync(Window owner, GitHubSetup setup, string? platform, IPluginUIContext context)
    {
        var pushAuth = setup.Problem == "pushAuth";
        var missing = setup.Problem == "missing";
        var window = DialogWindow.Create(pushAuth ? "Git push couldn't authenticate" : missing ? "GitHub CLI isn't installed" : "You aren't signed in to GitHub", 520);
        window.Tag = "PrSetupDialog";
        var explanation = window.FindControl<TextBlock>("DialogExplanation")!;
        explanation.Text = pushAuth
            ? "tereditor pushes without a terminal, so SSH passphrase and credential prompts can't appear. Make your git auth non-interactive, then try again."
            : missing
                ? "The branch was pushed, but creating the PR needs the GitHub command-line tool gh, and it is not installed on the computer that runs tereditor's host. Install it, then try again."
                : "The branch was pushed. Sign in to GitHub to create the PR.";
        explanation.IsVisible = true;
        var fields = window.FindControl<StackPanel>("DialogFields")!;
        void Hint(string text)
        {
            var hint = Ui.Text(text);
            hint.TextWrapping = TextWrapping.Wrap;
            fields.Children.Add(hint);
        }
        void Command(string command)
        {
            var code = Ui.Text(command, Ui.TextBrush, 12);
            code.FontFamily = Ui.CodeFont;
            var copy = Ui.IconButton("file", "Copy command", () => _ = window.Clipboard?.SetTextAsync(command));
            copy.Name = "PrSetupCopy"; copy.Tag = command; copy.Width = 24; copy.Height = 24; copy.Padding = new Thickness(4);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Ui.Place(row, code); Ui.Place(row, copy, 0, 1);
            fields.Children.Add(new Border
            {
                Child = row,
                Padding = new Thickness(12, 4, 4, 4),
                BorderBrush = Ui.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4)
            });
        }
        if (pushAuth)
        {
            Hint(platform switch
            {
                "darwin" => "SSH remote: load your key into the agent once. Keychain remembers the passphrase.",
                "win32" => "SSH remote: load your key into the ssh-agent once (needs the OpenSSH Agent service).",
                _ => "SSH remote: load your key into the ssh-agent once."
            });
            Command(platform switch
            {
                "darwin" => "ssh-add --apple-use-keychain ~/.ssh/id_ed25519",
                "win32" => "ssh-add $env:USERPROFILE\\.ssh\\id_ed25519",
                _ => "ssh-add ~/.ssh/id_ed25519"
            });
            fields.Children.Add(HttpsPush(context));
        }
        else
        {
            if (missing) fields.Children.Add(ForgeAccounts.Install(GitHubUI.Definition.SignIn!));
            else fields.Children.Add(new ForgeSignInForm(context, GitHubUI.Definition, new(), _ => window.Close(GitHubSetupChoice.Retry), null));
            if (setup.CompareUrl.Length > 0)
            {
                Hint("You can also create this PR on GitHub's compare page now. Your description is filled in there.");
                // Below its sentence, not beside "Try again": both do not fit side by side in a narrow window.
                var compare = Ui.Button("Open compare page", () => window.Close(GitHubSetupChoice.Compare));
                compare.Name = "PrSetupCompare"; compare.HorizontalAlignment = HorizontalAlignment.Left;
                fields.Children.Add(compare);
            }
        }
        var actions = window.FindControl<StackPanel>("DialogActions")!;
        var retry = Ui.Button("Try again", () => window.Close(GitHubSetupChoice.Retry));
        // While the form shows, signing in is the step to take.
        if (pushAuth || missing) Primary(retry);
        retry.Name = "PrSetupRetry";
        actions.Children.Add(retry);
        window.Opened += (_, _) => retry.Focus();
        return await window.ShowDialog<GitHubSetupChoice>(owner);
    }

    /// <summary>The https half of the push guidance: a button that lets Git use the GitHub login. It says what it changes, and offers the sign-in when that is what is missing.</summary>
    private static StackPanel HttpsPush(IPluginUIContext context)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Ui.Note("HTTPS remote: let Git use your GitHub login. This changes your Git settings: Git then asks gh for the login of github.com."));
        var answer = Ui.Note("", Ui.TextBrush, 13); answer.Name = "PrSetupGitAnswer"; answer.IsVisible = false;
        var place = new ContentControl();
        Button? use = null;
        async Task UseAsync()
        {
            use!.IsEnabled = false;
            ForgeChangeResult result;
            try { result = await Task.Run(async () => await context.RequestAsync(GitHubContract.UseForGit, new GitHubUseForGit()).AsTask()); }
            catch (Exception error) when (error is not OutOfMemoryException) { result = new(false, "tereditor's host did not answer. Try again."); }
            use.IsEnabled = true;
            answer.Text = result.Ok ? "Git now uses your GitHub login. Try the push again." : result.Problem; answer.IsVisible = true;
            place.Content = result.Ok ? null : new ForgeSignInForm(context, GitHubUI.Definition, new(), note => { place.Content = null; _ = UseAsync(); }, () => place.Content = null);
        }
        use = Ui.Button("Use my GitHub login for Git", () => _ = UseAsync()); use.Name = "PrSetupUseLogin"; use.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(use); panel.Children.Add(answer); panel.Children.Add(place);
        return panel;
    }
}