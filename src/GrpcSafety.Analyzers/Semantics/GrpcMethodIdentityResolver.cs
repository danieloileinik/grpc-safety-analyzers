using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Protobuf;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Semantics;

internal sealed class GrpcMethodIdentityResolver(
    GrpcSymbols symbols,
    IProtoContractResolver contracts
)
{
    private readonly GrpcCallRecognizer _calls = new(symbols);
    private readonly ConcurrentDictionary<IMethodSymbol, ProtoMethodIdentity?> _generatedMethods =
        new(SymbolEqualityComparer.Default);
    private readonly LocalValueResolver _locals = symbols.Locals;

    public ProtoMethodIdentity? Resolve(GrpcCall call, CancellationToken cancellationToken)
    {
        return call.IsCallInvoker
            ? ReadMethodArgument(call.Invocation, cancellationToken)
            : _generatedMethods.GetOrAdd(
                call.Invocation.TargetMethod,
                method =>
                    ReadGeneratedMethod(
                        method,
                        [with(SymbolEqualityComparer.Default)],
                        cancellationToken
                    )
            );
    }

    private ProtoMethodIdentity? ReadGeneratedMethod(
        IMethodSymbol method,
        HashSet<IMethodSymbol> visited,
        CancellationToken cancellationToken
    )
    {
        if (visited.Count >= 16 || !visited.Add(method))
            return null;
        // Only this compilation's syntax trees can be read through its semantic models.
        if (
            method.DeclaringSyntaxReferences.IsEmpty
            || method.DeclaringSyntaxReferences.Any(reference =>
                !symbols.Compilation.ContainsSyntaxTree(reference.SyntaxTree)
            )
        )
            return MatchContract(method, cancellationToken);

        ProtoMethodIdentity? found = null;
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            var declaration = reference.GetSyntax(cancellationToken);
            var model = symbols.Compilation.GetSemanticModel(declaration.SyntaxTree);
            foreach (
                var syntax in declaration.DescendantNodes().OfType<InvocationExpressionSyntax>()
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (
                    model.GetOperation(syntax, cancellationToken)
                        is not IInvocationOperation invocation
                    || !_calls.TryRecognize(invocation, out var nested)
                )
                    continue;
                var identity =
                    nested.IsCallInvoker ? ReadMethodArgument(invocation, cancellationToken)
                    : SymbolEqualityComparer.Default.Equals(
                        invocation.TargetMethod.ContainingType,
                        method.ContainingType
                    )
                        ? ReadGeneratedMethod(invocation.TargetMethod, visited, cancellationToken)
                    : null;
                if (identity is null || found is not null)
                    return null;
                found = identity;
            }
        }

        return found;
    }

    private ProtoMethodIdentity? MatchContract(
        IMethodSymbol method,
        CancellationToken cancellationToken
    )
    {
        var client = method.ContainingType;
        if (
            client.ContainingType is not { IsStatic: true, ContainingType: null } service
            || client.Name != service.Name + "Client"
            || method.ReturnType is not INamedTypeSymbol result
        )
            return null;

        var ns = service.ContainingNamespace;
        var contract = contracts.FindClientService(
            ns.IsGlobalNamespace ? string.Empty : ns.ToDisplayString(),
            service.Name,
            cancellationToken
        );
        if (contract is not { } match)
            return null;

        // Only unary calls have a generated Async suffix. An RPC can itself end in Async.
        var name = method.Name;
        var asyncUnary = GrpcSymbols.Is(result, symbols.AsyncUnaryCall);
        if (asyncUnary)
        {
            if (!name.EndsWith("Async", StringComparison.Ordinal))
                return null;
            name = name.Substring(0, name.Length - "Async".Length);
        }

        if (!match.Service.Methods.TryGetValue(name, out var rpc))
            return null;

        var duplex = GrpcSymbols.Is(result, symbols.AsyncDuplexStreamingCall);
        var clientStreaming = duplex || GrpcSymbols.Is(result, symbols.AsyncClientStreamingCall);
        var serverStreaming = duplex || GrpcSymbols.Is(result, symbols.AsyncServerStreamingCall);
        if (clientStreaming != rpc.ClientStreaming || serverStreaming != rpc.ServerStreaming)
            return null;

        var request = clientStreaming
            ? result.TypeArguments[0]
            : method.Parameters.FirstOrDefault()?.Type;
        var response =
            clientStreaming ? result.TypeArguments[1]
            : serverStreaming || asyncUnary ? result.TypeArguments[0]
            : result;
        return request?.Name == rpc.Request && response.Name == rpc.Response
            ? new ProtoMethodIdentity(match.FullName, name)
            : null;
    }

    private ProtoMethodIdentity? ReadMethodArgument(
        IInvocationOperation invocation,
        CancellationToken cancellationToken
    )
    {
        var argument = invocation.Arguments.FirstOrDefault(item =>
            item.Parameter?.Name == "method"
        );
        if (argument is null)
            return null;
        var operation = _locals.Resolve(argument.Value, cancellationToken);
        if (operation is IFieldReferenceOperation field)
            operation = ReadFieldInitializer(field.Field, cancellationToken) ?? operation;
        if (
            operation is not IObjectCreationOperation { Initializer: null } creation
            || !GrpcSymbols.Is(creation.Type, symbols.Method)
        )
            return null;
        var service = creation.Arguments.FirstOrDefault(item =>
            item.Parameter?.Name == "serviceName"
        );
        var method = creation.Arguments.FirstOrDefault(item => item.Parameter?.Name == "name");
        var serviceName = service is null ? null : ReadString(service.Value, cancellationToken);
        var methodName = method is null ? null : ReadString(method.Value, cancellationToken);
        return string.IsNullOrEmpty(serviceName) || string.IsNullOrEmpty(methodName)
            ? null
            : new ProtoMethodIdentity(serviceName!, methodName!);
    }

    private string? ReadString(IOperation operation, CancellationToken cancellationToken)
    {
        operation = _locals.Resolve(operation, cancellationToken);
        if (operation is IFieldReferenceOperation field)
            operation = ReadFieldInitializer(field.Field, cancellationToken) ?? operation;
        return operation.ConstantValue is { HasValue: true, Value: string value } ? value : null;
    }

    private IOperation? ReadFieldInitializer(
        IFieldSymbol field,
        CancellationToken cancellationToken
    )
    {
        if (
            !field.IsStatic
            || !field.IsReadOnly
            || field.ContainingType.StaticConstructors.Any(constructor =>
                !constructor.DeclaringSyntaxReferences.IsEmpty
            )
            || field.DeclaringSyntaxReferences.Length != 1
            || !symbols.Compilation.ContainsSyntaxTree(
                field.DeclaringSyntaxReferences[0].SyntaxTree
            )
            || field.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken)
                is not VariableDeclaratorSyntax { Initializer.Value: { } initializer }
        )
            return null;
        var model = symbols.Compilation.GetSemanticModel(initializer.SyntaxTree);
        return model.GetOperation(initializer, cancellationToken) is { } value
            ? LocalValueResolver.Unwrap(value)
            : null;
    }
}
