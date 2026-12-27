using System.Collections.Immutable;
using System.Linq;

namespace GrpcSafety.Analyzers.Protobuf;

internal sealed class ProtoService(string name, ImmutableDictionary<string, ProtoMethod> methods)
{
    public string Name { get; } = name;
    public ImmutableDictionary<string, ProtoMethod> Methods { get; } = methods;

    public bool HasSameContract(ProtoService other) =>
        Name == other.Name
        && Methods.Count == other.Methods.Count
        && Methods.All(method =>
            other.Methods.TryGetValue(method.Key, out var match) && method.Value.Equals(match)
        );
}
