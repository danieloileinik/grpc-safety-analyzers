using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace GrpcSafety.Analyzers.CodeFixes;

internal static class StreamDeclarationEditor
{
    public static (SyntaxNode Original, SyntaxNode Replacement)? AddUsing(SyntaxNode call)
    {
        // A switch section cannot contain a using declaration.
        if (
            FindDeclaration(call)
            is not { Parent: BlockSyntax or GlobalStatementSyntax } declaration
        )
            return null;

        var keyword = SyntaxFactory.Token(
            declaration.GetLeadingTrivia(),
            SyntaxKind.UsingKeyword,
            SyntaxFactory.TriviaList(SyntaxFactory.Space)
        );
        return (declaration, declaration.WithoutLeadingTrivia().WithUsingKeyword(keyword));
    }

    // Completes the stream just before the first statement that awaits the response.
    public static SyntaxNode? CompleteStream(SyntaxNode root, SyntaxNode call)
    {
        if (
            FindDeclaration(call) is not { Parent: BlockSyntax block } declaration
            || declaration.Declaration.Variables.Count != 1
        )
            return null;

        var variable = declaration.Declaration.Variables[0];
        var name = variable.Identifier.ValueText;
        var consumer = block
            .Statements.SkipWhile(statement => statement != declaration)
            .Skip(1)
            .FirstOrDefault(statement =>
                statement
                    .DescendantNodes()
                    .OfType<AwaitExpressionSyntax>()
                    .Any(expression => AwaitsResponse(expression.Expression, name))
            );
        if (
            consumer
            is null
                or not (
                    ExpressionStatementSyntax
                    or LocalDeclarationStatementSyntax
                    or ReturnStatementSyntax
                )
        )
            return null;

        var completion = SyntaxFactory
            .ParseStatement($"await {variable.Identifier.Text}.RequestStream.CompleteAsync();")
            .WithLeadingTrivia(consumer.GetLeadingTrivia())
            .WithTrailingTrivia(SyntaxFactory.ElasticLineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation);
        return root.ReplaceNode(
            consumer,
            [
                completion,
                consumer
                    .WithLeadingTrivia(SyntaxFactory.ElasticMarker)
                    .WithAdditionalAnnotations(Formatter.Annotation),
            ]
        );
    }

    private static LocalDeclarationStatementSyntax? FindDeclaration(SyntaxNode call) =>
        call.FirstAncestorOrSelf<EqualsValueClauseSyntax>()?.Parent?.Parent?.Parent
        as LocalDeclarationStatementSyntax;

    // Matches call, call.ResponseAsync and both forms with ConfigureAwait.
    private static bool AwaitsResponse(ExpressionSyntax expression, string name)
    {
        while (true)
            switch (expression)
            {
                case InvocationExpressionSyntax invocation:
                    expression = invocation.Expression;
                    break;
                case MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: "ConfigureAwait" or "ResponseAsync"
                } member:
                    expression = member.Expression;
                    break;
                default:
                    return expression is IdentifierNameSyntax identifier
                        && identifier.Identifier.ValueText == name;
            }
    }
}
