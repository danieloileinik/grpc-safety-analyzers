## Release 0.1.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
GRPC001 | GrpcSafety | Warning | gRPC call has no deadline
GRPC002 | GrpcSafety | Warning | gRPC call does not inherit the parent deadline
GRPC003 | GrpcSafety | Warning | gRPC retries may be unsafe
GRPC004 | GrpcSafety | Warning | gRPC retries have no overall deadline

## Release 0.2.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
GRPC005 | GrpcSafety | Warning | gRPC call does not propagate parent cancellation
GRPC006 | GrpcSafety | Warning | gRPC deadline has an invalid DateTime.Kind

## Release 1.0.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
GRPC007 | GrpcSafety | Warning | Updated gRPC call options are discarded
GRPC008 | GrpcSafety | Warning | gRPC deadline has already expired
GRPC009 | GrpcSafety | Warning | Shifted parent deadline may be rejected
GRPC010 | GrpcSafety | Warning | gRPC method selector matches no RPC
GRPC011 | GrpcSafety | Warning | gRPC attempts exceed the channel limit
GRPC012 | GrpcSafety | Warning | gRPC deadline is computed once and reused
GRPC013 | GrpcSafety | Warning | Blocking gRPC call in an async function
GRPC014 | GrpcSafety | Info | Child gRPC deadline ignores the parent deadline
GRPC015 | GrpcSafety | Info | gRPC client setup is not analyzed
GRPC016 | GrpcSafety | Warning | gRPC rejects the retry configuration
GRPC017 | GrpcSafety | Warning | gRPC method configuration has no names
GRPC018 | GrpcSafety | Warning | Cancellation handler never catches gRPC errors
GRPC019 | GrpcSafety | Info | RPC cancellation is not forwarded
GRPC020 | GrpcSafety | Warning | Streaming gRPC call is not disposed
GRPC021 | GrpcSafety | Warning | Client stream is never completed
