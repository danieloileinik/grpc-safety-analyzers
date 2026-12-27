using System.Collections.Immutable;
using System.Composition;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Simplification;

namespace GrpcSafety.Analyzers.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(GrpcSafetyCodeFixProvider)), Shared]
public sealed class GrpcSafetyCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds =>
        [
            DiagnosticIds.MissingDeadlinePropagation,
            DiagnosticIds.MissingCancellationPropagation,
            DiagnosticIds.InvalidDeadlineKind,
            DiagnosticIds.IgnoredCallOptions,
        ];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context
            .Document.GetSyntaxRootAsync(context.CancellationToken)
            .ConfigureAwait(false);
        var model = await context
            .Document.GetSemanticModelAsync(context.CancellationToken)
            .ConfigureAwait(false);
        if (root is null || model is null)
            return;

        foreach (var diagnostic in context.Diagnostics)
        {
            var node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
            if (diagnostic.Id is DiagnosticIds.IgnoredCallOptions)
            {
                RegisterOptionsAssignment(context, diagnostic, root, node, model);
                continue;
            }

            if (diagnostic.Id is DiagnosticIds.InvalidDeadlineKind)
            {
                var clock = FindLocalClock(model.GetOperation(node, context.CancellationToken));
                if (clock is not null)
                {
                    var utcNow = clock.WithName(
                        SyntaxFactory.IdentifierName("UtcNow").WithTriviaFrom(clock.Name)
                    );
                    RegisterReplacement(
                        context,
                        diagnostic,
                        root,
                        clock,
                        utcNow,
                        "Use DateTime.UtcNow"
                    );
                }

                continue;
            }

            if (
                node is not InvocationExpressionSyntax invocation
                || model.GetOperation(invocation, context.CancellationToken)
                    is not IInvocationOperation call
                || FindContextParameter(
                    diagnostic,
                    root,
                    invocation,
                    model,
                    context.CancellationToken
                )
                    is not { } parent
            )
                continue;

            var isDeadline = diagnostic.Id is DiagnosticIds.MissingDeadlinePropagation;
            var replacement = AddContextArgument(
                invocation,
                call,
                model,
                parent,
                isDeadline ? "Deadline" : "CancellationToken",
                isDeadline ? "deadline" : "cancellationToken"
            );
            if (replacement is not null)
                RegisterReplacement(
                    context,
                    diagnostic,
                    root,
                    invocation,
                    replacement.WithAdditionalAnnotations(Formatter.Annotation),
                    isDeadline
                        ? "Propagate the parent RPC deadline"
                        : "Propagate the parent RPC cancellation token"
                );
        }
    }

    private static void RegisterOptionsAssignment(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        SyntaxNode node,
        SemanticModel model
    )
    {
        if (
            node is not InvocationExpressionSyntax { Parent: ExpressionStatementSyntax } expression
            || model.GetOperation(node, context.CancellationToken) is not IInvocationOperation call
        )
            return;

        var optionsType = model.Compilation.GetTypeByMetadataName("Grpc.Core.CallOptions");
        IOperation? receiver = call;
        while (
            receiver is IInvocationOperation step
            && SymbolEqualityComparer.Default.Equals(step.TargetMethod.ContainingType, optionsType)
        )
            receiver = step.Instance;

        if (
            receiver
            is not ILocalReferenceOperation
            {
                Syntax: IdentifierNameSyntax name,
                Local: { IsConst: false, IsForEach: false, IsUsing: false, RefKind: RefKind.None }
            }
        )
            return;

        var assignment = SyntaxFactory
            .AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression,
                name.WithoutTrivia(),
                expression.WithoutTrivia()
            )
            .WithTriviaFrom(expression)
            .WithAdditionalAnnotations(Formatter.Annotation);

        RegisterReplacement(
            context,
            diagnostic,
            root,
            expression,
            assignment,
            "Assign the updated call options"
        );
    }

    private static IdentifierNameSyntax? FindContextParameter(
        Diagnostic diagnostic,
        SyntaxNode root,
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        CancellationToken cancellationToken
    )
    {
        if (
            !diagnostic.Properties.TryGetValue(
                DiagnosticProperties.ParentContextPosition,
                out var property
            )
            || !int.TryParse(
                property,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var position
            )
            || !root.FullSpan.Contains(position)
            || root.FindToken(position).Parent?.FirstAncestorOrSelf<ParameterSyntax>()
                is not { } parameter
        )
            return null;

        // A name may bind speculatively even when a static function cannot capture it.
        foreach (var ancestor in invocation.Ancestors())
        {
            if (ancestor is BaseMethodDeclarationSyntax)
                break;
            if (
                ancestor is LocalFunctionStatementSyntax local
                    && local.Modifiers.Any(SyntaxKind.StaticKeyword)
                || ancestor is AnonymousFunctionExpressionSyntax lambda
                    && lambda.Modifiers.Any(SyntaxKind.StaticKeyword)
            )
                return null;
        }

        var symbol = model.GetDeclaredSymbol(parameter, cancellationToken);
        var name = SyntaxFactory.IdentifierName(parameter.Identifier.WithoutTrivia());
        var visible = model
            .GetSpeculativeSymbolInfo(
                invocation.SpanStart,
                name,
                SpeculativeBindingOption.BindAsExpression
            )
            .Symbol;
        return symbol is not null && SymbolEqualityComparer.Default.Equals(symbol, visible)
            ? name
            : null;
    }

    private static InvocationExpressionSyntax? AddContextArgument(
        InvocationExpressionSyntax invocation,
        IInvocationOperation call,
        SemanticModel model,
        IdentifierNameSyntax parent,
        string propertyName,
        string parameterName
    )
    {
        var value = Access(parent, propertyName);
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
                    Access(receiver, "With" + propertyName),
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

    private static MemberAccessExpressionSyntax Access(ExpressionSyntax receiver, string name) =>
        SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression,
            receiver,
            SyntaxFactory.IdentifierName(name)
        );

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

    private static void RegisterReplacement(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        SyntaxNode original,
        SyntaxNode replacement,
        string title
    )
    {
        context.RegisterCodeFix(
            CodeAction.Create(
                title,
                _ =>
                    Task.FromResult(
                        context.Document.WithSyntaxRoot(root.ReplaceNode(original, replacement))
                    ),
                diagnostic.Id
            ),
            diagnostic
        );
    }
}
