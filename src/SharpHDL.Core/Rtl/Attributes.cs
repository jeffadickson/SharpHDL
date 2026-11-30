namespace SharpHDL.Core.Rtl;

/// <summary>
/// Marks a <c>partial</c> class for Roslyn source generation of a strongly typed <see cref="StructLayout"/>
/// wrapper with typed field properties and a strongly typed <c>Pack(...)</c> factory.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RtlStructAttribute : Attribute;

/// <summary>Declares an LSB-first bitfield on a <see cref="RtlStructAttribute"/>-annotated partial class.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class RtlFieldAttribute : Attribute
{
    public string Name { get; }
    public int Width { get; }
    public bool Signed { get; set; }

    public RtlFieldAttribute(string name, int width)
    {
        Name = name;
        Width = width;
    }
}

/// <summary>
/// Marks a <c>partial</c> class for Roslyn source generation of a strongly typed <see cref="Signature"/>
/// and <see cref="InterfaceObject"/> wrapper with compile-time checked port properties.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RtlSignatureAttribute : Attribute;

/// <summary>Declares a directional leaf port on an <see cref="RtlSignatureAttribute"/>-annotated partial class.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class RtlPortAttribute : Attribute
{
    public string Name { get; }
    public PortDirection Direction { get; }
    public int Width { get; }
    public bool Signed { get; set; }

    public RtlPortAttribute(string name, PortDirection direction, int width)
    {
        Name = name;
        Direction = direction;
        Width = width;
    }
}

/// <summary>
/// Marks a <c>partial</c> class for Roslyn source generation of a strongly typed <see cref="CsrRegisterBank"/>
/// wrapper with compile-time validated addresses, unique names, and typed register accessors.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RtlCsrBankAttribute : Attribute
{
    public int AddressWidth { get; set; } = 8;
}

/// <summary>Declares one 32-bit CSR register on an <see cref="RtlCsrBankAttribute"/>-annotated partial class.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class RtlCsrFieldAttribute : Attribute
{
    public string Name { get; }
    public uint Address { get; }
    public uint ResetValue { get; }
    public CsrAccess Access { get; }
    public uint Mask { get; }

    public RtlCsrFieldAttribute(
        string name,
        uint address,
        uint resetValue,
        CsrAccess access,
        uint mask = 0xFFFF_FFFFu)
    {
        Name = name;
        Address = address;
        ResetValue = resetValue;
        Access = access;
        Mask = mask;
    }
}

/// <summary>
/// Marks a <c>partial</c> class for Roslyn source generation of a tagged Algebraic Data Type (ADT /
/// discriminated union) with a packed tag + payload bit representation, variant constructors,
/// exhaustive <c>Match</c>, and Surfer/GTKWave enum-decoder export.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class RtlUnionAttribute : Attribute;

/// <summary>Declares one tagged variant on an <see cref="RtlUnionAttribute"/>-annotated partial class.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class RtlVariantAttribute : Attribute
{
    public string Name { get; }
    public int PayloadWidth { get; }
    public bool Signed { get; set; }

    public RtlVariantAttribute(string name, int payloadWidth = 0)
    {
        Name = name;
        PayloadWidth = payloadWidth;
    }
}

/// <summary>
/// Annotates a field, property, or local variable holding an <see cref="RtlSignal"/> with its owning
/// clock domain so the Roslyn <c>RtlStaticAnalyzer</c> flags cross-domain mixing (<c>SHDL101</c>) at compile time.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false, AllowMultiple = false)]
public sealed class ClockDomainAttribute : Attribute
{
    public string DomainName { get; }

    public ClockDomainAttribute(string domainName) => DomainName = domainName;
}

