using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpHDL.Generators;

/// <summary>
/// Incremental Roslyn source generator and compile-time hardware validator for
/// <c>[RtlStruct]</c>, <c>[RtlSignature]</c>, and <c>[RtlCsrBank]</c> types.
/// Reports IDE diagnostics (<c>SHDL001</c>-<c>SHDL004</c>) before elaboration.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class RtlSourceGenerator : IIncrementalGenerator
{
    private const string RtlStructFullName = "SharpHDL.Core.Rtl.RtlStructAttribute";
    private const string RtlFieldFullName = "SharpHDL.Core.Rtl.RtlFieldAttribute";
    private const string RtlSignatureFullName = "SharpHDL.Core.Rtl.RtlSignatureAttribute";
    private const string RtlPortFullName = "SharpHDL.Core.Rtl.RtlPortAttribute";
    private const string RtlCsrBankFullName = "SharpHDL.Core.Rtl.RtlCsrBankAttribute";
    private const string RtlCsrFieldFullName = "SharpHDL.Core.Rtl.RtlCsrFieldAttribute";
    private const string RtlUnionFullName = "SharpHDL.Core.Rtl.RtlUnionAttribute";
    private const string RtlVariantFullName = "SharpHDL.Core.Rtl.RtlVariantAttribute";

    public static readonly DiagnosticDescriptor DuplicateMemberDiagnostic = new(
        id: "SHDL001",
        title: "Duplicate RTL member name",
        messageFormat: "RTL type '{0}' declares duplicate member '{1}'",
        category: "SharpHDL.Rtl",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor InvalidWidthDiagnostic = new(
        id: "SHDL002",
        title: "Invalid RTL bit width",
        messageFormat: "RTL member '{0}.{1}' has invalid bit width {2} (expected 1..4096)",
        category: "SharpHDL.Rtl",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateCsrAddressDiagnostic = new(
        id: "SHDL003",
        title: "Duplicate CSR register address",
        messageFormat: "CSR bank '{0}' maps multiple registers to address 0x{1:X2}",
        category: "SharpHDL.Rtl",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MustBePartialDiagnostic = new(
        id: "SHDL004",
        title: "RTL generated type must be partial",
        messageFormat: "Type '{0}' annotated with an RTL generator attribute must be declared 'partial'",
        category: "SharpHDL.Rtl",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var structs = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                RtlStructFullName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => ExtractStructSpec(ctx))
            .Where(static s => s is not null);

        context.RegisterSourceOutput(structs, static (spc, spec) =>
        {
            if (spec is not null) EmitStruct(spc, spec);
        });

        var signatures = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                RtlSignatureFullName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => ExtractSignatureSpec(ctx))
            .Where(static s => s is not null);

        context.RegisterSourceOutput(signatures, static (spc, spec) =>
        {
            if (spec is not null) EmitSignature(spc, spec);
        });

        var csrs = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                RtlCsrBankFullName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => ExtractCsrBankSpec(ctx))
            .Where(static s => s is not null);

        context.RegisterSourceOutput(csrs, static (spc, spec) =>
        {
            if (spec is not null) EmitCsrBank(spc, spec);
        });

        var unions = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                RtlUnionFullName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => ExtractUnionSpec(ctx))
            .Where(static s => s is not null);

        context.RegisterSourceOutput(unions, static (spc, spec) =>
        {
            if (spec is not null) EmitUnion(spc, spec);
        });
    }

    private sealed class FieldSpec(string name, int width, bool signed)
    {
        public string Name { get; } = name;
        public int Width { get; } = width;
        public bool Signed { get; } = signed;
    }

    private sealed class PortSpec(string name, int directionValue, int width, bool signed)
    {
        public string Name { get; } = name;
        public int DirectionValue { get; } = directionValue;
        public int Width { get; } = width;
        public bool Signed { get; } = signed;
    }

    private sealed class CsrFieldSpec(string name, uint address, uint resetValue, int accessValue, uint mask)
    {
        public string Name { get; } = name;
        public uint Address { get; } = address;
        public uint ResetValue { get; } = resetValue;
        public int AccessValue { get; } = accessValue;
        public uint Mask { get; } = mask;
    }

    private sealed class TypeEnvelope(string ns, ImmutableArray<string> containingTypes, string name, string hintName, bool isPartial, Location location)
    {
        public string Namespace { get; } = ns;
        public ImmutableArray<string> ContainingTypes { get; } = containingTypes;
        public string Name { get; } = name;
        public string HintName { get; } = hintName;
        public bool IsPartial { get; } = isPartial;
        public Location Location { get; } = location;
    }

    private sealed class StructSpec(TypeEnvelope type, ImmutableArray<FieldSpec> fields)
    {
        public TypeEnvelope Type { get; } = type;
        public ImmutableArray<FieldSpec> Fields { get; } = fields;
    }

    private sealed class SignatureSpec(TypeEnvelope type, ImmutableArray<PortSpec> ports)
    {
        public TypeEnvelope Type { get; } = type;
        public ImmutableArray<PortSpec> Ports { get; } = ports;
    }

    private sealed class CsrBankSpec(TypeEnvelope type, int addressWidth, ImmutableArray<CsrFieldSpec> fields)
    {
        public TypeEnvelope Type { get; } = type;
        public int AddressWidth { get; } = addressWidth;
        public ImmutableArray<CsrFieldSpec> Fields { get; } = fields;
    }

    private static TypeEnvelope BuildEnvelope(INamedTypeSymbol symbol, ClassDeclarationSyntax syntax)
    {
        string ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? ""
            : symbol.ContainingNamespace.ToDisplayString();
        var parents = new List<string>();
        var cur = symbol.ContainingType;
        while (cur is not null)
        {
            parents.Insert(0, cur.Name);
            cur = cur.ContainingType;
        }
        var hintParts = new List<string>();
        if (!string.IsNullOrEmpty(ns)) hintParts.Add(ns);
        hintParts.AddRange(parents);
        hintParts.Add(symbol.Name);
        bool isPartial = syntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword));
        return new TypeEnvelope(ns, parents.ToImmutableArray(), symbol.Name, string.Join("_", hintParts), isPartial, syntax.Identifier.GetLocation());
    }

    private static StructSpec? ExtractStructSpec(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol || ctx.TargetNode is not ClassDeclarationSyntax syntax) return null;
        var fields = ImmutableArray.CreateBuilder<FieldSpec>();
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != RtlFieldFullName) continue;
            if (attr.ConstructorArguments.Length < 2) continue;
            var name = attr.ConstructorArguments[0].Value as string;
            if (string.IsNullOrWhiteSpace(name)) continue;
            int width = attr.ConstructorArguments[1].Value is int w ? w : 0;
            bool signed = false;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "Signed" && named.Value.Value is bool s)
                    signed = s;
            }
            fields.Add(new FieldSpec(name!, width, signed));
        }
        return new StructSpec(BuildEnvelope(symbol, syntax), fields.ToImmutable());
    }

    private static SignatureSpec? ExtractSignatureSpec(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol || ctx.TargetNode is not ClassDeclarationSyntax syntax) return null;
        var ports = ImmutableArray.CreateBuilder<PortSpec>();
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != RtlPortFullName) continue;
            if (attr.ConstructorArguments.Length < 3) continue;
            var name = attr.ConstructorArguments[0].Value as string;
            if (string.IsNullOrWhiteSpace(name)) continue;
            int dir = attr.ConstructorArguments[1].Value is int d ? d : 0;
            int width = attr.ConstructorArguments[2].Value is int w ? w : 0;
            bool signed = false;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "Signed" && named.Value.Value is bool s)
                    signed = s;
            }
            ports.Add(new PortSpec(name!, dir, width, signed));
        }
        return new SignatureSpec(BuildEnvelope(symbol, syntax), ports.ToImmutable());
    }

    private static CsrBankSpec? ExtractCsrBankSpec(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol || ctx.TargetNode is not ClassDeclarationSyntax syntax) return null;
        int addrWidth = 8;
        var fields = ImmutableArray.CreateBuilder<CsrFieldSpec>();
        foreach (var attr in symbol.GetAttributes())
        {
            var fullName = attr.AttributeClass?.ToDisplayString();
            if (fullName == RtlCsrBankFullName)
            {
                foreach (var named in attr.NamedArguments)
                {
                    if (named.Key == "AddressWidth" && named.Value.Value is int aw)
                        addrWidth = aw;
                }
            }
            else if (fullName == RtlCsrFieldFullName && attr.ConstructorArguments.Length >= 4)
            {
                var name = attr.ConstructorArguments[0].Value as string;
                if (string.IsNullOrWhiteSpace(name)) continue;
                uint addr = Convert.ToUInt32(attr.ConstructorArguments[1].Value, CultureInfo.InvariantCulture);
                uint reset = Convert.ToUInt32(attr.ConstructorArguments[2].Value, CultureInfo.InvariantCulture);
                int access = Convert.ToInt32(attr.ConstructorArguments[3].Value, CultureInfo.InvariantCulture);
                uint mask = attr.ConstructorArguments.Length >= 5
                    ? Convert.ToUInt32(attr.ConstructorArguments[4].Value, CultureInfo.InvariantCulture)
                    : 0xFFFF_FFFFu;
                fields.Add(new CsrFieldSpec(name!, addr, reset, access, mask));
            }
        }
        return new CsrBankSpec(BuildEnvelope(symbol, syntax), addrWidth, fields.ToImmutable());
    }

    private static void EmitStruct(SourceProductionContext spc, StructSpec spec)
    {
        if (!spec.Type.IsPartial)
        {
            spc.ReportDiagnostic(Diagnostic.Create(MustBePartialDiagnostic, spec.Type.Location, spec.Type.Name));
            return;
        }
        if (spec.Fields.Length == 0) return;

        bool hasError = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in spec.Fields)
        {
            if (!seen.Add(f.Name))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateMemberDiagnostic, spec.Type.Location, spec.Type.Name, f.Name));
                hasError = true;
            }
            if (f.Width is < 1 or > 4096)
            {
                spc.ReportDiagnostic(Diagnostic.Create(InvalidWidthDiagnostic, spec.Type.Location, spec.Type.Name, f.Name, f.Width));
                hasError = true;
            }
        }
        if (hasError) return;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using SharpHDL.Core.Rtl;");
        sb.AppendLine();
        BeginTypeWrapper(sb, spec.Type, out string indent);

        sb.AppendLine($"{indent}partial class {spec.Type.Name}");
        sb.AppendLine($"{indent}{{");
        string inner = indent + "    ";

        sb.AppendLine($"{inner}public static readonly StructLayout Layout = new StructLayout(new (string Name, Shape Shape)[]");
        sb.AppendLine($"{inner}{{");
        foreach (var f in spec.Fields)
        {
            string shapeExpr = f.Signed ? $"Shape.SignedOf({f.Width})" : $"Shape.Unsigned({f.Width})";
            sb.AppendLine($"{inner}    (\"{f.Name}\", {shapeExpr}),");
        }
        sb.AppendLine($"{inner}}});");
        sb.AppendLine();
        int totalStructWidth = spec.Fields.Sum(f => f.Width);
        sb.AppendLine($"{inner}public const int TotalWidth = {totalStructWidth};");
        sb.AppendLine($"{inner}public static readonly (string Name, int Offset, int Width, bool Signed)[] FieldDescriptors = new (string Name, int Offset, int Width, bool Signed)[]");
        sb.AppendLine($"{inner}{{");
        int bitOffset = 0;
        foreach (var f in spec.Fields)
        {
            string signedLit = f.Signed ? "true" : "false";
            sb.AppendLine($"{inner}    (\"{f.Name}\", {bitOffset}, {f.Width}, {signedLit}),");
            bitOffset += f.Width;
        }
        sb.AppendLine($"{inner}}};");
        sb.AppendLine();
        sb.AppendLine($"{inner}public static Shape Shape => Layout.Shape;");
        sb.AppendLine($"{inner}public Value Raw {{ get; }}");
        sb.AppendLine($"{inner}private {spec.Type.Name}(Value raw) => Raw = raw;");
        sb.AppendLine($"{inner}public static {spec.Type.Name} View(Value raw) => new {spec.Type.Name}(raw);");
        sb.AppendLine();

        foreach (var f in spec.Fields)
            sb.AppendLine($"{inner}public Value {f.Name} => Layout.View(Raw)[\"{f.Name}\"];");

        sb.AppendLine();
        string packParams = string.Join(", ", spec.Fields.Select(f => $"Value {ToCamel(f.Name)}"));
        sb.AppendLine($"{inner}public static Value Pack({packParams})");
        sb.AppendLine($"{inner}{{");
        sb.AppendLine($"{inner}    var fields = new System.Collections.Generic.Dictionary<string, Value>(System.StringComparer.Ordinal)");
        sb.AppendLine($"{inner}    {{");
        foreach (var f in spec.Fields)
            sb.AppendLine($"{inner}        [\"{f.Name}\"] = {ToCamel(f.Name)},");
        sb.AppendLine($"{inner}    }};");
        sb.AppendLine($"{inner}    return Layout.Pack(fields);");
        sb.AppendLine($"{inner}}}");
        sb.AppendLine($"{indent}}}");

        EndTypeWrapper(sb, spec.Type);
        spc.AddSource($"{spec.Type.HintName}.RtlStruct.g.cs", sb.ToString());
    }

    private static void EmitSignature(SourceProductionContext spc, SignatureSpec spec)
    {
        if (!spec.Type.IsPartial)
        {
            spc.ReportDiagnostic(Diagnostic.Create(MustBePartialDiagnostic, spec.Type.Location, spec.Type.Name));
            return;
        }
        if (spec.Ports.Length == 0) return;

        bool hasError = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in spec.Ports)
        {
            if (!seen.Add(p.Name))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateMemberDiagnostic, spec.Type.Location, spec.Type.Name, p.Name));
                hasError = true;
            }
            if (p.Width is < 1 or > 4096)
            {
                spc.ReportDiagnostic(Diagnostic.Create(InvalidWidthDiagnostic, spec.Type.Location, spec.Type.Name, p.Name, p.Width));
                hasError = true;
            }
        }
        if (hasError) return;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using SharpHDL.Core.Rtl;");
        sb.AppendLine();
        BeginTypeWrapper(sb, spec.Type, out string indent);

        sb.AppendLine($"{indent}partial class {spec.Type.Name}");
        sb.AppendLine($"{indent}{{");
        string inner = indent + "    ";

        sb.AppendLine($"{inner}public static readonly Signature Signature = new Signature(new SignatureMember[]");
        sb.AppendLine($"{inner}{{");
        foreach (var p in spec.Ports)
        {
            string dirCall = p.DirectionValue == 0 ? "Signature.In" : "Signature.Out";
            string shapeExpr = p.Signed ? $"Shape.SignedOf({p.Width})" : $"Shape.Unsigned({p.Width})";
            sb.AppendLine($"{inner}    {dirCall}(\"{p.Name}\", {shapeExpr}),");
        }
        sb.AppendLine($"{inner}}});");
        sb.AppendLine();
        sb.AppendLine($"{inner}public InterfaceObject Interface {{ get; }}");
        sb.AppendLine($"{inner}private {spec.Type.Name}(InterfaceObject iface) => Interface = iface;");
        sb.AppendLine($"{inner}public static {spec.Type.Name} Create(string? prefix = null) => new {spec.Type.Name}(Signature.Create(prefix));");
        sb.AppendLine($"{inner}public static {spec.Type.Name} CreateFlipped(string? prefix = null) => new {spec.Type.Name}(Signature.Flip().Create(prefix));");
        sb.AppendLine($"{inner}public static implicit operator InterfaceObject({spec.Type.Name} wrapped) => wrapped.Interface;");
        sb.AppendLine();

        foreach (var p in spec.Ports)
            sb.AppendLine($"{inner}public RtlSignal {p.Name} => Interface.Signal(\"{p.Name}\");");

        sb.AppendLine($"{indent}}}");
        EndTypeWrapper(sb, spec.Type);
        spc.AddSource($"{spec.Type.HintName}.RtlSignature.g.cs", sb.ToString());
    }

    private static void EmitCsrBank(SourceProductionContext spc, CsrBankSpec spec)
    {
        if (!spec.Type.IsPartial)
        {
            spc.ReportDiagnostic(Diagnostic.Create(MustBePartialDiagnostic, spec.Type.Location, spec.Type.Name));
            return;
        }
        if (spec.Fields.Length == 0) return;

        bool hasError = false;
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var seenAddrs = new HashSet<uint>();
        foreach (var f in spec.Fields)
        {
            if (!seenNames.Add(f.Name))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateMemberDiagnostic, spec.Type.Location, spec.Type.Name, f.Name));
                hasError = true;
            }
            if (!seenAddrs.Add(f.Address))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateCsrAddressDiagnostic, spec.Type.Location, spec.Type.Name, f.Address));
                hasError = true;
            }
        }
        if (hasError) return;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using SharpHDL.Core.Rtl;");
        sb.AppendLine();
        BeginTypeWrapper(sb, spec.Type, out string indent);

        sb.AppendLine($"{indent}partial class {spec.Type.Name}");
        sb.AppendLine($"{indent}{{");
        string inner = indent + "    ";

        sb.AppendLine($"{inner}public static readonly CsrSpec[] Specs = new CsrSpec[]");
        sb.AppendLine($"{inner}{{");
        foreach (var f in spec.Fields)
        {
            string accessEnum = f.AccessValue switch
            {
                0 => "CsrAccess.RW",
                1 => "CsrAccess.RO",
                2 => "CsrAccess.W1C",
                3 => "CsrAccess.W1S",
                4 => "CsrAccess.WO",
                _ => "CsrAccess.RW"
            };
            sb.AppendLine($"{inner}    new CsrSpec(\"{f.Name}\", 0x{f.Address:X2}u, 0x{f.ResetValue:X8}u, {accessEnum}, 0x{f.Mask:X8}u),");
        }
        sb.AppendLine($"{inner}}};");
        sb.AppendLine();
        sb.AppendLine($"{inner}public CsrRegisterBank Bank {{ get; }}");
        sb.AppendLine($"{inner}public {spec.Type.Name}(string domain = \"sync\", string? prefix = null) => Bank = new CsrRegisterBank(Specs, {spec.AddressWidth}, domain, prefix);");
        sb.AppendLine($"{inner}public static implicit operator CsrRegisterBank({spec.Type.Name} wrapped) => wrapped.Bank;");
        sb.AppendLine($"{inner}public string EmitRegCheckCsv() => Bank.EmitRegCheckCsv();");
        sb.AppendLine($"{inner}public string EmitSystemRdl(string mapName = \"{spec.Type.Name}\") => Bank.EmitSystemRdl(mapName);");
        sb.AppendLine($"{inner}public string EmitCHeader(string prefix = \"{spec.Type.Name}\") => Bank.EmitCHeader(prefix);");
        sb.AppendLine();

        foreach (var f in spec.Fields)
            sb.AppendLine($"{inner}public RtlSignal {f.Name} => Bank.Reg(\"{f.Name}\");");

        sb.AppendLine($"{indent}}}");
        EndTypeWrapper(sb, spec.Type);
        spc.AddSource($"{spec.Type.HintName}.RtlCsrBank.g.cs", sb.ToString());
    }

    private sealed class VariantSpec(string name, int payloadWidth, bool signed)
    {
        public string Name { get; } = name;
        public int PayloadWidth { get; } = payloadWidth;
        public bool Signed { get; } = signed;
    }

    private sealed class UnionSpec(TypeEnvelope type, ImmutableArray<VariantSpec> variants)
    {
        public TypeEnvelope Type { get; } = type;
        public ImmutableArray<VariantSpec> Variants { get; } = variants;
    }

    private static UnionSpec? ExtractUnionSpec(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol || ctx.TargetNode is not ClassDeclarationSyntax syntax) return null;
        var variants = ImmutableArray.CreateBuilder<VariantSpec>();
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != RtlVariantFullName) continue;
            if (attr.ConstructorArguments.Length < 1) continue;
            var name = attr.ConstructorArguments[0].Value as string;
            if (string.IsNullOrWhiteSpace(name)) continue;
            int payloadWidth = attr.ConstructorArguments.Length >= 2 && attr.ConstructorArguments[1].Value is int pw ? pw : 0;
            bool signed = false;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "Signed" && named.Value.Value is bool s)
                    signed = s;
            }
            variants.Add(new VariantSpec(name!, payloadWidth, signed));
        }
        return new UnionSpec(BuildEnvelope(symbol, syntax), variants.ToImmutable());
    }

    private static void EmitUnion(SourceProductionContext spc, UnionSpec spec)
    {
        if (!spec.Type.IsPartial)
        {
            spc.ReportDiagnostic(Diagnostic.Create(MustBePartialDiagnostic, spec.Type.Location, spec.Type.Name));
            return;
        }
        if (spec.Variants.Length == 0) return;

        bool hasError = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int maxPayload = 0;
        foreach (var v in spec.Variants)
        {
            if (!seen.Add(v.Name))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateMemberDiagnostic, spec.Type.Location, spec.Type.Name, v.Name));
                hasError = true;
            }
            if (v.PayloadWidth is < 0 or > 4096)
            {
                spc.ReportDiagnostic(Diagnostic.Create(InvalidWidthDiagnostic, spec.Type.Location, spec.Type.Name, v.Name, v.PayloadWidth));
                hasError = true;
            }
            if (v.PayloadWidth > maxPayload) maxPayload = v.PayloadWidth;
        }
        if (hasError) return;

        int tagWidth = 1;
        while ((1 << tagWidth) < spec.Variants.Length) tagWidth++;
        int totalWidth = tagWidth + maxPayload;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using SharpHDL.Core.Rtl;");
        sb.AppendLine();
        BeginTypeWrapper(sb, spec.Type, out string indent);

        sb.AppendLine($"{indent}partial class {spec.Type.Name}");
        sb.AppendLine($"{indent}{{");
        string inner = indent + "    ";

        sb.AppendLine($"{inner}public const int TagWidth = {tagWidth};");
        sb.AppendLine($"{inner}public const int PayloadWidth = {maxPayload};");
        sb.AppendLine($"{inner}public const int TotalWidth = {totalWidth};");
        sb.AppendLine($"{inner}public static Shape Shape => Shape.Unsigned(TotalWidth);");
        sb.AppendLine();
        sb.AppendLine($"{inner}public static readonly (string Name, int Tag, int PayloadWidth, bool Signed)[] VariantDescriptors = new (string Name, int Tag, int PayloadWidth, bool Signed)[]");
        sb.AppendLine($"{inner}{{");
        for (int i = 0; i < spec.Variants.Length; i++)
        {
            var v = spec.Variants[i];
            string signedLit = v.Signed ? "true" : "false";
            sb.AppendLine($"{inner}    (\"{v.Name}\", {i}, {v.PayloadWidth}, {signedLit}),");
        }
        sb.AppendLine($"{inner}}};");
        sb.AppendLine();

        sb.AppendLine($"{inner}public enum VariantTag");
        sb.AppendLine($"{inner}{{");
        for (int i = 0; i < spec.Variants.Length; i++)
            sb.AppendLine($"{inner}    {spec.Variants[i].Name} = {i},");
        sb.AppendLine($"{inner}}}");
        sb.AppendLine();

        sb.AppendLine($"{inner}public Value Raw {{ get; }}");
        sb.AppendLine($"{inner}private {spec.Type.Name}(Value raw) => Raw = raw;");
        sb.AppendLine($"{inner}public static {spec.Type.Name} View(Value raw) => new {spec.Type.Name}(raw);");
        sb.AppendLine($"{inner}public Value Tag => Raw[0..TagWidth];");
        if (maxPayload > 0)
            sb.AppendLine($"{inner}public Value PayloadBits => Raw[TagWidth..TotalWidth];");
        sb.AppendLine();

        for (int i = 0; i < spec.Variants.Length; i++)
        {
            var v = spec.Variants[i];
            sb.AppendLine($"{inner}public Value Is{v.Name} => Tag.Eq({i});");
            if (v.PayloadWidth == 0)
            {
                if (maxPayload == 0)
                    sb.AppendLine($"{inner}public static Value Create{v.Name}() => Const.Unsigned({i}, TagWidth);");
                else
                    sb.AppendLine($"{inner}public static Value Create{v.Name}() => Value.Cat(Const.Unsigned({i}, TagWidth), Const.Unsigned(0, PayloadWidth));");
            }
            else
            {
                string payloadSlice = $"PayloadBits[0..{v.PayloadWidth}]" + (v.Signed ? ".AsSigned()" : "");
                sb.AppendLine($"{inner}public Value {v.Name}Payload => {payloadSlice};");
                sb.AppendLine($"{inner}public static Value Create{v.Name}(Value payload) => Value.Cat(Const.Unsigned({i}, TagWidth), payload.Resize(Shape.Unsigned(PayloadWidth)));");
            }
        }
        sb.AppendLine();

        // Compile-time exhaustive Match method requiring a handler for every variant.
        var matchParams = new List<string> { "RtlModule module" };
        for (int i = 0; i < spec.Variants.Length; i++)
        {
            var v = spec.Variants[i];
            matchParams.Add(v.PayloadWidth == 0 ? $"Action on{v.Name}" : $"Action<Value> on{v.Name}");
        }
        sb.AppendLine($"{inner}public void Match({string.Join(", ", matchParams)})");
        sb.AppendLine($"{inner}{{");
        sb.AppendLine($"{inner}    module.Switch(Tag, sw =>");
        sb.AppendLine($"{inner}    {{");
        for (int i = 0; i < spec.Variants.Length; i++)
        {
            var v = spec.Variants[i];
            if (v.PayloadWidth == 0)
                sb.AppendLine($"{inner}        sw.Case({i}, on{v.Name});");
            else
                sb.AppendLine($"{inner}        sw.Case({i}, () => on{v.Name}({v.Name}Payload));");
        }
        sb.AppendLine($"{inner}    }});");
        sb.AppendLine($"{inner}}}");
        sb.AppendLine();

        // GTKWave / Surfer enum translation filter map for tagged waveforms.
        sb.AppendLine($"{inner}public static string EmitWaveformEnumFilter()");
        sb.AppendLine($"{inner}{{");
        var filterLines = new List<string>();
        for (int i = 0; i < spec.Variants.Length; i++)
        {
            string bin = Convert.ToString(i, 2).PadLeft(tagWidth, '0');
            filterLines.Add($"{bin} {spec.Variants[i].Name}");
        }
        string literal = string.Join("\\n", filterLines);
        sb.AppendLine($"{inner}    return \"{literal}\\n\";");
        sb.AppendLine($"{inner}}}");

        sb.AppendLine($"{indent}}}");
        EndTypeWrapper(sb, spec.Type);
        spc.AddSource($"{spec.Type.HintName}.RtlUnion.g.cs", sb.ToString());
    }

    private static void BeginTypeWrapper(StringBuilder sb, TypeEnvelope type, out string indent)
    {
        int depth = 0;
        if (!string.IsNullOrEmpty(type.Namespace))
        {
            sb.AppendLine($"namespace {type.Namespace}");
            sb.AppendLine("{");
            depth++;
        }
        foreach (var parent in type.ContainingTypes)
        {
            string pad = new string(' ', depth * 4);
            sb.AppendLine($"{pad}partial class {parent}");
            sb.AppendLine($"{pad}{{");
            depth++;
        }
        indent = new string(' ', depth * 4);
    }

    private static void EndTypeWrapper(StringBuilder sb, TypeEnvelope type)
    {
        int depth = type.ContainingTypes.Length + (string.IsNullOrEmpty(type.Namespace) ? 0 : 1);
        for (int i = depth - 1; i >= 0; i--)
            sb.AppendLine($"{new string(' ', i * 4)}}}");
    }

    private static string ToCamel(string name) =>
        string.IsNullOrEmpty(name) ? "v" : char.ToLowerInvariant(name[0]) + name.Substring(1);
}
