using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using Microsoft.CodeAnalysis;

namespace GrpcSafety.Analyzers.Protobuf;

internal sealed class ProtoContractResolver : IProtoContractResolver
{
    private readonly ConcurrentDictionary<AdditionalText, ProtoFile> _files = new();

    public ProtectionState ResolveIdempotency(
        ProtoMethodIdentity method,
        ImmutableArray<AdditionalText> additionalFiles,
        CancellationToken cancellationToken
    )
    {
        var service = FindService(
            method.Service,
            additionalFiles,
            cancellationToken,
            out var unresolved
        );
        if (unresolved)
            return ProtectionState.Unknown;

        ProtectionState? declaration =
            service is not null && service.Methods.TryGetValue(method.Method, out var state)
                ? state
                : null;
        return RpcIdempotencyClassifier.Classify(method.Method, declaration);
    }

    public ProtoService? FindService(
        string fullName,
        ImmutableArray<AdditionalText> additionalFiles,
        CancellationToken cancellationToken
    )
    {
        return FindService(fullName, additionalFiles, cancellationToken, out _);
    }

    private ProtoService? FindService(
        string fullName,
        ImmutableArray<AdditionalText> additionalFiles,
        CancellationToken cancellationToken,
        out bool unresolved
    )
    {
        unresolved = false;
        var separator = fullName.LastIndexOf('.');
        if (separator == 0)
            return null;

        var expectedPackage = separator < 0 ? string.Empty : fullName.Substring(0, separator);
        var expectedService = fullName.Substring(separator + 1);
        ProtoService? found = null;
        foreach (
            var text in additionalFiles.Where(file =>
                file.Path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = _files.GetOrAdd(text, source => ReadFile(source, cancellationToken));
            if (file.Package is not null && file.Package != expectedPackage)
                continue;
            if (!file.IsComplete)
            {
                unresolved = true;
                return null;
            }

            foreach (var service in file.Services)
            {
                if (service.Name != expectedService)
                    continue;
                if (found is not null || !service.IsKnown)
                {
                    unresolved = true;
                    return null;
                }

                found = service;
            }
        }

        return found;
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
