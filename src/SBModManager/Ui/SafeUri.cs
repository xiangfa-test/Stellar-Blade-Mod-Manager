using Windows.System;

namespace SBModManager.Ui;

/// <summary>
/// Strict HTTP/HTTPS URI guard for untrusted links and images (Nexus mod descriptions,
/// user-pasted URLs, download fallback links). Prevents dangerous URI schemes (file://,
/// ms-msdt:, search-ms:, UNC shares) from executing or leaking NTLMv2 hashes — especially
/// important when the manager runs elevated.
/// </summary>
public static class SafeUri
{
    public static bool TryCreateHttp(string? raw, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.Any(char.IsControl)) return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;

        uri = parsed;
        return true;
    }

    public static async Task<bool> LaunchHttpAsync(string? raw)
    {
        if (!TryCreateHttp(raw, out var uri))
        {
            Services.Log.Warn("拒绝打开非 HTTP/HTTPS 链接: " + (raw ?? ""));
            return false;
        }
        return await Launcher.LaunchUriAsync(uri);
    }
}
