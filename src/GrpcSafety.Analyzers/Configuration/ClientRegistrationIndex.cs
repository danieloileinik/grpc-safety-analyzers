using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class ClientRegistrationIndex
{
    private readonly GrpcSymbols _symbols;
    private readonly ClientRegistrationReader _reader;
    private readonly ClientRegistrationScanner _scanner;
    private readonly ConcurrentDictionary<
        InvocationExpressionSyntax,
        ClientConfiguration
    > _clients = new();
    private readonly object _mapGate = new();
    private ClientRegistrationMap? _map;

    public ClientRegistrationIndex(GrpcSymbols symbols)
    {
        _symbols = symbols;
        _reader = new ClientRegistrationReader(symbols);
        _scanner = new ClientRegistrationScanner(symbols, _reader);
    }

    public bool IsRegistration(IMethodSymbol method) => _reader.IsRegistration(method);

    public bool IsChannelCallback(IMethodSymbol method) => _reader.IsChannelCallback(method);

    public ClientConfiguration Resolve(
        INamedTypeSymbol client,
        CancellationToken cancellationToken
    ) => Resolve(client, null, cancellationToken);

    public ClientConfiguration ResolveNamed(
        INamedTypeSymbol client,
        IOperation name,
        CancellationToken cancellationToken
    )
    {
        return
            _symbols.Locals.Resolve(name, cancellationToken).ConstantValue
                is { HasValue: true, Value: string value }
            ? Resolve(client, value, cancellationToken)
            : ClientConfiguration.Opaque("the client name is not a constant");
    }

    public ClientConfiguration ResolveRegistration(
        IInvocationOperation registration,
        INamedTypeSymbol client,
        CancellationToken cancellationToken
    )
    {
        return _reader.ReadName(registration, client, cancellationToken) is { } name
            ? Resolve(client, name, cancellationToken)
            : ClientConfiguration.Opaque("the client name is not a constant");
    }

    // An injected client uses its only registration, whatever name that registration has.
    private ClientConfiguration Resolve(
        INamedTypeSymbol client,
        string? name,
        CancellationToken cancellationToken
    )
    {
        if (!_reader.IsAvailable)
            return NotFound();

        // An interface without a client registration can be any service of the application.
        var map = GetMap(cancellationToken);
        if (
            client.TypeKind is TypeKind.Interface
            && !map.Registrations.Any(item =>
                SymbolEqualityComparer.Default.Equals(item.Client, client)
            )
        )
            return NotFound();
        if (map.GlobalConflict is { } conflict)
            return ClientConfiguration.Opaque($"'{conflict}' can change every client");
        if (map.Conflicts.Contains(client))
            return ClientConfiguration.Opaque($"another registration competes for '{client.Name}'");

        var matches = map
            .Registrations.Where(item =>
                SymbolEqualityComparer.Default.Equals(item.Client, client)
                && (name is null || item.Name == name)
            )
            .Take(2)
            .ToArray();

        return matches.Length switch
        {
            0 => NotFound(),
            1 => _clients.GetOrAdd(
                matches[0].Syntax,
                syntax => _reader.Read(syntax, cancellationToken)
            ),
            _ => ClientConfiguration.Opaque($"'{client.Name}' is registered more than once"),
        };

        ClientConfiguration NotFound() =>
            ClientConfiguration.Unresolved(
                $"no matching registration of '{client.Name}' was found in this project"
            );
    }

    private ClientRegistrationMap GetMap(CancellationToken cancellationToken)
    {
        lock (_mapGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _map ??= _scanner.Scan(cancellationToken);
        }
    }
}
