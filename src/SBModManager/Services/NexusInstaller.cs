using SBModManager.Models;

namespace SBModManager.Services;

/// <summary>Downloads a Nexus file and imports it into the local library.</summary>
public static class NexusInstaller
{
    public static async Task<(ModRecord? Mod, string? Error)> InstallAsync(string domain, int modId,
        NexusModDetail? detail, string apiKey, IProgress<string>? progress = null,
        CancellationToken ct = default, NexusFileInfo? specificFile = null)
    {
        string? temp = null;
        try
        {
            NexusFileInfo? target = specificFile;
            if (target is null)
            {
                var files = detail?.Files is { Count: > 0 } known
                    ? known
                    : await NexusService.GetFilesAsync(domain, modId, apiKey, ct).ConfigureAwait(false);
                // MAIN 类优先：可选补丁/旧版本的时间戳更新，不能直接当主文件下载。
                target = NexusService.SelectLatestFile(files, $"mods/{modId}");
            }
            if (target is null) return (null, "该模组没有可下载的主文件。");

            progress?.Report(Localization.T("获取下载地址…"));
            var uri = await NexusService.GetDownloadLinkAsync(domain, modId, target.FileId, apiKey, ct: ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(uri))
            {
                return (null, "Nexus 没有返回下载地址（免费账号可能受限 / Premium 权限不足），请改用网页下载。");
            }

            Directory.CreateDirectory(AppPaths.TempRoot);
            temp = Path.Combine(AppPaths.TempRoot, $"nexus-{modId}-{target.FileId}.zip");
            progress?.Report(Localization.T("下载中…"));
            var dlProgress = progress is null
                ? null
                : new Progress<double>(pct => progress.Report(string.Format(Localization.T("下载中 {0:0}% …"), pct)));
            await ResumableDownloader.DownloadAsync(uri, temp, dlProgress, ct).ConfigureAwait(false);

            progress?.Report(Localization.T("导入中…"));
            var imported = await ModImporter.ImportArchiveAsync(temp, null).ConfigureAwait(false);
            if (imported.Mod is null)
            {
                return (null, imported.Error ?? "导入失败。");
            }

            var record = imported.Mod;
            record.NexusModId = modId;
            record.NexusFileId = target.FileId;
            record.NexusDomain = domain;
            if (!string.IsNullOrWhiteSpace(target.Version)) record.Version = target.Version;
            if (detail is not null)
            {
                record.Name = specificFile is not null && !string.IsNullOrWhiteSpace(target.Name) &&
                              !string.Equals(target.Name, detail.Name, StringComparison.OrdinalIgnoreCase)
                    ? $"{detail.Name} - {target.Name}"
                    : detail.Name;
                record.NexusThumbnailUrl = detail.PictureUrl;
                if (string.IsNullOrWhiteSpace(record.Version) && !string.IsNullOrWhiteSpace(detail.Version))
                {
                    record.Version = detail.Version;
                }
            }
            record.GroupKey = ModImporter.GroupKeyFor(record.Name, record.NexusModId);
            CollectionInstaller.TagAsLocal(record);
            ModStore.Save(record);
            AppServices.State.ReloadLibrary();

            progress?.Report(Localization.T("完成"));
            return (record, null);
        }
        catch (OperationCanceledException)
        {
            return (null, "已取消下载。");
        }
        catch (Exception ex)
        {
            Log.Error("N 网下载导入失败", ex);
            return (null, ex.Message);
        }
        finally
        {
            if (temp is not null)
            {
                ResumableDownloader.CleanupArtifacts(temp);
            }
        }
    }
}
