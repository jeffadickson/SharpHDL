#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Numerics;
using SharpHDL.HLS;

namespace SharpHDL;

public static partial class CilCompiler
{
    /// <summary>
    /// Compile a statically indexed reduction over two byte RAMs into a single
    /// clock Core machine. The expression receives the accumulator and two RAM
    /// words. Each enabled edge advances one phase. Completion parks until reset.
    /// </summary>
    /// <remarks>Arithmetic wraps modulo 256. Reusing the same array binds one
    /// physical bank. Reset clears the accumulator and retains committed stores.
    /// No host delegate is compiled or executed. Indices must be known at build time.</remarks>
    /// <param name="name">Hardware module identifier.</param>
    /// <param name="left">Initial data bank, also the destination for optional stores.</param>
    /// <param name="right">Second operand bank, addressed by iteration number.</param>
    /// <param name="indices">Left bank address for each iteration.</param>
    /// <param name="body">Unchecked addition, subtraction and multiplication over the three arguments.</param>
    /// <param name="writeBack">Store each new accumulator at its left address.</param>
    /// <returns>Lowered hardware and the checked schedule in enabled rising edges.</returns>
    public static (ScheduledHardwareDesign Design, ScheduledRegionPlan Plan) BuildScheduledRamLoop(
        string name, byte[] left, byte[] right, IReadOnlyList<int> indices,
        Expression<Func<int,int,int,int>> body, bool writeBack = false)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(body);
        if (left.Length is < 1 or > 65536 || right.Length is < 1 or > 65536 ||
            indices.Count is < 1 or > 24 || indices.Count > right.Length)
            throw new ArgumentException("Require 1..24 iterations, one right word per iteration and 1..65536 words per bank.");
        var addresses = indices.ToArray();
        for (int i = 0; i < addresses.Length; i++)
            if ((uint)addresses[i] >= left.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), $"Iteration {i} exceeds left RAM bounds.");

        var b = new ScheduledMachineBuilder(name);
        var advance = b.Input("advance", 1);
        var one = b.Constant(1, 1);
        ScheduledMemory Bank(string id, byte[] words) =>
            b.Memory(id, 8, words.Length, words.Select(x => (BigInteger)x));
        var a = Bank("data_ram", left);
        var c = ReferenceEquals(left, right) ? a : Bank("operand_ram", right);
        var sum = b.Register("acc", 8);
        var operations = new List<ScheduledOperationBlock>();
        ScheduledArithmeticResource? multiplier = null;
        ScheduledValue Address(int length, int index) =>
            b.Constant(Math.Max(1, BitOperations.Log2((uint)(length - 1)) + 1), index);

        for (int i = 0; i < addresses.Length; i++)
        {
            string id = "iter_" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            var x = b.Register(id + "_x", 8);
            var y = b.Register(id + "_y", 8);
            var address = Address(left.Length, addresses[i]);
            operations.Add(b.Operation(id + "_left").Read(a, address, x, one));
            operations.Add(b.Operation(id + "_right").Read(c, Address(right.Length, i), y, one));

            // Truncation commutes with these ring operations. Reject checked
            // arithmetic and arbitrary calls instead of evaluating user code.
            int budget = 64;
            ScheduledValue Translate(Expression expression)
            {
                if (--budget < 0) throw new NotSupportedException("Loop expression exceeds 64 nodes.");
                if (expression == body.Parameters[0]) return sum.Value;
                if (expression == body.Parameters[1]) return x.Value;
                if (expression == body.Parameters[2]) return y.Value;
                if (expression is ConstantExpression { Value: int n }) return b.Constant(8, n & 255);
                if (expression is not BinaryExpression { Method: null } binary ||
                    binary.NodeType is not (ExpressionType.Add or ExpressionType.Subtract or ExpressionType.Multiply))
                    throw new NotSupportedException($"Unsupported loop expression {expression.NodeType} at iteration {i}.");
                var lhs = Translate(binary.Left);
                var rhs = Translate(binary.Right);
                if (binary.NodeType == ExpressionType.Add) return lhs.Add(rhs);
                if (binary.NodeType == ExpressionType.Subtract) return lhs.Subtract(rhs);
                multiplier ??= b.IterativeMultiplier("shared_mul", 8);
                string key = id + "_product_" + operations.Count;
                var product = b.Register(key, 8);
                var op = b.Operation(key + "_issue");
                operations.Add(op.Assign(product, op.Compute(multiplier, lhs, rhs)));
                return product.Value;
            }

            var next = Translate(body.Body);
            operations.Add(b.Operation(id + "_commit").Assign(sum, next));
            if (writeBack) operations.Add(b.Operation(id + "_store").Write(a, address, sum.Value, one));
        }
        var plan = b.ScheduleRegion("loop", operations.ToArray());
        plan.ValidateAssignments(plan.Starts);
        b.Output("result", sum.Value);
        b.Output("done", b.InState(plan.Done));
        return (b.Lower(advance), plan);
    }
}
