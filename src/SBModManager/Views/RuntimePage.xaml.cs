using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SBModManager.Models;
using SBModManager.Services;
using SBModManager.ViewModels;

namespace SBModManager.Views;

public sealed partial class RuntimePage : Page, ILanguageAwarePage
{
    public RuntimePage()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    public ObservableCollection<ModItem> Ue4ssMods { get; } = new();

    private IAppState State => AppServices.State;

    /// <summary>Re-render text this page built in code after a live language switch.</summary>
    public void OnLanguageChanged() => Refresh();

    private void Refresh()
    {
        var gameDir = State.GameDir;
        if (gameDir is null)
        {
            StatusLine.Text = Localization.T("尚未设置游戏目录。");
            PathLine.Text = Localization.T("请先在「设置」中指定游戏安装目录。");
            SetBadge(Ue4ssStatusBadge, Ue4ssStatusBadgeText, Localization.T("未配置"), "TextFillColorSecondaryBrush");
        }
        else if (Deployer.IsUe4ssInstalled(gameDir))
        {
            StatusLine.Text = Localization.T("已检测到 UE4SS 运行库 ✓（ue4ss 文件夹 + dwmapi.dll）");
            PathLine.Text = Deployer.BinariesDir(gameDir);
            SetBadge(Ue4ssStatusBadge, Ue4ssStatusBadgeText, Localization.T("已就绪"), "SystemFillColorSuccessBrush");
        }
        else
        {
            StatusLine.Text = Localization.T("未检测到 UE4SS 运行库。需要脚本模组时请先安装 UE4SS。");
            PathLine.Text = string.Format(Localization.T("预期位置: {0}"), Deployer.BinariesDir(gameDir));
            SetBadge(Ue4ssStatusBadge, Ue4ssStatusBadgeText, Localization.T("未安装"), "SystemFillColorCautionBrush");
        }

        Ue4ssMods.Clear();
        foreach (var record in State.Library.Where(r => r.Type is ModType.Ue4ss or ModType.Ue4ssRuntime))
        {
            Ue4ssMods.Add(new ModItem(record, State.IsEnabled(record.Id)));
        }
        Ue4ssList.ItemsSource = Ue4ssMods;
        EmptyHint.Visibility = Ue4ssMods.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        RefreshCompat();
    }

    /// <summary>
    /// Show whether the installed UE4SS carries a signature that breaks launching on the current
    /// game build, and offer the reversible one-click workaround right here (it must stay reachable
    /// after the crash dialog has been dismissed).
    /// </summary>
    private void RefreshCompat()
    {
        var status = Ue4ssCompatFix.Inspect(State.GameDir);
        CompatStatusLine.Text = status.State switch
        {
            Ue4ssCompatState.NoGameDir => Localization.T("尚未设置游戏目录。"),
            Ue4ssCompatState.NotInstalled => Localization.T("未检测到 UE4SS，无需修复。"),
            Ue4ssCompatState.Healthy => Localization.T("当前没有可修复的问题。"),
            Ue4ssCompatState.NeedsFix => string.Format(
                Localization.T("检测到失效签名 {0}，会导致游戏启动后立即退出。"),
                status.PendingSignature ?? ""),
            Ue4ssCompatState.Fixed => string.Format(
                Localization.T("已应用修复（{0}）。"), status.AppliedSignature ?? ""),
            _ => "",
        };

        CompatLogLine.Text = string.IsNullOrWhiteSpace(status.LogTail)
            ? ""
            : string.Format(Localization.T("UE4SS 日志最后一行: {0}"), status.LogTail);

        FixCompatButton.Visibility = status.CanApply ? Visibility.Visible : Visibility.Collapsed;
        RevertCompatButton.Visibility = status.CanRevert ? Visibility.Visible : Visibility.Collapsed;

        switch (status.State)
        {
            case Ue4ssCompatState.NeedsFix:
                SetBadge(CompatStatusBadge, CompatStatusBadgeText, Localization.T("需要修复"), "SystemFillColorCriticalBrush");
                break;
            case Ue4ssCompatState.Fixed:
                SetBadge(CompatStatusBadge, CompatStatusBadgeText, Localization.T("已修复"), "SystemFillColorSuccessBrush");
                break;
            case Ue4ssCompatState.Healthy:
                SetBadge(CompatStatusBadge, CompatStatusBadgeText, Localization.T("正常"), "SystemFillColorSuccessBrush");
                break;
            default:
                SetBadge(CompatStatusBadge, CompatStatusBadgeText, Localization.T("未安装"), "TextFillColorSecondaryBrush");
                break;
        }
    }

    private static void SetBadge(Border badge, TextBlock label, string text, string brushKey)
    {
        label.Text = text;
        if (Application.Current.Resources.TryGetValue(brushKey, out var value) &&
            value is Microsoft.UI.Xaml.Media.Brush brush)
        {
            label.Foreground = brush;
            badge.BorderBrush = brush;
        }
    }

    private async void FixCompat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true);
            var changed = Ue4ssCompatFix.Apply(State.GameDir, out var message);
            Refresh();
            var title = changed > 0 ? Localization.T("修复完成") : Localization.T("修复未完成");
            if (changed > 0)
            {
                message += "\n\n" + Localization.T(
                    "已应用修复，请启动游戏确认；若仍无法启动，可试着把 dwmapi.dll 改名以排除 UE4SS。");
            }
            await ShowInfoAsync(title, message);
        }
        catch (Exception ex)
        {
            Log.Error("应用 UE4SS 兼容修复失败", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RevertCompat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true);
            Ue4ssCompatFix.Revert(State.GameDir, out var message);
            Refresh();
            await ShowInfoAsync(Localization.T("撤销完成"), message);
        }
        catch (Exception ex)
        {
            Log.Error("撤销 UE4SS 兼容修复失败", ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void OpenBinaries_Click(object sender, RoutedEventArgs e)
    {
        if (State.GameDir is null) return;
        GameLocator.OpenFolder(Deployer.BinariesDir(State.GameDir));
    }

    private void OpenUe4ssMods_Click(object sender, RoutedEventArgs e)
    {
        if (State.GameDir is null) return;
        GameLocator.OpenFolder(Deployer.Ue4ssModsDir(State.GameDir));
    }

    // ---------------------------------------------------------------- UE4SS install

    private async void InstallUe4ss_Click(object sender, RoutedEventArgs e)
    {
        string? zip = null;
        try
        {
            if (State.GameDir is null)
            {
                await ShowInfoAsync(Localization.T("提示"), Localization.T("请先在「设置」中指定《剑星》游戏目录。"));
                return;
            }

            SetBusy(true);
            Ue4ssDownloadProgress.Visibility = Visibility.Visible;
            Ue4ssDownloadProgress.IsIndeterminate = true;
            Ue4ssDownloadProgress.Value = 0;
            ReleaseLine.Text = Localization.T("正在查询 GitHub 最新 Release…");
            var release = await GitHubService.GetLatestReleaseAsync(State.Config.Ue4ssRepository);
            var asset = GitHubService.PickUe4ssAsset(release)
                        ?? throw new InvalidOperationException(Localization.T("该 Release 中没有可用的 UE4SS zip 资源。"));

            ReleaseLine.Text = string.Format(Localization.T("正在下载 {0}（{1}）…"), asset.Name, release.TagName);
            Directory.CreateDirectory(AppPaths.TempRoot);
            zip = Path.Combine(AppPaths.TempRoot, "ue4ss-" + Guid.NewGuid().ToString("N")[..6] + ".zip");
            var progress = new Progress<double>(percent =>
            {
                Ue4ssDownloadProgress.IsIndeterminate = false;
                Ue4ssDownloadProgress.Value = percent;
                ReleaseLine.Text = string.Format(Localization.T("下载中 {0:0}% …"), percent);
            });
            await GitHubService.DownloadAsync(asset.DownloadUrl, zip, progress);
            Ue4ssDownloadProgress.IsIndeterminate = true;

            var summary = await InstallArchiveAsync(zip, release.TagName.TrimStart('v', 'V'),
                release.HtmlUrl, string.Format(Localization.T("已从 {0} 下载 {1}"), State.Config.Ue4ssRepository, asset.Name));
            ReleaseLine.Text = summary;
        }
        catch (Exception ex)
        {
            Log.Error("安装 UE4SS 失败", ex);
            ReleaseLine.Text = Localization.T("安装失败");
            await ShowInfoAsync(Localization.T("安装失败"), ex.Message);
        }
        finally
        {
            Ue4ssDownloadProgress.IsIndeterminate = false;
            Ue4ssDownloadProgress.Visibility = Visibility.Collapsed;
            SetBusy(false);
            if (zip is not null) ResumableDownloader.CleanupArtifacts(zip);
        }
    }

    private async void InstallLocalUe4ss_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (State.GameDir is null)
            {
                await ShowInfoAsync(Localization.T("提示"), Localization.T("请先在「设置」中指定《剑星》游戏目录。"));
                return;
            }

            IReadOnlyList<string> files;
            try
            {
                files = FileDialogService.PickFiles(
                    App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow),
                    Localization.T("选择 UE4SS 压缩包"),
                    new FileDialogService.DialogFilter(Localization.T("压缩包"), "*.zip;*.7z;*.rar"),
                    new FileDialogService.DialogFilter(Localization.T("所有文件"), "*.*"));
            }
            catch (Exception ex)
            {
                await ShowInfoAsync(Localization.T("选择文件失败"), ex.Message);
                return;
            }

            if (files.Count == 0) return;

            SetBusy(true);
            var archive = files[0];
            ReleaseLine.Text = string.Format(Localization.T("正在导入 {0} …"), Path.GetFileName(archive));
            var summary = await InstallArchiveAsync(archive,
                Path.GetFileNameWithoutExtension(archive), archive,
                string.Format(Localization.T("本地压缩包: {0}"), Path.GetFileName(archive)));
            ReleaseLine.Text = summary;
        }
        catch (Exception ex)
        {
            Log.Error("从本地安装 UE4SS 失败", ex);
            ReleaseLine.Text = Localization.T("安装失败");
            await ShowInfoAsync(Localization.T("安装失败"), ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Manual-install equivalent: take the archive's "ue4ss" folder + proxy dll and put them
    /// into SB/Binaries/Win64.
    /// </summary>
    private async Task<string> InstallArchiveAsync(string archive, string version, string sourceName, string sourceLabel)
    {
        var gameDir = State.GameDir ?? throw new InvalidOperationException(Localization.T("尚未设置游戏目录。"));

        var imported = await ModImporter.ImportArchiveAsync(archive, null);
        if (imported.Mod is null)
        {
            throw new InvalidOperationException(imported.Error ?? Localization.T("解压/导入失败。"));
        }

        var record = imported.Mod;
        var names = record.Files.Select(f => f.Replace('/', '\\')).ToList();
        var hasProxy = names.Any(f =>
        {
            var name = Path.GetFileName(f);
            return name.Equals("dwmapi.dll", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("xinput1_3.dll", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("version.dll", StringComparison.OrdinalIgnoreCase);
        });
        var hasUe4ssFolder = names.Any(f => f.Contains(@"ue4ss\", StringComparison.OrdinalIgnoreCase));

        if (!hasUe4ssFolder)
        {
            ModStore.Delete(record);
            throw new InvalidOperationException(Localization.T("这个压缩包不像 UE4SS：没有找到 `ue4ss` 文件夹。"));
        }

        record.Type = ModType.Ue4ssRuntime;
        record.Version = version;
        record.Name = "UE4SS " + version;
        record.GroupKey = "ue4ss";
        record.SourceName = sourceName;
        record.Description = State.Config.Ue4ssRepository;
        ModStore.Save(record);

        // Only replace previous UE4SS runtimes (never unrelated GameRoot mods), and roll back on failure.
        await Task.Run(() =>
        {
            var disabledPrev = new List<ModRecord>();
            foreach (var other in State.Library.Where(m =>
                         (m.Type == ModType.Ue4ssRuntime ||
                          string.Equals(m.GroupKey, "ue4ss", StringComparison.OrdinalIgnoreCase)) &&
                         m.Id != record.Id && State.IsEnabled(m.Id)).ToList())
            {
                Deployer.Undeploy(other.Id);
                disabledPrev.Add(other);
            }

            var deploy = Deployer.Deploy(record, gameDir, force: true);
            if (!deploy.Success)
            {
                foreach (var prev in disabledPrev)
                {
                    Deployer.Deploy(prev, gameDir, force: true);
                }
                throw new InvalidOperationException(deploy.Error ?? Localization.T("部署失败。"));
            }
        });

        State.ReloadLibrary();
        Refresh();

        var installedOk = Deployer.IsUe4ssInstalled(gameDir);
        var summary = string.Format(Localization.T("已安装 UE4SS {0} → SB\\Binaries\\Win64（{1} 个文件）"), version, record.Files.Count);

        var lines = new List<string>
        {
            sourceLabel,
            "",
            Localization.T("已按手动安装方式处理："),
            Localization.T("• ue4ss 文件夹 → SB\\Binaries\\Win64\\ue4ss"),
            hasProxy ? Localization.T("• dwmapi.dll → SB\\Binaries\\Win64\\dwmapi.dll") : Localization.T("• 压缩包里没有 dwmapi.dll / xinput1_3.dll"),
        };
        if (!installedOk)
        {
            lines.Add("");
            lines.Add(Localization.T("提示：没有检测到代理 DLL（dwmapi.dll 等），UE4SS 可能不会随游戏加载。"));
        }
        await ShowInfoAsync(Localization.T("UE4SS 已安装"), string.Join(Environment.NewLine, lines));
        return summary;
    }

    private void SetBusy(bool busy)
    {
        InstallUe4ssButton.IsEnabled = !busy;
        InstallLocalUe4ssButton.IsEnabled = !busy;
        CheckUe4ssButton.IsEnabled = !busy;
        FixCompatButton.IsEnabled = !busy;
        RevertCompatButton.IsEnabled = !busy;
    }

    // ---------------------------------------------------------------- version check

    private async void CheckUe4ss_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true);
            ReleaseLine.Text = Localization.T("正在查询 GitHub 最新 Release…");
            var release = await GitHubService.GetLatestReleaseAsync(State.Config.Ue4ssRepository);
            var asset = GitHubService.PickUe4ssAsset(release);
            var installed = State.Library
                .Where(m => m.Type == ModType.Ue4ssRuntime ||
                            string.Equals(m.GroupKey, "ue4ss", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Version)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct()
                .ToList();
            var installedText = installed.Count == 0 ? Localization.T("（未安装）") : string.Join(", ", installed);
            ReleaseLine.Text = string.Format(Localization.T("最新: {0}　已安装: {1}"), release.TagName, installedText);
            await ShowInfoAsync(Localization.T("UE4SS 版本"),
                string.Format(Localization.T("仓库: {0}\n最新 Release: {1}\n下载资源: {2}\n已安装版本: {3}\n\nRelease 页面: {4}"),
                    State.Config.Ue4ssRepository, release.TagName, asset?.Name ?? Localization.T("无"), installedText, release.HtmlUrl));
        }
        catch (Exception ex)
        {
            Log.Error("检查 UE4SS 版本失败", ex);
            ReleaseLine.Text = Localization.T("检查失败");
            await ShowInfoAsync(Localization.T("检查失败"), ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private Task ShowInfoAsync(string title, string message)
        => Ui.Dialogs.InfoAsync(XamlRoot, title, message);
}
