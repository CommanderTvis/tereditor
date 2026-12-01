using Avalonia.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Tereditor.Checks.E2E;
using Tereditor.Host.Abstractions;
using Tereditor.Host.Core;

namespace Tereditor.Checks;

/// <summary>
/// <c>--state-change-waits</c>: why a check must not block the UI thread on a host state change, and that none does.
/// This is most likely how claude-chat-e2e hung CI for 26 minutes: right after its workspace mounted, the window's own
/// project record held the store's gate while the case blocked the dispatcher on its change to the Claude Code settings.
/// Holding that record's change in the gate for a few seconds reproduces the hang exactly.
/// </summary>
internal static class StateWaitChecks
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // The comment that lets a blocking wait on a change stand where no dispatcher is involved; it must say why.
    private const string Allowed = "// Not on the dispatcher:";

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    /// <summary>Runs on the UI thread of a headless app, with Avalonia's synchronization context installed.</summary>
    internal static void Run(string root)
    {
        Deadlock(Path.Combine(root, "state-change-waits"));
        Console.WriteLine("PASS a change awaited on the UI thread while another holds the store's gate resumes only on the dispatcher; the bounded off-thread wait does not need it");
        Sources();
        Console.WriteLine("PASS no check blocks on a host state change outside StateWrites.Wait or Task.Run");
    }

    private static void Deadlock(string directory)
    {
        Require(SynchronizationContext.Current is AvaloniaSynchronizationContext && Dispatcher.UIThread.CheckAccess(), "The check needs the UI thread with Avalonia's context.");
        var store = new HostStateStore(directory);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holding = 0;
        // A change in flight holds the gate, as the window's OpenProject does on the pool right after a workspace mounts.
        store.PluginNamespaceValidator = (id, value) =>
        {
            if (id == "held" && Interlocked.Exchange(ref holding, 1) == 0) { held.Set(); release.Wait(); }
            return value;
        };
        Thread Hold()
        {
            Interlocked.Exchange(ref holding, 0);
            held.Reset(); release.Reset();
            // Not on the dispatcher: a thread of its own, with no synchronization context.
            var thread = new Thread(() => store.ChangeAsync([HostStateChange.PluginSettings("held", "{}")]).AsTask().GetAwaiter().GetResult()) { IsBackground = true };
            thread.Start();
            Require(held.Wait(Bound), "The holding change did not reach its validator.");
            return thread;
        }

        // The old way: await the store on the UI thread. Its change waits for the gate, and once the holder lets go it can only go on
        // where it was awaited. A caller blocking the UI thread on it (GetAwaiter().GetResult()) therefore waits for ever.
        var holder = Hold();
        var blocked = store.ChangeAsync([HostStateChange.Setting("terminal-replay", "0")]).AsTask();
        Require(!blocked.IsCompleted, "The change must wait for the gate the other change holds.");
        release.Set();
        Require(holder.Join(Bound), "The holding change did not finish.");
        Require(!((IAsyncResult)blocked).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(2)),
            "A change awaited on the UI thread finished while that thread was blocked: the dispatcher is no longer needed, so this check no longer explains the hang.");
        E2eWorkspace.Until(() => blocked.IsCompleted);
        Require(blocked.GetAwaiter().GetResult().Settings.TerminalReplayKb == 0, "Pumping the dispatcher lets the waiting change finish.");

        // The new way: the same contention, waited for from the UI thread without pumping it.
        holder = Hold();
        _ = Task.Run(async () => { await Task.Delay(200); release.Set(); });
        var next = StateWrites.Wait(() => store.ChangeAsync([HostStateChange.Setting("terminal-replay", "128")]));
        Require(next.Settings.TerminalReplayKb == 128 && holder.Join(Bound), "The bounded wait finishes once the other change lets go of the gate.");
        store.PluginNamespaceValidator = null;
    }

    /// <summary>
    /// Every blocking wait on a <c>ChangeAsync</c> call in the checks goes through <see cref="StateWrites.Wait{T}(Func{Task{T}})"/>
    /// or a <c>Task.Run</c>, or says why no dispatcher is involved.
    /// </summary>
    private static void Sources()
    {
        if (BoundaryChecks.Checkout() is not { } checkout) { Console.WriteLine("SKIP state change waits: no source checkout"); return; }
        var directory = Path.Combine(checkout, "tests", "Tereditor.Checks");
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories).Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
            foreach (var change in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(invocation => Name(invocation) == "ChangeAsync"))
            {
                // Blocked on: GetResult() or Wait(...) on what the change returned, in the same function. On the pool (Task.Run,
                // StateWrites.Wait, a thread of its own) it captures no context.
                var body = change.Ancestors().FirstOrDefault(node => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax);
                var outer = change.Ancestors().TakeWhile(node => node != body).OfType<InvocationExpressionSyntax>().ToList();
                if (!outer.Any(Blocks) || outer.Any(OffDispatcher) || body is AnonymousFunctionExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: var host } } } && host is InvocationExpressionSyntax launcher && OffDispatcher(launcher) ||
                    body is AnonymousFunctionExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "Thread" } } } } }) continue;
                var statement = change.Ancestors().OfType<StatementSyntax>().FirstOrDefault();
                if (statement is not null && statement.GetLeadingTrivia().Any(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && trivia.ToString().StartsWith(Allowed, StringComparison.Ordinal) && trivia.ToString().Length > Allowed.Length + 3)) continue;
                found.Add($"{Path.GetRelativePath(checkout, file)}:{change.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
            }
        }
        Require(found.Count == 0, "These checks block on a host state change; use StateWrites.Wait, or say why no dispatcher is involved with \"" + Allowed + " <reason>\":\n  " + string.Join("\n  ", found));
    }

    private static bool OffDispatcher(InvocationExpressionSyntax invocation) => invocation.Expression.ToString() is "Task.Run" or "StateWrites.Wait";

    private static bool Blocks(InvocationExpressionSyntax invocation) => Name(invocation) is "GetResult" or "Wait" && invocation.Expression is MemberAccessExpressionSyntax { Expression: not IdentifierNameSyntax { Identifier.Text: "StateWrites" } };

    private static string? Name(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        IdentifierNameSyntax name => name.Identifier.Text,
        _ => null
    };
}