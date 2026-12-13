using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SharpHDL.Generators;

/// <summary>
/// Compile-time Roslyn static hardware analyzer for SharpHDL RTL modules.
/// Enforces Rust/RHDL/Spade-class static safety checks directly in the C# compiler and IDE:
/// <list type="bullet">
///   <item><c>SHDL101</c>: Cross-clock-domain assignment or signal mixing without an explicit CDC primitive.</item>
///   <item><c>SHDL102</c>: Silent bitwidth truncation when assigning a wider signal or constant to a narrower target.</item>
///   <item><c>SHDL103</c>: Multi-domain driver conflict (same <c>RtlSignal</c> driven in more than one domain).</item>
///   <item><c>SHDL104</c>: Unchecked cross-domain escape hatch (<c>UnsafeCrossUnchecked&lt;TTarget&gt;</c>).</item>
///   <item><c>SHDL105</c>: Invalid constant RTL signal, constant, or shape bitwidth (&lt; 1 or &gt; 4096).</item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RtlStaticAnalyzer : DiagnosticAnalyzer
{
    private const string ClockDomainAttrFullName = "SharpHDL.Core.Rtl.ClockDomainAttribute";
    private const string DomainAssignerFullName = "SharpHDL.Core.Rtl.DomainAssigner";
    private const string RtlSignalFullName = "SharpHDL.Core.Rtl.RtlSignal";
    private const string ShapeFullName = "SharpHDL.Core.Rtl.Shape";
    private const string ConstFullName = "SharpHDL.Core.Rtl.Const";

    public static readonly DiagnosticDescriptor CrossDomainMixingDiagnostic = new(
        id: "SHDL101",
        title: "Cross-clock-domain signal mixing",
        messageFormat: "Signal '{0}' belongs to clock domain '{1}' and cannot be used directly in domain '{2}' without an explicit CDC synchronizer",
        category: "SharpHDL.Cdc",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor SilentWidthTruncationDiagnostic = new(
        id: "SHDL102",
        title: "Silent RTL bitwidth truncation",
        messageFormat: "Assigning {0}-bit expression to {1}-bit signal '{2}' silently truncates upper bits; use .Resize(...) or an explicit bit slice",
        category: "SharpHDL.Width",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MultiDomainDriverDiagnostic = new(
        id: "SHDL103",
        title: "Multi-domain signal driver conflict",
        messageFormat: "Signal '{0}' is driven in multiple domains ('{1}' and '{2}')",
        category: "SharpHDL.Driver",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UntypedDomainEscapeDiagnostic = new(
        id: "SHDL104",
        title: "Unchecked cross-domain escape hatch",
        messageFormat: "Calling UnsafeCrossUnchecked<{0}>() on '{1}' bypasses compile-time CDC domain safety; use CrossViaSynchronizer<{0}>() or explicitly suppress after CDC review",
        category: "SharpHDL.Cdc",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidSignalWidthDiagnostic = new(
        id: "SHDL105",
        title: "Invalid RTL signal or shape bitwidth",
        messageFormat: "RTL width {0} in '{1}' is outside the valid range 1..4096",
        category: "SharpHDL.Width",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(
            CrossDomainMixingDiagnostic,
            SilentWidthTruncationDiagnostic,
            MultiDomainDriverDiagnostic,
            UntypedDomainEscapeDiagnostic,
            InvalidSignalWidthDiagnostic);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCodeBlockAction(AnalyzeCodeBlock);
    }

    private static void AnalyzeCodeBlock(CodeBlockAnalysisContext context)
    {
        var root = context.CodeBlock;
        var model = context.SemanticModel;

        // Track locally inferred constant widths for RtlSignal declarations (e.g. RtlSignal.Unsigned(8, ...), RtlSignal.Bit(...)).
        var knownWidths = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        // Track driver domains per signal symbol within this code block to detect SHDL103.
        var driverDomains = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);

        foreach (var declarator in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (declarator.Initializer?.Value is null) continue;
            var sym = model.GetDeclaredSymbol(declarator, context.CancellationToken);
            if (sym is null) continue;
            int? w = TryInferWidthFromInitializer(declarator.Initializer.Value, model, context.CancellationToken);
            if (w is int width)
                knownWidths[sym] = width;
        }

        // Also inspect field/property initializers on the containing type if available.
        if (context.OwningSymbol?.ContainingType is INamedTypeSymbol containingType)
        {
            foreach (var member in containingType.GetMembers())
            {
                foreach (var syntaxRef in member.DeclaringSyntaxReferences)
                {
                    var node = syntaxRef.GetSyntax(context.CancellationToken);
                    ExpressionSyntax? initExpr = node switch
                    {
                        VariableDeclaratorSyntax vd => vd.Initializer?.Value,
                        PropertyDeclarationSyntax pd => pd.Initializer?.Value,
                        _ => null
                    };
                    if (initExpr is null || initExpr.SyntaxTree != model.SyntaxTree) continue;
                    int? w = TryInferWidthFromInitializer(initExpr, model, context.CancellationToken);
                    if (w is int width)
                        knownWidths[member] = width;
                }
            }
        }

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (model.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method)
                continue;

            string? containingNs = method.ContainingType?.ContainingNamespace?.ToDisplayString();
            string? containingFull = method.ContainingType?.ToDisplayString();

            // SHDL104: Unchecked phantom clock-domain escape hatch.
            if (method.Name == "UnsafeCrossUnchecked" &&
                method.ContainingType?.Name == "DomainSignal" &&
                containingNs == "SharpHDL.Core.Rtl")
            {
                string targetTypeName = method.TypeArguments.FirstOrDefault()?.Name ?? "?";
                string receiverText = invocation.Expression is MemberAccessExpressionSyntax escapeMa
                    ? escapeMa.Expression.ToString()
                    : invocation.Expression.ToString();
                context.ReportDiagnostic(Diagnostic.Create(
                    UntypedDomainEscapeDiagnostic,
                    invocation.GetLocation(),
                    targetTypeName,
                    receiverText));
            }

            // SHDL105: Constant signal/shape/Const bitwidth outside 1..4096.
            if (method.Name is "Unsigned" or "SignedOf")
            {
                ExpressionSyntax? widthExpr = null;
                if ((containingFull == RtlSignalFullName ||
                     containingFull == ShapeFullName ||
                     (method.ContainingType?.Name == "DomainSignal" && containingNs == "SharpHDL.Core.Rtl")) &&
                    invocation.ArgumentList.Arguments.Count >= 1)
                {
                    widthExpr = invocation.ArgumentList.Arguments[0].Expression;
                }
                else if (containingFull == ConstFullName &&
                         invocation.ArgumentList.Arguments.Count >= 2)
                {
                    widthExpr = invocation.ArgumentList.Arguments[1].Expression;
                }

                if (widthExpr is not null)
                {
                    var widthConst = model.GetConstantValue(widthExpr, context.CancellationToken);
                    if (widthConst.HasValue && widthConst.Value is int w && (w < 1 || w > 4096))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            InvalidSignalWidthDiagnostic,
                            widthExpr.GetLocation(),
                            w,
                            invocation.ToString()));
                    }
                }
            }

            if (containingFull != DomainAssignerFullName)
                continue;
            if (method.Name is not ("Assign" or "Drive" or "Next"))
                continue;
            if (invocation.ArgumentList.Arguments.Count < 2)
                continue;

            string? domainName = TryExtractDomainName(invocation.Expression, model, context.CancellationToken);
            var targetExpr = invocation.ArgumentList.Arguments[0].Expression;
            var sourceExpr = invocation.ArgumentList.Arguments[1].Expression;

            var targetSym = model.GetSymbolInfo(targetExpr, context.CancellationToken).Symbol;

            // SHDL103: Multi-domain driver conflict on the same signal symbol.
            if (targetSym is not null && domainName is not null)
            {
                if (driverDomains.TryGetValue(targetSym, out string? existingDomain) &&
                    !string.Equals(existingDomain, domainName, StringComparison.Ordinal))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        MultiDomainDriverDiagnostic,
                        invocation.GetLocation(),
                        targetSym.Name,
                        existingDomain,
                        domainName));
                }
                else
                {
                    driverDomains[targetSym] = domainName;
                }
            }

            // SHDL101: Check [ClockDomain] annotations on target and every referenced signal in source.
            if (domainName is not null && domainName != "comb")
            {
                if (targetSym is not null)
                {
                    string? targetDom = GetClockDomainAttribute(targetSym);
                    if (targetDom is not null && !string.Equals(targetDom, domainName, StringComparison.Ordinal))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            CrossDomainMixingDiagnostic,
                            targetExpr.GetLocation(),
                            targetSym.Name,
                            targetDom,
                            domainName));
                    }
                }

                foreach (var id in sourceExpr.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                {
                    var sym = model.GetSymbolInfo(id, context.CancellationToken).Symbol;
                    if (sym is null) continue;
                    string? srcDom = GetClockDomainAttribute(sym);
                    if (srcDom is not null && !string.Equals(srcDom, domainName, StringComparison.Ordinal))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            CrossDomainMixingDiagnostic,
                            id.GetLocation(),
                            sym.Name,
                            srcDom,
                            domainName));
                    }
                }
            }

            // SHDL102: Check silent bitwidth truncation when target and source widths are statically known.
            if (targetSym is not null && knownWidths.TryGetValue(targetSym, out int targetWidth))
            {
                int? srcWidth = TryInferExpressionWidth(sourceExpr, knownWidths, model, context.CancellationToken);
                if (srcWidth is int sw && sw > targetWidth)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        SilentWidthTruncationDiagnostic,
                        sourceExpr.GetLocation(),
                        sw,
                        targetWidth,
                        targetSym.Name));
                }
            }
        }
    }

    private static string? GetClockDomainAttribute(ISymbol symbol)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() == ClockDomainAttrFullName &&
                attr.ConstructorArguments.Length >= 1 &&
                attr.ConstructorArguments[0].Value is string name)
            {
                return name;
            }
        }
        return null;
    }

    private static string? TryExtractDomainName(ExpressionSyntax callee, SemanticModel model, CancellationToken ct)
    {
        if (callee is not MemberAccessExpressionSyntax ma) return null;
        var recv = ma.Expression;
        if (recv is MemberAccessExpressionSyntax propAccess)
        {
            return propAccess.Name.Identifier.ValueText switch
            {
                "Comb" => "comb",
                "Sync" => "sync",
                _ => null
            };
        }
        if (recv is InvocationExpressionSyntax domCall &&
            domCall.Expression is MemberAccessExpressionSyntax domMa &&
            domMa.Name.Identifier.ValueText == "Domain" &&
            domCall.ArgumentList.Arguments.Count >= 1)
        {
            var c = model.GetConstantValue(domCall.ArgumentList.Arguments[0].Expression, ct);
            if (c.HasValue && c.Value is string s) return s;
        }
        return null;
    }

    private static int? TryInferWidthFromInitializer(ExpressionSyntax expr, SemanticModel model, CancellationToken ct)
    {
        if (expr is InvocationExpressionSyntax inv &&
            model.GetSymbolInfo(inv, ct).Symbol is IMethodSymbol m &&
            m.ContainingType?.ToDisplayString() == RtlSignalFullName)
        {
            if (m.Name == "Bit") return 1;
            if ((m.Name == "Unsigned" || m.Name == "SignedOf") && inv.ArgumentList.Arguments.Count >= 1)
            {
                var c = model.GetConstantValue(inv.ArgumentList.Arguments[0].Expression, ct);
                if (c.HasValue && c.Value is int w) return w;
            }
        }
        return null;
    }

    private static int? TryInferExpressionWidth(
        ExpressionSyntax expr,
        Dictionary<ISymbol, int> knownWidths,
        SemanticModel model,
        CancellationToken ct)
    {
        // Direct identifier referencing a signal with known width.
        if (expr is IdentifierNameSyntax or MemberAccessExpressionSyntax)
        {
            var sym = model.GetSymbolInfo(expr, ct).Symbol;
            if (sym is not null && knownWidths.TryGetValue(sym, out int w))
                return w;
        }

        // Explicit .Resize(...) or slice [...] suppresses truncation warning.
        if (expr is InvocationExpressionSyntax inv && inv.Expression is MemberAccessExpressionSyntax ma)
        {
            if (ma.Name.Identifier.ValueText == "Resize") return null;
            if (ma.Name.Identifier.ValueText == "Slice" && inv.ArgumentList.Arguments.Count == 2)
            {
                var a = model.GetConstantValue(inv.ArgumentList.Arguments[0].Expression, ct);
                var b = model.GetConstantValue(inv.ArgumentList.Arguments[1].Expression, ct);
                if (a.HasValue && b.HasValue && a.Value is int start && b.Value is int stop && stop > start)
                    return stop - start;
            }
            if (ma.Name.Identifier.ValueText == "Unsigned" && inv.ArgumentList.Arguments.Count >= 2)
            {
                var wVal = model.GetConstantValue(inv.ArgumentList.Arguments[1].Expression, ct);
                if (wVal.HasValue && wVal.Value is int cw) return cw;
            }
        }
        if (expr is ElementAccessExpressionSyntax)
            return null;

        // Constant integer literal width check.
        var constVal = model.GetConstantValue(expr, ct);
        if (constVal.HasValue && constVal.Value is int iv && iv > 0)
        {
            int bits = 0;
            uint uv = (uint)iv;
            while (uv != 0) { bits++; uv >>= 1; }
            return bits;
        }
        if (constVal.HasValue && constVal.Value is uint uval && uval > 0)
        {
            int bits = 0;
            while (uval != 0) { bits++; uval >>= 1; }
            return bits;
        }
        if (constVal.HasValue && constVal.Value is long lv && lv > 0)
        {
            int bits = 0;
            ulong ul = (ulong)lv;
            while (ul != 0) { bits++; ul >>= 1; }
            return bits;
        }

        return null;
    }
}
