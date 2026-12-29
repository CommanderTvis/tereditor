using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api;
using Tereditor.UI.Rendering;

namespace Tereditor.UI.Plugins;

/// <summary>
/// Resolves a plugin's icon name: a Remix Icon name maps to the kit's bundled glyph, <c>asset:&lt;path&gt;</c> draws an SVG or PNG
/// from the plugin's assets, and anything else is the puzzle glyph, so an icon never admits arbitrary drawing.
/// </summary>
public static class PluginIcons
{
    public const string Fallback = "puzzle";
    private const string AssetPrefix = "asset:";
    private static readonly Dictionary<(string Plugin, string Path), Task<byte[]?>> Assets = [];

    private static readonly Dictionary<string, string> Remix = new()
    {
        ["add-line"] = "add",
        ["error-warning-line"] = "alertWarning",
        ["information-line"] = "alertInfo",
        ["arrow-down-s-line"] = "arrowDown",
        ["arrow-go-back-line"] = "arrowGoBack",
        ["arrow-right-s-line"] = "arrowRight",
        ["book-line"] = "book",
        ["bar-chart-box-line"] = "barChartBox",
        ["book-fill"] = "bookFill",
        ["team-line"] = "group",
        ["book-open"] = "bookFill",
        ["book-open-line"] = "book",
        ["box-3-line"] = "box",
        ["chat-new-line"] = "chatNew",
        ["check-line"] = "check",
        ["close-line"] = "close",
        ["code-s-slash-line"] = "code",
        ["discuss-line"] = "discuss",
        ["discord"] = "discord",
        ["discord-line"] = "discord",
        ["file-line"] = "file",
        ["file-pdf-2"] = "filePdf",
        ["file-pdf-2-line"] = "filePdf",
        ["file-diff-line"] = "fileDiff",
        ["file-text-line"] = "fileText",
        ["file-text"] = "fileText",
        ["file-list-line"] = "fileText",
        ["folder-line"] = "folder",
        ["folder-fill"] = "folderFill",
        ["folder-open-line"] = "folderOpen",
        ["folder-2-line"] = "folderTab",
        ["fullscreen-line"] = "fullscreen",
        ["git-branch-line"] = "gitBranch",
        ["git-branch"] = "gitBranch",
        ["home-fill"] = "homeFill",
        ["layout-line"] = "layout",
        ["pencil-line"] = "pencil",
        ["pencil-ruler-2-line"] = "pencilRuler",
        ["pencil-ruler-2"] = "pencilRuler",
        ["lock-line"] = "lock",
        ["layout-left-line"] = "layoutLeft",
        ["layout-right-line"] = "layoutRight",
        ["list-unordered"] = "list",
        ["list-check"] = "list",
        ["more-line"] = "more",
        ["more-2-line"] = "moreHorizontal",
        ["node-tree"] = "network",
        ["openai-line"] = "openai",
        ["palette-line"] = "palette",
        ["refresh-line"] = "refresh",
        ["search-line"] = "search",
        ["settings-3-line"] = "settings",
        ["settings-line"] = "settings",
        ["shield-line"] = "shield",
        ["stack-line"] = "stack",
        ["subtract-line"] = "subtract",
        ["terminal-box-line"] = "terminal",
        ["terminal-line"] = "terminal",
        ["delete-bin-line"] = "trash",
        ["delete-bin-6-line"] = "trash",
        ["puzzle-2-line"] = Fallback,
        ["puzzle-line"] = Fallback
    };

    internal static Control ResolveSettings(PluginRosterEntry entry)
    {
        var brand = entry.Id switch { "claude-code" => "claude", "discord" => "discord", _ => "" };
        if (brand.Length == 0) return Resolve(entry.Icon, entry, Ui.TextBrush, 16);
        using var input = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Tereditor.UI/Assets/Brands/" + brand + ".svg"));
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        var icon = new AssetIcon("plugin-brand:" + entry.Id, Fallback, Ui.TextBrush, 16);
        icon.Show(buffer.ToArray(), Ui.TextBrush, 16, AgentOf(entry.Id, "asset:pi.svg"));
        return icon;
    }

    /// <summary>Reads a plugin asset; the loader binds it to the host's plugin file read.</summary>
    public static Func<string, string, CancellationToken, Task<byte[]?>>? ReadAsset { get; set; }

    /// <summary>The bundled glyph a Remix name maps to, or the puzzle glyph.</summary>
    public static string Glyph(string? name) => name is not null && Remix.TryGetValue(name, out var glyph) ? glyph : Fallback;

    /// <summary>
    /// A mark the app carries itself, for a plugin whose host has no plugin directory to read its asset from (a browser tab's).
    /// It is the same drawing as the plugin's asset.
    /// </summary>
    private static byte[]? Bundled(string? pluginId)
    {
        if (pluginId != "pi") return null;
        using var input = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Tereditor.UI/Assets/Brands/pi.svg"));
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>The agent whose brand colors a plugin's own mark takes while Agent icons is Colored (see <see cref="Ui.AgentColor"/>), or null.</summary>
    private static string? AgentOf(string? plugin, string name) => (plugin, name) switch
    {
        ("claude-code", "asset:claude.svg") => "claude",
        ("pi", "asset:pi.svg") => "pi",
        ("omp", "asset:omp.svg") => "omp",
        ("acp", "asset:acp.svg") => "acp",
        _ => null
    };

    /// <summary>A plugin's own SVG drawn in the given colour wherever it uses <c>currentColor</c>, with the puzzle glyph while it cannot be drawn.</summary>
    internal static Control ResolveSvg(string svg, IBrush brush, double size)
    {
        var icon = new AssetIcon("svg", Fallback, brush, size);
        icon.Show(System.Text.Encoding.UTF8.GetBytes(svg), brush, size, "acp-registry");
        return icon;
    }

    /// <summary>A control for the icon; an asset is drawn once read, with the supplied fallback if unavailable.</summary>
    public static Control Resolve(string? name, PluginRosterEntry? entry, IBrush? color = null, double size = 16, string fallbackGlyph = Fallback)
    {
        if (name?.StartsWith(AssetPrefix, StringComparison.Ordinal) == true && Bundled(entry?.Id) is { } mark)
        {
            var bundled = new AssetIcon(name, fallbackGlyph, color, size);
            bundled.Show(mark, color ?? Ui.TextBrush, size, AgentOf(entry!.Id, name));
            return bundled;
        }
        // A plugin without an icon keeps the slot, so its label lines up with the other rows.
        if (string.IsNullOrEmpty(name)) return new Border { Width = size, Height = size };
        if (name is null || !name.StartsWith(AssetPrefix, StringComparison.Ordinal) || entry?.Assets is not { } assets || ReadAsset is not { } read)
            return Ui.Icon(name?.StartsWith(AssetPrefix, StringComparison.Ordinal) == true ? fallbackGlyph : Glyph(name), color, size);
        var host = new AssetIcon(name, fallbackGlyph, color, size);
        var key = (entry.Id, assets.TrimEnd('/') + "/" + name[AssetPrefix.Length..].TrimStart('/'));
        if (!Assets.TryGetValue(key, out var pending)) Assets[key] = pending = read(key.Item1, key.Item2, CancellationToken.None);
        _ = Show();
        return host;

        void Forget()
        {
            if (Assets.GetValueOrDefault(key) == pending) Assets.Remove(key);
        }

        async Task Show()
        {
            byte[]? bytes;
            try { bytes = await pending; }
            catch (Exception error)
            {
                // A remote host's read can fail with the connection; only an answer is kept, so the next drawing reads again.
                Forget();
                if (error is not OperationCanceledException) Console.Error.WriteLine($"Plugin {entry.Id} icon {name}: {error.Message}");
                return;
            }
            if (bytes is null) return;
            var agent = AgentOf(entry.Id, name);
            if (Dispatcher.UIThread.CheckAccess()) host.Show(bytes, color ?? Ui.TextBrush, size, agent);
            else Dispatcher.UIThread.Post(() => host.Show(bytes, color ?? Ui.TextBrush, size, agent));
        }
    }
}