using System.Runtime.InteropServices;
using SBModManager.Models;

namespace SBModManager.Services;

public sealed class ExternalMod
{
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public List<string> Files { get; init; } = new();
    public long SizeBytes { get; init; }
}

public sealed class DeployResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public List<string> DeployedFiles { get; init; } = new();
    public List<ModConflict> Conflicts { get; init; } = new();
}

public static class Deployer
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    public static string PaksModsDir(string gameDir)
        => Path.Combine(gameDir, "SB", "Content", "Paks", "~mods");

    public static string BinariesDir(string gameDir)
        => Path.Combine(gameDir, "SB", "Binaries", "Win64");

    public static string Ue4ssModsDir(string gameDir)
        => Path.Combine(BinariesDir(gameDir), "ue4ss", "Mods");

    /// <summary>Compute every file this mod wants to place inside the game folder.</summary>
    public static List<(string Source, string Target)> ComputeTargets(ModRecord mod, string gameDir)
    {
        var list = new List<(string, string)>();
        var modRoot = mod.ModDir;

        foreach (var rel in mod.Files)
        {
            var src = PathGuard.CombineUnderRoot(modRoot, rel, "mod source file");
            if (mod.Type == ModType.IniTweak)
            {
                var iniName = Path.GetFileName(rel);
                if (!PathGuard.IsSafeSegment(iniName))
                {
                    throw new InvalidOperationException("非法 INI 文件名: " + rel);
                }
                var iniTarget = PathGuard.CombineUnderRoot(AppPaths.GameConfigDir, iniName, "IniTweak target");
                list.Add((src, iniTarget));
                continue;
            }

            string targetRel;
            switch (mod.Type)
            {
                case ModType.Pak:
                    var pakName = PakFileName(mod, Path.GetFileName(rel));
                    if (!PathGuard.IsSafeSegment(pakName))
                    {
                        throw new InvalidOperationException("非法 PAK 文件名: " + rel);
                    }
                    targetRel = Path.Combine("SB", "Content", "Paks", "~mods", pakName);
                    break;
                case ModType.Loose:
                    targetRel = Path.Combine("SB", "Content", "Paks", "~mods", SafeFolderSegment(mod), rel);
                    break;
                case ModType.Cns:
                    targetRel = Path.Combine("SB", "Content", "Paks", "~mods", "CustomNanosuitSystem", StripCnsPrefix(rel));
                    break;
                case ModType.Ue4ss:
                    targetRel = Path.Combine("SB", "Binaries", "Win64", "ue4ss", "Mods", SafeFolderSegment(mod), rel);
                    break;
                case ModType.Ue4ssRuntime:
                    targetRel = Path.Combine("SB", "Binaries", "Win64", StripRuntimePrefix(rel));
                    break;
                case ModType.GameRoot:
                case ModType.Video:
                case ModType.LogicMod:
                    targetRel = rel;
                    break;
                default:
                    targetRel = Path.Combine("SB", "Content", "Paks", "~mods", SafeFolderSegment(mod), rel);
                    break;
            }
            var target = PathGuard.CombineUnderRoot(gameDir, targetRel, "mod deploy target");
            list.Add((src, target));
        }
        return list;
    }

    private static string SafeFolderSegment(ModRecord mod)
    {
        if (PathGuard.IsSafeSegment(mod.FolderName)) return mod.FolderName.Trim();
        if (PathGuard.IsSafeSegment(mod.Id)) return mod.Id.Trim();
        throw new InvalidOperationException("非法模组目录名: " + mod.FolderName);
    }

    /// <summary>
    /// Prefix a pak basename with the mod's load-order number (0001_...) so UE mounts it in the
    /// expected order; .pak / .ucas / .utoc must keep the same basename.
    /// </summary>
    public static string PakFileName(ModRecord mod, string fileName)
    {
        if (!State.Config.PakOrderPrefixEnabled) return fileName;
        var priority = Math.Max(0, mod.Priority);
        return priority.ToString("D4") + "_" + fileName;
    }

    private static string StripCnsPrefix(string rel)
    {
        foreach (var prefix in new[] { @"CustomNanosuitSystem\", @"~mods\CustomNanosuitSystem\" })
        {
            if (rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return rel[prefix.Length..];
            }
        }
        return rel;
    }

    private static string StripRuntimePrefix(string rel)
    {
        foreach (var prefix in new[] { @"SB\Binaries\Win64\", @"Binaries\Win64\", @"Win64\" })
        {
            if (rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return rel[prefix.Length..];
            }
        }
        return rel;
    }

    public static bool IsFileDeployedBy(string targetPath)
    {
        lock (FileLock)
        {
            return State.Deployed.Mods.Values.Any(d => d.Files.Contains(targetPath, StringComparer.OrdinalIgnoreCase));
        }
    }

    public static string? DeployingModOf(string targetPath)
    {
        lock (FileLock)
        {
            return DeployingModOfUnsafe(targetPath);
        }
    }

    private static string? DeployingModOfUnsafe(string targetPath)
        => State.Deployed.Mods.FirstOrDefault(
            kv => kv.Value.Files.Contains(targetPath, StringComparer.OrdinalIgnoreCase)).Key;

    /// <summary>Serializes all file operations and Deployed state reads/writes on the game folder.</summary>
    private static readonly object FileLock = new();

    /// <summary>Shared monitor used by AppState / DeployJournal / ProfileStore for thread-safe Deployed access.</summary>
    internal static object StateSyncRoot => FileLock;

    [ThreadStatic]
    private static int _serializedDepth;

    [ThreadStatic]
    private static bool _pendingDeploymentChanged;

    private static void MarkDeploymentChanged() => _pendingDeploymentChanged = true;

    private static bool IsDeployedStateBlocked(out string error)
    {
        if (State is AppState app && app.DeployedLoadFailed)
        {
            error = "启动时读取 deployed.json 失败，已暂停所有部署与停用操作以防损坏记录，请重启管理器重试。";
            return true;
        }
        error = "";
        return false;
    }

    private static void SaveDeployedTransactional()
    {
        if (State is AppState app)
        {
            app.SaveDeployedOrThrow();
        }
        else
        {
            State.SaveDeployed();
        }
    }

    /// <summary>Run a multi-step deploy sequence (e.g. sibling hand-over) atomically under FileLock + DeployMutex.</summary>
    internal static T ExecuteSerialized<T>(Func<T> action)
    {
        var shouldNotify = false;
        T result;
        lock (FileLock)
        {
            _serializedDepth++;
            var mutex = _serializedDepth == 1 ? AcquireDeployMutex() : null;
            try
            {
                result = action();
            }
            finally
            {
                ReleaseDeployMutex(mutex);
                _serializedDepth--;
                if (_serializedDepth == 0 && _pendingDeploymentChanged)
                {
                    _pendingDeploymentChanged = false;
                    shouldNotify = true;
                }
            }
        }
        if (shouldNotify) RaiseDeploymentChanged();
        return result;
    }

    /// <summary>
    /// Cross-process guard for game-folder mutations. The in-process <see cref="FileLock"/> only
    /// covers one instance, but a portable copy and an installed copy can run side by side
    /// (different SBMM_INSTANCE_SUFFIX) while pointing at the same game folder; without this the
    /// backup/displaced bookkeeping of the two processes interleaves and files get orphaned.
    /// A per-session mutex is enough: the realistic case is the same user starting two copies.
    /// </summary>
    private const string DeployMutexName = @"Local\SBModManager.Deploy";

    /// <summary>Acquire the cross-process deploy mutex. Returns null when it cannot be obtained.</summary>
    private static Mutex? AcquireDeployMutex(int timeoutMs = 60_000)
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(false, DeployMutexName);
            try
            {
                if (!mutex.WaitOne(timeoutMs))
                {
                    Log.Warn("等待跨进程部署锁超时，本次操作可能与其他实例并发执行");
                    mutex.Dispose();
                    return null;
                }
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died while holding it; we own it now and can proceed.
                Log.Warn("上一个实例在部署过程中退出，已接管部署锁");
            }
            return mutex;
        }
        catch (Exception ex)
        {
            Log.Warn("创建跨进程部署锁失败（继续单进程运行）: " + ex.Message);
            try
            {
                mutex?.Dispose();
            }
            catch
            {
                // ignore
            }
            return null;
        }
    }

    private static void ReleaseDeployMutex(Mutex? mutex)
    {
        if (mutex is null) return;
        try
        {
            mutex.ReleaseMutex();
        }
        catch (Exception ex)
        {
            Log.Warn("释放跨进程部署锁失败: " + ex.Message);
        }
        finally
        {
            mutex.Dispose();
        }
    }

    /// <summary>Resolved live from the composition root, so tests can swap it via AppServices.WithState.</summary>
    private static IAppState State => AppServices.State;

    /// <summary>Raised after deploy/undeploy/redeploy so caches (conflict stats) can be dropped.</summary>
    public static event Action? DeploymentChanged;

    private static void RaiseDeploymentChanged()
    {
        var handlers = DeploymentChanged;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((Action)d)();
            }
            catch (Exception ex)
            {
                Log.Warn("DeploymentChanged 订阅者异常: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Files this mod would overwrite that belong to another mod or to the game itself.
    /// Exposed separately so a caller can reject a conflicting enable *before* it changes any
    /// state (for example disabling the currently active version of the same mod).
    /// </summary>
    /// <param name="ignoreModIds">
    /// Mods whose files do not count as conflicts because the caller is about to replace them,
    /// e.g. the other versions of the same mod that are being handed over.
    /// </param>
    public static List<ModConflict> CheckConflicts(ModRecord mod, string gameDir,
        IEnumerable<string>? ignoreModIds = null)
    {
        lock (FileLock)
        {
            return CheckConflictsUnsafe(mod, gameDir, ignoreModIds);
        }
    }

    private static List<ModConflict> CheckConflictsUnsafe(ModRecord mod, string gameDir,
        IEnumerable<string>? ignoreModIds = null, IReadOnlySet<string>? allowOverwriteTargets = null)
    {
        var conflicts = new List<ModConflict>();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return conflicts;

        HashSet<string>? ignored = ignoreModIds is null
            ? null
            : new HashSet<string>(ignoreModIds, StringComparer.OrdinalIgnoreCase);
        var state = State;
        foreach (var (_, target) in ComputeTargets(mod, gameDir))
        {
            if (!File.Exists(target)) continue;
            var owner = DeployingModOfUnsafe(target);
            if (owner == mod.Id) continue; // already ours
            if (owner is not null && ignored is not null && ignored.Contains(owner)) continue;
            if (owner is null && allowOverwriteTargets is not null && allowOverwriteTargets.Contains(target)) continue;
            var other = owner is null
                ? "外部文件"
                : (state.Library.FirstOrDefault(m => m.Id == owner)?.Name ?? owner);
            conflicts.Add(new ModConflict
            {
                TargetPath = target,
                ModName = mod.Name,
                OtherModName = other,
            });
        }
        return conflicts;
    }

    public static DeployResult Deploy(ModRecord mod, string gameDir, bool force, IProgress<string>? progress = null,
        IReadOnlySet<string>? allowOverwriteTargets = null)
    {
        return ExecuteSerialized(() =>
        {
            var result = DeployCore(mod, gameDir, force, progress, writeJournal: true, allowOverwriteTargets);
            if (result.Success) MarkDeploymentChanged();
            return result;
        });
    }

    /// <summary>Recovery-only deploy called by DeployJournal.RecoverRedeploy without clobbering the redeploy journal.</summary>
    internal static DeployResult DeployForRecovery(ModRecord mod, string gameDir)
    {
        return ExecuteSerialized(() =>
        {
            var result = DeployCore(mod, gameDir, force: true, progress: null, writeJournal: false, allowOverwriteTargets: null);
            if (result.Success) MarkDeploymentChanged();
            return result;
        });
    }

    private static DeployResult DeployCore(ModRecord mod, string gameDir, bool force, IProgress<string>? progress,
        bool writeJournal, IReadOnlySet<string>? allowOverwriteTargets = null)
    {
        if (IsDeployedStateBlocked(out var blockedError))
        {
            return new DeployResult { Success = false, Error = blockedError };
        }
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return new DeployResult { Success = false, Error = "游戏目录不存在，请先在「设置」里重新选择游戏目录。" };
        }

        List<(string Source, string Target)> targets;
        try
        {
            targets = ComputeTargets(mod, gameDir);
        }
        catch (Exception ex)
        {
            Log.Error("计算部署目标失败: " + mod.Name, ex);
            return new DeployResult { Success = false, Error = ex.Message };
        }
        if (targets.Count == 0)
        {
            return new DeployResult { Success = false, Error = "这个模组没有可部署的文件。" };
        }

        var state = State.Deployed;
        var conflicts = force ? new List<ModConflict>() : CheckConflictsUnsafe(mod, gameDir, allowOverwriteTargets: allowOverwriteTargets);
        if (conflicts.Count > 0)
        {
            return new DeployResult { Success = false, Conflicts = conflicts, Error = "存在文件冲突。" };
        }

        var deployed = new List<string>();
        var existingBackups = state.Mods.TryGetValue(mod.Id, out var existingDeployment)
            ? new Dictionary<string, string>(existingDeployment.Backups, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var backups = new Dictionary<string, string>(existingBackups, StringComparer.OrdinalIgnoreCase);
        var newBackups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var displaced = existingDeployment is not null
            ? new Dictionary<string, string>(existingDeployment.Displaced, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var displacedSources = existingDeployment is not null
            ? new Dictionary<string, string>(existingDeployment.DisplacedSources, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sources = existingDeployment is not null
            ? new Dictionary<string, string>(existingDeployment.Sources, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var newlyDisplaced = new List<(string Target, string OwnerId, string? Source)>();
        var anyHardLinked = false;
        var committed = false;

        try
        {
            var allowHardLink = State.Config.UseHardLinks && mod.Type != ModType.IniTweak;

            // Phase A: pre-backup all vanilla files that will be overwritten BEFORE touching any
            // target on disk or writing DeployJournal.Begin, so a mid-deploy crash always has the
            // complete backup map in deploy-journal.json.
            var plannedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var plannedDisplaced = new Dictionary<string, string>(displaced, StringComparer.OrdinalIgnoreCase);
            var plannedDisplacedSources = new Dictionary<string, string>(displacedSources, StringComparer.OrdinalIgnoreCase);
            foreach (var (src, target) in targets)
            {
                if (!File.Exists(src)) continue;
                plannedSources[target] = src;
                if (!File.Exists(target)) continue;

                var previousOwner = DeployingModOfUnsafe(target);
                if (previousOwner is null)
                {
                    if (state.VanillaBackups.TryGetValue(target, out var sharedBackup) && File.Exists(sharedBackup))
                    {
                        backups.TryAdd(target, sharedBackup);
                    }
                    else if (!backups.ContainsKey(target))
                    {
                        var backupPath = BackupFile(target, gameDir, mod.Id);
                        if (backupPath is null)
                        {
                            throw new IOException($"备份游戏原文件失败，已中止覆盖: {target}");
                        }
                        backups[target] = backupPath;
                        newBackups[target] = backupPath;
                    }
                }
                else if (force && previousOwner != mod.Id &&
                         state.Mods.TryGetValue(previousOwner, out var prevDep))
                {
                    plannedDisplaced[target] = previousOwner;
                    var prevSource = ResolveOwnerSource(previousOwner, prevDep, target, gameDir);
                    if (!string.IsNullOrEmpty(prevSource))
                    {
                        plannedDisplacedSources[target] = prevSource;
                    }
                }
            }

            if (writeJournal)
            {
                DeployJournal.Begin(mod, gameDir, targets.Select(t => t.Target), backups,
                    plannedDisplaced, plannedDisplacedSources, plannedSources);
            }

            foreach (var (src, target) in targets)
            {
                if (!File.Exists(src))
                {
                    Log.Warn($"模组文件缺失，跳过: {src}");
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    var previousOwner = DeployingModOfUnsafe(target);
                    if (force && previousOwner is not null && previousOwner != mod.Id
                        && state.Mods.TryGetValue(previousOwner, out var previousDeployment))
                    {
                        var previousSource = ResolveOwnerSource(previousOwner, previousDeployment, target, gameDir);
                        previousDeployment.Files.RemoveAll(f =>
                            string.Equals(f, target, StringComparison.OrdinalIgnoreCase));
                        displaced[target] = previousOwner;
                        if (!string.IsNullOrEmpty(previousSource))
                        {
                            displacedSources[target] = previousSource;
                        }
                        newlyDisplaced.Add((target, previousOwner, previousSource));
                    }

                    FileSafe.DeleteFileForce(target);
                }

                var linkedThisFile = false;
                if (allowHardLink && SameVolume(src, target))
                {
                    linkedThisFile = CreateHardLinkW(target, src, IntPtr.Zero);
                    if (!linkedThisFile)
                    {
                        File.Copy(src, target, overwrite: true);
                    }
                }
                else
                {
                    File.Copy(src, target, overwrite: true);
                }

                if (linkedThisFile) anyHardLinked = true;
                deployed.Add(target);
                sources[target] = src;
                progress?.Report($"部署 {deployed.Count}/{targets.Count}... {Path.GetFileName(target)}");
            }

            if (deployed.Count == 0)
            {
                throw new InvalidOperationException("模组库中所有源文件均缺失，无法部署。");
            }

            foreach (var (target, backupPath) in newBackups)
            {
                state.VanillaBackups[target] = backupPath;
            }

            state.Mods[mod.Id] = new DeployedMod
            {
                Files = deployed,
                DeployedAt = DateTimeOffset.Now,
                HardLinked = anyHardLinked,
                Backups = backups,
                Displaced = displaced,
                DisplacedSources = displacedSources,
                Sources = sources,
            };
            SaveDeployedTransactional();
            committed = true;
            if (writeJournal) DeployJournal.Complete();
        }
        catch (Exception ex) when (!committed)
        {
            Log.Error("启用模组失败: " + mod.Name, ex);
            state.Mods.Remove(mod.Id);
            var rollbackClean = true;
            foreach (var f in deployed)
            {
                TryDelete(f, gameDir);
            }
            // Restore only vanilla backups created during this failed attempt (keep existing ones intact).
            foreach (var (target, backup) in newBackups)
            {
                try
                {
                    if (!File.Exists(backup)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    FileSafe.ClearReadOnly(target);
                    File.Copy(backup, target, overwrite: true);
                    FileSafe.DeleteFileForce(backup);
                    state.VanillaBackups.Remove(target);
                }
                catch (Exception restoreError)
                {
                    rollbackClean = false;
                    Log.Warn($"回滚备份失败 {target}: {restoreError.Message}");
                }
            }
            // Restore displaced mod files and their Files entries so previous owners stay intact.
            foreach (var (target, ownerId, prevSource) in newlyDisplaced)
            {
                try
                {
                    if (!string.IsNullOrEmpty(prevSource) && File.Exists(prevSource))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        FileSafe.ClearReadOnly(target);
                        File.Copy(prevSource, target, overwrite: true);
                    }
                    if (state.Mods.TryGetValue(ownerId, out var ownerDep) &&
                        !ownerDep.Files.Contains(target, StringComparer.OrdinalIgnoreCase))
                    {
                        ownerDep.Files.Add(target);
                    }
                }
                catch (Exception restoreError)
                {
                    rollbackClean = false;
                    Log.Warn($"回滚被覆盖模组文件失败 {target}: {restoreError.Message}");
                }
            }
            CleanupBackupDir(mod.Id);
            if (writeJournal && rollbackClean) DeployJournal.Complete();
            return new DeployResult { Success = false, Error = ex.Message };
        }

        Ue4ssConfig.Apply(mod, gameDir, enabled: true);
        Log.Info($"已启用模组 {mod.Name}，部署 {deployed.Count} 个文件 (hardlink={anyHardLinked})");
        return new DeployResult { Success = true, DeployedFiles = deployed };
    }

    private static string? ResolveOwnerSource(string ownerId, DeployedMod ownerDeployment, string target, string gameDir)
    {
        if (ownerDeployment.Sources.TryGetValue(target, out var recordedSource) &&
            !string.IsNullOrEmpty(recordedSource) &&
            File.Exists(recordedSource))
        {
            return recordedSource;
        }
        var ownerRecord = State.Library.FirstOrDefault(m => m.Id == ownerId);
        if (ownerRecord is not null)
        {
            return ComputeTargets(ownerRecord, gameDir)
                .FirstOrDefault(t => string.Equals(t.Target, target, StringComparison.OrdinalIgnoreCase))
                .Source;
        }
        return null;
    }

    public static void Undeploy(string modId)
    {
        ExecuteSerialized(() =>
        {
            if (UndeployCore(modId, writeJournal: true))
            {
                MarkDeploymentChanged();
            }
            return true;
        });
    }

    private static bool UndeployCore(string modId, bool writeJournal)
    {
        if (IsDeployedStateBlocked(out var blockedError))
        {
            Log.Warn("拒绝停用模组: " + blockedError);
            return false;
        }
        var state = State.Deployed;
        if (!state.Mods.TryGetValue(modId, out var deployed)) return false;

        var record = State.Library.FirstOrDefault(m => m.Id == modId);
        var gameDir = State.GameDir;
        if (writeJournal)
        {
            DeployJournal.BeginUndeploy(record, modId, gameDir ?? "", deployed, state.VanillaBackups);
        }

        state.Mods.Remove(modId);

        // Splice 3-mod displacement chains (A -> B -> C): if a higher-priority mod C currently
        // claims a target with C.Displaced[target] == modId, point C at whoever modId displaced
        // so disabling C later restores A instead of dropping A and restoring vanilla.
        if (deployed.Displaced.Count > 0)
        {
            foreach (var other in state.Mods.Values)
            {
                foreach (var (target, prevOwner) in deployed.Displaced)
                {
                    if (other.Displaced.TryGetValue(target, out var displacedByOther) &&
                        string.Equals(displacedByOther, modId, StringComparison.OrdinalIgnoreCase))
                    {
                        other.Displaced[target] = prevOwner;
                        if (deployed.DisplacedSources.TryGetValue(target, out var prevSrc))
                        {
                            other.DisplacedSources[target] = prevSrc;
                        }
                    }
                }
            }
        }

        if (gameDir is not null)
        {
            // Only disable UE4SS mod folder names that are not still claimed by another enabled mod.
            var candidateNames = record is not null && record.Type != ModType.Ue4ssRuntime
                ? new HashSet<string>(Ue4ssConfig.ModNames(record), StringComparer.OrdinalIgnoreCase)
                : (record is null ? Ue4ssConfig.ModNamesFromPaths(deployed.Files) : new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (candidateNames.Count > 0)
            {
                var stillClaimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (otherId, otherDep) in state.Mods)
                {
                    var otherRecord = State.Library.FirstOrDefault(m => m.Id == otherId);
                    if (otherRecord is not null && otherRecord.Type != ModType.Ue4ssRuntime)
                    {
                        foreach (var n in Ue4ssConfig.ModNames(otherRecord)) stillClaimed.Add(n);
                    }
                    foreach (var n in Ue4ssConfig.ModNamesFromPaths(otherDep.Files)) stillClaimed.Add(n);
                }
                candidateNames.ExceptWith(stillClaimed);
                if (candidateNames.Count > 0)
                {
                    Ue4ssConfig.DisableNames(candidateNames, gameDir);
                }
            }
        }

        foreach (var file in deployed.Files)
        {
            TryDelete(file, gameDir);
        }
        // Restore displaced mods BEFORE checking vanilla backups so a still-enabled lower-priority
        // mod reclaims the path and keeps the vanilla backup alive until it too is disabled.
        RestoreDisplaced(deployed);
        RestoreBackups(modId, deployed, gameDir);
        SaveDeployedTransactional();
        if (writeJournal) DeployJournal.Complete();
        Log.Info($"已停用模组 {modId}，移除 {deployed.Files.Count} 个文件");
        return true;
    }

    /// <summary>Copy an overwritten game file into the backup store before replacing it.</summary>
    private static string? BackupFile(string target, string gameDir, string modId)
    {
        try
        {
            var rel = Path.GetRelativePath(gameDir, target);
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            {
                rel = Path.GetFileName(target);
            }

            var backup = Path.Combine(AppPaths.BackupsRoot, modId, rel);
            // Never overwrite an existing vanilla backup file (protects against crash-recovery re-deploy clobbering vanilla).
            if (File.Exists(backup))
            {
                return backup;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            FileSafe.ClearReadOnly(backup);
            File.Copy(target, backup, overwrite: false);
            Log.Info($"已备份游戏原文件: {target}");
            return backup;
        }
        catch (Exception ex)
        {
            Log.Warn($"备份游戏文件失败 {target}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Put back vanilla game files that were replaced, consulting both per-mod backups and the
    /// shared VanillaBackups map. Only restores when NO enabled mod still claims the target path;
    /// otherwise keeps the backup in VanillaBackups for the remaining owner.
    /// </summary>
    private static void RestoreBackups(string modId, DeployedMod deployed, string? gameDir)
    {
        var state = State.Deployed;
        var candidates = new Dictionary<string, string>(deployed.Backups, StringComparer.OrdinalIgnoreCase);
        foreach (var file in deployed.Files)
        {
            if (state.VanillaBackups.TryGetValue(file, out var shared))
            {
                candidates.TryAdd(file, shared);
            }
        }
        if (candidates.Count == 0) return;

        foreach (var (target, backup) in candidates)
        {
            try
            {
                if (!File.Exists(backup))
                {
                    state.VanillaBackups.Remove(target);
                    continue;
                }
                var owner = DeployingModOfUnsafe(target);
                if (owner is not null && owner != modId)
                {
                    // Another enabled mod still covers this vanilla path: preserve the backup under
                    // shared VanillaBackups (and also attach it to the current owner for compatibility).
                    state.VanillaBackups[target] = backup;
                    if (state.Mods.TryGetValue(owner, out var ownerDep))
                    {
                        ownerDep.Backups.TryAdd(target, backup);
                    }
                    Log.Info($"保留原文件备份 {target}: 当前由其它已启用模组接管");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                FileSafe.ClearReadOnly(target);
                if (File.Exists(target)) FileSafe.DeleteFileForce(target);
                File.Copy(backup, target, overwrite: true);
                FileSafe.DeleteFileForce(backup);
                state.VanillaBackups.Remove(target);
                Log.Info($"已恢复游戏原文件: {target}");
            }
            catch (Exception ex)
            {
                Log.Warn($"恢复游戏文件失败 {target}: {ex.Message}");
            }
        }

        CleanupBackupDir(modId);
    }

    /// <summary>When this mod took over another mod's file, give it back if that mod is still enabled.</summary>
    private static void RestoreDisplaced(DeployedMod deployed)
    {
        if (deployed.Displaced.Count == 0) return;
        var state = State;
        var gameDir = state.GameDir;

        foreach (var (target, ownerId) in deployed.Displaced)
        {
            try
            {
                if (!state.Deployed.Mods.ContainsKey(ownerId)) continue;
                if (DeployingModOfUnsafe(target) is not null) continue;

                var owner = state.Library.FirstOrDefault(m => m.Id == ownerId);
                string? source = null;
                if (owner is not null && gameDir is not null)
                {
                    source = ComputeTargets(owner, gameDir)
                        .FirstOrDefault(t => string.Equals(t.Target, target, StringComparison.OrdinalIgnoreCase)).Source;
                }
                if (string.IsNullOrEmpty(source) &&
                    deployed.DisplacedSources.TryGetValue(target, out var storedSource))
                {
                    source = storedSource;
                }
                if (string.IsNullOrEmpty(source) &&
                    state.Deployed.Mods.TryGetValue(ownerId, out var ownerDeploymentNow) &&
                    ownerDeploymentNow.Sources.TryGetValue(target, out var deployedSource))
                {
                    source = deployedSource;
                }
                if (string.IsNullOrEmpty(source) || !File.Exists(source)) continue;

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                FileSafe.ClearReadOnly(target);
                File.Copy(source, target, overwrite: true);
                if (state.Deployed.Mods.TryGetValue(ownerId, out var ownerDeployment) &&
                    !ownerDeployment.Files.Contains(target, StringComparer.OrdinalIgnoreCase))
                {
                    ownerDeployment.Files.Add(target);
                }
                Log.Info($"已恢复被覆盖的模组文件: {owner?.Name ?? ownerId} -> {target}");
            }
            catch (Exception ex)
            {
                Log.Warn($"恢复被覆盖文件失败 {target}: {ex.Message}");
            }
        }
    }

    private static void CleanupBackupDir(string modId)
    {
        try
        {
            var dir = Path.Combine(AppPaths.BackupsRoot, modId);
            if (!Directory.Exists(dir)) return;
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(p => p.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
            }
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex)
        {
            Log.Warn($"清理备份目录失败: {ex.Message}");
        }
    }

    private static void TryDelete(string file, string? gameDir = null)
    {
        try
        {
            if (!File.Exists(file)) return;
            FileSafe.DeleteFileForce(file);

            var protectedRoots = BuildProtectedRoots(gameDir ?? State.GameDir);
            var dir = Path.GetDirectoryName(file);
            while (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                var fullDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (protectedRoots.Contains(fullDir)) break;
                if (Directory.EnumerateFileSystemEntries(dir).Any()) break;
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"删除文件失败 {file}: {ex.Message}");
        }
    }

    private static HashSet<string> BuildProtectedRoots(string? gameDir)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                var full = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                roots.Add(full);
            }
            catch
            {
                // ignore
            }
        }

        Add(AppPaths.GameConfigDir);
        Add(Path.GetDirectoryName(AppPaths.GameConfigDir));
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            Add(gameDir);
            Add(Path.Combine(gameDir, "SB"));
            Add(Path.Combine(gameDir, "SB", "Content"));
            Add(Path.Combine(gameDir, "SB", "Content", "Paks"));
            Add(PaksModsDir(gameDir));
            Add(Path.Combine(gameDir, "SB", "Content", "Paks", "LogicMods"));
            Add(Path.Combine(gameDir, "SB", "Content", "Movies"));
            Add(Path.Combine(gameDir, "SB", "Binaries"));
            Add(BinariesDir(gameDir));
            Add(Path.Combine(BinariesDir(gameDir), "ue4ss"));
            Add(Ue4ssModsDir(gameDir));
        }
        return roots;
    }

    private static bool SameVolume(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetPathRoot(Path.GetFullPath(a)),
                Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Find files inside ~mods that this manager did not deploy.</summary>
    public static List<ExternalMod> ScanExternal(string gameDir)
    {
        var result = new List<ExternalMod>();
        var modsDir = PaksModsDir(gameDir);
        if (!Directory.Exists(modsDir)) return result;

        HashSet<string> managed;
        lock (FileLock)
        {
            managed = State.Deployed.Mods.Values
                .SelectMany(d => d.Files)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var groups = new Dictionary<string, (List<string> files, long size, string type)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(modsDir, "*", SearchOption.AllDirectories))
        {
            if (managed.Contains(file)) continue;
            var ext = Path.GetExtension(file).ToLowerInvariant();
            string key;
            string type;
            if (ext is ".pak" or ".ucas" or ".utoc")
            {
                key = "PAK: " + Path.GetFileNameWithoutExtension(file);
                type = "外部 PAK";
            }
            else
            {
                var rel = Path.GetRelativePath(modsDir, file);
                key = "文件夹: " + rel.Split('\\')[0];
                type = "外部资源";
            }
            var size = new FileInfo(file).Length;
            if (!groups.TryGetValue(key, out var g))
            {
                g = (new List<string>(), 0, type);
            }
            g.files.Add(file);
            groups[key] = (g.files, g.size + size, g.type);
        }

        foreach (var (key, value) in groups)
        {
            result.Add(new ExternalMod
            {
                Name = key[(key.IndexOf(':') + 1)..].Trim(),
                Type = value.type,
                Files = value.files,
                SizeBytes = value.size,
            });
        }
        return result.OrderBy(e => e.Name).ToList();
    }

    public static void DeleteExternal(ExternalMod external)
    {
        foreach (var f in external.Files)
        {
            TryDelete(f);
        }
        Log.Info($"已删除外部文件组: {external.Name}");
    }

    /// <summary>Build a readable conflict graph across currently enabled mods.</summary>
    public static ConflictReport BuildConflictReport(string gameDir)
    {
        var state = State;
        List<ModRecord> enabled;
        int deployedCount;
        lock (FileLock)
        {
            enabled = state.Library.Where(m => state.Deployed.Mods.ContainsKey(m.Id)).ToList();
            deployedCount = state.Deployed.Mods.Count;
        }
        var byFile = new Dictionary<string, List<ModRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in enabled)
        {
            try
            {
                foreach (var (_, target) in ComputeTargets(mod, gameDir))
                {
                    if (!byFile.TryGetValue(target, out var list))
                    {
                        list = new List<ModRecord>();
                        byFile[target] = list;
                    }
                    list.Add(mod);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("冲突分析失败: " + mod.Name + " " + ex.Message);
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var chains = new List<ConflictChain>();
        foreach (var (file, mods) in byFile)
        {
            if (mods.Count < 2) continue;
            var ordered = mods.OrderBy(m => m.Priority).ThenBy(m => m.Name).ToList();
            chains.Add(new ConflictChain
            {
                TargetPath = file,
                Mods = ordered.Select(m => m.Name).ToList(),
            });
            foreach (var mod in ordered)
            {
                counts.TryGetValue(mod.Id, out var c);
                counts[mod.Id] = c + 1;
            }
        }

        var threshold = Math.Max(2, State.Config.HighConflictThreshold);
        var stats = counts
            .Select(kv => new ModConflictStat
            {
                ModId = kv.Key,
                ModName = state.Library.FirstOrDefault(m => m.Id == kv.Key)?.Name ?? kv.Key,
                ConflictCount = kv.Value,
                IsHigh = kv.Value >= threshold,
            })
            .OrderByDescending(s => s.ConflictCount)
            .ToList();

        return new ConflictReport
        {
            DeployedCount = deployedCount,
            Chains = chains.OrderByDescending(c => c.Mods.Count).ThenBy(c => c.TargetPath).ToList(),
            HighConflictMods = stats,
        };
    }

    /// <summary>Undeploy and re-deploy every enabled mod in load-order priority.</summary>
    public static (int Deployed, int Failed) RedeployAll(string gameDir)
    {
        return ExecuteSerialized(() =>
        {
            var summary = RedeployAllCore(gameDir);
            MarkDeploymentChanged();
            return summary;
        });
    }

    private static (int Deployed, int Failed) RedeployAllCore(string gameDir)
    {
        if (IsDeployedStateBlocked(out var blockedError))
        {
            Log.Warn("拒绝重建部署: " + blockedError);
            return (0, 0);
        }
        var state = State;
        var enabled = state.Library.Where(m => state.Deployed.Mods.ContainsKey(m.Id))
            .OrderBy(m => m.Priority).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (enabled.Count == 0) return (0, 0);

        DeployJournal.BeginRedeploy(gameDir, enabled.Select(m => m.Id));
        foreach (var mod in enabled)
        {
            UndeployCore(mod.Id, writeJournal: false);
        }

        var ok = 0;
        var failed = 0;
        foreach (var mod in enabled)
        {
            var result = DeployCore(mod, gameDir, force: true, progress: null, writeJournal: false);
            if (result.Success) ok++;
            else failed++;
        }
        DeployJournal.Complete();
        Log.Info($"按加载顺序重建部署: 成功 {ok}，失败 {failed}");
        return (ok, failed);
    }

    public static bool IsUe4ssInstalled(string gameDir)
    {
        var binaries = BinariesDir(gameDir);
        var proxy = new[] { "dwmapi.dll", "xinput1_3.dll", "version.dll" }
            .Any(p => File.Exists(Path.Combine(binaries, p)));
        return proxy && Directory.Exists(Path.Combine(binaries, "ue4ss"));
    }
}
