#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace SharpHDL
{
    public sealed record PipelineTokenTraceSample(
        long Cycle,
        bool InputValid,
        bool InputReady,
        bool OutputValid,
        bool OutputReady,
        bool InputAccepted,
        bool OutputAccepted,
        bool InputStalled,
        bool OutputStalled,
        bool[] StageOccupied,
        long?[] StageTokenIds,
        string OutputData);

    public sealed record PipelineStepOutcome(
        bool InputAccepted,
        bool OutputAccepted,
        bool InputStalled,
        bool OutputStalled,
        long Cycle);

    /// <summary>
    /// Stateful pipeline debugger session supporting both structural and CIL frontends,
    /// stage token-ID shadow tracking, bounded rewind checkpoints, versioned JSON trace export,
    /// VCD export, and source-linked SVG dataflow diagrams (<c>VIZ-001</c>, <c>VIZ-002</c>).
    /// </summary>
    public sealed class PipelineDataflowSession
    {
        private sealed record Checkpoint(
            SimulatorSnapshot Simulator,
            long Cycle,
            long Sequence,
            long?[] StageTokens,
            long[] Pending,
            int SampleCount);

        private readonly Module module;
        private readonly PipelineHandle handle;
        private readonly Signal inValid;
        private readonly Signal inReady;
        private readonly Signal inData;
        private readonly Signal outValid;
        private readonly Signal outReady;
        private readonly Signal outData;
        private readonly PipelineSignalProbe probe;
        private readonly Simulator sim;
        private readonly int maxRewindEdges;

        private readonly Stack<Checkpoint> rewind = new();
        private readonly List<PipelineTokenTraceSample> samples = new();
        private readonly Queue<long> pending = new();
        private long?[] stageTokens;
        private long cycle;
        private long sequence;

        public string Frontend { get; }
        public string? MethodName { get; }
        public PipelineHandle Handle => handle;
        public long Cycle => cycle;
        public bool CanStepBack => rewind.Count > 0;
        public int RewindDepth => rewind.Count;
        public IReadOnlyList<PipelineTokenTraceSample> Samples => samples.AsReadOnly();
        public IReadOnlyList<long?> CurrentStageTokens => Array.AsReadOnly((long?[])stageTokens.Clone());
        public long[] PendingTokens => pending.ToArray();

        public PipelineDataflowSession(
            Module module,
            PipelineHandle handle,
            Signal inValid,
            Signal inReady,
            Signal inData,
            Signal outValid,
            Signal outReady,
            Signal outData,
            string frontend = "structural",
            string? methodName = null,
            int maxRewindEdges = 128)
        {
            this.module = module ?? throw new ArgumentNullException(nameof(module));
            this.handle = handle ?? throw new ArgumentNullException(nameof(handle));
            this.inValid = inValid ?? throw new ArgumentNullException(nameof(inValid));
            this.inReady = inReady ?? throw new ArgumentNullException(nameof(inReady));
            this.inData = inData ?? throw new ArgumentNullException(nameof(inData));
            this.outValid = outValid ?? throw new ArgumentNullException(nameof(outValid));
            this.outReady = outReady ?? throw new ArgumentNullException(nameof(outReady));
            this.outData = outData ?? throw new ArgumentNullException(nameof(outData));
            Frontend = frontend;
            MethodName = methodName;
            this.maxRewindEdges = maxRewindEdges;

            probe = new PipelineSignalProbe(handle, inValid, inReady, outValid, outReady);
            sim = module.Simulate();
            stageTokens = new long?[handle.Latency];
            Reset();
        }

        public void Reset()
        {
            sim.Set(inValid, 0);
            sim.Set(inData, 0);
            sim.Set(outReady, 0);
            sim.Tick(true);
            cycle = 0;
            sequence = 0;
            pending.Clear();
            Array.Clear(stageTokens, 0, stageTokens.Length);
            rewind.Clear();
            samples.Clear();
        }

        public PipelineStepOutcome Step(bool valid, BigInteger data, bool ready)
        {
            BigInteger maxVal = (BigInteger.One << inData.Width) - 1;
            if (data < 0 || data > maxVal)
                throw new ArgumentOutOfRangeException(nameof(data), $"Data must fit in {inData.Width} bits [0, {maxVal}].");

            var cp = Capture();
            try
            {
                sim.Set(inValid, valid ? 1 : 0);
                sim.Set(inData, data);
                sim.Set(outReady, ready ? 1 : 0);

                var before = probe.Sample(sim, cycle);
                var prior = (long?[])stageTokens.Clone();
                var occupied = before.StageOccupied.ToArray();
                var stageReady = new bool[handle.Latency];
                for (int i = stageReady.Length - 1; i >= 0; i--)
                    stageReady[i] = !occupied[i] || (i == stageReady.Length - 1 ? before.OutputReady : stageReady[i + 1]);

                samples.Add(new PipelineTokenTraceSample(
                    before.Cycle,
                    before.InputValid,
                    before.InputReady,
                    before.OutputValid,
                    before.OutputReady,
                    before.InputAccepted,
                    before.OutputAccepted,
                    before.InputStalled,
                    before.OutputStalled,
                    occupied,
                    prior,
                    sim.Read(outData).ToString()));

                if (before.OutputAccepted)
                {
                    if (pending.Count == 0 || prior[prior.Length - 1] != pending.Dequeue())
                        throw new InvalidOperationException("Output token tracking diverged from simulator.");
                }

                long? incoming = null;
                if (before.InputAccepted)
                {
                    incoming = ++sequence;
                    pending.Enqueue(incoming.Value);
                }

                for (int i = stageReady.Length - 1; i >= 0; i--)
                {
                    if (!stageReady[i]) continue;
                    stageTokens[i] = i == 0
                        ? (before.InputValid ? incoming : null)
                        : (occupied[i - 1] ? prior[i - 1] : null);
                }

                sim.Tick();
                cycle++;

                for (int i = 0; i < stageTokens.Length; i++)
                {
                    if (stageTokens[i].HasValue != (sim.Read(handle.StageValid[i]) != BigInteger.Zero))
                        throw new InvalidOperationException($"Stage token tracking diverged at stage {i + 1}.");
                }

                if (maxRewindEdges > 0)
                {
                    if (rewind.Count == maxRewindEdges)
                    {
                        var history = rewind.Reverse().Skip(1).ToArray();
                        rewind.Clear();
                        foreach (var saved in history) rewind.Push(saved);
                    }
                    rewind.Push(cp);
                }

                return new PipelineStepOutcome(
                    before.InputAccepted,
                    before.OutputAccepted,
                    before.InputStalled,
                    before.OutputStalled,
                    cycle - 1);
            }
            catch
            {
                Restore(cp);
                throw;
            }
        }

        public bool StepBack()
        {
            if (rewind.Count == 0) return false;
            Restore(rewind.Pop());
            return true;
        }

        public PipelineFlowSample CurrentPreEdgeSample() => probe.Sample(sim, cycle);

        public string CurrentOutputData() => sim.Read(outData).ToString();

        public string ExportTraceJson()
        {
            return JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                Observation = "pre-edge",
                Frontend,
                MethodName,
                ModuleName = module.Name,
                Graph = handle.DataflowGraph,
                Samples = samples.Select(s => new
                {
                    s.Cycle,
                    s.InputValid,
                    s.InputReady,
                    s.OutputValid,
                    s.OutputReady,
                    s.InputAccepted,
                    s.OutputAccepted,
                    s.InputStalled,
                    s.OutputStalled,
                    s.StageOccupied,
                    s.StageTokenIds,
                    s.OutputData
                }).ToArray()
            }, new JsonSerializerOptions { WriteIndented = true });
        }

        public string ExportVcd()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"$version SharpHDL PipelineDataflowSession ({Frontend}) $end");
            sb.AppendLine("$timescale 1ns $end");
            sb.AppendLine($"$scope module {module.Name} $end");
            sb.AppendLine("$var wire 1 ! clk $end");
            sb.AppendLine("$var wire 1 \" in_valid $end");
            sb.AppendLine("$var wire 1 # in_ready $end");
            sb.AppendLine("$var wire 1 $ out_valid $end");
            sb.AppendLine("$var wire 1 % out_ready $end");
            sb.AppendLine($"$var wire {outData.Width} & out_data $end");
            for (int i = 0; i < handle.Latency; i++)
                sb.AppendLine($"$var wire 1 {(char)('0' + (i % 10))}{(i >= 10 ? $"_{i}" : "")} stage_valid_{i} $end");
            sb.AppendLine("$upscope $end");
            sb.AppendLine("$enddefinitions $end");

            IEnumerable<PipelineTokenTraceSample> rows = samples.Count > 0
                ? samples
                : [
                    new PipelineTokenTraceSample(
                        cycle,
                        sim.Read(inValid) != 0,
                        sim.Read(inReady) != 0,
                        sim.Read(outValid) != 0,
                        sim.Read(outReady) != 0,
                        false, false, false, false,
                        probe.Sample(sim, cycle).StageOccupied.ToArray(),
                        (long?[])stageTokens.Clone(),
                        CurrentOutputData())
                ];

            foreach (var s in rows)
            {
                long tRise = s.Cycle * 10;
                long tFall = tRise + 5;
                sb.Append('#').AppendLine(tRise.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("1!");
                sb.AppendLine((s.InputValid ? "1" : "0") + "\"");
                sb.AppendLine((s.InputReady ? "1" : "0") + "#");
                sb.AppendLine((s.OutputValid ? "1" : "0") + "$");
                sb.AppendLine((s.OutputReady ? "1" : "0") + "%");
                BigInteger outVal = BigInteger.TryParse(s.OutputData, out var parsed) ? parsed : BigInteger.Zero;
                sb.Append('b').Append(ToBinary(outVal, outData.Width)).AppendLine(" &");
                for (int i = 0; i < s.StageOccupied.Length; i++)
                    sb.AppendLine((s.StageOccupied[i] ? "1" : "0") + (char)('0' + (i % 10)) + (i >= 10 ? $"_{i}" : ""));

                sb.Append('#').AppendLine(tFall.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("0!");
            }

            return sb.ToString();
        }

        public string ExportDataflowSvg()
        {
            var graph = handle.DataflowGraph;
            var curSample = probe.Sample(sim, cycle);
            var byStage = graph.Nodes
                .GroupBy(n => n.Stage)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.OrderBy(n => n.Id).ToList());

            int stages = Math.Max(1, graph.Latency + 1);
            int maxRows = byStage.Count == 0 ? 1 : byStage.Values.Max(l => l.Count);
            const int colW = 220;
            const int rowH = 88;
            const int nodeW = 176;
            const int nodeH = 58;
            int width = stages * colW + 40;
            int height = Math.Max(220, maxRows * rowH + 80);

            var coords = new Dictionary<int, (int X, int Y)>();
            foreach (var (stage, nodes) in byStage)
            {
                int x = 20 + stage * colW;
                for (int r = 0; r < nodes.Count; r++)
                {
                    int y = 52 + r * rowH;
                    coords[nodes[r].Id] = (x, y);
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\" style=\"background:#0d1422;font-family:system-ui,sans-serif\">");
            sb.AppendLine("<defs><marker id=\"arrow\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"6\" markerHeight=\"6\" orient=\"auto-start-reverse\"><path d=\"M 0 1 L 10 5 L 0 9 z\" fill=\"#6ea8fe\"/></marker></defs>");

            for (int st = 0; st < stages; st++)
            {
                int x = 20 + st * colW;
                bool occ = st > 0 && st <= curSample.StageOccupied.Count && curSample.StageOccupied[st - 1];
                string fill = st == 0 ? "#132033" : (occ ? "#0c403c" : "#111b2d");
                string stroke = occ ? "#4dd5a3" : "#2f415d";
                sb.AppendLine($"<rect x=\"{x - 8}\" y=\"12\" width=\"{nodeW + 16}\" height=\"{height - 24}\" rx=\"10\" fill=\"{fill}\" stroke=\"{stroke}\" stroke-width=\"1.2\"/>");
                string label = st == 0 ? "Combinational In" : $"Stage {st}" + (occ ? " (Occupied)" : "");
                sb.AppendLine($"<text x=\"{x + nodeW / 2}\" y=\"32\" fill=\"#b8d0ef\" font-size=\"12\" font-weight=\"600\" text-anchor=\"middle\">{WebUtility.HtmlEncode(label)}</text>");
            }

            foreach (var edge in graph.Edges)
            {
                if (!coords.TryGetValue(edge.SourceId, out var src) || !coords.TryGetValue(edge.TargetId, out var dst))
                    continue;
                int x1 = src.X + nodeW;
                int y1 = src.Y + nodeH / 2;
                int x2 = dst.X;
                int y2 = dst.Y + nodeH / 2;
                int mx = (x1 + x2) / 2;
                sb.AppendLine($"<path d=\"M {x1} {y1} C {mx} {y1}, {mx} {y2}, {x2} {y2}\" fill=\"none\" stroke=\"#6ea8fe\" stroke-width=\"1.6\" marker-end=\"url(#arrow)\"/>");
            }

            foreach (var node in graph.Nodes)
            {
                if (!coords.TryGetValue(node.Id, out var pos)) continue;
                string srcText = node.SourceFile is not null && node.SourceLine.HasValue
                    ? $"{System.IO.Path.GetFileName(node.SourceFile)}:{node.SourceLine}"
                    : (node.IlOffset.HasValue ? $"IL_{node.IlOffset.Value:x4}" : "structural");
                sb.AppendLine($"<rect x=\"{pos.X}\" y=\"{pos.Y}\" width=\"{nodeW}\" height=\"{nodeH}\" rx=\"8\" fill=\"#1b2a42\" stroke=\"#58749e\" stroke-width=\"1.2\"/>");
                sb.AppendLine($"<text x=\"{pos.X + 8}\" y=\"{pos.Y + 19}\" fill=\"#ecf2ff\" font-size=\"12\" font-weight=\"600\">{WebUtility.HtmlEncode($"#{node.Id} {node.Operation} ({node.Width}b)")}</text>");
                sb.AppendLine($"<text x=\"{pos.X + 8}\" y=\"{pos.Y + 35}\" fill=\"#9eb5d4\" font-size=\"11\">{WebUtility.HtmlEncode(Truncate(node.Name, 24))}</text>");
                sb.AppendLine($"<text x=\"{pos.X + 8}\" y=\"{pos.Y + 50}\" fill=\"#5bd7b0\" font-size=\"10\">{WebUtility.HtmlEncode(Truncate(srcText, 26))}</text>");
            }

            sb.AppendLine("</svg>");
            return sb.ToString();
        }

        private Checkpoint Capture() =>
            new(sim.CaptureSnapshot(), cycle, sequence, (long?[])stageTokens.Clone(), pending.ToArray(), samples.Count);

        private void Restore(Checkpoint cp)
        {
            sim.RestoreSnapshot(cp.Simulator);
            cycle = cp.Cycle;
            sequence = cp.Sequence;
            stageTokens = (long?[])cp.StageTokens.Clone();
            pending.Clear();
            foreach (var id in cp.Pending) pending.Enqueue(id);
            if (samples.Count > cp.SampleCount)
                samples.RemoveRange(cp.SampleCount, samples.Count - cp.SampleCount);
        }

        private static string Truncate(string? s, int max) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..(max - 1)] + "~");

        private static string ToBinary(BigInteger val, int width)
        {
            var chars = new char[width];
            for (int i = 0; i < width; i++)
                chars[width - 1 - i] = ((val >> i) & 1) != 0 ? '1' : '0';
            return new string(chars);
        }
    }
}
