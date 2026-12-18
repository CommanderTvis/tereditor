using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.BranchGraph.UI;

internal sealed partial class GraphCommitRow : Button
{
    private readonly GraphLabels labels = new();
    private readonly GraphChecksBadge badge;
    private string? branchTarget;
    internal GraphRow Model { get; private set; }
    internal LaneArt Lanes { get; }
    internal string? BranchTarget => branchTarget;
    /// <summary>The panel's hover card: a row says when it is hovered or focused, left, or asked for its card from the keyboard.</summary>
    internal Action<GraphCommitRow>? Hover, Unhover, Info;
    internal string? LocalBranchAt(Avalonia.Point point) => labels.LocalBranchAt(point);

    internal GraphCommitRow(IPluginUIContext context, Func<string> workspace, GraphRow model, int drawn, int shown,
        IReadOnlyList<string> marks, Action<string> copyHash, Action<string> copyPatch, Action<string> openChecks)
    {
        Model = model;
        badge = new(openChecks);
        AvaloniaXamlLoader.Load(this);
        Height = LaneArt.RowHeight;
        this.FindControl<ContentControl>("GraphLabelsHost")!.Content = labels;
        this.FindControl<ContentControl>("GraphChecksHost")!.Content = badge;
        badge.Update(null);
        Lanes = new(model, drawn, shown, marks.Count > 0);
        this.FindControl<ContentControl>("GraphLaneHost")!.Content = Lanes;
        PointerEntered += (_, _) => Hover?.Invoke(this);
        PointerExited += (_, _) => Unhover?.Invoke(this);
        PointerPressed += (_, _) => Unhover?.Invoke(this);
        // Arriving by Tab or the arrow keys opens the card like a hover does; a click or a program focus does not.
        GotFocus += (_, e) => { if (e.NavigationMethod is Avalonia.Input.NavigationMethod.Tab or Avalonia.Input.NavigationMethod.Directional) Hover?.Invoke(this); };
        LostFocus += (_, _) => Unhover?.Invoke(this);
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.I && e.KeyModifiers == Avalonia.Input.KeyModifiers.Control) { Info?.Invoke(this); e.Handled = true; }
            else if (e.Key == Avalonia.Input.Key.Escape && e.KeyModifiers == Avalonia.Input.KeyModifiers.None) Unhover?.Invoke(this);
        };
        ContextRequested += (_, e) =>
        {
            Unhover?.Invoke(this);
            if (ContextMenu is null)
            {
                ContextMenu = (ContextMenu)((IDataTemplate)Resources["GraphMenuTemplate"]!).Build(null)!;
                var changes = ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "GraphViewChanges");
                changes.Icon = Icon("file-code-line");
                changes.Click += (_, _) => context.OpenCommitChanges(workspace(), Model.Commit.Sha);
                var hash = ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "GraphCopyHash");
                var patch = ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "GraphCopyPatch");
                hash.Icon = Icon("git-commit-line");
                patch.Icon = Icon("file-code-line");
                hash.Click += (_, _) => copyHash(Model.Commit.Sha);
                patch.Click += (_, _) => copyPatch(Model.Commit.Sha);
                ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "GraphDeleteBranch").Click += (_, _) =>
                {
                    if (branchTarget is { } name) _ = context.DeleteBranchAsync(name).AsTask();
                };
            }
            // Only a local branch label offers deletion; the app's own flow confirms, refuses and offers the undo.
            branchTarget = e.TryGetPosition(labels, out var point) ? labels.LocalBranchAt(point) : null;
            ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "GraphDeleteBranch").IsVisible = branchTarget is not null;
            ContextMenu.Items.OfType<Separator>().Single(item => item.Name == "GraphBranchSeparator").IsVisible = branchTarget is not null;
            ContextMenu.Open(this);
            e.Handled = true;
        };
        Click += (_, _) =>
        {
            context.SetDiffScope(workspace(), new CommitDiffScope(Model.Commit.Sha));
            context.OpenCommitChanges(workspace(), Model.Commit.Sha);
        };
        Update(model, drawn, shown, marks);
    }

    internal void Update(GraphRow model, int drawn, int shown, IReadOnlyList<string> marks)
    {
        Model = model;
        Tag = model.Commit.ShortSha;
        labels.Update(model.Commit, marks);
        Avalonia.Automation.AutomationProperties.SetName(this, $"{model.Commit.Subject}, {model.Commit.ShortSha}, {model.Commit.Author}");
        Avalonia.Automation.AutomationProperties.SetHelpText(this, string.Join(", ", model.Commit.Refs.Concat(marks)));
        Lanes.Update(model, drawn, shown, marks.Count > 0);
    }

    /// <summary>The top and bottom of the row's two lines of text, measured from the top of the row, for the checks.</summary>
    internal (double Top, double Bottom) TextSpan
    {
        get
        {
            var span = labels.TextSpan;
            var offset = labels.TranslatePoint(default, this)?.Y ?? 0;
            return (offset + span.Top, offset + span.Bottom);
        }
    }

    internal GraphChecksBadge Checks => badge;

    internal void SetChecks(GitGraphCheck? checks) => badge.Update(checks);

    private static SvgAsset Icon(string name)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://Tereditor.Plugins.BranchGraph.UI/Assets/{name}.svg"));
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return new(bytes.ToArray(), 16, Ui.TextBrush);
    }
}