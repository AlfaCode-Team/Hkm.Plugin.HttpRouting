using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Contracts;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.HttpRouting.Api.Contracts;

namespace Hkm.Plugin.HttpRouting;

/// <summary>
/// <c>http.routing</c> — matching a method and a path to a handler.
/// </summary>
/// <remarks>
/// ONE THING, and specifically NOT dispatch: it finds the route and puts it on the
/// context. What runs the handler is the middleware below, and what turns a route
/// into a kernel action is a different plugin again (<c>http.actions</c>) — so an
/// application can route to a plain delegate without the action bridge, or dispatch
/// actions without routing.
/// </remarks>
public sealed class Module : ModuleBase
{
    /// <inheritdoc />
    public override string Solves => "http.routing";

    /// <inheritdoc />
    public override IReadOnlyList<string> Requires => ["http.protocol"];

    /// <inheritdoc />
    public override IReadOnlyList<Type> Exposes => [];

    /// <inheritdoc />
    public override void Register(ModuleContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);
    }
}

/// <summary>
/// Declares routes, then compiles them once.
/// </summary>
/// <remarks>
/// SEPARATE FROM THE TABLE, because declaring and matching have opposite
/// requirements: declaration is mutable and happens at startup, matching is read-only
/// and happens per request on many threads. A table that could still be added to
/// would need a lock on the matching path, which is the one path that must not have
/// one.
/// </remarks>
public sealed class RouteBuilder
{
    private readonly List<RouteEntry> _routes = new();
    private string _prefix = string.Empty;
    private string _host = string.Empty;
    private string _namePrefix = string.Empty;
    private List<string> _filters = new();

    /// <summary>Trailing-slash handling. Default strict.</summary>
    public TrailingSlashPolicy TrailingSlash { get; set; } = TrailingSlashPolicy.Strict;

    /// <summary>Serve a HEAD with no route of its own from the GET route. Default true.</summary>
    public bool HeadFallback { get; set; } = true;

    /// <summary>
    /// Answer 405 with an <c>Allow</c> header instead of 404 on a method mismatch.
    /// Default FALSE.
    /// </summary>
    /// <remarks>
    /// OFF ON PURPOSE, and the PHP kernel's routing documents the same default: a 405
    /// confirms that a path exists, which hands a scanner free reconnaissance. Turn it
    /// on for an internal API where the clients benefit from the distinction.
    /// </remarks>
    public bool ReportMethodNotAllowed { get; set; }

    /// <summary>Declare a route.</summary>
    public RouteBuilder Map(
        string method,
        string pattern,
        RouteHandler handler,
        string name = "",
        IEnumerable<string>? filters = null,
        string description = "")
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(handler);

        var combined = new List<string>(_filters);

        if (filters is not null)
        {
            foreach (var filter in filters)
            {
                // DE-DUPLICATED BY ALIAS, so a route's own "throttle:5,1" REPLACES a
                // group's "throttle:60,1" instead of running the stage twice. The PHP
                // kernel merges group filters the same way.
                var alias = Alias(filter);
                combined.RemoveAll(existing => string.Equals(Alias(existing), alias, StringComparison.Ordinal));
                combined.Add(filter);
            }
        }

        _routes.Add(new RouteEntry
        {
            Method = method?.ToUpperInvariant() ?? string.Empty,
            Pattern = Join(_prefix, pattern),
            Handler = handler,
            Name = name.Length == 0 ? string.Empty : _namePrefix + name,
            Host = _host,
            Filters = combined.ToArray(),
            Description = description,
        });

        return this;
    }

    /// <summary>Declare a GET route.</summary>
    public RouteBuilder Get(string pattern, RouteHandler handler, string name = "", IEnumerable<string>? filters = null) =>
        Map("GET", pattern, handler, name, filters);

    /// <summary>Declare a POST route.</summary>
    public RouteBuilder Post(string pattern, RouteHandler handler, string name = "", IEnumerable<string>? filters = null) =>
        Map("POST", pattern, handler, name, filters);

    /// <summary>Declare a PUT route.</summary>
    public RouteBuilder Put(string pattern, RouteHandler handler, string name = "", IEnumerable<string>? filters = null) =>
        Map("PUT", pattern, handler, name, filters);

    /// <summary>Declare a PATCH route.</summary>
    public RouteBuilder Patch(string pattern, RouteHandler handler, string name = "", IEnumerable<string>? filters = null) =>
        Map("PATCH", pattern, handler, name, filters);

    /// <summary>Declare a DELETE route.</summary>
    public RouteBuilder Delete(string pattern, RouteHandler handler, string name = "", IEnumerable<string>? filters = null) =>
        Map("DELETE", pattern, handler, name, filters);

    /// <summary>
    /// Declare a set of routes under a shared prefix, host, name prefix and filters.
    /// </summary>
    /// <remarks>
    /// Groups NEST, and nothing SUBTRACTS: an inner group cannot remove a filter an
    /// outer one added. Removal is the deploying application's prerogative, not a
    /// group's — the same split the PHP kernel draws between group inheritance and its
    /// route-disable policy.
    /// </remarks>
    public RouteBuilder Group(
        Action<RouteBuilder> declare,
        string prefix = "",
        string host = "",
        string name = "",
        IEnumerable<string>? filters = null)
    {
        ArgumentNullException.ThrowIfNull(declare);

        var outerPrefix = _prefix;
        var outerHost = _host;
        var outerName = _namePrefix;
        var outerFilters = _filters;

        _prefix = Join(_prefix, prefix);
        _host = host.Length > 0 ? host : _host;
        _namePrefix = _namePrefix + name;
        _filters = new List<string>(_filters);

        if (filters is not null)
        {
            foreach (var filter in filters)
            {
                var alias = Alias(filter);
                _filters.RemoveAll(existing => string.Equals(Alias(existing), alias, StringComparison.Ordinal));
                _filters.Add(filter);
            }
        }

        try
        {
            declare(this);
        }
        finally
        {
            // RESTORED IN A FINALLY, so a declaration that throws does not leave the
            // builder inside a group and silently prefix every route declared after it.
            _prefix = outerPrefix;
            _host = outerHost;
            _namePrefix = outerName;
            _filters = outerFilters;
        }

        return this;
    }

    /// <summary>Compile. Call once; the result is immutable and thread-safe.</summary>
    public IRouteTable Build() =>
        new RouteTable(_routes.ToArray(), TrailingSlash, HeadFallback, ReportMethodNotAllowed);

    /// <summary>Read the policy flags from configuration.</summary>
    public RouteBuilder WithConfiguration(ConfigRepository config)
    {
        ArgumentNullException.ThrowIfNull(config);

        TrailingSlash = config.Get("ROUTE_TRAILING_SLASH", "strict").ToLowerInvariant() switch
        {
            "ignore" => TrailingSlashPolicy.Ignore,
            "redirect" => TrailingSlashPolicy.Redirect,
            _ => TrailingSlashPolicy.Strict,
        };

        HeadFallback = config.Bool("ROUTE_HEAD_FALLBACK", true);
        ReportMethodNotAllowed = config.Bool("ROUTE_METHOD_NOT_ALLOWED", false);
        return this;
    }

    private static string Alias(string filter)
    {
        var colon = filter.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? filter : filter[..colon];
    }

    private static string Join(string prefix, string pattern)
    {
        if (prefix.Length == 0)
        {
            return pattern.Length == 0 ? "/" : pattern;
        }

        if (pattern.Length == 0 || pattern == "/")
        {
            return prefix;
        }

        return prefix.EndsWith('/') ? prefix[..^1] + pattern : prefix + pattern;
    }
}

/// <summary>
/// Matches the request against the table and runs what it finds.
/// </summary>
/// <remarks>
/// <para>
/// THE HOST COMES FROM THE REQUEST'S <c>Host</c> HEADER, which is attacker-chosen —
/// and that is acceptable here only because of what host grouping is for. A host
/// group decides which brand's pages are served, not what the caller may do: a client
/// sending <c>Host: admin.example.com</c> reaches the admin routes and is then
/// subject to every authorisation check on them. The PHP kernel is stricter because
/// its hosts select a whole PROJECT including its database; if a deployment here ever
/// makes the host a security boundary, it must validate the header against a known
/// list before this middleware sees it.
/// </para>
/// </remarks>
public sealed class RoutingMiddleware : IHttpMiddleware
{
    private readonly IRouteTable _table;

    public RoutingMiddleware(IRouteTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        _table = table;
    }

    /// <inheritdoc />
    public int Order => 20;

    /// <inheritdoc />
    public async Task InvokeAsync(IHttpContext context, HttpDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var match = _table.Match(context.Request.Method, context.Request.Path, context.Request.Host);

        if (match.RedirectTo is { } target)
        {
            // 308, NOT 301. A 301 permits a client to switch the method to GET, so a
            // POST to /orders/ would be replayed as a GET /orders and the order would
            // silently not be created. 308 preserves the method and the body.
            context.Response.StatusCode = 308;
            context.Response.Headers.Set("Location", target);
            context.Response.ContentLength = 0;
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (!match.Found)
        {
            if (match.AllowedMethods.Count > 0)
            {
                context.Response.StatusCode = 405;
                context.Response.Headers.Set("Allow", string.Join(", ", match.AllowedMethods));
                context.Response.ContentLength = 0;
                await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
                return;
            }

            // NOT a 404 from here: a later middleware — static files, a proxy — may
            // still claim the request. Only the end of the pipeline decides nothing
            // matched.
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Items[RoutingKeys.Route] = match.Route;
        context.Items[RoutingKeys.Parameters] = match.Parameters;

        await match.Route!.Handler(context).ConfigureAwait(false);
    }
}
