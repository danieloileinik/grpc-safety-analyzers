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
        ExpressionSyntax value,
        ExpressionSyntax? parentContext = null
    )
    {
        var optionsType = model.Compilation.GetTypeByMetadataName("Grpc.Core.CallOptions");
        var contextType = model.Compilation.GetTypeByMetadataName("ProtoBuf.Grpc.CallContext");
        var arguments = invocation.ArgumentList;
        var argument = call.Arguments.FirstOrDefault(item => item.Parameter?.Name == parameterName);
        if (
            contextType is not null
            && FindArgument(call, contextType) is { } context
            && !IsConvertedFrom(context.Value, optionsType)
        )
        {
            // A code-first call takes the whole parent context or new call options.
            var replacementContext =
                parentContext
                ?? SyntaxFactory.ObjectCreationExpression(
                    OptionsTypeName(),
                    SyntaxFactory.ArgumentList(
                        SyntaxFactory.SingletonSeparatedList(NamedArgument(parameterName, value))
                    ),
                    null
                );
            if (context.IsImplicit)
                arguments = arguments.AddArguments(
                    NamedArgument(context.Parameter!.Name, replacementContext)
                );
            else if (
                context.Syntax is ArgumentSyntax emptyArgument
                && context.Value
                    is IDefaultValueOperation
                        or IConversionOperation
                        {
                            OperatorMethod: null,
                            Operand: IDefaultValueOperation
                        }
            )
                arguments = arguments.ReplaceNode(
                    emptyArgument,
                    emptyArgument.WithExpression(
                        replacementContext.WithTriviaFrom(emptyArgument.Expression)
                    )
                );
            else
                return null;
        }
        else if (argument is { IsImplicit: true })
        {
            arguments = arguments.AddArguments(NamedArgument(parameterName, value));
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
            var options = FindArgument(call, optionsType) ?? FindArgument(call, contextType);
            // The deadline of a code-first context is nullable, but WithDeadline requires a value.
            if (parentContext is not null || options?.Syntax is not ArgumentSyntax optionsArgument)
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

    // Adds a token to any other method, by position when no argument is skipped.
    public static InvocationExpressionSyntax? AddToken(
        InvocationExpressionSyntax invocation,
        IInvocationOperation call,
        SemanticModel model,
        string parameterName,
        ExpressionSyntax value
    )
    {
        var method = call.TargetMethod;
        var index =
            method.Parameters.FirstOrDefault(parameter => parameter.Name == parameterName)?.Ordinal
            ?? method.Parameters.Length;
        if (
            call.Arguments.FirstOrDefault()?.Syntax is not ArgumentSyntax
            && method.IsExtensionMethod
        )
            index--;

        var arguments = invocation.ArgumentList.Arguments;
        var isNext = arguments.Count == index && arguments.All(item => item.NameColon is null);
        var replacement = invocation.AddArgumentListArguments(
            isNext ? SyntaxFactory.Argument(value) : NamedArgument(parameterName, value)
        );
        if (invocation.Expression is MemberBindingExpressionSyntax)
            return replacement;

        return
            model
                .GetSpeculativeSymbolInfo(
                    invocation.SpanStart,
                    replacement,
                    SpeculativeBindingOption.BindAsExpression
                )
                .Symbol
                is IMethodSymbol target
            && target.Parameters.Any(parameter => parameter.Name == parameterName)
            ? replacement
            : null;
    }

    private static IArgumentOperation? FindArgument(
        IInvocationOperation call,
        INamedTypeSymbol? type
    ) =>
        type is null
            ? null
            : call.Arguments.FirstOrDefault(item =>
                SymbolEqualityComparer.Default.Equals(item.Parameter?.Type, type)
            );

    private static bool IsConvertedFrom(IOperation value, INamedTypeSymbol? type) =>
        value is IConversionOperation { OperatorMethod: not null } conversion
        && SymbolEqualityComparer.Default.Equals(conversion.Operand.Type, type);

    private static ArgumentSyntax NamedArgument(string name, ExpressionSyntax value) =>
        SyntaxFactory.Argument(value).WithNameColon(SyntaxFactory.NameColon(name));

    private static TypeSyntax OptionsTypeName() =>
        SyntaxFactory
            .ParseTypeName("global::Grpc.Core.CallOptions")
            .WithAdditionalAnnotations(Simplifier.Annotation);

    private static ExpressionSyntax AsReceiver(ExpressionSyntax expression)
    {
        var receiver = expression.WithoutTrivia();
        var optionsType = OptionsTypeName();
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
