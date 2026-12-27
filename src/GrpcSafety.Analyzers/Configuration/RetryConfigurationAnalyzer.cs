using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Protobuf;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class RetryConfigurationAnalyzer(
    GrpcSymbols symbols,
    ClientRegistrationIndex registrations,
    IProtoContractResolver contracts
)
{
    private readonly INamedTypeSymbol? _clientExtensions =
        symbols.Compilation.GetTypeByMetadataName(
            "Microsoft.Extensions.DependencyInjection.GrpcClientServiceExtensions"
        );
    private readonly ConcurrentDictionary<Location, byte> _reported = new();

    public void Analyze(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        ChannelRetryConfiguration? configuration = null;
        if (
            invocation.TargetMethod.Name is "ForAddress"
            && GrpcSymbols.Is(invocation.TargetMethod.ContainingType, symbols.Channel)
        )
        {
            var options = invocation.Arguments.FirstOrDefault(argument =>
                GrpcSymbols.Is(argument.Parameter?.Type, symbols.ChannelOptions)
            );
            if (options is null)
                return;
            var reader = new ChannelConfigurationReader(symbols);
            if (reader.ReadOptions(options.Value, context.CancellationToken))
                configuration = reader.Configuration;
        }
        else if (
            invocation.TargetMethod.Name is "AddGrpcClient"
            && GrpcSymbols.Is(invocation.TargetMethod.ContainingType, _clientExtensions)
            && invocation.TargetMethod.TypeArguments.Length == 1
            && invocation.TargetMethod.TypeArguments[0] is INamedTypeSymbol client
        )
        {
            configuration = registrations
                .ResolveRegistration(invocation, client, context.CancellationToken)
                .Retry;
        }

        if (configuration is null || configuration.MaxRetryAttempts is <= 1)
            return;
        foreach (var method in configuration.Methods)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            ReportUnmatchedSelectors(method, context);
            if (
                configuration.UsesDefaultLimit
                && method.Attempts is { } requested
                && requested.Count > configuration.MaxRetryAttempts
                && _reported.TryAdd(requested.Location, 0)
            )
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.CappedRetryAttempts,
                        requested.Location,
                        requested.Count,
                        configuration.MaxRetryAttempts
                    )
                );

            if (
                method.EffectiveAttempts(configuration.MaxRetryAttempts) is not int attempts
                || attempts <= 1
            )
                continue;

            var options = GrpcSafetyOptions.Read(
                context.Options.AnalyzerConfigOptionsProvider,
                method.Location.SourceTree ?? invocation.Syntax.SyntaxTree
            );
            var issue = FindIssue(
                method,
                configuration,
                attempts,
                options,
                context.CancellationToken
            );
            if (issue is { } warning && _reported.TryAdd(method.Location, 0))
                context.ReportDiagnostic(warning.CreateDiagnostic());
        }
    }

    private void ReportUnmatchedSelectors(
        MethodRetryConfiguration policy,
        OperationAnalysisContext context
    )
    {
        foreach (var name in policy.Names)
        {
            if (name.Service is not { } service)
                continue;

            var (suggestion, isUnmatched) = contracts.CheckSelector(
                service,
                name.Method,
                context.CancellationToken
            );
            if (isUnmatched && _reported.TryAdd(name.Location, 0))
                context.ReportDiagnostic(
                    Diagnostic.Create(
                        DiagnosticDescriptors.UnmatchedRetrySelector,
                        name.Location,
                        name.Method is null ? service : $"{service}/{name.Method}",
                        suggestion is null ? string.Empty : $"; use '{suggestion}'"
                    )
                );
        }
    }

    private RetryIssue? FindIssue(
        MethodRetryConfiguration policy,
        ChannelRetryConfiguration channel,
        int attempts,
        GrpcSafetyOptions options,
        CancellationToken cancellationToken
    )
    {
        foreach (var name in policy.Names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (name.Service is null)
                continue; // Default policies are checked at the call site.
            if (contracts.CheckSelector(name.Service, name.Method, cancellationToken).IsUnmatched)
                continue; // A policy that never applies cannot repeat an RPC.
            if (name.Method is { } rpc)
            {
                var identity = new ProtoMethodIdentity(name.Service, rpc);
                var (_, reason) = contracts.ResolveIdempotency(
                    identity,
                    options,
                    cancellationToken
                );
                if (reason is not null)
                    return new RetryIssue(identity, reason, policy, attempts);
                continue;
            }

            var service = contracts.FindService(name.Service, cancellationToken);
            if (service is null)
                return new RetryIssue(
                    new ProtoMethodIdentity(name.Service, "*"),
                    "the service contract is unavailable or ambiguous",
                    policy,
                    attempts
                );

            // Pick a stable example for a service-wide diagnostic, excluding exact overrides.
            foreach (
                var candidate in service.Methods.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            )
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (_, reason) = RpcIdempotencyClassifier.Classify(
                    candidate.Key,
                    candidate.Value.Idempotency,
                    options
                );
                if (reason is null)
                    continue;
                var overridden = channel.Methods.Any(other =>
                    other.Names.Any(pattern =>
                        pattern.Service == name.Service && pattern.Method == candidate.Key
                    )
                );
                if (!overridden)
                    return new RetryIssue(
                        new ProtoMethodIdentity(name.Service, candidate.Key),
                        reason,
                        policy,
                        attempts
                    );
            }
        }

        return null;
    }
}
