# GrpcSafety.Analyzers

GrpcSafety.Analyzers checks C# gRPC client calls at build time and in the IDE.
It flags missing, invalid or expired deadlines, lost cancellation, discarded
`CallOptions` updates and unsafe retry or hedging policies.

## Install 0.8.0

Add the analyzer to the project that **calls** the gRPC service. Keep the
project's existing gRPC references. The package includes the analyzer and IDE
code fixes for Roslyn 4.14 or later. It adds no runtime dependency.

```xml
<ItemGroup>
  <PackageReference Include="GrpcSafety.Analyzers" Version="0.8.0" PrivateAssets="all" />
  <AdditionalFiles Include="Protos/**/*.proto" />
</ItemGroup>
```

The `AdditionalFiles` item is optional. It lets the analyzer read idempotency
declarations and identify RPCs on generated clients from other assemblies.
Keep the separate `Protobuf` item wherever you generate code.

To build and use the local package, run these commands from this repository
with the .NET 11 SDK selected by `global.json`. Replace the client project path.

```sh
dotnet pack src/GrpcSafety.Analyzers/GrpcSafety.Analyzers.csproj \
  --configuration Release --output artifacts/packages
dotnet restore /path/to/Client.csproj \
  --source "$PWD/artifacts/packages" --source https://api.nuget.org/v3/index.json
dotnet build /path/to/Client.csproj --no-restore
```

## Rules

| Rule | Reports when | Recommended action |
| --- | --- | --- |
| GRPC001 | A call has no deadline. | Set a deadline for the call. |
| GRPC002 | A child RPC has no inherited or explicit deadline. | Pass `context.Deadline` or set a finite deadline. |
| GRPC003 | Retry or hedging can repeat an RPC whose idempotency is unconfirmed. | Verify the contract or narrow the policy. |
| GRPC004 | Multiple attempts have no overall deadline. | Set one deadline for all attempts. |
| GRPC005 | A child RPC has an empty cancellation token and automatic propagation is disabled. | Pass `context.CancellationToken`. |
| GRPC006 | gRPC would reject a local or unspecified `DateTime`. | Use a UTC deadline. |
| GRPC007 | A statement discards the copy returned by a `CallOptions.With*` method. | Assign or pass the returned options. |
| GRPC008 | The supplied deadline has already expired. | Choose a future UTC deadline within the caller's time budget. |

A call gets at most one deadline or cancellation warning, in this order of
priority **GRPC006 → GRPC008 → GRPC002 → GRPC005 → GRPC004 → GRPC001**.
GRPC003 and GRPC007 are independent. An unresolved argument or client setup can
leave the analyzer without enough evidence to report a warning.

## Deadlines and cancellation

The examples use generated `Greeter.GreeterClient`, `HelloRequest` and
`HelloReply` types. Import their namespace, `System`, `Grpc.Core` and
`Grpc.Net.Client`. Handler examples also use `System.Threading.Tasks`.

### GRPC001 and GRPC004 · Set a deadline

```csharp
using var channel = GrpcChannel.ForAddress("https://localhost");
var client = new Greeter.GreeterClient(channel);
client.SayHello(new HelloRequest()); // GRPC001
client.SayHello(new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5));
```

Omitted deadlines, `null`, `default(DateTime?)`, `DateTime.MaxValue` and empty
`CallOptions` count as missing. The last `WithDeadline` in a chain wins.
When an effective retry or hedging policy allows multiple attempts, GRPC004
asks for a single deadline covering all attempts and delays. Choose the
timeout according to your service's latency budget.

### GRPC002 and GRPC005 · Forward the parent context

In a server handler, pass the parent's deadline and cancellation token.
A child call can then stop when the caller cancels before its deadline.

```csharp
public sealed class ForwardingService : Greeter.GreeterBase
{
    public override async Task<HelloReply> SayHello(HelloRequest request, ServerCallContext context)
    {
        using var channel = GrpcChannel.ForAddress("https://localhost");
        var client = new Greeter.GreeterClient(channel);
        return await client.SayHelloAsync(request,
            deadline: context.Deadline,
            cancellationToken: context.CancellationToken);
    }
}
```

Removing both arguments triggers GRPC002 first. Passing only the deadline
can reveal GRPC005, which recognizes omitted tokens, `default` and
`CancellationToken.None`. The IDE fixes add the parent value directly or
use `WithDeadline` and `WithCancellationToken` on existing options. They
require a visible, stable parent parameter that the current function can capture.

For constructor-injected clients, `EnableCallContextPropagation()` forwards
both values. Reference `Grpc.AspNetCore.Server.ClientFactory` and import
`Microsoft.Extensions.DependencyInjection`.

```csharp
services.AddGrpcClient<Greeter.GreeterClient>(options =>
    options.Address = new Uri("https://localhost"))
    .EnableCallContextPropagation();
```

With `SuppressContextNotFoundErrors = true`, set an explicit deadline in
`BackgroundService.ExecuteAsync` or an `IHostedService` lifecycle method.
Ordinary methods may run with or without an RPC context.

### GRPC006 and GRPC008 · Use a future UTC value

```csharp
client.SayHello(request, deadline: DateTime.Now.AddSeconds(5));     // GRPC006
client.SayHello(request, deadline: DateTime.UtcNow);                // GRPC008
client.SayHello(request, deadline: DateTime.UtcNow.AddSeconds(-1)); // GRPC008
client.SayHello(request, deadline: DateTime.UtcNow.AddSeconds(5));
```

`DateTime.Now` and `DateTime.Today` use local time. Constructors without a kind
usually produce unspecified values. The offset does not matter, so
`DateTime.Now.Add(timeout)` is reported even when `timeout` is a runtime value.
The IDE can replace `DateTime.Now` with `DateTime.UtcNow` in supported inline
expressions with a positive constant offset.
For an absolute date, convert from the intended time zone.

GRPC008 recognizes `DateTime.MinValue`, `default(DateTime)`, zero ticks and
supported clock expressions with zero or negative offsets. It also understands
`DateTimeOffset.UtcNow.UtcDateTime` and stable local aliases. The analyzer
never compares calendar dates with the build machine's clock. GRPC008 ignores
positive, mixed and runtime-dependent offsets.

### GRPC007 · Keep the updated call options

`CallOptions` is a value type. Each `With*` method returns an updated copy.

```csharp
var options = new CallOptions(deadline: DateTime.UtcNow.AddSeconds(5));
options.WithCancellationToken(token); // GRPC007
options = options.WithCancellationToken(token);
client.SayHello(request, options);
```

The IDE fix assigns the result back to a writable local. You can also pass
the result directly to the client. A discarded chain produces one warning.
An explicit discard such as `_ = options.WithWaitForReady();` is treated as
intentional.

## GRPC003 · Retry and hedging

GRPC003 names the RPC, policy type, maximum effective attempt count and reason.
The channel's `MaxRetryAttempts` defaults to 5. A value of `null` removes the
channel cap and 1 limits the call to a single attempt.

```text
GRPC003: Retry allows up to 3 attempts for 'example.Greeter/SayHello', but RPC idempotency is undeclared
```

### How the policy is selected

An exact RPC selector takes precedence over a service selector, which takes
precedence over `MethodName.Default`. A specific configuration can disable
retries for a method covered by a broader policy.

- An **exact selector** reports at the `MethodConfig`, even without a call site.
- A **service selector** checks the RPCs it covers, excluding exact overrides.
  The warning names the first unconfirmed RPC in ordinal order. A missing or
  ambiguous service contract is shown as `service/*`.
- An effective **default policy** reports at each identified call and includes
  the responsible `MethodConfig` as a related location.

### How idempotency is determined

An explicit `idempotency_level` takes precedence over the case-sensitive RPC
name. `IDEMPOTENT` and `NO_SIDE_EFFECTS` suppress GRPC003.
`IDEMPOTENCY_UNKNOWN` triggers it even for an RPC named `GetOrder`.

| First word of the name | Default behavior without a declaration |
| --- | --- |
| `Get`, `List`, `Find` | Presumed safe to repeat. |
| `Create`, `Delete`, `Increment`, `Charge`, `Append` | The name suggests a write. |
| Any other word | Idempotency is unconfirmed. |

`ListOrders` matches `List`, while `ListenForOrders` does not. Set
`grpc_safety.require_explicit_idempotency = true` to require a declaration
even for read-like names such as `GetOrCreateOrder`. An unreadable matching
contract or conflicting copies of it always leave idempotency unconfirmed.
Identical copies count as one contract.

### Example policy

This contract leaves the idempotency of `SayHello` undeclared.

```protobuf
syntax = "proto3";
package example;

message HelloRequest {}
message HelloReply {}

service Greeter {
  rpc SayHello (HelloRequest) returns (HelloReply);
}
```

Import `Grpc.Net.Client.Configuration` for the policy types. The selector uses
the proto package and service name, even if the C# namespace differs.

```csharp
var methodConfig = new MethodConfig // GRPC003
{
    Names = { new MethodName { Service = "example.Greeter", Method = "SayHello" } },
    RetryPolicy = new RetryPolicy
    {
        MaxAttempts = 3,
        InitialBackoff = TimeSpan.FromSeconds(1),
        MaxBackoff = TimeSpan.FromSeconds(5),
        BackoffMultiplier = 2,
        RetryableStatusCodes = { StatusCode.Unavailable }
    }
};
using var channel = GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
{
    ServiceConfig = new ServiceConfig { MethodConfigs = { methodConfig } }
});
var client = new Greeter.GreeterClient(channel);
client.SayHello(new HelloRequest()); // GRPC004
```

Only declare idempotency after verifying that repeated requests preserve the
intended effect. Otherwise exclude the RPC from retry and hedging.

```protobuf
rpc SayHello (HelloRequest) returns (HelloReply) {
  option idempotency_level = IDEMPOTENT;
}
```

### Clients from another project or DLL

Include the matching contracts in the **consumer** project's `AdditionalFiles`.
For example, when the generated client is in a sibling project, use this item
in place of the local `Protos` glob.

```xml
<ItemGroup>
  <AdditionalFiles Include="../Contracts/Protos/**/*.proto" />
</ItemGroup>
```

The analyzer matches `csharp_namespace` or the namespace derived from the
proto package, the generated client and method names, request and response
type names, and streaming direction. It supports unary, server-streaming,
client-streaming and duplex calls. An ambiguous or mismatched client stays
unresolved. Without a known RPC identity, GRPC004 can still check a default
policy with no specific selectors.

## Configure warnings

Place these settings in `.editorconfig`. All rules default to `warning`.
Use `error` to fail the build or `none` to disable a rule. Diagnostic priority
applies before severity settings.

```editorconfig
[*.cs]
dotnet_diagnostic.GRPC001.severity = warning
dotnet_diagnostic.GRPC002.severity = warning
dotnet_diagnostic.GRPC003.severity = warning
dotnet_diagnostic.GRPC004.severity = warning
dotnet_diagnostic.GRPC005.severity = warning
dotnet_diagnostic.GRPC006.severity = warning
dotnet_diagnostic.GRPC007.severity = warning
dotnet_diagnostic.GRPC008.severity = warning
grpc_safety.strict = false
grpc_safety.require_explicit_idempotency = false
```

- `grpc_safety.strict = true` assumes clients with unresolved registrations
  lack central deadline protection. An omitted deadline can then trigger
  GRPC002 in a handler or GRPC001 elsewhere. GRPC005 still needs a resolved
  setup. Clients configured in another project can produce extra warnings.
- `grpc_safety.require_explicit_idempotency = true` affects GRPC003 only.
  For explicit selectors it uses the setting at the `MethodConfig`. Default
  policies use the setting at the call site. Both switches are independent.

## Analysis limits

- The analyzer recognizes generated gRPC clients and standard `CallInvoker`
  methods. It skips generated call sites and calls inside expression trees, such
  as mock setups. Parent propagation checks cover generated service overrides,
  including nested lambdas and local functions.
- Addresses, credentials, message limits and load balancing can be runtime
  values. Retry policies and `MaxRetryAttempts` must be literal.
- Client factory analysis supports one unnamed `AddGrpcClient<T>` registration
  in the current project, including one inside a host `ConfigureServices`
  callback. It follows `ConfigureChannel`, `EnableCallContextPropagation`,
  `AddCallCredentials`, `SetHandlerLifetime` and
  `ConfigurePrimaryHttpMessageHandler`. Duplicate or conditional registrations,
  runtime JSON and interceptors can prevent resolution.
- `SocketsHttpHandler` and `HttpClientHandler` are supported transports. A custom
  handler or a supplied `HttpClient` may limit calls itself, so those clients
  stay unresolved.
- Value tracking covers stable locals, constructor injection, `GetService<T>`,
  `GetRequiredService<T>`, and readonly fields or get-only auto-properties
  assigned from constructor parameters, with or without a throwing null guard.
  Each alias of a mutable configuration must have a single use. Reassignment,
  by-reference access and escaping configurations can leave the result
  unresolved.
- Generated source in the current compilation and literal
  `Method<TRequest, TResponse>` descriptors provide the wire identity directly.
  The contract reader supports proto2, proto3 and Editions 2023 and 2024.
  A malformed file affects only its own package. If its package is unknown, it
  affects only services without another readable contract.

## Demo and verification

Run the [demo](examples/GrpcSafety.Demo) from the repository root. The first
build shows GRPC001 through GRPC008. The second builds the corrected examples
without gRPC safety warnings. Both work offline after restore and require no
running gRPC server.

```sh
dotnet build examples/GrpcSafety.Demo
dotnet build examples/GrpcSafety.Demo -p:ShowFixedExamples=true
```

Run the test suite and verify both demo variants against a freshly packed
NuGet package in an isolated cache.

```sh
dotnet test GrpcSafety.Analyzers.slnx --configuration Release
bash examples/GrpcSafety.Demo/verify-package.sh
```

Format the code with the CSharpier version pinned in `dotnet-tools.json`.

```sh
dotnet tool restore
dotnet csharpier format .
```

## License

[MIT](https://github.com/danieloileinik/grpc-safety-analyzers/blob/main/LICENSE).
