using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpHDL.Generators;

/// <summary>
/// Incremental Roslyn source generator for <c>[RtlStruct]</c> and <c>[RtlSignature]</c> types,
/// providing compile-time typed field and port accessors over <c>SharpHDL.Core.Rtl</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class RtlSourceGenerator : IIncrementalGenerator
{
    private const string RtlStructFullName = "SharpHDL.Core.Rtl.RtlStructAttribute";
    private const string RtlFieldFullName = "SharpHDL.Core.Rtl.RtlFieldAttribute";
    private const string RtlSignatureFullName = "SharpHDL.Core.Rtl.RtlSignatureAttribute";
    private const string RtlPortFullName = "SharpHDL.Core.Rtl.RtlPortAttribute";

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
    }

    private sealed class FieldSpec
    {
        public FieldSpec(string name, int width, bool signed) { Name = name; Width = width; Signed = signed; }
        public string Name { get; }
        public int Width { get; }
        public bool Signed { get; }
    }

    private sealed class PortSpec
    {
        public PortSpec(string name, int directionValue, int width, bool signed)
        {
            Name = name; DirectionValue = directionValue; Width = width; Signed = signed;
        }
        public string Name { get; }
        public int DirectionValue { get; }
        public int Width { get; }
        public bool Signed { get; }
    }

    private sealed class TypeEnvelope
    {
        public TypeEnvelope(string ns, ImmutableArray<string> containingTypes, string name, string hintName)
        {
            Namespace = ns; ContainingTypes = containingTypes; Name = name; HintName = hintName;
        }
        public string Namespace { get; }
        public ImmutableArray<string> ContainingTypes { get; }
        public string Name { get; }
        public string HintName { get; }
    }

    private sealed class StructSpec
    {
        public StructSpec(TypeEnvelope type, ImmutableArray<FieldSpec> fields) { Type = type; Fields = fields; }
        public TypeEnvelope Type { get; }
        public ImmutableArray<FieldSpec> Fields { get; }
    }

    private sealed class SignatureSpec
    {
        public SignatureSpec(TypeEnvelope type, ImmutableArray<PortSpec> ports) { Type = type; Ports = ports; }
        public TypeEnvelope Type { get; }
        public ImmutableArray<PortSpec> Ports { get; }
    }

    private static TypeEnvelope BuildEnvelope(INamedTypeSymbol symbol)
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
        return new TypeEnvelope(ns, parents.ToImmutableArray(), symbol.Name, string.Join("_", hintParts));
    }

    private static StructSpec? ExtractStructSpec(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol) return null;
        var fields = ImmutableArray.CreateBuilder<FieldSpec>();
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != RtlFieldFullName) continue;
            if (attr.ConstructorArguments.Length < 2) continue;
            string? name = attr.ConstructorArguments[0].Value as string;
            if (string.IsNullOrWhiteSpace(name)) continue;
            int width = attr.ConstructorArguments[1].Value is int w ? w : 1;
            bool signed = false;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "Signed" && named.Value.Value is bool b)
                    signed = b;
            }
            fields.Add(new FieldSpec(name!, width, signed));
        }
        return fields.Count == 0 ? null : new StructSpec(BuildEnvelope(symbol), fields.ToImmutable());
    }

    private static SignatureSpec? ExtractSignatureSpec(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol) return null;
        var ports = ImmutableArray.CreateBuilder<PortSpec>();
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != RtlPortFullName) continue;
            if (attr.ConstructorArguments.Length < 3) continue;
            string? name = attr.ConstructorArguments[0].Value as string;
            if (string.IsNullOrWhiteSpace(name)) continue;
            int dir = attr.ConstructorArguments[1].Value is int d ? d : 0;
            int width = attr.ConstructorArguments[2].Value is int w ? w : 1;
            bool signed = false;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "Signed" && named.Value.Value is bool b)
                    signed = b;
            }
            ports.Add(new PortSpec(name!, dir, width, signed));
        }
        return ports.Count == 0 ? null : new SignatureSpec(BuildEnvelope(symbol), ports.ToImmutable());
    }

    private static void EmitStruct(SourceProductionContext spc, StructSpec spec)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using SharpHDL.Core.Rtl;");
        sb.AppendLine();

        string indent = OpenTypeScope(sb, spec.Type);
        sb.AppendLine($"{indent}partial class {spec.Type.Name}");
        sb.AppendLine($"{indent}{{");
        string inner = indent + "    ";

        sb.AppendLine($"{inner}private readonly StructView _view;");
        sb.AppendLine($"{inner}public Value Raw => _view.Target;");
        sb.AppendLine();
        sb.AppendLine($"{inner}public static StructLayout Layout {{ get; }} = new StructLayout(new (string, Shape)[]");
        sb.AppendLine($"{inner}{{");
        foreach (var f in spec.Fields)
        {
            string shapeExpr = f.Signed ? $"Shape.SignedOf({f.Width})" : $"Shape.Unsigned({f.Width})";
            sb.AppendLine($"{inner}    (\"{f.Name}\", {shapeExpr}),");
        }
        sb.AppendLine($"{inner}}});");
        sb.AppendLine();
        sb.AppendLine($"{inner}public static Shape Shape => Layout.Shape;");
        sb.AppendLine($"{inner}public {spec.Type.Name}(Value raw) => _view = Layout.View(raw);");
        sb.AppendLine($"{inner}public static {spec.Type.Name} View(Value raw) => new {spec.Type.Name}(raw);");
        sb.AppendLine();

        foreach (var f in spec.Fields)
            sb.AppendLine($"{inner}public Value {f.Name} => _view[\"{f.Name}\"];");

        sb.AppendLine();
        var paramList = string.Join(", ", spec.Fields.Select(f => $"Value {ToCamel(f.Name)}"));
        sb.AppendLine($"{inner}public static Value Pack({paramList}) =>");
        sb.AppendLine($"{inner}    Layout.Pack(new Dictionary<string, Value>");
        sb.AppendLine($"{inner}    {{");
        foreach (var f in spec.Fields)
            sb.AppendLine($"{inner}        [\"{f.Name}\"] = {ToCamel(f.Name)},");
        sb.AppendLine($"{inner}    }});");

        sb.AppendLine($"{indent}}}");
        CloseTypeScope(sb, spec.Type);

        spc.AddSource($"{spec.Type.HintName}.RtlStruct.g.cs", sb.ToString());
    }

    private static void EmitSignature(SourceProductionContext spc, SignatureSpec spec)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using SharpHDL.Core.Rtl;");
        sb.AppendLine();

        string indent = OpenTypeScope(sb, spec.Type);
        sb.AppendLine($"{indent}partial class {spec.Type.Name}");
        sb.AppendLine($"{indent}{{");
        string inner = indent + "    ";

        sb.AppendLine($"{inner}public InterfaceObject Raw {{ get; }}");
        sb.AppendLine();
        sb.AppendLine($"{inner}public static Signature Signature {{ get; }} = new Signature(new SignatureMember[]");
        sb.AppendLine($"{inner}{{");
        foreach (var p in spec.Ports)
        {
            string dirMethod = p.DirectionValue == 0 ? "Signature.In" : "Signature.Out";
            string shapeExpr = p.Signed ? $"Shape.SignedOf({p.Width})" : $"Shape.Unsigned({p.Width})";
            sb.AppendLine($"{inner}    {dirMethod}(\"{p.Name}\", {shapeExpr}),");
        }
        sb.AppendLine($"{inner}}});");
        sb.AppendLine();
        sb.AppendLine($"{inner}public {spec.Type.Name}(InterfaceObject raw) => Raw = raw;");
        sb.AppendLine($"{inner}public static {spec.Type.Name} Create(string? prefix = null) => new {spec.Type.Name}(Signature.Create(prefix));");
        sb.AppendLine($"{inner}public static {spec.Type.Name} CreateFlipped(string? prefix = null) => new {spec.Type.Name}(Signature.Flip().Create(prefix));");
        sb.AppendLine($"{inner}public static implicit operator InterfaceObject({spec.Type.Name} typed) => typed.Raw;");
        sb.AppendLine();

        foreach (var p in spec.Ports)
            sb.AppendLine($"{inner}public RtlSignal {p.Name} => Raw.Signal(\"{p.Name}\");");

        sb.AppendLine($"{indent}}}");
        CloseTypeScope(sb, spec.Type);

        spc.AddSource($"{spec.Type.HintName}.RtlSignature.g.cs", sb.ToString());
    }

    private static string OpenTypeScope(StringBuilder sb, TypeEnvelope type)
    {
        string indent = "";
        if (!string.IsNullOrEmpty(type.Namespace))
        {
            sb.AppendLine($"namespace {type.Namespace}");
            sb.AppendLine("{");
            indent += "    ";
        }
        foreach (var parent in type.ContainingTypes)
        {
            sb.AppendLine($"{indent}partial class {parent}");
            sb.AppendLine($"{indent}{{");
            indent += "    ";
        }
        return indent;
    }

    private static void CloseTypeScope(StringBuilder sb, TypeEnvelope type)
    {
        int levels = type.ContainingTypes.Length + (string.IsNullOrEmpty(type.Namespace) ? 0 : 1);
        for (int i = levels - 1; i >= 0; i--)
            sb.AppendLine(new string(' ', i * 4) + "}");
    }

    private static string ToCamel(string name) =>
        name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
}
