using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Blueprint.UI;

/// <summary>A passage of the text, shown rendered and edited as Markdown.</summary>
internal sealed partial class BlueprintEditable : UserControl
{
    private readonly Border reading;
    private readonly ContentControl value;
    private readonly Button edit;
    private readonly TextBox input;
    private readonly Action<string, string> commit;
    private readonly Func<string, Control> render;
    private string text;
    // The passage as it was when the user began: the file may change while they write.
    private string started = "";
    private bool editing;

    public BlueprintEditable(string text, string name, Action<string, string> commit, Func<string, Control> render)
    {
        AvaloniaXamlLoader.Load(this);
        this.text = text; this.commit = commit; this.render = render;
        Name = name;
        reading = this.FindControl<Border>("Reading")!;
        value = this.FindControl<ContentControl>("Value")!;
        edit = this.FindControl<Button>("Edit")!;
        input = this.FindControl<TextBox>("Input")!;
        AutomationProperties.SetName(edit, "Edit");
        input.AcceptsReturn = true;
        input.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        input.MinHeight = 60;
        edit.Content = Ui.Icon("pencil", Ui.Hint, 14);
        edit.Click += (_, _) => Begin();
        input.LostFocus += (_, _) => Finish(save: true);
        input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { Finish(save: false); e.Handled = true; }
            else if (e.Key == Key.Enter && (e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control)))
            { Finish(save: true); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        Update(text);
    }

    public void Update(string next)
    {
        text = next;
        if (!editing) value.Content = render(text);
    }

    private void Begin()
    {
        editing = true;
        started = text;
        input.Text = text;
        reading.IsVisible = edit.IsVisible = false;
        input.IsVisible = true;
        input.Focus();
        input.CaretIndex = text.Length;
    }

    private void Finish(bool save)
    {
        if (!editing) return;
        editing = false;
        var next = (input.Text ?? "").ReplaceLineEndings("\n").TrimEnd().TrimStart('\n');
        input.IsVisible = false;
        reading.IsVisible = edit.IsVisible = true;
        if (save && next != started) commit(started, next);
        value.Content = render(text);
    }
}