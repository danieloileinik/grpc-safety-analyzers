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
using Microsoft.CodeAnalysis.Text;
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

    [Theory]
    [InlineData("", "request", "request, deadline: DateTime.UtcNow.AddSeconds(30)")]
    [InlineData("", "request, deadline: null", "request, deadline: DateTime.UtcNow.AddSeconds(30)")]
    [InlineData(
        "",
        "request, new CallOptions()",
        "request, new CallOptions().WithDeadline(DateTime.UtcNow.AddSeconds(30))"
    )]
    [InlineData(
        "grpc_safety.deadline_seconds = 5",
        "request",
        "request, deadline: DateTime.UtcNow.AddSeconds(5)"
    )]
    [InlineData(
        "grpc_safety.deadline_seconds = 0",
        "request",
        "request, deadline: DateTime.UtcNow.AddSeconds(30)"
    )]
    public async Task MissingDeadlineFixAddsATimeout(
        string configuration,
        string arguments,
        string expected
    )
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            GrpcTestSource.Wrap(
                $"{GrpcTestSource.DirectClient}.SayHello({arguments});",
                "HelloRequest request"
            ),
            configuration
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(DiagnosticIds.MissingDeadline, diagnostic.Id);
        Assert.NotNull(updated);
        Assert.Contains($".SayHello({expected});", (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Fact]
    public async Task RetriedCallFixAddsATimeout()
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var client = RetryCallSource.Client(RetryCallSource.DefaultMethod());
        var document = await CreateDocumentAsync(
            workspace,
            RetryCallSource.Wrap($"{client}.SayHello(new HelloRequest());")
        );
        var diagnostic = Assert.Single(
            await AnalyzeAsync(document),
            diagnostic => diagnostic.Id is DiagnosticIds.RetryWithoutDeadline
        );

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.NotNull(updated);
        Assert.Contains(
            "deadline: DateTime.UtcNow.AddSeconds(30)",
            (await updated.GetTextAsync()).ToString()
        );
        Assert.DoesNotContain(
            await AnalyzeAsync(updated),
            result => result.Id is DiagnosticIds.RetryWithoutDeadline
        );
    }

    [Theory]
    [InlineData("CALL;", "await client.SayHelloAsync(ARGS);")]
    [InlineData("var reply = CALL;", "var reply = await client.SayHelloAsync(ARGS);")]
    [InlineData("_ = CALL.Message;", "_ = (await client.SayHelloAsync(ARGS)).Message;")]
    [InlineData("_ = CALL?.Message;", "_ = (await client.SayHelloAsync(ARGS))?.Message;")]
    [InlineData(
        "// Keep\n        CALL; // This",
        "// Keep\n        await client.SayHelloAsync(ARGS); // This"
    )]
    [InlineData("client?.SayHello(ARGS);", null)]
    [InlineData("try { } catch (Exception) when (CALL is null) { }", null)]
    public async Task BlockingCallFixAwaitsTheCall(string body, string? expected)
    {
        // Arrange
        const string Arguments = "new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5)";
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            $$"""
            using System;
            using System.Threading.Tasks;
            using GrpcSafety.Analyzers.Tests.Fixtures;

            public sealed class Sender(Greeter.GreeterClient client)
            {
                public async Task SendAsync()
                {
                    await Task.Yield();
                    {{body.Replace("CALL", "client.SayHello(ARGS)").Replace("ARGS", Arguments)}}
                }
            }
            """
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(DiagnosticIds.BlockingCall, diagnostic.Id);
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains(
            expected.Replace("ARGS", Arguments),
            (await updated.GetTextAsync()).ToString()
        );
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Fact]
    public async Task BlockingInvokerFixAwaitsTheCall()
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            """
            using System;
            using System.Threading.Tasks;
            using Grpc.Core;
            using GrpcSafety.Analyzers.Tests.Fixtures;

            public sealed class Sender(CallInvoker invoker, Method<HelloRequest, HelloReply> method)
            {
                public async Task SendAsync(CallOptions options)
                {
                    await Task.Yield();
                    invoker.BlockingUnaryCall<HelloRequest, HelloReply>(method, null, options, new HelloRequest());
                }
            }
            """
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.NotNull(updated);
        Assert.Contains(
            "await invoker.AsyncUnaryCall<HelloRequest, HelloReply>(method, null, options, new HelloRequest());",
            (await updated.GetTextAsync()).ToString()
        );
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Theory]
    [InlineData("", "", "context: new CallOptions(deadline: DateTime.UtcNow.AddSeconds(30))")]
    [InlineData("", ", default", ", new CallOptions(deadline: DateTime.UtcNow.AddSeconds(30))")]
    [InlineData(
        "",
        ", new CallOptions()",
        ", new CallOptions().WithDeadline(DateTime.UtcNow.AddSeconds(30))"
    )]
    [InlineData("", ", CallContext.Default", null)]
    [InlineData(", CallContext parent", "", "context: parent")]
    [InlineData(", CallContext parent", ", default", ", parent")]
    [InlineData(
        ", CallContext parent",
        ", new CallOptions(deadline: parent.Deadline)",
        "new CallOptions(deadline: parent.Deadline).WithCancellationToken(parent.CancellationToken)"
    )]
    [InlineData(", CallContext parent", ", new CallOptions()", null)]
    [InlineData(
        ", ServerCallContext parent",
        "",
        "context: new CallOptions(deadline: parent.Deadline)"
    )]
    public async Task CodeFirstFixCompilesAndResolvesItsDiagnostic(
        string parameters,
        string arguments,
        string? expected
    )
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            $$"""
            using System;
            using System.Threading.Tasks;
            using Grpc.Core;
            using Grpc.Net.Client;
            using GrpcSafety.Analyzers.Tests.Fixtures;
            using ProtoBuf.Grpc;
            using ProtoBuf.Grpc.Client;

            public interface IEcho
            {
                ValueTask<HelloReply> PingAsync(HelloRequest request, CallContext context = default);
            }

            public static class Caller
            {
                public static void Send(HelloRequest request{{parameters}})
                {
                    var client = GrpcChannel.ForAddress("https://localhost").CreateGrpcService<IEcho>();
                    client.PingAsync(request{{arguments}});
                }
            }
            """
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.DoesNotContain(await AnalyzeAsync(updated), result => result.Id == diagnostic.Id);
    }

    [Theory]
    [InlineData(
        "catch (OperationCanceledException) { }",
        "catch (RpcException exception) when (exception.StatusCode == StatusCode.Cancelled)"
    )]
    [InlineData(
        "catch (OperationCanceledException e) when (e.Message is null || token.IsCancellationRequested) { }",
        "catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled && (e.Message is null || token.IsCancellationRequested))"
    )]
    [InlineData(
        "catch (OperationCanceledException e) when (e.CancellationToken == token) { }",
        null
    )]
    [InlineData("catch (OperationCanceledException) { int exception = 1; _ = exception; }", null)]
    public async Task CancellationHandlerFixCatchesTheRpcException(string handler, string? expected)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Grpc.Core;
            using Grpc.Net.Client;
            using GrpcSafety.Analyzers.Tests.Fixtures;

            public static class Caller
            {
                public static async Task RunAsync(HelloRequest request, DateTime deadline, CancellationToken token)
                {
                    var client = {{GrpcTestSource.DirectClient}};
                    try { await client.SayHelloAsync(request, deadline: deadline, cancellationToken: token); }
                    {{handler}}
                }
            }
            """
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(DiagnosticIds.UnreachableCancellationHandler, diagnostic.Id);
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Theory]
    [InlineData("Task.Delay(1)", "Task.Delay(1, context.CancellationToken)")]
    [InlineData("LoadAsync()", "LoadAsync(token: context.CancellationToken)")]
    [InlineData("LoadAsync(id: 1)", "LoadAsync(id: 1, token: context.CancellationToken)")]
    [InlineData("LoadAsync(1)", "LoadAsync(1, context.CancellationToken)")]
    [InlineData("this.ExtendAsync(1)", "this.ExtendAsync(1, context.CancellationToken)")]
    [InlineData(
        "Extensions.ExtendAsync(this, 1)",
        "Extensions.ExtendAsync(this, 1, context.CancellationToken)"
    )]
    [InlineData("new Func<Task>(static () => LoadAsync(1))()", null)]
    public async Task UnforwardedCancellationFixPassesTheToken(string call, string? expected)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Grpc.Core;

            public sealed class Service
            {
                public async Task RunAsync(ServerCallContext context) => await {{call}};
                private static Task LoadAsync(int id = 1, CancellationToken token = default) => Task.CompletedTask;
            }

            public static class Extensions
            {
                public static Task ExtendAsync(this Service service, int id) => Task.CompletedTask;
                public static Task ExtendAsync(this Service service, int id, CancellationToken token) => Task.CompletedTask;
            }
            """
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(DiagnosticIds.UnforwardedCancellation, diagnostic.Id);
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains($"await {expected};", (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    [Theory]
    [InlineData(
        "var call = client.ListHello(request, options);",
        DiagnosticIds.UndisposedStream,
        "using var call = client.ListHello(request, options);"
    )]
    [InlineData(
        "AsyncServerStreamingCall<HelloReply> call = client.ListHello(request, options);",
        DiagnosticIds.UndisposedStream,
        "using AsyncServerStreamingCall<HelloReply> call = client.ListHello(request, options);"
    )]
    [InlineData(
        "switch (1) { case 1: var call = client.ListHello(request, options); break; }",
        DiagnosticIds.UndisposedStream,
        null
    )]
    [InlineData("client.ListHello(request, options);", DiagnosticIds.UndisposedStream, null)]
    [InlineData(
        "using var call = client.UploadHello(options);\n        // Wait\n        var reply = await call;",
        DiagnosticIds.IncompleteRequestStream,
        "        // Wait\n        await call.RequestStream.CompleteAsync();\n        var reply = await call;"
    )]
    [InlineData(
        "using var call = client.UploadHello(options);\n        if (await call.ResponseAsync is null) { }",
        DiagnosticIds.IncompleteRequestStream,
        null
    )]
    public async Task StreamingCallFixFinishesTheCall(string body, string id, string? expected)
    {
        // Arrange
        using var workspace = new AdhocWorkspace();
        var document = await CreateDocumentAsync(
            workspace,
            $$"""
            using System.Threading.Tasks;
            using Grpc.Core;
            using GrpcSafety.Analyzers.Tests.Fixtures;

            public static class Caller
            {
                public static async Task RunAsync(Greeter.GreeterClient client, HelloRequest request, CallOptions options)
                {
                    await Task.Yield();
                    {{body}}
                }
            }
            """
        );
        var diagnostic = Assert.Single(await AnalyzeAsync(document));

        // Act
        var updated = await ApplyFixAsync(document, diagnostic);

        // Assert
        Assert.Equal(id, diagnostic.Id);
        if (expected is null)
        {
            Assert.Null(updated);
            return;
        }

        Assert.NotNull(updated);
        Assert.Contains(expected, (await updated.GetTextAsync()).ToString());
        Assert.Empty(await AnalyzeAsync(updated));
    }

    private static async Task<Document?> ApplyFixAsync(Document document, Diagnostic diagnostic)
    {
        var fixes = new List<CodeAction>();
        await new GrpcSafetyCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                diagnostic,
                (action, _) => fixes.Add(action),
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

    private static async Task<Document> CreateDocumentAsync(
        AdhocWorkspace workspace,
        string source,
        string configuration = ""
    )
    {
        var test = new GrpcAnalyzerTest();
        test.AddCodeFirstReferences();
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
            .AddAnalyzerConfigDocument(
                "/.editorconfig",
                SourceText.From($"root = true\n\n[*.cs]\n{configuration}\n"),
                filePath: "/.editorconfig"
            )
            .Project.AddDocument("Demo.cs", source, filePath: "/Demo.cs");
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
            .WithAnalyzers([new GrpcSafetyAnalyzer()], document.Project.AnalyzerOptions)
            .GetAnalyzerDiagnosticsAsync();
    }
}
