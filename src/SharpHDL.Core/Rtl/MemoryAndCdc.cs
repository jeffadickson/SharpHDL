using System.Collections.ObjectModel;
using System.Numerics;

namespace SharpHDL.Core.Rtl;

/// <summary>Read port on an <see cref="RtlMemory"/>; use domain <c>"comb"</c> for asynchronous reads or a clock domain for synchronous reads.</summary>
public sealed class MemoryReadPort
{
    public RtlMemory Memory { get; }
    public string Domain { get; }
    public RtlSignal Addr { get; }
    public RtlSignal Data { get; }
    public RtlSignal En { get; }
    public bool Transparent { get; }

    internal MemoryReadPort(RtlMemory memory, string domain, string prefix, bool transparent)
    {
        Memory = memory;
        Domain = domain;
        Transparent = transparent;
        int addrWidth = memory.Depth <= 1 ? 1 : (int)((BigInteger)(memory.Depth - 1)).GetBitLength();
        Addr = RtlSignal.Unsigned(addrWidth, $"{prefix}_addr");
        Data = new RtlSignal(memory.ElementShape, $"{prefix}_data");
        En = RtlSignal.Bit($"{prefix}_en", init: true);
    }
}

/// <summary>Synchronous write port on an <see cref="RtlMemory"/>.</summary>
public sealed class MemoryWritePort
{
    public RtlMemory Memory { get; }
    public string Domain { get; }
    public RtlSignal Addr { get; }
    public RtlSignal Data { get; }
    public RtlSignal En { get; }

    internal MemoryWritePort(RtlMemory memory, string domain, string prefix)
    {
        Memory = memory;
        Domain = domain;
        int addrWidth = memory.Depth <= 1 ? 1 : (int)((BigInteger)(memory.Depth - 1)).GetBitLength();
        Addr = RtlSignal.Unsigned(addrWidth, $"{prefix}_addr");
        Data = new RtlSignal(memory.ElementShape, $"{prefix}_data");
        En = RtlSignal.Bit($"{prefix}_en", init: false);
    }
}

/// <summary>
/// Multi-port hardware memory modeled after Amaranth's <c>lib.memory.Memory</c>.
/// Supports arbitrary read and write ports on independent clock domains.
/// </summary>
public sealed class RtlMemory
{
    private readonly List<MemoryReadPort> readPorts = new();
    private readonly List<MemoryWritePort> writePorts = new();

    public string Name { get; }
    public Shape ElementShape { get; }
    public int Depth { get; }
    public IReadOnlyList<BigInteger> Init { get; }
    public IReadOnlyList<MemoryReadPort> ReadPorts => readPorts;
    public IReadOnlyList<MemoryWritePort> WritePorts => writePorts;

    public RtlMemory(Shape elementShape, int depth, string name = "mem", IEnumerable<BigInteger>? init = null)
    {
        if (depth is < 1 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(depth), "Memory depth must be in 1..65536.");
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Memory name must not be empty.", nameof(name));

        Name = name;
        ElementShape = elementShape;
        Depth = depth;
        var data = new BigInteger[depth];
        if (init is not null)
        {
            int i = 0;
            foreach (var v in init)
            {
                if (i >= depth)
                    throw new ArgumentException("Initial memory contents exceed depth.", nameof(init));
                data[i++] = elementShape.NormalizeBits(v);
            }
        }
        Init = new ReadOnlyCollection<BigInteger>(data);
    }

    public MemoryReadPort AddReadPort(string domain = "sync", bool transparent = false)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("Domain required.", nameof(domain));
        var port = new MemoryReadPort(this, domain, $"{Name}_r{readPorts.Count}", transparent);
        readPorts.Add(port);
        return port;
    }

    public MemoryWritePort AddWritePort(string domain = "sync")
    {
        if (string.IsNullOrWhiteSpace(domain) || domain == "comb")
            throw new ArgumentException("Write ports require a clocked domain.", nameof(domain));
        var port = new MemoryWritePort(this, domain, $"{Name}_w{writePorts.Count}");
        writePorts.Add(port);
        return port;
    }
}

/// <summary>
/// Multi-stage flip-flop clock-domain crossing synchronizer modeled after Amaranth's <c>lib.cdc.FFSynchronizer</c>.
/// </summary>
public sealed class FFSynchronizer : IElaboratable
{
    public Value Input { get; }
    public RtlSignal Output { get; }
    public string OutputDomain { get; }
    public int Stages { get; }
    public BigInteger Init { get; }
    public bool ResetLess { get; }

    public FFSynchronizer(
        Value input,
        RtlSignal output,
        string oDomain = "sync",
        int stages = 2,
        BigInteger? init = null,
        bool resetLess = false)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Output = output ?? throw new ArgumentNullException(nameof(output));
        if (input.Shape != output.Shape)
            throw new ArgumentException($"FFSynchronizer input shape {input.Shape} must match output shape {output.Shape}.");
        if (stages < 2)
            throw new ArgumentOutOfRangeException(nameof(stages), "FFSynchronizer requires at least 2 flip-flop stages.");
        if (string.IsNullOrWhiteSpace(oDomain) || oDomain == "comb")
            throw new ArgumentException("FFSynchronizer requires a clocked output domain.", nameof(oDomain));

        OutputDomain = oDomain;
        Stages = stages;
        Init = init ?? output.InitBits;
        ResetLess = resetLess;
    }

    public RtlModule Elaborate(IPlatform? platform)
    {
        var m = new RtlModule();
        var flops = new RtlSignal[Stages];
        for (int i = 0; i < Stages; i++)
            flops[i] = new RtlSignal(Input.Shape, $"cdc_stage_{i}", init: Input.Shape.Interpret(Init), resetLess: ResetLess);

        var dom = m.Domain(OutputDomain);
        dom.Next(flops[0], Input);
        for (int i = 1; i < Stages; i++)
            dom.Next(flops[i], flops[i - 1]);
        m.Comb.Drive(Output, flops[^1]);
        return m;
    }
}
