using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class ClientRegistrationIndex(GrpcSymbols symbols)
{
    private readonly INamedTypeSymbol? _builder = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.IHttpClientBuilder"
    );
    private readonly INamedTypeSymbol? _channelExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcHttpClientBuilderExtensions"
        );
    private readonly INamedTypeSymbol? _httpExtensions = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.HttpClientBuilderExtensions"
    );
    private readonly INamedTypeSymbol? _clientExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcClientServiceExtensions"
        );
    private readonly ConcurrentDictionary<
        InvocationExpressionSyntax,
        ClientConfiguration
    > _clients = new();
    private readonly INamedTypeSymbol? _deadlinePropagationExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcServerHttpClientBuilderExtensions"
        );
    private readonly INamedTypeSymbol? _factoryOptions = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Net.ClientFactory.GrpcClientFactoryOptions"
    );
    private readonly INamedTypeSymbol? _httpFactoryOptions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.Http.HttpClientFactoryOptions"
        );
    private readonly INamedTypeSymbol? _httpServiceExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions"
        );
    private readonly INamedTypeSymbol? _services = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.IServiceCollection"
    );
    private readonly INamedTypeSymbol? _serviceDescriptor =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.ServiceDescriptor"
        );
    private readonly INamedTypeSymbol? _serviceExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions"
        );
    private readonly INamedTypeSymbol? _descriptorExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions"
        );
    private readonly INamedTypeSymbol? _optionsExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions"
        );
    private readonly object _indexGate = new();
    private RegistrationMap? _index;
    private readonly LocalValueResolver _locals = symbols.Locals;
    private readonly TransportHandlerRecognizer _transports = new(symbols);

    public ClientConfiguration Resolve(INamedTypeSymbol client, CancellationToken cancellationToken)
    {
        return Resolve(client, null, cancellationToken);
    }

    public ClientConfiguration ResolveNamed(
        INamedTypeSymbol client,
        IOperation name,
        CancellationToken cancellationToken
    )
    {
        return
            _locals.Resolve(name, cancellationToken).ConstantValue
                is { HasValue: true, Value: string value }
            ? Resolve(client, value, cancellationToken)
            : ClientConfiguration.Opaque;
    }

    public ClientConfiguration ResolveRegistration(
        IInvocationOperation registration,
        INamedTypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        return ReadName(registration, client, cancellationToken) is { } name
            ? Resolve(client, name, cancellationToken)
            : ClientConfiguration.Opaque;
    }

    // An injected client uses its only registration, whatever name that registration has.
    private ClientConfiguration Resolve(
        INamedTypeSymbol client,
        string? name,
        CancellationToken cancellationToken
    )
    {
        if (_clientExtensions is null)
            return ClientConfiguration.Unresolved;

        var map = GetIndex(cancellationToken);
        if (map.HasGlobalConflict || map.Conflicts.Contains(client))
            return ClientConfiguration.Opaque;

        var matches = map
            .Registrations.Where(item =>
                SymbolEqualityComparer.Default.Equals(item.Client, client)
                && (name is null || item.Name == name)
            )
            .Take(2)
            .ToArray();

        return matches.Length switch
        {
            0 => ClientConfiguration.Unresolved,
            1 => _clients.GetOrAdd(
                matches[0].Syntax,
                syntax => ReadRegistration(syntax, cancellationToken)
            ),
            _ => ClientConfiguration.Opaque,
        };
    }

    private RegistrationMap GetIndex(CancellationToken cancellationToken)
    {
        lock (_indexGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _index ??= BuildIndex(cancellationToken);
        }
    }

    private RegistrationMap BuildIndex(CancellationToken cancellationToken)
    {
        var map = new RegistrationMap();
        foreach (var tree in symbols.Compilation.SyntaxTrees)
        {
            var model = symbols.Compilation.GetSemanticModel(tree);
            bool? mentionsServices = null;
            foreach (
                var syntax in tree.GetRoot(cancellationToken)
                    .DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (
                    !MayChangeRegistrations(syntax)
                    || IsCommonCollectionCall(syntax)
                        && !(mentionsServices ??= MentionsServices(tree, cancellationToken))
                    || model.GetOperation(syntax, cancellationToken)
                        is not IInvocationOperation call
                )
                    continue;

                var method = call.TargetMethod;
                if (
                    method.Name is "AddGrpcClient"
                    && GrpcSymbols.Is(method.ContainingType, _clientExtensions)
                    && method.TypeArguments.Length == 1
                )
                {
                    var client = method.TypeArguments[0];
                    if (ReadName(call, client, cancellationToken) is { } name)
                        map.Registrations.Add((client, name, syntax));
                    else
                        map.Conflicts.Add(client);
                }
                else if (
                    ConfiguresEveryClient(call, cancellationToken)
                    || ChangesServiceCollection(call)
                        && !TryAddConflicts(map, call, cancellationToken)
                )
                {
                    map.HasGlobalConflict = true;
                    return map;
                }
            }
        }

        return map;
    }

    // An unnamed client is registered under its short type name.
    private string? ReadName(
        IInvocationOperation registration,
        ITypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        var name = registration.Arguments.FirstOrDefault(argument =>
            argument.Parameter?.Name is "name"
        );

        return name is null
            ? client.Name
            : _locals.Resolve(name.Value, cancellationToken).ConstantValue.Value as string;
    }

    private ClientConfiguration ReadRegistration(
        InvocationExpressionSyntax syntax,
        CancellationToken cancellationToken
    )
    {
        if (
            symbols
                .Compilation.GetSemanticModel(syntax.SyntaxTree)
                .GetOperation(syntax, cancellationToken)
            is not IInvocationOperation registration
        )
            return ClientConfiguration.Opaque;

        if (
            IsConditional(registration.Syntax, cancellationToken)
            || !OnlyConfiguresAddress(registration, cancellationToken)
        )
            return ClientConfiguration.Opaque;

        bool? suppressContextNotFoundErrors = null;
        var channel = new ChannelConfigurationReader(symbols);
        if (
            !ReadChain(
                registration,
                ref suppressContextNotFoundErrors,
                channel,
                cancellationToken,
                out var terminal
            )
        )
            return ClientConfiguration.Opaque;

        if (
            terminal.Parent is IVariableInitializerOperation
            {
                Parent: IVariableDeclaratorOperation declarator
            }
        )
        {
            if (!_locals.IsStable(declarator.Symbol, cancellationToken))
                return ClientConfiguration.Opaque;
            var scope =
                terminal.Syntax.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault()
                ?? terminal.Syntax.SyntaxTree.GetRoot(cancellationToken);
            var model = symbols.Compilation.GetSemanticModel(scope.SyntaxTree);
            foreach (var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (
                    identifier.Identifier.ValueText != declarator.Symbol.Name
                    || !SymbolEqualityComparer.Default.Equals(
                        model.GetSymbolInfo(identifier, cancellationToken).Symbol,
                        declarator.Symbol
                    )
                )
                    continue;

                if (
                    IsConditional(identifier, cancellationToken)
                    || !AlwaysReachesBuilderUse(model, terminal.Syntax, identifier)
                    || model.GetOperation(identifier, cancellationToken)
                        is not ILocalReferenceOperation reference
                    || !ReadChain(
                        reference,
                        ref suppressContextNotFoundErrors,
                        channel,
                        cancellationToken,
                        out var end
                    )
                    || end.Parent is not IExpressionStatementOperation
                )
                    return ClientConfiguration.Opaque;
            }
        }
        else if (terminal.Parent is not IExpressionStatementOperation)
        {
            return ClientConfiguration.Opaque;
        }

        return new ClientConfiguration(
            true,
            suppressContextNotFoundErrors.HasValue
                ? ProtectionState.Protected
                : ProtectionState.Unprotected,
            channel.Configuration,
            suppressContextNotFoundErrors is true
        );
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
        ref bool? suppressContextNotFoundErrors,
        ChannelConfigurationReader channel,
        CancellationToken cancellationToken,
        out IOperation terminal
    )
    {
        terminal = start;
        while (FluentParent(terminal) is { } next)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var method = next.TargetMethod;
            if (
                method.Name is "EnableCallContextPropagation"
                && GrpcSymbols.Is(method.ContainingType, _deadlinePropagationExtensions)
            )
            {
                if (!TryReadContextSuppression(next, cancellationToken, out var suppress))
                    return false;

                // Each registration adds an interceptor. All must allow a missing context.
                suppressContextNotFoundErrors =
                    suppressContextNotFoundErrors is not false && suppress;
            }
            else if (
                method.Name is "ConfigureChannel"
                && GrpcSymbols.Is(method.ContainingType, _channelExtensions)
                && channel.ReadCallback(next, cancellationToken)
            )
            {
                // All callbacks contribute to the final channel configuration in registration order.
            }
            else if (!IsNeutral(next, cancellationToken))
            {
                return false;
            }

            terminal = next;
        }

        return true;
    }

    // These extensions cannot add a deadline or change the retry policy.
    private bool IsNeutral(IInvocationOperation invocation, CancellationToken cancellationToken)
    {
        var method = invocation.TargetMethod;
        return method.Name switch
        {
            "AddCallCredentials" => GrpcSymbols.Is(method.ContainingType, _channelExtensions),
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

    // Binding every call in the project is slow, so names are compared before semantic analysis.
    private static bool MayChangeRegistrations(InvocationExpressionSyntax invocation)
    {
        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax simple => simple,
            _ => null,
        };

        return name?.Identifier.ValueText
            is "AddGrpcClient"
                or "AddOptions"
                or "AddOptionsWithValidateOnStart"
                or "Configure"
                or "ConfigureAll"
                or "ConfigureHttpClientDefaults"
                or "ConfigureOptions"
                or "PostConfigure"
                or "PostConfigureAll"
                or "Add"
                or "AddSingleton"
                or "AddScoped"
                or "AddTransient"
                or "TryAdd"
                or "TryAddSingleton"
                or "TryAddScoped"
                or "TryAddTransient"
                or "TryAddEnumerable"
                or "Replace"
                or "RemoveAll";
    }

    // Lists and strings share these names, so most files can be skipped without binding.
    private static bool IsCommonCollectionCall(InvocationExpressionSyntax invocation) =>
        invocation.Expression
            is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Add" or "Replace" };

    private static bool MentionsServices(SyntaxTree tree, CancellationToken cancellationToken)
    {
        var source = tree.GetText(cancellationToken).ToString();

        return source.Contains("Services")
            || source.Contains("ServiceCollection")
            || source.Contains("ServiceDescriptor");
    }

    // These calls can add a deadline, an interceptor or a handler to any registered client.
    private bool ConfiguresEveryClient(
        IInvocationOperation invocation,
        CancellationToken cancellationToken
    )
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (GrpcSymbols.Is(method.ContainingType, _httpServiceExtensions))
            return method.Name is "ConfigureHttpClientDefaults"
                && !HasNeutralDefaults(invocation, cancellationToken);

        return GrpcSymbols.Is(method.ContainingType, _optionsExtensions)
            && (
                method.Name is "ConfigureOptions"
                    ? ConfiguresFactoryOptions(invocation)
                    : invocation.TargetMethod.TypeArguments.Any(IsFactoryOptions)
            );
    }

    private bool HasNeutralDefaults(
        IInvocationOperation invocation,
        CancellationToken cancellationToken
    ) =>
        invocation
            .Arguments.Where(argument => argument.Parameter?.Type.TypeKind is TypeKind.Delegate)
            .All(argument =>
                _locals.ResolveLambda(argument.Value, cancellationToken) is { } lambda
                && lambda
                    .Body.Descendants()
                    .OfType<IParameterReferenceOperation>()
                    .Where(reference => GrpcSymbols.Is(reference.Type, _builder))
                    .All(reference => HasNeutralChain(reference, cancellationToken))
            );

    private bool HasNeutralChain(IOperation start, CancellationToken cancellationToken)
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

    // The setup class may be a type argument, a typeof expression or an instance.
    private bool ConfiguresFactoryOptions(IInvocationOperation invocation)
    {
        var setup =
            invocation.TargetMethod.TypeArguments.FirstOrDefault()
            ?? invocation
                .Arguments.Select(argument => LocalValueResolver.Unwrap(argument.Value))
                .Select(value => value is ITypeOfOperation type ? type.TypeOperand : value?.Type)
                .LastOrDefault();

        return setup is null or { SpecialType: SpecialType.System_Object }
            || setup.Name is "Type"
            || setup.AllInterfaces.Any(IsFactoryOptionsSetup);
    }

    private bool IsFactoryOptions(ITypeSymbol type) =>
        GrpcSymbols.Is(type, _factoryOptions) || GrpcSymbols.Is(type, _httpFactoryOptions);

    private bool IsFactoryOptionsSetup(ITypeSymbol type) =>
        type
            is INamedTypeSymbol
            {
                Name: "IConfigureOptions" or "IConfigureNamedOptions" or "IPostConfigureOptions",
                TypeArguments: { Length: 1 } arguments
            }
        && IsFactoryOptions(arguments[0]);

    // A service that only consumes the client does not compete with its registration.
    private bool TryAddConflicts(
        RegistrationMap map,
        IInvocationOperation invocation,
        CancellationToken cancellationToken
    )
    {
        var types = invocation.TargetMethod.TypeArguments.Concat(
            invocation.Arguments.SelectMany(argument =>
                FindDescribedTypes(argument.Value, cancellationToken)
            )
        );
        foreach (var type in types)
        {
            if (IsFactoryOptionsSetup(type))
                return false;

            map.Conflicts.Add(type);
        }

        return true;
    }

    private IEnumerable<ITypeSymbol> FindDescribedTypes(
        IOperation operation,
        CancellationToken cancellationToken
    )
    {
        var value = _locals.Resolve(operation, cancellationToken);

        return value switch
        {
            ITypeOfOperation type => [type.TypeOperand],
            IInvocationOperation call
                when GrpcSymbols.Is(call.TargetMethod.ContainingType, _serviceDescriptor) =>
                call.TargetMethod.TypeArguments.Concat(FindIn(call.Arguments.Select(a => a.Value))),
            IObjectCreationOperation creation
                when GrpcSymbols.Is(creation.Type, _serviceDescriptor) => FindIn(
                creation.Arguments.Select(a => a.Value)
            ),
            IArrayCreationOperation { Initializer: { } items } => FindIn(items.ElementValues),
            ICollectionExpressionOperation items => FindIn(items.Elements),
            IConditionalOperation { WhenFalse: { } whenFalse } choice => FindIn([
                choice.WhenTrue,
                whenFalse,
            ]),
            _ => [],
        };

        IEnumerable<ITypeSymbol> FindIn(IEnumerable<IOperation> values) =>
            values.SelectMany(item => FindDescribedTypes(item, cancellationToken));
    }

    private bool ChangesServiceCollection(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        return method.Name switch
        {
            "AddSingleton" or "AddScoped" or "AddTransient" => GrpcSymbols.Is(
                method.ContainingType,
                _serviceExtensions
            ),
            "TryAddSingleton"
            or "TryAddScoped"
            or "TryAddTransient"
            or "TryAdd"
            or "TryAddEnumerable"
            or "Replace"
            or "RemoveAll" => GrpcSymbols.Is(method.ContainingType, _descriptorExtensions),
            "Add" => method.Parameters.Length == 1
                && GrpcSymbols.Is(method.Parameters[0].Type, _serviceDescriptor)
                && LocalValueResolver.Unwrap(invocation.Instance)?.Type is INamedTypeSymbol receiver
                && (
                    GrpcSymbols.Is(receiver, _services)
                    || receiver.AllInterfaces.Any(type => GrpcSymbols.Is(type, _services))
                ),
            _ => false,
        };
    }

    // Build once per compilation. Only syntax and symbols are kept after the scan.
    private sealed class RegistrationMap
    {
        public List<(
            ITypeSymbol Client,
            string Name,
            InvocationExpressionSyntax Syntax
        )> Registrations { get; } = [];

        // An explicit descriptor competes with every registration of the same client.
        public HashSet<ITypeSymbol> Conflicts { get; } = [with(SymbolEqualityComparer.Default)];
        public bool HasGlobalConflict { get; set; }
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
}
