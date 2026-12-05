using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SBModManager.Models;
using SBModManager.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using SBModManager.Ui;

namespace SBModManager.Views;

public sealed class CollectionModRow
{
    public string Name { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string SizeText { get; set; } = "";
    public string InstalledText { get; set; } = "";
    public int ModId { get; set; }
    public int FileId { get; set; }
}

public sealed class InstalledCollectionRow
{
    public string Tag { get; set; } = "";
    public string Name { get; set; } = "";
    public string CountText { get; set; } = "";
}

public sealed partial class CollectionsPage : Page, ILanguageAwarePage
{
    private NexusCollection? _collection;
    private bool _suppressRevision;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _parseCts;
    private int _parseGeneration;
    private bool _busy;

    public ObservableCollection<CollectionModRow> Mods { get; } = new();
    public ObservableCollection<InstalledCollectionRow> Installed { get; } = new();
    public ObservableCollection<string> Recent { get; } = new();

    private static IAppState State => AppServices.State;

    private static readonly Queue<string> Pending = new();
    private static readonly object PendingLock = new();
    private bool _drainingPending;

    /// <summary>Queue a collection to open (safe before the page exists).</summary>
    public static void QueueOpen(string input)
    {
        lock (PendingLock)
        {
            Pending.Enqueue(input);
        }
    }

    public void HandlePendingOpen()
    {
        if (!IsLoaded || _drainingPending) return;
        UiTask.Safe(DrainPendingOpenAsync);
    }

    private async Task DrainPendingOpenAsync()
    {
        if (_drainingPending) return;
        _drainingPending = true;
        try
        {
            while (true)
            {
                string next;
                lock (PendingLock)
                {
                    if (Pending.Count == 0) return;
                    next = Pending.Dequeue();
                }
                try
                {
                    await LoadAsync(next);
                }
                catch (Exception ex)
                {
                    Log.Error("打开合集失败", ex);
                }
            }
        }
        finally
        {
            _drainingPending = false;
            bool hasMore;
            lock (PendingLock)
            {
                hasMore = Pending.Count > 0;
            }
            if (hasMore && IsLoaded)
            {
                UiTask.Safe(DrainPendingOpenAsync);
            }
        }
    }

    public async Task LoadAsync(string input)
    {
        UrlBox.Text = input;
        await ParseAsync(input);
    }

    public CollectionsPage()
    {
        InitializeComponent();
        ModsList.ItemsSource = Mods;
        InstalledList.ItemsSource = Installed;
        RecentList.ItemsSource = Recent;
        Loaded += (_, _) =>
        {
            RefreshInstalled();
            HandlePendingOpen();
            if (Program.TakeCollectionSlug() is { Length: > 0 } slug)
            {
                UiTask.Safe(() => LoadAsync(slug));
            }
        };
    }

    private async void Parse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ParseAsync(UrlBox.Text);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Parse_Click", ex);
        }
    }

    private async void UrlBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        try
        {
            await ParseAsync(UrlBox.Text);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: UrlBox_KeyDown", ex);
        }
    }

    private async Task ParseAsync(string input, int? revision = null)
    {
        if (_busy) return;
        input = (input ?? "").Trim();
        if (input.Length == 0)
        {
            StatusLine.Text = Localization.T("先粘贴一个 Nexus 合集链接。");
            return;
        }

        _parseCts?.Cancel();
        _parseCts?.Dispose();
        _parseCts = new CancellationTokenSource();
        var ct = _parseCts.Token;
        var gen = ++_parseGeneration;

        ParseButton.IsEnabled = false;
        StatusLine.Text = Localization.T("正在解析合集…");
        try
        {
            var collection = await NexusService.GetCollectionAsync(input, State.Config.NexusApiKey, revision, ct);
            if (gen != _parseGeneration || ct.IsCancellationRequested) return;
            _collection = collection;
            ShowCollection(collection);
            RememberCollection(input);
            StatusLine.Text = string.Format(Localization.T("已解析「{0}」：{1} 个模组（rev {2}）。"), collection.Name, collection.Mods.Count, collection.RevisionNumber);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer parse request
        }
        catch (Exception ex)
        {
            if (gen != _parseGeneration) return;
            Log.Error("解析合集失败", ex);
            StatusLine.Text = Localization.T("解析失败: ") + ex.Message;
        }
        finally
        {
            if (gen == _parseGeneration && !_busy)
            {
                ParseButton.IsEnabled = true;
            }
        }
    }

    private void ShowCollection(NexusCollection collection)
    {
        CollectionCard.Visibility = Visibility.Visible;
        ModsCard.Visibility = Visibility.Visible;

        CollectionName.Text = collection.Name;
        CollectionMeta.Text = string.Format(Localization.T("作者: {0}  ·  版本 {1}  ·  "), collection.Author, collection.RevisionNumber) +
                              string.Format(Localization.T("{0} 个模组  ·  {1}"), collection.ModCount, collection.SizeText);
        CollectionSummary.Text = collection.Summary;
        CollectionSummary.Visibility = string.IsNullOrWhiteSpace(collection.Summary)
            ? Visibility.Collapsed
            : Visibility.Visible;

        _suppressRevision = true;
        try
        {
            var revisions = collection.Revisions.Count > 0
                ? collection.Revisions
                : new List<int> { collection.RevisionNumber };
            RevisionBox.ItemsSource = revisions.Select(r => $"rev {r}").ToList();
            RevisionBox.SelectedIndex = Math.Max(0, revisions.IndexOf(collection.RevisionNumber));
        }
        finally
        {
            _suppressRevision = false;
        }

        IncludeOptionalBox.Content = string.Format(Localization.T("包含可选模组（{0} 个）"), collection.OptionalCount);
        if (collection.OptionalCount == 0)
        {
            IncludeOptionalBox.IsChecked = false;
            IncludeOptionalBox.IsEnabled = false;
        }
        else
        {
            IncludeOptionalBox.IsEnabled = true;
        }

        RefreshMods(collection);
    }

    private void RefreshMods(NexusCollection collection)
    {
        Mods.Clear();
        foreach (var mod in collection.Mods)
        {
            var installed = State.Library.Any(r =>
                r.NexusModId == mod.ModId && r.NexusFileId == mod.FileId);
            var subtitle = string.IsNullOrWhiteSpace(mod.Version) ? mod.FileName : mod.Version;
            if (mod.Optional) subtitle += Localization.T("  ·  可选");
            Mods.Add(new CollectionModRow
            {
                Name = mod.DisplayName,
                Subtitle = subtitle,
                SizeText = mod.SizeText,
                InstalledText = installed ? Localization.T("已安装") : "",
                ModId = mod.ModId,
                FileId = mod.FileId,
            });
        }
    }

    private void CollectionMod_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not CollectionModRow row || row.ModId <= 0) return;
        Frame.Navigate(typeof(NexusDetailPage), new NexusDetailArgs
        {
            ModId = row.ModId,
            Name = row.Name,
        });
    }

    private async void RevisionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRevision || _busy || Localization.IsApplying || _collection is null) return;
        if (RevisionBox.SelectedIndex < 0) return;

        var revisions = _collection.Revisions.Count > 0
            ? _collection.Revisions
            : new List<int> { _collection.RevisionNumber };
        if (RevisionBox.SelectedIndex >= revisions.Count) return;
        var revision = revisions[RevisionBox.SelectedIndex];
        if (revision == _collection.RevisionNumber) return;

        try
        {
            await ParseAsync(_collection.PageUrl, revision);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: RevisionBox_SelectionChanged", ex);
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy || _collection is null) return;

            if (string.IsNullOrWhiteSpace(State.Config.NexusApiKey))
            {
                var dialog = new ContentDialog
                {
                    Title = Localization.T("需要 Nexus API Key"),
                    Content = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = Localization.T("合集批量下载需要 Nexus API Key（设置 → 网络与集成）。") + "\n" +
                               Localization.T("Nexus 的直链接口通常要求 Premium 账号；免费账号可以先「复制模组链接」再手动下载。"),
                    },
                    PrimaryButtonText = Localization.T("复制模组链接"),
                    CloseButtonText = Localization.T("关闭"),
                };
                if (await Ui.Dialogs.ShowAsync(dialog, XamlRoot) == ContentDialogResult.Primary)
                {
                    CopyLinks();
                }
                return;
            }

            var options = new CollectionInstallOptions(
                IncludeOptionalBox.IsChecked == true,
                EnableAfterBox.IsChecked == true,
                SkipInstalledBox.IsChecked == true);

            _busy = true;
            _cts = new CancellationTokenSource();
            SetRunning(true);
            InstallProgress.Visibility = Visibility.Visible;
            InstallProgress.Value = 0;
            InstallProgress.Maximum = 1;
            ProgressText.Text = Localization.T("准备下载…");

            var progress = new Progress<CollectionInstallProgress>(p =>
            {
                InstallProgress.Maximum = Math.Max(1, p.Total);
                InstallProgress.Value = p.Done;
                ProgressText.Text = $"{p.Done}/{p.Total}" +
                                    (string.IsNullOrWhiteSpace(p.Current) ? "" : $"  {p.Current}") +
                                    (string.IsNullOrWhiteSpace(p.Status) ? "" : $"  ·  {p.Status}");
            });

            try
            {
                var report = await CollectionInstaller.InstallAsync(_collection, options, progress, _cts.Token);
                await ShowReportAsync(_collection, report);
            }
            catch (Exception ex)
            {
                Log.Error("安装合集失败", ex);
                ProgressText.Text = Localization.T("安装失败: ") + ex.Message;
            }
            finally
            {
                _busy = false;
                SetRunning(false);
                _cts?.Dispose();
                _cts = null;
                RefreshInstalled();
                if (_collection is not null) RefreshMods(_collection);
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Install_Click", ex);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        ProgressText.Text = Localization.T("正在停止…");
    }

    private void SetRunning(bool running)
    {
        InstallButton.IsEnabled = !running;
        ParseButton.IsEnabled = !running;
        CancelButton.IsEnabled = running;
        IncludeOptionalBox.IsEnabled = !running && (_collection?.OptionalCount ?? 0) > 0;
        SkipInstalledBox.IsEnabled = !running;
        EnableAfterBox.IsEnabled = !running;
        RevisionBox.IsEnabled = !running;
        RecentList.IsEnabled = !running;
        InstalledList.IsEnabled = !running;
    }

    private async Task ShowReportAsync(NexusCollection collection, CollectionInstallReport report)
    {
        var lines = new List<string>
        {
            string.Format(Localization.T("合集「{0}」"), collection.Name),
            string.Format(Localization.T("导入 {0} 个，跳过 {1} 个，失败 {2} 个。"), report.Imported, report.Skipped, report.Failed),
        };
        if (report.Cancelled)
        {
            lines.Add(Localization.T("（已按请求停止）"));
        }
        if (report.Errors.Count > 0)
        {
            lines.Add("");
            lines.AddRange(report.Errors.Take(10));
            if (report.Errors.Count > 10)
            {
                lines.Add(string.Format(Localization.T("…以及另外 {0} 条失败"), report.Errors.Count - 10));
            }
        }

        var hasErrors = report.Failed > 0 || report.Errors.Count > 0;
        var dialog = new ContentDialog
        {
            Title = hasErrors ? Localization.T("合集安装完成（有失败）") : Localization.T("合集安装完成"),
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = new TextBlock
                {
                    Text = string.Join(Environment.NewLine, lines),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
            },
            PrimaryButtonText = Localization.T("查看合集模组"),
            CloseButtonText = Localization.T("关闭"),
        };
        var result = await Ui.Dialogs.ShowAsync(dialog, XamlRoot);
        if (result == ContentDialogResult.Primary)
        {
            (App.MainWindow as MainWindow)?.OpenModsWithFilter(CollectionInstaller.TagFor(collection));
        }
    }

    private void CopyLinks_Click(object sender, RoutedEventArgs e) => CopyLinks();

    private void CopyLinks()
    {
        if (_collection is null) return;
        try
        {
            var text = string.Join(Environment.NewLine, _collection.Mods
                .Select(m => $"{m.DisplayName}\t{m.PageUrl}"));
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            StatusLine.Text = string.Format(Localization.T("已复制 {0} 个模组页面链接。"), _collection.Mods.Count);
        }
        catch (Exception ex)
        {
            StatusLine.Text = Localization.T("复制失败: ") + ex.Message;
        }
    }

    private async void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = _collection?.PageUrl;
            if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(UrlBox.Text))
            {
                url = UrlBox.Text.Trim();
            }
            if (string.IsNullOrWhiteSpace(url)) return;
            await SafeUri.LaunchHttpAsync(url);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: OpenPage_Click", ex);
        }
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(StandardDataFormats.Text))
            {
                UrlBox.Text = (await view.GetTextAsync()).Trim();
            }
        }
        catch (Exception ex)
        {
            StatusLine.Text = Localization.T("读取剪贴板失败: ") + ex.Message;
        }
    }

    /// <summary>Re-render text this page built in code after a live language switch.</summary>
    public void OnLanguageChanged()
    {
        RefreshInstalled();
        if (_collection is not null) ShowCollection(_collection);
    }

    private void RefreshInstalled()
    {
        Installed.Clear();
        var groups = CollectionInstaller.InstalledCollections();
        var localCount = groups
            .Where(g => string.Equals(g.Tag, CollectionInstaller.LocalTag, StringComparison.OrdinalIgnoreCase))
            .Select(g => g.Count)
            .FirstOrDefault();
        var localEnabled = State.Library
            .Where(r => r.Tags.Any(t => string.Equals(t, CollectionInstaller.LocalTag, StringComparison.OrdinalIgnoreCase)))
            .Count(r => State.IsEnabled(r.Id));

        // The built-in "local installs" collection is always present, even when empty.
        Installed.Add(new InstalledCollectionRow
        {
            Tag = CollectionInstaller.LocalTag,
            Name = Localization.T("本地安装（自己导入的模组）"),
            CountText = string.Format(Localization.T("{0} 个模组"), localCount) + (localCount > 0 ? string.Format(Localization.T("，已启用 {0}"), localEnabled) : ""),
        });
        foreach (var (tag, name, count) in groups
                     .Where(g => !string.Equals(g.Tag, CollectionInstaller.LocalTag, StringComparison.OrdinalIgnoreCase)))
        {
            Installed.Add(new InstalledCollectionRow
            {
                Tag = tag,
                Name = name,
                CountText = string.Format(Localization.T("{0} 个模组"), count),
            });
        }
        InstalledEmpty.Visibility = Visibility.Collapsed;
        InstalledList.Visibility = Visibility.Visible;
        // The rows (and the buttons inside their DataTemplate) are created after the page's
        // one-time translation pass, so translate the list once its containers exist.
        Localization.ApplyDeferred(InstalledList);

        Recent.Clear();
        foreach (var item in State.Config.RecentCollections)
        {
            Recent.Add(item);
        }
        RecentCard.Visibility = Recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RememberCollection(string input)
    {
        var key = input.Trim();
        var slugMatch = System.Text.RegularExpressions.Regex.Match(key,
            @"collections/([A-Za-z0-9]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (slugMatch.Success)
        {
            key = slugMatch.Groups[1].Value.ToLowerInvariant();
        }

        var list = State.Config.RecentCollections;
        list.RemoveAll(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, key);
        if (list.Count > 8)
        {
            list.RemoveRange(8, list.Count - 8);
        }
        State.SaveConfig();
        RefreshInstalled();
    }

    private async void Recent_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_busy) return;
        if (e.ClickedItem is not string value) return;
        UrlBox.Text = value;
        try
        {
            await ParseAsync(value);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Recent_ItemClick", ex);
        }
    }

    private async void ActivateInstalled_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy) return;
            if (sender is not Button { Tag: string tag } || string.IsNullOrWhiteSpace(tag)) return;
            _busy = true;
            SetRunning(true);
            CancelButton.IsEnabled = false;
            try
            {
                StatusLine.Text = Localization.T("正在启用合集…");
                var (enabled, failed, errors) = await Task.Run(() => CollectionInstaller.Activate(tag, exclusive: true));
                RefreshInstalled();
                var name = tag.StartsWith("合集:", StringComparison.OrdinalIgnoreCase) ? tag["合集:".Length..] : tag;
                var message = string.Format(Localization.T("已启用「{0}」：{1} 个模组"), name, enabled) +
                              (failed > 0 ? string.Format(Localization.T("，{0} 个失败"), failed) : "") +
                              Localization.T("。其它合集的模组已停用。");
                if (errors.Count > 0)
                {
                    message += Environment.NewLine + string.Join(Environment.NewLine, errors.Take(6));
                }
                StatusLine.Text = message;
            }
            finally
            {
                _busy = false;
                SetRunning(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("启用合集失败", ex);
            StatusLine.Text = Localization.T("启用合集失败: ") + ex.Message;
        }
    }

    private async void DeactivateInstalled_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_busy) return;
            if (sender is not Button { Tag: string tag } || string.IsNullOrWhiteSpace(tag)) return;
            _busy = true;
            SetRunning(true);
            CancelButton.IsEnabled = false;
            try
            {
                StatusLine.Text = Localization.T("正在停用合集…");
                var (disabled, errors) = await Task.Run(() => CollectionInstaller.Deactivate(tag));
                RefreshInstalled();
                var name = tag.StartsWith("合集:", StringComparison.OrdinalIgnoreCase) ? tag["合集:".Length..] : tag;
                StatusLine.Text = string.Format(Localization.T("已停用「{0}」：{1} 个模组"), name, disabled) +
                                  (errors.Count > 0 ? string.Format(Localization.T("（{0} 个失败）"), errors.Count) : "") + "。";
            }
            finally
            {
                _busy = false;
                SetRunning(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("停用合集失败", ex);
            StatusLine.Text = Localization.T("停用合集失败: ") + ex.Message;
        }
    }

    private void FilterInstalled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && !string.IsNullOrWhiteSpace(tag))
        {
            (App.MainWindow as MainWindow)?.OpenModsWithFilter(tag);
        }
    }
}
