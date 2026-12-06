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
            var contracts = new ProtoContractResolver();
            var pipeline = new CallAnalysisPipeline(
                symbols,
                start.Options.AdditionalFiles,
                registrations,
                contracts
            );
            var retryConfigurations = new RetryConfigurationAnalyzer(
                symbols,
                start.Options.AdditionalFiles,
                registrations,
                contracts
            );
            start.RegisterOperationAction(retryConfigurations.Analyze, OperationKind.Invocation);
            start.RegisterOperationAction(
                operation =>
                {
                    if (
                        !recognizer.TryRecognize(
                            (IInvocationOperation)operation.Operation,
                            out var call
                        )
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
                            && classification.ParentContextPosition is { } position
                        )
                            properties = properties.Add(
                                DiagnosticProperties.ParentContextPosition,
                                position.ToString(CultureInfo.InvariantCulture)
                            );

                        operation.ReportDiagnostic(
                            Diagnostic.Create(
                                diagnostic,
                                classification.DiagnosticLocation ?? location,
                                properties
                            )
                        );
                    }

                    if (classification.DefaultPolicyMethod is { } method)
                        operation.ReportDiagnostic(
                            Diagnostic.Create(
                                DiagnosticDescriptors.UndeclaredIdempotencyAtCall,
                                location,
                                $"{method.Service}/{method.Method}"
                            )
                        );
                },
                OperationKind.Invocation
            );
        });
    }
}
