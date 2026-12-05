using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace SBModManager.Services;

public sealed class AppUpdateInfo
{
    public string Tag { get; init; } = "";
    public string Version { get; init; } = "";
    public string ReleaseUrl { get; init; } = "";
    public GitHubAsset? Package { get; init; }
    public GitHubAsset? Checksums { get; init; }
    public bool IsNewer { get; init; }
}

/// <summary>
/// In-app update for the manager itself: checks GitHub releases, downloads the win-x64 zip,
/// verifies its SHA256 and replaces the application files after the process exits.
/// </summary>
public static class AppUpdater
{
    public const string Repository = "xiangfa-test/Stellar-Blade-Mod-Manager";

    /// <summary>Skip the automatic startup check in headless/test modes.</summary>
    public static bool StartupCheckAllowed()
    {
        if (Program.SelfTestPath is not null || Program.ScreenshotPath is not null ||
            Program.SelfUpdateRequested)
        {
            return false;
        }
        return Environment.GetEnvironmentVariable("SBMM_SKIP_UPDATE_CHECK") is null or "";
    }

    /// <summary>Remove leftover download/staging folders from earlier update attempts.</summary>
    public static void CleanupTemp()
    {
        try
        {
            var root = AppPaths.TempRoot;
            if (!Directory.Exists(root)) return;

            var removed = 0;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (!(name.StartsWith("update-", StringComparison.OrdinalIgnoreCase) ||
                      name.StartsWith("import-", StringComparison.OrdinalIgnoreCase) ||
                      name.StartsWith("fomod-", StringComparison.OrdinalIgnoreCase) ||
                      name.StartsWith("collection-", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                try
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch (Exception ex)
                {
                    Log.Warn("清理更新缓存失败 " + dir + ": " + ex.Message);
                }
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(24);
            foreach (var file in Directory.EnumerateFiles(root))
            {
                var name = Path.GetFileName(file);
                var isUpdateArtifact = name.StartsWith("update-", StringComparison.OrdinalIgnoreCase) ||
                                       name.StartsWith("collection-", StringComparison.OrdinalIgnoreCase) ||
                                       name.StartsWith("sbmm-apply-update-", StringComparison.OrdinalIgnoreCase) ||
                                       name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase);
                var isStaleDownloadArtifact = (name.StartsWith("nexus-", StringComparison.OrdinalIgnoreCase) ||
                                               name.StartsWith("nxm-", StringComparison.OrdinalIgnoreCase)) &&
                                              File.GetLastWriteTimeUtc(file) < cutoff;
                if (isUpdateArtifact || isStaleDownloadArtifact)
                {
                    try
                    {
                        FileSafe.DeleteFileForce(file);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("清理更新缓存失败 " + file + ": " + ex.Message);
                    }
                }
            }

            if (removed > 0) Log.Info($"已清理 {removed} 个更新缓存项");
        }
        catch (Exception ex)
        {
            Log.Warn("清理更新缓存失败: " + ex.Message);
        }
    }

    public static string CurrentVersion
    {
        get
        {
            // Test hook: pretend to be an older build so the update path can be exercised.
            if (Environment.GetEnvironmentVariable("SBMM_TEST_CURRENT_VERSION") is { Length: > 0 } fake)
            {
                return fake;
            }

            var assembly = Assembly.GetExecutingAssembly();
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational.IndexOf('+');
                return plus >= 0 ? informational[..plus] : informational;
            }
            var version = assembly.GetName().Version;
            return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public static async Task<AppUpdateInfo> CheckAsync(CancellationToken ct = default)
    {
        var release = await GitHubService.GetLatestReleaseAsync(Repository, ct).ConfigureAwait(false);
        var version = release.TagName.TrimStart('v', 'V');
        var package = release.Assets.FirstOrDefault(a =>
            a.Name.StartsWith("SBModManager-v", StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase));
        var checksums = release.Assets.FirstOrDefault(a =>
            a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        return new AppUpdateInfo
        {
            Tag = release.TagName,
            Version = version,
            ReleaseUrl = release.HtmlUrl,
            Package = package,
            Checksums = checksums,
            IsNewer = CompareVersions(version, CurrentVersion) > 0,
        };
    }

    /// <summary>Download, verify and unpack into a staging folder. Returns the folder that holds SBModManager/.</summary>
    public static async Task<string> PrepareAsync(AppUpdateInfo info, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (info.Package is null)
        {
            throw new InvalidOperationException("最新 Release 里没有找到 win-x64 压缩包。");
        }

        var root = Path.Combine(AppPaths.TempRoot, "update-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var zipPath = Path.Combine(root, "update.zip");

        try
        {
            // Refuse unsigned/unverified releases that omit SHA256SUMS.txt so an attacker or
            // broken mirror cannot silently bypass integrity verification.
            if (info.Checksums is null)
            {
                throw new InvalidOperationException("该 Release 缺少 SHA256SUMS.txt 校验清单，已拒绝自动更新。");
            }

            await GitHubService.DownloadAsync(info.Package.DownloadUrl, zipPath, progress, ct).ConfigureAwait(false);

            var sumsPath = Path.Combine(root, "SHA256SUMS.txt");
            await GitHubService.DownloadAsync(info.Checksums.DownloadUrl, sumsPath, null, ct).ConfigureAwait(false);
            var expected = ParseChecksum(await File.ReadAllTextAsync(sumsPath, ct).ConfigureAwait(false), info.Package.Name);
            if (expected is null)
            {
                TryDeleteFile(zipPath);
                throw new InvalidOperationException("SHA256SUMS.txt 里没有这个压缩包的校验值，已删除下载文件并取消更新。");
            }

            var actual = await ComputeSha256Async(zipPath, ct).ConfigureAwait(false);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(zipPath);
                throw new InvalidOperationException(
                    $"下载的安装包校验失败（期望 {Preview(expected)}…，实际 {Preview(actual)}…），已删除文件。");
            }
            Log.Info("更新包 SHA256 校验通过: " + actual);

            var stage = Path.Combine(root, "stage");
            if (Directory.Exists(stage)) FileSafe.DeleteDirectoryForce(stage);

            ArchiveService.ExtractZipSafe(zipPath, stage);

            var staged = Path.Combine(stage, "SBModManager");
            if (!Directory.Exists(staged)) staged = stage;
            var incomplete = ValidateStagedApp(staged);
            if (incomplete is not null)
            {
                throw new InvalidOperationException("更新包不完整：" + incomplete);
            }
            return staged;
        }
        catch
        {
            try
            {
                if (Directory.Exists(root)) FileSafe.DeleteDirectoryForce(root);
            }
            catch
            {
                // best-effort cleanup
            }
            throw;
        }
    }

    /// <summary>
    /// Check that a staged update really is a complete build before it is allowed to replace the
    /// running install. Returns an error message, or null when the folder looks usable.
    /// </summary>
    public static string? ValidateStagedApp(string stagedDir)
    {
        if (!Directory.Exists(stagedDir)) return "解压目录不存在";
        var required = new[]
        {
            "SBModManager.exe",
            "SBModManager.dll",
            "SBModManager.runtimeconfig.json",
        };
        foreach (var name in required)
        {
            if (!File.Exists(Path.Combine(stagedDir, name)))
            {
                return "缺少 " + name;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolve the dedicated <c>update-xxxxxxxx</c> staging root under TempRoot so cleanup never
    /// deletes TempRoot itself (even for flat zips without a top-level SBModManager folder).
    /// </summary>
    internal static string? ResolveCleanupRoot(string stagedAppDir, string? tempRootOverride = null)
    {
        try
        {
            var tempRoot = Path.GetFullPath(tempRootOverride ?? AppPaths.TempRoot).TrimEnd('\\');
            var cur = Path.GetFullPath(stagedAppDir).TrimEnd('\\');
            for (var depth = 0; depth < 4 && !string.IsNullOrEmpty(cur); depth++)
            {
                var parent = Path.GetDirectoryName(cur)?.TrimEnd('\\');
                var name = Path.GetFileName(cur);
                if (string.Equals(parent, tempRoot, StringComparison.OrdinalIgnoreCase) &&
                    name.StartsWith("update-", StringComparison.OrdinalIgnoreCase))
                {
                    return cur;
                }
                cur = parent ?? "";
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    internal static string BuildUpdaterScript() => """
$ErrorActionPreference = 'Stop'
$parent = [int]$env:SBMM_UPD_PID
$source = $env:SBMM_UPD_SOURCE
$target = $env:SBMM_UPD_TARGET
$exe = $env:SBMM_UPD_EXE
$cleanup = $env:SBMM_UPD_CLEANUP
$logFile = Join-Path $target 'update-error.log'
$fallbackLog = Join-Path ([System.IO.Path]::GetTempPath()) 'sbmm-update-error.log'

function Write-UpdateLog($msg) {
    try {
        Add-Content -LiteralPath $logFile -Value $msg -ErrorAction Stop
    } catch {
        Add-Content -LiteralPath $fallbackLog -Value $msg -ErrorAction SilentlyContinue
    }
}

$deadline = (Get-Date).AddSeconds(120)
while ((Get-Process -Id $parent -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {
    Start-Sleep -Milliseconds 300
}
if (Get-Process -Id $parent -ErrorAction SilentlyContinue) {
    Write-UpdateLog ("update aborted: parent process still running at " + (Get-Date))
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
    exit 1
}
Start-Sleep -Milliseconds 800

$backup = Join-Path ([System.IO.Path]::GetTempPath()) ("sbmm-rollback-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$backedUp = $false
try {
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    # Back up every top-level file/dir in $target that will be overwritten by $source (excluding user data).
    Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
        if ($_.Name -ieq 'SBMM-Data') { return }
        $existing = Join-Path $target $_.Name
        if (Test-Path -LiteralPath $existing) {
            Copy-Item -LiteralPath $existing -Destination $backup -Recurse -Force
            $backedUp = $true
        }
    }
} catch {
    $backedUp = $false
}

$ok = $false
$lastErr = ''
for ($i = 0; $i -lt 20 -and -not $ok; $i++) {
    try {
        Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $target -Recurse -Force -ErrorAction Stop
        }
        $ok = $true
    } catch {
        $lastErr = $_.Exception.Message
        Start-Sleep -Milliseconds 500
    }
}

if ($ok) {
    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }
    Start-Process -FilePath $exe -ErrorAction SilentlyContinue
    if ($cleanup -and (Test-Path -LiteralPath $cleanup)) {
        Remove-Item -LiteralPath $cleanup -Recurse -Force -ErrorAction SilentlyContinue
    }
} else {
    if ($backedUp -and (Test-Path -LiteralPath $backup)) {
        try {
            Get-ChildItem -LiteralPath $backup -Force | ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination $target -Recurse -Force -ErrorAction SilentlyContinue
            }
        } catch {}
        Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-UpdateLog ("update failed at " + (Get-Date) + ": " + $lastErr)
    if (Test-Path -LiteralPath $exe) { Start-Process -FilePath $exe -ErrorAction SilentlyContinue }
}
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
""";

    /// <summary>Start a helper that waits for this process to exit, copies the files and restarts the app.</summary>
    public static void StartUpdater(string stagedAppDir)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd('\\');
        var exePath = Path.Combine(appDir, "SBModManager.exe");
        var cleanupRoot = ResolveCleanupRoot(stagedAppDir) ?? "";
        var scriptPath = Path.Combine(AppPaths.TempRoot, "sbmm-apply-update-" + Guid.NewGuid().ToString("N")[..8] + ".ps1");

        // Write UTF-8 with BOM so Windows PowerShell 5.1 always decodes UTF-8 properly on Chinese systems,
        // and pass all paths via Environment variables to eliminate quoting/injection/wildcard issues.
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        File.WriteAllText(scriptPath, BuildUpdaterScript(), utf8Bom);
        Log.Info("启动更新脚本: " + scriptPath);

        var psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo(psExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.Environment["SBMM_UPD_PID"] = Environment.ProcessId.ToString();
        psi.Environment["SBMM_UPD_SOURCE"] = stagedAppDir;
        psi.Environment["SBMM_UPD_TARGET"] = appDir;
        psi.Environment["SBMM_UPD_EXE"] = exePath;
        psi.Environment["SBMM_UPD_CLEANUP"] = cleanupRoot;
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动更新脚本进程。");
    }

    public static int CompareVersions(string left, string right)
    {
        static (int[] Core, string? Pre) Parse(string value)
        {
            var trimmed = (value ?? "").Trim().TrimStart('v', 'V');
            var plus = trimmed.IndexOf('+');
            if (plus >= 0) trimmed = trimmed[..plus];

            string? pre = null;
            var dash = trimmed.IndexOf('-');
            if (dash >= 0)
            {
                pre = trimmed[(dash + 1)..];
                trimmed = trimmed[..dash];
            }

            var core = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => int.TryParse(part, out var number) ? number : 0)
                .ToArray();
            return (core, string.IsNullOrWhiteSpace(pre) ? null : pre);
        }

        var (a, preA) = Parse(left);
        var (b, preB) = Parse(right);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }

        // SemVer: a normal release is always greater than a prerelease of the same core version.
        if (preA is null && preB is null) return 0;
        if (preA is null) return 1;
        if (preB is null) return -1;

        var segA = preA.Split('.');
        var segB = preB.Split('.');
        for (var i = 0; i < Math.Max(segA.Length, segB.Length); i++)
        {
            if (i >= segA.Length) return -1;
            if (i >= segB.Length) return 1;
            var numA = int.TryParse(segA[i], out var ia);
            var numB = int.TryParse(segB[i], out var ib);
            var cmp = (numA, numB) switch
            {
                (true, true) => ia.CompareTo(ib),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.Compare(segA[i], segB[i], StringComparison.OrdinalIgnoreCase),
            };
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    /// <summary>First 12 characters of a hash, for log/error messages (tolerates short values).</summary>
    private static string Preview(string value) => value.Length <= 12 ? value : value[..12];

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn("删除更新缓存失败 " + path + ": " + ex.Message);
        }
    }

    private static string? ParseChecksum(string text, string fileName)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].TrimStart('*').Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0];
            }
        }
        return null;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
