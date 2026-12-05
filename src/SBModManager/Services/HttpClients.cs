using System.Net;
using System.Net.Http;

namespace SBModManager.Services;

/// <summary>
/// Shared HttpClient pool with bounded PooledConnectionLifetime (so long sessions follow DNS/CDN
/// changes), consistent dynamic User-Agent, and dedicated redirect/decompression policies.
/// </summary>
public static class HttpClients
{
    private static readonly TimeSpan PoolLifetime = TimeSpan.FromMinutes(5);

    public static string UserAgent => $"SBModManager/{AppUpdater.CurrentVersion}";

    /// <summary>General API/web requests with standard redirects and compression.</summary>
    public static HttpClient General { get; } = Create(
        allowAutoRedirect: true,
        decompression: DecompressionMethods.All,
        timeout: TimeSpan.FromMinutes(2));

    /// <summary>
    /// Nexus API requests that may carry a custom <c>apikey</c> header. Automatic redirects are
    /// disabled so SocketsHttpHandler cannot forward <c>apikey</c> to a third-party domain or HTTP.
    /// </summary>
    public static HttpClient NexusApi { get; } = Create(
        allowAutoRedirect: false,
        decompression: DecompressionMethods.All,
        timeout: TimeSpan.FromMinutes(2));

    /// <summary>Used to read 302 Location headers (e.g. GitHub releases/latest) without following.</summary>
    public static HttpClient NoRedirect { get; } = Create(
        allowAutoRedirect: false,
        decompression: DecompressionMethods.All,
        timeout: TimeSpan.FromMinutes(2));

    /// <summary>
    /// Resumable binary downloads: AutomaticDecompression is None so byte counts always match
    /// Content-Length / Content-Range accurately.
    /// </summary>
    public static HttpClient Download { get; } = Create(
        allowAutoRedirect: true,
        decompression: DecompressionMethods.None,
        timeout: TimeSpan.FromMinutes(30));

    private static HttpClient Create(bool allowAutoRedirect, DecompressionMethods decompression, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = PoolLifetime,
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = decompression,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) {UserAgent}");
        return client;
    }
}
