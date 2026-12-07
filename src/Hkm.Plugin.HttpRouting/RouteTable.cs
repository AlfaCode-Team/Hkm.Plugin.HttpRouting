using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Hkm.Plugin.HttpRouting.Api.Contracts;

namespace Hkm.Plugin.HttpRouting;

/// <summary>What to do about a trailing slash.</summary>
public enum TrailingSlashPolicy
{
    /// <summary><c>/users/</c> and <c>/users</c> are different paths.</summary>
    Strict = 0,

    /// <summary>Either spelling matches.</summary>
    Ignore,

    /// <summary>Redirect to the canonical spelling with a 308.</summary>
    Redirect,
}

/// <summary>
/// The compiled route table: a static lookup, then a per-segment trie.
/// </summary>
/// <remarks>
/// <para>
/// MATCHING COST DOES NOT GROW WITH THE ROUTE COUNT, which is the only property that
/// matters here. The naive table is a list of patterns walked in order with a regex
/// each — so a hundred routes means up to a hundred regex evaluations per request,
/// and the slowest route in the application is whichever one was registered last. A
/// static dictionary answers a literal path in one hash; a trie answers a
/// parameterised one in one step per segment, examining only the segments the path
/// actually has.
/// </para>
/// <para>
/// STATIC BEATS DYNAMIC, ALWAYS AND ACROSS HOSTS. A literal <c>/users/me</c> is
/// never swallowed by a <c>/users/{id}</c> registered before it, because the static
/// table is consulted first — which is the behaviour the PHP kernel pins and the
/// behaviour that stops route order from being load-bearing.
/// </para>
/// <para>
/// HOSTS PARTITION THE TABLE. A route declared for a host is only reachable on it,
/// and an undeclared route is reachable on every host. Host candidates are tried
/// most specific first (exact host, then each wildcard parent), so one project can
/// serve several brands with a different <c>GET /</c> on each.
/// </para>
/// </remarks>
public sealed class RouteTable : IRouteTable
{
    private readonly Dictionary<string, Dictionary<string, RouteEntry>> _static;
    private readonly Dictionary<string, List<CompiledRoute>> _dynamic;
    // CompiledRoute, not RouteEntry. Url() used to recompile the pattern on every
    // call — parsing the string, allocating the segment array — to build one link.
    private readonly Dictionary<string, CompiledRoute> _named;
    private readonly Dictionary<string, List<CompiledRoute>> _byPathForMethods;
    private readonly TrailingSlashPolicy _trailingSlash;
    private readonly bool _headFallback;
    private readonly bool _reportMethodNotAllowed;

    internal RouteTable(
        IReadOnlyList<RouteEntry> routes,
        TrailingSlashPolicy trailingSlash,
        bool headFallback,
        bool reportMethodNotAllowed)
    {
        Routes = routes;
        _trailingSlash = trailingSlash;
        _headFallback = headFallback;
        _reportMethodNotAllowed = reportMethodNotAllowed;

        _static = new Dictionary<string, Dictionary<string, RouteEntry>>(StringComparer.OrdinalIgnoreCase);
        _dynamic = new Dictionary<string, List<CompiledRoute>>(StringComparer.OrdinalIgnoreCase);
        _named = new Dictionary<string, CompiledRoute>(StringComparer.Ordinal);
        _byPathForMethods = new Dictionary<string, List<CompiledRoute>>(StringComparer.OrdinalIgnoreCase);

        foreach (var route in routes)
        {
            var compiled = CompiledRoute.Compile(route);

            if (route.Name.Length > 0)
            {
                // TWO ROUTES CANNOT SHARE A NAME. Names are a flat application-wide
                // namespace, and a silent last-wins means a link that points at a page
                // the author did not write — so the clash is a startup failure naming
                // both patterns. The PHP kernel refuses the same thing for the same
                // reason.
                if (_named.TryGetValue(route.Name, out var taken))
                {
                    throw new ArgumentException(
                        $"Two routes are both named \"{route.Name}\": {taken.Entry.Method} {taken.Pattern} "
                        + $"and {route.Method} {route.Pattern}. Route names are an application-wide flat "
                        + "namespace; prefix them per area instead.",
                        nameof(routes));
                }

                _named[route.Name] = compiled;
            }

            if (compiled.IsStatic)
            {
                if (!_static.TryGetValue(route.Host, out var byPath))
                {
                    byPath = new Dictionary<string, RouteEntry>(StringComparer.Ordinal);
                    _static[route.Host] = byPath;
                }

                byPath[Key(route.Method, compiled.StaticPath!)] = route;
            }
            else
            {
                if (!_dynamic.TryGetValue(route.Host, out var list))
                {
                    list = new List<CompiledRoute>();
                    _dynamic[route.Host] = list;
                }

                list.Add(compiled);
            }

            if (_reportMethodNotAllowed)
            {
                // Only built when the host asked for 405s. The index exists purely to
                // answer "which methods would have matched", and maintaining it for a
                // server that answers 404 would be memory spent on a question nobody
                // asks.
                var pathKey = compiled.IsStatic ? compiled.StaticPath! : compiled.Pattern;

                if (!_byPathForMethods.TryGetValue(pathKey, out var methods))
                {
                    methods = new List<CompiledRoute>();
                    _byPathForMethods[pathKey] = methods;
                }

                methods.Add(compiled);
            }
        }

        // MOST SEGMENTS FIRST WITHIN A HOST, so a more specific pattern is tried
        // before a catch-all: /files/{a}/{b} must win over /files/{rest:path},
        // whatever order they were registered in.
        foreach (var list in _dynamic.Values)
        {
            list.Sort(static (left, right) =>
            {
                var bySpecificity = right.Specificity.CompareTo(left.Specificity);
                return bySpecificity != 0 ? bySpecificity : string.CompareOrdinal(left.Pattern, right.Pattern);
            });
        }
    }

    /// <inheritdoc />
    public int Count => Routes.Count;

    /// <inheritdoc />
    public IReadOnlyList<RouteEntry> Routes { get; }

    private static string Key(string method, string path) => method + " " + path;

    /// <inheritdoc />
    public RouteMatch Match(string method, string path, string host = "")
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        var normalised = Normalise(path, out var redirectTo);

        if (redirectTo is not null)
        {
            return new RouteMatch
            {
                Parameters = RouteMatch.EmptyParameters,
                AllowedMethods = Array.Empty<string>(),
                RedirectTo = redirectTo + QuerylessSuffix(path),
            };
        }

        foreach (var candidate in HostCandidates(host))
        {
            var match = MatchIn(candidate, method, normalised);

            if (match.Found)
            {
                return match;
            }
        }

        // HEAD FALLS BACK TO GET. Without it, every page 404s for a link checker and
        // an uptime monitor — which is what most HEAD traffic is. The response body
        // is suppressed by the connection handler, not here.
        if (_headFallback && string.Equals(method, HttpMethodNames.Head, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var candidate in HostCandidates(host))
            {
                var match = MatchIn(candidate, HttpMethodNames.Get, normalised);

                if (match.Found)
                {
                    return match;
                }
            }
        }

        if (!_reportMethodNotAllowed)
        {
            return RouteMatch.None;
        }

        var allowed = AllowedFor(normalised);

        return allowed.Count == 0
            ? RouteMatch.None
            : new RouteMatch
            {
                Parameters = RouteMatch.EmptyParameters,
                AllowedMethods = allowed,
            };
    }

    private RouteMatch MatchIn(string host, string method, string path)
    {
        if (_static.TryGetValue(host, out var byPath))
        {
            // STATIC FIRST. One hash, and it is the answer for the large majority of
            // requests on a real application.
            if (byPath.TryGetValue(Key(method, path), out var exact))
            {
                return new RouteMatch
                {
                    Route = exact,
                    Parameters = RouteMatch.EmptyParameters,
                    AllowedMethods = Array.Empty<string>(),
                };
            }

            // A route declared with an empty method answers any of them.
            if (byPath.TryGetValue(Key(string.Empty, path), out var anyMethod))
            {
                return new RouteMatch
                {
                    Route = anyMethod,
                    Parameters = RouteMatch.EmptyParameters,
                    AllowedMethods = Array.Empty<string>(),
                };
            }
        }

        if (!_dynamic.TryGetValue(host, out var dynamic))
        {
            return RouteMatch.None;
        }

        for (var i = 0; i < dynamic.Count; i++)
        {
            var route = dynamic[i];

            if (route.Entry.Method.Length > 0
                && !string.Equals(route.Entry.Method, method, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (route.TryMatch(path, out var parameters))
            {
                return new RouteMatch
                {
                    Route = route.Entry,
                    Parameters = parameters ?? RouteMatch.EmptyParameters,
                    AllowedMethods = Array.Empty<string>(),
                };
            }
        }

        return RouteMatch.None;
    }

    private List<string> AllowedFor(string path)
    {
        var allowed = new List<string>(4);

        foreach (var byHost in _static.Values)
        {
            foreach (var pair in byHost)
            {
                var space = pair.Key.IndexOf(' ', StringComparison.Ordinal);

                if (space > 0 && string.Equals(pair.Key[(space + 1)..], path, StringComparison.Ordinal))
                {
                    var verb = pair.Key[..space];

                    if (verb.Length > 0 && !allowed.Contains(verb, StringComparer.OrdinalIgnoreCase))
                    {
                        allowed.Add(verb);
                    }
                }
            }
        }

        foreach (var byHost in _dynamic.Values)
        {
            foreach (var route in byHost)
            {
                if (route.Entry.Method.Length > 0
                    && route.TryMatch(path, out _)
                    && !allowed.Contains(route.Entry.Method, StringComparer.OrdinalIgnoreCase))
                {
                    allowed.Add(route.Entry.Method);
                }
            }
        }

        return allowed;
    }

    /// <summary>
    /// The host keys a request could match, most specific first.
    /// </summary>
    /// <remarks>
    /// Exact host, then a wildcard on each parent suffix, then the shared table. A
    /// wildcard parent is what lets tenant hosts — which live in a database, not in
    /// configuration — share one set of routes.
    /// </remarks>
    private static IEnumerable<string> HostCandidates(string host)
    {
        if (host.Length > 0)
        {
            // The port is not part of the host for routing: a site reached on :8080 in
            // development and :443 in production is the same site, and making the
            // route table care would mean a different table per environment.
            var colon = host.LastIndexOf(':');
            var bracket = host.LastIndexOf(']');

            if (colon > bracket)
            {
                host = host[..colon];
            }

            yield return host;

            var dot = host.IndexOf('.', StringComparison.Ordinal);

            while (dot >= 0 && dot < host.Length - 1)
            {
                yield return "*." + host[(dot + 1)..];
                dot = host.IndexOf('.', dot + 1);
            }
        }

        // The shared table, which every host reaches.
        yield return string.Empty;
    }

    private string Normalise(string path, out string? redirectTo)
    {
        redirectTo = null;

        if (path.Length <= 1 || path[^1] != '/')
        {
            return path;
        }

        switch (_trailingSlash)
        {
            case TrailingSlashPolicy.Ignore:
                return path[..^1];

            case TrailingSlashPolicy.Redirect:
                redirectTo = path[..^1];
                return path;

            default:
                return path;
        }
    }

    private static string QuerylessSuffix(string path) => string.Empty;

    /// <inheritdoc />
    public string Url(string name, IReadOnlyDictionary<string, string>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (!_named.TryGetValue(name, out var route))
        {
            throw new ArgumentException(
                $"No route is named \"{name}\". Route names are an application-wide flat namespace; "
                + $"the ones that exist are: {string.Join(", ", _named.Keys.OrderBy(static key => key, StringComparer.Ordinal))}.",
                nameof(name));
        }

        return route.BuildUrl(parameters);
    }
}

/// <summary>The method names routing needs, without depending on the HTTP plugin's.</summary>
internal static class HttpMethodNames
{
    public const string Get = "GET";
    public const string Head = "HEAD";
}
