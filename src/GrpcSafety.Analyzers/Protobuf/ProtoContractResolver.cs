using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Configuration;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Protobuf;

internal sealed class ProtoContractResolver(ImmutableArray<AdditionalText> additionalFiles)
    : IProtoContractResolver
{
    private readonly object _gate = new();
    private volatile ServiceIndex? _index;

    public (ProtectionState State, string? Reason) ResolveIdempotency(
        ProtoMethodIdentity method,
        GrpcSafetyOptions options,
        CancellationToken cancellationToken
    )
    {
        var service = GetIndex(cancellationToken).Find(method.Service, out var unresolved);
        if (unresolved)
            return (ProtectionState.Unknown, "the matching contract is ambiguous or unreadable");

        var declaration =
            service is not null && service.Methods.TryGetValue(method.Method, out var rpc)
                ? rpc.Idempotency
                : null;
        return RpcIdempotencyClassifier.Classify(method.Method, declaration, options);
    }

    public (string? Suggestion, bool IsUnmatched) CheckSelector(
        string service,
        string? method,
        CancellationToken cancellationToken
    )
    {
        var index = GetIndex(cancellationToken);
        var contract = index.Find(service, out var unresolved);
        if (unresolved)
            return default;

        if (contract is null)
        {
            // An unknown service may live in another contract, so only recognizable mistakes count.
            var actual = index.SuggestService(service);
            return actual is null
                ? default
                : (method is null ? actual : $"{actual}/{method}", true);
        }

        if (method is null || contract.Methods.ContainsKey(method))
            return default;

        var similar = contract.Methods.Keys.FirstOrDefault(name =>
            name.Equals(method, StringComparison.OrdinalIgnoreCase) || name + "Async" == method
        );
        return (similar is null ? null : $"{service}/{similar}", true);
    }

    public ProtoService? FindService(string fullName, CancellationToken cancellationToken) =>
        GetIndex(cancellationToken).Find(fullName, out _);

    public (string FullName, ProtoService Service)? FindClientService(
        string csharpNamespace,
        string serviceName,
        CancellationToken cancellationToken
    ) => GetIndex(cancellationToken).FindClient(csharpNamespace, serviceName);

    private ServiceIndex GetIndex(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_index is { } existing)
            return existing;

        // Publish only a complete index. A cancelled scan can be retried by another action.
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _index ??= new ServiceIndex(additionalFiles, cancellationToken);
        }
    }

    private sealed class ServiceIndex
    {
        private readonly Dictionary<string, ProtoService?> _services = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Namespace, string Service), string?> _clients = new();
        private readonly HashSet<string> _incompletePackages = [with(StringComparer.Ordinal)];
        private readonly bool _hasUnknownPackage;

        public ServiceIndex(
            ImmutableArray<AdditionalText> files,
            CancellationToken cancellationToken
        )
        {
            foreach (var text in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!text.Path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase))
                    continue;

                var file = ReadFile(text, cancellationToken);
                if (file.Package is null)
                {
                    _hasUnknownPackage = true;
                    continue;
                }

                if (!file.IsComplete)
                {
                    _incompletePackages.Add(file.Package);
                    continue;
                }

                var prefix = file.Package.Length == 0 ? string.Empty : file.Package + ".";
                var ns = file.CSharpNamespace ?? DefaultNamespace(file.Package);
                foreach (var service in file.Services)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullName = prefix + service.Name;
                    var key = (ns, service.Name);
                    // Null marks a conflict. Copies of the same contract are not ambiguous.
                    _services[fullName] =
                        !_services.TryGetValue(fullName, out var known)
                        || known?.HasSameContract(service) is true
                            ? service
                            : null;
                    _clients[key] =
                        !_clients.TryGetValue(key, out var client) || client == fullName
                            ? fullName
                            : null;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public ProtoService? Find(string fullName, out bool unresolved)
        {
            var separator = fullName.LastIndexOf('.');
            var package = separator < 0 ? string.Empty : fullName.Substring(0, separator);
            var exists = _services.TryGetValue(fullName, out var service);
            // An unidentified file matters only when no readable contract declares the service.
            unresolved =
                _incompletePackages.Contains(package)
                || (exists ? service is null : _hasUnknownPackage);
            return unresolved ? null : service;
        }

        public (string FullName, ProtoService Service)? FindClient(
            string csharpNamespace,
            string serviceName
        )
        {
            if (
                _clients.TryGetValue((csharpNamespace, serviceName), out var fullName)
                && fullName is not null
                && Find(fullName, out _) is { } service
            )
                return (fullName, service);

            return null;
        }

        // Common mistakes are the C# namespace, a missing package and different letter case.
        public string? SuggestService(string name)
        {
            var matches = _clients
                .Where(client =>
                    client.Value is { } fullName
                    && (
                        $"{client.Key.Namespace}.{client.Key.Service}" == name
                        || client.Key.Service == name
                        || fullName.Equals(name, StringComparison.OrdinalIgnoreCase)
                    )
                )
                .Select(client => client.Value)
                .Distinct()
                .Take(2)
                .ToArray();

            return matches.Length == 1 ? matches[0] : null;
        }

        private static string DefaultNamespace(string package)
        {
            // protoc preserves internal capitals and starts a new word after a digit or underscore.
            var result = new StringBuilder(package.Length);
            var capitalize = true;
            foreach (var c in package)
            {
                if (c != '_')
                    result.Append(capitalize ? char.ToUpperInvariant(c) : c);
                capitalize = c is '.' or '_' or >= '0' and <= '9';
            }

            return result.ToString();
        }

        private static ProtoFile ReadFile(AdditionalText text, CancellationToken cancellationToken)
        {
            try
            {
                var source = text.GetText(cancellationToken);
                return source is null
                    ? ProtoFile.Unknown
                    : ProtoParser.Parse(source.ToString(), cancellationToken);
            }
            catch (IOException)
            {
                return ProtoFile.Unknown;
            }
            catch (UnauthorizedAccessException)
            {
                return ProtoFile.Unknown;
            }
        }
    }
}
