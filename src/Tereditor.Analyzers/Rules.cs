using Microsoft.CodeAnalysis;

namespace Tereditor.Analyzers;

/// <summary>
/// The threading rules, TDT001 to TDT004. With RS0030 (<c>BannedSymbols.Threading.txt</c>) and CA2008 they fail every build
/// of a project under src. An allowed site states its reason in one of two forms, which TDT002 checks.
/// </summary>
/// <remarks>
/// <para>
/// The usual form is a pragma around the one site, restored by name within 12 lines:
/// <c>#pragma warning disable RS0030 // reason</c>. The other is an assembly <c>SuppressMessage</c> in the project's
/// <c>ThreadingAllowlist.cs</c>, with <c>Scope = "member"</c>, a <c>Target</c> naming one existing member and a
/// <c>Justification</c>. It also allows any new violation in that member, so it is only for a site that other pending work
/// removes, with the justification <c>threading slice pending</c>. Nothing notices an entry whose site is gone: delete both together.
/// </para>
/// <para>
/// The rules do not see waits through other types (<c>SemaphoreSlim.Wait</c>, <c>WaitHandle.WaitOne</c>, <c>Thread.Join</c>,
/// <c>Process.WaitForExit</c>), blocking inside libraries, reflection or contended locks, and CA2008 skips generated code.
/// </para>
/// </remarks>
internal static class Rules
{
    private const string Category = "Threading";

    public static readonly DiagnosticDescriptor AsyncVoid = new("TDT001", "async void outside an event handler",
        "{0} is async void without an event handler's signature (object sender, e); return Task and let the caller observe it", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor Allowlist = new("TDT002", "A threading suppression without a reason",
        "Allowlist: {0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.NotConfigurable);

    public static readonly DiagnosticDescriptor TurnedOff = new("TDT003", "A threading gate is turned off",
        "Threading gate: {0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });

    public static readonly DiagnosticDescriptor Unresolved = new("TDT004", "A banned symbol entry resolves to nothing",
        "No symbol is named {0}, so the entry bans nothing", Category, DiagnosticSeverity.Error, isEnabledByDefault: true,
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });
}