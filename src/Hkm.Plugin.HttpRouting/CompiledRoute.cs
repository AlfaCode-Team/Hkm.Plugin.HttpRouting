using System;
using System.Collections.Generic;
using System.Text;
using Hkm.Plugin.HttpRouting.Api.Contracts;

namespace Hkm.Plugin.HttpRouting;

/// <summary>
/// One route's pattern, compiled into a segment plan.
/// </summary>
/// <remarks>
/// <para>
/// NO REGULAR EXPRESSION, ANYWHERE. A pattern compiles to an array of segments, each
/// either a literal to compare or a parameter with a validator, and matching walks
/// the request path once comparing spans. That is faster than a compiled regex for
/// this shape of work, and — the part that matters more — it is unconditionally
/// LINEAR in the length of the path. A regex built from a user-editable pattern is
/// how a routing table acquires a catastrophic-backtracking case, and the request
/// path is attacker-controlled.
/// </para>
/// <para>
/// MATCHING ALLOCATES NOTHING UNTIL IT SUCCEEDS. The dictionary of captured values is
/// created only once every segment has matched, so a path that falls through twenty
/// candidate routes allocates nothing for the nineteen misses.
/// </para>
/// </remarks>
internal sealed class CompiledRoute
{
    private readonly Segment[] _segments;
    private readonly bool _hasCatchAll;

    private CompiledRoute(RouteEntry entry, Segment[] segments, string? staticPath)
    {
        Entry = entry;
        _segments = segments;
        StaticPath = staticPath;
        _hasCatchAll = segments.Length > 0 && segments[^1].IsCatchAll;

        // A longer pattern is more specific, and a catch-all is the least specific
        // thing there is — so it sorts last however many segments precede it.
        Specificity = (segments.Length * 2) - (_hasCatchAll ? 1000 : 0);
    }

    public RouteEntry Entry { get; }

    /// <summary>The literal path, when the pattern has no parameters.</summary>
    public string? StaticPath { get; }

    public bool IsStatic => StaticPath is not null;

    public string Pattern => Entry.Pattern;

    /// <summary>Sort key: higher is tried first.</summary>
    public int Specificity { get; }

    /// <summary>Parse a pattern. Throws on anything that could never match.</summary>
    public static CompiledRoute Compile(RouteEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var pattern = entry.Pattern;

        if (pattern.Length == 0 || pattern[0] != '/')
        {
            // FAILS AT STARTUP, NOT AT REQUEST TIME. A pattern that does not begin
            // with a slash can never match any path, so the route is a permanent,
            // silent 404 — and the PHP kernel added the same boot check for the same
            // reason. An exception here names the pattern; a 404 names nothing.
            throw new ArgumentException(
                $"The route pattern \"{pattern}\" does not start with '/', so it could never match a "
                + "request path.",
                nameof(entry));
        }

        var parts = pattern.Split('/', StringSplitOptions.None);
        var segments = new List<Segment>(parts.Length);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var parameterised = false;

        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];

            if (part.Length == 0)
            {
                // A trailing slash in the pattern, or "//". The table normalises a
                // trailing slash on the request, so a pattern should not carry one.
                if (i == parts.Length - 1)
                {
                    continue;
                }

                throw new ArgumentException(
                    $"The route pattern \"{pattern}\" has an empty segment.", nameof(entry));
            }

            if (part[0] != '{' || part[^1] != '}')
            {
                segments.Add(Segment.OfLiteral(part));
                continue;
            }

            parameterised = true;
            var inner = part[1..^1];
            var optional = inner.EndsWith('?');

            if (optional)
            {
                inner = inner[..^1];
            }

            var colon = inner.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? inner : inner[..colon];
            var typeSpec = colon < 0 ? string.Empty : inner[(colon + 1)..];

            if (name.Length == 0)
            {
                throw new ArgumentException(
                    $"The route pattern \"{pattern}\" has a parameter with no name.", nameof(entry));
            }

            if (!names.Add(name))
            {
                // A DUPLICATE NAME IS A STARTUP FAILURE. Two captures with one name
                // means the second silently overwrites the first, so the handler reads
                // a value from a position it did not expect.
                throw new ArgumentException(
                    $"The route pattern \"{pattern}\" uses the parameter name \"{name}\" more than once.",
                    nameof(entry));
            }

            segments.Add(Segment.Parameter(name, ParseKind(typeSpec, pattern, out var enumValues), optional, enumValues));
        }

        for (var i = 0; i < segments.Count - 1; i++)
        {
            if (segments[i].IsCatchAll)
            {
                throw new ArgumentException(
                    $"The route pattern \"{pattern}\" has a catch-all parameter that is not last. "
                    + "A catch-all consumes the rest of the path, so nothing after it can ever match.",
                    nameof(entry));
            }
        }

        var array = segments.ToArray();
        var staticPath = parameterised ? null : Canonical(array);
        return new CompiledRoute(entry, array, staticPath);
    }

    private static string Canonical(Segment[] segments)
    {
        if (segments.Length == 0)
        {
            return "/";
        }

        var builder = new StringBuilder(32);

        foreach (var segment in segments)
        {
            builder.Append('/').Append(segment.Literal);
        }

        return builder.ToString();
    }

    private static RouteParameterKind ParseKind(string spec, string pattern, out string[]? enumValues)
    {
        enumValues = null;

        if (spec.Length == 0)
        {
            return RouteParameterKind.Segment;
        }

        if (spec.StartsWith("enum(", StringComparison.Ordinal) && spec.EndsWith(')'))
        {
            // Members are compared as literals, never compiled into a pattern, so
            // nothing in a manifest can inject matching behaviour.
            enumValues = spec[5..^1].Split('|', StringSplitOptions.RemoveEmptyEntries);

            if (enumValues.Length == 0)
            {
                throw new ArgumentException(
                    $"The route pattern \"{pattern}\" declares an enum parameter with no members.");
            }

            return RouteParameterKind.Enum;
        }

        return spec switch
        {
            "num" or "int" => RouteParameterKind.Number,
            "alpha" => RouteParameterKind.Alpha,
            "alphanum" => RouteParameterKind.AlphaNumeric,
            "slug" => RouteParameterKind.Slug,
            "uuid" => RouteParameterKind.Uuid,
            "segment" => RouteParameterKind.Segment,
            "path" => RouteParameterKind.Path,
            "any" => RouteParameterKind.Any,

            // AN UNKNOWN TYPE FAILS THE BOOT rather than falling back to "segment". A
            // typo like {id:number} would otherwise compile to a looser route than
            // the author wrote, and nothing would ever say so.
            _ => throw new ArgumentException(
                $"The route pattern \"{pattern}\" uses the unknown parameter type \"{spec}\". "
                + "The types are: num, alpha, alphanum, slug, uuid, segment, path, any, enum(a|b)."),
        };
    }

    /// <summary>Does this route match the path, and what did it capture?</summary>
    public bool TryMatch(string path, out Dictionary<string, string>? parameters)
    {
        parameters = null;

        var position = 1; // past the leading '/'
        var index = 0;

        if (path.Length == 0 || path[0] != '/')
        {
            return false;
        }

        while (index < _segments.Length)
        {
            var segment = _segments[index];

            if (segment.IsCatchAll)
            {
                var rest = position >= path.Length ? string.Empty : path[position..];

                if (rest.Length == 0 && !segment.Optional)
                {
                    return false;
                }

                if (!segment.Accepts(rest))
                {
                    return false;
                }

                (parameters ??= New())[segment.Name!] = rest;
                return true;
            }

            if (position > path.Length)
            {
                return AllRemainingOptional(index);
            }

            var slash = path.IndexOf('/', position);
            var end = slash < 0 ? path.Length : slash;
            var span = path.AsSpan(position, end - position);

            if (span.Length == 0 && position >= path.Length)
            {
                return AllRemainingOptional(index);
            }

            if (segment.IsLiteral)
            {
                if (!span.Equals(segment.Literal, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            else
            {
                if (span.Length == 0)
                {
                    if (!segment.Optional)
                    {
                        return false;
                    }

                    (parameters ??= New())[segment.Name!] = string.Empty;
                    position = end + 1;
                    index++;
                    continue;
                }

                if (!segment.Accepts(span))
                {
                    return false;
                }

                (parameters ??= New())[segment.Name!] = span.ToString();
            }

            position = end + 1;
            index++;
        }

        // Every pattern segment matched. The path must be exhausted too, or
        // /users/7/extra would match /users/{id}.
        return position > path.Length;
    }

    private bool AllRemainingOptional(int from)
    {
        for (var i = from; i < _segments.Length; i++)
        {
            if (!_segments[i].Optional)
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, string> New() => new(4, StringComparer.Ordinal);

    /// <summary>Build this route's path from values, validating each one.</summary>
    public string BuildUrl(IReadOnlyDictionary<string, string>? values)
    {
        if (IsStatic)
        {
            return StaticPath!;
        }

        var builder = new StringBuilder(32);

        foreach (var segment in _segments)
        {
            if (segment.IsLiteral)
            {
                builder.Append('/').Append(segment.Literal);
                continue;
            }

            var name = segment.Name!;

            if (values is null || !values.TryGetValue(name, out var value) || value.Length == 0)
            {
                if (segment.Optional)
                {
                    continue;
                }

                throw new ArgumentException(
                    $"Building the route \"{Entry.Name}\" ({Pattern}) needs a value for \"{name}\".",
                    nameof(values));
            }

            if (!segment.Accepts(value))
            {
                // THROWN HERE, AT THE CALL SITE, rather than returning a URL the
                // matcher provably cannot match. A link that 404s is found by a user
                // in production; an exception is found by whoever wrote the call.
                throw new ArgumentException(
                    $"The value \"{value}\" does not satisfy the {segment.Kind} parameter \"{name}\" "
                    + $"of the route \"{Entry.Name}\" ({Pattern}), so the URL it produced could never "
                    + "be matched by that route.",
                    nameof(values));
            }

            builder.Append('/').Append(Uri.EscapeDataString(value).Replace("%2F", "/", StringComparison.Ordinal));
        }

        return builder.Length == 0 ? "/" : builder.ToString();
    }

    /// <summary>One segment of a pattern: a literal, or a validated parameter.</summary>
    private readonly struct Segment
    {
        private Segment(string? literal, string? name, RouteParameterKind kind, bool optional, string[]? enumValues)
        {
            Literal = literal;
            Name = name;
            Kind = kind;
            Optional = optional;
            EnumValues = enumValues;
        }

        public string? Literal { get; }

        public string? Name { get; }

        public RouteParameterKind Kind { get; }

        public bool Optional { get; }

        public string[]? EnumValues { get; }

        public bool IsLiteral => Literal is not null;

        public bool IsCatchAll => !IsLiteral && Kind is RouteParameterKind.Path or RouteParameterKind.Any;

        public static Segment OfLiteral(string value) => new(value, null, RouteParameterKind.Segment, false, null);

        public static Segment Parameter(string name, RouteParameterKind kind, bool optional, string[]? enumValues) =>
            new(null, name, kind, optional, enumValues);

        /// <summary>Does a captured value satisfy this parameter's type?</summary>
        public bool Accepts(ReadOnlySpan<char> value)
        {
            switch (Kind)
            {
                case RouteParameterKind.Segment:
                    return value.IndexOf('/') < 0;

                case RouteParameterKind.Number:
                    if (value.Length == 0)
                    {
                        return false;
                    }

                    foreach (var c in value)
                    {
                        if (c is < '0' or > '9')
                        {
                            return false;
                        }
                    }

                    return true;

                case RouteParameterKind.Alpha:
                    if (value.Length == 0)
                    {
                        return false;
                    }

                    foreach (var c in value)
                    {
                        if (c is not (>= 'a' and <= 'z') and not (>= 'A' and <= 'Z'))
                        {
                            return false;
                        }
                    }

                    return true;

                case RouteParameterKind.AlphaNumeric:
                    if (value.Length == 0)
                    {
                        return false;
                    }

                    foreach (var c in value)
                    {
                        if (c is not (>= 'a' and <= 'z') and not (>= 'A' and <= 'Z') and not (>= '0' and <= '9'))
                        {
                            return false;
                        }
                    }

                    return true;

                case RouteParameterKind.Slug:
                    if (value.Length == 0)
                    {
                        return false;
                    }

                    foreach (var c in value)
                    {
                        if (c is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '-')
                        {
                            return false;
                        }
                    }

                    return true;

                case RouteParameterKind.Uuid:
                    return Guid.TryParseExact(value, "D", out _);

                case RouteParameterKind.Path:
                    // CROSSES SLASHES, BUT REFUSES A TRAVERSAL. This is the type to
                    // use for anything that reaches a filesystem; the HTTP parser has
                    // already rejected a ".." in the target, so this is the second of
                    // two independent checks rather than the only one.
                    if (value.IndexOf('\\') >= 0 || value.IndexOf('\0') >= 0)
                    {
                        return false;
                    }

                    return !HasDotSegment(value);

                case RouteParameterKind.Any:
                    return true;

                case RouteParameterKind.Enum:
                    foreach (var allowed in EnumValues!)
                    {
                        if (value.Equals(allowed, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    return false;

                default:
                    return false;
            }
        }

        private static bool HasDotSegment(ReadOnlySpan<char> value)
        {
            var start = 0;

            while (start <= value.Length)
            {
                var slash = value[start..].IndexOf('/');
                var end = slash < 0 ? value.Length : start + slash;
                var length = end - start;

                if ((length == 2 && value[start] == '.' && value[start + 1] == '.')
                    || (length == 1 && value[start] == '.'))
                {
                    return true;
                }

                if (slash < 0)
                {
                    return false;
                }

                start = end + 1;
            }

            return false;
        }
    }
}
