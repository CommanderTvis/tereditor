using Microsoft.CodeAnalysis;

namespace Tereditor.Analyzers;

/// <summary>The threading rules, TDT001 to TDT004 (SPEC.md).</summary>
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