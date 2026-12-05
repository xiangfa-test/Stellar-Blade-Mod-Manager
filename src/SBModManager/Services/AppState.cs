using System.Text.Json;
using System.Text.Json.Nodes;
using SBModManager.Models;

namespace SBModManager.Services;

public sealed class AppState : IAppState
{
    public static AppState Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public AppConfig Config { get; private set; } = new();
    public DeployState Deployed { get; private set; } = new();
    public List<ModRecord> Library { get; private set; } = new();

    /// <summary>Set when deployed.json could not be read due to I/O error; avoids overwriting it with an empty state.</summary>
    private volatile bool _deployedLoadFailedByIo;

    public string? GameDir
        => GameLocator.IsValidGameDir(Config.GameDir) ? Config.GameDir : null;

    public void Load()
    {
        AppPaths.EnsureCreated();
        // Sweep temp files left behind by a save that was killed before its rename.
        FileSafe.CleanupStale(AppPaths.Root);

        var upgradeKeyToDpapi = false;
        if (File.Exists(AppPaths.ConfigFile))
        {
            try
            {
                var raw = FileSafe.ReadAllTextWithRetry(AppPaths.ConfigFile);
                var loaded = JsonSerializer.Deserialize<AppConfig>(raw, JsonOptions) ?? new();
                if (!string.IsNullOrWhiteSpace(loaded.NexusApiKey) &&
                    !loaded.NexusApiKey.StartsWith("dpapi:", StringComparison.Ordinal))
                {
                    upgradeKeyToDpapi = true;
                }
                loaded.NexusApiKey = CredentialProtector.Unprotect(loaded.NexusApiKey);
                Config = loaded;
            }
            catch (JsonException ex)
            {
                BackupCorruptFile(AppPaths.ConfigFile);
                Log.Warn("配置文件损坏，已备份并使用默认配置: " + ex.Message);
                Config = new();
            }
            catch (Exception ex)
            {
                Log.Warn("读取配置失败，使用默认配置: " + ex.Message);
                Config = new();
            }
        }

        _deployedLoadFailedByIo = false;
        if (File.Exists(AppPaths.StateFile))
        {
            try
            {
                var raw = FileSafe.ReadAllTextWithRetry(AppPaths.StateFile);
                Deployed = JsonSerializer.Deserialize<DeployState>(raw, JsonOptions) ?? new();
                NormalizeDeployState(Deployed);
            }
            catch (JsonException ex)
            {
                BackupCorruptFile(AppPaths.StateFile);
                Log.Warn("部署状态文件损坏，已备份: " + ex.Message);
                Deployed = new();
            }
            catch (Exception ex)
            {
                _deployedLoadFailedByIo = true;
                Log.Error("读取部署状态失败（可能被其他程序占用，已暂停覆写以防丢记录）", ex);
                Deployed = new();
            }
        }

        if (upgradeKeyToDpapi)
        {
            SaveConfig();
        }

        if (Config.AutoDetectGame && GameDir is null)
        {
            var found = GameLocator.AutoDetect();
            if (found is not null)
            {
                Config.GameDir = found;
                SaveConfig();
            }
        }

        ApplyConfiguredLibraryDir();

        ReloadLibrary();

        // One-time data migrations live in their own service so this class only loads/saves.
        Migrations.RunPending(this);

        Log.Info("数据目录: " + AppPaths.Root + (AppPaths.RootResolutionLog.Count > 1 ? " (候选: " + string.Join("; ", AppPaths.RootResolutionLog) + ")" : ""));
        Log.Info("模组库目录: " + AppPaths.ModsRoot + (AppPaths.IsCustomModsRoot ? " (自定义)" : " (默认)"));
        var version = typeof(AppState).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
        Log.Info($"剑星 MOD 管理器 {version} | 作者: xiangfa-test | 辅助开发: DeepSeek");
        Log.Info($"启动完成。游戏目录={GameDir ?? "(未设置)"}，库内模组={Library.Count}，已启用={Deployed.Mods.Count}");
    }

    private void ApplyConfiguredLibraryDir()
    {
        if (string.IsNullOrWhiteSpace(Config.LibraryDir))
        {
            AppPaths.SetCustomModsRoot(null);
            return;
        }

        var error = LibraryLocationService.ValidateTarget(
            Config.LibraryDir, GameDir, currentModsRoot: null, allowSameAsCurrent: true);
        if (error is not null)
        {
            // Keep Config.LibraryDir untouched so unplugging an external drive does not erase the setting.
            AppPaths.SetCustomModsRoot(null, error);
            Log.Warn($"自定义模组库目录不可用，本次已回退到默认目录: {Config.LibraryDir}（{error}）");
            return;
        }

        AppPaths.SetCustomModsRoot(Config.LibraryDir);
        try
        {
            Directory.CreateDirectory(AppPaths.ModsRoot);
            if (AppPaths.IsCustomModsRoot)
            {
                FileSafe.CleanupStale(AppPaths.ModsRoot);
            }
        }
        catch (Exception ex)
        {
            AppPaths.SetCustomModsRoot(null, ex.Message);
            Log.Warn($"无法访问自定义模组库目录，本次已回退到默认目录: {Config.LibraryDir}（{ex.Message}）");
        }
    }

    private static void NormalizeDeployState(DeployState state)
    {
        // Migrate legacy per-mod backups into the shared target-indexed VanillaBackups table so
        // disabling the earliest overlapping mod never loses the original game file backup.
        var merged = new Dictionary<string, string>(state.VanillaBackups, StringComparer.OrdinalIgnoreCase);
        foreach (var mod in state.Mods.Values)
        {
            foreach (var (target, backup) in mod.Backups)
            {
                if (!string.IsNullOrWhiteSpace(target) && !string.IsNullOrWhiteSpace(backup))
                {
                    merged.TryAdd(target, backup);
                }
            }
        }
        state.VanillaBackups = merged;
    }

    private static void BackupCorruptFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var dir = Path.GetDirectoryName(path) ?? AppPaths.Root;
            var name = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            var backup = Path.Combine(dir, $"{name}.corrupt-{stamp}{ext}");
            File.Copy(path, backup, overwrite: true);
            Log.Warn("已备份损坏的状态文件: " + backup);
        }
        catch (Exception ex)
        {
            Log.Warn($"备份损坏文件失败 {path}: {ex.Message}");
        }
    }

    public void ReloadLibrary() => Library = ModStore.LoadAll();

    /// <summary>Serialises config/state writes: the UI thread and background jobs can both save.</summary>
    private static readonly object SaveLock = new();

    public void SaveConfig()
    {
        lock (SaveLock)
        {
            try
            {
                // Protect the Nexus API key only in the serialized payload, keeping in-memory plaintext intact.
                var node = JsonSerializer.SerializeToNode(Config, JsonOptions) as JsonObject;
                if (node is not null && !string.IsNullOrWhiteSpace(Config.NexusApiKey))
                {
                    node[nameof(AppConfig.NexusApiKey)] = CredentialProtector.Protect(Config.NexusApiKey);
                }
                var json = node is not null
                    ? node.ToJsonString(JsonOptions)
                    : JsonSerializer.Serialize(Config, JsonOptions);
                FileSafe.WriteAllText(AppPaths.ConfigFile, json);
            }
            catch (Exception ex)
            {
                Log.Error("保存配置失败", ex);
            }
        }
    }

    public void SaveDeployed()
    {
        // Lock order is strictly StateSyncRoot -> SaveLock everywhere to prevent AB-BA deadlocks
        // while keeping snapshot serialization and disk writes in the exact same order.
        lock (Deployer.StateSyncRoot)
        {
            lock (SaveLock)
            {
                if (_deployedLoadFailedByIo)
                {
                    Log.Warn("跳过保存 deployed.json：启动时读取失败，为防止清空历史部署记录已拒绝覆写。");
                    return;
                }
                try
                {
                    var json = JsonSerializer.Serialize(Deployed, JsonOptions);
                    FileSafe.WriteAllText(AppPaths.StateFile, json);
                }
                catch (Exception ex)
                {
                    Log.Error("保存部署状态失败", ex);
                }
            }
        }
    }

    public bool IsEnabled(string modId)
    {
        lock (Deployer.StateSyncRoot)
        {
            return Deployed.Mods.ContainsKey(modId);
        }
    }

    public string PaksModsDir => GameDir is null ? "" : Deployer.PaksModsDir(GameDir);

    public string LibraryPath => AppPaths.ModsRoot;
}
