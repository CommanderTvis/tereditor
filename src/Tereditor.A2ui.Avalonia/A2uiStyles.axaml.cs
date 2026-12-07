using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Tereditor.A2ui.Avalonia;

/// <summary>The renderer's static styles, compiled with their XAML and added to the application once.</summary>
internal sealed partial class A2uiStyles : Styles
{
    public A2uiStyles() => AvaloniaXamlLoader.Load(this);

    /// <summary>Adds the styles to the application the first time a surface is made.</summary>
    public static void Ensure()
    {
        if (Application.Current is { } app && !app.Styles.OfType<A2uiStyles>().Any()) app.Styles.Add(new A2uiStyles());
    }
}