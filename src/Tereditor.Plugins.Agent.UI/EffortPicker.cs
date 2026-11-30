using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>One choice of an <see cref="EffortPicker"/>: the value saved (empty for the agent's own default), its list text and an optional plain description.</summary>
public sealed record EffortLevel(string Id, string Label, string? Description = null);

/// <summary>
/// The effort, reasoning or thinking level row every agent settings page uses: a label, a full-width drop-down list with one line per
/// level, the selected level's description under it and the page's note. A saved value the list does not have gets an item of its own,
/// so nothing a user set earlier is lost. <see cref="Show"/> and <see cref="SetLevels"/> never raise <see cref="Chosen"/>; only a
/// user's pick of a different level does, by pointer or keyboard.
/// </summary>
public sealed partial class EffortPicker : StackPanel
{
    private readonly TextBlock label;
    private readonly ComboBox box;
    private readonly TextBlock description;
    private readonly TextBlock note;
    private IReadOnlyList<EffortLevel> listed = [];
    private string shown = "";
    private bool applying;

    public EffortPicker()
    {
        AvaloniaXamlLoader.Load(this);
        label = this.FindControl<TextBlock>("LevelLabel")!;
        box = this.FindControl<ComboBox>("LevelBox")!;
        description = this.FindControl<TextBlock>("LevelDescription")!;
        note = this.FindControl<TextBlock>("LevelNote")!;
        box.SelectionChanged += (_, _) =>
        {
            Describe();
            if (applying || box.SelectedItem is not ComboBoxItem { Tag: string id } || id == shown) return;
            shown = id;
            Chosen?.Invoke(id);
        };
    }

    /// <summary>The heading above the list, such as "Default effort".</summary>
    public string Label
    {
        get => label.Text ?? "";
        set => label.Text = value;
    }

    /// <summary>A line under the selected level's description that applies to every level, such as when the choice takes effect.</summary>
    public string? Note
    {
        get => note.Text;
        set
        {
            note.Text = value;
            note.IsVisible = !string.IsNullOrEmpty(value);
        }
    }

    /// <summary>The list's control name; its items are named after it, <c>BoxName_level</c> (<c>BoxName_default</c> for the empty id).</summary>
    public string? BoxName
    {
        get => box.Name;
        set => box.Name = value;
    }

    /// <summary>The name screen readers give the list.</summary>
    public string? AccessibleName
    {
        get => AutomationProperties.GetName(box);
        set => AutomationProperties.SetName(box, value);
    }

    /// <summary>The list itself, for checks and focus.</summary>
    public ComboBox Box => box;

    /// <summary>The levels in the list, in order, including an item added for a saved value the agent does not list.</summary>
    public IReadOnlyList<EffortLevel> Levels { get; private set; } = [];

    /// <summary>The id the list shows.</summary>
    public string SelectedId => shown;

    /// <summary>Raised with the new id when the user picks a level other than the one shown.</summary>
    public event Action<string>? Chosen;

    /// <summary>Replaces the levels: the agent's default choice first, then its own levels; then shows <paramref name="selectedId"/>.</summary>
    public void SetLevels(IEnumerable<EffortLevel> levels, string? selectedId)
    {
        listed = [.. levels];
        Rebuild(selectedId ?? "");
    }

    /// <summary>Shows a saved level, as a settings broadcast does; it raises nothing.</summary>
    public void Show(string? id)
    {
        id ??= "";
        // The list is rebuilt only when the extra item for an unlisted saved value has to come or go.
        var extra = id.Length > 0 && listed.All(level => level.Id != id);
        if (Levels.Count == listed.Count + (extra ? 1 : 0) && Levels.Any(level => level.Id == id)) Select(id);
        else Rebuild(id);
    }

    private void Rebuild(string id)
    {
        var levels = listed.ToList();
        if (levels.All(level => level.Id != id) && id.Length > 0) levels.Add(new(id, id, "Set earlier. This agent's list does not have it."));
        Levels = levels;
        applying = true;
        try
        {
            box.Items.Clear();
            foreach (var level in levels)
                box.Items.Add(new ComboBoxItem { Name = (BoxName ?? "Effort") + "_" + (level.Id.Length == 0 ? "default" : level.Id), Content = level.Label, Tag = level.Id });
        }
        finally { applying = false; }
        Select(id);
    }

    private void Select(string id)
    {
        applying = true;
        try
        {
            shown = id;
            box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, id));
        }
        finally { applying = false; }
        Describe();
    }

    private void Describe()
    {
        var text = box.SelectedItem is ComboBoxItem { Tag: string id } ? Levels.FirstOrDefault(level => level.Id == id)?.Description : null;
        description.Text = text;
        description.IsVisible = !string.IsNullOrEmpty(text);
    }
}