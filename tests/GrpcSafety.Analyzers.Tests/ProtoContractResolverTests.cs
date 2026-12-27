using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using GrpcSafety.Analyzers.Analysis;
using GrpcSafety.Analyzers.Configuration;
using GrpcSafety.Analyzers.Protobuf;
using GrpcSafety.Analyzers.Tests.TestSupport;
using Microsoft.CodeAnalysis;
using Xunit;

namespace GrpcSafety.Analyzers.Tests;

public sealed class ProtoContractResolverTests
{
    [Theory]
    [InlineData("package stock.items;", "Stock.Items", "stock.items.S")]
    [InlineData(
        "package demo_v2.grpcService.test2abc.API_http2;",
        "DemoV2.GrpcService.Test2Abc.APIHttp2",
        "demo_v2.grpcService.test2abc.API_http2.S"
    )]
    [InlineData("package store; option csharp_namespace = 'Custom.NS';", "Custom.NS", "store.S")]
    [InlineData("", "", "S")]
    [InlineData("package store; option csharp_namespace = \"\";", "", "store.S")]
    public void ClientNamespaceMatchesProtocConventions(string header, string ns, string expected)
    {
        // Arrange
        var resolver = new ProtoContractResolver([
            new ProtoAdditionalText("service.proto", header + " service S {}"),
        ]);

        // Act
        var match = resolver.FindClientService(ns, "S", default);

        // Assert
        Assert.Equal(expected, match?.FullName);
    }

    [Fact]
    public void ConcurrentLookupsShareOneIndex()
    {
        // Arrange
        var reads = 0;
        var file = new ProtoAdditionalText(
            "orders.proto",
            "package store; service Orders { rpc GetOrder (R) returns (R); }",
            () => Interlocked.Increment(ref reads)
        );
        var resolver = new ProtoContractResolver([file]);

        // Act
        Parallel.For(
            0,
            32,
            i =>
            {
                if (i % 2 == 0)
                    resolver.FindService("store.Orders", default);
                else
                    resolver.FindClientService("Store", "Orders", default);
            }
        );

        // Assert
        Assert.Equal(1, reads);
    }

    [Fact]
    public void CancellationDoesNotPublishPartialIndex()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var resolver = new ProtoContractResolver([
            new ProtoAdditionalText("first.proto", "service First {}", cancellation.Cancel),
            new ProtoAdditionalText("second.proto", "service Second {}"),
        ]);

        // Act
        var exception = Record.Exception(() => resolver.FindService("Second", cancellation.Token));
        var second = resolver.FindService("Second", default);

        // Assert
        Assert.IsType<OperationCanceledException>(exception);
        Assert.Equal("Second", second?.Name);
    }

    [Theory]
    [InlineData("p.S", "M", (int)ProtectionState.Unknown)]
    [InlineData("p.S", "Read", (int)ProtectionState.Protected)]
    [InlineData("S", "M", (int)ProtectionState.Unknown)]
    [InlineData("p.Missing", "M", (int)ProtectionState.Unknown)]
    [InlineData("p.S", "Missing", (int)ProtectionState.Unknown)]
    public void MatchesQualifiedProtoServiceAndExactMethod(
        string service,
        string method,
        int expected
    )
    {
        // Arrange
        ImmutableArray<AdditionalText> files =
        [
            new ProtoAdditionalText(
                "a.proto",
                "package p; service S { rpc M (R) returns (R); rpc Read (R) returns (R) { option idempotency_level = IDEMPOTENT; } }"
            ),
        ];
        var resolver = new ProtoContractResolver(files);

        // Act
        var state = resolver
            .ResolveIdempotency(
                new ProtoMethodIdentity(service, method),
                default(GrpcSafetyOptions),
                default
            )
            .State;

        // Assert
        Assert.Equal((ProtectionState)expected, state);
    }

    [Theory]
    [InlineData("a.proto", null)]
    [InlineData("a.proto", "service S {")]
    [InlineData("a.proto", "package p; service S {")]
    [InlineData("a.proto", "package p; service S { rpc M (R) returns (stream R); }")]
    public void UnreadableOrConflictingProtoKeepsUndeclaredMethodUnknown(
        string path,
        string? source
    )
    {
        // Arrange
        ImmutableArray<AdditionalText> files =
        [
            new ProtoAdditionalText(
                "first.proto",
                "package p; service S { rpc M (R) returns (R); }"
            ),
            new ProtoAdditionalText(path, source),
        ];
        var resolver = new ProtoContractResolver(files);

        // Act
        var state = resolver
            .ResolveIdempotency(
                new ProtoMethodIdentity("p.S", "M"),
                default(GrpcSafetyOptions),
                default
            )
            .State;

        // Assert
        Assert.Equal(ProtectionState.Unknown, state);
    }

    [Theory]
    [InlineData("edition = \"2023\"; package inventory; message Product { string sku = 1; }")]
    [InlineData("edition = \"2024\"; package inventory; service Stock {}")]
    [InlineData("package inventory; service Stock {")]
    [InlineData("edition = \"2099\"; package inventory; service Stock {}")]
    [InlineData("message Product { string sku = 1")]
    [InlineData(null)]
    public void UnrelatedProtoKeepsExplicitDeclaration(string? unrelated)
    {
        // Arrange
        ImmutableArray<AdditionalText> files =
        [
            new ProtoAdditionalText(
                "billing.proto",
                """
                package billing;
                service Billing {
                    rpc GetInvoice (R) returns (R) { option idempotency_level = IDEMPOTENCY_UNKNOWN; }
                }
                """
            ),
            new ProtoAdditionalText("inventory.proto", unrelated),
        ];
        var resolver = new ProtoContractResolver(files);

        // Act
        var state = resolver
            .ResolveIdempotency(
                new ProtoMethodIdentity("billing.Billing", "GetInvoice"),
                default(GrpcSafetyOptions),
                default
            )
            .State;

        // Assert
        Assert.Equal(ProtectionState.Unprotected, state);
    }

    [Theory]
    [InlineData("rpc GetInvoice (R) returns (R);", (int)ProtectionState.Protected)]
    [InlineData("rpc GetInvoice (R) returns (stream R);", (int)ProtectionState.Unknown)]
    [InlineData(
        "rpc GetInvoice (R) returns (R) { option idempotency_level = IDEMPOTENT; }",
        (int)ProtectionState.Unknown
    )]
    [InlineData(
        "rpc GetInvoice (R) returns (R); rpc PayInvoice (R) returns (R);",
        (int)ProtectionState.Unknown
    )]
    public void OnlyIdenticalCopiesOfAContractAreUnambiguous(string copy, int expected)
    {
        // Arrange
        const string original = "rpc GetInvoice (R) returns (R);";
        ImmutableArray<AdditionalText> files =
        [
            new ProtoAdditionalText("a.proto", Contract(original)),
            new ProtoAdditionalText("b.proto", Contract(copy)),
            new ProtoAdditionalText("c.proto", Contract(original)),
        ];
        var resolver = new ProtoContractResolver(files);

        // Act
        var state = resolver
            .ResolveIdempotency(
                new ProtoMethodIdentity("billing.Billing", "GetInvoice"),
                default(GrpcSafetyOptions),
                default
            )
            .State;

        // Assert
        Assert.Equal((ProtectionState)expected, state);

        static string Contract(string methods) =>
            $"package billing; service Billing {{ {methods} }}";
    }

    [Theory]
    [InlineData("p.S", (int)ProtectionState.Protected)]
    [InlineData("p.Missing", (int)ProtectionState.Unknown)]
    public void UnidentifiedFileAffectsOnlyServicesWithoutAContract(string service, int expected)
    {
        // Arrange
        ImmutableArray<AdditionalText> files =
        [
            new ProtoAdditionalText(
                "s.proto",
                "package p; service S { rpc GetItem (R) returns (R); }"
            ),
            new ProtoAdditionalText("unreadable.proto", null),
        ];
        var resolver = new ProtoContractResolver(files);

        // Act
        var state = resolver
            .ResolveIdempotency(
                new ProtoMethodIdentity(service, "GetItem"),
                default(GrpcSafetyOptions),
                default
            )
            .State;

        // Assert
        Assert.Equal((ProtectionState)expected, state);
    }

    [Fact]
    public void NonProtoFilesDoNotAffectResolution()
    {
        // Arrange
        ImmutableArray<AdditionalText> files =
        [
            new ProtoAdditionalText("first.PROTO", "service S { rpc M (R) returns (R); }"),
            new ProtoAdditionalText("settings.json", "not proto"),
        ];
        var resolver = new ProtoContractResolver(files);

        // Act
        var state = resolver
            .ResolveIdempotency(
                new ProtoMethodIdentity("S", "M"),
                default(GrpcSafetyOptions),
                default
            )
            .State;

        // Assert
        Assert.Equal(ProtectionState.Unknown, state);
    }
}
