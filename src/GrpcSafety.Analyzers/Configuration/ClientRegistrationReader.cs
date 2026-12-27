using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

// Reads one client registration and the builder calls that follow it.
internal sealed class ClientRegistrationReader(GrpcSymbols symbols)
{
    private readonly INamedTypeSymbol? _builder = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.IHttpClientBuilder"
    );
    private readonly INamedTypeSymbol? _channelExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcHttpClientBuilderExtensions"
        );
    private readonly INamedTypeSymbol? _clientExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcClientServiceExtensions"
        );
    private readonly INamedTypeSymbol? _codeFirstExtensions =
        symbols.Compilation.GetTypeByMetadataName("ProtoBuf.Grpc.ClientFactory.ServicesExtensions");
    private readonly INamedTypeSymbol? _deadlinePropagationExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcServerHttpClientBuilderExtensions"
        );
    private readonly INamedTypeSymbol? _factoryOptions = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Net.ClientFactory.GrpcClientFactoryOptions"
    );
    private readonly INamedTypeSymbol? _httpExtensions = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.HttpClientBuilderExtensions"
    );
    private readonly InterceptorReader _interceptors = new(symbols);
    private readonly LocalValueResolver _locals = symbols.Locals;
    private readonly TransportHandlerRecognizer _transports = new(symbols);

    public bool IsAvailable => _clientExtensions is not null;

    public bool IsRegistration(IMethodSymbol method) =>
        method.TypeArguments.Length == 1
        && (
            method.Name is "AddGrpcClient"
                && GrpcSymbols.Is(method.ContainingType, _clientExtensions)
            || method.Name is "AddCodeFirstGrpcClient"
                && GrpcSymbols.Is(method.ContainingType, _codeFirstExtensions)
        );

    public bool IsChannelCallback(IMethodSymbol method) =>
        method.Name is "ConfigureChannel"
        && GrpcSymbols.Is(method.ContainingType, _channelExtensions);

    // An unnamed client is registered under its short type name.
    public string? ReadName(
        IInvocationOperation registration,
        ITypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        var name = registration.Arguments.FirstOrDefault(argument =>
            argument.Parameter?.Type.SpecialType is SpecialType.System_String
        );

        return name is null
            ? client.Name
            : _locals.Resolve(name.Value, cancellationToken).ConstantValue.Value as string;
    }

    public ClientConfiguration Read(
        InvocationExpressionSyntax syntax,
        CancellationToken cancellationToken
    )
    {
        var model = symbols.Compilation.GetSemanticModel(syntax.SyntaxTree);
        if (model.GetOperation(syntax, cancellationToken) is not IInvocationOperation registration)
            return ClientConfiguration.Opaque("the registration is incomplete");
        if (IsConditional(syntax, cancellationToken))
            return ClientConfiguration.Opaque("the registration may not always run");
        if (!OnlyConfiguresAddress(registration, cancellationToken))
            return ClientConfiguration.Opaque("the factory options set more than the address");

        var setup = new ClientSetup(symbols);
        if (!ReadChain(registration, setup, cancellationToken, out var terminal))
            return ClientConfiguration.Opaque(setup.Obstacle);

        if (
            terminal.Parent
                is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }
                ? !ReadBuilderUses(terminal, declarator.Symbol, setup, cancellationToken)
                : terminal.Parent is not IExpressionStatementOperation
        )
            return ClientConfiguration.Opaque(setup.Obstacle);

        return new ClientConfiguration(
            true,
            setup.SuppressContextNotFoundErrors.HasValue
                ? ProtectionState.Protected
                : ProtectionState.Unprotected,
            setup.Channel.Configuration,
            setup.SuppressContextNotFoundErrors is true,
            interceptors: setup.Interceptors.ToImmutable()
        );
    }

    // Accepts builder calls that cannot limit a call.
    public bool HasNeutralChain(IOperation start, CancellationToken cancellationToken)
    {
        var terminal = start;
        while (FluentParent(terminal) is { } next)
        {
            if (!IsNeutral(next, cancellationToken))
                return false;

            terminal = next;
        }

        return terminal.Parent is IExpressionStatementOperation or IReturnOperation;
    }

    private bool ReadBuilderUses(
        IOperation registration,
        ILocalSymbol builder,
        ClientSetup setup,
        CancellationToken cancellationToken
    )
    {
        if (!_locals.IsStable(builder, cancellationToken))
            return false;

        var scope =
            registration.Syntax.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault()
            ?? registration.Syntax.SyntaxTree.GetRoot(cancellationToken);
        var model = symbols.Compilation.GetSemanticModel(scope.SyntaxTree);
        foreach (var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                identifier.Identifier.ValueText != builder.Name
                || !SymbolEqualityComparer.Default.Equals(
                    model.GetSymbolInfo(identifier, cancellationToken).Symbol,
                    builder
                )
            )
                continue;

            if (
                IsConditional(identifier, cancellationToken)
                || !AlwaysReachesBuilderUse(model, registration.Syntax, identifier)
                || model.GetOperation(identifier, cancellationToken)
                    is not ILocalReferenceOperation reference
                || !ReadChain(reference, setup, cancellationToken, out var end)
                || end.Parent is not IExpressionStatementOperation
            )
                return false;
        }

        return true;
    }

    private static bool AlwaysReachesBuilderUse(
        SemanticModel model,
        SyntaxNode registration,
        IdentifierNameSyntax reference
    )
    {
        var start = registration.FirstAncestorOrSelf<LocalDeclarationStatementSyntax>();
        var end = reference.FirstAncestorOrSelf<ExpressionStatementSyntax>();
        if (start is null || end is null || start.Span.End > end.SpanStart)
            return false;

        // AnalyzeControlFlow expects statements from the same block or top-level program.
        if (
            start.Parent != end.Parent
            && !(start.Parent is GlobalStatementSyntax && end.Parent is GlobalStatementSyntax)
        )
            return false;

        return model.AnalyzeControlFlow(start, end)
            is {
                Succeeded: true,
                EndPointIsReachable: true,
                ExitPoints.IsEmpty: true,
                EntryPoints.IsEmpty: true
            };
    }

    private bool ReadChain(
        IOperation start,
        ClientSetup setup,
        CancellationToken cancellationToken,
        out IOperation terminal
    )
    {
        terminal = start;
        while (FluentParent(terminal) is { } next)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReadBuilderCall(next, setup, cancellationToken))
            {
                setup.Obstacle = next.TargetMethod.Name is "ConfigureChannel"
                    ? setup.Channel.Obstacle
                    : $"'{next.TargetMethod.Name}' may limit or change calls";
                return false;
            }

            terminal = next;
        }

        return true;
    }

    private bool ReadBuilderCall(
        IInvocationOperation call,
        ClientSetup setup,
        CancellationToken cancellationToken
    )
    {
        var method = call.TargetMethod;
        if (
            method.Name is "EnableCallContextPropagation"
            && GrpcSymbols.Is(method.ContainingType, _deadlinePropagationExtensions)
        )
        {
            if (!TryReadContextSuppression(call, cancellationToken, out var suppress))
                return false;

            // Each registration adds an interceptor. All must allow a missing context.
            setup.SuppressContextNotFoundErrors =
                setup.SuppressContextNotFoundErrors is not false && suppress;
            return true;
        }

        if (_interceptors.ReadRegistration(call, cancellationToken) is { } interceptors)
        {
            setup.Interceptors.AddRange(interceptors);
            return true;
        }

        // All callbacks contribute to the final channel configuration in registration order.
        return IsChannelCallback(method)
            ? setup.Channel.ReadCallback(call, cancellationToken)
            : IsNeutral(call, cancellationToken);
    }

    // These extensions cannot add a deadline or change the retry policy.
    private bool IsNeutral(IInvocationOperation invocation, CancellationToken cancellationToken)
    {
        var method = invocation.TargetMethod;
        return method.Name switch
        {
            "AddCallCredentials" => GrpcSymbols.Is(method.ContainingType, _channelExtensions),
            "ConfigureCodeFirstGrpcClient" => GrpcSymbols.Is(
                method.ContainingType,
                _codeFirstExtensions
            ),
            "SetHandlerLifetime" => GrpcSymbols.Is(method.ContainingType, _httpExtensions),
            "ConfigurePrimaryHttpMessageHandler" => GrpcSymbols.Is(
                method.ContainingType,
                _httpExtensions
            ) && _transports.ReturnsTransport(invocation, cancellationToken),
            _ => false,
        };
    }

    private IInvocationOperation? FluentParent(IOperation operation)
    {
        var current = operation;
        while (current.Parent is IConversionOperation)
            current = current.Parent;
        if (
            current.Parent is IArgumentOperation argument
            && GrpcSymbols.Is(argument.Parameter?.Type, _builder)
            && argument.Parent is IInvocationOperation extension
        )
            return extension;

        return
            current.Parent is IInvocationOperation invocation
            && ReferenceEquals(invocation.Instance, current)
            ? invocation
            : null;
    }

    // The address may be a runtime value. Other factory options can add deadlines or interceptors.
    private bool OnlyConfiguresAddress(
        IInvocationOperation registration,
        CancellationToken cancellationToken
    ) =>
        registration
            .Arguments.Where(argument => argument.Parameter?.Type.TypeKind is TypeKind.Delegate)
            .All(argument =>
                _locals.ResolveLambda(argument.Value, cancellationToken) is { } lambda
                && lambda
                    .Body.Descendants()
                    .OfType<IParameterReferenceOperation>()
                    .Where(reference => GrpcSymbols.Is(reference.Type, _factoryOptions))
                    .All(reference =>
                        reference.Parent is IPropertyReferenceOperation { Property.Name: "Address" }
                    )
            );

    private bool TryReadContextSuppression(
        IInvocationOperation invocation,
        CancellationToken cancellationToken,
        out bool suppress
    )
    {
        suppress = false;
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Type.TypeKind is not TypeKind.Delegate)
                continue;
            if (_locals.ResolveLambda(argument.Value, cancellationToken) is not { } lambda)
                return false;

            foreach (var statement in lambda.Body.Operations)
            {
                if (statement is IReturnOperation { ReturnedValue: null })
                    continue;
                if (
                    statement
                        is not IExpressionStatementOperation
                        {
                            Operation: ISimpleAssignmentOperation
                            {
                                Target: IPropertyReferenceOperation
                                {
                                    Property.Name: "SuppressContextNotFoundErrors",
                                    Instance: IParameterReferenceOperation parameter
                                },
                                Value.ConstantValue: { HasValue: true, Value: bool value }
                            }
                        }
                    || !lambda.Symbol.Parameters.Contains(
                        parameter.Parameter,
                        SymbolEqualityComparer.Default
                    )
                )
                    return false;

                suppress = value;
            }
        }

        return true;
    }

    private bool IsConditional(SyntaxNode syntax, CancellationToken cancellationToken) =>
        syntax
            .Ancestors()
            .Any(ancestor =>
                ancestor switch
                {
                    IfStatementSyntax
                    or ConditionalExpressionSyntax
                    or SwitchStatementSyntax
                    or SwitchExpressionSyntax
                    or ForStatementSyntax
                    or ForEachStatementSyntax
                    or ForEachVariableStatementSyntax
                    or WhileStatementSyntax
                    or DoStatementSyntax
                    or TryStatementSyntax
                    or LocalFunctionStatementSyntax => true,
                    AnonymousFunctionExpressionSyntax lambda => !IsHostServicesCallback(
                        lambda,
                        cancellationToken
                    ),
                    _ => false,
                }
            );

    // The host always runs its ConfigureServices callbacks.
    private bool IsHostServicesCallback(
        AnonymousFunctionExpressionSyntax lambda,
        CancellationToken cancellationToken
    ) =>
        lambda.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call }
        && symbols
            .Compilation.GetSemanticModel(call.SyntaxTree)
            .GetSymbolInfo(call, cancellationToken)
            .Symbol
            is IMethodSymbol { Name: "ConfigureServices" } method
        && method.ContainingNamespace.ToDisplayString()
            is "Microsoft.Extensions.Hosting"
                or "Microsoft.AspNetCore.Hosting";

    private sealed class ClientSetup(GrpcSymbols symbols)
    {
        public ChannelConfigurationReader Channel { get; } = new(symbols);
        public ImmutableArray<ITypeSymbol>.Builder Interceptors { get; } =
            ImmutableArray.CreateBuilder<ITypeSymbol>();
        public bool? SuppressContextNotFoundErrors { get; set; }
        public string Obstacle { get; set; } = "the client builder is used in an unsupported way";
    }
}
