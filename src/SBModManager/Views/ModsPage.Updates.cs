using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SBModManager.Models;
using SBModManager.Services;
using SBModManager.ViewModels;
using System.Text;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using SBModManager.Ui;


namespace SBModManager.Views;

public sealed partial class ModsPage
{
    private async void CheckOneUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
        if (_detailItem is ModItem item)
        {
            await CheckUpdateAsync(item);
        }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: CheckOneUpdate_Click", ex);
        }
    }

    private async void CheckAllUpdates_Click(object sender, RoutedEventArgs e)
    {
        try
        {
        var key = State.Config.NexusApiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            ShowMessage(InfoBarSeverity.Warning, Localization.T("缺少 Nexus API Key"), Localization.T("请先在「设置」中填写 Nexus API Key 才能检查更新。"));
            return;
        }

        var candidates = State.Library.Where(r => r.NexusModId is > 0).ToList();
        if (candidates.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Informational, Localization.T("没有可检查的模组"),
                Localization.T("只有通过 nxm:// 链接导入、带 Nexus 模组 ID 的模组才能自动检查更新。"));
            return;
        }

        SetBusy(true);
        var updates = 0;
        var errors = 0;
        try
        {
            foreach (var record in candidates)
            {
                if (record.IgnoreUpdate) continue;
                var domain = string.IsNullOrWhiteSpace(record.NexusDomain)
                    ? State.Config.NexusGameDomain
                    : record.NexusDomain!;
                var info = await NexusService.CheckAsync(record, key, domain);
                if (info.HasUpdate) updates++;
                if (!string.IsNullOrEmpty(info.Error)) errors++;
            }
        }
        finally
        {
            SetBusy(false);
        }

        foreach (var candidate in Mods)
        {
            candidate.Refresh();
        }
        UpdateDetails(ModList.SelectedItem as ModItem);

        var updated = candidates
            .Where(r => r.UpdateAvailable && !r.IgnoreUpdate)
            .Select(r => string.Format(Localization.T("「{0}」{1} → {2}"), r.Name,
                string.IsNullOrWhiteSpace(r.Version) ? Localization.T("未标注版本") : "v" + r.Version.TrimStart('v', 'V'),
                r.LatestVersion))
            .Take(8)
            .ToList();
        var detailText = updates > 0
            ? Localization.T("可更新的模组：") + "\n" + string.Join("\n", updated) +
              (updates > updated.Count ? "\n" + string.Format(Localization.T("…共 {0} 个"), updates) : "")
            : string.Format(Localization.T("已检查 {0} 个模组，没有发现更新。"), candidates.Count);
        if (errors > 0) detailText += "\n" + string.Format(Localization.T("{0} 个检查失败（见日志）。"), errors);

        ShowMessage(updates > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
            Localization.T("更新检查完成"), detailText);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: CheckAllUpdates_Click", ex);
        }
    }

    private async Task CheckUpdateAsync(ModItem item)
    {
        SetBusy(true);
        try
        {
            var domain = string.IsNullOrWhiteSpace(item.Record.NexusDomain)
                ? State.Config.NexusGameDomain
                : item.Record.NexusDomain!;
            var info = await NexusService.CheckAsync(item.Record, State.Config.NexusApiKey ?? "", domain);
            if (!string.IsNullOrEmpty(info.Error))
            {
                ShowMessage(InfoBarSeverity.Warning, Localization.T("检查更新失败"), info.Error);
            }
            else if (info.HasUpdate)
            {
                ShowMessage(InfoBarSeverity.Success, Localization.T("发现新版本"),
                    string.Format(Localization.T("「{0}」: {1} → {2}"), item.Name, info.CurrentVersion, info.LatestVersion) +
                    (string.IsNullOrWhiteSpace(info.PageUrl) ? "" : "\n" + info.PageUrl));
            }
            else
            {
                ShowMessage(InfoBarSeverity.Informational, Localization.T("已是最新"), string.Format(Localization.T("「{0}」没有检测到更新。"), item.Name));
            }
        }
        finally
        {
            SetBusy(false);
            item.Refresh();
            UpdateDetails(item);
        }
    }

    private void ShowConflicts_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureGame(out var gameDir)) return;

        var report = Deployer.BuildConflictReport(gameDir);
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(Localization.T("共 {0} 个文件被多个已启用模组同时写入。"), report.ConflictFileCount));

        if (report.HighConflictMods.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Localization.T("按冲突数量排序的模组（高冲突 = 更容易被覆盖）："));
            foreach (var stat in report.HighConflictMods.Take(12))
            {
                sb.AppendLine($"  {(stat.IsHigh ? "⚠" : "·")} {stat.ModName}  ×{stat.ConflictCount}");
            }
        }

        if (report.Chains.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine(Localization.T("当前已启用的模组之间没有文件级冲突。"));
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine(Localization.T("冲突链（左侧先加载，右侧覆盖左侧）："));
            foreach (var chain in report.Chains.Take(30))
            {
                sb.AppendLine();
                sb.AppendLine("  " + Path.GetFileName(chain.TargetPath));
                sb.AppendLine("    " + chain.ChainText);
            }
            if (report.Chains.Count > 30)
            {
                sb.AppendLine();
                sb.AppendLine(string.Format(Localization.T("…以及另外 {0} 个冲突文件"), report.Chains.Count - 30));
            }
        }

        var dialog = new ContentDialog
        {
            Title = Localization.T("冲突链分析"),
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                Content = new TextBlock
                {
                    Text = sb.ToString(),
                    FontFamily = new FontFamily("Consolas"),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
            },
            CloseButtonText = Localization.T("关闭"),
        };
        UiTask.Safe(() => Ui.Dialogs.ShowAsync(dialog, XamlRoot));
    }

    private async void ShowAssetConflicts_Click(object sender, RoutedEventArgs e)
    {
        try
        {
        var enabled = State.Library.Where(m => State.IsEnabled(m.Id)).ToList();
        if (enabled.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Informational, Localization.T("没有已启用的模组"), Localization.T("先启用模组再分析。"));
            return;
        }

        using var cts = new CancellationTokenSource();
        var analysisDone = false;
        var progressDialog = new ContentDialog
        {
            Title = Localization.T("资源级冲突分析"),
            Content = new TextBlock { Text = Localization.T("正在读取 pak 的 .utoc 资源清单…"), TextWrapping = TextWrapping.Wrap },
            CloseButtonText = Localization.T("取消"),
        };
        progressDialog.CloseButtonClick += (_, _) => cts.Cancel();
        progressDialog.Opened += (_, _) =>
        {
            if (analysisDone)
            {
                try { progressDialog.Hide(); } catch { /* ignore */ }
            }
        };
        var progressTask = Ui.Dialogs.ShowAsync(progressDialog, XamlRoot);

        List<AssetConflict> conflicts;
        try
        {
            conflicts = await Task.Run(() => PakInspector.FindAssetConflicts(enabled), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            analysisDone = true;
            try { progressDialog.Hide(); } catch { /* Opened will close it */ }
            try { await progressTask; } catch { /* ignore */ }
        }
        if (cts.IsCancellationRequested) return;

        if (conflicts.Count == 0)
        {
            await ShowInfoDialogAsync(Localization.T("资源级冲突分析"),
                Localization.T("没有发现同名资源。") + "\n\n" +
                Localization.T("注意：这是近似分析，只读取 .utoc 中明文存在的资源名；加密或压缩的 TOC 无法解析。"));
            return;
        }

        var list = new ListView
        {
            MaxHeight = 420,
            ItemsSource = conflicts.Take(200).Select(c => new AssetConflictItem
            {
                Asset = c.Asset,
                OrderText = string.Join(" → ", c.Owners),
                WinnerText = Localization.T("生效") + ": " + c.Winner,
            }).ToList(),
        };
        list.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <StackPanel Padding="0,6" Spacing="2">
                    <TextBlock Text="{Binding Asset}" TextTrimming="CharacterEllipsis" />
                    <TextBlock Text="{Binding OrderText}" Opacity="0.7" TextTrimming="CharacterEllipsis" />
                    <TextBlock Text="{Binding WinnerText}" Opacity="0.7" />
                </StackPanel>
            </DataTemplate>
            """);

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = string.Format(Localization.T("发现 {0} 个资源被多个模组包含（显示前 200 个）："), conflicts.Count),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(list);
        panel.Children.Add(new TextBlock
        {
            Text = Localization.T("「生效」是当前加载顺序下最终胜出的模组；调整「加载顺序」页或 PAK 前缀即可改变。") + "\n" +
                   Localization.T("注意：这是基于 .utoc 明文资源名的近似分析，加密/压缩的 TOC 无法读取。"),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
        });

        var dialog = new ContentDialog
        {
            Title = Localization.T("资源级冲突分析"),
            Content = panel,
            PrimaryButtonText = Localization.T("复制结果"),
            CloseButtonText = Localization.T("关闭"),
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var text = string.Join(Environment.NewLine, conflicts
                .Select(c => string.Format(Localization.T("{0} | {1} | 生效: {2}"),
                    c.Asset, string.Join(" -> ", c.Owners), c.Winner)));
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            args.Cancel = true;
        };
        await Ui.Dialogs.ShowAsync(dialog, XamlRoot);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: ShowAssetConflicts_Click", ex);
        }
    }

    private sealed class AssetConflictItem
    {
        public string Asset { get; init; } = "";
        public string OrderText { get; init; } = "";
        public string WinnerText { get; init; } = "";
    }

    private Task ShowInfoDialogAsync(string title, string message)
        => Ui.Dialogs.InfoAsync(XamlRoot, title, message);

    private async void UpdateMod_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_detailItem is not ModItem item) return;
            var record = item.Record;
            if (record.NexusModId is not > 0)
            {
                ShowMessage(InfoBarSeverity.Warning, Localization.T("无法更新"), Localization.T("这个模组没有 Nexus 模组 ID。"));
                return;
            }

            var confirm = new ContentDialog
            {
                Title = Localization.T("下载并更新"),
                Content = string.Format(Localization.T("将从 Nexus 下载最新主文件并替换「{0}」。"), record.Name) + "\n" +
                          Localization.T("标签、备注、加载顺序和启用状态会保留。"),
                PrimaryButtonText = Localization.T("更新"),
                CloseButtonText = Localization.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await Ui.Dialogs.ShowAsync(confirm, XamlRoot) != ContentDialogResult.Primary) return;

            SetBusy(true);
            try
            {
                var progress = new Progress<string>(text => ShowMessage(InfoBarSeverity.Informational, Localization.T("更新中"), text));
                var updated = await ModUpdater.UpdateAsync(record, State.Config.NexusApiKey ?? "",
                    State.Config.NexusApiKey, progress);
                ShowMessage(InfoBarSeverity.Success, Localization.T("更新完成"),
                    string.Format(Localization.T("「{0}」已更新到 {1}。"), updated.Name,
                        string.IsNullOrWhiteSpace(updated.Version) ? Localization.T("未标注版本") : "v" + updated.Version.TrimStart('v', 'V')));
            }
            catch (Exception ex)
            {
                Log.Error("模组更新失败", ex);
                ShowMessage(InfoBarSeverity.Error, Localization.T("更新失败"), ex.Message);
            }
            finally
            {
                SetBusy(false);
                Reload();
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: UpdateMod_Click", ex);
        }
    }

    private async void FillNexusVersions_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(State.Config.NexusApiKey))
            {
                ShowMessage(InfoBarSeverity.Warning, Localization.T("缺少 Nexus API Key"), Localization.T("请先在「设置」中填写 Nexus API Key。"));
                return;
            }

            SetBusy(true);
            try
            {
                var filled = await ModUpdater.FillVersionsAsync();
                Reload();
                ShowMessage(filled > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                    Localization.T("补全版本号"), filled > 0 ? string.Format(Localization.T("已补全 {0} 个模组的版本号。"), filled) : Localization.T("没有需要补全的版本号。"));
            }
            catch (Exception ex)
            {
                Log.Error("补全版本号失败", ex);
                ShowMessage(InfoBarSeverity.Error, Localization.T("补全失败"), ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: FillNexusVersions_Click", ex);
        }
    }

    private async void RenameNexusNames_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(State.Config.NexusApiKey))
            {
                ShowMessage(InfoBarSeverity.Warning, Localization.T("缺少 Nexus API Key"), Localization.T("请先在「设置」中填写 Nexus API Key。"));
                return;
            }

            SetBusy(true);
            try
            {
                var renamed = await ModUpdater.RenameGenericAsync();
                Reload();
                ShowMessage(renamed > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                    Localization.T("补全名称"), renamed > 0 ? string.Format(Localization.T("已从 N 网补全 {0} 个模组的名称。"), renamed) : Localization.T("没有需要补全的模组。"));
            }
            catch (Exception ex)
            {
                Log.Error("补全 N 网名称失败", ex);
                ShowMessage(InfoBarSeverity.Error, Localization.T("补全失败"), ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: RenameNexusNames_Click", ex);
        }
    }

    private void IgnoreUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_detailItem is not ModItem item) return;
        item.Record.IgnoreUpdate = !item.Record.IgnoreUpdate;
        ModStore.Save(item.Record);
        item.Refresh();
        UpdateDetails(item);
        ShowMessage(InfoBarSeverity.Informational, Localization.T("更新提示"),
            item.Record.IgnoreUpdate ? string.Format(Localization.T("已忽略「{0}」的更新提示。"), item.Name) : Localization.T("已恢复更新提示。"));
    }
}
