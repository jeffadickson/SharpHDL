using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Linq.Expressions;
using SharpHDL.Core;

namespace SharpHDL.HLS;

/// <summary>Result of canonical Core IR associative expression balancing.</summary>
public sealed record BalancedGraphResult(
    HardwareGraph Graph,
    IReadOnlyDictionary<int, int> NodeMap,
    int BalancedChains);

/// <summary>
/// Clean-room associative expression tree balancer and recurrence reassociator for
/// C# lambda expressions (<see cref="CilToRtlBridge"/>) and canonical <see cref="HardwareGraph"/>s
/// (<see cref="HlsElasticCompiler"/>). Reduces O(N) operator chains to O(log2 N) depth
/// and pushes loop-carried recurrences to the outermost reduction step.
/// </summary>
public static class HlsExpressionOptimizer
{
    /// <summary>
    /// Flatten associative chains of <c>Add</c>, <c>AddChecked</c>, <c>And</c>, <c>Or</c>,
    /// or <c>ExclusiveOr</c> having at least <paramref name="minTerms"/> operands into
    /// height-balanced binary trees of depth <c>ceil(log2(N))</c>.
    /// </summary>
    public static Expression BalanceExpression(Expression body, int minTerms = 4)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (minTerms < 2)
            throw new ArgumentOutOfRangeException(nameof(minTerms), "minTerms must be >= 2.");
        return Visit(body, minTerms);
    }

    /// <summary>
    /// Reassociate an associative reduction chain (such as <c>((acc + a) + b) + c</c>)
    /// so non-recurrent operands form a balanced tree and the loop-carried parameter
    /// <paramref name="recurrenceParamName"/> participates only in the single final addition.
    /// </summary>
    public static Expression ReassociateRecurrence(
        Expression body,
        string recurrenceParamName,
        int minNonRecurrentTerms = 2)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (string.IsNullOrWhiteSpace(recurrenceParamName))
            throw new ArgumentException("Recurrence parameter name is required.", nameof(recurrenceParamName));
        if (minNonRecurrentTerms < 1)
            throw new ArgumentOutOfRangeException(nameof(minNonRecurrentTerms));

        if (body is not BinaryExpression root || !IsAssociativeOp(root.NodeType))
            return BalanceExpression(body);

        var op = root.NodeType;
        var flat = new List<Expression>();
        CollectChain(root, op, root.Type, flat);

        var recurrent = new List<Expression>();
        var nonRecurrent = new List<Expression>();
        foreach (var term in flat)
        {
            if (ContainsParameter(term, recurrenceParamName))
                recurrent.Add(term);
            else
                nonRecurrent.Add(BalanceExpression(term));
        }

        // Preserve exact order if recurrence appears zero or multiple times across distinct leaves.
        if (recurrent.Count != 1 || nonRecurrent.Count == 0)
            return BalanceExpression(body);

        Expression nonRecTree = nonRecurrent.Count >= minNonRecurrentTerms
            ? BuildBalanced(nonRecurrent, op)
            : FoldLeft(nonRecurrent, op);

        return MakeBinary(op, nonRecTree, recurrent[0]);
    }

    /// <summary>
    /// Rebalance associative <c>Add</c>, <c>And</c>, <c>Or</c>, and <c>Xor</c> chains of
    /// at least <paramref name="minTerms"/> single-use terms inside a canonical <see cref="HardwareGraph"/>.
    /// </summary>
    public static BalancedGraphResult BalanceGraph(HardwareGraph graph, int minTerms = 4)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (minTerms < 2)
            throw new ArgumentOutOfRangeException(nameof(minTerms), "minTerms must be >= 2.");

        var byId = graph.Nodes.ToDictionary(n => n.Id);
        var useCount = new Dictionary<int, int>(graph.Nodes.Count);
        foreach (var node in graph.Nodes)
            useCount[node.Id] = 0;
        foreach (var node in graph.Nodes)
            foreach (int operandId in node.Operands)
                useCount[operandId]++;

        var newNodes = new List<HardwareNode>();
        var nodeMap = new Dictionary<int, int>();
        int balancedChains = 0;

        static bool IsAssociativeIrOp(HardwareOperation op) => op is
            HardwareOperation.Add or HardwareOperation.And or HardwareOperation.Or or HardwareOperation.Xor;

        int EmitNode(HardwareNode node)
        {
            int id = newNodes.Count;
            newNodes.Add(node with { Id = id });
            return id;
        }

        int TranslateOrEmit(int oldId)
        {
            if (nodeMap.TryGetValue(oldId, out int mapped))
                return mapped;

            var node = byId[oldId];
            if (IsAssociativeIrOp(node.Operation))
            {
                var leaves = new List<int>();
                void CollectIr(int curId)
                {
                    var cur = byId[curId];
                    if (cur.Operation == node.Operation &&
                        cur.Type.Width == node.Type.Width &&
                        (curId == oldId || useCount[curId] == 1))
                    {
                        CollectIr(cur.Operands[0]);
                        CollectIr(cur.Operands[1]);
                    }
                    else
                    {
                        leaves.Add(curId);
                    }
                }

                CollectIr(oldId);
                if (leaves.Count >= minTerms)
                {
                    var translatedLeaves = leaves.Select(TranslateOrEmit).ToArray();
                    int BuildIrTree(int start, int count, string? rootName)
                    {
                        if (count == 1) return translatedLeaves[start];
                        int mid = count / 2;
                        int left = BuildIrTree(start, mid, null);
                        int right = BuildIrTree(start + mid, count - mid, null);
                        return EmitNode(new HardwareNode(
                            0,
                            node.Operation,
                            node.Type,
                            new[] { left, right },
                            Name: rootName));
                    }

                    int origDepth = MeasureIrChainDepth(oldId, node.Operation, node.Type.Width, byId, useCount);
                    int treeDepth = (int)Math.Ceiling(Math.Log2(translatedLeaves.Length));
                    if (origDepth > treeDepth)
                        balancedChains++;

                    int rootId = BuildIrTree(0, translatedLeaves.Length, node.Name);
                    nodeMap[oldId] = rootId;
                    return rootId;
                }
            }

            var mappedOperands = node.Operands.Select(TranslateOrEmit).ToArray();
            int emittedId = EmitNode(node with { Operands = mappedOperands });
            nodeMap[oldId] = emittedId;
            return emittedId;
        }

        // Preserve all roots (zero fan-out), inputs, registers, memory ops, and multi-use nodes.
        foreach (var node in graph.Nodes)
        {
            if (useCount[node.Id] != 1 || !IsAssociativeIrOp(node.Operation))
                TranslateOrEmit(node.Id);
        }

        var remappedStates = graph.StateInputNodeIds.Select(id => nodeMap[id]).ToArray();
        var resultGraph = new HardwareGraph(newNodes, remappedStates);
        return new BalancedGraphResult(resultGraph, new ReadOnlyDictionary<int, int>(nodeMap), balancedChains);
    }

    private static int MeasureIrChainDepth(
        int rootId,
        HardwareOperation op,
        int width,
        IReadOnlyDictionary<int, HardwareNode> byId,
        IReadOnlyDictionary<int, int> useCount)
    {
        int Walk(int curId, bool isRoot)
        {
            var cur = byId[curId];
            if (cur.Operation == op && cur.Type.Width == width && (isRoot || useCount[curId] == 1))
                return 1 + Math.Max(Walk(cur.Operands[0], false), Walk(cur.Operands[1], false));
            return 0;
        }
        return Walk(rootId, true);
    }

    private static Expression Visit(Expression expr, int minTerms)
    {
        switch (expr)
        {
            case BinaryExpression b when IsAssociativeOp(b.NodeType):
            {
                var terms = new List<Expression>();
                CollectChain(b, b.NodeType, b.Type, terms);
                var visited = terms.Select(t => Visit(t, minTerms)).ToList();
                if (visited.Count >= minTerms)
                    return BuildBalanced(visited, b.NodeType);
                return FoldLeft(visited, b.NodeType);
            }
            case BinaryExpression b:
                return b.Update(Visit(b.Left, minTerms), b.Conversion, Visit(b.Right, minTerms));
            case UnaryExpression u:
                return u.Update(Visit(u.Operand, minTerms));
            case ConditionalExpression c:
                return c.Update(Visit(c.Test, minTerms), Visit(c.IfTrue, minTerms), Visit(c.IfFalse, minTerms));
            default:
                return expr;
        }
    }

    private static bool IsAssociativeOp(ExpressionType nodeType) => nodeType is
        ExpressionType.Add or
        ExpressionType.AddChecked or
        ExpressionType.And or
        ExpressionType.Or or
        ExpressionType.ExclusiveOr;

    private static void CollectChain(Expression expr, ExpressionType op, Type expectedType, List<Expression> acc)
    {
        if (expr is BinaryExpression b && b.NodeType == op && b.Type == expectedType)
        {
            CollectChain(b.Left, op, expectedType, acc);
            CollectChain(b.Right, op, expectedType, acc);
            return;
        }
        acc.Add(expr);
    }

    private static Expression BuildBalanced(IReadOnlyList<Expression> terms, ExpressionType op)
    {
        if (terms.Count == 1) return terms[0];
        int mid = terms.Count / 2;
        var left = BuildBalanced(terms.Take(mid).ToArray(), op);
        var right = BuildBalanced(terms.Skip(mid).ToArray(), op);
        return MakeBinary(op, left, right);
    }

    private static Expression FoldLeft(IReadOnlyList<Expression> terms, ExpressionType op)
    {
        Expression acc = terms[0];
        for (int i = 1; i < terms.Count; i++)
            acc = MakeBinary(op, acc, terms[i]);
        return acc;
    }

    private static Expression MakeBinary(ExpressionType op, Expression left, Expression right)
    {
        if (left.Type != right.Type)
            right = Expression.Convert(right, left.Type);
        return Expression.MakeBinary(op, left, right);
    }

    private static bool ContainsParameter(Expression expr, string paramName) => expr switch
    {
        ParameterExpression p => string.Equals(p.Name, paramName, StringComparison.Ordinal),
        UnaryExpression u => ContainsParameter(u.Operand, paramName),
        BinaryExpression b => ContainsParameter(b.Left, paramName) || ContainsParameter(b.Right, paramName),
        ConditionalExpression c => ContainsParameter(c.Test, paramName) ||
                                   ContainsParameter(c.IfTrue, paramName) ||
                                   ContainsParameter(c.IfFalse, paramName),
        _ => false
    };
}
