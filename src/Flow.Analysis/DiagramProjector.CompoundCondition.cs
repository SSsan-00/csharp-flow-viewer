using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace Flow.Analysis;

internal sealed partial class DiagramProjector
{
    // Contract only a short-circuit subgraph whose entries, exits and polarity match the source.
    private bool TryCompoundCondition(BasicBlock first, out ExpressionSyntax condition,
        out ControlFlowBranch yes, out ControlFlowBranch no)
    {
        condition = null!;
        yes = no = null!;
        if (first.ConditionKind == ControlFlowConditionKind.None || first.BranchValue?.Syntax is not ExpressionSyntax root)
            return false;

        var compound = false;
        for (var i = 0; i < 128; i++)
        {
            if (root.Parent is BinaryExpressionSyntax binary && binary.Left == root && IsLogical(binary))
                compound = true;
            else if (root.Parent is not ParenthesizedExpressionSyntax && !root.Parent.IsKind(SyntaxKind.LogicalNotExpression))
                break;
            root = (ExpressionSyntax)root.Parent!;
        }
        if (!compound || !IsGuard(root)) return false;

        const int onTrue = -1, onFalse = -2, tooComplex = -3;
        var leaves = new List<(ExpressionSyntax Operand, int Yes, int No)>();
        if (Collect(root, onTrue, onFalse, 0) == tooComplex || first.Ordinal + leaves.Count > graph.Blocks.Length)
            return false;

        ControlFlowBranch? trueExit = null, falseExit = null;
        for (var i = leaves.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var block = graph.Blocks[Ordinal(i)];
            var leaf = leaves[i];
            if (!block.IsReachable || block.EnclosingRegion != first.EnclosingRegion
                || block.ConditionKind == ControlFlowConditionKind.None || block.BranchValue is not { } value
                || value.Syntax.Span != leaf.Operand.Span || value.ConstantValue.HasValue
                || block != first && (!block.Operations.IsEmpty || block.Predecessors.Any(p =>
                    p.Source.Ordinal < first.Ordinal || p.Source.Ordinal >= block.Ordinal))
                || Evaluate(value).Any(item => item is not null))
                return false;

            var whenTrue = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            if (!Matches(leaf.Yes, whenTrue ? block.ConditionalSuccessor : block.FallThroughSuccessor)
                || !Matches(leaf.No, whenTrue ? block.FallThroughSuccessor : block.ConditionalSuccessor))
                return false;
        }
        if (trueExit is null || falseExit is null) return false;
        condition = root;
        yes = trueExit;
        no = falseExit;
        return true;

        int Ordinal(int i) => first.Ordinal + leaves.Count - 1 - i;

        int Collect(ExpressionSyntax expression, int y, int n, int depth)
        {
            if (depth >= 128 || leaves.Count >= 256) return tooComplex;
            token.ThrowIfCancellationRequested();
            if (expression is ParenthesizedExpressionSyntax parens) return Collect(parens.Expression, y, n, depth + 1);
            if (expression is PrefixUnaryExpressionSyntax not && not.IsKind(SyntaxKind.LogicalNotExpression))
                return Collect(not.Operand, n, y, depth + 1);
            if (expression is BinaryExpressionSyntax binary && IsLogical(binary))
            {
                var right = Collect(binary.Right, y, n, depth + 1);
                if (right == tooComplex) return tooComplex;
                return binary.IsKind(SyntaxKind.LogicalAndExpression)
                    ? Collect(binary.Left, right, n, depth + 1) : Collect(binary.Left, y, right, depth + 1);
            }
            leaves.Add((expression, y, n));
            return leaves.Count - 1;
        }

        bool Matches(int target, ControlFlowBranch? actual)
        {
            if (actual is not { Semantics: ControlFlowBranchSemantics.Regular, Destination: { IsReachable: true } dest }
                || !actual.FinallyRegions.IsEmpty) return false;
            if (target >= 0) return dest.Ordinal == Ordinal(target);
            if (dest.Ordinal > first.Ordinal && dest.Ordinal < first.Ordinal + leaves.Count) return false;
            ref var exit = ref (target == onTrue ? ref trueExit : ref falseExit);
            exit ??= actual;
            return exit.Destination == dest;
        }
    }

    private static bool IsLogical(BinaryExpressionSyntax binary) =>
        binary.IsKind(SyntaxKind.LogicalAndExpression) || binary.IsKind(SyntaxKind.LogicalOrExpression);

    private static bool IsGuard(ExpressionSyntax condition) => condition.Parent switch
    {
        IfStatementSyntax s => s.Condition == condition,
        WhileStatementSyntax s => s.Condition == condition,
        DoStatementSyntax s => s.Condition == condition,
        ForStatementSyntax s => s.Condition == condition,
        ConditionalExpressionSyntax s => s.Condition == condition,
        _ => false
    };
}
