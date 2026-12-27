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
