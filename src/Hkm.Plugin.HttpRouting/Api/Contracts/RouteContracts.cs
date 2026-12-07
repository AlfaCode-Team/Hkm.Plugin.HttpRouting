using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Hkm.Plugin.Http.Api.Contracts;

namespace Hkm.Plugin.HttpRouting.Api.Contracts;

/// <summary>What a matched route runs.</summary>
public delegate Task RouteHandler(IHttpContext context);

/// <summary>
/// The kind of a path parameter, which decides what it will match.
/// </summary>
/// <remarks>
/// The same grammar as the PHP kernel's routes, for the same reason: a typed
/// placeholder makes "this segment is a number" a routing fact rather than a check
/// every handler has to remember. <see cref="Path"/> versus <see cref="Any"/> is the
/// one that matters — see its remarks.
/// </remarks>
public enum RouteParameterKind
{
    /// <summary>One segment, anything but a slash.</summary>
    Segment = 0,

    /// <summary>Digits only.</summary>
    Number,

    /// <summary>ASCII letters only.</summary>
    Alpha,

    /// <summary>Letters and digits.</summary>
    AlphaNumeric,

    /// <summary>Lower-case letters, digits and hyphens.</summary>
    Slug,

    /// <summary>A canonical 8-4-4-4-12 UUID.</summary>
    Uuid,

    /// <summary>
    /// Everything to the end, slashes included, with traversal refused.
    /// </summary>
    /// <remarks>
    /// USE THIS, NOT <see cref="Any"/>, for anything that reaches a filesystem or a
    /// storage port. The HTTP parser already refuses a <c>..</c> segment in a target,
    /// so this is the second of two independent checks rather than the only one —
    /// which is the point, because a route parameter is the value a handler
    /// concatenates onto a base directory.
    /// </remarks>
    Path,

    /// <summary>
    /// Everything to the end, with NO traversal guard.
    /// </summary>
    /// <remarks>
    /// Present for a route that genuinely wants an opaque remainder — a proxy prefix,
    /// a redirect catch-all. Never for a filename. The PHP kernel carries the same
    /// pair with the same warning.
    /// </remarks>
    Any,

    /// <summary>One of a fixed set of literal values.</summary>
    Enum,
}

/// <summary>One route, as compiled.</summary>
public sealed class RouteEntry
{
    /// <summary>The method, upper-case. Empty matches any method.</summary>
    public required string Method { get; init; }

    /// <summary>The pattern as declared, e.g. <c>/users/{id:num}</c>.</summary>
    public required string Pattern { get; init; }

    /// <summary>What to run.</summary>
    public required RouteHandler Handler { get; init; }

    /// <summary>
    /// The application-wide unique name, for URL generation. Empty when unnamed.
    /// </summary>
    /// <remarks>
    /// ONE FLAT NAMESPACE, including across hosts — the same decision the PHP kernel
    /// documents. Per-host names would force the URL generator to know which host it
    /// is generating for, and it deliberately holds no request state so that a
    /// background job can still build a link.
    /// </remarks>
    public string Name { get; init; } = string.Empty;

    /// <summary>The host this route answers on. Empty means every host.</summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>Filter aliases this route opts into, in order.</summary>
    public IReadOnlyList<string> Filters { get; init; } = Array.Empty<string>();

    /// <summary>A one-line description, for a route listing.</summary>
    public string Description { get; init; } = string.Empty;
}

/// <summary>The outcome of matching one request.</summary>
public readonly struct RouteMatch
{
    /// <summary>Was a route found?</summary>
    public bool Found => Route is not null;

    /// <summary>The matched route, or <c>null</c>.</summary>
    public RouteEntry? Route { get; init; }

    /// <summary>The captured path parameters. Empty when the route has none.</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; }

    /// <summary>
    /// The methods that WOULD have matched this path, when the path matched and the
    /// method did not.
    /// </summary>
    /// <remarks>
    /// Non-empty only when the table was asked to distinguish the two cases. Whether
    /// to answer 405 and reveal it, or 404 and say nothing, is the host's decision —
    /// a 405 confirms a path exists and hands a scanner free reconnaissance, which is
    /// why the PHP kernel defaults that flag off and so does this.
    /// </remarks>
    public IReadOnlyList<string> AllowedMethods { get; init; }

    /// <summary>The canonical path to redirect to, when trailing-slash handling asks for one.</summary>
    public string? RedirectTo { get; init; }

    // DECLARED BEFORE `None`, AND THE ORDER IS LOAD-BEARING. Static initialisers run
    // in declaration order, so with `None` first its initialiser read this property
    // before this line had run — and `RouteMatch.None.Parameters` was NULL at runtime.
    // Any caller reading the parameters of a no-match got a NullReferenceException
    // from a property the type's own initialiser had set to a non-null value.
    //
    // The compiler says so (CS8601, "possible null reference assignment") and it is
    // easy to read as a nullability-annotation quibble rather than as the bug it is.

    /// <summary>A shared empty parameter set, so a parameterless match allocates nothing.</summary>
    public static IReadOnlyDictionary<string, string> EmptyParameters { get; } =
        new Dictionary<string, string>(0, StringComparer.Ordinal);

    /// <summary>Nothing matched.</summary>
    public static RouteMatch None { get; } = new()
    {
        Parameters = EmptyParameters,
        AllowedMethods = Array.Empty<string>(),
    };
}

/// <summary>The compiled routes, matched per request.</summary>
public interface IRouteTable
{
    /// <summary>How many routes are compiled.</summary>
    int Count { get; }

    /// <summary>Every route, for a listing or a sitemap.</summary>
    IReadOnlyList<RouteEntry> Routes { get; }

    /// <summary>Match a request.</summary>
    RouteMatch Match(string method, string path, string host = "");

    /// <summary>Build the path for a named route.</summary>
    /// <remarks>
    /// Throws when a value does not satisfy its placeholder's type — AT THE CALL
    /// SITE, rather than returning a URL the matcher provably cannot match. The PHP
    /// kernel's <c>UrlGenerator</c> makes the same choice: a link that silently 404s
    /// is found by a user, and an exception is found by whoever wrote it.
    /// </remarks>
    string Url(string name, IReadOnlyDictionary<string, string>? parameters = null);
}

/// <summary>Where the matched route and its parameters live on the context.</summary>
public static class RoutingKeys
{
    /// <summary><see cref="RouteEntry"/>, once a route has matched.</summary>
    public const string Route = "route";

    /// <summary>The captured path parameters.</summary>
    public const string Parameters = "route.parameters";
}

/// <summary>Reading the route match off a context.</summary>
public static class RoutingExtensions
{
    /// <summary>The matched route, or <c>null</c> before routing has run.</summary>
    public static RouteEntry? Route(this IHttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Items.TryGetValue(RoutingKeys.Route, out var value) ? value as RouteEntry : null;
    }

    /// <summary>A captured path parameter, or <c>null</c>.</summary>
    public static string? RouteValue(this IHttpContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Items.TryGetValue(RoutingKeys.Parameters, out var value)
            || value is not IReadOnlyDictionary<string, string> parameters)
        {
            return null;
        }

        return parameters.TryGetValue(name, out var parameter) ? parameter : null;
    }
}
