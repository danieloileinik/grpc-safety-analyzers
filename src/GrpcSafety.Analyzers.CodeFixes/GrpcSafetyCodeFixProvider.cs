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
            DiagnosticIds.ShiftedParentDeadline,
            DiagnosticIds.UnmatchedRetrySelector,
            DiagnosticIds.CappedRetryAttempts,
            DiagnosticIds.ReusedDeadline,
            DiagnosticIds.BlockingCall,
            DiagnosticIds.UnboundedChildDeadline,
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
            switch (diagnostic.Id)
            {
                case DiagnosticIds.IgnoredCallOptions:
                    RegisterOptionsAssignment(context, diagnostic, root, node, model);
                    break;
                case DiagnosticIds.UnreachableCancellationHandler:
                    Register(
                        CancellationHandlerRewriter.Rewrite(node, model),
                        "Catch RpcException with StatusCode.Cancelled"
                    );
                    break;
                case DiagnosticIds.UndisposedStream:
                    Register(
                        StreamDeclarationEditor.AddUsing(node),
                        "Dispose the call with a using declaration"
                    );
                    break;
                case DiagnosticIds.IncompleteRequestStream:
                    if (StreamDeclarationEditor.CompleteStream(root, node) is { } completed)
                        RegisterChange(
                            context,
                            diagnostic,
                            completed,
                            "Complete the request stream before awaiting the response"
                        );
                    break;
                case DiagnosticIds.InvalidDeadlineKind:
                    Register(
                        DeadlineExpressionEditor.UseUtcClock(
                            model.GetOperation(node, context.CancellationToken)
                        ),
                        "Use DateTime.UtcNow"
                    );
                    break;
                case DiagnosticIds.ShiftedParentDeadline:
                    Register(
                        DeadlineExpressionEditor.GuardShift(node, model, context.CancellationToken),
                        "Keep an absent parent deadline unchanged"
                    );
                    break;
                case DiagnosticIds.ReusedDeadline:
                    Register(
                        DeadlineExpressionEditor.InlineClock(
                            node,
                            model,
                            context.CancellationToken
                        ),
                        "Calculate the deadline for each call"
                    );
                    break;
                case DiagnosticIds.UnboundedChildDeadline:
                    if (
                        FindContextParameter(
                            diagnostic,
                            root,
                            node,
                            model,
                            context.CancellationToken
                        ) is
                        { } parent
                    )
                        Register(
                            DeadlineExpressionEditor.LimitByParent(
                                node,
                                parent,
                                model,
                                context.CancellationToken
                            ),
                            "Limit the deadline by the parent RPC deadline"
                        );
                    break;
                case DiagnosticIds.UnmatchedRetrySelector:
                    if (Property(DiagnosticProperties.Selector) is { } selector)
                        Register(
                            RetryConfigurationEditor.ReplaceSelector(
                                node,
                                selector,
                                model,
                                context.CancellationToken
                            ),
                            $"Use the selector '{selector}'"
                        );
                    break;
                case DiagnosticIds.CappedRetryAttempts:
                    if (Property(DiagnosticProperties.AllowedAttempts) is { } allowed)
                        Register(
                            RetryConfigurationEditor.SetAttempts(node, allowed),
                            $"Set MaxAttempts to {allowed}"
                        );
                    if (Property(DiagnosticProperties.RequestedAttempts) is { } requested)
                        Register(
                            RetryConfigurationEditor.RaiseLimit(
                                node,
                                requested,
                                model,
                                context.CancellationToken
                            ),
                            $"Set MaxRetryAttempts to {requested}",
                            DiagnosticIds.CappedRetryAttempts + ".Limit"
                        );
                    break;
                default:
                    RegisterCallChange(context, diagnostic, root, node, model);
                    break;
            }

            string? Property(string name) =>
                diagnostic.Properties.TryGetValue(name, out var value) ? value : null;

            void Register(
                (SyntaxNode Original, SyntaxNode Replacement)? change,
                string title,
                string? equivalenceKey = null
            )
            {
                if (change is var (original, replacement))
                    RegisterChange(
                        context,
                        diagnostic,
                        root.ReplaceNode(original, replacement),
                        title,
                        equivalenceKey
                    );
            }
        }
    }

    private static void RegisterCallChange(
        CodeFixContext context,
        Diagnostic diagnostic,
        SyntaxNode root,
        SyntaxNode node,
        SemanticModel model
    )
    {
        if (
            node is not InvocationExpressionSyntax invocation
            || model.GetOperation(invocation, context.CancellationToken)
                is not IInvocationOperation call
        )
            return;

        switch (diagnostic.Id)
        {
            case DiagnosticIds.BlockingCall:
                RegisterAwait(context, diagnostic, root, invocation, model);
                break;
            case DiagnosticIds.UnforwardedCancellation:
                RegisterToken(context, diagnostic, root, invocation, call, model);
                break;
            default:
                RegisterArgument(context, diagnostic, root, invocation, call, model);
                break;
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
        SyntaxNode node,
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
        foreach (var ancestor in node.Ancestors())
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
                node.SpanStart,
                name,
                SpeculativeBindingOption.BindAsExpression
            )
            .Symbol;
        return symbol is not null && SymbolEqualityComparer.Default.Equals(symbol, visible)
            ? name
            : null;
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
        string title,
        string? equivalenceKey = null
    )
    {
        context.RegisterCodeFix(
            CodeAction.Create(
                title,
                _ => Task.FromResult(context.Document.WithSyntaxRoot(root)),
                equivalenceKey ?? diagnostic.Id
            ),
            diagnostic
        );
    }
}
