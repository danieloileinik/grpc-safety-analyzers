using System.Collections.Generic;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

// Finds client registrations and the service calls that can compete with them.
internal sealed class ClientRegistrationScanner(
    GrpcSymbols symbols,
    ClientRegistrationReader reader
)
{
    private readonly INamedTypeSymbol? _builder = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.IHttpClientBuilder"
    );
    private readonly INamedTypeSymbol? _descriptorExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions"
        );
    private readonly INamedTypeSymbol? _factoryOptions = symbols.Compilation.GetTypeByMetadataName(
        "Grpc.Net.ClientFactory.GrpcClientFactoryOptions"
    );
    private readonly INamedTypeSymbol? _httpExtensions = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions"
    );
    private readonly INamedTypeSymbol? _httpFactoryOptions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.Http.HttpClientFactoryOptions"
        );
    private readonly INamedTypeSymbol? _optionsExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions"
        );
    private readonly INamedTypeSymbol? _serviceDescriptor =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.ServiceDescriptor"
        );
    private readonly INamedTypeSymbol? _serviceExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions"
        );
    private readonly INamedTypeSymbol? _services = symbols.Compilation.GetTypeByMetadataName(
        "Microsoft.Extensions.DependencyInjection.IServiceCollection"
    );
    private readonly LocalValueResolver _locals = symbols.Locals;

    public ClientRegistrationMap Scan(CancellationToken cancellationToken)
    {
        var map = new ClientRegistrationMap();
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

                if (reader.IsRegistration(call.TargetMethod))
                {
                    var client = call.TargetMethod.TypeArguments[0];
                    if (reader.ReadName(call, client, cancellationToken) is { } name)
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
                    map.GlobalConflict = call.TargetMethod.Name;
                    return map;
                }
            }
        }

        return map;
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
                or "AddCodeFirstGrpcClient"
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
        if (GrpcSymbols.Is(method.ContainingType, _httpExtensions))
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
                    .All(reference => reader.HasNeutralChain(reference, cancellationToken))
            );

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
        ClientRegistrationMap map,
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
}
