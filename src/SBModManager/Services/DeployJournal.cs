using System.Text.Json;
using SBModManager.Models;

namespace SBModManager.Services;

/// <summary>
/// Journal for in-flight deployments, undeploys, and batch redeploys.
/// Written before any game file is overwritten or deleted, and cleared only after
/// deployed.json has been saved atomically.
/// </summary>
public static class DeployJournal
{
    public sealed class Entry
    {
        /// <summary>"deploy", "undeploy", or "redeploy". Older journals without it were deploy-only.</summary>
        public string Kind { get; set; } = "deploy";

        public string ModId { get; set; } = "";
        public string ModName { get; set; } = "";
        public string GameDir { get; set; } = "";
        public List<string> Targets { get; set; } = new();
        public Dictionary<string, string> Backups { get; set; } = new();

        /// <summary>Target path -> mod id whose file this one took over.</summary>
        public Dictionary<string, string> Displaced { get; set; } = new();

        /// <summary>Target path -> library source of the displaced mod file.</summary>
        public Dictionary<string, string> DisplacedSources { get; set; } = new();

        /// <summary>Target path -> library source of this mod's file.</summary>
        public Dictionary<string, string> Sources { get; set; } = new();

        /// <summary>Ordered mod ids to restore when a batch RedeployAll is interrupted.</summary>
        public List<string> PendingModIds { get; set; } = new();

        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    }

    private static string JournalPath => Path.Combine(AppPaths.Root, "deploy-journal.json");

    public static void Begin(ModRecord mod, string gameDir, IEnumerable<string> targets,
        IReadOnlyDictionary<string, string> backups,
        IReadOnlyDictionary<string, string>? displaced = null,
        IReadOnlyDictionary<string, string>? displacedSources = null,
        IReadOnlyDictionary<string, string>? sources = null)
    {
        WriteEntry(new Entry
        {
            Kind = "deploy",
            ModId = mod.Id,
            ModName = mod.Name,
            GameDir = gameDir,
            Targets = targets.ToList(),
            Backups = backups.ToDictionary(kv => kv.Key, kv => kv.Value),
            Displaced = displaced is null ? new() : displaced.ToDictionary(kv => kv.Key, kv => kv.Value),
            DisplacedSources = displacedSources is null ? new() : displacedSources.ToDictionary(kv => kv.Key, kv => kv.Value),
            Sources = sources is null ? new() : sources.ToDictionary(kv => kv.Key, kv => kv.Value),
        });
    }

    public static void BeginUndeploy(ModRecord? mod, string modId, string gameDir, DeployedMod deployed,
        IReadOnlyDictionary<string, string>? vanillaBackups = null)
    {
        var backups = new Dictionary<string, string>(deployed.Backups, StringComparer.OrdinalIgnoreCase);
        if (vanillaBackups is not null)
        {
            foreach (var target in deployed.Files)
            {
                if (vanillaBackups.TryGetValue(target, out var backup))
                {
                    backups.TryAdd(target, backup);
                }
            }
        }

        WriteEntry(new Entry
        {
            Kind = "undeploy",
            ModId = mod?.Id ?? modId,
            ModName = mod?.Name ?? modId,
            GameDir = gameDir,
            Targets = deployed.Files.ToList(),
            Backups = backups,
            Displaced = new Dictionary<string, string>(deployed.Displaced),
            DisplacedSources = new Dictionary<string, string>(deployed.DisplacedSources),
        });
    }

    public static void BeginRedeploy(string gameDir, IEnumerable<string> modIds)
    {
        WriteEntry(new Entry
        {
            Kind = "redeploy",
            ModId = "__redeploy__",
            ModName = "RedeployAll",
            GameDir = gameDir,
            PendingModIds = modIds.ToList(),
        });
    }

    private static void WriteEntry(Entry entry)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            FileSafe.WriteAllText(JournalPath, JsonSerializer.Serialize(entry,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Log.Warn("写部署日志失败: " + ex.Message);
        }
    }

    public static void Complete()
    {
        try
        {
            FileSafe.DeleteFileForce(JournalPath);
        }
        catch (Exception ex)
        {
            Log.Warn("清除部署日志失败: " + ex.Message);
        }
    }

    /// <summary>Recover a half-finished deployment/undeploy/redeploy left behind by a crash.</summary>
    public static void Recover()
    {
        if (!File.Exists(JournalPath)) return;

        Entry? entry;
        try
        {
            var json = FileSafe.ReadAllTextWithRetry(JournalPath);
            entry = JsonSerializer.Deserialize<Entry>(json);
        }
        catch (JsonException ex)
        {
            Log.Warn("部署日志损坏，已清除: " + ex.Message);
            Complete();
            return;
        }
        catch (Exception ex)
        {
            // Transient I/O lock: keep the journal so the next startup can recover cleanly.
            Log.Warn("读取部署日志失败（将保留待下次恢复）: " + ex.Message);
            return;
        }

        try
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.ModId))
            {
                Complete();
                return;
            }

            if (string.Equals(entry.Kind, "redeploy", StringComparison.OrdinalIgnoreCase))
            {
                RecoverRedeploy(entry);
                Complete();
                return;
            }

            if (string.Equals(entry.Kind, "undeploy", StringComparison.OrdinalIgnoreCase))
            {
                RecoverUndeploy(entry);
                Complete();
                return;
            }

            RecoverDeploy(entry);
            Complete();
        }
        catch (Exception ex)
        {
            Log.Warn("恢复部署日志失败: " + ex.Message);
            Complete();
        }
    }

    private static void RecoverDeploy(Entry entry)
    {
        var state = AppServices.State;
        var existing = (entry.Targets ?? new List<string>()).Where(File.Exists).ToList();
        var missing = (entry.Targets?.Count ?? 0) - existing.Count;

        if (existing.Count > 0 && state.Library.Any(m => m.Id == entry.ModId))
        {
            lock (Deployer.StateSyncRoot)
            {
                if (!state.Deployed.Mods.TryGetValue(entry.ModId, out var deployed))
                {
                    deployed = new DeployedMod();
                    state.Deployed.Mods[entry.ModId] = deployed;
                }
                foreach (var target in existing)
                {
                    if (!deployed.Files.Contains(target, StringComparer.OrdinalIgnoreCase))
                    {
                        deployed.Files.Add(target);
                    }
                    if (entry.Sources is not null && entry.Sources.TryGetValue(target, out var src))
                    {
                        deployed.Sources[target] = src;
                    }
                }
                foreach (var (target, backup) in entry.Backups ?? new Dictionary<string, string>())
                {
                    deployed.Backups.TryAdd(target, backup);
                    state.Deployed.VanillaBackups.TryAdd(target, backup);
                }
                foreach (var (target, ownerId) in entry.Displaced ?? new Dictionary<string, string>())
                {
                    if (!existing.Contains(target, StringComparer.OrdinalIgnoreCase)) continue;
                    deployed.Displaced[target] = ownerId;
                    if (state.Deployed.Mods.TryGetValue(ownerId, out var ownerDeployment))
                    {
                        ownerDeployment.Files.RemoveAll(f => string.Equals(f, target, StringComparison.OrdinalIgnoreCase));
                    }
                    if (entry.DisplacedSources is not null && entry.DisplacedSources.TryGetValue(target, out var dSrc))
                    {
                        deployed.DisplacedSources[target] = dSrc;
                    }
                }
            }
            state.SaveDeployed();
            Log.Warn($"检测到未完成的部署，已接管 {existing.Count} 个文件（{missing} 个未写入）: {entry.ModName}");
        }
        else if (existing.Count > 0)
        {
            // The mod record is gone; remove orphaned files and put back any original backups.
            foreach (var target in existing)
            {
                try
                {
                    if (!IsOwnedByOther(target, entry.ModId))
                    {
                        FileSafe.DeleteFileForce(target);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"清理残留文件失败 {target}: {ex.Message}");
                }
            }
            RestoreBackupsFromJournal(entry);
            Log.Warn($"检测到无主的部署残留，已清理 {existing.Count} 个文件: {entry.ModName}");
        }
    }

    private static void RecoverUndeploy(Entry entry)
    {
        var state = AppServices.State;
        var removed = 0;
        foreach (var target in entry.Targets ?? new List<string>())
        {
            try
            {
                if (!File.Exists(target) || IsOwnedByOther(target, entry.ModId)) continue;
                FileSafe.DeleteFileForce(target);
                removed++;
            }
            catch (Exception ex)
            {
                Log.Warn($"清理残留文件失败 {target}: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.GameDir) && entry.Targets is { Count: > 0 })
        {
            Ue4ssConfig.ApplyFromPaths(entry.Targets, entry.GameDir, enabled: false);
        }

        lock (Deployer.StateSyncRoot)
        {
            state.Deployed.Mods.Remove(entry.ModId);
        }

        // Restore displaced mod files first (if their owner is still enabled), then restore vanilla backups
        // only for paths that are no longer claimed by any enabled mod.
        var restoredDisplaced = 0;
        foreach (var (target, ownerId) in entry.Displaced ?? new Dictionary<string, string>())
        {
            try
            {
                if (!state.IsEnabled(ownerId) || IsOwnedByOther(target, entry.ModId)) continue;

                string? source = null;
                if (entry.DisplacedSources is not null && entry.DisplacedSources.TryGetValue(target, out var js))
                {
                    source = js;
                }
                if (string.IsNullOrEmpty(source) &&
                    state.Deployed.Mods.TryGetValue(ownerId, out var ownerNow) &&
                    ownerNow.Sources.TryGetValue(target, out var os))
                {
                    source = os;
                }
                if (string.IsNullOrEmpty(source) && !string.IsNullOrWhiteSpace(entry.GameDir))
                {
                    var ownerRecord = state.Library.FirstOrDefault(m => m.Id == ownerId);
                    if (ownerRecord is not null)
                    {
                        source = Deployer.ComputeTargets(ownerRecord, entry.GameDir)
                            .FirstOrDefault(t => string.Equals(t.Target, target, StringComparison.OrdinalIgnoreCase)).Source;
                    }
                }
                if (string.IsNullOrEmpty(source) || !File.Exists(source)) continue;

                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                FileSafe.ClearReadOnly(target);
                File.Copy(source, target, overwrite: true);
                lock (Deployer.StateSyncRoot)
                {
                    if (state.Deployed.Mods.TryGetValue(ownerId, out var owner) &&
                        !owner.Files.Contains(target, StringComparer.OrdinalIgnoreCase))
                    {
                        owner.Files.Add(target);
                    }
                }
                restoredDisplaced++;
            }
            catch (Exception ex)
            {
                Log.Warn($"恢复被顶替模组文件失败 {target}: {ex.Message}");
            }
        }

        var restored = RestoreBackupsFromJournal(entry);
        state.SaveDeployed();

        Log.Warn($"检测到未完成的停用，已清理 {removed} 个文件、恢复 {restored} 个原文件、还原 {restoredDisplaced} 个模组文件: {entry.ModName}");
    }

    private static void RecoverRedeploy(Entry entry)
    {
        var state = AppServices.State;
        var gameDir = !string.IsNullOrWhiteSpace(entry.GameDir) ? entry.GameDir : state.GameDir;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;

        var restored = 0;
        foreach (var modId in entry.PendingModIds ?? new List<string>())
        {
            if (state.IsEnabled(modId)) continue;
            var mod = state.Library.FirstOrDefault(m => m.Id == modId);
            if (mod is null) continue;
            var res = Deployer.Deploy(mod, gameDir, force: true);
            if (res.Success) restored++;
        }
        Log.Warn($"检测到未完成的重建部署，已恢复 {restored} 个模组");
    }

    private static int RestoreBackupsFromJournal(Entry entry)
    {
        var state = AppServices.State;
        var restored = 0;
        foreach (var (target, backup) in entry.Backups ?? new Dictionary<string, string>())
        {
            try
            {
                if (!File.Exists(backup) || IsOwnedByOther(target, entry.ModId)) continue;
                var directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                FileSafe.ClearReadOnly(target);
                File.Copy(backup, target, overwrite: true);
                FileSafe.DeleteFileForce(backup);
                lock (Deployer.StateSyncRoot)
                {
                    state.Deployed.VanillaBackups.Remove(target);
                }
                restored++;
            }
            catch (Exception ex)
            {
                Log.Warn($"恢复游戏原文件失败 {target}: {ex.Message}");
            }
        }
        return restored;
    }

    /// <summary>True when a mod other than <paramref name="modId"/> currently owns the target path.</summary>
    private static bool IsOwnedByOther(string target, string modId)
    {
        lock (Deployer.StateSyncRoot)
        {
            return AppServices.State.Deployed.Mods.Any(kv =>
                !string.Equals(kv.Key, modId, StringComparison.OrdinalIgnoreCase) &&
                kv.Value.Files.Contains(target, StringComparer.OrdinalIgnoreCase));
        }
    }
}
