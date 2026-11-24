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
