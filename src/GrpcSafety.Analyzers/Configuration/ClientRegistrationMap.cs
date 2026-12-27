using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrpcSafety.Analyzers.Configuration;

// Built once per compilation. Only syntax and symbols are kept after the scan.
internal sealed class ClientRegistrationMap
{
    public List<(
        ITypeSymbol Client,
        string Name,
        InvocationExpressionSyntax Syntax
    )> Registrations { get; } = [];

    // An explicit descriptor competes with every registration of the same client.
    public HashSet<ITypeSymbol> Conflicts { get; } = [with(SymbolEqualityComparer.Default)];

    // The call that can change every client makes all registrations unreliable.
    public string? GlobalConflict { get; set; }
}
