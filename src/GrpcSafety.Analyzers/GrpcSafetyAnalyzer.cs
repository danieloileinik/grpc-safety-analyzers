using System;
using System.Collections.Immutable;
using System.Globalization;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Protobuf;
using GrpcSafety.Analyzers.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace GrpcSafety.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GrpcSafetyAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        DiagnosticDescriptors.All;

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var symbols = new GrpcSymbols(start.Compilation);
            if (!symbols.IsAvailable)
                return;

            var recognizer = new GrpcCallRecognizer(symbols);
            var registrations = new ClientRegistrationIndex(symbols);
            var contracts = new ProtoContractResolver(start.Options.AdditionalFiles);
            var pipeline = new CallAnalysisPipeline(symbols, contracts, registrations);
            var blockingCalls = new BlockingCallDetector(symbols);
            var retryConfigurations = new RetryConfigurationAnalyzer(
                symbols,
                registrations,
                contracts
            );
            start.RegisterOperationAction(retryConfigurations.Analyze, OperationKind.Invocation);
            var cancellationHandlers = new CancellationHandlerAnalyzer(
                symbols,
                recognizer,
                new ClientConfigurationResolver(symbols, registrations)
            );
            start.RegisterOperationAction(cancellationHandlers.Analyze, OperationKind.Try);
            var streams = new StreamingCallAnalyzer(symbols, recognizer);
            start.RegisterOperationAction(streams.Analyze, OperationKind.Invocation);
            var unforwarded = new UnforwardedCancellationAnalyzer(symbols, recognizer);
            start.RegisterOperationAction(unforwarded.Analyze, OperationKind.Invocation);
            start.RegisterOperationAction(
                operation => AnalyzeDiscardedOptions(operation, symbols),
                OperationKind.ExpressionStatement
            );
            start.RegisterOperationAction(
                operation =>
                {
                    if (
                        !recognizer.TryRecognize(
                            (IInvocationOperation)operation.Operation,
                            out var call
                        ) || recognizer.IsInExpressionTree(operation.Operation)
                    )
                        return;

                    var options = GrpcSafetyOptions.Read(
                        operation.Options.AnalyzerConfigOptionsProvider,
                        call.Invocation.Syntax.SyntaxTree
                    );
                    var classification = pipeline.Analyze(
                        call,
                        options,
                        operation.CancellationToken
                    );
                    var location = call.Invocation.Syntax.GetLocation();
                    if (classification.Diagnostic is { } diagnostic)
                    {
                        var properties = ImmutableDictionary<string, string?>.Empty;
                        if (
                            diagnostic.Id
                                is DiagnosticIds.MissingDeadlinePropagation
                                    or DiagnosticIds.MissingCancellationPropagation
                                    or DiagnosticIds.UnboundedChildDeadline
                            && classification.ParentContextPosition is { } position
                        )
                            properties = properties.Add(
                                DiagnosticProperties.ParentContextPosition,
                                position.ToString(CultureInfo.InvariantCulture)
                            );
                        else if (
                            diagnostic.Id
                            is DiagnosticIds.MissingDeadline
                                or DiagnosticIds.RetryWithoutDeadline
                        )
                            properties = properties.Add(
                                DiagnosticProperties.DeadlineSeconds,
                                options.DeadlineSeconds.ToString(CultureInfo.InvariantCulture)
                            );

                        operation.ReportDiagnostic(
                            Diagnostic.Create(
                                diagnostic,
                                classification.DiagnosticLocation ?? location,
                                properties,
                                diagnostic.Id is DiagnosticIds.UnresolvedClientSetup
                                    ? [classification.Obstacle]
                                    : null
                            )
                        );
                    }

                    if (classification.RetryIssue is { } issue)
                        operation.ReportDiagnostic(issue.CreateDiagnostic(location));

                    if (
                        blockingCalls.FindAlternative(call, operation.CancellationToken) is
                        { } alternative
                    )
                        operation.ReportDiagnostic(
                            Diagnostic.Create(
                                DiagnosticDescriptors.BlockingCall,
                                location,
                                ImmutableDictionary<string, string?>.Empty.Add(
                                    DiagnosticProperties.AwaitableMethod,
                                    alternative
                                ),
                                alternative
                            )
                        );
                },
                OperationKind.Invocation
            );
        });
    }

    private static void AnalyzeDiscardedOptions(
        OperationAnalysisContext context,
        GrpcSymbols symbols
    )
    {
        var expression = ((IExpressionStatementOperation)context.Operation).Operation;
        var result = expression;
        while (result is IConditionalAccessOperation conditional)
            result = conditional.WhenNotNull;

        if (
            result is IInvocationOperation { TargetMethod: { IsStatic: false } method }
            && method.Name.StartsWith("With", StringComparison.Ordinal)
            && GrpcSymbols.Is(method.ContainingType, symbols.CallOptions)
            && GrpcSymbols.Is(method.ReturnType, symbols.CallOptions)
        )
            context.ReportDiagnostic(
                Diagnostic.Create(
                    DiagnosticDescriptors.IgnoredCallOptions,
                    expression.Syntax.GetLocation(),
                    method.Name
                )
            );
    }
}
