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
            DiagnosticIds.MissingDeadline,
            DiagnosticIds.MissingDeadlinePropagation,
            DiagnosticIds.RetryWithoutDeadline,
            DiagnosticIds.MissingCancellationPropagation,
            DiagnosticIds.InvalidDeadlineKind,
            DiagnosticIds.IgnoredCallOptions,
            DiagnosticIds.BlockingCall,
            DiagnosticIds.UnreachableCancellationHandler,
            DiagnosticIds.UnforwardedCancellation,
            DiagnosticIds.UndisposedStream,
            DiagnosticIds.IncompleteRequestStream,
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

            if (diagnostic.Id is DiagnosticIds.UnreachableCancellationHandler)
            {
                if (CancellationHandlerRewriter.Rewrite(node, model) is var (clause, handler))
                    RegisterReplacement(
                        context,
                        diagnostic,
                        root,
                        clause,
                        handler,
                        "Catch RpcException with StatusCode.Cancelled"
                    );
                continue;
            }

            if (diagnostic.Id is DiagnosticIds.UndisposedStream)
            {
                if (StreamDeclarationEditor.AddUsing(node) is var (declaration, disposed))
                    RegisterReplacement(
                        context,
                        diagnostic,
                        root,
                        declaration,
                        disposed,
                        "Dispose the call with a using declaration"
                    );
                continue;
            }

            if (diagnostic.Id is DiagnosticIds.IncompleteRequestStream)
            {
                if (StreamDeclarationEditor.CompleteStream(root, node) is { } completed)
                    RegisterChange(
                        context,
                        diagnostic,
                        completed,
                        "Complete the request stream before awaiting the response"
                    );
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
            )
                continue;

            if (diagnostic.Id is DiagnosticIds.BlockingCall)
            {
                RegisterAwait(context, diagnostic, root, invocation, model);
                continue;
            }

            if (diagnostic.Id is DiagnosticIds.UnforwardedCancellation)
            {
                RegisterToken(context, diagnostic, root, invocation, call, model);
                continue;
            }

            RegisterArgument(context, diagnostic, root, invocation, call, model);
        }
    }

    private static void RegisterArgument(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        InvocationExpressionSyntax invocation,
        IInvocationOperation call,
        SemanticModel model
    )
    {
        var isCancellation = diagnostic.Id is DiagnosticIds.MissingCancellationPropagation;
        ExpressionSyntax? value;
        ExpressionSyntax? parentContext = null;
        string title;
        if (
            diagnostic.Properties.TryGetValue(DiagnosticProperties.DeadlineSeconds, out var seconds)
        )
        {
            var clock = SyntaxFactory
                .ParseExpression("global::System.DateTime")
                .WithAdditionalAnnotations(Simplifier.Annotation);
            value = SyntaxFactory.InvocationExpression(
                CallArgumentEditor.Access(CallArgumentEditor.Access(clock, "UtcNow"), "AddSeconds"),
                SyntaxFactory.ParseArgumentList($"({seconds})")
            );
            title = $"Add a deadline of {seconds} seconds";
        }
        else
        {
            var parent = FindContextParameter(
                diagnostic,
                root,
                invocation,
                model,
                context.CancellationToken
            );
            value = parent is null
                ? null
                : CallArgumentEditor.Access(
                    parent,
                    isCancellation ? "CancellationToken" : "Deadline"
                );
            if (
                parent is not null
                && model
                    .GetSpeculativeTypeInfo(
                        invocation.SpanStart,
                        parent,
                        SpeculativeBindingOption.BindAsExpression
                    )
                    .Type?.Name
                    is "CallContext"
            )
                parentContext = isCancellation ? null : parent;

            title = isCancellation
                ? "Propagate the parent RPC cancellation token"
                : "Propagate the parent RPC deadline";
        }

        if (
            value is not null
            && CallArgumentEditor.SetArgument(
                invocation,
                call,
                model,
                isCancellation ? "cancellationToken" : "deadline",
                value,
                parentContext
            )
                is { } replacement
        )
            RegisterReplacement(
                context,
                diagnostic,
                root,
                invocation,
                replacement.WithAdditionalAnnotations(Formatter.Annotation),
                title
            );
    }

    private static void RegisterToken(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        InvocationExpressionSyntax invocation,
        IInvocationOperation call,
        SemanticModel model
    )
    {
        if (
            diagnostic.Properties.TryGetValue(DiagnosticProperties.TokenParameter, out var name)
            && name is not null
            && FindContextParameter(diagnostic, root, invocation, model, context.CancellationToken)
                is { } parent
            && CallArgumentEditor.AddToken(
                invocation,
                call,
                model,
                name,
                CallArgumentEditor.Access(parent, "CancellationToken")
            )
                is { } replacement
        )
            RegisterReplacement(
                context,
                diagnostic,
                root,
                invocation,
                replacement.WithAdditionalAnnotations(Formatter.Annotation),
                "Propagate the parent RPC cancellation token"
            );
    }

    private static void RegisterAwait(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        InvocationExpressionSyntax invocation,
        SemanticModel model
    )
    {
        // Awaiting a conditional call fails when its receiver is null.
        if (
            invocation.Expression is not MemberAccessExpressionSyntax member
            || !diagnostic.Properties.TryGetValue(
                DiagnosticProperties.AwaitableMethod,
                out var method
            )
            || invocation
                .Ancestors()
                .Any(ancestor => ancestor is CatchFilterClauseSyntax or UnsafeStatementSyntax)
        )
            return;

        var call = invocation.WithExpression(
            member.WithName(
                member.Name.WithIdentifier(
                    SyntaxFactory.Identifier(method!).WithTriviaFrom(member.Name.Identifier)
                )
            )
        );
        if (
            model
                .GetSpeculativeSymbolInfo(
                    invocation.SpanStart,
                    call,
                    SpeculativeBindingOption.BindAsExpression
                )
                .Symbol
            is null
        )
            return;

        ExpressionSyntax replacement = SyntaxFactory.AwaitExpression(
            SyntaxFactory.Token(
                default,
                SyntaxKind.AwaitKeyword,
                SyntaxFactory.TriviaList(SyntaxFactory.Space)
            ),
            call.WithoutTrivia()
        );
        if (
            invocation.Parent
                is MemberAccessExpressionSyntax
                    or ElementAccessExpressionSyntax
                    or PostfixUnaryExpressionSyntax
            || invocation.Parent is ConditionalAccessExpressionSyntax access
                && access.Expression == invocation
        )
            replacement = SyntaxFactory.ParenthesizedExpression(replacement);

        RegisterReplacement(
            context,
            diagnostic,
            root,
            invocation,
            replacement.WithTriviaFrom(invocation).WithAdditionalAnnotations(Formatter.Annotation),
            "Await the asynchronous call"
        );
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
    ) => RegisterChange(context, diagnostic, root.ReplaceNode(original, replacement), title);

    private static void RegisterChange(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        string title
    )
    {
        context.RegisterCodeFix(
            CodeAction.Create(
                title,
                _ => Task.FromResult(context.Document.WithSyntaxRoot(root)),
                diagnostic.Id
            ),
            diagnostic
        );
    }
}
