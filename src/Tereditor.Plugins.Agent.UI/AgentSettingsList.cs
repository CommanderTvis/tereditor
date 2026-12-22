using Avalonia;
using Avalonia.Controls;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Agent.UI;

/// <summary>
/// The Settings tab of an agent whose settings tereditor shows: a line on where they are changed, the filter, then one kit row per setting, as
/// Claude Code's tab has them. Rows are named <c>{prefix}Setting</c> and tagged with their key.
/// </summary>
public sealed class AgentSettingsList : StackPanel
{
    private readonly string prefix;
    private readonly Action<string>? onCopy;
    private readonly StackPanel rows = new();
    private readonly TextBlock intro, none;
    private IReadOnlyList<SettingEntry> entries = [];
    private string query = "";

    /// <param name="prefix">The control names' prefix.</param>
    /// <param name="intro">Where the settings are changed, named <c>{prefix}SettingsIntro</c>.</param>
    /// <param name="onCopy">Copies a key or a value from a row's menu; null leaves those items out.</param>
    public AgentSettingsList(string prefix, string intro, Action<string>? onCopy = null)
    {
        this.prefix = prefix; this.onCopy = onCopy;
        Name = prefix + "Settings";
        this.intro = Ui.Note(intro, Ui.Muted, 12);
        this.intro.Name = prefix + "SettingsIntro";
        Children.Add(new Border { Padding = new Thickness(8, 4), BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = this.intro });
        Children.Add(ScopedSetting.SettingsToolbar(prefix, query, next => { query = next; Render(); }, null));
        Children.Add(rows);
        none = AgentCapabilities.Line("", prefix + "SettingsNone");
        Children.Add(none);
        Render();
    }

    /// <summary>The line above the filter.</summary>
    public string? Intro { get => intro.Text; set => intro.Text = value; }

    /// <summary>A setting whose value is text, as the kit's rows draw it. A null <paramref name="title"/> shows the exact key.</summary>
    /// <param name="scope">Where it is set; empty shows no chip.</param>
    /// <param name="path">The file it comes from, if any.</param>
    public static SettingEntry Entry(string key, string? title, string value, string scope = "", string? path = null)
    {
        var text = Ui.Note(value, Ui.TextBrush, 12);
        ToolTip.SetTip(text, value);
        return new(key, text, new(scope, path)) { Title = title, RawValue = value, Words = value };
    }

    /// <summary>Shows these settings, in this order.</summary>
    public void Show(IReadOnlyList<SettingEntry> next) { entries = next; Render(); }

    private void Render()
    {
        rows.Children.Clear();
        foreach (var entry in entries.Where(entry => SettingWords.Matches(query, entry.Key, entry.Title, entry.Words)))
        {
            // A filter change lays the same entries out again: the value leaves the row it was in first.
            (entry.Value.Parent as Panel)?.Children.Remove(entry.Value);
            rows.Children.Add(ScopedSetting.SettingRow(prefix, entry, onCopy));
        }
        none.Text = entries.Count == 0 ? "No settings are set." : "No settings match.";
        none.IsVisible = rows.Children.Count == 0;
    }
}