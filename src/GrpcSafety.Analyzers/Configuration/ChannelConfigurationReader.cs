using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers.Configuration;

internal sealed class ChannelConfigurationReader(GrpcSymbols symbols)
{
    private readonly TimeExpressionResolver _time = new(symbols);
    private readonly LiteralConfigurationReader _literals = new(symbols);
    private readonly TransportHandlerRecognizer _transports = new(symbols);
    private int? _maxRetryAttempts = 5;
    private bool _usesDefaultLimit = true;
    private bool _mayThrowOperationCanceled;
    private bool _hasObstacle;
    private ImmutableArray<MethodRetryConfiguration> _methods = [];
    private readonly ImmutableArray<(
        DiagnosticDescriptor Rule,
        Location Location,
        string Reason
    )>.Builder _problems = ImmutableArray.CreateBuilder<(DiagnosticDescriptor, Location, string)>();

    public ChannelConfiguration Configuration =>
        new(_methods, _maxRetryAttempts, _usesDefaultLimit, _mayThrowOperationCanceled);

    // Mistakes that are certain even when other options cannot be read.
    public ImmutableArray<(DiagnosticDescriptor Rule, Location Location, string Reason)> Problems =>
        _problems.ToImmutable();

    // Explains the first failed read.
    public string Obstacle { get; private set; } = "the channel options are not a literal";

    public bool ReadOptions(IOperation operation, CancellationToken cancellationToken)
    {
        if (IsNull(operation))
            return true;
        var options = _literals.Read(
            operation,
            "Grpc.Net.Client.GrpcChannelOptions",
            cancellationToken
        );
        if (options is null || !options.Collections.IsEmpty)
            return false;

        foreach (var property in options.Properties)
            Apply(property.Key, property.Value, cancellationToken);

        return !_hasObstacle;
    }

    public bool ReadCallback(IInvocationOperation invocation, CancellationToken cancellationToken)
    {
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter?.Type.TypeKind is not TypeKind.Delegate)
                continue;
            var operation = LocalValueResolver.Unwrap(argument.Value)!;
            if (operation is IDelegateCreationOperation delegateCreation)
                operation = delegateCreation.Target;
            if (operation is not IAnonymousFunctionOperation lambda)
                return false;
            foreach (
                var statement in lambda.Body.Operations.Where(statement =>
                    statement is not IReturnOperation { ReturnedValue: null }
                )
            )
                if (
                    statement
                        is not IExpressionStatementOperation
                        {
                            Operation: ISimpleAssignmentOperation
                            {
                                Target: IPropertyReferenceOperation property
                            } assignment
                        }
                    || !GrpcSymbols.Is(property.Property.ContainingType, symbols.ChannelOptions)
                    || property.Instance is not IParameterReferenceOperation parameter
                    || !lambda.Symbol.Parameters.Contains(
                        parameter.Parameter,
                        SymbolEqualityComparer.Default
                    )
                )
                    return false;
                else
                    Apply(property.Property.Name, assignment.Value, cancellationToken);
        }

        return !_hasObstacle;
    }

    private void Apply(string property, IOperation value, CancellationToken cancellationToken)
    {
        if (TryApply(property, value, cancellationToken) || _hasObstacle)
            return;

        _hasObstacle = true;
        Obstacle = $"the channel option '{property}' may limit calls or has a runtime value";
    }

    private bool TryApply(string property, IOperation value, CancellationToken cancellationToken)
    {
        if (property == "MaxRetryAttempts")
        {
            _usesDefaultLimit = false;
            if (IsNull(value))
            {
                _maxRetryAttempts = null;
                return true;
            }

            if (Constant(value) is not int attempts || attempts < 1)
                return false;
            _maxRetryAttempts = attempts;
            return true;
        }

        if (property == "ThrowOperationCanceledOnCancellation")
        {
            _mayThrowOperationCanceled = Constant(value) is not false;
            return true;
        }

        if (property == "HttpHandler")
            return _transports.IsTransport(value, cancellationToken);
        if (property != "ServiceConfig")
            return IsNeutral(property);
        if (IsNull(value))
        {
            _methods = [];
            return true;
        }

        var methods = ReadServiceConfig(value, cancellationToken);
        if (methods is null)
            return false;
        _methods = methods.Value;
        return true;
    }

    // These options affect neither deadlines nor the number of attempts, whatever their value.
    private static bool IsNeutral(string property) =>
        property
            is "Credentials"
                or "UnsafeUseInsecureChannelCallCredentials"
                or "MaxReceiveMessageSize"
                or "MaxSendMessageSize"
                or "MaxRetryBufferSize"
                or "MaxRetryBufferPerCallSize"
                or "CompressionProviders"
                or "LoggerFactory"
                or "ServiceProvider"
                or "DisposeHttpClient"
                or "DisableResolverServiceConfig"
                or "InitialReconnectBackoff"
                or "MaxReconnectBackoff"
                or "HttpVersion"
                or "HttpVersionPolicy";

    private ImmutableArray<MethodRetryConfiguration>? ReadServiceConfig(
        IOperation operation,
        CancellationToken cancellationToken
    )
    {
        var service = _literals.Read(
            operation,
            "Grpc.Net.Client.Configuration.ServiceConfig",
            cancellationToken
        );
        if (
            service is null
            || service.Properties.Keys.Any(key => key != "RetryThrottling")
            || service.Collections.Keys.Any(key =>
                key is not ("MethodConfigs" or "LoadBalancingConfigs")
            )
        )
            return null;
        var methods = ImmutableArray.CreateBuilder<MethodRetryConfiguration>();
        var selectors = new HashSet<(string?, string?)>();
        var hasDuplicates = false;
        foreach (
            var method in Collection(service, "MethodConfigs")
                .Select(item =>
                    _literals.Read(
                        item,
                        "Grpc.Net.Client.Configuration.MethodConfig",
                        cancellationToken
                    )
                )
        )
        {
            if (
                method is null
                || method.Properties.Keys.Any(key => key is not ("RetryPolicy" or "HedgingPolicy"))
                || method.Collections.Keys.Any(key => key != "Names")
            )
                return null;
            var names = ImmutableArray.CreateBuilder<MethodNamePattern>();
            foreach (
                var pattern in Collection(method, "Names")
                    .Select(name => ReadName(name, cancellationToken))
            )
            {
                if (pattern is not { } name)
                    return null;
                if (!selectors.Add((name.Service, name.Method)))
                {
                    hasDuplicates = true;
                    Report(name.Location, $"the selector '{name}' is repeated");
                }

                names.Add(name);
            }

            var retry = Property(method, "RetryPolicy");
            var hedging = Property(method, "HedgingPolicy");
            var hasRetry = retry is not null && !IsNull(retry);
            var hasHedging = hedging is not null && !IsNull(hedging);
            if (names.Count == 0 && (hasRetry || hasHedging))
                _problems.Add(
                    (
                        DiagnosticDescriptors.NamelessMethodConfig,
                        method.Creation.Syntax.GetLocation(),
                        string.Empty
                    )
                );
            else if (hasRetry && hasHedging)
                Report(
                    method.Creation.Syntax.GetLocation(),
                    "it combines a retry policy with a hedging policy"
                );
            else if (hasRetry || hasHedging)
                ValidatePolicy((retry ?? hedging)!, hasHedging, cancellationToken);

            var attempts =
                hasRetry && hasHedging ? null
                : hasRetry ? ReadAttempts(retry!, false, cancellationToken)
                : hasHedging ? ReadAttempts(hedging!, true, cancellationToken)
                : null;
            methods.Add(
                new MethodRetryConfiguration(
                    method.Creation.Syntax.GetLocation(),
                    names.ToImmutable(),
                    attempts,
                    hasHedging
                )
            );
        }

        return hasDuplicates ? null : methods.ToImmutable();
    }

    private void Report(Location location, string reason) =>
        _problems.Add((DiagnosticDescriptors.InvalidRetryPolicy, location, reason));

    // Mirrors the checks that gRPC runs before the first matching call.
    private void ValidatePolicy(
        IOperation operation,
        bool hedging,
        CancellationToken cancellationToken
    )
    {
        var policy = ReadPolicy(operation, hedging, cancellationToken);
        if (policy is null)
            return;

        var problem = FindInvalid(
            "MaxAttempts",
            value => Constant(value) is int and < 2,
            "greater than 1"
        );
        if (hedging)
        {
            if (
                problem is null
                && Property(policy, "HedgingDelay") is { } delay
                && _time.DurationTicks(delay, cancellationToken) < 0
            )
                problem = (delay, "'HedgingDelay' must not be negative");
        }
        else
        {
            problem ??=
                FindInvalid("InitialBackoff", IsNotPositiveDuration, "greater than zero")
                ?? FindInvalid("MaxBackoff", IsNotPositiveDuration, "greater than zero")
                ?? FindInvalid(
                    "BackoffMultiplier",
                    value => _time.Number(value, cancellationToken) <= 0,
                    "greater than zero"
                );
            if (problem is null && Collection(policy, "RetryableStatusCodes").IsEmpty)
                problem = (policy.Creation, "'RetryableStatusCodes' must not be empty");
        }

        if (problem is { } found)
            Report(found.Source.Syntax.GetLocation(), found.Reason);

        bool IsNotPositiveDuration(IOperation value) =>
            _time.DurationTicks(value, cancellationToken) <= 0;

        (IOperation Source, string Reason)? FindInvalid(
            string property,
            Func<IOperation, bool> isInvalid,
            string requirement
        )
        {
            var value = Property(policy, property);
            return value is null || IsNull(value) || isInvalid(value)
                ? (value ?? policy.Creation, $"'{property}' must be {requirement}")
                : null;
        }
    }

    private LiteralConfiguration? ReadPolicy(
        IOperation operation,
        bool hedging,
        CancellationToken cancellationToken
    ) =>
        _literals.Read(
            operation,
            "Grpc.Net.Client.Configuration." + (hedging ? "HedgingPolicy" : "RetryPolicy"),
            cancellationToken
        );

    private MethodNamePattern? ReadName(IOperation operation, CancellationToken cancellationToken)
    {
        operation = LocalValueResolver.Unwrap(operation)!;
        if (
            operation is IFieldReferenceOperation { Field.Name: "Default" } field
            && field.Field.ContainingType.ToDisplayString()
                == "Grpc.Net.Client.Configuration.MethodName"
        )
            return new MethodNamePattern(null, null, operation.Syntax.GetLocation());
        var name = _literals.Read(
            operation,
            "Grpc.Net.Client.Configuration.MethodName",
            cancellationToken
        );
        if (
            name is null
            || !name.Collections.IsEmpty
            || name.Properties.Keys.Any(key => key is not ("Service" or "Method"))
        )
            return null;
        string? service = null;
        string? method = null;
        if (
            (
                Property(name, "Service") is { } serviceValue
                && !ReadString(serviceValue, out service)
            )
            || (Property(name, "Method") is { } methodValue && !ReadString(methodValue, out method))
        )
            return null;
        if (service is "" || method is "" || (method is not null && service is null))
            return null;
        return new MethodNamePattern(service, method, operation.Syntax.GetLocation());
    }

    private (int Count, Location Location)? ReadAttempts(
        IOperation operation,
        bool hedging,
        CancellationToken cancellationToken
    )
    {
        var policy = ReadPolicy(operation, hedging, cancellationToken);
        if (
            policy is null
            || Property(policy, "MaxAttempts") is not { } limit
            || Constant(limit) is not int attempts
            || attempts < 2
        )
            return null;
        if (hedging)
        {
            if (
                policy.Properties.Keys.Any(key => key is not ("MaxAttempts" or "HedgingDelay"))
                || policy.Collections.Keys.Any(key => key != "NonFatalStatusCodes")
                || (
                    Property(policy, "HedgingDelay") is { } delay
                    && !IsNull(delay)
                    && _time.DurationTicks(delay, cancellationToken) is not >= 0
                )
                || !ValidStatusCodes(Collection(policy, "NonFatalStatusCodes"))
            )
                return null;
        }
        else if (
            policy.Properties.Keys.Any(key =>
                key
                    is not (
                        "MaxAttempts"
                        or "InitialBackoff"
                        or "MaxBackoff"
                        or "BackoffMultiplier"
                    )
            )
            || policy.Collections.Keys.Any(key => key != "RetryableStatusCodes")
            || _time.DurationTicks(Property(policy, "InitialBackoff"), cancellationToken) is not > 0
            || _time.DurationTicks(Property(policy, "MaxBackoff"), cancellationToken) is not > 0
            || _time.Number(Property(policy, "BackoffMultiplier"), cancellationToken) is not > 0
            || Collection(policy, "RetryableStatusCodes").IsEmpty
            || !ValidStatusCodes(Collection(policy, "RetryableStatusCodes"))
        )
        {
            return null;
        }

        return (attempts, limit.Syntax.GetLocation());
    }

    private static bool ValidStatusCodes(ImmutableArray<IOperation> codes)
    {
        return codes.All(code => Constant(code) is int and >= 0 and <= 16);
    }

    private static bool ReadString(IOperation operation, out string? value)
    {
        operation = LocalValueResolver.Unwrap(operation)!;
        value = operation.ConstantValue.HasValue ? operation.ConstantValue.Value as string : null;
        return operation.ConstantValue is { HasValue: true, Value: null or string };
    }

    private static bool IsNull(IOperation operation)
    {
        return LocalValueResolver.Unwrap(operation)!.ConstantValue
            is { HasValue: true, Value: null };
    }

    private static object? Constant(IOperation? operation)
    {
        return LocalValueResolver.Unwrap(operation)?.ConstantValue is { HasValue: true } constant
            ? constant.Value
            : null;
    }

    private static IOperation? Property(LiteralConfiguration configuration, string name)
    {
        return configuration.Properties.TryGetValue(name, out var value) ? value : null;
    }

    private static ImmutableArray<IOperation> Collection(
        LiteralConfiguration configuration,
        string name
    )
    {
        return configuration.Collections.TryGetValue(name, out var values) ? values : [];
    }
}
