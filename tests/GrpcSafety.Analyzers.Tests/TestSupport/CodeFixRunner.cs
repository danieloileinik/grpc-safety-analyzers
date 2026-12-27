using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GrpcSafety.Analyzers.CodeFixes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace GrpcSafety.Analyzers.Tests.TestSupport;

internal static class CodeFixRunner
{
    public static async Task<Document?> ApplyFixAsync(
        Document document,
        Diagnostic diagnostic,
        string? title = null
    )
    {
        var fixes = new List<CodeAction>();
        await new GrpcSafetyCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                diagnostic,
                (action, _) =>
                {
                    if (title is null || action.Title == title)
                        fixes.Add(action);
                },
                CancellationToken.None
            )
        );
        if (fixes.Count == 0)
            return null;

        var operations = await Assert.Single(fixes).GetOperationsAsync(CancellationToken.None);

        return Assert
            .Single(operations.OfType<ApplyChangesOperation>())
            .ChangedSolution.GetDocument(document.Id);
    }

    public static async Task<Document> CreateDocumentAsync(
        AdhocWorkspace workspace,
        string source,
        string configuration = "",
        string? proto = null,
        OutputKind kind = OutputKind.DynamicallyLinkedLibrary
    )
    {
        var test = new GrpcAnalyzerTest();
        test.AddCodeFirstReferences();
        var references = await test.ReferenceAssemblies.ResolveAsync(
            LanguageNames.CSharp,
            CancellationToken.None
        );
        var project = workspace
            .AddProject("Demo", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(kind))
            .WithMetadataReferences(references.AddRange(test.TestState.AdditionalReferences))
            .AddAnalyzerConfigDocument(
                "/.editorconfig",
                SourceText.From($"root = true\n\n[*.cs]\n{configuration}\n"),
                filePath: "/.editorconfig"
            )
            .Project;
        if (proto is not null)
            project = project
                .AddAdditionalDocument("greeter.proto", proto, filePath: "/greeter.proto")
                .Project;

        return project.AddDocument("Demo.cs", source, filePath: "/Demo.cs");
    }

    public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Document document)
    {
        var compilation = await document.Project.GetCompilationAsync();
        Assert.NotNull(compilation);
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            diagnostic => diagnostic.Severity is DiagnosticSeverity.Error
        );
        return await compilation
            .WithAnalyzers([new GrpcSafetyAnalyzer()], document.Project.AnalyzerOptions)
            .GetAnalyzerDiagnosticsAsync();
    }
}
