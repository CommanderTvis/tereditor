using System.Runtime.CompilerServices;

using Avalonia;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Checks.E2E;

namespace Tereditor.Checks;

/// <summary>
/// Weak references to every control of a surface while it shows, so a check can say which of them outlive it. Take the census
/// in a method of its own (nothing on the caller's stack may name a control), close the surface, then ask <see cref="Alive"/>.
/// </summary>
internal sealed class ViewCensus
{
    private readonly List<(string Type, WeakReference Control)> seen = [];
    private readonly HashSet<int> known = [];

    internal int Count => seen.Count;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void Take(Visual root)
    {
        var pending = new Stack<object>([root]);
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out var next))
        {
            if (!visited.Add(next)) continue;
            if (next is Visual visual)
            {
                if (known.Add(RuntimeHelpers.GetHashCode(visual))) seen.Add((visual.GetType().Name + (visual.Name is { Length: > 0 } name ? "#" + name : ""), new WeakReference(visual)));
                foreach (var child in visual.GetVisualChildren()) pending.Push(child);
            }
            if (next is ILogical logical) foreach (var child in logical.GetLogicalChildren()) pending.Push(child);
        }
    }

    /// <summary>What is still reachable after posted work, a frame and full collections had their chance, by type and name.</summary>
    internal IReadOnlyList<string> Alive()
    {
        for (var pass = 0; pass < 4; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
        return [.. seen.Where(item => item.Control.IsAlive).Select(item => item.Type)];
    }

    internal static string Summary(IReadOnlyList<string> alive) =>
        string.Join(", ", alive.GroupBy(type => type).OrderByDescending(group => group.Count()).Take(12).Select(group => $"{group.Count()} x {group.Key}"));
}