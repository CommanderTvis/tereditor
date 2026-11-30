using System.Collections.Immutable;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tereditor.Analyzers;

/// <summary>
/// TDT001: an async method, local function or lambda that returns void has an event handler's signature. Nothing can await
/// any other one, so its caller cannot order it, cancel it or see it fail.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AsyncVoidAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rules.AsyncVoid);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(Method, SymbolKind.Method);
        context.RegisterSyntaxNodeAction(LocalFunction, SyntaxKind.LocalFunctionStatement);
        context.RegisterSyntaxNodeAction(Lambda, SyntaxKind.SimpleLambdaExpression, SyntaxKind.ParenthesizedLambdaExpression, SyntaxKind.AnonymousMethodExpression);
    }

    private static void Method(SymbolAnalysisContext context)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (!method.IsAsync || !method.ReturnsVoid || Handler(method.Parameters, byName: true) || FrameworkCallback(method)) return;
        context.ReportDiagnostic(Diagnostic.Create(Rules.AsyncVoid, method.Locations[0], method.Name));
    }

    private static void LocalFunction(SyntaxNodeAnalysisContext context)
    {
        var syntax = (LocalFunctionStatementSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(syntax, context.CancellationToken) is not IMethodSymbol { IsAsync: true, ReturnsVoid: true } function
            || Handler(function.Parameters, byName: true)) return;
        context.ReportDiagnostic(Diagnostic.Create(Rules.AsyncVoid, syntax.Identifier.GetLocation(), function.Name));
    }

    // A lambda is judged by the delegate it becomes, which is what decides whether anything can await it.
    private static void Lambda(SyntaxNodeAnalysisContext context)
    {
        var syntax = (AnonymousFunctionExpressionSyntax)context.Node;
        if (context.SemanticModel.GetSymbolInfo(syntax, context.CancellationToken).Symbol is not IMethodSymbol { IsAsync: true, ReturnsVoid: true }) return;
        if (context.SemanticModel.GetTypeInfo(syntax, context.CancellationToken).ConvertedType is INamedTypeSymbol { DelegateInvokeMethod: { } invoke } type
            && (Handler(invoke.Parameters, byName: false) || type.OriginalDefinition.ToDisplayString() == "System.EventHandler<TEventArgs>")) return;
        context.ReportDiagnostic(Diagnostic.Create(Rules.AsyncVoid, syntax.AsyncKeyword.GetLocation(), "lambda"));
    }

    /// <summary>(object sender, e): the second parameter is event data, or a declaration names the first one sender.</summary>
    private static bool Handler(ImmutableArray<IParameterSymbol> parameters, bool byName) =>
        parameters.Length == 2 && parameters.All(parameter => parameter.RefKind == RefKind.None)
        && parameters[0].Type.SpecialType == SpecialType.System_Object
        && (EventData(parameters[1].Type) || byName && parameters[0].Name == "sender");

    /// <summary>A framework void member that hands over event data, such as OnClick(RoutedEventArgs): its signature is not ours.</summary>
    private static bool FrameworkCallback(IMethodSymbol method)
    {
        var declared = method.OverriddenMethod;
        while (declared?.OverriddenMethod is { } next) declared = next;
        declared ??= method.ExplicitInterfaceImplementations.FirstOrDefault();
        return declared is { Parameters.Length: 1 } && declared.DeclaringSyntaxReferences.IsEmpty && EventData(declared.Parameters[0].Type);
    }

    private static bool EventData(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol parameter) return parameter.ConstraintTypes.Any(EventData);
        for (ITypeSymbol? at = type; at is not null; at = at.BaseType)
            if (at.ToDisplayString() == "System.EventArgs") return true;
        return false;
    }
}