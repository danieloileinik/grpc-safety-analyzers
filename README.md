# GrpcSafety.Analyzers

[![CI](https://github.com/danieloileinik/grpc-safety-analyzers/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/danieloileinik/grpc-safety-analyzers/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/GrpcSafety.Analyzers)](https://www.nuget.org/packages/GrpcSafety.Analyzers)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](https://github.com/danieloileinik/grpc-safety-analyzers/blob/main/LICENSE)

Finds mistakes in C# gRPC clients while you type and build: missing deadlines,
lost cancellation, leaked streams, and retry policies that are unsafe or never
work.

- 21 rules, 16 of them with an automatic IDE fix.
- Supports generated clients and code-first contracts from
  [protobuf-net.Grpc](https://github.com/protobuf-net/protobuf-net.Grpc).
- Adds no runtime dependency.

## Install

Add the package to the project that **calls** the gRPC service. It requires
Roslyn 4.14 or later (.NET SDK 9.0.300, Visual Studio 2022 17.14).

```xml
<PackageReference Include="GrpcSafety.Analyzers" Version="1.0.0" PrivateAssets="all" />
```

## Rules

Rules marked *info* appear as suggestions. All others are warnings.

### Deadlines

| Rule | Problem | IDE fix |
| --- | --- | --- |
| GRPC001 | The call has no deadline. | Adds one |
| GRPC004 | The call can be retried but has no overall deadline. | Adds one |
| GRPC006 | The deadline is not in UTC, so gRPC rejects it. | Uses `UtcNow` |
| GRPC008 | The deadline has already expired. | |
| GRPC012 | The deadline is computed once and reused by later calls. | Moves it into the call |

### Calls from a server method

| Rule | Problem | IDE fix |
| --- | --- | --- |
| GRPC002 | The parent deadline is not passed on. | Passes it |
| GRPC005 | The parent cancellation token is not passed on. | Passes it |
| GRPC009 | The parent deadline is shifted, which fails when the caller set none. | Adds a check |
| GRPC014 *info* | The call has its own deadline that can outlive the parent's. | Takes the earlier one |
| GRPC019 *info* | Other asynchronous work does not get the parent token. | Passes it |

### Calls and streams

| Rule | Problem | IDE fix |
| --- | --- | --- |
| GRPC007 | The result of `CallOptions.With*` is discarded. | Assigns it |
| GRPC013 | An async method makes a blocking call. | Awaits the async method |
| GRPC018 | `catch (OperationCanceledException)` never catches a gRPC error. | Catches `RpcException` |
| GRPC020 | A server or duplex stream is never disposed, so the server keeps sending. | Adds `using` |
| GRPC021 | A client stream is never completed, so the response never arrives. | Calls `CompleteAsync` |

### Retry and hedging

| Rule | Problem | IDE fix |
| --- | --- | --- |
| GRPC003 | The policy can repeat an RPC that may not be idempotent. | |
| GRPC010 | The `MethodName` matches no RPC, so the policy never applies. | Uses the proto name |
| GRPC011 | `MaxAttempts` is above the channel limit of 5. | Changes either value |
| GRPC016 | gRPC throws because the policy is invalid. | |
| GRPC017 | The `MethodConfig` has no names, so it never applies. | |

### Unknown clients

| Rule | Problem | IDE fix |
| --- | --- | --- |
| GRPC015 *info* | The call has no deadline, and the client setup cannot be analyzed. The message names the reason. | |

A call gets only its most important deadline or cancellation warning. Another
one can appear after you fix it.

## Examples

### Set a deadline for every call

```csharp
client.SayHello(request);                                           // GRPC001
client.SayHello(request, deadline: DateTime.Now.AddSeconds(5));     // GRPC006
client.SayHello(request, deadline: DateTime.UtcNow.AddSeconds(5));  // OK
```

### Forward the parent call

```csharp
public override async Task<HelloReply> SayHello(HelloRequest request, ServerCallContext context) =>
    await client.SayHelloAsync(
        request,
        deadline: context.Deadline,
        cancellationToken: context.CancellationToken);
```

`EnableCallContextPropagation()` does the same for every call of a client from
the client factory.

To shorten the parent deadline, first check that it exists.

```csharp
var deadline = context.Deadline == DateTime.MaxValue
    ? context.Deadline
    : context.Deadline.AddMilliseconds(-100);
```

### Handle cancellation

gRPC reports cancellation as `RpcException` unless the channel sets
`ThrowOperationCanceledOnCancellation`.

```csharp
catch (OperationCanceledException) { }                                     // GRPC018
catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled) { }     // OK
```

### Finish streams

```csharp
using var watch = client.ListHello(request, deadline: deadline);   // GRPC020 without using

using var upload = client.UploadHello(deadline: deadline);
await upload.RequestStream.WriteAsync(request);
await upload.RequestStream.CompleteAsync();                        // GRPC021 without this line
var reply = await upload;
```

### Retry only idempotent RPCs

GRPC003 decides in this order:

1. `idempotency_level` in the `.proto` file always wins.
2. Without it, an RPC whose first word is `Get`, `List` or `Find` is safe.
3. Any other RPC is reported.

```protobuf
rpc SaveOrder (Order) returns (Reply) {
  option idempotency_level = IDEMPOTENT;
}
```

A `MethodName` needs the names from the `.proto` file, not from C#.

```csharp
new MethodName { Service = "shop.orders.Orders", Method = "SaveOrder" }
```

## Settings

Put settings and rule severities in `.editorconfig`.

```editorconfig
[*.cs]
dotnet_diagnostic.GRPC001.severity = error
grpc_safety.deadline_seconds = 10
grpc_safety.deadline_interceptors = DeadlineInterceptor
```

| Setting | Default | Effect |
| --- | --- | --- |
| `grpc_safety.deadline_seconds` | `30` | Timeout that the IDE fix inserts. |
| `grpc_safety.deadline_interceptors` | | Your interceptors that add a deadline. |
| `grpc_safety.protected_clients` | | Clients that get a deadline in another project. |
| `grpc_safety.strict` | `false` | Reports a missing deadline even when the client setup is not found. |
| `grpc_safety.require_streaming_deadline` | `true` | Set to `false` to allow streaming calls without a deadline. |
| `grpc_safety.require_explicit_idempotency` | `false` | Ignores RPC names and requires `idempotency_level`. |
| `grpc_safety.safe_method_prefixes` | | More first words that mean a safe RPC, such as `Search`. |

Lists are separated by commas. A type name can be short (`GreeterClient`),
nested (`Greeter.GreeterClient`) or include the namespace.

## Contracts from another project

The analyzer reads the `Protobuf` items of the project. If the client comes
from another project or a DLL, add its contracts yourself.

```xml
<AdditionalFiles Include="../Contracts/Protos/**/*.proto" />
```

Set the `GrpcSafetyIncludeProtobufFiles` property to `false` to stop passing
`Protobuf` items to the analyzer.

## Limits

The analyzer reports a problem only when the code proves it, so it can stay
silent in these cases:

- **Client setup.** It must be in the same project, unconditional and registered
  once per client name. Custom HTTP handlers, a supplied `HttpClient` and
  interceptors missing from the settings make a client unknown.
- **Retry policies.** Attempts, delays and selectors must be constants in code.
  Policies from JSON files are not read.
- **Values.** Only variables and fields that never change are followed.
- **Streams.** A call that is returned, stored or passed elsewhere is not checked.
- **Code-first clients.** They must come from `CreateGrpcService<T>()` or
  `AddCodeFirstGrpcClient<T>()`, and the method needs a `CallContext` parameter.
  Default retry policies are not checked for them.
- **Skipped code.** Generated files and expression trees, such as mock setups.

## Development

The [demo](https://github.com/danieloileinik/grpc-safety-analyzers/tree/main/examples/GrpcSafety.Demo)
shows every rule. No gRPC server is needed.

```sh
dotnet build examples/GrpcSafety.Demo                             # all warnings
dotnet build examples/GrpcSafety.Demo -p:ShowFixedExamples=true   # no warnings

dotnet test GrpcSafety.Analyzers.slnx --configuration Release
bash examples/GrpcSafety.Demo/verify-package.sh                   # tests the packed NuGet package
dotnet tool restore && dotnet csharpier format .

dotnet pack src/GrpcSafety.Analyzers --configuration Release --output artifacts/packages
```

Pushing a tag that matches the package version, such as `v1.0.0`, publishes the
package to nuget.org.

## License

[MIT](https://github.com/danieloileinik/grpc-safety-analyzers/blob/main/LICENSE)
