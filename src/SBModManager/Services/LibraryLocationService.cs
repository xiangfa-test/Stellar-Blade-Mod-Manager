using SBModManager.Models;

namespace SBModManager.Services;

public sealed class LibrarySwitchResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string NewPath { get; init; } = "";
    public int MigratedCount { get; init; }
    public int SkippedCount { get; init; }
    public bool Redeployed { get; init; }
    public List<string> Warnings { get; init; } = new();
}

/// <summary>
/// Validates, switches, and safely migrates the mod library directory (<see cref="AppConfig.LibraryDir"/> /
/// <see cref="AppPaths.ModsRoot"/>). Uses copy-first + atomic per-mod rename + rollback on failure so
/// cross-drive moves (e.g. from C: to D:) never lose mods even if the destination runs out of space.
/// </summary>
public static class LibraryLocationService
{
    private static IAppState State => AppServices.State;

    /// <summary>
    /// Validate a candidate mod library directory. Returns null when valid, or an error description.
    /// </summary>
    public static string? ValidateTarget(
        string? rawPath,
        string? gameDir,
        string? currentModsRoot = null,
        bool allowSameAsCurrent = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return Localization.T("模组库目录不能为空。");
        }
        if (rawPath.Any(char.IsControl))
        {
            return Localization.T("目录路径包含非法字符。");
        }

        string full;
        string real;
        try
        {
            if (!Path.IsPathRooted(rawPath))
            {
                return Localization.T("模组库目录必须是绝对路径。");
            }
            full = NormalizeDir(rawPath);
            real = NormalizeDir(PathGuard.ResolveRealPath(full));
        }
        catch (Exception ex)
        {
            return string.Format(Localization.T("目录路径无效: {0}"), ex.Message);
        }

        // Never allow a drive root (e.g. D:\): ModStore enumerates every immediate child folder.
        var pathRoot = Path.GetPathRoot(real)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? "";
        if (string.Equals(real, pathRoot, StringComparison.OrdinalIgnoreCase))
        {
            return Localization.T("不能直接选择磁盘根目录，请在该磁盘下新建或选择一个专用文件夹（例如 D:\\SBMods）。");
        }

        // Reject critical Windows system directories.
        var winDir = NormalizeOptional(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (winDir is not null && (EqualsPath(real, winDir) || IsChildOf(real, winDir)))
        {
            return Localization.T("不能将模组库设置在 Windows 系统目录内。");
        }

        foreach (var special in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.UserProfile,
        })
        {
            var sys = NormalizeOptional(Environment.GetFolderPath(special));
            if (sys is not null && EqualsPath(real, sys))
            {
                return Localization.T("不能直接使用系统根文件夹，请在其中新建一个专用子文件夹。");
            }
        }

        // Reject app data root itself and internal operational folders.
        var appRoot = NormalizeDir(PathGuard.ResolveRealPath(AppPaths.Root));
        if (EqualsPath(real, appRoot))
        {
            return Localization.T("不能将模组库直接设为数据目录本身，请使用子文件夹。");
        }
        foreach (var reserved in new[] { AppPaths.BackupsRoot, AppPaths.LogsRoot, AppPaths.TempRoot })
        {
            var resReal = NormalizeDir(PathGuard.ResolveRealPath(reserved));
            if (EqualsPath(real, resReal) || IsChildOf(real, resReal))
            {
                return Localization.T("不能将模组库设置在备份、日志或临时目录内。");
            }
        }

        // Never overlap with the game directory.
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            try
            {
                var gameReal = NormalizeDir(PathGuard.ResolveRealPath(gameDir));
                if (EqualsPath(real, gameReal) || IsChildOf(real, gameReal) || IsChildOf(gameReal, real))
                {
                    return Localization.T("模组库目录不能与游戏安装目录相同或互相包含。");
                }
            }
            catch
            {
                // ignore malformed gameDir
            }
        }

        if (!allowSameAsCurrent && !string.IsNullOrWhiteSpace(currentModsRoot))
        {
            var curReal = NormalizeDir(PathGuard.ResolveRealPath(currentModsRoot));
            if (EqualsPath(real, curReal))
            {
                return Localization.T("所选目录与当前模组库目录相同。");
            }
        }

        if (!AppPaths.TryPrepare(full))
        {
            return Localization.T("无法写入所选目录（权限不足或磁盘不可用）。");
        }

        return null;
    }

    /// <summary>True when either directory is equal to or a subdirectory of the other.</summary>
    public static bool IsParentOrChild(string dirA, string dirB)
    {
        try
        {
            var a = NormalizeDir(PathGuard.ResolveRealPath(dirA));
            var b = NormalizeDir(PathGuard.ResolveRealPath(dirB));
            return EqualsPath(a, b) || IsChildOf(a, b) || IsChildOf(b, a);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Count imported mod folders (subdirectories with .sbmm.json) in <paramref name="dir"/>.</summary>
    public static int CountModsIn(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            return Directory.EnumerateDirectories(dir)
                .Count(d => !ModStore.IsStagingFolderName(Path.GetFileName(d)) &&
                            File.Exists(Path.Combine(d, ModStore.MetaFileName)));
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Switch the active mod library to <paramref name="targetDir"/> (pass null to reset to
    /// <see cref="AppPaths.DefaultModsRoot"/>), optionally migrating all existing mod folders first.
    /// </summary>
    public static LibrarySwitchResult SwitchTo(
        string? targetDir,
        bool migrateExisting,
        IProgress<(int Done, int Total, string Name)>? progress = null)
    {
        return Deployer.ExecuteSerialized(() => SwitchCore(targetDir, migrateExisting, progress));
    }

    private static LibrarySwitchResult SwitchCore(
        string? targetDir,
        bool migrateExisting,
        IProgress<(int Done, int Total, string Name)>? progress)
    {
        var resetToDefault = string.IsNullOrWhiteSpace(targetDir);
        var desired = resetToDefault ? AppPaths.DefaultModsRoot : NormalizeDir(targetDir!);
        var oldRoot = NormalizeDir(AppPaths.ModsRoot);
        var defaultRoot = NormalizeDir(AppPaths.DefaultModsRoot);
        var isDefault = EqualsPath(desired, defaultRoot);

        var validationError = ValidateTarget(desired, State.GameDir, oldRoot, allowSameAsCurrent: false);
        if (validationError is not null)
        {
            return new LibrarySwitchResult { Success = false, Error = validationError, NewPath = oldRoot };
        }

        if (migrateExisting && IsParentOrChild(oldRoot, desired))
        {
            return new LibrarySwitchResult
            {
                Success = false,
                Error = Localization.T("迁移模组时，新目录不能是当前模组库目录的子目录或父目录。"),
                NewPath = oldRoot,
            };
        }

        var modDirs = new List<(string Id, string SourceDir, string DisplayName)>();
        if (migrateExisting && Directory.Exists(oldRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(oldRoot))
            {
                var id = Path.GetFileName(dir);
                if (ModStore.IsStagingFolderName(id) || !PathGuard.IsSafeSegment(id)) continue;
                var metaPath = Path.Combine(dir, ModStore.MetaFileName);
                if (!File.Exists(metaPath)) continue;
                modDirs.Add((id, dir, id));
            }
        }

        var copiedDestDirs = new List<string>();
        var migratedOldDirs = new List<string>();
        var skipped = 0;
        var warnings = new List<string>();

        if (migrateExisting && modDirs.Count > 0)
        {
            Directory.CreateDirectory(desired);
            string? currentTemp = null;
            try
            {
                for (var i = 0; i < modDirs.Count; i++)
                {
                    var (id, srcDir, displayName) = modDirs[i];
                    progress?.Report((i, modDirs.Count, displayName));

                    var finalDest = PathGuard.CombineUnderRoot(desired, id, "LibraryMigration dest");
                    if (Directory.Exists(finalDest))
                    {
                        skipped++;
                        warnings.Add(string.Format(Localization.T("目标目录已存在同 ID 模组，已跳过覆盖: {0}"), id));
                        continue;
                    }

                    currentTemp = PathGuard.CombineUnderRoot(
                        desired,
                        ".migrating-" + id + "-" + Guid.NewGuid().ToString("N")[..6],
                        "LibraryMigration staging");
                    CopyDirectoryRecursive(srcDir, currentTemp);
                    Directory.Move(currentTemp, finalDest);
                    currentTemp = null;

                    copiedDestDirs.Add(finalDest);
                    migratedOldDirs.Add(srcDir);
                }
                progress?.Report((modDirs.Count, modDirs.Count, ""));
            }
            catch (Exception ex)
            {
                Log.Error("迁移模组库失败，正在回滚新目录中的临时副本", ex);
                if (currentTemp is not null)
                {
                    try { FileSafe.DeleteDirectoryForce(currentTemp); } catch { }
                }
                foreach (var created in copiedDestDirs)
                {
                    try { FileSafe.DeleteDirectoryForce(created); } catch { }
                }
                return new LibrarySwitchResult
                {
                    Success = false,
                    Error = string.Format(Localization.T("迁移模组失败（原目录未受影响）: {0}"), ex.Message),
                    NewPath = oldRoot,
                };
            }
        }

        // In switch-only mode (not migrating old mods), undeploy active mods from the old library
        // BEFORE switching so they don't become invisible orphans in the game folder.
        if (!migrateExisting && State.GameDir is not null && State.Deployed.Mods.Count > 0)
        {
            var oldIds = State.Deployed.Mods.Keys.ToList();
            foreach (var oldId in oldIds)
            {
                try { Deployer.Undeploy(oldId); }
                catch (Exception ex) { Log.Warn($"切换模组库前停用旧模组失败 {oldId}: {ex.Message}"); }
            }
        }

        // Commit configuration switch only after every mod copy succeeded; abort & rollback if config save fails.
        var prevCustom = AppPaths.IsCustomModsRoot ? AppPaths.ModsRoot : null;
        var prevConfigDir = State.Config.LibraryDir;
        try
        {
            Directory.CreateDirectory(desired);
            AppPaths.SetCustomModsRoot(isDefault ? null : desired);
            State.Config.LibraryDir = isDefault ? null : desired;
            if (State is AppState app) app.SaveConfigOrThrow(); else State.SaveConfig();
        }
        catch (Exception ex)
        {
            AppPaths.SetCustomModsRoot(prevCustom);
            State.Config.LibraryDir = prevConfigDir;
            foreach (var created in copiedDestDirs)
            {
                try { FileSafe.DeleteDirectoryForce(created); } catch { }
            }
            Log.Error("保存模组库配置失败，已回滚切换", ex);
            return new LibrarySwitchResult
            {
                Success = false,
                Error = string.Format(Localization.T("迁移模组失败（原目录未受影响）: {0}"), ex.Message),
                NewPath = oldRoot,
            };
        }

        State.ReloadLibrary();
        Log.Info($"已切换模组库目录: {oldRoot} -> {desired}（迁移={migratedOldDirs.Count}，跳过={skipped}）");

        var redeployed = false;
        var redeployFailed = 0;
        if (State.GameDir is { } gameDir && State.Deployed.Mods.Count > 0)
        {
            try
            {
                var (ok, failed) = Deployer.RedeployAll(gameDir);
                redeployFailed = failed;
                redeployed = ok > 0 && failed == 0;
                if (failed > 0)
                {
                    warnings.Add(string.Format(Localization.T("切换后重建部署出现警告: {0}"), $"成功 {ok}，失败 {failed}"));
                }
            }
            catch (Exception ex)
            {
                redeployFailed = 1;
                Log.Warn("切换模组库后重建部署失败: " + ex.Message);
                warnings.Add(string.Format(Localization.T("切换后重建部署出现警告: {0}"), ex.Message));
            }
        }
        else if (migrateExisting && State.Deployed.Mods.Count > 0)
        {
            // GameDir not set: rewrite recorded Sources/DisplacedSources prefixes to point at the new library.
            RewriteDeployedSourcePrefixes(oldRoot, desired);
        }

        // Remove old copies only after config commit & clean redeploy completed (keep old dirs if redeploy had failures).
        if (redeployFailed == 0)
        {
            foreach (var oldModDir in migratedOldDirs)
            {
                try
                {
                    FileSafe.DeleteDirectoryForce(oldModDir);
                }
                catch (Exception ex)
                {
                    Log.Warn($"清理旧模组目录失败 {oldModDir}: {ex.Message}");
                    warnings.Add(string.Format(Localization.T("旧目录部分文件被占用，未能自动清理: {0}"), Path.GetFileName(oldModDir)));
                }
            }
        }
        else if (migratedOldDirs.Count > 0)
        {
            Log.Warn("由于重建部署存在失败项，已保留旧模组目录以防数据丢失: " + oldRoot);
        }

        return new LibrarySwitchResult
        {
            Success = true,
            NewPath = AppPaths.ModsRoot,
            MigratedCount = migratedOldDirs.Count,
            SkippedCount = skipped,
            Redeployed = redeployed,
            Warnings = warnings,
        };
    }

    private static void RewriteDeployedSourcePrefixes(string oldRoot, string newRoot)
    {
        var oldPrefix = oldRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var newPrefix = newRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var changed = false;
        foreach (var dep in State.Deployed.Mods.Values)
        {
            foreach (var key in dep.Sources.Keys.ToList())
            {
                var val = dep.Sources[key];
                if (val.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    dep.Sources[key] = newPrefix + val[oldPrefix.Length..];
                    changed = true;
                }
            }
            foreach (var key in dep.DisplacedSources.Keys.ToList())
            {
                var val = dep.DisplacedSources[key];
                if (val.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    dep.DisplacedSources[key] = newPrefix + val[oldPrefix.Length..];
                    changed = true;
                }
            }
        }
        if (changed)
        {
            if (State is AppState app) app.SaveDeployedOrThrow(); else State.SaveDeployed();
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", opts))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var target = PathGuard.CombineUnderRoot(destDir, rel, "LibraryMigration file");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            FileSafe.ClearReadOnly(target);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string NormalizeDir(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string? NormalizeOptional(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return NormalizeDir(PathGuard.ResolveRealPath(path)); }
        catch { return null; }
    }

    private static bool EqualsPath(string a, string b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsChildOf(string candidate, string parent)
        => candidate.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
