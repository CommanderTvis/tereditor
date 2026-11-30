using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Tereditor.Analyzers;

/// <summary>
/// Guards the threading gates themselves: every allowlisted site states its reason (TDT002), no build setting turns a gate
/// off (TDT003) and every banned symbol entry names something that exists (TDT004). None of the three can be suppressed.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GateAnalyzer : DiagnosticAnalyzer
{
    /// <summary>The gate rules: blocking calls (BannedApiAnalyzers), unscheduled continuations (CA2008) and async void.</summary>
    private static readonly ImmutableArray<string> Gates = ImmutableArray.Create("RS0030", "CA2008", "TDT001");

    private const string BannedFile = "BannedSymbols.Threading.txt";

    /// <summary>How many lines a pragma may cover: one site, not a file.</summary>
    private const int Span = 12;

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(Rules.Allowlist, Rules.TurnedOff, Rules.Unresolved);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxTreeAction(Pragmas);
        context.RegisterSyntaxNodeAction(Suppression, SyntaxKind.Attribute);
        context.RegisterCompilationAction(Settings);
        context.RegisterCompilationAction(BannedSymbols);
    }

    private static void Pragmas(SyntaxTreeAnalysisContext context)
    {
        // Generators disable every warning in their own output; the gates still read that code.
        if (context.Tree.FilePath.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)) return;
        var pragmas = context.Tree.GetRoot(context.CancellationToken)
            .DescendantTrivia(descendIntoTrivia: false)
            .Where(trivia => trivia.IsKind(SyntaxKind.PragmaWarningDirectiveTrivia))
            .Select(trivia => (PragmaWarningDirectiveTriviaSyntax)trivia.GetStructure()!)
            .ToArray();
        for (var index = 0; index < pragmas.Length; index++)
        {
            var pragma = pragmas[index];
            if (!pragma.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword)) continue;
            if (pragma.ErrorCodes.Count == 0)
            {
                Report("a disable without rule ids covers the threading gates too; name the rules");
                continue;
            }
            foreach (var id in pragma.ErrorCodes.Select(code => code.ToString().Trim()).Where(id => Gates.Contains(id, StringComparer.OrdinalIgnoreCase)))
            {
                var comment = pragma.DescendantTrivia(descendIntoTrivia: true).FirstOrDefault(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia));
                if (comment.ToString().TrimStart('/').Trim().Length == 0)
                    Report("the disable of " + id + " states no reason; write it as a comment on the same line");
                var restore = pragmas.Skip(index + 1).FirstOrDefault(other => other.DisableOrRestoreKeyword.IsKind(SyntaxKind.RestoreKeyword)
                    && other.ErrorCodes.Any(code => string.Equals(code.ToString().Trim(), id, StringComparison.OrdinalIgnoreCase)));
                if (restore is null || Line(restore) - Line(pragma) > Span)
                    Report("the disable of " + id + " must be restored by name within " + Span + " lines, around the one site it allows");
            }

            void Report(string problem) => context.ReportDiagnostic(Diagnostic.Create(Rules.Allowlist, pragma.GetLocation(), problem));
        }

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line;
    }

    private static void Suppression(SyntaxNodeAnalysisContext context)
    {
        var attribute = (AttributeSyntax)context.Node;
        // The compiler honors both attributes the same way.
        if (context.SemanticModel.GetSymbolInfo(attribute, context.CancellationToken).Symbol?.ContainingType.ToDisplayString()
            is not ("System.Diagnostics.CodeAnalysis.SuppressMessageAttribute" or "System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessageAttribute")
            || attribute.ArgumentList is not { } list) return;
        string? check = null, justification = null, scope = null, target = null;
        var position = 0;
        foreach (var argument in list.Arguments)
        {
            var value = context.SemanticModel.GetConstantValue(argument.Expression, context.CancellationToken).Value as string;
            if (argument.NameEquals?.Name.Identifier.ValueText is { } name)
            {
                if (name == "Justification") justification = value;
                else if (name == "Scope") scope = value;
                else if (name == "Target") target = value;
            }
            else if (argument.NameColon?.Name.Identifier.ValueText == "checkId" || argument.NameColon is null && position == 1) check = value;
            position++;
        }
        var id = check?.Split(':')[0].Trim();
        if (id is null || !Gates.Contains(id, StringComparer.OrdinalIgnoreCase)) return;
        if (string.IsNullOrWhiteSpace(justification)) Report("the suppression of " + id + " states no reason; set Justification");
        if (attribute.Parent is not AttributeListSyntax owner) return;
        if (owner.Target?.Identifier.Kind() is SyntaxKind.AssemblyKeyword or SyntaxKind.ModuleKeyword)
        {
            var named = target is null ? ImmutableArray<ISymbol>.Empty : DocumentationCommentId.GetSymbolsForDeclarationId(target.TrimStart('~'), context.Compilation);
            if (!string.Equals(scope, "member", StringComparison.OrdinalIgnoreCase) || named.IsEmpty || named.Any(symbol => symbol is INamespaceOrTypeSymbol))
                Report("the suppression of " + id + " must have Scope = \"member\" and a Target that names one existing member");
        }
        else if (owner.Parent is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax)
        {
            Report("the suppression of " + id + " covers a whole type; allow the member");
        }

        void Report(string problem) => context.ReportDiagnostic(Diagnostic.Create(Rules.Allowlist, attribute.GetLocation(), problem));
    }

    // NoWarn, WarningsNotAsErrors, an .editorconfig line or a missing globalconfig would each leave a green build.
    private static void Settings(CompilationAnalysisContext context)
    {
        var provider = context.Compilation.Options.SyntaxTreeOptionsProvider;
        foreach (var id in Gates)
        {
            if (context.Compilation.Options.SpecificDiagnosticOptions.TryGetValue(id, out var set) && set is not (ReportDiagnostic.Error or ReportDiagnostic.Default))
                Report(id + " is set to " + set + " by the project (NoWarn or WarningsNotAsErrors)");
            if (provider is null || !provider.TryGetGlobalDiagnosticValue(id, context.CancellationToken, out var global) || global != ReportDiagnostic.Error)
            {
                Report(id + " is not an error in Threading.globalconfig");
                continue;
            }
            foreach (var tree in context.Compilation.SyntaxTrees)
            {
                if (!provider.TryGetDiagnosticValue(tree, id, context.CancellationToken, out var local) || local == ReportDiagnostic.Error) continue;
                Report(id + " is set to " + local + " for " + Path.GetFileName(tree.FilePath) + " (.editorconfig)");
                break;
            }
        }
        if (!context.Options.AdditionalFiles.Any(Banned)) Report(BannedFile + " is not among the project's additional files");

        void Report(string problem) => context.ReportDiagnostic(Diagnostic.Create(Rules.TurnedOff, Location.None, problem));
    }

    // BannedApiAnalyzers ignores an entry that resolves to nothing, so a typo would lift a ban without a word.
    private static void BannedSymbols(CompilationAnalysisContext context)
    {
        // Older frameworks (the netstandard compiler components) lack many of the overloads; every .NET build has them all.
        if (context.Compilation.GetTypeByMetadataName("System.Threading.Lock") is null) return;
        foreach (var file in context.Options.AdditionalFiles.Where(Banned))
        {
            if (file.GetText(context.CancellationToken) is not { } text) continue;
            foreach (var line in text.Lines)
            {
                var entry = line.ToString().Split(';')[0].Trim();
                if (entry.Length == 0 || entry.StartsWith("//", StringComparison.Ordinal)
                    || !DocumentationCommentId.GetSymbolsForDeclarationId(entry, context.Compilation).IsEmpty) continue;
                context.ReportDiagnostic(Diagnostic.Create(Rules.Unresolved,
                    Location.Create(file.Path, line.Span, text.Lines.GetLinePositionSpan(line.Span)), entry));
            }
        }
    }

    private static bool Banned(AdditionalText file) => Path.GetFileName(file.Path) == BannedFile;
}