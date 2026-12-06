# GrpcSafety.Analyzers

Roslyn analyzer for C# gRPC clients. It detects missing or invalid deadlines,
lost parent cancellation, and retry or hedging policies that can repeat an RPC
without a time limit or confirmed idempotency.

## Demo

From the repository root, use the .NET 10 SDK to build the
[demo](examples/GrpcSafety.Demo). The first build shows GRPC001 through GRPC006.
The second builds the corrected examples. Both builds work without a gRPC server.

```sh
dotnet build examples/GrpcSafety.Demo
dotnet build examples/GrpcSafety.Demo -p:ShowFixedExamples=true
```

Run `bash examples/GrpcSafety.Demo/verify-package.sh` to check both variants
with a fresh NuGet package.

## Rules

| Rule | Reports when | Fix |
| --- | --- | --- |
| GRPC001 | A call has no deadline. | Set a deadline. |
| GRPC002 | A child RPC has no inherited or explicit deadline. | Pass `context.Deadline` or set a finite deadline. |
| GRPC003 | Retry or hedging can repeat an RPC whose idempotency is unconfirmed. | Confirm and declare idempotency, or disable repetition. |
| GRPC004 | Retry or hedging can make multiple attempts without an overall deadline. | Set a deadline for the whole call. |
| GRPC005 | A child RPC has an empty cancellation token and automatic propagation is disabled. | Pass `context.CancellationToken`. |
| GRPC006 | The deadline uses a local or unspecified `DateTime` that gRPC rejects. | Use a UTC value. |

Call protection warnings follow this priority
**GRPC006 > GRPC002 > GRPC005 > GRPC004 > GRPC001**. GRPC003 can appear alongside
them. The analyzer may stay silent when client setup or call arguments are
unresolved.

## Install the preview

Build version **0.1.0-alpha.5** with the .NET 10 SDK selected by `global.json`.
The package uses Roslyn 4.14.

```sh
dotnet pack src/GrpcSafety.Analyzers/GrpcSafety.Analyzers.csproj \
  --configuration Release --output artifacts/packages
```

Add the package to your gRPC client project's `.csproj` alongside its existing
gRPC references.

```xml
<ItemGroup>
  <PackageReference Include="GrpcSafety.Analyzers"
                    Version="0.1.0-alpha.5"
                    PrivateAssets="all" />
</ItemGroup>
```

From the repository root, restore and build the client project.

```sh
dotnet restore /path/to/Client.csproj \
  --source "$PWD/artifacts/packages" --source https://api.nuget.org/v3/index.json
dotnet build /path/to/Client.csproj --no-restore
```

## Configure warnings

Rules default to `warning`. Use `error` to fail the build or `none` to disable
a rule. Diagnostic priority applies before these settings.

```editorconfig
[*.cs]
dotnet_diagnostic.GRPC001.severity = warning
dotnet_diagnostic.GRPC002.severity = warning
dotnet_diagnostic.GRPC003.severity = warning
dotnet_diagnostic.GRPC004.severity = warning
dotnet_diagnostic.GRPC005.severity = warning
dotnet_diagnostic.GRPC006.severity = warning
grpc_safety.strict = false
```

`grpc_safety.strict = true` assumes clients with unresolved registrations lack
central deadline protection. An omitted deadline then triggers GRPC002 inside an
RPC handler or GRPC001 elsewhere. This can flag clients configured in another
project. GRPC005 still requires a resolved setup.

## Deadline examples

The snippets use generated `Greeter.GreeterClient`, `HelloRequest`, and
`HelloReply` types. Import their namespace, `System`, `Grpc.Core`, and
`Grpc.Net.Client`. Handler examples also use `System.Threading.Tasks`.

### GRPC001: no deadline

```csharp
GrpcChannel channel = GrpcChannel.ForAddress("https://localhost");
Greeter.GreeterClient client = new Greeter.GreeterClient(channel);
client.SayHello(new HelloRequest()); // GRPC001
```

Set an explicit deadline. The analyzer leaves `DateTime.UtcNow.AddSeconds(5)`
unresolved and can verify constant `DateTime` constructors and supported
expressions based on `context.Deadline`.

```csharp
client.SayHello(new HelloRequest(), deadline: DateTime.UtcNow.AddSeconds(5));
```

Omitted deadlines, `null`, `DateTime.MaxValue`, and empty `CallOptions` count
as missing. `WithDeadline` replaces the previous value in `CallOptions`.

### GRPC002: missing deadline propagation

```csharp
public sealed class ForwardingService : Greeter.GreeterBase
{
    public override Task<HelloReply> SayHello(HelloRequest request, ServerCallContext context)
    {
        Greeter.GreeterClient client = new Greeter.GreeterClient(
            GrpcChannel.ForAddress("https://localhost"));
        client.SayHello(request); // GRPC002
        return Task.FromResult(new HelloReply());
    }
}
```

Pass the parent deadline or set a finite deadline of your own. The IDE fix
passes `context.Deadline` directly or uses `WithDeadline` on existing options.

```csharp
client.SayHello(request, deadline: context.Deadline);
```

For constructor-injected clients, `EnableCallContextPropagation()` forwards both
the deadline and cancellation token. Use `Grpc.AspNetCore.Server.ClientFactory`
and import `Microsoft.Extensions.DependencyInjection`.

```csharp
services.AddGrpcClient<Greeter.GreeterClient>(options =>
    options.Address = new Uri("https://localhost"))
    .EnableCallContextPropagation();
```

### GRPC005: missing parent cancellation

Pass the parent's token so the child call stops if the parent is cancelled
before its deadline.

```csharp
await client.SayHelloAsync(request,
    deadline: context.Deadline,
    cancellationToken: context.CancellationToken);
```

GRPC005 recognizes omitted tokens, `default`, and `CancellationToken.None`.
The IDE fix adds the parent token directly or uses `WithCancellationToken`.

### GRPC006: invalid deadline kind

gRPC expects UTC. `DateTime.Now` and `DateTime.Today` use local time, and
constructors without a kind produce unspecified values. `DateTime.MinValue`
and `DateTime.MaxValue` are special values.

```csharp
client.SayHello(request, deadline: DateTime.Now.AddSeconds(5));    // GRPC006
client.SayHello(request, deadline: DateTime.UtcNow.AddSeconds(5));
```

The IDE fix can replace `Now` with `UtcNow` in inline relative deadlines. For a
calendar date, convert the value from its intended time zone to UTC.

## Retry and hedging examples

### GRPC003: potentially unsafe retries

Explicit `idempotency_level` takes precedence over the case-sensitive RPC name.

| Name starts with | Inferred behavior without a declaration |
| --- | --- |
| `Get`, `List`, `Find` | Presumed safe to repeat. |
| `Create`, `Delete`, `Increment`, `Charge`, `Append` | Potentially unsafe to repeat. |
| Any other prefix | Idempotency is unconfirmed. |

`IDEMPOTENT` and `NO_SIDE_EFFECTS` suppress GRPC003. `IDEMPOTENCY_UNKNOWN`
triggers it even for names such as `GetOrder`.

```text
GRPC003: Retry may be unsafe because RPC idempotency is not guaranteed.
```

Add `.proto` contracts to `AdditionalFiles` so the analyzer can read declarations
and enumerate service methods. Code generation uses the separate `Protobuf` item.

```xml
<ItemGroup>
  <AdditionalFiles Include="Protos/**/*.proto" />
</ItemGroup>
```

This contract leaves `SayHello` idempotency undeclared.

```protobuf
syntax = "proto3";
package example;
message HelloRequest {}
message HelloReply {}
service Greeter {
  rpc SayHello (HelloRequest) returns (HelloReply);
}
```

With the generated client in the current compilation, this example reports both
GRPC003 and GRPC004. Import `Grpc.Net.Client.Configuration` for the policy types.

```csharp
MethodConfig methodConfig = new MethodConfig // GRPC003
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
GrpcChannel channel = GrpcChannel.ForAddress("https://localhost", new GrpcChannelOptions
{
    ServiceConfig = new ServiceConfig { MethodConfigs = { methodConfig } }
});
Greeter.GreeterClient client = new Greeter.GreeterClient(channel);
client.SayHello(new HelloRequest()); // GRPC004
```

Declare idempotency only when the service contract permits repeating the operation.

```protobuf
rpc SayHello (HelloRequest) returns (HelloReply) {
  option idempotency_level = IDEMPOTENT;
}
```

Selectors use the proto package and service name. A method-specific configuration
takes precedence over a service configuration, which takes precedence over
`MethodName.Default`. A specific configuration can override a broader retry
policy even when it has no confirmed retry policy of its own.

GRPC003 points to `MethodConfig` for explicit selectors and to the call for an
effective default policy with a known RPC identity. Service selectors check the
RPCs covered by the policy. The analyzer can fall back to the RPC name when the
declaration is absent. An ambiguous or unreadable matching contract leaves
idempotency unconfirmed.

### GRPC004: retries without an overall deadline

Set a deadline that covers all attempts, including hedging, or inherit one in
an RPC handler. The channel's `MaxRetryAttempts` defaults to 5. `null` removes
the channel cap, and 1 limits the call to one attempt.

Clients using `SuppressContextNotFoundErrors = true` need an explicit deadline
in `BackgroundService.ExecuteAsync` or an `IHostedService` lifecycle method.
Ordinary methods can run inside or outside an RPC context, so their context
remains unresolved.

## Analysis limits

- **Calls** include generated clients and standard `CallInvoker` methods.
  Generated call sites are excluded. Parent propagation checks cover generated
  service overrides, including nested lambdas and local functions.
- **Client setup** supports constant string channel addresses with literal
  options and one unnamed `AddGrpcClient<T>` registration in the current project.
  Named or duplicate registrations, runtime JSON, and opaque factories,
  interceptors, or callbacks remain unresolved.
- **Value tracking** supports stable locals, constructor injection, and readonly
  fields assigned from constructor parameters. Literal configuration locals must
  have a single use. Reassignment, by-reference use, and escaping configurations
  can leave evidence unresolved.
- **RPC identity** comes from generated client source or a literal
  `Method<TRequest, TResponse>`. For DLL-only clients, GRPC004 can still check a
  default policy with no specific selectors. GRPC004 works without `.proto` files.
- **Contracts** support proto2, proto3, and Editions 2023 and 2024. An incomplete
  file with a known, unrelated package leaves the matching declaration available.

## Development

```sh
dotnet test GrpcSafety.Analyzers.slnx --configuration Release
```

## License

[MIT](https://github.com/danieloileinik/grpc-safety-analyzers/blob/main/LICENSE).
