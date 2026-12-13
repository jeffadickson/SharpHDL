using System.Globalization;
using System.Text;
using SharpHDL.Core.Rtl;

namespace SharpHDL.RTL;

/// <summary>
/// Structural Verilog emitter and Graphviz DOT / pure-C# SVG diagram exporters
/// for lowered <see cref="GateNetlist"/>s and elaborated <see cref="RtlDesign"/> hierarchies
/// (<c>PAR-005</c>, <c>PAR-012</c>, <c>VIZ-005</c>, <c>ENV-003</c>, <c>ENV-004</c>).
/// </summary>
public static class GateNetlistEmitter
{
    private const string GateConeBanner = "Generic AIG Gate Cone (pre-techmap, analytical depth)";

    /// <summary>
    /// Emits synthesizable IEEE 1364 Verilog implementing the lowered AIG combinational logic
    /// and multi-domain synchronous/asynchronous flip-flops.
    /// </summary>
    public static string EmitVerilog(GateNetlist netlist, string? moduleName = null) =>
        EmitVerilogWithDiagnostics(netlist, moduleName).Verilog;

    /// <summary>
    /// Emits structural gate-level Verilog together with any identifier-sanitization diagnostics.
    /// </summary>
    public static VerilogEmitResult EmitVerilogWithDiagnostics(GateNetlist netlist, string? moduleName = null)
    {
        ArgumentNullException.ThrowIfNull(netlist);

        var diagnostics = new List<VerilogNamingDiagnostic>();
        string rawModName = string.IsNullOrWhiteSpace(moduleName) ? netlist.Name : moduleName;
        string modName = VerilogNameSanitizer.SanitizeModuleName(rawModName, $"module:{rawModName}", diagnostics);
        string scope = $"module:{modName}";

        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var portDecls = new List<string>();
        var varExpr = new Dictionary<int, string>();

        // 1. Domain clocks and resets (matching MultiDomainVerilogEmitter port ordering & names).
        var domainWireByRawName = new Dictionary<string, string>(StringComparer.Ordinal);
        var domClkWire = new Dictionary<string, string>(StringComparer.Ordinal);
        var domRstWire = new Dictionary<string, string>(StringComparer.Ordinal);

        string DeclareDomainInput(string rawName)
        {
            if (domainWireByRawName.TryGetValue(rawName, out var existing))
                return existing;
            string sanitized = VerilogNameSanitizer.SanitizeIdentifier(rawName, usedIds, scope, diagnostics);
            domainWireByRawName[rawName] = sanitized;
            portDecls.Add($"  input wire {sanitized}");
            return sanitized;
        }

        foreach (var dom in netlist.Domains.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            domClkWire[dom.Name] = DeclareDomainInput(dom.ClkName);
            if (dom.RstName is not null)
            {
                string rstWire = DeclareDomainInput(dom.RstName);
                domRstWire[dom.Name] = rstWire;
                if (dom.ResetInputVarId is int rstVar)
                    varExpr[rstVar] = rstWire;
            }
        }

        // 2. Primary input ports.
        foreach (var p in netlist.Inputs)
        {
            string portId = VerilogNameSanitizer.SanitizeIdentifier(p.Name, usedIds, scope, diagnostics);
            string signed = p.Shape.Signed ? " signed" : "";
            string range = RangeStr(p.Shape.Width);
            portDecls.Add($"  input wire{signed}{range} {portId}");

            if (p.Shape.Width == 1)
            {
                varExpr[p.VarIds[0]] = portId;
            }
            else
            {
                for (int b = 0; b < p.VarIds.Count; b++)
                    varExpr[p.VarIds[b]] = $"{portId}[{b}]";
            }
        }

        // 3. Primary output ports.
        var outputWireNames = new List<(GateOutputPort Port, string WireName)>(netlist.Outputs.Count);
        foreach (var o in netlist.Outputs)
        {
            string portId = VerilogNameSanitizer.SanitizeIdentifier(o.Name, usedIds, scope, diagnostics);
            string signed = o.Shape.Signed ? " signed" : "";
            string range = RangeStr(o.Shape.Width);
            portDecls.Add($"  output wire{signed}{range} {portId}");
            outputWireNames.Add((o, portId));
        }

        // 4. Allocate internal names for flip-flop state variables and AND gates.
        var dffNames = new List<(GateDff Dff, string RegName)>(netlist.Dffs.Count);
        foreach (var dff in netlist.Dffs)
        {
            string regName = AllocUniqueInternal($"dff_{dff.StateVarId}", usedIds);
            varExpr[dff.StateVarId] = regName;
            dffNames.Add((dff, regName));
        }

        var gateWireNames = new List<(AigNode Gate, string WireName)>(netlist.AndGates.Count);
        foreach (var gate in netlist.AndGates)
        {
            string wireName = AllocUniqueInternal($"g_{gate.VarId}", usedIds);
            varExpr[gate.VarId] = wireName;
            gateWireNames.Add((gate, wireName));
        }

        string EmitLit(AigLit lit)
        {
            if (lit == AigLit.False) return "1'b0";
            if (lit == AigLit.True) return "1'b1";
            if (!varExpr.TryGetValue(lit.Var, out var sym))
                throw new InvalidOperationException($"Unresolved AIG variable v{lit.Var} while emitting Verilog for '{netlist.Name}'.");
            return lit.IsInverted ? $"~{sym}" : sym;
        }

        var sb = new StringBuilder();
        sb.AppendLine("// Generated by SharpHDL.RTL (PAR-005 gate-level AIG Verilog backend)");
        sb.AppendLine("`timescale 1ns/1ps");
        sb.AppendLine();
        sb.AppendLine($"module {modName} (");
        if (portDecls.Count > 0)
            sb.AppendLine(string.Join(",\n", portDecls));
        sb.AppendLine(");");

        // Declare internal flip-flop state registers with power-up initialization.
        foreach (var (dff, regName) in dffNames)
        {
            string initVal = dff.InitBit ? "1'b1" : "1'b0";
            sb.AppendLine($"  reg {regName} = {initVal};");
        }

        // Declare internal AIG gate wires before assignments so synthesis tools never see forward references.
        foreach (var (_, wireName) in gateWireNames)
            sb.AppendLine($"  wire {wireName};");

        // Continuous assignments for topologically ordered 2-input AND gates.
        foreach (var (gate, wireName) in gateWireNames)
            sb.AppendLine($"  assign {wireName} = {EmitLit(gate.Left)} & {EmitLit(gate.Right)};");

        // Synchronous / asynchronous-reset DFF processes grouped by domain + reset configuration.
        var domByName = netlist.Domains.ToDictionary(d => d.Name, StringComparer.Ordinal);
        foreach (var group in dffNames.GroupBy(x => (x.Dff.DomainName, x.Dff.ResetLess, x.Dff.AsyncReset, x.Dff.ResetInputVarId)))
        {
            var dom = domByName[group.Key.DomainName];
            string clkWire = domClkWire[dom.Name];
            string clkEdge = dom.ClkEdge == ClockEdge.Pos ? "posedge" : "negedge";

            if (!group.Key.ResetLess && group.Key.AsyncReset && group.Key.ResetInputVarId is not null && domRstWire.TryGetValue(dom.Name, out var rstWire))
            {
                sb.AppendLine($"  always @({clkEdge} {clkWire} or posedge {rstWire}) begin");
                sb.AppendLine($"    if ({rstWire}) begin");
                foreach (var (dff, regName) in group)
                {
                    string initVal = dff.InitBit ? "1'b1" : "1'b0";
                    sb.AppendLine($"      {regName} <= {initVal};");
                }
                sb.AppendLine("    end else begin");
                foreach (var (dff, regName) in group)
                    sb.AppendLine($"      {regName} <= {EmitLit(dff.NextLit)};");
                sb.AppendLine("    end");
                sb.AppendLine("  end");
            }
            else
            {
                sb.AppendLine($"  always @({clkEdge} {clkWire}) begin");
                foreach (var (dff, regName) in group)
                    sb.AppendLine($"    {regName} <= {EmitLit(dff.NextLit)};");
                sb.AppendLine("  end");
            }
        }

        // Drive primary outputs directly from lowered AIG literals (MSB -> LSB).
        foreach (var (port, outName) in outputWireNames)
        {
            if (port.Bits.Count == 1)
            {
                sb.AppendLine($"  assign {outName} = {EmitLit(port.Bits[0])};");
            }
            else
            {
                var parts = new string[port.Bits.Count];
                for (int i = 0; i < port.Bits.Count; i++)
                    parts[i] = EmitLit(port.Bits[port.Bits.Count - 1 - i]);
                sb.AppendLine($"  assign {outName} = {{{string.Join(", ", parts)}}};");
            }
        }

        // Formal safety assertions under `ifdef FORMAL`.
        if (netlist.Assertions.Count > 0)
        {
            sb.AppendLine("`ifdef FORMAL");
            foreach (var assertion in netlist.Assertions)
            {
                string comment = string.IsNullOrWhiteSpace(assertion.Message)
                    ? ""
                    : $" // {assertion.Message.Replace('\r', ' ').Replace('\n', ' ')}";
                if (assertion.DomainName == "comb" || !domByName.TryGetValue(assertion.DomainName, out var dom))
                {
                    sb.AppendLine($"  always @(*) assert({EmitLit(assertion.Condition)});{comment}");
                }
                else
                {
                    string edge = dom.ClkEdge == ClockEdge.Pos ? "posedge" : "negedge";
                    sb.AppendLine($"  always @({edge} {domClkWire[dom.Name]}) assert({EmitLit(assertion.Condition)});{comment}");
                }
            }
            sb.AppendLine("`endif");
        }

        sb.AppendLine("endmodule");
        return new VerilogEmitResult(sb.ToString(), Array.AsReadOnly(diagnostics.ToArray()));
    }

    /// <summary>
    /// Exports a hierarchical Graphviz DOT diagram showing module structure, ports,
    /// clock domains, embedded memories, and external blackbox instances (<c>PAR-012</c>).
    /// </summary>
    public static string EmitHierarchyDot(RtlDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);

        var sb = new StringBuilder();
        string topTitle = string.IsNullOrWhiteSpace(design.Top.Name) ? "Top" : design.Top.Name;
        sb.AppendLine($"digraph \"{EscapeDot(topTitle)}_Hierarchy\" {{");
        sb.AppendLine("  rankdir=TB;");
        sb.AppendLine("  node [fontname=\"Helvetica\", fontsize=10];");
        sb.AppendLine("  edge [fontname=\"Helvetica\", fontsize=9, color=\"#455a64\"];");

        int nextId = 0;

        void Visit(Fragment frag, string? parentNodeId, string? instanceName)
        {
            string nodeId = $"frag_{nextId++}";
            string label = BuildFragmentSummaryText(frag, instanceName, multiLine: true);
            string fill = parentNodeId is null ? "#e3f2fd" : "#f1f8e9";
            string border = parentNodeId is null ? "#1565c0" : "#558b2f";
            sb.AppendLine($"  {nodeId} [shape=box, style=\"rounded,filled\", fillcolor=\"{fill}\", color=\"{border}\", label=\"{EscapeDot(label)}\"];");

            if (parentNodeId is not null)
                sb.AppendLine($"  {parentNodeId} -> {nodeId} [label=\"{EscapeDot(instanceName ?? frag.Name)}\"];");

            foreach (var bb in frag.Instances)
            {
                string bbId = $"bb_{nextId++}";
                string bbLabel = $"Blackbox: {bb.Name}\\nType: {bb.CellType}\\nPorts: {bb.Ports.Count}, Params: {bb.Parameters.Count}";
                sb.AppendLine($"  {bbId} [shape=component, style=\"filled\", fillcolor=\"#fff3e0\", color=\"#ef6c00\", label=\"{EscapeDot(bbLabel)}\"];");
                sb.AppendLine($"  {nodeId} -> {bbId} [style=dashed, label=\"blackbox\"];");
            }

            foreach (var (subName, child) in frag.Subfragments)
                Visit(child, nodeId, subName);
        }

        Visit(design.Top, parentNodeId: null, instanceName: null);
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Exports a self-contained pure-C# XML SVG block diagram of the elaborated module hierarchy
    /// (<c>PAR-012</c>, <c>VIZ-005</c>) without requiring an external Graphviz binary.
    /// </summary>
    public static string EmitHierarchySvg(RtlDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);

        var nodes = new List<HierarchyNode>();

        HierarchyNode BuildTree(Fragment frag, string? instanceName, int depth)
        {
            var node = new HierarchyNode(
                Id: nodes.Count,
                Title: instanceName is null ? frag.Name : $"{instanceName} : {frag.Name}",
                IsBlackbox: false,
                Lines: BuildFragmentSummaryLines(frag),
                EdgeLabel: instanceName ?? "",
                Depth: depth);
            nodes.Add(node);

            foreach (var bb in frag.Instances)
            {
                var bbNode = new HierarchyNode(
                    Id: nodes.Count,
                    Title: $"{bb.Name} : {bb.CellType}",
                    IsBlackbox: true,
                    Lines: new[]
                    {
                        "Blackbox IP",
                        $"Ports: {bb.Ports.Count}, Params: {bb.Parameters.Count}"
                    },
                    EdgeLabel: "blackbox",
                    Depth: depth + 1);
                nodes.Add(bbNode);
                node.Children.Add(bbNode);
            }

            foreach (var (subName, child) in frag.Subfragments)
                node.Children.Add(BuildTree(child, subName, depth + 1));

            return node;
        }

        var root = BuildTree(design.Top, instanceName: null, depth: 0);

        const double boxW = 260;
        const double boxH = 104;
        const double hGap = 32;
        const double vGap = 152;
        const double padX = 40;
        const double padTop = 76;

        double cursorX = padX;
        void Layout(HierarchyNode n)
        {
            if (n.Children.Count == 0)
            {
                n.CenterX = cursorX + boxW / 2.0;
                cursorX += boxW + hGap;
            }
            else
            {
                foreach (var c in n.Children) Layout(c);
                n.CenterX = (n.Children[0].CenterX + n.Children[^1].CenterX) / 2.0;
            }
            n.TopY = padTop + n.Depth * vGap;
        }

        Layout(root);

        int maxDepth = nodes.Max(n => n.Depth);
        double totalWidth = Math.Max(420, cursorX - hGap + padX);
        double totalHeight = padTop + (maxDepth + 1) * vGap + 30;

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{0:F0}\" height=\"{1:F0}\" viewBox=\"0 0 {0:F0} {1:F0}\">",
            totalWidth, totalHeight));
        sb.AppendLine("  <defs>");
        sb.AppendLine("    <marker id=\"hierArrow\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"7\" markerHeight=\"7\" orient=\"auto-start-reverse\">");
        sb.AppendLine("      <path d=\"M 0 1 L 10 5 L 0 9 z\" fill=\"#455a64\"/>");
        sb.AppendLine("    </marker>");
        sb.AppendLine("  </defs>");
        sb.AppendLine("  <rect x=\"0\" y=\"0\" width=\"100%\" height=\"100%\" fill=\"#fafafa\"/>");

        string headerText = $"RTL Module Hierarchy: {design.Top.Name} ({nodes.Count} block{(nodes.Count == 1 ? "" : "s")})";
        sb.AppendLine($"  <text x=\"24\" y=\"34\" font-family=\"Helvetica, Arial, sans-serif\" font-size=\"17\" font-weight=\"bold\" fill=\"#102a43\">{EscapeXml(headerText)}</text>");
        sb.AppendLine($"  <text x=\"24\" y=\"54\" font-family=\"Helvetica, Arial, sans-serif\" font-size=\"12\" fill=\"#486581\">{EscapeXml($"Domains: {string.Join(", ", design.Domains.Keys.OrderBy(k => k, StringComparer.Ordinal))}")}</text>");

        // Draw hierarchy edges first.
        foreach (var parent in nodes)
        {
            foreach (var child in parent.Children)
            {
                double x1 = parent.CenterX;
                double y1 = parent.TopY + boxH;
                double x2 = child.CenterX;
                double y2 = child.TopY - 2;
                double midY = (y1 + y2) / 2.0;
                string dash = child.IsBlackbox ? " stroke-dasharray=\"5,4\"" : "";
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  <path d=\"M {0:F1} {1:F1} C {0:F1} {2:F1}, {3:F1} {2:F1}, {3:F1} {4:F1}\" fill=\"none\" stroke=\"#455a64\" stroke-width=\"1.6\"{5} marker-end=\"url(#hierArrow)\"/>",
                    x1, y1, midY, x2, y2, dash));
                if (!string.IsNullOrWhiteSpace(child.EdgeLabel))
                {
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "  <text x=\"{0:F1}\" y=\"{1:F1}\" text-anchor=\"middle\" font-family=\"monospace\" font-size=\"10\" fill=\"#334e68\">{2}</text>",
                        (x1 + x2) / 2.0, midY - 4, EscapeXml(Truncate(child.EdgeLabel, 26))));
                }
            }
        }

        // Draw module/blackbox boxes.
        foreach (var node in nodes)
        {
            double x = node.CenterX - boxW / 2.0;
            double y = node.TopY;
            string fill = node.IsBlackbox ? "#fff3e0" : (node.Depth == 0 ? "#e3f2fd" : "#f1f8e9");
            string stroke = node.IsBlackbox ? "#ef6c00" : (node.Depth == 0 ? "#1565c0" : "#558b2f");
            string headerFill = node.IsBlackbox ? "#ffe0b2" : (node.Depth == 0 ? "#bbdefb" : "#dcedc8");

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  <rect x=\"{0:F1}\" y=\"{1:F1}\" width=\"{2:F1}\" height=\"{3:F1}\" rx=\"8\" ry=\"8\" fill=\"{4}\" stroke=\"{5}\" stroke-width=\"1.8\"/>",
                x, y, boxW, boxH, fill, stroke));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  <rect x=\"{0:F1}\" y=\"{1:F1}\" width=\"{2:F1}\" height=\"24\" rx=\"6\" ry=\"6\" fill=\"{3}\"/>",
                x + 1, y + 1, boxW - 2, headerFill));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  <text x=\"{0:F1}\" y=\"{1:F1}\" text-anchor=\"middle\" font-family=\"Helvetica, Arial, sans-serif\" font-size=\"12\" font-weight=\"bold\" fill=\"#102a43\">{2}</text>",
                node.CenterX, y + 17, EscapeXml(Truncate(node.Title, 32))));

            for (int i = 0; i < node.Lines.Length && i < 4; i++)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  <text x=\"{0:F1}\" y=\"{1:F1}\" font-family=\"monospace\" font-size=\"10\" fill=\"#243b53\">{2}</text>",
                    x + 10, y + 40 + i * 16, EscapeXml(Truncate(node.Lines[i], 36))));
            }
        }

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    /// <summary>
    /// Exports a Graphviz DOT schematic of the backward AIG cone-of-influence feeding
    /// <paramref name="outputName"/>[<paramref name="outputBit"/>], showing primary inputs,
    /// DFF cutpoints, 2-input AND gates, and complemented inverter bubbles.
    /// </summary>
    public static string EmitGateConeDot(GateNetlist netlist, string outputName, int outputBit = 0, int maxNodes = 64)
    {
        var cone = ExtractGateCone(netlist, outputName, outputBit, maxNodes);

        var sb = new StringBuilder();
        sb.AppendLine($"digraph \"GateCone_{EscapeDot(outputName)}_{outputBit}\" {{");
        sb.AppendLine("  rankdir=LR;");
        sb.AppendLine($"  label=\"{EscapeDot($"{GateConeBanner} — {netlist.Name}.{outputName}[{outputBit}] ({cone.Subtitle})")}\";");
        sb.AppendLine("  labelloc=t;");
        sb.AppendLine("  node [fontname=\"Helvetica\", fontsize=10];");
        sb.AppendLine("  edge [fontname=\"Helvetica\", fontsize=9];");

        if (cone.UsesConst)
            sb.AppendLine("  n_const [shape=diamond, style=\"filled\", fillcolor=\"#eceff1\", color=\"#455a64\", label=\"CONST 0\"];");

        foreach (var node in cone.Nodes)
        {
            string nodeId = $"n_{node.VarId}";
            switch (node.Kind)
            {
                case ConeNodeKind.PrimaryInput:
                    sb.AppendLine($"  {nodeId} [shape=box, style=\"filled\", fillcolor=\"#e8f5e9\", color=\"#2e7d32\", label=\"{EscapeDot(node.Label)}\"];");
                    break;
                case ConeNodeKind.Dff:
                    sb.AppendLine($"  {nodeId} [shape=box, style=\"filled\", fillcolor=\"#fff8e1\", color=\"#f57f17\", label=\"{EscapeDot(node.Label)}\"];");
                    break;
                case ConeNodeKind.AndGate:
                    sb.AppendLine($"  {nodeId} [shape=ellipse, style=\"filled\", fillcolor=\"#e3f2fd\", color=\"#1565c0\", label=\"{EscapeDot(node.Label)}\"];");
                    break;
                case ConeNodeKind.Truncated:
                    sb.AppendLine($"  {nodeId} [shape=box, style=\"dashed,filled\", fillcolor=\"#fbe9e7\", color=\"#d84315\", label=\"{EscapeDot(node.Label)}\"];");
                    break;
            }
        }

        string outNodeId = "n_out";
        sb.AppendLine($"  {outNodeId} [shape=doubleoctagon, style=\"filled\", fillcolor=\"#f3e5f5\", color=\"#6a1b9a\", label=\"{EscapeDot($"{outputName}[{outputBit}]")}\"];");

        foreach (var edge in cone.Edges)
        {
            string srcId = edge.SourceVarId == 0 ? "n_const" : $"n_{edge.SourceVarId}";
            string dstId = edge.TargetVarId is null ? outNodeId : $"n_{edge.TargetVarId.Value}";
            if (edge.Inverted)
                sb.AppendLine($"  {srcId} -> {dstId} [style=dashed, arrowhead=odot, color=\"#c62828\", label=\"inv\"];");
            else
                sb.AppendLine($"  {srcId} -> {dstId} [color=\"#37474f\"];");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// Exports a pure-C# XML SVG schematic of the backward AIG cone-of-influence feeding
    /// <paramref name="outputName"/>[<paramref name="outputBit"/>].
    /// </summary>
    public static string EmitGateConeSvg(GateNetlist netlist, string outputName, int outputBit = 0, int maxNodes = 64)
    {
        var cone = ExtractGateCone(netlist, outputName, outputBit, maxNodes);

        // Assign topological column (level 0 = inputs/DFFs/constants, max = output).
        var colMap = new Dictionary<int, int>(); // varId -> column (0 for const)
        if (cone.UsesConst) colMap[0] = 0;

        foreach (var n in cone.Nodes.OrderBy(n => n.VarId))
        {
            if (n.Kind != ConeNodeKind.AndGate)
            {
                colMap[n.VarId] = 0;
            }
            else
            {
                int lCol = colMap.TryGetValue(n.LeftVarId, out int lc) ? lc : 0;
                int rCol = colMap.TryGetValue(n.RightVarId, out int rc) ? rc : 0;
                colMap[n.VarId] = Math.Max(lCol, rCol) + 1;
            }
        }

        int maxGateCol = colMap.Count == 0 ? 0 : colMap.Values.Max();
        int outCol = maxGateCol + 1;

        var columns = new Dictionary<int, List<(int? VarId, string Label, ConeNodeKind Kind)>>();
        void AddToCol(int col, int? varId, string label, ConeNodeKind kind)
        {
            if (!columns.TryGetValue(col, out var list))
            {
                list = new List<(int?, string, ConeNodeKind)>();
                columns[col] = list;
            }
            list.Add((varId, label, kind));
        }

        if (cone.UsesConst)
            AddToCol(0, 0, "CONST 0", ConeNodeKind.Constant);
        foreach (var n in cone.Nodes)
            AddToCol(colMap[n.VarId], n.VarId, n.Label, n.Kind);
        AddToCol(outCol, null, $"{outputName}[{outputBit}]", ConeNodeKind.PrimaryOutput);

        const double nodeW = 124;
        const double nodeH = 42;
        const double colGap = 185;
        const double rowGap = 66;
        const double padX = 44;
        const double padTop = 84;

        int maxRows = columns.Values.Max(c => c.Count);
        double totalWidth = Math.Max(520, padX * 2 + outCol * colGap + nodeW);
        double contentHeight = maxRows * rowGap;
        double totalHeight = Math.Max(260, padTop + contentHeight + 52);

        var posByKey = new Dictionary<int, (double X, double Y)>(); // varId (0=const), -1=PO
        var renderedNodes = new List<(double X, double Y, string Label, ConeNodeKind Kind)>();

        for (int col = 0; col <= outCol; col++)
        {
            if (!columns.TryGetValue(col, out var items)) continue;
            double colHeight = items.Count * rowGap;
            double startY = padTop + (contentHeight - colHeight) / 2.0 + (rowGap - nodeH) / 2.0;
            double x = padX + col * colGap;

            for (int r = 0; r < items.Count; r++)
            {
                double y = startY + r * rowGap;
                var item = items[r];
                int key = item.VarId ?? -1;
                posByKey[key] = (x, y);
                renderedNodes.Add((x, y, item.Label, item.Kind));
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{0:F0}\" height=\"{1:F0}\" viewBox=\"0 0 {0:F0} {1:F0}\">",
            totalWidth, totalHeight));
        sb.AppendLine("  <defs>");
        sb.AppendLine("    <marker id=\"coneArrow\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"6\" markerHeight=\"6\" orient=\"auto-start-reverse\">");
        sb.AppendLine("      <path d=\"M 0 1 L 10 5 L 0 9 z\" fill=\"#455a64\"/>");
        sb.AppendLine("    </marker>");
        sb.AppendLine("  </defs>");
        sb.AppendLine("  <rect x=\"0\" y=\"0\" width=\"100%\" height=\"100%\" fill=\"#fafafa\"/>");

        sb.AppendLine($"  <text x=\"24\" y=\"32\" font-family=\"Helvetica, Arial, sans-serif\" font-size=\"16\" font-weight=\"bold\" fill=\"#102a43\">{EscapeXml(GateConeBanner)}</text>");
        string sub = $"{netlist.Name}.{outputName}[{outputBit}] — {cone.Subtitle}";
        sb.AppendLine($"  <text x=\"24\" y=\"52\" font-family=\"Helvetica, Arial, sans-serif\" font-size=\"12\" fill=\"#486581\">{EscapeXml(sub)}</text>");

        // Draw edges with inversion bubbles for complemented AIG pointers.
        foreach (var edge in cone.Edges)
        {
            var src = posByKey[edge.SourceVarId];
            var dst = posByKey[edge.TargetVarId ?? -1];
            double x1 = src.X + nodeW;
            double y1 = src.Y + nodeH / 2.0;
            double x2 = dst.X - 2;
            double y2 = dst.Y + nodeH / 2.0;
            double midX = (x1 + x2) / 2.0;
            string stroke = edge.Inverted ? "#c62828" : "#37474f";
            string dash = edge.Inverted ? " stroke-dasharray=\"5,3\"" : "";

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  <path d=\"M {0:F1} {1:F1} C {2:F1} {1:F1}, {2:F1} {3:F1}, {4:F1} {3:F1}\" fill=\"none\" stroke=\"{5}\" stroke-width=\"1.6\"{6} marker-end=\"url(#coneArrow)\"/>",
                x1, y1, midX, y2, x2, stroke, dash));

            if (edge.Inverted)
            {
                double bx = dst.X - 10;
                double by = y2;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  <circle cx=\"{0:F1}\" cy=\"{1:F1}\" r=\"4.5\" fill=\"#ffffff\" stroke=\"#c62828\" stroke-width=\"1.8\"/>",
                    bx, by));
            }
        }

        // Draw nodes.
        foreach (var rn in renderedNodes)
        {
            (string fill, string stroke) = rn.Kind switch
            {
                ConeNodeKind.PrimaryInput => ("#e8f5e9", "#2e7d32"),
                ConeNodeKind.Dff => ("#fff8e1", "#f57f17"),
                ConeNodeKind.AndGate => ("#e3f2fd", "#1565c0"),
                ConeNodeKind.PrimaryOutput => ("#f3e5f5", "#6a1b9a"),
                ConeNodeKind.Constant => ("#eceff1", "#455a64"),
                ConeNodeKind.Truncated => ("#fbe9e7", "#d84315"),
                _ => ("#ffffff", "#37474f")
            };

            if (rn.Kind == ConeNodeKind.AndGate)
            {
                double cx = rn.X + nodeW / 2.0;
                double cy = rn.Y + nodeH / 2.0;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  <ellipse cx=\"{0:F1}\" cy=\"{1:F1}\" rx=\"{2:F1}\" ry=\"{3:F1}\" fill=\"{4}\" stroke=\"{5}\" stroke-width=\"1.8\"/>",
                    cx, cy, nodeW / 2.0, nodeH / 2.0, fill, stroke));
            }
            else
            {
                string dash = rn.Kind == ConeNodeKind.Truncated ? " stroke-dasharray=\"4,3\"" : "";
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  <rect x=\"{0:F1}\" y=\"{1:F1}\" width=\"{2:F1}\" height=\"{3:F1}\" rx=\"6\" ry=\"6\" fill=\"{4}\" stroke=\"{5}\" stroke-width=\"1.8\"{6}/>",
                    rn.X, rn.Y, nodeW, nodeH, fill, stroke, dash));
            }

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  <text x=\"{0:F1}\" y=\"{1:F1}\" text-anchor=\"middle\" font-family=\"monospace\" font-size=\"11\" font-weight=\"bold\" fill=\"#102a43\">{2}</text>",
                rn.X + nodeW / 2.0, rn.Y + nodeH / 2.0 + 4, EscapeXml(Truncate(rn.Label, 17))));
        }

        // Legend bar at bottom.
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
            "  <text x=\"24\" y=\"{0:F1}\" font-family=\"Helvetica, Arial, sans-serif\" font-size=\"11\" fill=\"#627d98\">{1}</text>",
            totalHeight - 16,
            EscapeXml("Legend: Green=PI/Rst  Amber=DFF(Q)  Blue=AND2  Purple=PO  Red dashed+bubble=Inverted AIG edge")));

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    private static string RangeStr(int width) => width <= 1 ? "" : $" [{width - 1}:0]";

    private static string AllocUniqueInternal(string preferred, HashSet<string> usedIds)
    {
        string candidate = preferred;
        int suffix = 0;
        while (!usedIds.Add(candidate))
        {
            suffix++;
            candidate = $"{preferred}_{suffix}";
        }
        return candidate;
    }

    private static string BuildFragmentSummaryText(Fragment frag, string? instanceName, bool multiLine)
    {
        var lines = BuildFragmentSummaryLines(frag);
        string title = instanceName is null ? frag.Name : $"{instanceName} : {frag.Name}";
        if (!multiLine) return title;
        return title + "\n" + string.Join("\n", lines);
    }

    private static string[] BuildFragmentSummaryLines(Fragment frag)
    {
        int inCount = frag.Ports.Count(p => p.Direction == PortDirection.In);
        int outCount = frag.Ports.Count(p => p.Direction == PortDirection.Out);
        string doms = frag.Domains.Count == 0
            ? "comb"
            : string.Join(", ", frag.Domains.Keys.OrderBy(k => k, StringComparer.Ordinal));
        var lines = new List<string>
        {
            $"Ports: {inCount} in, {outCount} out",
            $"Domains: {doms}",
            $"Drivers: {frag.CombDrivers.Count} comb, {frag.SyncDrivers.Values.Sum(d => d.Count)} sync"
        };
        if (frag.Memories.Count > 0 || frag.Instances.Count > 0)
            lines.Add($"Mems: {frag.Memories.Count}, Blackboxes: {frag.Instances.Count}");
        return lines.ToArray();
    }

    private static ConeGraph ExtractGateCone(GateNetlist netlist, string outputName, int outputBit, int maxNodes)
    {
        ArgumentNullException.ThrowIfNull(netlist);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputName);
        if (maxNodes < 1)
            throw new ArgumentOutOfRangeException(nameof(maxNodes), "maxNodes must be at least 1.");

        var outPort = netlist.Outputs.FirstOrDefault(o => string.Equals(o.Name, outputName, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Output port '{outputName}' was not found on gate netlist '{netlist.Name}'.", nameof(outputName));

        if (outputBit < 0 || outputBit >= outPort.Bits.Count)
            throw new ArgumentOutOfRangeException(nameof(outputBit), $"Output bit {outputBit} is outside [0, {outPort.Bits.Count - 1}].");

        var gateByVar = new Dictionary<int, AigNode>(netlist.AndGates.Count);
        foreach (var g in netlist.AndGates) gateByVar[g.VarId] = g;

        var dffByVar = new Dictionary<int, GateDff>(netlist.Dffs.Count);
        foreach (var d in netlist.Dffs) dffByVar[d.StateVarId] = d;

        var piLabelByVar = new Dictionary<int, string>();
        foreach (var p in netlist.Inputs)
        {
            for (int b = 0; b < p.VarIds.Count; b++)
                piLabelByVar[p.VarIds[b]] = p.Shape.Width == 1 ? p.Name : $"{p.Name}[{b}]";
        }
        foreach (var dom in netlist.Domains)
        {
            if (dom.ResetInputVarId is int rstVar && dom.RstName is not null)
                piLabelByVar[rstVar] = $"{dom.RstName} (rst)";
        }

        AigLit rootLit = outPort.Bits[outputBit];
        var discovered = new HashSet<int>();
        var queue = new Queue<int>();
        var expanded = new List<ConeNode>();
        var edges = new List<ConeEdge>();
        bool usesConst = false;
        bool truncated = false;

        if (rootLit.IsConst)
        {
            usesConst = true;
            edges.Add(new ConeEdge(0, null, rootLit.IsInverted));
        }
        else
        {
            discovered.Add(rootLit.Var);
            queue.Enqueue(rootLit.Var);
            edges.Add(new ConeEdge(rootLit.Var, null, rootLit.IsInverted));
        }

        while (queue.Count > 0)
        {
            int v = queue.Dequeue();
            if (piLabelByVar.TryGetValue(v, out var piName))
            {
                expanded.Add(new ConeNode(v, piName, ConeNodeKind.PrimaryInput, 0, 0));
                continue;
            }
            if (dffByVar.TryGetValue(v, out var dff))
            {
                string label = $"{dff.SignalName}[{dff.BitIndex}] (Q)";
                expanded.Add(new ConeNode(v, label, ConeNodeKind.Dff, 0, 0));
                continue;
            }
            if (gateByVar.TryGetValue(v, out var gate))
            {
                bool hitCap = discovered.Count >= maxNodes;
                if (hitCap && (gate.Left.Var != 0 && !discovered.Contains(gate.Left.Var) || gate.Right.Var != 0 && !discovered.Contains(gate.Right.Var)))
                {
                    truncated = true;
                    expanded.Add(new ConeNode(v, $"... (v{v})", ConeNodeKind.Truncated, 0, 0));
                    continue;
                }

                expanded.Add(new ConeNode(v, $"AND v{v}", ConeNodeKind.AndGate, gate.Left.Var, gate.Right.Var));

                void EnqueueChild(AigLit child)
                {
                    if (child.IsConst)
                    {
                        usesConst = true;
                    }
                    else if (discovered.Add(child.Var))
                    {
                        queue.Enqueue(child.Var);
                    }
                    edges.Add(new ConeEdge(child.Var, v, child.IsInverted));
                }

                EnqueueChild(gate.Left);
                EnqueueChild(gate.Right);
                continue;
            }

            expanded.Add(new ConeNode(v, $"var_{v}", ConeNodeKind.PrimaryInput, 0, 0));
        }

        int gateCount = expanded.Count(n => n.Kind == ConeNodeKind.AndGate);
        int piCount = expanded.Count(n => n.Kind == ConeNodeKind.PrimaryInput);
        int dffCount = expanded.Count(n => n.Kind == ConeNodeKind.Dff);
        string truncSuffix = truncated ? $", truncated at {maxNodes} nodes" : "";
        string subtitle = $"{gateCount} AND2, {piCount} PI, {dffCount} DFF{truncSuffix}";

        return new ConeGraph(expanded, edges, usesConst, subtitle);
    }

    private static string EscapeDot(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string EscapeXml(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : string.Concat(text.AsSpan(0, maxLen - 3), "...");

    private sealed record HierarchyNode(
        int Id,
        string Title,
        bool IsBlackbox,
        string[] Lines,
        string EdgeLabel,
        int Depth)
    {
        public List<HierarchyNode> Children { get; } = new();
        public double CenterX { get; set; }
        public double TopY { get; set; }
    }

    private enum ConeNodeKind
    {
        Constant,
        PrimaryInput,
        Dff,
        AndGate,
        Truncated,
        PrimaryOutput
    }

    private sealed record ConeNode(int VarId, string Label, ConeNodeKind Kind, int LeftVarId, int RightVarId);
    private sealed record ConeEdge(int SourceVarId, int? TargetVarId, bool Inverted);
    private sealed record ConeGraph(
        List<ConeNode> Nodes,
        List<ConeEdge> Edges,
        bool UsesConst,
        string Subtitle);
}
