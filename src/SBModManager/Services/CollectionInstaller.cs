using SBModManager.Models;

namespace SBModManager.Services;

public sealed record CollectionInstallOptions(bool IncludeOptional, bool EnableAfter, bool SkipInstalled);

public sealed record CollectionInstallProgress(int Done, int Total, string Current, string Status);

public sealed class CollectionInstallReport
{
    public int Imported { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public bool Cancelled { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> ImportedIds { get; } = new();
}

/// <summary>
/// Downloads and imports the mod files of a Nexus collection. Shared by the Mods page
/// quick-import dialog and the dedicated Collections page.
/// </summary>
public static class CollectionInstaller
{

    /// <summary>Resolved live from the composition root, so tests can swap it via AppServices.WithState.</summary>
    private static IAppState State => AppServices.State;

    /// <summary>Tag given to mods the user imported manually, so they can be switched back to.</summary>
    public const string LocalTag = "合集:本地安装";

    public static string TagFor(NexusCollection collection) => "合集:" + collection.Name;

    public static bool IsCollectionTag(string tag)
        => tag.StartsWith("合集:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Enable every mod of one collection, optionally disabling mods from other collections first.
    /// This is the "switch back to my own mods" operation.
    /// </summary>
    public static (int Enabled, int Failed, List<string> Errors) Activate(string tag, bool exclusive)
    {
        var state = State;
        var errors = new List<string>();
        if (state.GameDir is not { } gameDir)
        {
            errors.Add("还没有设置游戏目录。");
            return (0, 0, errors);
        }

        var target = state.Library
            .Where(r => r.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (exclusive)
        {
            foreach (var other in state.Library.ToList())
            {
                if (other.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))) continue;
                if (!other.Tags.Any(IsCollectionTag)) continue;
                if (state.IsEnabled(other.Id))
                {
                    try
                    {
                        Deployer.Undeploy(other.Id);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{other.Name}: 停用失败（{ex.Message}）");
                    }
                }
            }
        }

        var enabled = 0;
        foreach (var record in target)
        {
            if (state.IsEnabled(record.Id))
            {
                enabled++;
                continue;
            }
            var result = ModActions.Enable(record, force: false);
            if (result.Success)
            {
                enabled++;
            }
            else
            {
                errors.Add($"{record.Name}: {result.Error ?? "文件冲突"}");
            }
        }

        state.ReloadLibrary();
        return (enabled, errors.Count, errors);
    }

    public static (int Disabled, List<string> Errors) Deactivate(string tag)
    {
        var state = State;
        var errors = new List<string>();
        var disabled = 0;
        foreach (var record in state.Library
                     .Where(r => r.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
                     .ToList())
        {
            if (!state.IsEnabled(record.Id)) continue;
            try
            {
                Deployer.Undeploy(record.Id);
                disabled++;
            }
            catch (Exception ex)
            {
                errors.Add($"{record.Name}: {ex.Message}");
            }
        }
        state.ReloadLibrary();
        return (disabled, errors);
    }

    /// <summary>
    /// One-time migration for libraries created before the local collection existed:
    /// mods without any collection tag become part of "本地安装".
    /// </summary>
    public static int MigrateUntaggedToLocal(IAppState? stateOverride = null)
    {
        var state = stateOverride ?? State;
        var migrated = 0;
        foreach (var record in state.Library)
        {
            if (record.Tags.Any(IsCollectionTag)) continue;
            record.Tags.Add(LocalTag);
            ModStore.Save(record);
            migrated++;
        }
        if (migrated > 0)
        {
            state.ReloadLibrary();
            Log.Info($"已把 {migrated} 个旧模组归入「{LocalTag}」合集");
        }
        return migrated;
    }

    /// <summary>Tag a manually imported mod as part of the local collection (unless it already has one).</summary>
    public static void TagAsLocal(ModRecord record, bool persist = true)
    {
        if (record.Tags.Any(IsCollectionTag)) return;
        record.Tags.Add(LocalTag);
        if (persist)
        {
            ModStore.Save(record);
        }
    }

    public static async Task<CollectionInstallReport> InstallAsync(
        NexusCollection collection,
        CollectionInstallOptions options,
        IProgress<CollectionInstallProgress>? progress,
        CancellationToken ct)
    {
        var state = State;
        var report = new CollectionInstallReport();
        var selected = collection.Mods
            .Where(m => options.IncludeOptional || !m.Optional)
            .ToList();
        if (selected.Count == 0)
        {
            return report;
        }

        var apiKey = state.Config.NexusApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            report.Failed = selected.Count;
            report.Errors.Add("未配置 Nexus API Key（设置 → 网络与集成）。");
            return report;
        }

        var gameDir = state.GameDir;
        var enableAfter = options.EnableAfter && gameDir is not null;
        var tag = TagFor(collection);

        var consecutivePremiumRefusals = 0;
        for (var i = 0; i < selected.Count; i++)
        {
            if (ct.IsCancellationRequested)
            {
                report.Cancelled = true;
                break;
            }

            var mod = selected[i];
            progress?.Report(new CollectionInstallProgress(i, selected.Count, mod.DisplayName, "准备下载…"));

            if (options.SkipInstalled)
            {
                var existing = state.Library.FirstOrDefault(r => r.NexusModId == mod.ModId && r.NexusFileId == mod.FileId);
                if (existing is not null)
                {
                    if (!existing.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Tags.Add(tag);
                        ModStore.Save(existing);
                    }
                    report.Skipped++;
                    continue;
                }
            }

            string? temp = null;
            try
            {
                progress?.Report(new CollectionInstallProgress(i, selected.Count, mod.DisplayName, "获取下载地址…"));
                var uri = await NexusService.GetDownloadLinkAsync(
                    collection.GameDomain, mod.ModId, mod.FileId, apiKey, ct: ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(uri))
                {
                    report.Failed++;
                    report.Errors.Add($"{mod.DisplayName}: Nexus 没有返回直链");
                    consecutivePremiumRefusals++;
                    if (consecutivePremiumRefusals >= 2)
                    {
                        report.Errors.Add("连续多次被 Nexus 拒绝直链（免费账号通常不支持批量 API 下载），已停止剩余请求，请改用「复制模组链接」。");
                        break;
                    }
                    continue;
                }
                consecutivePremiumRefusals = 0;

                Directory.CreateDirectory(AppPaths.TempRoot);
                temp = Path.Combine(AppPaths.TempRoot, $"collection-{mod.ModId}-{mod.FileId}.zip");
                progress?.Report(new CollectionInstallProgress(i, selected.Count, mod.DisplayName, "下载中…"));
                await GitHubService.DownloadAsync(uri, temp, ct: ct).ConfigureAwait(false);

                progress?.Report(new CollectionInstallProgress(i, selected.Count, mod.DisplayName, "解压并导入…"));
                var imported = await ModImporter.ImportArchiveAsync(temp, null).ConfigureAwait(false);
                if (imported.Mod is null)
                {
                    report.Failed++;
                    report.Errors.Add($"{mod.DisplayName}: {imported.Error}");
                    continue;
                }

                var record = imported.Mod;
                if (!string.IsNullOrWhiteSpace(mod.DisplayName))
                {
                    record.Name = mod.DisplayName.Trim();
                }
                record.NexusModId = mod.ModId;
                record.NexusFileId = mod.FileId;
                record.NexusDomain = collection.GameDomain;
                // Compute GroupKey AFTER NexusModId is assigned so Nexus mods use nxm:<id> grouping.
                record.GroupKey = ModImporter.GroupKeyFor(record.Name, record.NexusModId);
                if (!string.IsNullOrWhiteSpace(mod.Version))
                {
                    record.Version = mod.Version;
                }
                if (!record.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    record.Tags.Add(tag);
                }
                record.Notes = $"来自 Nexus 合集「{collection.Name}」(rev {collection.RevisionNumber})" +
                               Environment.NewLine + collection.PageUrl;
                ModStore.Save(record);
                // Refresh library immediately so subsequent mods in this collection get distinct priorities
                // and dependency / same-group checks see mods just imported earlier in the loop.
                state.ReloadLibrary();

                if (enableAfter)
                {
                    progress?.Report(new CollectionInstallProgress(i, selected.Count, mod.DisplayName, "部署中…"));
                    var deployed = await Task.Run(() => ModActions.Enable(record, force: false), ct).ConfigureAwait(false);
                    if (!deployed.Success)
                    {
                        report.Errors.Add($"{mod.DisplayName}: 已导入，但启用失败（{deployed.Error}）");
                    }
                }

                report.Imported++;
                report.ImportedIds.Add(record.Id);
            }
            catch (OperationCanceledException)
            {
                report.Cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Errors.Add($"{mod.DisplayName}: {ex.Message}");
                if (Ui.DownloadFallbackController.IsPremiumOnly(ex.Message))
                {
                    consecutivePremiumRefusals++;
                    if (consecutivePremiumRefusals >= 2)
                    {
                        report.Errors.Add("当前账号无 Nexus API 直链权限（403 / Premium 限制），已提前停止以避免耗尽配额。");
                        break;
                    }
                }
            }
            finally
            {
                if (temp is not null)
                {
                    ResumableDownloader.CleanupArtifacts(temp);
                }
            }

            try
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                report.Cancelled = true;
                break;
            }
        }

        state.ReloadLibrary();
        progress?.Report(new CollectionInstallProgress(
            report.Imported + report.Skipped + report.Failed, selected.Count, "", "完成"));
        return report;
    }

    /// <summary>Collection tags currently present in the library, with mod counts.</summary>
    public static List<(string Tag, string Name, int Count)> InstalledCollections()
    {
        return State.Library
            .SelectMany(r => r.Tags
                .Where(t => t.StartsWith("合集:", StringComparison.OrdinalIgnoreCase))
                .Select(t => (Tag: t, Mod: r)))
            .GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Key["合集:".Length..], g.Count()))
            .OrderByDescending(x => x.Item3)
            .ToList();
    }
}
