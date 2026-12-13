using System.Linq.Expressions;
using SharpHDL.Core.Rtl;

namespace SharpHDL.HLS;

/// <summary>One registered stage transition inside a lowered pipelined datapath.</summary>
public sealed record StageEdge(int FromStage, int ToStage, string RegisterName);

/// <summary>
/// Machine-checkable retiming witness emitted by <see cref="CilToRtlBridge"/> and validated
/// against the exact <c>PipelineRetiming.ValidSchedule</c> Dafny invariant at the .NET boundary.
/// </summary>
public sealed record RetimingWitness(
    int OperatorDepth,
    int TotalLatency,
    IReadOnlyList<StageEdge> StageEdges,
    bool IsValid,
    string ExpressionSummary);

/// <summary>
/// .NET boundary validator mirroring <c>PipelineRetiming.VerifyRetimingSchedule</c> in
/// <c>tests/dafny/PipelineRetiming.dfy</c>.
/// </summary>
public static class RetimingScheduleValidator
{
    public static bool Validate(int operatorDepth, int targetLatency, IReadOnlyList<StageEdge> edges)
    {
        if (operatorDepth < 0 || targetLatency < operatorDepth || edges is null)
            return false;
        foreach (var e in edges)
        {
            if (e.FromStage < 0 || e.FromStage >= e.ToStage || e.ToStage > targetLatency)
                return false;
        }
        return true;
    }
}

/// <summary>
/// Result of lowering a pure C# arithmetic/bitwise expression into both a zero-latency combinational
/// golden reference <see cref="Component"/> and a balanced, latency-<see cref="LatencyCycles"/> pipelined
/// <see cref="Component"/> (plus an optional elastic ready/valid stream wrapper and retiming witness),
/// ready for formal equivalence verification via <c>veloformal equiv --latency-gold &lt;L&gt;</c>.
/// </summary>
public sealed record CilAcceleratorPair(
    Component GoldReference,
    Component PipelinedImplementation,
    Component ElasticStreamWrapper,
    int LatencyCycles,
    int ResultWidth,
    IReadOnlyList<(string Name, int Width)> Inputs,
    RetimingWitness? Witness = null);

/// <summary>
/// Bridges behavioral C# expressions (from <c>SharpHDL.HLS</c>) directly into Amaranth-style
/// <see cref="SharpHDL.Core.Rtl"/> components, closing the gap between behavioral HLS kernels
/// and multi-clock SoC integration with push-button VeloFormal <c>equiv</c> sign-off.
/// </summary>
public static class CilToRtlBridge
{
    /// <summary>
    /// Lower a pure C# scalar lambda (e.g. <c>(uint a, uint b, uint c) =&gt; (a * b) + c</c>) into:
    /// <list type="bullet">
    ///   <item><c>GoldReference</c>: zero-latency combinational reference <see cref="Component"/></item>
    ///   <item><c>PipelinedImplementation</c>: balanced multi-stage pipelined <see cref="Component"/> with exact latency <c>L</c></item>
    ///   <item><c>ElasticStreamWrapper</c>: ready/valid <see cref="StreamSkidBuffer"/>-buffered stream accelerator</item>
    ///   <item><c>Witness</c>: Dafny-validated <see cref="RetimingWitness"/> recording every stage cut</item>
    /// </list>
    /// </summary>
    public static CilAcceleratorPair CompileExpression(
        LambdaExpression expression,
        IReadOnlyDictionary<string, int> inputWidths,
        int resultWidth,
        string domain = "sync",
        bool resetLess = true,
        int minLatency = 0,
        bool balanceExpressions = true)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(inputWidths);
        if (resultWidth is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(resultWidth), "ResultWidth must be in 1..64.");
        if (minLatency < 0 || minLatency > 64)
            throw new ArgumentOutOfRangeException(nameof(minLatency), "minLatency must be in 0..64.");

        var inputs = new List<(string Name, int Width)>();
        foreach (var p in expression.Parameters)
        {
            string name = p.Name ?? throw new ArgumentException("Lambda parameters must be named.");
            if (!inputWidths.TryGetValue(name, out int w) || w is < 1 or > 64)
                throw new ArgumentException($"Missing or invalid width for parameter '{name}'.");
            inputs.Add((name, w));
        }

        var scheduledBody = balanceExpressions
            ? HlsExpressionOptimizer.BalanceExpression(expression.Body)
            : expression.Body;
        var scheduledLambda = ReferenceEquals(scheduledBody, expression.Body)
            ? expression
            : Expression.Lambda(expression.Type, scheduledBody, expression.Parameters);

        int depth = ComputeOpDepth(scheduledBody);
        int latency = Math.Max(Math.Max(1, depth), minLatency);
        var stageEdges = CollectScheduleEdges(scheduledBody, latency);
        bool valid = RetimingScheduleValidator.Validate(depth, latency, stageEdges);
        if (!valid)
            throw new InvalidOperationException("Internal retiming schedule invariant violation.");

        var witness = new RetimingWitness(depth, latency, stageEdges, valid, scheduledLambda.ToString());

        var gold = new ExpressionReferenceComponent(expression, inputs, resultWidth, domain, resetLess);
        var pipe = new PipelinedExpressionComponent(scheduledLambda, inputs, resultWidth, latency, domain, resetLess);
        var stream = new ElasticAcceleratorComponent(pipe, inputs, resultWidth, latency, domain);

        return new CilAcceleratorPair(gold, pipe, stream, latency, resultWidth, inputs, witness);
    }

    private static IReadOnlyList<StageEdge> CollectScheduleEdges(Expression body, int targetLatency)
    {
        var edges = new List<StageEdge>();
        int regIdx = 0;

        int Walk(Expression expr)
        {
            switch (expr)
            {
                case ParameterExpression or ConstantExpression:
                    return 0;
                case UnaryExpression u when u.NodeType == ExpressionType.Convert:
                    return Walk(u.Operand);
                case UnaryExpression u:
                {
                    int s = Walk(u.Operand);
                    edges.Add(new StageEdge(s, s + 1, $"hls_s{s + 1}_r{++regIdx}"));
                    return s + 1;
                }
                case BinaryExpression b:
                {
                    int ls = Walk(b.Left);
                    int rs = Walk(b.Right);
                    int align = Math.Max(ls, rs);
                    AddDelayEdges(ls, align);
                    AddDelayEdges(rs, align);
                    edges.Add(new StageEdge(align, align + 1, $"hls_s{align + 1}_r{++regIdx}"));
                    return align + 1;
                }
                case ConditionalExpression c:
                {
                    int ts = Walk(c.Test);
                    int wts = Walk(c.IfTrue);
                    int wfs = Walk(c.IfFalse);
                    int align = Math.Max(ts, Math.Max(wts, wfs));
                    AddDelayEdges(ts, align);
                    AddDelayEdges(wts, align);
                    AddDelayEdges(wfs, align);
                    edges.Add(new StageEdge(align, align + 1, $"hls_s{align + 1}_r{++regIdx}"));
                    return align + 1;
                }
                default:
                    throw new NotSupportedException($"Unsupported C# expression node '{expr.NodeType}' in CilToRtlBridge.");
            }
        }

        void AddDelayEdges(int from, int to)
        {
            for (int s = from; s < to; s++)
                edges.Add(new StageEdge(s, s + 1, $"hls_d{s + 1}_r{++regIdx}"));
        }

        int finalStage = Walk(body);
        AddDelayEdges(finalStage, targetLatency);
        return edges.AsReadOnly();
    }

    private static int ComputeOpDepth(Expression expr) => expr switch
    {
        ParameterExpression or ConstantExpression => 0,
        UnaryExpression u when u.NodeType == ExpressionType.Convert => ComputeOpDepth(u.Operand),
        UnaryExpression u => 1 + ComputeOpDepth(u.Operand),
        BinaryExpression b => 1 + Math.Max(ComputeOpDepth(b.Left), ComputeOpDepth(b.Right)),
        ConditionalExpression c => 1 + Math.Max(ComputeOpDepth(c.Test), Math.Max(ComputeOpDepth(c.IfTrue), ComputeOpDepth(c.IfFalse))),
        _ => throw new NotSupportedException($"Unsupported C# expression node '{expr.NodeType}' in CilToRtlBridge.")
    };

    private static Value LowerExpr(
        Expression expr,
        IReadOnlyDictionary<string, Value> env,
        int targetWidth)
    {
        switch (expr)
        {
            case ParameterExpression p:
                return env[p.Name!];
            case ConstantExpression c:
                long val = Convert.ToInt64(c.Value);
                return new Const(val, Shape.Unsigned(targetWidth));
            case UnaryExpression u when u.NodeType == ExpressionType.Convert:
                return LowerExpr(u.Operand, env, targetWidth);
            case UnaryExpression u when u.NodeType == ExpressionType.OnesComplement:
                return (~LowerExpr(u.Operand, env, targetWidth)).Resize(Shape.Unsigned(targetWidth));
            case BinaryExpression b:
            {
                var l = LowerExpr(b.Left, env, targetWidth);
                var r = LowerExpr(b.Right, env, targetWidth);
                return b.NodeType switch
                {
                    ExpressionType.Add or ExpressionType.AddChecked => (l + r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.Subtract or ExpressionType.SubtractChecked => (l - r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.Multiply or ExpressionType.MultiplyChecked => (l * r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.And => (l & r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.Or => (l | r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.ExclusiveOr => (l ^ r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.LeftShift => l.ShiftLeft(r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.RightShift => l.ShiftRight(r).Resize(Shape.Unsigned(targetWidth)),
                    ExpressionType.Equal => l.Eq(r),
                    ExpressionType.NotEqual => l.Ne(r),
                    ExpressionType.LessThan => l.Lt(r),
                    ExpressionType.LessThanOrEqual => l.Le(r),
                    ExpressionType.GreaterThan => l.Gt(r),
                    ExpressionType.GreaterThanOrEqual => l.Ge(r),
                    _ => throw new NotSupportedException($"Unsupported binary op '{b.NodeType}'.")
                };
            }
            case ConditionalExpression cond:
            {
                var t = LowerExpr(cond.Test, env, 1).Bool();
                var wt = LowerExpr(cond.IfTrue, env, targetWidth).Resize(Shape.Unsigned(targetWidth));
                var wf = LowerExpr(cond.IfFalse, env, targetWidth).Resize(Shape.Unsigned(targetWidth));
                return Value.Mux(t, wt, wf);
            }
            default:
                throw new NotSupportedException($"Unsupported C# expression node '{expr.NodeType}'.");
        }
    }

    private static Signature BuildDatapathSignature(IReadOnlyList<(string Name, int Width)> inputs, int resultWidth)
    {
        var members = new List<SignatureMember>();
        foreach (var (name, width) in inputs)
            members.Add(Signature.In(name, Shape.Unsigned(width)));
        members.Add(Signature.Out("y", Shape.Unsigned(resultWidth)));
        return new Signature(members);
    }

    private sealed class ExpressionReferenceComponent : Component
    {
        private readonly LambdaExpression expression;
        private readonly IReadOnlyList<(string Name, int Width)> inputs;
        private readonly int resultWidth;
        private readonly string domain;
        private readonly bool resetLess;

        public ExpressionReferenceComponent(
            LambdaExpression expression,
            IReadOnlyList<(string Name, int Width)> inputs,
            int resultWidth,
            string domain,
            bool resetLess)
            : base(BuildDatapathSignature(inputs, resultWidth))
        {
            this.expression = expression;
            this.inputs = inputs;
            this.resultWidth = resultWidth;
            this.domain = domain;
            this.resetLess = resetLess;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain(domain, resetLess: resetLess));
            var keepClk = RtlSignal.Bit("ref_keep_clk");
            m.Domain(domain).Next(keepClk, 1);

            var env = inputs.ToDictionary(i => i.Name, i => (Value)Port(i.Name), StringComparer.Ordinal);
            var val = LowerExpr(expression.Body, env, resultWidth).Resize(Shape.Unsigned(resultWidth));
            m.Comb.Drive(Port("y"), val);
            return m;
        }
    }

    private sealed class PipelinedExpressionComponent : Component
    {
        private readonly LambdaExpression expression;
        private readonly IReadOnlyList<(string Name, int Width)> inputs;
        private readonly int resultWidth;
        private readonly int latency;
        private readonly string domain;
        private readonly bool resetLess;

        public PipelinedExpressionComponent(
            LambdaExpression expression,
            IReadOnlyList<(string Name, int Width)> inputs,
            int resultWidth,
            int latency,
            string domain,
            bool resetLess)
            : base(BuildDatapathSignature(inputs, resultWidth))
        {
            this.expression = expression;
            this.inputs = inputs;
            this.resultWidth = resultWidth;
            this.latency = latency;
            this.domain = domain;
            this.resetLess = resetLess;
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            m.AddDomain(new ClockDomain(domain, resetLess: resetLess));
            var dom = m.Domain(domain);

            int regIdx = 0;

            // Lower expression into balanced registered stages, inserting delay FFs on shorter branches
            // so every path from primary inputs to y has exact cycle latency == this.latency.
            (Value Val, int Stage) LowerBalanced(Expression expr)
            {
                switch (expr)
                {
                    case ParameterExpression p:
                        return (Port(p.Name!), 0);
                    case ConstantExpression c:
                        return (new Const(Convert.ToInt64(c.Value), Shape.Unsigned(resultWidth)), 0);
                    case UnaryExpression u when u.NodeType == ExpressionType.Convert:
                        return LowerBalanced(u.Operand);
                    case UnaryExpression u when u.NodeType == ExpressionType.OnesComplement:
                    {
                        var (opVal, opStage) = LowerBalanced(u.Operand);
                        var reg = RtlSignal.Unsigned(resultWidth, $"hls_s{opStage + 1}_r{++regIdx}");
                        dom.Next(reg, (~opVal).Resize(Shape.Unsigned(resultWidth)));
                        return (reg, opStage + 1);
                    }
                    case BinaryExpression b:
                    {
                        var (lv, ls) = LowerBalanced(b.Left);
                        var (rv, rs) = LowerBalanced(b.Right);
                        int align = Math.Max(ls, rs);
                        lv = DelayTo(lv, ls, align);
                        rv = DelayTo(rv, rs, align);
                        int outStage = align + 1;
                        bool isCmp = b.NodeType is ExpressionType.Equal or ExpressionType.NotEqual
                            or ExpressionType.LessThan or ExpressionType.LessThanOrEqual
                            or ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual;
                        int w = isCmp ? 1 : resultWidth;
                        Value comb = b.NodeType switch
                        {
                            ExpressionType.Add or ExpressionType.AddChecked => (lv + rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.Subtract or ExpressionType.SubtractChecked => (lv - rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.Multiply or ExpressionType.MultiplyChecked => (lv * rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.And => (lv & rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.Or => (lv | rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.ExclusiveOr => (lv ^ rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.LeftShift => lv.ShiftLeft(rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.RightShift => lv.ShiftRight(rv).Resize(Shape.Unsigned(w)),
                            ExpressionType.Equal => lv.Eq(rv),
                            ExpressionType.NotEqual => lv.Ne(rv),
                            ExpressionType.LessThan => lv.Lt(rv),
                            ExpressionType.LessThanOrEqual => lv.Le(rv),
                            ExpressionType.GreaterThan => lv.Gt(rv),
                            ExpressionType.GreaterThanOrEqual => lv.Ge(rv),
                            _ => throw new NotSupportedException($"Unsupported binary op '{b.NodeType}'.")
                        };
                        var reg = RtlSignal.Unsigned(w, $"hls_s{outStage}_r{++regIdx}");
                        dom.Next(reg, comb);
                        return (reg, outStage);
                    }
                    case ConditionalExpression cond:
                    {
                        var (tv, ts) = LowerBalanced(cond.Test);
                        var (wtv, wts) = LowerBalanced(cond.IfTrue);
                        var (wfv, wfs) = LowerBalanced(cond.IfFalse);
                        int align = Math.Max(ts, Math.Max(wts, wfs));
                        tv = DelayTo(tv, ts, align).Bool();
                        wtv = DelayTo(wtv, wts, align).Resize(Shape.Unsigned(resultWidth));
                        wfv = DelayTo(wfv, wfs, align).Resize(Shape.Unsigned(resultWidth));
                        var reg = RtlSignal.Unsigned(resultWidth, $"hls_s{align + 1}_r{++regIdx}");
                        dom.Next(reg, Value.Mux(tv, wtv, wfv));
                        return (reg, align + 1);
                    }
                    default:
                        throw new NotSupportedException($"Unsupported C# expression node '{expr.NodeType}'.");
                }
            }

            Value DelayTo(Value v, int fromStage, int toStage)
            {
                Value cur = v;
                for (int s = fromStage; s < toStage; s++)
                {
                    var d = RtlSignal.Unsigned(cur.Width, $"hls_d{s + 1}_r{++regIdx}");
                    dom.Next(d, cur);
                    cur = d;
                }
                return cur;
            }

            var (resVal, resStage) = LowerBalanced(expression.Body);
            resVal = DelayTo(resVal, resStage, latency);
            m.Comb.Drive(Port("y"), resVal.Resize(Shape.Unsigned(resultWidth)));
            return m;
        }
    }

    private sealed class ElasticAcceleratorComponent : Component
    {
        private readonly Component kernel;
        private readonly IReadOnlyList<(string Name, int Width)> inputs;
        private readonly int resultWidth;
        private readonly int latency;
        private readonly string domain;

        public ElasticAcceleratorComponent(
            Component kernel,
            IReadOnlyList<(string Name, int Width)> inputs,
            int resultWidth,
            int latency,
            string domain)
            : base(BuildStreamSig(inputs, resultWidth))
        {
            this.kernel = kernel;
            this.inputs = inputs;
            this.resultWidth = resultWidth;
            this.latency = latency;
            this.domain = domain;
        }

        private static Signature BuildStreamSig(IReadOnlyList<(string Name, int Width)> inputs, int resultWidth)
        {
            int packedInWidth = inputs.Sum(i => i.Width);
            return new Signature([
                Signature.In("in", StreamSignature.Unsigned(packedInWidth)),
                Signature.Out("out", StreamSignature.Unsigned(resultWidth))
            ]);
        }

        public override RtlModule Elaborate(IPlatform? platform)
        {
            var m = new RtlModule();
            var dom = m.Domain(domain);

            var outSkid = new StreamSkidBuffer(Shape.Unsigned(resultWidth), domain, prefix: "out_skid");
            m.Submodules["kernel"] = kernel;
            m.Submodules["out_skid"] = outSkid;

            var inPort = SubPort("in");
            var outPort = SubPort("out");
            var stall = ~outSkid.Input.Signal("ready");
            m.Comb.Drive(inPort.Signal("ready"), ~stall);

            // Slice packed input stream payload into named kernel inputs.
            var inPayload = inPort.Signal("payload");
            int offset = 0;
            foreach (var (name, width) in inputs)
            {
                m.Comb.Drive(kernel.Ports.Signal(name), inPayload[offset..(offset + width)]);
                offset += width;
            }

            // Valid shift chain tracking pipeline latency into the output elastic skid buffer.
            Value curValid = inPort.Signal("valid") & ~stall;
            for (int i = 0; i < latency; i++)
            {
                var vReg = RtlSignal.Bit($"pipe_v_{i}");
                dom.Next(vReg, curValid);
                curValid = vReg;
            }

            m.Comb.Drive(outSkid.Input.Signal("valid"), curValid);
            m.Comb.Drive(outSkid.Input.Signal("payload"), kernel.Ports.Signal("y"));
            Wiring.Connect(m, outPort, outSkid.Output, passThrough: true);

            return m;
        }
    }
}
