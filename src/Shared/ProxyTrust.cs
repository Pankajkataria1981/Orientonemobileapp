using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Orient.Hosting;

/// <summary>
/// Security review L-03: per-IP rate limits only work when the real client address is known. Behind a reverse proxy
/// (ARR, NGINX, load balancer) the proxy must be listed in <c>ForwardedHeaders:KnownProxies</c> (single addresses) or
/// <c>ForwardedHeaders:KnownNetworks</c> (CIDR, e.g. "10.0.5.0/28"). Otherwise every user shares the proxy's bucket.
/// Only listed proxies are trusted, so clients cannot spoof X-Forwarded-For. Shared by the API and the portal (linked file).
/// </summary>
public static class ProxyTrust
{
    public static void Configure(ForwardedHeadersOptions o, IConfiguration config)
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1; // one trusted hop; extra entries in X-Forwarded-For are ignored
        foreach (var proxy in config.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? Array.Empty<string>())
        {
            if (!IPAddress.TryParse(proxy, out var ip)) throw new InvalidOperationException($"ForwardedHeaders:KnownProxies contains an invalid address '{proxy}'.");
            o.KnownProxies.Add(ip);
        }
        foreach (var cidr in config.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? Array.Empty<string>())
        {
            if (!System.Net.IPNetwork.TryParse(cidr, out var net)) throw new InvalidOperationException($"ForwardedHeaders:KnownNetworks contains an invalid CIDR '{cidr}'.");
            if (net.PrefixLength < (net.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 64 : 16))
                throw new InvalidOperationException($"ForwardedHeaders:KnownNetworks '{cidr}' is too broad; list only the proxy subnet.");
            o.KnownIPNetworks.Add(net);
        }
    }

    /// <summary>
    /// Logs a warning (at most every 15 minutes) when a request carries X-Forwarded-For from a sender that is not a trusted
    /// proxy: the header was ignored, so all clients behind that proxy share one rate-limit bucket.
    /// Must run directly after UseForwardedHeaders (which sets X-Original-For when it trusted the sender).
    /// </summary>
    public static IApplicationBuilder UseUntrustedProxyWarning(this IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetService(typeof(ILoggerFactory)) is ILoggerFactory f ? f.CreateLogger("Orient.ProxyTrust") : null;
        long lastWarnTicks = 0;
        return app.Use(async (ctx, next) =>
        {
            if (logger is not null && ctx.Request.Headers.ContainsKey("X-Forwarded-For") && !ctx.Request.Headers.ContainsKey("X-Original-For"))
            {
                var now = DateTime.UtcNow.Ticks;
                var last = Interlocked.Read(ref lastWarnTicks);
                if (now - last > TimeSpan.FromMinutes(15).Ticks && Interlocked.CompareExchange(ref lastWarnTicks, now, last) == last)
                    logger.LogWarning("Request from {Remote} carries X-Forwarded-For but that address is not a trusted proxy. Rate limits treat all clients behind it as one; " +
                                      "add it to ForwardedHeaders:KnownProxies (or KnownNetworks) if it is your reverse proxy.", ctx.Connection.RemoteIpAddress);
            }
            await next(ctx);
        });
    }
}
