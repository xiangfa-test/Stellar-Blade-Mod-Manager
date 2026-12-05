using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SBModManager.Services;

public sealed class NxmLink
{
    public string Raw { get; init; } = "";
    public string Domain { get; init; } = "";
    public int ModId { get; init; }
    public int FileId { get; init; }
    public string? Key { get; init; }
    public string? Expires { get; init; }

    /// <summary>Set for nxm://.../collections/&lt;slug&gt; links.</summary>
    public string? CollectionSlug { get; init; }
    public int? CollectionRevision { get; init; }
    public bool IsCollection => !string.IsNullOrWhiteSpace(CollectionSlug);

    public string PageUrl => $"https://www.nexusmods.com/{Domain}/mods/{ModId}";
}

/// <summary>
/// Optional nxm:// protocol handoff. When enabled, Nexus' "Mod Manager Download"
/// button launches this app instead of Vortex. The previous handler is backed up
/// and can be restored from Settings.
/// </summary>
public static class NxmHandler
{
    private const string ProtocolKey = @"Software\Classes\nxm";
    private const string CommandKey = ProtocolKey + @"\shell\open\command";

    public static bool TryParse(string url, out NxmLink link)
    {
        link = new NxmLink();
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (url.Any(char.IsControl) || url.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var collectionMatch = Regex.Match(url,
            @"^nxm://(?<domain>[A-Za-z0-9_-]+)/collections/(?<slug>[A-Za-z0-9]+)(?:/revisions/(?<rev>[0-9]+))?(?:\?.*)?$",
            RegexOptions.IgnoreCase);
        if (collectionMatch.Success)
        {
            int? rev = null;
            if (collectionMatch.Groups["rev"].Success)
            {
                if (!int.TryParse(collectionMatch.Groups["rev"].Value, out var parsedRev) || parsedRev <= 0)
                {
                    return false;
                }
                rev = parsedRev;
            }
            link = new NxmLink
            {
                Raw = url,
                Domain = collectionMatch.Groups["domain"].Value.ToLowerInvariant(),
                CollectionSlug = collectionMatch.Groups["slug"].Value,
                CollectionRevision = rev,
            };
            return true;
        }

        var match = Regex.Match(url,
            @"^nxm://(?<domain>[A-Za-z0-9_-]+)/mods/(?<mod>[0-9]+)/files/(?<file>[0-9]+)(?:\?(?<query>.*))?$",
            RegexOptions.IgnoreCase);
        if (!match.Success) return false;

        if (!int.TryParse(match.Groups["mod"].Value, out var modId) || modId <= 0 ||
            !int.TryParse(match.Groups["file"].Value, out var fileId) || fileId <= 0)
        {
            return false;
        }

        var query = match.Groups["query"].Value;
        string? key = null, expires = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2) continue;
            if (parts[0].Equals("key", StringComparison.OrdinalIgnoreCase))
            {
                try { key = Uri.UnescapeDataString(parts[1]); }
                catch { return false; }
            }
            else if (parts[0].Equals("expires", StringComparison.OrdinalIgnoreCase))
            {
                expires = parts[1];
            }
        }

        link = new NxmLink
        {
            Raw = url,
            Domain = match.Groups["domain"].Value.ToLowerInvariant(),
            ModId = modId,
            FileId = fileId,
            Key = key,
            Expires = expires,
        };
        return true;
    }

    public static string? GetCurrentCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(CommandKey);
        return key?.GetValue(null) as string;
    }

    private static string ExpectedCommand(string exePath) => $"\"{exePath}\" --nxm \"%1\"";

    public static bool IsRegisteredTo(string exePath)
    {
        var command = GetCurrentCommand()?.Trim();
        if (string.IsNullOrWhiteSpace(command)) return false;
        using var proto = Registry.CurrentUser.OpenSubKey(ProtocolKey);
        if (proto?.GetValue("URL Protocol") is null) return false;
        return string.Equals(command, ExpectedCommand(exePath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Make sure the protocol points at the current exe. Used on startup when takeover is enabled,
    /// so moving/updating the app folder does not leave a stale handler behind.
    /// </summary>
    public static void EnsureRegistered(string exePath)
    {
        try
        {
            if (IsRegisteredTo(exePath)) return;
            using (var protocol = Registry.CurrentUser.CreateSubKey(ProtocolKey, true))
            {
                protocol?.SetValue(null, "URL:NXM Protocol");
                protocol?.SetValue("URL Protocol", "");
            }
            using var commandKey = Registry.CurrentUser.CreateSubKey(CommandKey, true);
            commandKey?.SetValue(null, ExpectedCommand(exePath));
            Log.Info("已把 nxm:// 处理程序更新到当前程序路径: " + exePath);
        }
        catch (Exception ex)
        {
            Log.Warn("更新 nxm:// 处理程序失败: " + ex.Message);
        }
    }

    /// <summary>Register this exe for nxm:// and return the previous command (to be persisted).</summary>
    public static string? Register(string exePath)
    {
        var previous = GetCurrentCommand();
        if (!string.IsNullOrWhiteSpace(previous) &&
            previous.Contains(exePath, StringComparison.OrdinalIgnoreCase))
        {
            previous = null; // already ours; nothing to back up
        }

        using (var protocol = Registry.CurrentUser.CreateSubKey(ProtocolKey, true))
        {
            protocol?.SetValue(null, "URL:NXM Protocol");
            protocol?.SetValue("URL Protocol", "");
        }
        using (var commandKey = Registry.CurrentUser.CreateSubKey(CommandKey, true))
        {
            commandKey?.SetValue(null, $"\"{exePath}\" --nxm \"%1\"");
        }

        Log.Info("已注册 nxm:// 链接处理程序");
        return previous;
    }

    public static void Unregister(string? previousCommand)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(previousCommand))
            {
                using var commandKey = Registry.CurrentUser.CreateSubKey(CommandKey, true);
                commandKey?.SetValue(null, previousCommand);
                Log.Info("已把 nxm:// 处理程序恢复给: " + previousCommand);
            }
            else
            {
                Registry.CurrentUser.DeleteSubKeyTree(ProtocolKey, throwOnMissingSubKey: false);
                Log.Info("已移除 nxm:// 链接处理程序");
            }
        }
        catch (Exception ex)
        {
            Log.Error("恢复 nxm:// 处理程序失败", ex);
            throw;
        }
    }
}
