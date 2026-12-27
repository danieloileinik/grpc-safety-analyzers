using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using GrpcSafety.Analyzers.Analysis;

namespace GrpcSafety.Analyzers.Protobuf;

internal sealed class ProtoParser
{
    private readonly CancellationToken _cancellationToken;
    private readonly ImmutableArray<string> _tokens;
    private int _position;
    private bool _supportsVisibility;

    private ProtoParser(ImmutableArray<string> tokens, CancellationToken cancellationToken)
    {
        _tokens = tokens;
        _cancellationToken = cancellationToken;
    }

    private string Current => _position < _tokens.Length ? _tokens[_position] : string.Empty;

    public static ProtoFile Parse(string source, CancellationToken cancellationToken = default)
    {
        var (tokens, isComplete) = ProtoLexer.Tokenize(source, cancellationToken);
        var parser = new ProtoParser(tokens, cancellationToken);

        return isComplete ? parser.ReadFile() : parser.Incomplete(null);
    }

    private bool Take(string value)
    {
        if (Current != value)
            return false;
        _position++;
        return true;
    }

    private string? Identifier()
    {
        if (!ProtoLexer.IsIdentifier(Current))
            return null;
        return _tokens[_position++];
    }

    private string? QualifiedName()
    {
        var absolute = Take(".");
        var name = Identifier();
        if (name is null)
            return null;
        while (Take("."))
        {
            var segment = Identifier();
            if (segment is null)
                return null;
            name += "." + segment;
        }

        return absolute ? "." + name : name;
    }

    // A known package limits the effect of an unreadable file to that package.
    private ProtoFile Incomplete(string? package)
    {
        for (_position = 0; package is null && _position < _tokens.Length; _position++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var start = _position;
            if (
                (start == 0 || _tokens[start - 1] is ";" or "}")
                && Take("package")
                && Current != "."
                && QualifiedName() is { } name
                && Current == ";"
            )
                package = name;
            else
                _position = start;
        }

        return new ProtoFile(false, package, []);
    }

    private ProtoFile ReadFile()
    {
        string? package = null;
        string? csharpNamespace = null;
        var languageSeen = false;
        var services = ImmutableArray.CreateBuilder<ProtoService>();
        HashSet<string> names = [with(StringComparer.Ordinal)];
        while (_position < _tokens.Length)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (Take(";"))
                continue;
            if (Current is "syntax" or "edition")
            {
                if (languageSeen || !ReadLanguage())
                    return Incomplete(package);
                languageSeen = true;
            }
            else if (Take("package"))
            {
                var value = QualifiedName();
                if (
                    package is not null
                    || value is null
                    || value.StartsWith(".", StringComparison.Ordinal)
                    || !Take(";")
                )
                    return ProtoFile.Unknown;
                package = value;
            }
            else if (Take("service"))
            {
                var service = ReadService();
                if (service is null || !names.Add(service.Name))
                    return Incomplete(package);
                services.Add(service);
            }
            else if (Current is "message" or "enum" or "extend" or "local" or "export")
            {
                if (Current is "local" or "export")
                {
                    if (!_supportsVisibility)
                        return Incomplete(package);
                    _position++;
                    if (Current is not ("message" or "enum"))
                        return Incomplete(package);
                }

                _position++;
                if (QualifiedName() is null || !Take("{") || !SkipBlock())
                    return Incomplete(package);
            }
            else if (Take("option") || Take("import"))
            {
                if (Take("csharp_namespace"))
                {
                    if (
                        csharpNamespace is not null
                        || !Take("=")
                        || Current.Length < 2
                        || Current[0] is not ('"' or '\'')
                    )
                        return Incomplete(package);

                    csharpNamespace = Current.Substring(1, Current.Length - 2);
                    _position++;
                    if (!Take(";"))
                        return Incomplete(package);
                }
                else if (!SkipStatement())
                    return Incomplete(package);
            }
            else
            {
                return Incomplete(package);
            }
        }

        return new ProtoFile(
            true,
            package ?? string.Empty,
            services.ToImmutable(),
            csharpNamespace
        );
    }

    private bool ReadLanguage()
    {
        var edition = Take("edition");
        if (!edition)
            Take("syntax");
        if (!Take("="))
            return false;

        var supported = edition
            ? Current is "\"2023\"" or "\"2024\"" or "'2023'" or "'2024'"
            : Current is "\"proto2\"" or "\"proto3\"" or "'proto2'" or "'proto3'";
        if (!supported)
            return false;

        _supportsVisibility = edition && Current is "\"2024\"" or "'2024'";
        _position++;
        return Take(";");
    }

    private ProtoService? ReadService()
    {
        var name = Identifier();
        if (name is null || !Take("{"))
            return null;
        var methods = ImmutableDictionary.CreateBuilder<string, ProtoMethod>(
            StringComparer.Ordinal
        );
        while (!Take("}"))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (Take(";"))
                continue;
            if (Take("option"))
            {
                // Service options cannot change the idempotency declared by a method.
                if (!SkipStatement())
                    return null;
                continue;
            }

            if (!Take("rpc"))
                return null;
            var method = Identifier();
            if (
                method is null
                || !Take("(")
                || MessageType(out var clientStreaming) is not { } request
                || !Take(")")
                || !Take("returns")
                || !Take("(")
                || MessageType(out var serverStreaming) is not { } response
                || !Take(")")
                || methods.ContainsKey(method)
            )
                return null;

            ProtectionState? state = null;
            if (!Take(";"))
            {
                if (!Take("{"))
                    return null;
                var seen = false;
                while (!Take("}"))
                {
                    if (Take(";"))
                        continue;
                    var start = _position;
                    if (!Take("option") || !SkipStatement())
                        return null;
                    if (_tokens[start + 1] != "idempotency_level")
                        continue;
                    var recognized = _position - start == 5 && _tokens[start + 2] == "=";
                    if (!recognized || seen)
                    {
                        state = ProtectionState.Unknown;
                        continue;
                    }

                    seen = true;
                    var option = _tokens[start + 3] switch
                    {
                        "IDEMPOTENT" or "NO_SIDE_EFFECTS" => ProtectionState.Protected,
                        "IDEMPOTENCY_UNKNOWN" => ProtectionState.Unprotected,
                        _ => ProtectionState.Unknown,
                    };
                    state = state is ProtectionState.Unknown ? state : option;
                }
            }

            methods.Add(
                method,
                new ProtoMethod(request, response, clientStreaming, serverStreaming, state)
            );
        }

        return new ProtoService(name, methods.ToImmutable());
    }

    private string? MessageType(out bool streaming)
    {
        streaming = Take("stream");
        var type = QualifiedName();
        return type?.Substring(type.LastIndexOf('.') + 1);
    }

    private bool SkipBlock()
    {
        var depth = 1;
        while (_position < _tokens.Length)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var token = _tokens[_position++];
            if (token == "{" && ++depth > 256)
                return false;
            if (token == "}" && --depth == 0)
                return true;
        }

        return false;
    }

    private bool SkipStatement()
    {
        var delimiters = new Stack<string>();
        while (_position < _tokens.Length)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var token = _tokens[_position++];
            if (token == ";" && delimiters.Count == 0)
                return true;
            if (token is "{" or "(" or "[")
            {
                if (delimiters.Count >= 256)
                    return false;
                delimiters.Push(token);
            }
            else if (token is "}" or ")" or "]")
            {
                if (delimiters.Count == 0)
                    return false;
                var expected = token switch
                {
                    "}" => "{",
                    ")" => "(",
                    _ => "[",
                };
                if (delimiters.Pop() != expected)
                    return false;
            }
        }

        return false;
    }
}
