using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The comment box at the end of a conversation, in the forge's layout: the signed-in account's picture by "Add a comment", Write and
/// Preview tabs, Comment, and Close or Reopen. Nothing is
/// sent except by a click (or Ctrl/Cmd+Enter) on a button here. The draft lives in <see cref="ForgeDrafts"/>, so a refresh that
/// rebuilds the view keeps what was typed.
/// </summary>
internal sealed class ForgeComposer : Border
{
    /// <summary>The space between the card's edge and everything in it, on every side.</summary>
    internal const double Inset = 12;

    private readonly string key;
    private readonly Func<string, string, Task<ForgePostResult>> post;
    private readonly Action<ForgeEvent?, string?> posted;
    private readonly ForgeMarkdownEditor editor;
    private TextBox box => editor.Box;
    private readonly Button comment;
    private readonly Button? state;
    private readonly TextBlock status = Ui.Text("", Ui.Muted, 12);
    private readonly StackPanel heading = new() { Name = "ForgeViewer", Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private ForgePerson? viewer;
    private bool posting;
    private readonly ForgeFixButton? fix;
    private string current = "open";

    public ForgeComposer(string key, bool canChangeState, Func<string, string, Task<ForgePostResult>> post, Action<ForgeEvent?, string?> posted, ForgeLinker? linker)
    {
        this.key = key; this.post = post; this.posted = posted;
        editor = new("ForgeCommentBox", "Leave a comment", 110, linker);
        Name = "ForgeComposer";
        status.TextWrapping = TextWrapping.Wrap; status.TextTrimming = TextTrimming.None;
        comment = Ui.Button("Comment", () => _ = SubmitAsync("comment")); comment.Name = "ForgeComment";
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (canChangeState) { state = Ui.Button("Close", () => _ = SubmitAsync(current == "open" ? "close" : "reopen")); state.Name = "ForgeState"; buttons.Children.Add(state); }
        buttons.Children.Add(comment);
        var body = new StackPanel { Name = "ForgeComposerBody", Spacing = 8 };
        body.Children.Add(heading); body.Children.Add(editor); body.Children.Add(status); body.Children.Add(buttons);
        Child = body;
        Padding = new Thickness(Inset); Margin = new Thickness(0, 8, 0, 0);
        BorderBrush = Ui.BorderBrush; BorderThickness = new Thickness(1); CornerRadius = new CornerRadius(6); ClipToBounds = true;
        box.Text = ForgeDrafts.Get(key);
        box.TextChanged += (_, _) => { ForgeDrafts.Set(key, box.Text ?? ""); Update(); };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))) { e.Handled = true; _ = SubmitAsync("comment"); }
        };
        Update();
    }

    /// <summary>Takes the composer out of its previous parent so a rebuilt view can hold it.</summary>
    public void Detach() => (Parent as Panel)?.Children.Remove(this);

    public void SetState(string value)
    {
        current = value;
        Update();
    }

    /// <summary>Shows who will comment; without a signed-in account the box has no heading at all.</summary>
    public void SetViewer(ForgePerson? person, Func<string, Task<byte[]?>>? avatars)
    {
        if (person == viewer) return;
        viewer = person;
        heading.Children.Clear();
        heading.IsVisible = person is not null;
        if (person is null) return;
        heading.Children.Add(ForgeAvatars.Avatar(person, avatars, 24));
        var title = Ui.Text("Add a comment", Ui.TextBrush, 14);
        title.FontWeight = FontWeight.SemiBold;
        heading.Children.Add(title);
    }

    /// <summary>The button under a failed post that a sign-in helps with; the text stays in the box.</summary>
    public ForgeFixButton? Fix
    {
        get => fix;
        init
        {
            fix = value;
            if (value is not null) ((StackPanel)Child!).Children.Insert(((StackPanel)Child!).Children.IndexOf(status) + 1, value);
        }
    }

    private void Update()
    {
        var has = (box.Text ?? "").Trim().Length > 0;
        comment.IsEnabled = has && !posting;
        if (state is not null)
        {
            state.IsEnabled = !posting;
            state.Content = Ui.Text(current == "open" ? (has ? "Close with comment" : "Close") : (has ? "Reopen with comment" : "Reopen"));
        }
    }

    private async Task SubmitAsync(string action)
    {
        var text = box.Text ?? "";
        if (posting || action == "comment" && text.Trim().Length == 0) return;
        posting = true; Update();
        status.Foreground = Ui.Muted; status.Text = "Posting…";
        ForgePostResult result;
        try { result = await post(action, text); }
        catch (Exception error) when (error is not OperationCanceledException) { result = new(false, error.Message); }
        posting = false;
        if (result.Event is not null) { box.Text = ""; ForgeDrafts.Set(key, ""); }
        if (result.Ok) status.Text = "";
        else { status.Foreground = Ui.Danger; status.Text = result.Problem ?? "The comment could not be posted."; }
        if (fix is not null) fix.Problem = status.Text;
        Update();
        if (result.Event is not null || result.State is not null) posted(result.Event, result.State);
    }
}