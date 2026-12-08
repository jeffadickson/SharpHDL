using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.RegularExpressions;

namespace SharpHDL.Core.Rtl;

/// <summary>
/// Railway outcome returned by <see cref="RtlToCoreGraphBridge.Export"/> containing a validated
/// <see cref="HardwareGraph"/>, explicit port/register/memory bindings, canonical schema JSON,
/// and SHA-256 fingerprint, or typed diagnostics when the RTL design uses features outside Core IR v1.
/// </summary>
public sealed record RtlCoreGraphBridgeResult(
    bool Success,
    HardwareGraph? Graph,
    IReadOnlyDictionary<string, int> Inputs,
    IReadOnlyDictionary<string, int> Outputs,
    IReadOnlyDictionary<string, int> NextState,
    IReadOnlyDictionary<string, BigInteger> ResetValues,
    IReadOnlyDictionary<string, HardwareMemoryPort> Memories,
    string? CanonicalJson,
    string? Sha256Digest,
    IReadOnlyList<string> Diagnostics)
{
    public static RtlCoreGraphBridgeResult Fail(params string[] diagnostics) =>
        new(
            false,
            null,
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal)),
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal)),
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal)),
            new ReadOnlyDictionary<string, BigInteger>(new Dictionary<string, BigInteger>(StringComparer.Ordinal)),
            new ReadOnlyDictionary<string, HardwareMemoryPort>(new Dictionary<string, HardwareMemoryPort>(StringComparer.Ordinal)),
            null,
            null,
            Array.AsReadOnly(diagnostics));
}

/// <summary>
/// Bridges high-level elaborated <see cref="RtlDesign"/> hierarchies into the canonical,
/// serialized <see cref="HardwareGraph"/> Core IR v1 so high-level RTL designs can run directly on
/// <see cref="HardwareGraph"/> evaluators, <c>CoreVerilogEmitter</c>, and SHA-256 bundle flows.
/// </summary>
public static class RtlToCoreGraphBridge
{
    private static readonly Regex ValidId = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private sealed class BridgeRejectException(string reason) : Exception(reason);

    private readonly record struct LoweredVal(int NodeId, Shape Shape);

    public static RtlCoreGraphBridgeResult Export(RtlDesign design)
    {
        if (design is null)
            return RtlCoreGraphBridgeResult.Fail("RtlDesign must not be null.");

        var errors = new List<string>();

        if (design.Domains.Count > 1)
        {
            errors.Add($"Core IR v1 supports at most 1 synchronous clock domain; found {design.Domains.Count} ({string.Join(", ", design.Domains.Keys.OrderBy(k => k, StringComparer.Ordinal))}).");
        }
        else if (design.Domains.Count == 1)
        {
            var dom = design.Domains.Values.First();
            if (dom.ClkEdge != ClockEdge.Pos)
                errors.Add($"Domain '{dom.Name}' uses negative clock edge ({dom.ClkEdge}); Core IR v1 requires positive edge.");
            if (dom.AsyncReset)
                errors.Add($"Domain '{dom.Name}' uses async reset; Core IR v1 requires synchronous active-high reset.");
        }

        if (design.AllInstances.Count > 0)
            errors.Add($"Core IR v1 cannot export {design.AllInstances.Count} blackbox instance(s).");

        var domainControlSignals = new HashSet<RtlSignal>();
        foreach (var dom in design.Domains.Values)
        {
            domainControlSignals.Add(dom.Clk);
            if (dom.Rst is not null)
                domainControlSignals.Add(dom.Rst);
        }

        var flatSync = new List<(RtlSignal Signal, Value NextExpr)>();
        foreach (var (_, drivers) in design.AllSyncDrivers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            foreach (var (sig, nextExpr) in drivers.OrderBy(kv => kv.Key.Id))
            {
                if (sig.ResetLess)
                    errors.Add($"Register '{sig.Name}' is reset-less; Core IR v1 requires explicit reset values.");
                if (sig.Width is < 1 or > 4096)
                    errors.Add($"Register '{sig.Name}' width {sig.Width} is outside Core IR range 1..4096.");
                flatSync.Add((sig, nextExpr));
            }
        }

        var memNameMap = new Dictionary<LoweredMemory, string>();
        var memReadLookup = new Dictionary<RtlSignal, (LoweredMemory Mem, LoweredMemoryReadPort Port, string CanonicalName)>();
        var usedMemNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mem in design.AllMemories)
        {
            if (mem.Depth is < 1 or > 65536)
                errors.Add($"Memory '{mem.Name}' depth {mem.Depth} is outside 1..65536.");
            if (mem.ElementShape.Width is < 1 or > 4096)
                errors.Add($"Memory '{mem.Name}' element width {mem.ElementShape.Width} is outside 1..4096.");
            if (mem.WritePorts.Count > 1)
                errors.Add($"Memory '{mem.Name}' has {mem.WritePorts.Count} write ports; Core IR v1 supports at most 1 synchronous write port.");
            foreach (var rp in mem.ReadPorts)
            {
                if (rp.Domain != "comb")
                    errors.Add($"Memory '{mem.Name}' read port in domain '{rp.Domain}' is synchronous; Core IR v1 requires combinational read ports ('comb').");
            }

            string baseMemName = ValidId.IsMatch(mem.Name) ? mem.Name : $"mem_{usedMemNames.Count}";
            string canonicalMemName = baseMemName;
            int suffix = 0;
            while (!usedMemNames.Add(canonicalMemName))
                canonicalMemName = $"{baseMemName}_{++suffix}";
            memNameMap[mem] = canonicalMemName;

            foreach (var rp in mem.ReadPorts)
                memReadLookup[rp.Data] = (mem, rp, canonicalMemName);
        }

        var inputPorts = new List<RtlSignal>();
        var outputPorts = new List<RtlSignal>();
        var seenInputNames = new HashSet<string>(StringComparer.Ordinal);
        var outputPortNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var port in design.Top.Ports)
        {
            if (domainControlSignals.Contains(port.Signal))
                continue;
            if (!ValidId.IsMatch(port.Signal.Name))
            {
                errors.Add($"Top-level port name '{port.Signal.Name}' is not a valid Core IR/Verilog identifier.");
                continue;
            }
            if (port.Signal.Width is < 1 or > 4096)
                errors.Add($"Top-level port '{port.Signal.Name}' width {port.Signal.Width} is outside 1..4096.");

            if (port.Direction == PortDirection.In)
            {
                if (!seenInputNames.Add(port.Signal.Name))
                    errors.Add($"Duplicate top-level input port '{port.Signal.Name}'.");
                inputPorts.Add(port.Signal);
            }
            else if (port.Direction == PortDirection.Out)
            {
                if (!outputPortNames.Add(port.Signal.Name))
                    errors.Add($"Duplicate top-level output port '{port.Signal.Name}'.");
                if (seenInputNames.Contains(port.Signal.Name))
                    errors.Add($"Port '{port.Signal.Name}' cannot be both an input and an output.");
                outputPorts.Add(port.Signal);
            }
            else
            {
                errors.Add($"Bidirectional port '{port.Signal.Name}' is unsupported by Core IR v1.");
            }
        }

        foreach (var outPort in outputPorts)
        {
            if (seenInputNames.Contains(outPort.Name))
                errors.Add($"Port '{outPort.Name}' cannot be both an input and an output.");
        }

        if (errors.Count > 0)
            return RtlCoreGraphBridgeResult.Fail(errors.ToArray());

        try
        {
            var ctx = new LoweringContext(
                design,
                domainControlSignals,
                flatSync,
                memNameMap,
                memReadLookup,
                inputPorts,
                outputPorts,
                seenInputNames,
                outputPortNames);
            return ctx.Run();
        }
        catch (BridgeRejectException ex)
        {
            return RtlCoreGraphBridgeResult.Fail(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return RtlCoreGraphBridgeResult.Fail(ex.Message);
        }
    }

    private sealed class LoweringContext
    {
        private readonly RtlDesign design;
        private readonly HashSet<RtlSignal> domainControlSignals;
        private readonly List<(RtlSignal Signal, Value NextExpr)> flatSync;
        private readonly Dictionary<LoweredMemory, string> memNameMap;
        private readonly Dictionary<RtlSignal, (LoweredMemory Mem, LoweredMemoryReadPort Port, string CanonicalName)> memReadLookup;
        private readonly List<RtlSignal> inputPorts;
        private readonly List<RtlSignal> outputPorts;
        private readonly HashSet<string> usedInputNames;
        private readonly HashSet<string> outputPortNames;

        private readonly List<HardwareNode> nodes = new();
        private readonly Dictionary<string, int> inputs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> outputs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> nextState = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BigInteger> resetValues = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HardwareMemoryPort> memories = new(StringComparer.Ordinal);
        private readonly List<int> stateInputNodeIds = new();

        private readonly Dictionary<RtlSignal, LoweredVal> sigToNode = new();
        private readonly Dictionary<RtlSignal, string> syncRegNames = new();
        private readonly HashSet<RtlSignal> visitingSignals = new();
        private int nextNodeId;

        public LoweringContext(
            RtlDesign design,
            HashSet<RtlSignal> domainControlSignals,
            List<(RtlSignal Signal, Value NextExpr)> flatSync,
            Dictionary<LoweredMemory, string> memNameMap,
            Dictionary<RtlSignal, (LoweredMemory Mem, LoweredMemoryReadPort Port, string CanonicalName)> memReadLookup,
            List<RtlSignal> inputPorts,
            List<RtlSignal> outputPorts,
            HashSet<string> seenInputNames,
            HashSet<string> outputPortNames)
        {
            this.design = design;
            this.domainControlSignals = domainControlSignals;
            this.flatSync = flatSync;
            this.memNameMap = memNameMap;
            this.memReadLookup = memReadLookup;
            this.inputPorts = inputPorts;
            this.outputPorts = outputPorts;
            usedInputNames = new HashSet<string>(seenInputNames, StringComparer.Ordinal);
            this.outputPortNames = outputPortNames;
        }

        public RtlCoreGraphBridgeResult Run()
        {
            // 1. Allocate primary input nodes.
            foreach (var inSig in inputPorts)
            {
                var node = EmitInput(inSig.Shape, inSig.Name);
                inputs[inSig.Name] = node.NodeId;
                sigToNode[inSig] = node;
            }

            // 2. Allocate state boundary input nodes for all synchronous registers (avoiding output port name collisions).
            foreach (var (regSig, _) in flatSync)
            {
                string regName = AllocateRegName(regSig);
                var node = EmitInput(regSig.Shape, regName);
                inputs[regName] = node.NodeId;
                resetValues[regName] = regSig.InitBits;
                stateInputNodeIds.Add(node.NodeId);
                sigToNode[regSig] = node;
                syncRegNames[regSig] = regName;
            }

            // 3. Lower all memories' write interfaces first so Core IR metadata matches every MemoryRead address width.
            var memList = new List<HardwareMemoryPort>(memNameMap.Count);
            foreach (var (mem, canonicalName) in memNameMap)
            {
                int addrW = mem.Depth <= 1 ? 1 : (int)((BigInteger)(mem.Depth - 1)).GetBitLength();
                int addrId;
                int enId;
                int dataId;

                if (mem.WritePorts.Count == 1)
                {
                    var wp = mem.WritePorts[0];
                    addrId = ExtendTo(LowerSignal(wp.Addr), addrW);
                    enId = NormalizeToBit(LowerSignal(wp.En));
                    dataId = ExtendTo(LowerSignal(wp.Data), mem.ElementShape.Width);
                }
                else
                {
                    addrId = EmitConst(0, Shape.Unsigned(addrW)).NodeId;
                    enId = EmitConst(0, Shape.Bit).NodeId;
                    dataId = EmitConst(0, Shape.Unsigned(mem.ElementShape.Width)).NodeId;
                }

                var portMeta = new HardwareMemoryPort(
                    canonicalName,
                    mem.ElementShape.Width,
                    addrId,
                    enId,
                    dataId,
                    mem.Init);
                memories[canonicalName] = portMeta;
                memList.Add(portMeta);
            }

            // 4. Lower next-state expressions for all synchronous registers.
            foreach (var (regSig, nextExpr) in flatSync)
            {
                string regName = syncRegNames[regSig];
                var loweredNext = LowerValue(nextExpr);
                nextState[regName] = ExtendTo(loweredNext, regSig.Width);
            }

            // 5. Lower all primary output ports.
            foreach (var outSig in outputPorts)
            {
                var lowered = LowerSignal(outSig);
                outputs[outSig.Name] = ExtendTo(lowered, outSig.Width);
            }

            var graph = new HardwareGraph(nodes, stateInputNodeIds);
            string json = HardwareGraphSerializer.Serialize(graph, memList);
            string sha = HardwareGraphSerializer.ComputeSha256(graph, memList);

            return new RtlCoreGraphBridgeResult(
                true,
                graph,
                new ReadOnlyDictionary<string, int>(inputs),
                new ReadOnlyDictionary<string, int>(outputs),
                new ReadOnlyDictionary<string, int>(nextState),
                new ReadOnlyDictionary<string, BigInteger>(resetValues),
                new ReadOnlyDictionary<string, HardwareMemoryPort>(memories),
                json,
                sha,
                Array.Empty<string>());
        }

        private string AllocateRegName(RtlSignal sig)
        {
            string baseName = ValidId.IsMatch(sig.Name) ? sig.Name : $"reg_{sig.Id}";
            if (!usedInputNames.Contains(baseName) && !outputPortNames.Contains(baseName))
            {
                usedInputNames.Add(baseName);
                return baseName;
            }
            string cand = $"reg_{baseName}";
            int k = 0;
            while (usedInputNames.Contains(cand) || outputPortNames.Contains(cand))
                cand = $"reg_{baseName}_{++k}";
            usedInputNames.Add(cand);
            return cand;
        }

        private LoweredVal EmitInput(Shape shape, string name)
        {
            ValidateWidth(shape.Width, name);
            int id = nextNodeId++;
            nodes.Add(new HardwareNode(id, HardwareOperation.Input, new HardwareType(shape.Width, shape.Signed), Array.Empty<int>(), Name: name));
            return new LoweredVal(id, shape);
        }

        private LoweredVal EmitConst(BigInteger bits, Shape shape)
        {
            ValidateWidth(shape.Width, "const");
            int id = nextNodeId++;
            BigInteger norm = shape.NormalizeBits(bits);
            nodes.Add(new HardwareNode(id, HardwareOperation.Constant, new HardwareType(shape.Width, shape.Signed), Array.Empty<int>(), ConstantValue: norm));
            return new LoweredVal(id, shape);
        }

        private LoweredVal EmitNode(
            HardwareOperation op,
            Shape shape,
            IReadOnlyList<int> operands,
            int offset = 0,
            string? name = null,
            string? memoryName = null)
        {
            ValidateWidth(shape.Width, op.ToString());
            int id = nextNodeId++;
            nodes.Add(new HardwareNode(id, op, new HardwareType(shape.Width, shape.Signed), operands, Offset: offset, Name: name, MemoryName: memoryName));
            return new LoweredVal(id, shape);
        }

        private static void ValidateWidth(int width, string context)
        {
            if (width is < 1 or > 4096)
                throw new BridgeRejectException($"Bit width {width} in '{context}' exceeds Core IR v1 range 1..4096.");
        }

        private int ExtendTo(LoweredVal src, int targetWidth)
        {
            ValidateWidth(targetWidth, "resize");
            if (src.Shape.Width == targetWidth)
                return src.NodeId;
            if (targetWidth < src.Shape.Width)
                return EmitNode(HardwareOperation.Resize, Shape.Unsigned(targetWidth), [src.NodeId]).NodeId;
            var op = src.Shape.Signed ? HardwareOperation.SignExtend : HardwareOperation.Resize;
            return EmitNode(op, new Shape(targetWidth, src.Shape.Signed), [src.NodeId]).NodeId;
        }

        private int NormalizeToBit(LoweredVal src)
        {
            if (src.Shape.Width == 1)
                return src.NodeId;
            var zero = EmitConst(0, Shape.Unsigned(src.Shape.Width));
            var eq = EmitNode(HardwareOperation.Equal, Shape.Bit, [src.NodeId, zero.NodeId]);
            return EmitNode(HardwareOperation.Not, Shape.Bit, [eq.NodeId]).NodeId;
        }

        private LoweredVal LowerSignal(RtlSignal sig)
        {
            if (sigToNode.TryGetValue(sig, out var existing))
                return existing;

            if (domainControlSignals.Contains(sig))
                throw new BridgeRejectException($"Direct logic read of clock/reset signal '{sig.Name}' is unsupported by Core IR v1.");

            if (!visitingSignals.Add(sig))
                throw new BridgeRejectException($"Combinational loop detected involving signal '{sig.Name}'.");

            try
            {
                LoweredVal result;
                if (design.AllCombDrivers.TryGetValue(sig, out var combExpr))
                {
                    var lowered = LowerValue(combExpr);
                    int id = ExtendTo(lowered, sig.Width);
                    result = new LoweredVal(id, sig.Shape);
                }
                else if (memReadLookup.TryGetValue(sig, out var memRead))
                {
                    int memAddrW = memRead.Mem.Depth <= 1 ? 1 : (int)((BigInteger)(memRead.Mem.Depth - 1)).GetBitLength();
                    var addrVal = LowerSignal(memRead.Port.Addr);
                    int addrId = ExtendTo(addrVal, memAddrW);
                    result = EmitNode(HardwareOperation.MemoryRead, memRead.Mem.ElementShape, [addrId], memoryName: memRead.CanonicalName);
                }
                else
                {
                    result = EmitConst(sig.InitBits, sig.Shape);
                }

                sigToNode[sig] = result;
                return result;
            }
            finally
            {
                visitingSignals.Remove(sig);
            }
        }

        private LoweredVal LowerValue(Value val)
        {
            switch (val)
            {
                case Const c:
                    return EmitConst(c.IntValue, c.Shape);

                case RtlSignal s:
                    return LowerSignal(s);

                case SliceValue sv:
                {
                    var src = LowerValue(sv.Source);
                    if (sv.Start < 0 || sv.Start + sv.Width > src.Shape.Width)
                        throw new BridgeRejectException($"Invalid slice [{sv.Start}..{sv.Stop}) on width {src.Shape.Width}.");
                    if (sv.Start == 0 && sv.Width == src.Shape.Width)
                        return new LoweredVal(src.NodeId, sv.Shape);
                    return EmitNode(HardwareOperation.Slice, sv.Shape, [src.NodeId], offset: sv.Start);
                }

                case CastValue cv:
                {
                    var src = LowerValue(cv.Source);
                    int id = src.Shape.Width == cv.Width ? src.NodeId : ExtendTo(src, cv.Width);
                    return new LoweredVal(id, cv.Shape);
                }

                case ResizeValue rv:
                {
                    var src = LowerValue(rv.Source);
                    int id = ExtendTo(src, rv.Width);
                    return new LoweredVal(id, rv.Shape);
                }

                case ConcatValue concat:
                {
                    // Value.Cat puts Parts[0] in LSB; HardwareOperation.Concat is (MSB, LSB).
                    var acc = LowerValue(concat.Parts[0]);
                    for (int i = 1; i < concat.Parts.Count; i++)
                    {
                        var high = LowerValue(concat.Parts[i]);
                        int catWidth = checked(high.Shape.Width + acc.Shape.Width);
                        ValidateWidth(catWidth, "concat");
                        acc = EmitNode(HardwareOperation.Concat, Shape.Unsigned(catWidth), [high.NodeId, acc.NodeId]);
                    }
                    return new LoweredVal(acc.NodeId, concat.Shape);
                }

                case ReplicateValue rep:
                {
                    var src = LowerValue(rep.Source);
                    var acc = src;
                    for (int i = 1; i < rep.Count; i++)
                    {
                        int repWidth = checked(src.Shape.Width + acc.Shape.Width);
                        ValidateWidth(repWidth, "replicate");
                        acc = EmitNode(HardwareOperation.Concat, Shape.Unsigned(repWidth), [src.NodeId, acc.NodeId]);
                    }
                    return new LoweredVal(acc.NodeId, rep.Shape);
                }

                case UnaryValue uv:
                {
                    var src = LowerValue(uv.Operand);
                    switch (uv.Op)
                    {
                        case UnaryOp.Not:
                        {
                            int srcId = ExtendTo(src, uv.Width);
                            return EmitNode(HardwareOperation.Not, uv.Shape, [srcId]);
                        }
                        case UnaryOp.Negate:
                        {
                            int srcId = ExtendTo(src, uv.Width);
                            var zero = EmitConst(0, new Shape(uv.Width, uv.Shape.Signed));
                            return EmitNode(HardwareOperation.Subtract, uv.Shape, [zero.NodeId, srcId]);
                        }
                        case UnaryOp.Bool:
                        case UnaryOp.Any:
                            return new LoweredVal(NormalizeToBit(src), Shape.Bit);
                        case UnaryOp.All:
                        {
                            var allOnes = EmitConst((BigInteger.One << src.Shape.Width) - 1, Shape.Unsigned(src.Shape.Width));
                            return EmitNode(HardwareOperation.Equal, Shape.Bit, [src.NodeId, allOnes.NodeId]);
                        }
                        case UnaryOp.XorReduce:
                        {
                            if (src.Shape.Width == 1)
                                return new LoweredVal(src.NodeId, Shape.Bit);
                            var bitAcc = EmitNode(HardwareOperation.Slice, Shape.Bit, [src.NodeId], offset: 0);
                            for (int b = 1; b < src.Shape.Width; b++)
                            {
                                var nextBit = EmitNode(HardwareOperation.Slice, Shape.Bit, [src.NodeId], offset: b);
                                bitAcc = EmitNode(HardwareOperation.Xor, Shape.Bit, [bitAcc.NodeId, nextBit.NodeId]);
                            }
                            return bitAcc;
                        }
                        default:
                            throw new BridgeRejectException($"Unsupported unary operator '{uv.Op}'.");
                    }
                }

                case BinaryValue bv:
                    return LowerBinary(bv);

                case MuxValue mv:
                {
                    int condId = NormalizeToBit(LowerValue(mv.Condition));
                    int tId = ExtendTo(LowerValue(mv.WhenTrue), mv.Width);
                    int fId = ExtendTo(LowerValue(mv.WhenFalse), mv.Width);
                    return EmitNode(HardwareOperation.Select, mv.Shape, [condId, tId, fId]);
                }

                case ClockSignalValue csv:
                    throw new BridgeRejectException($"ClockSignal('{csv.Domain}') is unsupported by Core IR v1.");

                case ResetSignalValue rsv:
                    throw new BridgeRejectException($"ResetSignal('{rsv.Domain}') is unsupported by Core IR v1.");

                default:
                    throw new BridgeRejectException($"Unsupported RTL value node '{val.GetType().Name}'.");
            }
        }

        private LoweredVal LowerBinary(BinaryValue bv)
        {
            var l = LowerValue(bv.Left);
            switch (bv.Op)
            {
                case BinaryOp.Add:
                case BinaryOp.Sub:
                case BinaryOp.Mul:
                case BinaryOp.And:
                case BinaryOp.Or:
                case BinaryOp.Xor:
                {
                    var r = LowerValue(bv.Right);
                    int lId = ExtendTo(l, bv.Width);
                    int rId = ExtendTo(r, bv.Width);
                    var op = bv.Op switch
                    {
                        BinaryOp.Add => HardwareOperation.Add,
                        BinaryOp.Sub => HardwareOperation.Subtract,
                        BinaryOp.Mul => HardwareOperation.Multiply,
                        BinaryOp.And => HardwareOperation.And,
                        BinaryOp.Or => HardwareOperation.Or,
                        BinaryOp.Xor => HardwareOperation.Xor,
                        _ => throw new BridgeRejectException($"Unsupported binary op '{bv.Op}'.")
                    };
                    return EmitNode(op, bv.Shape, [lId, rId]);
                }

                case BinaryOp.Eq:
                case BinaryOp.Ne:
                case BinaryOp.Lt:
                case BinaryOp.Le:
                case BinaryOp.Gt:
                case BinaryOp.Ge:
                {
                    var r = LowerValue(bv.Right);
                    var common = Shape.Promote(l.Shape, r.Shape);
                    ValidateWidth(common.Width, bv.Op.ToString());
                    int lId = ExtendTo(l, common.Width);
                    int rId = ExtendTo(r, common.Width);
                    var cmpOp = common.Signed ? HardwareOperation.SignedLessThan : HardwareOperation.LessThan;

                    return bv.Op switch
                    {
                        BinaryOp.Eq => EmitNode(HardwareOperation.Equal, Shape.Bit, [lId, rId]),
                        BinaryOp.Ne => NegateBit(EmitNode(HardwareOperation.Equal, Shape.Bit, [lId, rId]).NodeId),
                        BinaryOp.Lt => EmitNode(cmpOp, Shape.Bit, [lId, rId]),
                        BinaryOp.Gt => EmitNode(cmpOp, Shape.Bit, [rId, lId]),
                        BinaryOp.Le => NegateBit(EmitNode(cmpOp, Shape.Bit, [rId, lId]).NodeId),
                        BinaryOp.Ge => NegateBit(EmitNode(cmpOp, Shape.Bit, [lId, rId]).NodeId),
                        _ => throw new BridgeRejectException($"Unsupported comparison '{bv.Op}'.")
                    };
                }

                case BinaryOp.Shl:
                case BinaryOp.Shr:
                    return LowerShift(bv, l);

                default:
                    throw new BridgeRejectException($"Unsupported binary operator '{bv.Op}'.");
            }
        }

        private LoweredVal NegateBit(int bitNodeId) =>
            EmitNode(HardwareOperation.Not, Shape.Bit, [bitNodeId]);

        private LoweredVal LowerShift(BinaryValue bv, LoweredVal l)
        {
            if (bv.Right is Const rc)
            {
                if (rc.IntValue < 0 || rc.IntValue > int.MaxValue)
                    throw new BridgeRejectException($"Shift amount {rc.IntValue} is out of supported range.");
                int shift = (int)rc.IntValue;
                if (shift == 0)
                    return new LoweredVal(ExtendTo(l, bv.Width), bv.Shape);

                if (bv.Op == BinaryOp.Shl)
                {
                    int lId = ExtendTo(l, bv.Width);
                    return EmitNode(HardwareOperation.ShiftLeft, bv.Shape, [lId], offset: shift);
                }

                var rightOp = l.Shape.Signed ? HardwareOperation.ArithmeticShiftRight : HardwareOperation.ShiftRight;
                var shifted = EmitNode(rightOp, l.Shape, [l.NodeId], offset: shift);
                return new LoweredVal(ExtendTo(shifted, bv.Width), bv.Shape);
            }

            var r = LowerValue(bv.Right);
            if (r.Shape.Width > 6)
                throw new BridgeRejectException($"Dynamic shift width {r.Shape.Width} exceeds Core IR barrel-shifter limit (6 bits).");

            if (bv.Op == BinaryOp.Shl)
            {
                int workW = Math.Max(l.Shape.Width, bv.Width);
                var workShape = new Shape(workW, bv.Shape.Signed);
                int curId = ExtendTo(l, workW);
                for (int bit = 0; bit < r.Shape.Width; bit++)
                {
                    int selId = r.Shape.Width == 1 && bit == 0
                        ? r.NodeId
                        : EmitNode(HardwareOperation.Slice, Shape.Bit, [r.NodeId], offset: bit).NodeId;
                    var opt = EmitNode(HardwareOperation.ShiftLeft, workShape, [curId], offset: 1 << bit);
                    curId = EmitNode(HardwareOperation.Select, workShape, [selId, opt.NodeId, curId]).NodeId;
                }
                return new LoweredVal(ExtendTo(new LoweredVal(curId, workShape), bv.Width), bv.Shape);
            }
            else
            {
                var rightOp = l.Shape.Signed ? HardwareOperation.ArithmeticShiftRight : HardwareOperation.ShiftRight;
                int curId = l.NodeId;
                for (int bit = 0; bit < r.Shape.Width; bit++)
                {
                    int selId = r.Shape.Width == 1 && bit == 0
                        ? r.NodeId
                        : EmitNode(HardwareOperation.Slice, Shape.Bit, [r.NodeId], offset: bit).NodeId;
                    var opt = EmitNode(rightOp, l.Shape, [curId], offset: 1 << bit);
                    curId = EmitNode(HardwareOperation.Select, l.Shape, [selId, opt.NodeId, curId]).NodeId;
                }
                return new LoweredVal(ExtendTo(new LoweredVal(curId, l.Shape), bv.Width), bv.Shape);
            }
        }
    }
}
