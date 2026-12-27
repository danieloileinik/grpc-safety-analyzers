using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrpcSafety.Analyzers.Semantics;

// Compares where the clock is read with where the call runs.
internal static class DeadlineReuseDetector
{
    public static bool IsReused(SyntaxNode call, SyntaxNode clock)
    {
        // Only the initializer of a static member can be followed into another declaration.
        if (FindMember(call) != FindMember(clock))
            return true;

        foreach (var ancestor in call.Ancestors())
        {
            if (ancestor.Span.Contains(clock.Span) || IsFunction(ancestor))
                return false;
            if (IsEndlessLoop(ancestor))
                return !LimitsItsLifetime(FindMember(call) ?? call.SyntaxTree.GetRoot());
        }

        return false;
    }

    // A token that expires together with the deadline stops the loop in time.
    private static bool LimitsItsLifetime(SyntaxNode scope) =>
        scope
            .DescendantNodes()
            .OfType<IdentifierNameSyntax>()
            .Any(name => name.Identifier.ValueText is "CancelAfter" or "CancellationTokenSource");

    // Every top-level statement has its own wrapper, but all of them share one scope.
    private static MemberDeclarationSyntax? FindMember(SyntaxNode node) =>
        node.AncestorsAndSelf()
            .OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(member => member is not GlobalStatementSyntax);

    // A loop that can finish may share one deadline between its iterations on purpose.
    private static bool IsEndlessLoop(SyntaxNode node)
    {
        var (isLoop, condition, body) = node switch
        {
            WhileStatementSyntax loop => (true, loop.Condition, loop.Statement),
            DoStatementSyntax loop => (true, loop.Condition, loop.Statement),
            ForStatementSyntax loop => (true, loop.Condition, loop.Statement),
            _ => (false, null, null),
        };

        return isLoop
            && (condition is null || RunsUntilCancelled(condition))
            && !body!
                .DescendantNodesAndSelf(child => !IsFunction(child))
                .Any(child => LeavesLoop(child, node));
    }

    private static bool RunsUntilCancelled(ExpressionSyntax condition) =>
        condition.IsKind(SyntaxKind.TrueLiteralExpression)
        || condition
            .DescendantNodesAndSelf()
            .OfType<IdentifierNameSyntax>()
            .Any(name =>
                name.Identifier.ValueText is "IsCancellationRequested" or "WaitForNextTickAsync"
            )
            && !condition
                .DescendantNodesAndSelf()
                .Any(child =>
                    child.IsKind(SyntaxKind.LogicalAndExpression)
                    || child.IsKind(SyntaxKind.LogicalOrExpression)
                );

    private static bool LeavesLoop(SyntaxNode node, SyntaxNode loop) =>
        node
            is ReturnStatementSyntax
                or GotoStatementSyntax
                or YieldStatementSyntax { RawKind: (int)SyntaxKind.YieldBreakStatement }
        || node is BreakStatementSyntax
            && node.Ancestors()
                .First(ancestor =>
                    ancestor
                        is WhileStatementSyntax
                            or DoStatementSyntax
                            or ForStatementSyntax
                            or CommonForEachStatementSyntax
                            or SwitchStatementSyntax
                ) == loop;

    private static bool IsFunction(SyntaxNode node) =>
        node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax;
}
