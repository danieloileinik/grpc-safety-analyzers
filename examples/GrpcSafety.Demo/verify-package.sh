#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.."
scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT

analyzer=src/GrpcSafety.Analyzers/GrpcSafety.Analyzers.csproj
demo=examples/GrpcSafety.Demo/GrpcSafety.Demo.csproj
dotnet pack "$analyzer" --configuration Release --output "$scratch/feed" --nologo
version="$(dotnet msbuild "$analyzer" -getProperty:PackageVersion -nologo)"

dotnet restore "$demo" --packages "$scratch/packages" \
  --source "$scratch/feed" --source https://api.nuget.org/v3/index.json \
  -p:ArtifactsPath="$scratch/build" -p:AnalyzerPackageVersion="$version"

test -f "$scratch/packages/grpcsafety.analyzers/$version/analyzers/dotnet/cs/GrpcSafety.Analyzers.CodeFixes.dll"

build_demo() {
  dotnet build "$demo" --configuration Release --nologo --no-restore \
    -p:ArtifactsPath="$scratch/build" -p:AnalyzerPackageVersion="$version" "$@"
}

build_demo | tee "$scratch/warnings.log"
for rule in GRPC001 GRPC002 GRPC003 GRPC004 GRPC005 GRPC006; do
  if ! awk -v rule="$rule" 'index($0, "warning " rule ":") { found = 1 } END { exit !found }' "$scratch/warnings.log"; then
    printf 'Missing expected diagnostic %s\n' "$rule" >&2
    exit 1
  fi
done

build_demo -p:ShowFixedExamples=true | tee "$scratch/fixed.log"
if awk '/warning GRPC00[1-6]:/ { found = 1 } END { exit !found }' "$scratch/fixed.log"; then
  printf 'The corrected examples emitted a gRPC safety diagnostic\n' >&2
  exit 1
fi
