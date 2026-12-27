using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;

namespace GrpcSafety.Analyzers.CodeFixes;

internal static class CancellationHandlerRewriter
{
    // Turns a handler of OperationCanceledException into a handler of a cancelled RPC.
    public static (CatchClauseSyntax Original, CatchClauseSyntax Replacement)? Rewrite(
        SyntaxNode node,
        SemanticModel model
    )
    {
        if (
            node.FirstAncestorOrSelf<CatchClauseSyntax>()
            is not { Declaration: { } declaration } clause
        )
            return null;

        var name = declaration.Identifier.ValueText;
        if (name.Length == 0)
        {
            name = "exception";
            if (!model.LookupSymbols(clause.Block.SpanStart, name: name).IsEmpty)
                return null;
        }

        // RpcException does not expose the token of the cancelled operation.
        if (
            clause
                .DescendantNodes()
                .OfType<MemberAccessExpressionSyntax>()
                .Any(member =>
                    member.Name.Identifier.ValueText is "CancellationToken"
                    && member.Expression is IdentifierNameSyntax receiver
                    && receiver.Identifier.ValueText == name
                )
        )
            return null;

        ExpressionSyntax condition = SyntaxFactory.BinaryExpression(
            SyntaxKind.EqualsExpression,
            SyntaxFactory.ParseExpression(name + ".StatusCode"),
            SyntaxFactory
                .ParseExpression("global::Grpc.Core.StatusCode.Cancelled")
                .WithAdditionalAnnotations(Simplifier.Annotation)
        );
        if (clause.Filter is { } filter)
            condition = SyntaxFactory.BinaryExpression(
                SyntaxKind.LogicalAndExpression,
                condition,
                SyntaxFactory
                    .ParenthesizedExpression(filter.FilterExpression.WithoutTrivia())
                    .WithAdditionalAnnotations(Simplifier.Annotation)
            );

        var replacement = clause
            .WithDeclaration(
                SyntaxFactory
                    .CatchDeclaration(
                        SyntaxFactory
                            .ParseTypeName("global::Grpc.Core.RpcException")
                            .WithAdditionalAnnotations(Simplifier.Annotation),
                        SyntaxFactory.Identifier(name)
                    )
                    .WithTrailingTrivia(SyntaxFactory.Space)
            )
            .WithFilter(
                SyntaxFactory
                    .CatchFilterClause(condition)
                    .WithTrailingTrivia(
                        clause.Filter?.GetTrailingTrivia() ?? declaration.GetTrailingTrivia()
                    )
            )
            .WithAdditionalAnnotations(Formatter.Annotation);
        return (clause, replacement);
    }
}
