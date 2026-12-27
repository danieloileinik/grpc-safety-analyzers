using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Analysis;

// Follows a streaming call object inside the method that creates it.
internal sealed class StreamingCallAnalyzer(GrpcSymbols symbols, GrpcCallRecognizer calls)
{
    public void Analyze(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var type = invocation.TargetMethod.ReturnType;
        var readsStream =
            GrpcSymbols.Is(type, symbols.AsyncServerStreamingCall)
            || GrpcSymbols.Is(type, symbols.AsyncDuplexStreamingCall);
        if (
            !readsStream && !GrpcSymbols.Is(type, symbols.AsyncClientStreamingCall)
            || !calls.TryRecognize(invocation, out _)
            || calls.IsInExpressionTree(invocation)
        )
            return;

        var usage = FindUsage(invocation, context.CancellationToken);
        if (usage.Escapes)
            return;

        var rule = (readsStream, usage) switch
        {
            (true, { IsDisposed: false }) => DiagnosticDescriptors.UndisposedStream,
            (false, { AwaitsResponse: true, MayBeCompleted: false }) =>
                DiagnosticDescriptors.IncompleteRequestStream,
            _ => null,
        };
        if (rule is not null)
            context.ReportDiagnostic(Diagnostic.Create(rule, invocation.Syntax.GetLocation()));
    }

    private StreamUsage FindUsage(
        IInvocationOperation invocation,
        CancellationToken cancellationToken
    )
    {
        var usage = new StreamUsage();
        var source = SkipConversions(invocation);
        if (
            source.Parent
            is not IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }
        )
        {
            AddUse(source, usage);
            return usage;
        }

        usage.IsDisposed = IsUsingDeclaration(declarator.Syntax);
        if (!symbols.Locals.IsStable(declarator.Symbol, cancellationToken))
        {
            usage.Escapes = true;
            return usage;
        }

        var owner = FindFunction(declarator.Syntax);
        var model = symbols.Compilation.GetSemanticModel(owner.SyntaxTree);
        foreach (var name in owner.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                name.Identifier.ValueText != declarator.Symbol.Name
                || !SymbolEqualityComparer.Default.Equals(
                    model.GetSymbolInfo(name, cancellationToken).Symbol,
                    declarator.Symbol
                )
            )
                continue;

            // A nested function can run later, for example to read the stream in the background.
            if (
                FindFunction(name) != owner
                || model.GetOperation(name, cancellationToken) is not { } reference
            )
                usage.Escapes = true;
            else
                AddUse(SkipConversions(reference), usage);
        }

        return usage;
    }

    private static void AddUse(IOperation call, StreamUsage usage)
    {
        switch (call.Parent)
        {
            case IExpressionStatementOperation:
            case ISimpleAssignmentOperation { Target: IDiscardOperation }:
            case IInvocationOperation { TargetMethod.Name: "GetStatus" or "GetTrailers" }:
                break;
            case IInvocationOperation { TargetMethod.Name: "Dispose" }:
            case IConditionalAccessOperation
            {
                WhenNotNull: IInvocationOperation { TargetMethod.Name: "Dispose" }
            }:
            case IUsingOperation:
                usage.IsDisposed = true;
                break;
            case IAwaitOperation:
                usage.AwaitsResponse = true;
                break;
            case IPropertyReferenceOperation property:
                AddPropertyUse(property, usage);
                break;
            default:
                usage.Escapes = true;
                break;
        }
    }

    private static void AddPropertyUse(IPropertyReferenceOperation property, StreamUsage usage)
    {
        var isWriter = property.Property.Name is "RequestStream";
        if (
            isWriter
            && property.Parent
                is not (
                    IInvocationOperation { TargetMethod.Name: "WriteAsync" }
                    or IPropertyReferenceOperation { Property.Name: "WriteOptions" }
                )
        )
            usage.MayBeCompleted = true;

        IOperation current = property;
        while (true)
        {
            current = SkipConversions(current);
            switch (current.Parent)
            {
                case IArgumentOperation argument:
                    current = argument;
                    break;
                case IInvocationOperation invocation:
                    current = invocation;
                    break;
                case IPropertyReferenceOperation { Property.Name: "Current" or "WriteOptions" }:
                case IForEachLoopOperation:
                case IExpressionStatementOperation:
                    return;
                case IPropertyReferenceOperation next:
                    current = next;
                    break;
                case IAwaitOperation:
                    usage.AwaitsResponse |= property.Property.Name is "ResponseAsync";
                    return;
                default:
                    usage.Escapes = true;
                    return;
            }
        }
    }

    private static IOperation SkipConversions(IOperation operation)
    {
        while (operation.Parent is IConversionOperation or IParenthesizedOperation)
            operation = operation.Parent;

        return operation;
    }

    private static bool IsUsingDeclaration(SyntaxNode declarator) =>
        declarator.Parent?.Parent
            is UsingStatementSyntax
                or LocalDeclarationStatementSyntax { UsingKeyword.RawKind: not 0 };

    private static SyntaxNode FindFunction(SyntaxNode node) =>
        node.Ancestors()
            .FirstOrDefault(ancestor =>
                ancestor
                    is AnonymousFunctionExpressionSyntax
                        or LocalFunctionStatementSyntax
                        or BaseMethodDeclarationSyntax
                        or AccessorDeclarationSyntax
            )
        ?? node.SyntaxTree.GetRoot();
}
