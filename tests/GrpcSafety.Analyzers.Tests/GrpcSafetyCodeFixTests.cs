using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GrpcSafety.Analyzers.CodeFixes;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class GrpcSafetyCodeFixTests
{
    [Theory]
    [InlineData("request", DiagnosticIds.MissingDeadlinePropagation, "deadline: context.Deadline")]
    [InlineData(
        "request, deadline: null",
        DiagnosticIds.MissingDeadlinePropagation,
        "deadline: context.Deadline"
    )]
    [InlineData(
        "request, options: new CallOptions(headers: new Metadata())",
        DiagnosticIds.MissingDeadlinePropagation,
        "new CallOptions(headers: new Metadata()).WithDeadline(context.Deadline)"
    )]
    [InlineData(
        "request, options: default",
        DiagnosticIds.MissingDeadlinePropagation,
        "default(CallOptions).WithDeadline(context.Deadline)"
    )]
    [InlineData(
        "request, options: new()",
        DiagnosticIds.MissingDeadlinePropagation,
        "new CallOptions().WithDeadline(context.Deadline)"
    )]
    [InlineData(
        "request, deadline: context.Deadline",
        DiagnosticIds.MissingCancellationPropagation,
        "deadline: context.Deadline, cancellationToken: context.CancellationToken"
    )]
    [InlineData(
        "request, options: new CallOptions(deadline: context.Deadline)",
        DiagnosticIds.MissingCancellationPropagation,
        "new CallOptions(deadline: context.Deadline).WithCancellationToken(context.CancellationToken)"
    )]
    [InlineData(
        "request, deadline: DateTime.Now.AddSeconds(5)",
        DiagnosticIds.InvalidDeadlineKind,
        "deadline: DateTime.UtcNow.AddSeconds(5)"
    )]
    public async Task QuickFixCompilesAndResolvesItsDiagnostic(
        string arguments,
        string id,
        string expected
    )
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            GrpcHandlerSource.Wrap(
                $$"""
                {{GrpcTestSource.DirectClient}}.SayHello({{arguments}});
                """
            )
        );
        var diagnostic = Assert.Single(
            await AnalyzeAsync(document),
            diagnostic => diagnostic.Id == id
        );
        var fixes = new List<CodeAction>();

        // Act
        await new GrpcSafetyCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                diagnostic,
                (action, _) => fixes.Add(action),
                CancellationToken.None
            )
        );

        // Assert
        var fix = Assert.Single(fixes);
        var operations = await fix.GetOperationsAsync(CancellationToken.None);
        var updated = Assert
            .Single(operations.OfType<ApplyChangesOperation>())
            .ChangedSolution.GetDocument(document.Id);
        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.DoesNotContain(await AnalyzeAsync(updated), result => result.Id == id);
    }

    [Fact]
    public async Task QuickFixLeavesTheTimeZoneOfAnAbsoluteDateToTheAuthor()
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            GrpcTestSource.Wrap(
                $$"""
                {{GrpcTestSource.DirectClient}}.SayHello(new HelloRequest(), deadline: new DateTime(2030, 1, 1));
                """
            )
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));
        var fixes = new List<CodeAction>();

        // Act
        await new GrpcSafetyCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                diagnostic,
                (action, _) => fixes.Add(action),
                CancellationToken.None
            )
        );

        // Assert
        Assert.Equal(DiagnosticIds.InvalidDeadlineKind, diagnostic.Id);
        Assert.Empty(fixes);
    }

    [Theory]
    [InlineData(
        "static void Send(HelloRequest r) => CLIENT.SayHello(r); Send(request);",
        DiagnosticIds.MissingDeadlinePropagation
    )]
    [InlineData(
        "Action<HelloRequest> send = static r => CLIENT.SayHello(r); send(request);",
        DiagnosticIds.MissingDeadlinePropagation
    )]
    [InlineData(
        "static void Send(HelloRequest r) { Action act = () => CLIENT.SayHello(r); act(); } Send(request);",
        DiagnosticIds.MissingDeadlinePropagation
    )]
    [InlineData(
        "Action<HelloRequest> send = static r => CLIENT.SayHello(r, deadline: DateTime.UtcNow.AddMinutes(1)); send(request);",
        DiagnosticIds.MissingCancellationPropagation
    )]
    [InlineData(
        "CLIENT.SayHello(request, deadline: DateTime.Now);",
        DiagnosticIds.InvalidDeadlineKind
    )]
    [InlineData(
        "CLIENT.SayHello(request, deadline: DateTime.Now.AddSeconds(-1));",
        DiagnosticIds.InvalidDeadlineKind
    )]
    public async Task UnsafeReplacementIsNotOffered(string body, string id)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            GrpcHandlerSource.Wrap(body.Replace("CLIENT", GrpcTestSource.DirectClient))
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));
        var fixes = new List<CodeAction>();

        // Act
        await new GrpcSafetyCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                diagnostic,
                (action, _) => fixes.Add(action),
                CancellationToken.None
            )
        );

        // Assert
        Assert.Equal(id, diagnostic.Id);
        Assert.Empty(fixes);
    }

    [Theory]
    [InlineData("var options = new CallOptions();", "options", true)]
    [InlineData("var @event = new CallOptions();", "@event", true)]
    [InlineData("foreach (var item in new CallOptions[1])", "item", false)]
    [InlineData("", "new CallOptions()", false)]
    [InlineData("", "parameter", false)]
    public async Task IgnoredOptionsFixRequiresAWritableLocal(
        string setup,
        string receiver,
        bool fixable
    )
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var call = receiver + ".WithHeaders(new Metadata()).WithWaitForReady()";
        var document = await CreateDocumentAsync(
            workspace,
            GrpcTestSource.Wrap($"{setup} {call};", "CallOptions parameter")
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));
        var fixes = new List<CodeAction>();

        // Act
        await new GrpcSafetyCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                diagnostic,
                (action, _) => fixes.Add(action),
                CancellationToken.None
            )
        );

        // Assert
        Assert.Equal(DiagnosticIds.IgnoredCallOptions, diagnostic.Id);
        if (!fixable)
        {
            Assert.Empty(fixes);
            return;
        }

        var actions = await Assert.Single(fixes).GetOperationsAsync(CancellationToken.None);
        var updated = Assert
            .Single(actions.OfType<ApplyChangesOperation>())
            .ChangedSolution.GetDocument(document.Id);
        Assert.NotNull(updated);
        Assert.Contains($"{receiver} = {call};", (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    private static async Task<Document> CreateDocumentAsync(AdhocWorkspace workspace, string source)
    {
        var test = new GrpcAnalyzerTest();
        var references = await test.ReferenceAssemblies.ResolveAsync(
            LanguageNames.CSharp,
            CancellationToken.None
        );
        return workspace
            .AddProject("Demo", LanguageNames.CSharp)
            .WithCompilationOptions(
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            )
            .WithMetadataReferences(references.AddRange(test.TestState.AdditionalReferences))
            .AddDocument("Demo.cs", source);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Document document)
    {
        var compilation = await document.Project.GetCompilationAsync();
        Assert.NotNull(compilation);
        Assert.DoesNotContain(
            compilation.GetDiagnostics(),
            diagnostic => diagnostic.Severity is DiagnosticSeverity.Error
        );
        return await compilation
            .WithAnalyzers([new GrpcSafetyAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
    }
}
