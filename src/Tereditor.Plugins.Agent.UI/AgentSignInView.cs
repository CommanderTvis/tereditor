using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>A second kind of account a program can sign in with.</summary>
internal sealed record AgentSignInChoice(string Kind, string Label);

/// <summary>
/// The Sign in button of an agent's Account tab and what follows it: the progress, the page's link, the code the program shows or asks for,
/// Cancel, and why it failed. The plugin's host runs the program; this view asks how it goes while it is shown, so a view that comes back,
/// or a new one, takes up the sign-in that runs. The view opens no page without a click; the program itself may.
/// </summary>
internal sealed class AgentSignInView : StackPanel
{
    /// <summary>Opens a page in this computer's browser; a check replaces it, so no check opens one.</summary>
    internal static Action<string> OpenPage { get; set; } = url => _ = Task.Run(() =>
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    });

    internal static TimeSpan Ask { get; set; } = TimeSpan.FromMilliseconds(800);

    private readonly IPluginUIContext context;
    private readonly Action signedIn;
    private readonly StackPanel idle = new() { Spacing = 8 };
    private readonly StackPanel progress = new() { Name = "AgentSignInProgress", Spacing = 8, IsVisible = false };
    private readonly TextBlock problem = Ui.Note("", Ui.Danger, 13);
    private readonly TextBlock said = Ui.Note("", Ui.Warning, 13);
    private AgentSignIn state = new("", AgentSignIn.None);
    private (string State, string Page, string PageCode, bool AsksCode)? drawn;
    private bool following;
    private int generation;

    internal AgentSignInView(IPluginUIContext context, Action signedIn, AgentSignInChoice? other = null)
    {
        this.context = context;
        this.signedIn = signedIn;
        Name = "AgentSignIn";
        Spacing = 8;
        var start = Ui.Button("Sign in", () => Start(""));
        start.Name = "AgentSignInStart";
        start.Classes.Add("primary");
        start.HorizontalAlignment = HorizontalAlignment.Left;
        idle.Children.Add(start);
        if (other is not null)
        {
            var link = Ui.WebLink(other.Label, () => Start(other.Kind));
            link.Name = "AgentSignInOther";
            link.HorizontalAlignment = HorizontalAlignment.Left;
            idle.Children.Add(link);
        }
        problem.Name = "AgentSignInProblem";
        problem.IsVisible = false;
        said.Name = "AgentSignInSaid";
        Children.Add(idle);
        Children.Add(progress);
        Children.Add(problem);
        AttachedToVisualTree += (_, _) => Resume();
    }

    private bool Remote => context.RevealLabel() is null;

    private Task<AgentSignIn> RequestAsync(AgentSignInParams request) =>
        Task.Run(async () => await context.RequestAsync(AgentSignInContract.SignIn, request));

    private void Start(string kind)
    {
        Show(new("", AgentSignIn.Working));
        _ = FollowAsync(new(AgentSignInParams.Start) { Remote = Remote, Kind = kind }, ++generation);
    }

    // Takes up a sign-in that runs: this view's own after a tab switch, or one an earlier view started.
    private void Resume()
    {
        if (!following) _ = FollowAsync(new(AgentSignInParams.Read, state.Ended ? "" : state.Id), generation);
    }

    private async Task FollowAsync(AgentSignInParams first, int mine)
    {
        following = true;
        AgentSignIn next;
        try
        {
            next = await RequestAsync(first);
            while (mine == generation)
            {
                // A sign-in this view did not have yet and that is already over is old news.
                Show(next);
                if (next.Ended || next.State == AgentSignIn.None) break;
                await Task.Delay(Ask);
                // Away from the screen nothing asks; coming back does, and the host ends what nobody asks about.
                if (mine != generation || TopLevel.GetTopLevel(this) is null) break;
                next = await RequestAsync(new(AgentSignInParams.Read, next.Id));
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (mine == generation && first.Action == AgentSignInParams.Start) Show(new("", AgentSignIn.Failed, "tereditor's host did not answer. Try again."));
        }
        finally
        {
            if (mine == generation) following = false;
        }
        // A tab switch and back within the delay: the loop above stopped and the attach found it still running.
        if (mine == generation && !state.Ended && state.Id.Length > 0 && TopLevel.GetTopLevel(this) is not null && !following) Resume();
    }

    private void Cancel()
    {
        var id = state.Id;
        generation++;
        following = false;
        Show(new("", AgentSignIn.Canceled));
        _ = Task.Run(async () =>
        {
            // Canceled before the host answered the start: an empty id ends the one that runs.
            try { await context.RequestAsync(AgentSignInContract.SignIn, new AgentSignInParams(AgentSignInParams.Cancel, id)); }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        });
    }

    private void Show(AgentSignIn next)
    {
        var wasRunning = !state.Ended && state.State != AgentSignIn.None;
        state = next;
        var running = next.State is AgentSignIn.Working or AgentSignIn.Waiting;
        idle.IsVisible = !running;
        progress.IsVisible = running;
        problem.Text = next.State == AgentSignIn.Failed ? next.Message : "";
        problem.IsVisible = next.State == AgentSignIn.Failed;
        said.Text = next.State == AgentSignIn.Waiting ? next.Message : "";
        said.IsVisible = said.Text.Length > 0;
        // Drawn again only when what it shows changed, so a half typed code stays.
        var shape = (next.State, next.Page, next.PageCode, next.AsksCode);
        if (running && drawn != shape) Draw(next);
        drawn = running ? shape : null;
        if (next.State == AgentSignIn.Done && wasRunning) signedIn();
    }

    private void Draw(AgentSignIn now)
    {
        progress.Children.Clear();
        var stop = Ui.Button("Cancel", Cancel);
        stop.Name = "AgentSignInCancel";
        stop.HorizontalAlignment = HorizontalAlignment.Left;
        if (now.State != AgentSignIn.Waiting)
        {
            progress.Children.Add(Line("Starting the sign-in…"));
            progress.Children.Add(stop);
            return;
        }
        if (now.PageCode.Length > 0)
        {
            progress.Children.Add(Line("Open the page and enter this one-time code there."));
            var code = Ui.SelectableText(now.PageCode, Ui.TextBrush, 20);
            code.Name = "AgentSignInPageCode";
            code.FontFamily = Ui.CodeFont;
            var copyCode = Ui.Button("Copy code", () => context.CopyText(now.PageCode, "Copied the code"));
            copyCode.Name = "AgentSignInCopyCode";
            progress.Children.Add(Row(code, copyCode));
        }
        else progress.Children.Add(Line(Remote ? "Open the page and sign in there." : "Finish the sign-in in your browser. If it did not open, open the page."));
        var link = Ui.Note(now.Page, Ui.Muted, 12);
        link.Name = "AgentSignInLink";
        link.TextWrapping = TextWrapping.NoWrap;
        link.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(link, now.Page);
        progress.Children.Add(link);
        var open = Ui.Button("Open page", () => OpenPage(now.Page));
        open.Name = "AgentSignInOpen";
        var copy = Ui.Button("Copy link", () => context.CopyText(now.Page, "Copied the link"));
        copy.Name = "AgentSignInCopy";
        progress.Children.Add(Row(open, copy));
        if (now.AsksCode)
        {
            progress.Children.Add(Line("If the page shows a code, paste it here."));
            var box = new TextBox { Name = "AgentSignInCode", PlaceholderText = "Code" };
            AutomationProperties.SetName(box, "Code");
            void Send()
            {
                var typed = (box.Text ?? "").Trim();
                if (typed.Length == 0) return;
                box.Text = "";
                var request = new AgentSignInParams(AgentSignInParams.SendCode, now.Id) { Code = typed };
                _ = Task.Run(async () =>
                {
                    try { await context.RequestAsync(AgentSignInContract.SignIn, request); }
                    catch (Exception error) when (error is not OutOfMemoryException) { }
                });
            }
            box.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; Send(); } };
            var send = Ui.Button("Send code", Send);
            send.Name = "AgentSignInSend";
            send.HorizontalAlignment = HorizontalAlignment.Left;
            progress.Children.Add(box);
            progress.Children.Add(send);
        }
        progress.Children.Add(said);
        progress.Children.Add(stop);
    }

    private static TextBlock Line(string text) => Ui.Note(text, Ui.TextBrush, 13);

    private static WrapPanel Row(params IEnumerable<Control> controls)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        row.Children.AddRange(controls);
        return row;
    }
}