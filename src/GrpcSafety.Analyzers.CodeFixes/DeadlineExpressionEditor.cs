using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Simplification;

namespace GrpcSafety.Analyzers.CodeFixes;

internal static class DeadlineExpressionEditor
{
    private const int MaxDepth = 8;

    public static (SyntaxNode Original, SyntaxNode Replacement)? UseUtcClock(
        IOperation? deadline
    ) =>
        FindLocalClock(deadline) is { } clock
            ? (
                clock,
                clock.WithName(SyntaxFactory.IdentifierName("UtcNow").WithTriviaFrom(clock.Name))
            )
            : null;

    // A parent without a deadline reports DateTime.MaxValue, which must stay as it is.
    public static (SyntaxNode Original, SyntaxNode Replacement)? GuardShift(
        SyntaxNode node,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        if (
            node is not ExpressionSyntax expression
            || FollowLocals(expression, model, cancellationToken) is not { } shift
            || !IsDateTime(shift, model, cancellationToken)
        )
            return null;

        var origin = FindOrigin(shift);
        if (
            origin == shift
            || !IsDateTime(origin, model, cancellationToken)
            || FollowLocals(origin, model, cancellationToken)
                is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Deadline" }
        )
            return null;

        var parent = origin.WithoutTrivia();
        var isAbsent = SyntaxFactory.BinaryExpression(
            SyntaxKind.EqualsExpression,
            parent,
            CallArgumentEditor.Access(SystemType("DateTime"), "MaxValue")
        );
        return Replace(
            shift,
            SyntaxFactory.ConditionalExpression(isAbsent, parent, shift.WithoutTrivia())
        );
    }

    // Moves the clock from a shared variable into the call.
    public static (SyntaxNode Original, SyntaxNode Replacement)? InlineClock(
        SyntaxNode node,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        if (
            node is not ExpressionSyntax expression
            || model.GetTypeInfo(expression, cancellationToken).Type?.Name
                is not ("DateTime" or "Nullable" or "CallOptions" or "CallContext")
            || ReadsClock(expression)
            || Inline(expression, expression.SpanStart, model, cancellationToken)
                is not { } replacement
            || expression.Parent?.FirstAncestorOrSelf<ExpressionSyntax>() is not { } consumer
        )
            return null;

        var change = Replace(expression, replacement);
        var updated = consumer.ReplaceNode(change.Original, change.Replacement);
        var original = model.GetSymbolInfo(consumer, cancellationToken).Symbol;
        var target = model
            .GetSpeculativeSymbolInfo(
                consumer.SpanStart,
                updated,
                SpeculativeBindingOption.BindAsExpression
            )
            .Symbol;
        return original is not null && SymbolEqualityComparer.Default.Equals(original, target)
            ? change
            : null;
    }

    // Chooses the earlier of the two deadlines.
    public static (SyntaxNode Original, SyntaxNode Replacement)? LimitByParent(
        SyntaxNode node,
        IdentifierNameSyntax context,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        var parent = CallArgumentEditor.Access(context, "Deadline");
        if (
            node is not ExpressionSyntax expression
            || !IsDateTime(expression, model, cancellationToken)
            || model
                .GetSpeculativeTypeInfo(
                    node.SpanStart,
                    parent,
                    SpeculativeBindingOption.BindAsExpression
                )
                .Type?.SpecialType
                is not SpecialType.System_DateTime
        )
            return null;

        var deadline = expression.WithoutTrivia();
        if (
            model.GetSymbolInfo(expression, cancellationToken).Symbol
            is ILocalSymbol
                or IParameterSymbol
        )
            return Replace(
                expression,
                SyntaxFactory.ConditionalExpression(
                    SyntaxFactory.BinaryExpression(SyntaxKind.LessThanExpression, deadline, parent),
                    deadline,
                    parent
                )
            );

        // Any other expression would read the clock twice in a condition.
        var ticks = SyntaxFactory
            .InvocationExpression(CallArgumentEditor.Access(SystemType("Math"), "Min"))
            .AddArgumentListArguments(
                SyntaxFactory.Argument(CallArgumentEditor.Access(Parenthesize(deadline), "Ticks")),
                SyntaxFactory.Argument(CallArgumentEditor.Access(parent, "Ticks"))
            );
        return Replace(
            expression,
            SyntaxFactory
                .ObjectCreationExpression(
                    SyntaxFactory
                        .ParseTypeName("global::System.DateTime")
                        .WithAdditionalAnnotations(Simplifier.Annotation)
                )
                .AddArgumentListArguments(
                    SyntaxFactory.Argument(ticks),
                    SyntaxFactory.Argument(
                        CallArgumentEditor.Access(SystemType("DateTimeKind"), "Utc")
                    )
                )
        );
    }

    private static ExpressionSyntax? Inline(
        ExpressionSyntax expression,
        int position,
        SemanticModel model,
        CancellationToken cancellationToken,
        int depth = 0
    )
    {
        if (ReadsClock(expression))
            return expression.WithoutTrivia();
        if (depth > MaxDepth)
            return null;

        foreach (var name in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                FindInitializer(name, model, cancellationToken) is not { } initializer
                || !IsPortable(initializer, position, model, cancellationToken)
                || Inline(initializer, position, model, cancellationToken, depth + 1)
                    is not { } value
            )
                continue;

            ExpressionSyntax reference =
                name.Parent is MemberAccessExpressionSyntax member && member.Name == name
                    ? member
                    : name;
            return reference == expression
                ? value
                : expression.ReplaceNode(reference, Parenthesize(value)).WithoutTrivia();
        }

        return null;
    }

    private static bool ReadsClock(ExpressionSyntax expression) =>
        expression
            .DescendantNodesAndSelf()
            .OfType<IdentifierNameSyntax>()
            .Any(name => name.Identifier.ValueText is "UtcNow" or "GetUtcNow");

    // Every name of the initializer must keep its meaning at the call.
    private static bool IsPortable(
        ExpressionSyntax initializer,
        int position,
        SemanticModel model,
        CancellationToken cancellationToken
    ) =>
        !initializer
            .DescendantNodesAndSelf()
            .Any(node => node is AwaitExpressionSyntax or AnonymousFunctionExpressionSyntax)
        && initializer
            .DescendantNodesAndSelf()
            .OfType<SimpleNameSyntax>()
            .Where(name =>
                name.Parent
                    is not (
                        NameColonSyntax
                        or AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax }
                    )
                && (name.Parent is not MemberAccessExpressionSyntax member || member.Name != name)
            )
            .All(name =>
            {
                var symbol = model.GetSymbolInfo(name, cancellationToken).Symbol;
                var option =
                    symbol is INamespaceOrTypeSymbol
                        ? SpeculativeBindingOption.BindAsTypeOrNamespace
                        : SpeculativeBindingOption.BindAsExpression;
                return symbol is not null
                    && SymbolEqualityComparer.Default.Equals(
                        symbol,
                        model.GetSpeculativeSymbolInfo(position, name, option).Symbol
                    );
            });

    private static ExpressionSyntax? FollowLocals(
        ExpressionSyntax expression,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        for (var depth = 0; depth <= MaxDepth; depth++)
        {
            expression = SkipParentheses(expression);
            if (model.GetSymbolInfo(expression, cancellationToken).Symbol is not ILocalSymbol)
                return expression;
            if (FindInitializer(expression, model, cancellationToken) is not { } initializer)
                return null;

            expression = initializer;
        }

        return null;
    }

    private static ExpressionSyntax? FindInitializer(
        ExpressionSyntax reference,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        var symbol = model.GetSymbolInfo(reference, cancellationToken).Symbol;
        if (
            symbol is not (ILocalSymbol or IFieldSymbol or IPropertySymbol)
            || symbol.DeclaringSyntaxReferences is not { Length: 1 } declarations
            || declarations[0].SyntaxTree != reference.SyntaxTree
        )
            return null;

        return declarations[0].GetSyntax(cancellationToken) switch
        {
            VariableDeclaratorSyntax variable => variable.Initializer?.Value,
            PropertyDeclarationSyntax property => property.Initializer?.Value,
            _ => null,
        };
    }

    // Finds context.Deadline in context.Deadline.AddSeconds(-1) - offset.
    private static ExpressionSyntax FindOrigin(ExpressionSyntax expression)
    {
        while (true)
        {
            expression = SkipParentheses(expression);
            switch (expression)
            {
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member }:
                    expression = member.Expression;
                    break;
                case BinaryExpressionSyntax binary:
                    expression = binary.Left;
                    break;
                default:
                    return expression;
            }
        }
    }

    private static (SyntaxNode Original, SyntaxNode Replacement) Replace(
        ExpressionSyntax original,
        ExpressionSyntax replacement
    )
    {
        var needsParentheses =
            original.Parent
            is not (
                ArgumentSyntax
                or EqualsValueClauseSyntax
                or ParenthesizedExpressionSyntax
                or AssignmentExpressionSyntax
            );
        return (
            original,
            (needsParentheses ? Parenthesize(replacement) : replacement)
                .WithTriviaFrom(original)
                .WithAdditionalAnnotations(Formatter.Annotation)
        );
    }

    private static ExpressionSyntax Parenthesize(ExpressionSyntax expression) =>
        expression
            is IdentifierNameSyntax
                or MemberAccessExpressionSyntax
                or InvocationExpressionSyntax
                or ParenthesizedExpressionSyntax
            ? expression
            : SyntaxFactory.ParenthesizedExpression(expression);

    private static ExpressionSyntax SkipParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;

        return expression;
    }

    private static ExpressionSyntax SystemType(string name) =>
        SyntaxFactory
            .ParseExpression("global::System." + name)
            .WithAdditionalAnnotations(Simplifier.Annotation);

    private static bool IsDateTime(
        ExpressionSyntax expression,
        SemanticModel model,
        CancellationToken cancellationToken
    ) =>
        model.GetTypeInfo(expression, cancellationToken).Type?.SpecialType
        is SpecialType.System_DateTime;

    private static MemberAccessExpressionSyntax? FindLocalClock(IOperation? operation)
    {
        var hasPositiveOffset = false;
        while (operation is not null)
        {
            switch (operation)
            {
                case IPropertyReferenceOperation
                {
                    Property: { Name: "Now", IsStatic: true } property,
                    Syntax: MemberAccessExpressionSyntax member
                } when property.ContainingType.SpecialType is SpecialType.System_DateTime:
                    return hasPositiveOffset ? member : null;
                case IInvocationOperation
                {
                    Instance: { } receiver,
                    TargetMethod: { } method,
                    Arguments.Length: 1
                } offset
                    when method.ContainingType.SpecialType is SpecialType.System_DateTime
                        && method.ReturnType.SpecialType is SpecialType.System_DateTime
                        && method.Name
                            is "AddTicks"
                                or "AddMicroseconds"
                                or "AddMilliseconds"
                                or "AddSeconds"
                                or "AddMinutes"
                                or "AddHours":
                    // A bare UtcNow or a non-positive offset is already expired.
                    if (
                        offset.Arguments[0].Value.ConstantValue
                        is not { HasValue: true, Value: > 0d or > 0L or > 0 }
                    )
                        return null;
                    hasPositiveOffset = true;
                    operation = receiver;
                    break;
                case IConversionOperation { OperatorMethod: null } conversion:
                    operation = conversion.Operand;
                    break;
                case IParenthesizedOperation parenthesized:
                    operation = parenthesized.Operand;
                    break;
                default:
                    return null;
            }
        }

        return null;
    }
}
