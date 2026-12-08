using System.Numerics;
using SharpHDL.Core;
using SharpHDL.Core.Rtl;
using SharpHDL.Simulation;
using Xunit;

namespace SharpHDL.UnitTests;

public sealed class CanonicalIrSchemaTests
{
    [Fact]
    public void HardwareGraphSerializer_roundtrips_nodes_stateInputs_LUT_and_memories_with_deterministic_SHA256()
    {
        var seqNodes = new HardwareNode[]
        {
            new(0, HardwareOperation.Input, new HardwareType(8), [], Name: "state_q"),
            new(1, HardwareOperation.Input, new HardwareType(8), [], Name: "din"),
            new(2, HardwareOperation.Input, new HardwareType(1), [], Name: "wen"),
            new(3, HardwareOperation.Input, new HardwareType(2), [], Name: "addr"),
            new(4, HardwareOperation.Constant, new HardwareType(8), [], ConstantValue: 1, Name: "one"),
            new(5, HardwareOperation.Add, new HardwareType(8), [0, 4], Name: "inc"),
            new(6, HardwareOperation.Lookup, new HardwareType(8), [3], Table: [10, 20, 30, 40], Name: "rom"),
            new(7, HardwareOperation.MemoryRead, new HardwareType(8), [3], MemoryName: "scratch", Name: "mem_rd"),
            new(8, HardwareOperation.Add, new HardwareType(8), [5, 7], Name: "sum")
        };
        var withRegister = seqNodes.Concat([new HardwareNode(9, HardwareOperation.Register, new HardwareType(8), [8], Name: "next_q")]).ToArray();

        var regGraph = new HardwareGraph(withRegister, stateInputNodeIds: [0]);
        var mem = new HardwareMemoryPort(
            name: "scratch",
            width: 8,
            addressNode: 3,
            writeEnableNode: 2,
            writeDataNode: 1,
            initial: [100, 101, 102, 103],
            implementation: HardwareMemoryImplementation.XilinxBlock);

        string json1 = HardwareGraphSerializer.Serialize(regGraph, [mem]);
        string json2 = HardwareGraphSerializer.Serialize(regGraph, [mem]);
        Assert.Equal(json1, json2);

        string sha1 = HardwareGraphSerializer.ComputeSha256(regGraph, [mem]);
        string sha2 = HardwareGraphSerializer.ComputeSha256(regGraph, [mem]);
        Assert.Equal(sha1, sha2);

        var parsed = HardwareGraphSerializer.Deserialize(json1);
        Assert.True(parsed.Success, string.Join("; ", parsed.Diagnostics));
        Assert.NotNull(parsed.Graph);
        Assert.Equal(sha1, parsed.Sha256Digest);
        Assert.Equal(HardwareGraph.CurrentSchemaVersion, parsed.Graph!.SchemaVersion);
        Assert.Equal(withRegister.Length, parsed.Graph.Nodes.Count);
        Assert.Equal(HardwareOperation.Register, parsed.Graph.Nodes[9].Operation);
        Assert.Contains(0, parsed.Graph.StateInputNodeIds);
        Assert.Single(parsed.Memories);
        Assert.Equal(HardwareMemoryImplementation.XilinxBlock, parsed.Memories[0].Implementation);
        Assert.Equal([10, 20, 30, 40], parsed.Graph.Nodes[6].Table);

        // Mutating the constant changes SHA-256 fingerprint
        var mutated = new HardwareGraph(
            withRegister.Select(n => n.Id == 4 ? n with { ConstantValue = 2 } : n),
            stateInputNodeIds: [0]);
        Assert.NotEqual(sha1, HardwareGraphSerializer.ComputeSha256(mutated, [mem]));

        // Execute original vs deserialized HardwareGraph side-by-side through HardwareGraphMachine
        var execGraph = new HardwareGraph(seqNodes, stateInputNodeIds: [0]);
        var parsedExec = HardwareGraphSerializer.Deserialize(HardwareGraphSerializer.Serialize(execGraph, [mem]));
        Assert.True(parsedExec.Success);

        var m1 = new HardwareGraphMachine(
            execGraph,
            new Dictionary<string, int> { ["state_q"] = 0, ["din"] = 1, ["wen"] = 2, ["addr"] = 3 },
            new Dictionary<string, int> { ["rom"] = 6, ["sum"] = 8 },
            new Dictionary<string, int> { ["state_q"] = 8 },
            new Dictionary<string, BigInteger> { ["state_q"] = 0 },
            new Dictionary<string, HardwareMemoryPort> { ["scratch"] = mem });

        var m2 = new HardwareGraphMachine(
            parsedExec.Graph!,
            new Dictionary<string, int> { ["state_q"] = 0, ["din"] = 1, ["wen"] = 2, ["addr"] = 3 },
            new Dictionary<string, int> { ["rom"] = 6, ["sum"] = 8 },
            new Dictionary<string, int> { ["state_q"] = 8 },
            new Dictionary<string, BigInteger> { ["state_q"] = 0 },
            new Dictionary<string, HardwareMemoryPort> { ["scratch"] = parsedExec.Memories[0] });

        for (int cyc = 0; cyc < 4; cyc++)
        {
            foreach (var machine in new[] { m1, m2 })
            {
                machine.SetInput("addr", cyc);
                machine.SetInput("wen", cyc % 2 == 0 ? 1 : 0);
                machine.SetInput("din", 0x10 + cyc);
            }

            Assert.Equal(m1.ReadOutput("rom"), m2.ReadOutput("rom"));
            Assert.Equal(m1.ReadOutput("sum"), m2.ReadOutput("sum"));
            m1.Tick();
            m2.Tick();
            Assert.Equal(m1.ReadRegister("state_q"), m2.ReadRegister("state_q"));
        }
    }

    [Fact]
    public void HardwareGraphSerializer_comb_roundtrip_matches_GateNetlist_LowerCoreGraph_and_rejects_bad_schema()
    {
        var combNodes = new HardwareNode[]
        {
            new(0, HardwareOperation.Input, new HardwareType(8), [], Name: "a"),
            new(1, HardwareOperation.Input, new HardwareType(8), [], Name: "b"),
            new(2, HardwareOperation.Add, new HardwareType(8), [0, 1], Name: "sum"),
            new(3, HardwareOperation.Xor, new HardwareType(8), [2, 0], Name: "y")
        };
        var combGraph = new HardwareGraph(combNodes);
        string combJson = HardwareGraphSerializer.Serialize(combGraph);
        var deser = HardwareGraphSerializer.Deserialize(combJson);
        Assert.True(deser.Success);

        var ins = new Dictionary<string, int> { ["a"] = 0, ["b"] = 1 };
        var outs = new Dictionary<string, int> { ["y"] = 3 };
        var net1 = GateNetlist.LowerCoreGraph(combGraph, ins, outs, "G1").Netlist!;
        var net2 = GateNetlist.LowerCoreGraph(deser.Graph!, ins, outs, "G2").Netlist!;
        var s1 = new GateLevelSimulator(net1);
        var s2 = new GateLevelSimulator(net2);

        foreach (int a in new[] { 0, 13, 127, 255 })
        foreach (int b in new[] { 0, 5, 200, 255 })
        {
            s1.SetInput("a", a); s1.SetInput("b", b);
            s2.SetInput("a", a); s2.SetInput("b", b);
            BigInteger ev = HardwareGraphEvaluator.Evaluate(combGraph, new Dictionary<int, BigInteger> { [0] = a, [1] = b })[3];
            Assert.Equal(ev, s1.GetOutput("y"));
            Assert.Equal(ev, s2.GetOutput("y"));
        }

        // Reject unsupported schema versions, missing schemaVersion, and malformed JSON cleanly
        var badVer = HardwareGraphSerializer.Deserialize(combJson.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99", StringComparison.Ordinal));
        Assert.False(badVer.Success);
        Assert.Null(badVer.Graph);
        Assert.NotEmpty(badVer.Diagnostics);

        var missingVer = HardwareGraphSerializer.Deserialize("{\"nodes\":[]}");
        Assert.False(missingVer.Success);
        Assert.Null(missingVer.Graph);
        Assert.NotEmpty(missingVer.Diagnostics);

        var malformed = HardwareGraphSerializer.Deserialize("{ not valid json");
        Assert.False(malformed.Success);
        Assert.Null(malformed.Graph);
        Assert.NotEmpty(malformed.Diagnostics);
    }
}
