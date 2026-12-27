using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Simplification;

namespace GrpcSafety.Analyzers.CodeFixes;

internal static class CallArgumentEditor
{
    // Sets a call argument directly or through the CallOptions argument.
    public static InvocationExpressionSyntax? SetArgument(
        InvocationExpressionSyntax invocation,
        IInvocationOperation call,
        SemanticModel model,
        string parameterName,
        ExpressionSyntax value
    )
    {
        var arguments = invocation.ArgumentList;
        var argument = call.Arguments.FirstOrDefault(item => item.Parameter?.Name == parameterName);
        if (argument is { IsImplicit: true })
        {
            arguments = arguments.AddArguments(
                SyntaxFactory.Argument(value).WithNameColon(SyntaxFactory.NameColon(parameterName))
            );
        }
        else if (argument?.Syntax is ArgumentSyntax explicitArgument)
        {
            arguments = arguments.ReplaceNode(
                explicitArgument,
                explicitArgument.WithExpression(value.WithTriviaFrom(explicitArgument.Expression))
            );
        }
        else
        {
            var callOptions = model.Compilation.GetTypeByMetadataName("Grpc.Core.CallOptions");
            var options = call.Arguments.FirstOrDefault(item =>
                item.Parameter is not null
                && SymbolEqualityComparer.Default.Equals(item.Parameter.Type, callOptions)
            );
            if (options?.Syntax is not ArgumentSyntax optionsArgument)
                return null;

            var expression = optionsArgument.Expression;
            var receiver = AsReceiver(expression);
            var withValue = SyntaxFactory
                .InvocationExpression(
                    Access(
                        receiver,
                        parameterName is "deadline" ? "WithDeadline" : "WithCancellationToken"
                    ),
                    SyntaxFactory.ArgumentList(
                        SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(value))
                    )
                )
                .WithTriviaFrom(expression);
            arguments = arguments.ReplaceNode(
                optionsArgument,
                optionsArgument.WithExpression(withValue)
            );
        }

        var replacement = invocation.WithArgumentList(arguments);
        if (invocation.Expression is MemberBindingExpressionSyntax)
            return replacement;

        var target = model
            .GetSpeculativeSymbolInfo(
                invocation.SpanStart,
                replacement,
                SpeculativeBindingOption.BindAsExpression
            )
            .Symbol;
        return SymbolEqualityComparer.Default.Equals(target, call.TargetMethod)
            ? replacement
            : null;
    }

    private static ExpressionSyntax AsReceiver(ExpressionSyntax expression)
    {
        var receiver = expression.WithoutTrivia();
        var optionsType = SyntaxFactory
            .ParseTypeName("global::Grpc.Core.CallOptions")
            .WithAdditionalAnnotations(Simplifier.Annotation);
        return receiver switch
        {
            ImplicitObjectCreationExpressionSyntax creation =>
                SyntaxFactory.ObjectCreationExpression(
                    optionsType,
                    creation.ArgumentList,
                    creation.Initializer
                ),
            LiteralExpressionSyntax literal
                when literal.IsKind(SyntaxKind.DefaultLiteralExpression) =>
                SyntaxFactory.DefaultExpression(optionsType),
            IdentifierNameSyntax
            or MemberAccessExpressionSyntax
            or InvocationExpressionSyntax
            or ElementAccessExpressionSyntax
            or ObjectCreationExpressionSyntax
            or ParenthesizedExpressionSyntax
            or DefaultExpressionSyntax => receiver,
            _ => SyntaxFactory
                .ParenthesizedExpression(receiver)
                .WithAdditionalAnnotations(Simplifier.Annotation),
        };
    }

    public static MemberAccessExpressionSyntax Access(ExpressionSyntax receiver, string name) =>
        SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression,
            receiver,
            SyntaxFactory.IdentifierName(name)
        );
}
