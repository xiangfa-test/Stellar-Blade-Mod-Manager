using System.Text.Json;
using SBModManager.Models;

namespace SBModManager.Services;

public static class ModStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const string MetaFileName = ".sbmm.json";

    /// <summary>True for crash-leftover staging/backup folders created inside ModsRoot.</summary>
    public static bool IsStagingFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.StartsWith(".migrating-", StringComparison.OrdinalIgnoreCase) ||
               name.Contains(".bak-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sweep stale staging/backup directories left behind by an interrupted update or migration.</summary>
    public static void CleanupStaleStaging(TimeSpan? minAge = null)
    {
        var cutoff = DateTime.UtcNow - (minAge ?? TimeSpan.FromHours(1));
        try
        {
            if (!Directory.Exists(AppPaths.ModsRoot)) return;
            foreach (var dir in Directory.EnumerateDirectories(AppPaths.ModsRoot))
            {
                var name = Path.GetFileName(dir);
                if (!IsStagingFolderName(name)) continue;
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    {
                        FileSafe.DeleteDirectoryForce(dir);
                        Log.Info("已清理残留的临时模组目录: " + name);
                    }
                }
                catch
                {
                    // best effort
                }
            }
        }
        catch
        {
            // best effort
        }
    }

    public static List<ModRecord> LoadAll()
    {
        var result = new List<ModRecord>();
        try
        {
            Directory.CreateDirectory(AppPaths.ModsRoot);
            foreach (var dir in Directory.EnumerateDirectories(AppPaths.ModsRoot))
            {
                var folderId = Path.GetFileName(dir);
                if (IsStagingFolderName(folderId)) continue;
                var meta = Path.Combine(dir, MetaFileName);
                if (!File.Exists(meta)) continue;
                try
                {
                    var record = JsonSerializer.Deserialize<ModRecord>(FileSafe.ReadAllTextWithRetry(meta), JsonOptions);
                    if (record is not null)
                    {
                        // ModDir is derived from Id, so a drifted Id would point the record at a
                        // folder that no longer exists and deploying it would fail confusingly.
                        if (!PathGuard.IsSafeSegment(folderId))
                        {
                            Log.Warn($"跳过非法模组目录名: {dir}");
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(record.Id) ||
                            !string.Equals(record.Id, folderId, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Warn($"模组元数据 Id 与目录不一致，已修正: {meta} ({record.Id} -> {folderId})");
                            record.Id = folderId;
                            try
                            {
                                Save(record);
                            }
                            catch (Exception saveEx)
                            {
                                Log.Warn($"修正后的元数据写入失败 {meta}: {saveEx.Message}");
                            }
                        }
                        result.Add(record);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"读取模组元数据失败 {meta}: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("扫描模组库失败", ex);
        }
        return result.OrderByDescending(r => r.ImportedAt).ToList();
    }

    public static void Save(ModRecord record)
    {
        if (!PathGuard.IsSafeSegment(record.Id))
        {
            throw new InvalidOperationException("非法模组 Id: " + record.Id);
        }
        var modDir = PathGuard.EnsureUnderRoot(AppPaths.ModsRoot, record.ModDir, "ModStore.Save");
        Directory.CreateDirectory(modDir);
        FileSafe.WriteAllText(Path.Combine(modDir, MetaFileName),
            JsonSerializer.Serialize(record, JsonOptions));
    }

    /// <summary>Remove a mod from the library (files + metadata). Caller must undeploy first.</summary>
    public static void Delete(ModRecord record)
    {
        try
        {
            if (!PathGuard.IsSafeSegment(record.Id))
            {
                throw new InvalidOperationException("拒绝删除非法模组 Id: " + record.Id);
            }
            var modDir = PathGuard.EnsureUnderRoot(AppPaths.ModsRoot, record.ModDir, "ModStore.Delete");
            if (Directory.Exists(modDir))
            {
                FileSafe.DeleteDirectoryForce(modDir);
            }
            Log.Info($"已从库中删除模组: {record.Name}");
        }
        catch (Exception ex)
        {
            Log.Error("删除模组失败: " + record.Name, ex);
            throw;
        }
    }

    public static bool HasFilesOnDisk(ModRecord record)
        => PathGuard.IsSafeSegment(record.Id) &&
           record.Files.All(f => PathGuard.TryCombineUnderRoot(record.ModDir, f, out var full) && File.Exists(full));
}
