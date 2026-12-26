using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The new issue form of the Issues tab, in the forge's layout: a title, a description with Write and Preview, Cancel and Create. Nothing is
/// sent except by a click on Create, which needs a title. The draft (title, description and that the form is open) lives in
/// <see cref="ForgeDrafts"/> by workspace, so switching tabs, a refresh and a failed send keep it; it is cleared only when the forge has made
/// the issue. One send at a time per workspace, however often Create is clicked. Cancel leaves the form, or, while a send runs, cancels it.
/// </summary>
internal sealed class ForgeNewIssue : Border
{
    /// <summary>What a click on Create sends: the text and the choices (empty when the account cannot set them).</summary>
    internal sealed record Draft(string Title, string Body, IReadOnlyList<string> Labels, IReadOnlyList<string> Assignees);

    internal const double Inset = 16;

    /// <summary>A send that has not answered yet: what it will say and how to stop it. One per workspace, shared by every form of that workspace.</summary>
    private sealed record Send(Task<Outcome> Done, CancellationTokenSource Stop);

    private readonly record struct Outcome(ForgeCreateIssueResult Result, bool Canceled);

    private static readonly Dictionary<string, Send> InFlight = [];

    private readonly string workspace;
    private readonly Func<Draft, CancellationToken, Task<ForgeCreateIssueResult>> create;
    private readonly Func<CancellationToken, Task<ForgeAssignees>>? loadPeople;
    private readonly HashSet<string> chosenLabels = new(StringComparer.OrdinalIgnoreCase), chosenPeople = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> labelColors = new(StringComparer.OrdinalIgnoreCase);
    private readonly StackPanel extras = new() { Name = "ForgeIssueExtras", Spacing = 6, IsVisible = false };
    private readonly WrapPanel chosen = new() { Name = "ForgeIssueChosen" };
    private readonly Button labelsButton, peopleButton;
    private bool syncing, peopleRequested;
    private readonly Action<ForgeCreateIssueResult> created;
    private readonly Action leave;
    private readonly TextBox title = new() { Name = "ForgeIssueTitle", PlaceholderText = "Title" };
    private readonly ForgeMarkdownEditor editor;
    private readonly string forgeName;
    private readonly Button submit, cancel;
    private readonly ForgeFixButton? fix;
    private readonly TextBlock status = Ui.Text("", Ui.Muted, 13);
    private readonly ProgressBar progress = new() { Name = "ForgeIssueProgress", IsIndeterminate = true, IsVisible = false, Height = 4 };

    /// <summary>The ticked rows of the two pick lists (the lists are the flyouts' content).</summary>
    internal ListBox LabelList { get; } = new() { Name = "ForgeIssueLabelList", SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle, MaxHeight = 280, MinWidth = 240 };
    internal ListBox PeopleList { get; } = new() { Name = "ForgeIssuePeopleList", SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle, MaxHeight = 280, MinWidth = 240 };

    public ForgeNewIssue(string workspace, ForgeLinker? linker, Func<Draft, CancellationToken, Task<ForgeCreateIssueResult>> create, Action<ForgeCreateIssueResult> created, Action leave,
        Func<CancellationToken, Task<ForgeAssignees>>? loadPeople = null)
    {
        this.workspace = workspace; this.create = create; this.created = created; this.leave = leave; this.loadPeople = loadPeople;
        Name = "ForgeNewIssue";
        editor = new("ForgeIssueBody", "Add a description", 220, linker);
        forgeName = linker?.Site.Forge.Words.Forge ?? "the forge";
        status.TextWrapping = TextWrapping.Wrap; status.TextTrimming = TextTrimming.None;
        var heading = Ui.Text("New issue", Ui.TextBrush, 22);
        heading.FontWeight = FontWeight.SemiBold;
        var titleLabel = Ui.Text("Add a title", Ui.TextBrush, 14); titleLabel.FontWeight = FontWeight.SemiBold;
        var bodyLabel = Ui.Text("Add a description", Ui.TextBrush, 14); bodyLabel.FontWeight = FontWeight.SemiBold;
        cancel = Ui.Button("Cancel", Cancel); cancel.Name = "ForgeIssueCancel";
        submit = Ui.Button("Create", CreateAsync);
        submit.Name = "ForgeIssueCreate"; submit.Background = ForgeListTab.Open; submit.Foreground = Brushes.White;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, submit } };
        labelsButton = Ui.Button("Labels ▾", () => { }); labelsButton.Name = "ForgeIssueLabels"; labelsButton.Flyout = new Flyout { Content = LabelList, Placement = PlacementMode.BottomEdgeAlignedLeft };
        peopleButton = Ui.Button("Assignees ▾", () => { }); peopleButton.Name = "ForgeIssueAssignees"; peopleButton.Flyout = new Flyout { Content = PeopleList, Placement = PlacementMode.BottomEdgeAlignedLeft };
        var pickers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { labelsButton, peopleButton } };
        extras.Children.Add(pickers); extras.Children.Add(chosen);
        foreach (var name in Split(ForgeDrafts.Get(LabelsKey(workspace)))) chosenLabels.Add(name);
        foreach (var name in Split(ForgeDrafts.Get(PeopleKey(workspace)))) chosenPeople.Add(name);
        LabelList.SelectionChanged += (_, e) => Picked(LabelList, chosenLabels, LabelsKey(workspace));
        PeopleList.SelectionChanged += (_, e) => Picked(PeopleList, chosenPeople, PeopleKey(workspace));
        Child = new StackPanel { Spacing = 8, Children = { heading, titleLabel, title, extras, bodyLabel, editor, status, progress, buttons } };
        Padding = new Thickness(Inset);
        Margin = new Thickness(24, 16);
        MaxWidth = 1012;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        title.Text = ForgeDrafts.Get(TitleKey(workspace));
        editor.Text = ForgeDrafts.Get(BodyKey(workspace));
        // The property itself, not TextChanged: that event can arrive after the next click, and Create must follow the title at once.
        title.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { ForgeDrafts.Set(TitleKey(workspace), title.Text ?? ""); Update(); } };
        editor.Box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ForgeDrafts.Set(BodyKey(workspace), editor.Text); };
        // A send that a form of an earlier tab started is still running: this form shows it and takes its answer too.
        if (Current(workspace) is { } running) { status.Text = "Creating the issue…"; _ = FollowAsync(running); }
        Chosen();
        Update();
    }

    /// <summary>The button under a failed create that a sign-in helps with; the text stays in the form.</summary>
    public ForgeFixButton? Fix
    {
        get => fix;
        init
        {
            fix = value;
            if (value is not null) ((StackPanel)Child!).Children.Insert(((StackPanel)Child!).Children.IndexOf(status) + 1, value);
        }
    }

    private static string TitleKey(string workspace) => workspace + "|new-issue|title";
    private static string BodyKey(string workspace) => workspace + "|new-issue|body";
    private static string LabelsKey(string workspace) => workspace + "|new-issue|labels";
    private static string PeopleKey(string workspace) => workspace + "|new-issue|assignees";
    private static IEnumerable<string> Split(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    private static string OpenKey(string workspace) => workspace + "|new-issue|open";

    /// <summary>Whether the form is open for this workspace (it stays open across tab switches).</summary>
    public static bool IsOpen(string workspace) => ForgeDrafts.Get(OpenKey(workspace)).Length > 0;

    public static void SetOpen(string workspace, bool open) => ForgeDrafts.Set(OpenKey(workspace), open ? "1" : "");

    /// <summary>Whether a send for this workspace has not answered yet.</summary>
    public static bool Sending(string workspace) => Current(workspace) is not null;

    private static Send? Current(string workspace)
    {
        lock (InFlight) return InFlight.GetValueOrDefault(workspace);
    }

    private bool Busy => Sending(workspace);

    private void Update()
    {
        var has = (title.Text ?? "").Trim().Length > 0;
        submit.IsEnabled = has && !Busy;
        title.IsEnabled = !Busy; editor.IsEnabled = !Busy; labelsButton.IsEnabled = !Busy; peopleButton.IsEnabled = !Busy;
        progress.IsVisible = Busy;
    }

    private void Cancel()
    {
        if (Current(workspace) is { } running) { running.Stop.Cancel(); return; }
        SetOpen(workspace, false);
        leave();
    }

    private void CreateAsync()
    {
        var name = (title.Text ?? "").Trim();
        if (name.Length == 0) return;
        var stop = new CancellationTokenSource();
        var done = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new Send(done.Task, stop);
        // Taken before the first await: a second click finds the workspace busy and does nothing.
        lock (InFlight)
        {
            if (!InFlight.TryAdd(workspace, running)) return;
        }
        status.Foreground = Ui.Muted; status.Text = "Creating the issue…";
        Update();
        _ = DriveAsync(new(name, editor.Text, extras.IsVisible ? [.. chosenLabels] : [], extras.IsVisible ? [.. chosenPeople] : []), running, done);
        _ = FollowAsync(running);
    }

    /// <summary>Makes the request and publishes what came of it; the workspace is free again before anyone hears.</summary>
    private async Task DriveAsync(Draft draft, Send running, TaskCompletionSource<Outcome> done)
    {
        Outcome outcome;
        try { outcome = new(await create(draft, running.Stop.Token), false); }
        catch (OperationCanceledException) { outcome = new(new(false, "Canceled. The issue may already exist on " + forgeName + ". Check the Issues list before you try again."), true); }
        catch (Exception error) { outcome = new(new(false, error.Message), false); }
        lock (InFlight) InFlight.Remove(workspace);
        running.Stop.Dispose();
        done.SetResult(outcome);
    }

    /// <summary>Tells the form the repository's labels and whether this account may set labels and assignees (push access). Without it the pickers stay hidden and nothing but text is sent.</summary>
    public void SetChoices(IReadOnlyList<ForgeLabel> labels, bool allowed)
    {
        labelColors.Clear();
        foreach (var label in labels) labelColors[label.Name] = label.Color;
        syncing = true;
        LabelList.Items.Clear();
        foreach (var label in labels) LabelList.Items.Add(new ListBoxItem { Tag = label.Name, Content = ForgeListTab.LabelChip(label) });
        syncing = false;
        extras.IsVisible = allowed;
        Sync(); Chosen();
        if (allowed && !peopleRequested && loadPeople is not null) { peopleRequested = true; _ = LoadPeopleAsync(); }
    }

    private async Task LoadPeopleAsync()
    {
        PeopleList.Items.Clear();
        PeopleList.Items.Add(new ListBoxItem { Content = Ui.Text("Loading…"), IsEnabled = false });
        ForgeAssignees answer;
        try { answer = await loadPeople!(CancellationToken.None); }
        catch (Exception error) when (error is not OperationCanceledException) { answer = new([], error.Message); }
        syncing = true;
        PeopleList.Items.Clear();
        if (answer.Problem is not null || answer.People.Count == 0)
        {
            PeopleList.Items.Add(new ListBoxItem { Content = Ui.Text(answer.Problem ?? "Nobody can be assigned."), IsEnabled = false });
            peopleRequested = false;
        }
        else foreach (var person in answer.People) PeopleList.Items.Add(new ListBoxItem { Tag = person.Login, Content = Ui.Text(person.Login, Ui.TextBrush, 13) });
        syncing = false;
        Sync(); Chosen();
    }

    /// <summary>Ticks the rows of what is chosen, without taking the ticks for a click.</summary>
    private void Sync()
    {
        syncing = true;
        foreach (var (list, set) in new[] { (LabelList, chosenLabels), (PeopleList, chosenPeople) })
        {
            list.SelectedItems?.Clear();
            foreach (var item in list.Items.OfType<ListBoxItem>())
                if (item.Tag is string name && set.Contains(name)) list.SelectedItems?.Add(item);
        }
        syncing = false;
    }

    private void Picked(ListBox list, HashSet<string> set, string key)
    {
        if (syncing) return;
        foreach (var item in list.Items.OfType<ListBoxItem>())
        {
            if (item.Tag is not string name) continue;
            if (list.SelectedItems!.Contains(item)) set.Add(name); else set.Remove(name);
        }
        ForgeDrafts.Set(key, string.Join('\n', set));
        Chosen();
    }

    /// <summary>Shows what is chosen, as chips under the pickers; a name the loaded lists do not have yet still shows.</summary>
    private void Chosen()
    {
        chosen.Children.Clear();
        foreach (var name in chosenLabels.Order(StringComparer.CurrentCultureIgnoreCase)) chosen.Children.Add(ForgeListTab.LabelChip(new(name, labelColors.GetValueOrDefault(name, ""))));
        foreach (var login in chosenPeople.Order(StringComparer.CurrentCultureIgnoreCase))
        {
            var chip = new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(7, 1), Margin = new Thickness(0, 0, 4, 0), Child = Ui.Text("@" + login, Ui.TextBrush, 12) };
            chosen.Children.Add(chip);
        }
    }

    private async Task FollowAsync(Send running)
    {
        var (result, canceled) = await running.Done;
        if (result.Ok)
        {
            ForgeDrafts.Set(TitleKey(workspace), ""); ForgeDrafts.Set(BodyKey(workspace), ""); SetOpen(workspace, false);
            ForgeDrafts.Set(LabelsKey(workspace), ""); ForgeDrafts.Set(PeopleKey(workspace), "");
            chosenLabels.Clear(); chosenPeople.Clear(); Sync(); Chosen();
            title.Text = ""; editor.Text = ""; status.Text = "";
            if (fix is not null) fix.Problem = "";
            Update();
            created(result);
            return;
        }
        status.Foreground = canceled ? Ui.Muted : Ui.Danger;
        status.Text = result.Problem ?? "The issue could not be created.";
        if (fix is not null) fix.Problem = status.Text;
        Update();
    }
}