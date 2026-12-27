using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrpcSafety.Analyzers.CodeFixes;

internal static class RetryConfigurationEditor
{
    // Replaces only literals, because a constant or a variable may have other users.
    public static (SyntaxNode Original, SyntaxNode Replacement)? ReplaceSelector(
        SyntaxNode node,
        string selector,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        if (node is not BaseObjectCreationExpressionSyntax { Initializer: { } initializer })
            return null;

        var parts = selector.Split('/');
        var updated = initializer;
        foreach (var (property, value) in new[] { ("Service", parts[0]), ("Method", parts.Last()) })
        {
            if (property is "Method" && parts.Length == 1)
                continue;
            if (FindAssignment(initializer, property)?.Right is not { } current)
                return null;
            if (model.GetConstantValue(current, cancellationToken).Value as string == value)
                continue;
            if (!current.IsKind(SyntaxKind.StringLiteralExpression))
                return null;

            updated = updated.ReplaceNode(
                FindAssignment(updated, property)!.Right,
                SyntaxFactory
                    .LiteralExpression(
                        SyntaxKind.StringLiteralExpression,
                        SyntaxFactory.Literal(value)
                    )
                    .WithTriviaFrom(current)
            );
        }

        return (initializer, updated);
    }

    public static (SyntaxNode Original, SyntaxNode Replacement)? SetAttempts(
        SyntaxNode node,
        string attempts
    ) =>
        node is ExpressionSyntax { Parent: AssignmentExpressionSyntax assignment }
        && assignment.Right == node
            ? (node, SyntaxFactory.ParseExpression(attempts).WithTriviaFrom(node))
            : null;

    // Adds MaxRetryAttempts to the channel options that contain the policy.
    public static (SyntaxNode Original, SyntaxNode Replacement)? RaiseLimit(
        SyntaxNode node,
        string attempts,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        var initializer = node.Ancestors()
            .OfType<BaseObjectCreationExpressionSyntax>()
            .FirstOrDefault(creation =>
                model.GetTypeInfo(creation, cancellationToken).Type?.Name is "GrpcChannelOptions"
            )
            ?.Initializer;
        if (initializer is null || FindAssignment(initializer, "MaxRetryAttempts") is not null)
            return null;

        var first = initializer.Expressions[0];
        var startsLine = initializer
            .OpenBraceToken.TrailingTrivia.Concat(first.GetLeadingTrivia())
            .Any(trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia));
        var limit = SyntaxFactory
            .ParseExpression("MaxRetryAttempts = " + attempts)
            .WithLeadingTrivia(
                first
                    .GetLeadingTrivia()
                    .Where(trivia => trivia.IsKind(SyntaxKind.WhitespaceTrivia))
                    .Take(1)
            );
        var separator = SyntaxFactory.Token(
            default,
            SyntaxKind.CommaToken,
            SyntaxFactory.TriviaList(
                startsLine ? SyntaxFactory.ElasticEndOfLine("\n") : SyntaxFactory.Space
            )
        );
        var expressions = SyntaxFactory.SeparatedList<ExpressionSyntax>(
            new SyntaxNodeOrToken[] { limit, separator }.Concat(
                initializer.Expressions.GetWithSeparators()
            )
        );
        return (initializer, initializer.WithExpressions(expressions));
    }

    private static AssignmentExpressionSyntax? FindAssignment(
        InitializerExpressionSyntax initializer,
        string property
    ) =>
        initializer
            .Expressions.OfType<AssignmentExpressionSyntax>()
            .FirstOrDefault(assignment =>
                assignment.Left is IdentifierNameSyntax name
                && name.Identifier.ValueText == property
            );
}
