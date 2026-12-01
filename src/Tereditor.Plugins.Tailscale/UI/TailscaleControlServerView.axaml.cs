using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Tereditor.Plugins.Tailscale.UI;

/// <summary>
/// The control server choice on the Android and browser Tailscale screens, where tereditor runs the node itself. It only
/// validates and hands the new value to <c>apply</c>, which signs the device out and keeps identities apart.
/// </summary>
public sealed partial class TailscaleControlServerView : UserControl
{
    private readonly Func<Uri?, Task<string?>> apply;
    private readonly TextBlock summary;
    private readonly Button edit;
    private readonly StackPanel editor;
    private readonly TextBox url;
    private readonly TextBlock error;
    private readonly Button save;
    private readonly Button cancel;
    private Uri? current;
    private bool busy;

    // Compiled XAML never uses the runtime loader; this public constructor only makes Avalonia register the view (AVLN3001).
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Obsolete("Construct TailscaleControlServerView with its arguments.", true)]
    public TailscaleControlServerView() => throw new System.NotSupportedException("TailscaleControlServerView needs its constructor arguments.");

    /// <param name="current">The saved choice; null is Tailscale's own server.</param>
    /// <param name="apply">Applies a changed choice and returns a problem to show, or null when it worked.</param>
    public TailscaleControlServerView(Uri? current, Func<Uri?, Task<string?>> apply)
    {
        this.current = current;
        this.apply = apply;
        AvaloniaXamlLoader.Load(this);
        summary = this.FindControl<TextBlock>("ControlServerSummary")!;
        edit = this.FindControl<Button>("ControlServerEdit")!;
        editor = this.FindControl<StackPanel>("ControlServerEditor")!;
        url = this.FindControl<TextBox>("ControlServerUrl")!;
        error = this.FindControl<TextBlock>("ControlServerError")!;
        save = this.FindControl<Button>("ControlServerSave")!;
        cancel = this.FindControl<Button>("ControlServerCancel")!;
        this.FindControl<TextBlock>("ControlServerHeading")!.Text = "Headscale server " + TailscaleControlServer.Label;
        edit.Click += (_, _) => Open(true);
        cancel.Click += (_, _) => Open(false);
        save.Click += (_, _) => _ = SaveAsync();
        Render();
    }

    /// <summary>The summary line for a saved choice, or empty for Tailscale's own server.</summary>
    public static string Summary(Uri? server) =>
        server is null ? "" : "Control server: " + TailscaleControlServer.Text(server) + " " + TailscaleControlServer.Label;

    private void Render()
    {
        summary.Text = Summary(current);
        summary.IsVisible = current is not null;
        edit.Content = current is null ? "Use a Headscale server " + TailscaleControlServer.Label : "Change the control server " + TailscaleControlServer.Label;
    }

    private void Open(bool open)
    {
        editor.IsVisible = open;
        edit.IsVisible = !open;
        error.IsVisible = false;
        if (open) url.Text = TailscaleControlServer.Text(current);
    }

    private async Task SaveAsync()
    {
        if (busy) return;
        if (!TailscaleControlServer.TryParse(url.Text, out var next, out var problem)) { Show(problem!); return; }
        if (TailscaleControlServer.Text(next) == TailscaleControlServer.Text(current)) { Open(false); return; }
        busy = true;
        url.IsEnabled = save.IsEnabled = cancel.IsEnabled = false;
        try
        {
            if (await apply(next) is { } failure) { Show(failure); return; }
            current = next;
            Render();
            Open(false);
        }
        finally { busy = false; url.IsEnabled = save.IsEnabled = cancel.IsEnabled = true; }
    }

    private void Show(string text)
    {
        error.Text = text;
        error.IsVisible = true;
    }
}