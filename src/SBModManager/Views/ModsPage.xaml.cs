using System.Collections.ObjectModel;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SBModManager.Models;
using SBModManager.Services;
using SBModManager.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.Storage;
using SBModManager.Ui;

namespace SBModManager.Views;

public sealed partial class ModsPage : Page, ILanguageAwarePage
{
    private bool _initialized;
    private string _loadedModsRoot = "";
    private static bool _shownDataDirNotice;
    private bool _suppressVersionChange;
    private bool _nxmHandled;
    private bool _rebuildingList;
    private bool _drainingExternal;
    private static readonly Queue<string> PendingExternal = new();
    private static readonly object PendingLock = new();

    private bool _splitterDragging;
    private double _splitterStartX;
    private double _splitterStartWidth;
    private const double MinListWidth = 320;
    private const double MinDetailWidth = 260;
    private const double DefaultDetailWidth = 300;

    private ModItem? _detailItem;
    private long _loadedStateVersion = -1;
    private bool _batchBusy;

    static ModsPage()
    {
        Deployer.DeploymentChanged += InvalidateConflictCache;
    }

    public ModsPage()
    {
        InitializeComponent();
        try
        {
            var saved = State.Config.ModsDetailWidth;
            DetailColumn.Width = new GridLength(
                Math.Clamp(saved <= 0 ? DefaultDetailWidth : saved, MinDetailWidth, 900));
        }
        catch
        {
            DetailColumn.Width = new GridLength(DefaultDetailWidth);
        }
        // The detail pane starts collapsed; hook its scrollbar anyway so the first
        // selection already gets the auto-hiding behaviour.
        SizeChanged += OnPageSizeChanged;
        Ui.ScrollBarAutoHide.Attach(DetailsScroll);
        Ui.ScrollBarAutoHide.AttachToElement(ModList);
        Ui.ScrollBarAutoHide.AttachToElement(ExternalList);
        Loaded += (_, _) =>
        {
            if (!_initialized)
            {
                _initialized = true;
                _loadedModsRoot = AppPaths.ModsRoot;
                Reload();
                HandlePendingExternal();
                if (!_nxmHandled && Program.NxmUrl is { } nxm)
                {
                    _nxmHandled = true;
                    UiTask.Safe(() => HandleNxmAsync(nxm));
                }
            }
            else
            {
                if (!string.Equals(_loadedModsRoot, AppPaths.ModsRoot, StringComparison.OrdinalIgnoreCase) ||
                    _loadedStateVersion != AppState.StateVersion)
                {
                    _loadedModsRoot = AppPaths.ModsRoot;
                    Reload();
                }
                HandlePendingExternal();
            }
        };
    }

    public BulkObservableCollection<ModItem> Mods { get; } = new();

    public ObservableCollection<ExternalItem> Externals { get; } = new();

    private IAppState State => AppServices.State;

    private string? GameDir => State.GameDir;

    // ---------------------------------------------------------------- detail splitter









    // ---------------------------------------------------------------- reload

    /// <summary>Re-render text this page built in code after a live language switch.</summary>
    public void OnLanguageChanged()
    {
        Reload();
        UpdateBatchBar();
    }

    private void Reload()
    {
        State.ReloadLibrary();
        _loadedStateVersion = AppState.StateVersion;
        UpdateCnsFilters();
        RebuildMods();
        RebuildExternals();
        UpdateHeader();
        UpdateStatus();

        if ((Program.ScreenshotPath is not null || Program.SelectFirst) && Mods.Count > 0)
        {
            ModList.SelectedIndex = 0;
        }

        if (!_shownDataDirNotice && AppPaths.RootResolutionLog.Count > 1)
        {
            _shownDataDirNotice = true;
            ShowMessage(InfoBarSeverity.Informational, Localization.T("数据目录已回退"),
                string.Format(Localization.T("默认数据目录不可写，已改用: {0}"), AppPaths.Root));
        }
    }

    /// <summary>Set the search box (used when jumping in from the collections page).</summary>
    public void SetSearchFilter(string text)
    {
        SearchBox.Text = text ?? "";
        RebuildMods();
    }

    private static readonly object ConflictCacheLock = new();
    private static ConflictReport? _conflictCache;
    private static DateTimeOffset _conflictCacheAt;
    private static string _conflictCacheGameDir = "";
    private static int _conflictCacheModsHash;

    /// <summary>Conflict stats are expensive; reuse them until the game dir or the enabled mod set changes.</summary>
    private static ConflictReport GetConflictReport(string gameDir)
    {
        // Compute enabledIds and BuildConflictReport OUTSIDE ConflictCacheLock so lock order
        // never inverts with Deployer.StateSyncRoot -> DeploymentChanged -> ConflictCacheLock.
        var state = AppServices.State;
        var enabledIds = state.Library
            .Where(m => state.IsEnabled(m.Id))
            .Select(m => m.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        if (enabledIds.Count < 2)
        {
            lock (ConflictCacheLock)
            {
                _conflictCache = null;
                _conflictCacheGameDir = "";
                _conflictCacheModsHash = 0;
            }
            return new ConflictReport();
        }

        var modsHash = HashModIds(enabledIds);
        lock (ConflictCacheLock)
        {
            if (_conflictCache is not null &&
                _conflictCacheGameDir == gameDir &&
                _conflictCacheModsHash == modsHash)
            {
                return _conflictCache;
            }
        }

        var report = Deployer.BuildConflictReport(gameDir);
        lock (ConflictCacheLock)
        {
            _conflictCache = report;
            _conflictCacheAt = DateTimeOffset.Now;
            _conflictCacheGameDir = gameDir;
            _conflictCacheModsHash = modsHash;
        }
        return report;
    }

    /// <summary>Deterministic hash of the ordered mod ids (unlike string.GetHashCode it is not randomized).</summary>
    private static int HashModIds(IReadOnlyList<string> ids)
    {
        unchecked
        {
            var hash = 17;
            foreach (var id in ids)
            {
                foreach (var ch in id)
                {
                    hash = (hash * 31) + ch;
                }
                hash = (hash * 31) + '|';
            }
            return hash;
        }
    }

    public static void InvalidateConflictCache()
    {
        lock (ConflictCacheLock)
        {
            _conflictCache = null;
        }
    }

    private void RebuildMods()
    {
        if (ModList is null) return;
        var filter = SearchBox?.Text?.Trim() ?? "";
        var selectedId = (ModList.SelectedItem as ModItem)?.Record.Id;
        var selectedIds = IsMultiSelect
            ? ModList.SelectedItems.OfType<ModItem>().Select(m => m.Record.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var conflictCounts = new Dictionary<string, ModConflictStat>(StringComparer.OrdinalIgnoreCase);
        if (GameDir is { } gameDir)
        {
            try
            {
                foreach (var stat in GetConflictReport(gameDir).HighConflictMods)
                {
                    conflictCounts[stat.ModId] = stat;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("冲突统计失败: " + ex.Message);
            }
        }

        var stateTag = (StateFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var modTypeTag = (ModTypeFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var sortTag = (SortBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? "imported";

        IEnumerable<ModRecord> ordered = sortTag switch
        {
            "name" => State.Library.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "size" => State.Library.OrderByDescending(r => r.SizeBytes).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "priority" => State.Library.OrderBy(r => r.Priority).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            _ => State.Library.OrderByDescending(r => r.ImportedAt),
        };

        var rebuilt = new List<ModItem>(State.Library.Count);
        foreach (var record in ordered)
        {
            var enabled = State.IsEnabled(record.Id);
            var hasConflict = conflictCounts.TryGetValue(record.Id, out var stat) && stat.ConflictCount > 0;

            if (stateTag == "enabled" && !enabled) continue;
            if (stateTag == "disabled" && enabled) continue;
            if (stateTag == "update" && !record.UpdateAvailable) continue;
            if (stateTag == "conflict" && !hasConflict) continue;

            if (modTypeTag != "all" && !string.Equals(record.Type.ToString(), modTypeTag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (filter.Length > 0 &&
                !record.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !Ui.ModTypeText.Of(record.Type).Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !record.CnsSummary.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !record.Tags.Any(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (RoleFilter.Visibility == Visibility.Visible &&
                RoleFilter.SelectedIndex > 0 && RoleFilter.SelectedItem is string role &&
                !record.CnsCharacters.Contains(role, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TypeFilter.Visibility == Visibility.Visible &&
                TypeFilter.SelectedIndex > 0 && TypeFilter.SelectedItem is string outfitType &&
                !record.CnsOutfitTypes.Contains(outfitType, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var item = new ModItem(record, enabled);
            if (hasConflict && stat is not null)
            {
                item.ConflictCount = stat.ConflictCount;
                item.IsHighConflict = stat.ConflictCount >= Math.Max(2, State.Config.HighConflictThreshold);
            }
            rebuilt.Add(item);
        }

        // Rebuilding the ItemsSource recycles ListView containers; a reused ToggleSwitch can
        // raise Toggled synchronously with a stale DataContext. Suppress during the swap.
        _rebuildingList = true;
        try
        {
            Mods.ReplaceAll(rebuilt);

            if (selectedIds is not null)
            {
                foreach (var item in Mods)
                {
                    if (selectedIds.Contains(item.Record.Id))
                    {
                        ModList.SelectedItems.Add(item);
                    }
                }
            }
            else if (selectedId is not null)
            {
                var again = Mods.FirstOrDefault(m => m.Record.Id == selectedId);
                if (again is not null)
                {
                    ModList.SelectedItem = again;
                }
            }
        }
        finally
        {
            _rebuildingList = false;
        }
        UpdateBatchBar();

        var hasActiveFilter = filter.Length > 0 ||
                              stateTag != "all" ||
                              modTypeTag != "all" ||
                              (RoleFilter.Visibility == Visibility.Visible && RoleFilter.SelectedIndex > 0) ||
                              (TypeFilter.Visibility == Visibility.Visible && TypeFilter.SelectedIndex > 0);
        if (ClearFilterButton is not null)
        {
            ClearFilterButton.Visibility = hasActiveFilter ? Visibility.Visible : Visibility.Collapsed;
        }
        if (EmptyLibraryPanel is not null && EmptyFilterPanel is not null)
        {
            EmptyLibraryPanel.Visibility = State.Library.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyFilterPanel.Visibility = State.Library.Count > 0 && Mods.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RebuildExternals()
    {
        Externals.Clear();
        if (GameDir is not null)
        {
            foreach (var external in Deployer.ScanExternal(GameDir))
            {
                Externals.Add(new ExternalItem(external));
            }
        }
        if (ExternalEmptyPanel is not null)
        {
            ExternalEmptyPanel.Visibility = Externals.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateHeader()
    {
        GamePathText.Text = GameDir is null
            ? Localization.T("尚未设置游戏目录 — 请到「设置」中选择 StellarBlade 安装位置")
            : string.Format(Localization.T("游戏目录: {0}"), GameDir);
    }

    private void UpdateStatus()
    {
        var enabled = State.Library.Count(m => State.IsEnabled(m.Id));
        var total = State.Library.Count;
        var running = GameDir is not null && GameLocator.IsGameRunning();
        StatusLineText.Text = string.Format(Localization.T("已启用 {0}/{1}"), enabled, total) +
                              (running ? Localization.T(" · 游戏运行中") : Localization.T(" · 游戏未运行"));
        Ui.InfoBarAnimation.FadeIn(StatusLineText, 4, 160);
        CountText.Text = GameDir is null
            ? ""
            : (Directory.Exists(Deployer.PaksModsDir(GameDir))
                ? Localization.T("~mods 目录已就绪")
                : Localization.T("~mods 目录尚未创建"));
    }

    private void SetBusy(bool busy)
    {
        BusyRing.IsActive = busy;
        ImportButton.IsEnabled = !busy;
        if (BatchEnableButton is not null) BatchEnableButton.IsEnabled = !busy && ModList.SelectedItems.Count > 0;
        if (BatchDisableButton is not null) BatchDisableButton.IsEnabled = !busy && ModList.SelectedItems.Count > 0;
        if (BatchTagButton is not null) BatchTagButton.IsEnabled = !busy && ModList.SelectedItems.Count > 0;
        if (BatchDeleteButton is not null) BatchDeleteButton.IsEnabled = !busy && ModList.SelectedItems.Count > 0;
    }

    private void ShowMessage(InfoBarSeverity severity, string title, string message)
    {
        MsgBar.Severity = severity;
        MsgBar.Title = title;
        MsgBar.Message = message;
        Ui.InfoBarAnimation.Show(MsgBar);
    }

    private bool EnsureGame(out string gameDir)
    {
        if (GameDir is { } dir)
        {
            gameDir = dir;
            return true;
        }
        gameDir = "";
        ShowMessage(InfoBarSeverity.Error, Localization.T("没有找到游戏目录"), Localization.T("请先在「设置」页面选择 StellarBlade 的安装目录。"));
        return false;
    }

    // ---------------------------------------------------------------- import

    private async void ImportArchive_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = FileDialogService.PickFiles(
                OwnerHandle(),
                Localization.T("选择模组压缩包"),
                new FileDialogService.DialogFilter(Localization.T("压缩包"), "*.zip;*.7z;*.rar"),
                new FileDialogService.DialogFilter(Localization.T("所有文件"), "*.*"));
            if (paths.Count == 0) return;
            await ImportFilesAsync(paths.ToList());
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("导入失败"), ex.Message);
            Log.Error("选择压缩包失败", ex);
        }
    }

    private async void ImportPak_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = FileDialogService.PickFiles(
                OwnerHandle(),
                Localization.T("选择 .pak / .ucas / .utoc"),
                new FileDialogService.DialogFilter(Localization.T("Unreal 包"), "*.pak;*.ucas;*.utoc"),
                new FileDialogService.DialogFilter(Localization.T("所有文件"), "*.*"));
            if (paths.Count == 0) return;

            SetBusy(true);
            var list = paths.ToList();
            var result = await Task.Run(() => ModImporter.ImportPakFiles(list));
            SetBusy(false);
            ApplyImportResult(result);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowMessage(InfoBarSeverity.Error, Localization.T("导入失败"), ex.Message);
            Log.Error("导入 PAK 失败", ex);
        }
    }

    private async void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = FileDialogService.PickFolder(OwnerHandle(), Localization.T("选择模组文件夹"));
            if (string.IsNullOrWhiteSpace(folder)) return;

            SetBusy(true);
            var folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            var result = await Task.Run(() => ModImporter.ImportDirectory(folder, folderName, folder, move: false));
            SetBusy(false);
            ApplyImportResult(result);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowMessage(InfoBarSeverity.Error, Localization.T("导入失败"), ex.Message);
            Log.Error("导入文件夹失败", ex);
        }
    }

    private async Task ImportFilesAsync(List<string> paths)
    {
        SetBusy(true);
        var imported = 0;
        var errors = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                var p = path;
                var result = ArchiveService.IsPakPart(p) && !ArchiveService.IsArchive(p)
                    ? await Task.Run(() => ModImporter.ImportPakFiles(new[] { p }))
                    : await ModImporter.ImportArchiveAsync(p, ShowFomodDialogAsync);
                if (result.Mod is not null)
                {
                    CollectionInstaller.TagAsLocal(result.Mod);
                    imported++;
                }
                else
                {
                    errors.Add($"{Path.GetFileName(p)}: {result.Error}");
                }
            }
        }
        finally
        {
            SetBusy(false);
            Reload();
        }
        if (imported > 0)
        {
            ShowMessage(InfoBarSeverity.Success, Localization.T("导入完成"),
                string.Format(Localization.T("成功导入 {0} 个模组。"), imported));
        }
        if (errors.Count > 0)
        {
            ShowMessage(InfoBarSeverity.Warning, Localization.T("部分文件导入失败"), string.Join(Environment.NewLine, errors.Take(6)));
        }
    }

    /// <summary>Simple FOMOD option picker: radio for "exactly one", checkboxes for "any".</summary>
    private Task<IReadOnlyList<FomodPlugin>?> ShowFomodDialogAsync(FomodConfig config)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            return ShowFomodDialogOnUiAsync(config);
        }

        var tcs = new TaskCompletionSource<IReadOnlyList<FomodPlugin>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                tcs.TrySetResult(await ShowFomodDialogOnUiAsync(config));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetResult(null);
        }
        return tcs.Task;
    }

    private async Task<IReadOnlyList<FomodPlugin>?> ShowFomodDialogOnUiAsync(FomodConfig config)
    {
        var panel = new StackPanel { Spacing = 10 };
        var radios = new List<(FomodGroup Group, RadioButton Button, FomodPlugin Plugin)>();
        var boxes = new List<(FomodPlugin Plugin, CheckBox Box)>();

        foreach (var step in config.Steps)
        {
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(step.Name) ? Localization.T("安装选项") : step.Name,
                Style = ResourceStyle("BodyStrongTextBlockStyle"),
            });

            foreach (var group in step.Groups)
            {
                if (group.Plugins.Count == 0) continue;

                panel.Children.Add(new TextBlock
                {
                    Text = group.Name,
                    Style = ResourceStyle("CaptionTextBlockStyle"),
                    Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
                });

                var single = group.Type.Contains("ExactlyOne", StringComparison.OrdinalIgnoreCase) ||
                             group.Type.Contains("AtMostOne", StringComparison.OrdinalIgnoreCase) ||
                             group.Type.Equals("Required", StringComparison.OrdinalIgnoreCase);

                if (single)
                {
                    var groupName = "fomod-" + Guid.NewGuid().ToString("N")[..6];
                    for (var i = 0; i < group.Plugins.Count; i++)
                    {
                        var plugin = group.Plugins[i];
                        var button = new RadioButton
                        {
                            GroupName = groupName,
                            Content = plugin.Name,
                            IsChecked = i == 0,
                            Tag = plugin,
                        };
                        radios.Add((group, button, plugin));
                        panel.Children.Add(button);
                        AddFomodDescription(panel, plugin);
                    }
                }
                else
                {
                    foreach (var plugin in group.Plugins)
                    {
                        var box = new CheckBox { Content = plugin.Name, Tag = plugin, IsChecked = false };
                        boxes.Add((plugin, box));
                        panel.Children.Add(box);
                        AddFomodDescription(panel, plugin);
                    }
                }
            }
        }

        var dialog = new ContentDialog
        {
            Title = Localization.T("FOMOD 安装选项"),
            Content = new ScrollViewer { MaxHeight = 480, Content = panel },
            PrimaryButtonText = Localization.T("安装"),
            CloseButtonText = Localization.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await Ui.Dialogs.ShowAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
        {
            return null;
        }

        var selected = new List<FomodPlugin>();
        selected.AddRange(radios.Where(r => r.Button.IsChecked == true).Select(r => r.Plugin));
        selected.AddRange(boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Plugin));
        return selected;
    }


    private void ApplyImportResult(ImportResult result)
    {
        if (result.Mod is not null)
        {
            CollectionInstaller.TagAsLocal(result.Mod);
            Reload();
            ShowMessage(InfoBarSeverity.Success, Localization.T("导入完成"),
                string.Format(Localization.T("已导入「{0}」（{1}）"), result.Mod.Name, Ui.ModTypeText.Of(result.Mod.Type)));
        }
        else
        {
            Reload();
            ShowMessage(InfoBarSeverity.Error, Localization.T("导入失败"), result.Error ?? Localization.T("未知错误"));
        }
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        // The button also owns a flyout; this handler only runs when the flyout is dismissed.
    }

    private static IntPtr OwnerHandle()
        => App.MainWindow is null ? IntPtr.Zero : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

    // ---------------------------------------------------------------- toggles

    private async void ModToggle_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_rebuildingList) return;
            if (sender is not ToggleSwitch toggle) return;
            if (Ui.ToggleBinding.GetIsSyncing(toggle)) return;
            if (toggle.DataContext is not ModItem item) return;
            if (item.Enabled == toggle.IsOn) return;
            await SetModEnabledAsync(item, toggle.IsOn);
            if (toggle.DataContext == item && toggle.IsOn != item.Enabled)
            {
                Ui.ToggleBinding.Sync(toggle, item.Enabled);
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: ModToggle_Toggled", ex);
        }
    }

    private async Task SetModEnabledAsync(ModItem item, bool enable)
    {
        if (item.Busy) return;
        if (!Mods.Contains(item)) return;
        if (!EnsureGame(out var gameDir))
        {
            item.Enabled = false;
            return;
        }

        item.Busy = true;
        SetBusy(true);
        try
        {
            if (enable)
            {
                // Dependency gate is a UI concern: ask before touching the game folder.
                var issues = DependencyChecker.Check(item.Record);
                var blocking = issues.Where(d => d.Blocking).ToList();
                if (issues.Count > 0)
                {
                    var lines = issues.Select(d =>
                        $"• {d.Missing}" + (string.IsNullOrWhiteSpace(d.Hint) ? "" : "\n    " + d.Hint));
                    var dependencyDialog = new ContentDialog
                    {
                        Title = blocking.Count > 0 ? Localization.T("缺少必要依赖") : Localization.T("依赖提示"),
                        Content = new ScrollViewer
                        {
                            MaxHeight = 360,
                            Content = new TextBlock
                            {
                                TextWrapping = TextWrapping.Wrap,
                                Text = string.Join("\n", lines) +
                                       (blocking.Count > 0 ? "\n\n" + Localization.T("缺少必要依赖时模组可能完全不起作用。") : ""),
                            },
                        },
                        PrimaryButtonText = blocking.Count > 0 ? Localization.T("仍然启用") : Localization.T("知道了"),
                        CloseButtonText = Localization.T("取消"),
                        DefaultButton = blocking.Count > 0 ? ContentDialogButton.Close : ContentDialogButton.Primary,
                    };
                    var dependencyChoice = await Ui.Dialogs.ShowAsync(dependencyDialog, XamlRoot);
                    if (blocking.Count > 0 && dependencyChoice != ContentDialogResult.Primary)
                    {
                        ShowMessage(InfoBarSeverity.Warning, Localization.T("已取消"), Localization.T("缺少依赖，未启用该模组。"));
                        return;
                    }
                }

                var result = await Task.Run(() => ModActions.Enable(item.Record));
                if (!result.Success && result.Conflicts.Count > 0)
                {
                    if (!await AskForceDeployAsync(item, result.Conflicts))
                    {
                        ShowMessage(InfoBarSeverity.Warning, Localization.T("已取消"), Localization.T("存在文件冲突，未启用该模组。"));
                        return;
                    }

                    result = await Task.Run(() => ModActions.Enable(item.Record, force: true));
                }

                if (!result.Success)
                {
                    ShowMessage(InfoBarSeverity.Error, Localization.T("启用失败"), result.Error ?? Localization.T("未知错误"));
                    return;
                }

                foreach (var sibling in Mods.Where(m => m != item &&
                             string.Equals(m.Record.GroupKey, item.Record.GroupKey, StringComparison.OrdinalIgnoreCase)))
                {
                    sibling.Enabled = State.IsEnabled(sibling.Record.Id);
                }

                item.Enabled = true;
                ShowMessage(InfoBarSeverity.Success, Localization.T("已启用"),
                    string.Format(Localization.T("「{0}」已部署到游戏目录。"), item.Name));
            }
            else
            {
                await Task.Run(() => ModActions.Disable(item.Record));
                item.Enabled = false;
                ShowMessage(InfoBarSeverity.Success, Localization.T("已停用"),
                    string.Format(Localization.T("「{0}」的文件已从游戏目录移除。"), item.Name));
            }
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("操作失败"), ex.Message);
            Log.Error("切换模组状态失败", ex);
        }
        finally
        {
            item.Busy = false;
            SetBusy(false);
            UpdateStatus();
            UpdateDetails(item);
        }
    }

    private async Task<bool> AskForceDeployAsync(ModItem item, List<ModConflict> conflicts)
    {
        var text = string.Join(Environment.NewLine, conflicts.Take(12).Select(c =>
            string.Format(Localization.T("• {0}  （已被 {1} 占用）"),
                Path.GetFileName(c.TargetPath), c.OtherModName)));
        if (conflicts.Count > 12)
        {
            text += Environment.NewLine +
                    string.Format(Localization.T("… 以及另外 {0} 个文件"), conflicts.Count - 12);
        }

        var dialog = new ContentDialog
        {
            Title = Localization.T("文件冲突"),
            Content = new ScrollViewer
            {
                MaxHeight = 320,
                Content = new TextBlock
                {
                    Text = string.Format(
                        Localization.T("「{0}」要写入以下文件，但目标位置已有其他模组/文件：") +
                        "\n\n" + text + "\n\n" +
                        Localization.T("强制启用会覆盖这些文件。"),
                        item.Name),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
            PrimaryButtonText = Localization.T("强制启用"),
            CloseButtonText = Localization.T("取消"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await Ui.Dialogs.ShowAsync(dialog, XamlRoot) == ContentDialogResult.Primary;
    }

    private async void EnableAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_batchBusy) return;
            if (!EnsureGame(out var gameDir)) return;
            var targets = Mods.Where(m => !m.Enabled).ToList();
            if (targets.Count == 0)
            {
                ShowMessage(InfoBarSeverity.Informational, Localization.T("提示"), Localization.T("当前列表中的所有模组都已启用。"));
                return;
            }
            if (targets.Count >= 2)
            {
                if (!await ConfirmAsync(Localization.T("全部启用"),
                    string.Format(Localization.T("确定要启用当前列表中的 {0} 个未启用模组吗？"), targets.Count)))
                {
                    return;
                }
            }
            if (_batchBusy) return;

            _batchBusy = true;
            SetBusy(true);
            var failed = new List<string>();
            try
            {
                foreach (var item in targets)
                {
                    var result = await Task.Run(() => ModActions.Enable(item.Record));
                    if (result.Success)
                    {
                        item.Enabled = true;
                        SyncSiblingEnabledStates(item);
                    }
                    else
                    {
                        failed.Add(item.Name + (result.Conflicts.Count > 0
                            ? Localization.T("（冲突）")
                            : string.Format(Localization.T("（{0}）"), result.Error)));
                    }
                }
            }
            finally
            {
                _batchBusy = false;
                SetBusy(false);
                UpdateStatus();
                UpdateDetails(_detailItem);
            }

            ShowMessage(failed.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                Localization.T("批量启用完成"),
                failed.Count == 0 ? Localization.T("所有模组都已启用。") : Localization.T("部分模组未启用:") +
                    "\n" + string.Join(Environment.NewLine, failed.Take(8)));
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: EnableAll_Click", ex);
        }
    }

    private void SyncSiblingEnabledStates(ModItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Record.GroupKey)) return;
        foreach (var sibling in Mods.Where(m => m != item &&
                     string.Equals(m.Record.GroupKey, item.Record.GroupKey, StringComparison.OrdinalIgnoreCase)))
        {
            sibling.Enabled = State.IsEnabled(sibling.Record.Id);
        }
    }

    private async void DisableAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_batchBusy) return;
            var targets = Mods.Where(m => m.Enabled).ToList();
            if (targets.Count == 0)
            {
                ShowMessage(InfoBarSeverity.Informational, Localization.T("提示"), Localization.T("当前列表中没有已启用的模组。"));
                return;
            }
            if (targets.Count >= 2)
            {
                if (!await ConfirmAsync(Localization.T("全部停用"),
                    string.Format(Localization.T("确定要停用当前列表中的 {0} 个已启用模组吗？这会从游戏目录移除它们部署的文件。"), targets.Count)))
                {
                    return;
                }
            }
            if (_batchBusy) return;

            _batchBusy = true;
            SetBusy(true);
            try
            {
                foreach (var item in targets)
                {
                    await Task.Run(() => ModActions.Disable(item.Record));
                    item.Enabled = false;
                }
            }
            finally
            {
                _batchBusy = false;
                SetBusy(false);
                UpdateStatus();
                UpdateDetails(_detailItem);
            }
            ShowMessage(InfoBarSeverity.Success, Localization.T("已全部停用"), Localization.T("所有由本工具部署的文件已从游戏目录移除。"));
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("操作失败"), ex.Message);
            Log.Error("界面操作失败: DisableAll_Click", ex);
        }
    }

    // ---------------------------------------------------------------- details

    private void ModList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateBatchBar();
        if (IsMultiSelect)
        {
            var latest = e.AddedItems.OfType<ModItem>().LastOrDefault()
                         ?? ModList.SelectedItems.OfType<ModItem>().LastOrDefault();
            UpdateDetails(latest);
        }
        else
        {
            UpdateDetails(ModList.SelectedItem as ModItem);
        }
    }

    // ---------------------------------------------------------------- automation names

    /// <summary>
    /// Give each row a real automation name. A ListViewItem derives its name from the item's
    /// ToString(), which for a view model is just the type name — screen readers and UI automation
    /// then announce "SBModManager.ViewModels.ModItem" for every row instead of the mod name.
    /// </summary>
    private void ModList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        if (args.ItemContainer is ListViewItem container && args.Item is ModItem item)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container, item.Name);
            if (container.ContentTemplateRoot is Panel rootPanel)
            {
                foreach (var child in rootPanel.Children)
                {
                    if (child is ToggleSwitch toggle)
                    {
                        Ui.ToggleBinding.Sync(toggle, item.Enabled);
                        break;
                    }
                }
            }
        }
    }

    private void ExternalList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem container && args.Item is ExternalItem item)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container, item.Name);
        }
    }



    private async void DeleteMod_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_detailItem is not ModItem item) return;
            await DeleteModAsync(item);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: DeleteMod_Click", ex);
        }
    }

    private async Task DeleteModAsync(ModItem item)
    {
        if (_batchBusy) return;
        var deleteMessage = string.Format(Localization.T("确定要从库中删除「{0}」吗？"), item.Name) +
                            "\n" + Localization.T("如果它已启用，游戏中的文件也会一并移除。");
        if (item.Record.Type == ModType.Ue4ssRuntime)
        {
            deleteMessage += "\n\n" + Localization.T("注意：这是 UE4SS 运行库，删除会把 ue4ss 文件夹和 dwmapi.dll 从 SB\\Binaries\\Win64 移除，所有脚本类模组都会停止工作。");
        }
        if (!await ConfirmAsync(Localization.T("删除模组"), deleteMessage)) return;
        if (_batchBusy) return;

        _batchBusy = true;
        SetBusy(true);
        try
        {
            await Task.Run(() => ModActions.Delete(item.Record));
            Reload();
            ShowMessage(InfoBarSeverity.Success, Localization.T("已删除"),
                string.Format(Localization.T("「{0}」已从模组库删除。"), item.Name));
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("删除失败"), ex.Message);
        }
        finally
        {
            _batchBusy = false;
            SetBusy(false);
        }
    }


    // ---------------------------------------------------------------- context menus

    private void ModList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ModItem item) return;
        var flyout = new MenuFlyout();
        var open = new MenuFlyoutItem { Text = Localization.T("打开模组目录") };
        open.Click += (_, _) => GameLocator.OpenFolder(item.Record.ModDir);
        flyout.Items.Add(open);

        var toggle = new MenuFlyoutItem
        {
            Text = item.Enabled ? Localization.T("停用") : Localization.T("启用"),
        };
        toggle.Click += async (_, _) =>
        {
            try { await SetModEnabledAsync(item, !item.Enabled); }
            catch (Exception ex) { Log.Error("右键切换模组失败", ex); }
        };
        flyout.Items.Add(toggle);

        flyout.Items.Add(new MenuFlyoutSeparator());
        var delete = new MenuFlyoutItem { Text = Localization.T("删除模组…") };
        delete.Click += async (_, _) =>
        {
            try { await DeleteModAsync(item); }
            catch (Exception ex) { Log.Error("右键删除模组失败", ex); }
        };
        flyout.Items.Add(delete);

        flyout.ShowAt(ModList, e.GetPosition(ModList));
    }

    private void ExternalList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        try
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not ExternalItem item) return;
            var flyout = new MenuFlyout();
            var open = new MenuFlyoutItem { Text = Localization.T("在资源管理器中显示") };
            open.Click += (_, _) =>
            {
                try
                {
                    var first = item.Files.FirstOrDefault();
                    if (first is not null)
                    {
                        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{first}\"");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("打开资源管理器失败: " + ex.Message);
                }
            };
            flyout.Items.Add(open);

            var delete = new MenuFlyoutItem { Text = Localization.T("删除这些文件…") };
            delete.Click += async (_, _) =>
            {
                try
                {
                    if (!await ConfirmAsync(Localization.T("删除外部文件"),
                        string.Format(Localization.T("确定删除「{0}」下的 {1} 个文件吗？此操作不可撤销。"),
                            item.Name, item.Mod.Files.Count))) return;
                    SetBusy(true);
                    try
                    {
                        await Task.Run(() => Deployer.DeleteExternal(item.Mod));
                    }
                    finally
                    {
                        SetBusy(false);
                    }
                    RebuildExternals();
                    ShowMessage(InfoBarSeverity.Success, Localization.T("已删除"),
                        string.Format(Localization.T("「{0}」的外部文件已删除。"), item.Name));
                }
                catch (Exception ex)
                {
                    ShowMessage(InfoBarSeverity.Error, Localization.T("删除失败"), ex.Message);
                    Log.Error("删除外部文件失败", ex);
                }
            };
            flyout.Items.Add(delete);

            flyout.ShowAt(ExternalList, e.GetPosition(ExternalList));
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: ExternalList_RightTapped", ex);
        }
    }

    // ---------------------------------------------------------------- misc


    private double _lastAvailableWidth;

    /// <summary>Keep the detail pane proportional when the window grows/shrinks.</summary>


    private bool _suppressFilterRebuild;










    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            if (e.DragUIOverride is not null)
            {
                e.DragUIOverride.Caption = Localization.T("导入到模组库");
                e.DragUIOverride.IsCaptionVisible = true;
            }
            DropOverlay.Visibility = Visibility.Visible;
        }
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        try
        {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var files = new List<string>();
        foreach (var item in items)
        {
            if (item is StorageFile file && (ArchiveService.IsArchive(file.Path) || ArchiveService.IsPakPart(file.Path)))
            {
                files.Add(file.Path);
            }
            else if (item is StorageFolder folder)
            {
                SetBusy(true);
                ImportResult result;
                try
                {
                    var path = folder.Path;
                    var name = folder.Name;
                    result = await Task.Run(() => ModImporter.ImportDirectory(path, name, path, move: false));
                }
                finally
                {
                    SetBusy(false);
                }
                ApplyImportResult(result);
            }
        }
        if (files.Count > 0)
        {
            await ImportFilesAsync(files);
        }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Root_Drop", ex);
        }
    }

    // ---------------------------------------------------------- versions / tags / order



    // ---------------------------------------------------------- updates / conflicts














    private void OpenLoadOrder_Click(object sender, RoutedEventArgs e)
        => (App.MainWindow as MainWindow)?.SelectPage("loadorder");

    // ---------------------------------------------------------- nxm:// handoff

    /// <summary>Queue an nxm request from another launch; safe to call before the page loads.</summary>
    public static void QueueExternalNxm(string url)
    {
        lock (PendingLock)
        {
            PendingExternal.Enqueue(url);
        }
    }

    /// <summary>Drain queued external nxm requests serially (called when the page is loaded or re-activated).</summary>
    public void HandlePendingExternal()
    {
        if (!IsLoaded || _drainingExternal) return;
        UiTask.Safe(DrainPendingExternalAsync);
    }

    private async Task DrainPendingExternalAsync()
    {
        if (_drainingExternal) return;
        _drainingExternal = true;
        try
        {
            while (true)
            {
                string url;
                lock (PendingLock)
                {
                    if (PendingExternal.Count == 0) return;
                    url = PendingExternal.Dequeue();
                }
                try
                {
                    await HandleNxmAsync(url);
                }
                catch (Exception ex)
                {
                    Log.Error("处理外部 nxm 请求失败", ex);
                }
            }
        }
        finally
        {
            _drainingExternal = false;
            bool hasMore;
            lock (PendingLock)
            {
                hasMore = PendingExternal.Count > 0;
            }
            if (hasMore && IsLoaded)
            {
                UiTask.Safe(DrainPendingExternalAsync);
            }
        }
    }




    private static Microsoft.UI.Xaml.Media.Brush? ResourceBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value)
            ? value as Microsoft.UI.Xaml.Media.Brush
            : null;

    private static Style? ResourceStyle(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) ? value as Style : null;

    // ---------------------------------------------------------- Nexus collections






}
