using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using SBModManager.Services;
using SBModManager.Ui;

namespace SBModManager.Views;

public sealed class NexusItem
{
    public int ModId { get; set; }
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Meta { get; set; } = "";
    public BitmapImage? Thumbnail { get; set; }
    public bool IsAdult { get; set; }
    public Visibility AdultVisibility => IsAdult ? Visibility.Visible : Visibility.Collapsed;
    public bool IsInstalled { get; set; }
    public Visibility InstalledVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;
    public string InstalledText => Localization.T("已安装");
}

public sealed partial class NexusPage : Page, ILanguageAwarePage
{
    public ObservableCollection<NexusItem> Items { get; } = new();

    private const int PageSize = 40;
    private List<NexusModSummary> _all = new();
    private int _shown;
    private DownloadFallbackController? _fallback;
    private CancellationTokenSource? _loadCts;
    private int _loadGeneration;
    private bool _suppressFilter;
    private bool _initialLoaded;
    private bool _gridMode = true;
    private bool _downloading;

    private static IAppState State => AppServices.State;

    public NexusPage()
    {
        InitializeComponent();
        ModList.ItemsSource = Items;
        ModGrid.ItemsSource = Items;
        ApplyViewMode();
        _suppressFilter = true;
        KindBox.SelectedIndex = 0;
        AdultBox.SelectedIndex = State.Config.NexusAdultFilter switch
        {
            "exclude" => 1,
            "only" => 2,
            _ => 0,
        };
        _suppressFilter = false;
        Loaded += OnPageLoaded;
    }

    public void OnLanguageChanged()
    {
        if (TagBox.Items.Count > 0)
        {
            _suppressFilter = true;
            try
            {
                var idx = TagBox.SelectedIndex;
                TagBox.Items[0] = Localization.T("全部标签");
                if (idx >= 0) TagBox.SelectedIndex = idx;
            }
            finally
            {
                _suppressFilter = false;
            }
        }

        if (_all.Count > 0 && Items.Count > 0)
        {
            var prevShown = _shown;
            Items.Clear();
            _shown = 0;
            while (_shown < prevShown && _shown < _all.Count)
            {
                AppendPage();
            }
        }

        ApplyViewMode();
        if (IsLoaded && Items.Count > 0)
        {
            var key = State.Config.NexusApiKey;
            StatusText.Text = string.IsNullOrWhiteSpace(key)
                ? string.Format(Localization.T("{0} 个模组（未配置 API Key：可浏览，详情与下载需要 Key）"), _all.Count)
                : string.Format(Localization.T("{0} 个模组"), _all.Count);
        }
    }

    private void ToggleViewMode_Click(object sender, RoutedEventArgs e)
    {
        _gridMode = !_gridMode;
        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        ModGrid.Visibility = _gridMode ? Visibility.Visible : Visibility.Collapsed;
        ModList.Visibility = _gridMode ? Visibility.Collapsed : Visibility.Visible;
        ViewModeIcon.Glyph = _gridMode ? "\uE8FD" : "\uF0E2";
        ViewModeText.Text = _gridMode ? Localization.T("列表视图") : Localization.T("卡片视图");
        Localization.ApplyDeferred(_gridMode ? ModGrid : ModList);
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_initialLoaded) return;
            _initialLoaded = true;
            await LoadTagsAsync();
            if (Items.Count == 0) await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: NexusPage.Loaded", ex);
        }
    }

    /// <summary>Populate the tag filter with tags used by this game's popular mods.</summary>
    private async Task LoadTagsAsync()
    {
        if (TagBox.Items.Count > 0) return;
        try
        {
            var tags = await NexusGraphQl.GetUsedTagsAsync(State.Config.NexusGameDomain);
            if (tags.Count == 0) return;

            _suppressFilter = true;
            try
            {
                TagBox.Items.Clear();
                TagBox.Items.Add(Localization.T("全部标签"));
                foreach (var tag in tags) TagBox.Items.Add(tag);
                TagBox.SelectedIndex = 0;
            }
            finally
            {
                _suppressFilter = false;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("加载标签失败: " + ex.Message);
        }
    }

    private async Task LoadAsync()
    {
        var key = State.Config.NexusApiKey;
        var missingKey = string.IsNullOrWhiteSpace(key);
        ApiKeyBar.IsOpen = missingKey;
        GetKeyButton.Visibility = missingKey ? Visibility.Visible : Visibility.Collapsed;

        var kind = (KindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "latest_updated";
        // Never rely on localized Chinese prefix for the "all tags" sentinel: index 0 is always "All tags".
        string? tag;
        if (TagBox.SelectedIndex == 0)
        {
            tag = null;
        }
        else if (TagBox.SelectedIndex > 0 && TagBox.SelectedItem is string selectedTag)
        {
            tag = selectedTag;
        }
        else
        {
            var typed = TagBox.Text?.Trim();
            var allLabel = Localization.T("全部标签");
            tag = string.IsNullOrWhiteSpace(typed) ||
                  typed.StartsWith("全部", StringComparison.Ordinal) ||
                  string.Equals(typed, allLabel, StringComparison.OrdinalIgnoreCase)
                ? null
                : typed;
        }
        var text = SearchBox.Text?.Trim();
        var adultFilter = (AdultBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "include";

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        var gen = ++_loadGeneration;

        SetBusy(true);
        StatusText.Text = Localization.T("加载中…");
        try
        {
            List<NexusModSummary> list;
            // Tag filtering and all-time rankings need GraphQL; the REST search cannot do them.
            if (tag is not null || kind is "top_downloads" or "top_endorsed")
            {
                var sortField = kind switch
                {
                    "top_downloads" => "downloads",
                    "top_endorsed" => "endorsements",
                    "latest_added" => "createdAt",
                    _ => "updatedAt",
                };
                list = await NexusGraphQl.SearchAsync(State.Config.NexusGameDomain, tag, text, sortField, 100, ct, adultFilter);
            }
            else
            {
                list = await NexusBrowser.GetListAsync(State.Config.NexusGameDomain, key, kind, text, 120, ct, adultFilter);
            }

            if (gen != _loadGeneration || ct.IsCancellationRequested) return;

            _all = list;
            Items.Clear();
            _shown = 0;
            AppendPage();
            if (_all.Count == 0 && (tag is not null || kind is "top_downloads" or "top_endorsed"))
            {
                StatusText.Text = Localization.T("没有匹配的模组") +
                    (tag is null ? "" : string.Format(Localization.T("（标签：{0}；标签区分大小写，需与 Nexus 完全一致）"), tag));
            }
            else
            {
                StatusText.Text = string.IsNullOrWhiteSpace(key)
                    ? string.Format(Localization.T("{0} 个模组（未配置 API Key：可浏览，详情与下载需要 Key）"), _all.Count)
                    : string.Format(Localization.T("{0} 个模组"), _all.Count);
            }
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer search/filter request
        }
        catch (Exception ex)
        {
            if (gen != _loadGeneration) return;
            Log.Error("加载 N 网列表失败", ex);
            StatusText.Text = Localization.T("加载失败: ") + ex.Message;
        }
        finally
        {
            if (gen == _loadGeneration) SetBusy(false);
        }
    }

    private async void Tag_Changed(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (!IsLoaded || _suppressFilter || Localization.IsApplying || TagBox.SelectedIndex < 0) return;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Tag_Changed", ex);
        }
    }

    private async void Tag_Submitted(ComboBox sender, ComboBoxTextSubmittedEventArgs args)
    {
        try
        {
            if (!IsLoaded) return;
            // Typed text wins over a previously selected tag; suppress Tag_Changed so we don't fire twice.
            _suppressFilter = true;
            try
            {
                TagBox.SelectedItem = null;
            }
            finally
            {
                _suppressFilter = false;
            }
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Tag_Submitted", ex);
        }
    }

    private void AppendPage()
    {
        var installedIds = State.Library
            .Where(r => r.NexusModId is > 0)
            .Select(r => r.NexusModId!.Value)
            .ToHashSet();

        foreach (var mod in _all.Skip(_shown).Take(PageSize))
        {
            Items.Add(new NexusItem
            {
                ModId = mod.ModId,
                Name = mod.Name,
                Summary = string.IsNullOrWhiteSpace(mod.Summary) ? mod.Category : mod.Summary,
                Meta = mod.MetaText,
                Thumbnail = TryImage(mod.PictureUrl),
                IsAdult = mod.Adult,
                IsInstalled = installedIds.Contains(mod.ModId),
            });
        }

        _shown = Items.Count;
        LoadMoreButton.Visibility = _shown < _all.Count ? Visibility.Visible : Visibility.Collapsed;
        NexusEmptyPanel.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Localization.ApplyDeferred(_gridMode ? ModGrid : ModList);
    }

    private static BitmapImage? TryImage(string url)
    {
        if (!SafeUri.TryCreateHttp(url, out var uri)) return null;
        try
        {
            return new BitmapImage(uri);
        }
        catch
        {
            return null;
        }
    }

    private void SetBusy(bool busy)
    {
        BusyRing.IsActive = busy;
        RefreshButton.IsEnabled = !busy;
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.NavigationMode == Microsoft.UI.Xaml.Navigation.NavigationMode.Back)
        {
            void OnBackLoaded(object sender, RoutedEventArgs args)
            {
                Loaded -= OnBackLoaded;
                try
                {
                    var animation = Microsoft.UI.Xaml.Media.Animation.ConnectedAnimationService
                        .GetForCurrentView().GetAnimation("nexusDetailBack");
                    if (animation is not null && ModList.SelectedItem is NexusItem item &&
                        ModList.ContainerFromItem(item) is FrameworkElement container)
                    {
                        animation.TryStart(container);
                    }
                }
                catch
                {
                    // best-effort
                }
            }
            Loaded += OnBackLoaded;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Refresh_Click", ex);
        }
    }

    private async void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (!IsLoaded || _suppressFilter || Localization.IsApplying || KindBox.SelectedIndex < 0) return;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Kind_Changed", ex);
        }
    }

    private async void Adult_Changed(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (!IsLoaded || _suppressFilter || Localization.IsApplying || AdultBox.SelectedIndex < 0) return;
            var mode = (AdultBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "include";
            if (!string.Equals(State.Config.NexusAdultFilter, mode, StringComparison.OrdinalIgnoreCase))
            {
                State.Config.NexusAdultFilter = mode;
                State.SaveConfig();
            }
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Adult_Changed", ex);
        }
    }

    private async void Search_Submitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        try
        {
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Search_Submitted", ex);
        }
    }

    private async void OpenApiKeys_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SafeUri.LaunchHttpAsync("https://www.nexusmods.com/settings/api-keys");
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: OpenApiKeys_Click", ex);
        }
    }

    private async void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SafeUri.LaunchHttpAsync($"https://www.nexusmods.com/{Uri.EscapeDataString(State.Config.NexusGameDomain)}");
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: OpenSite_Click", ex);
        }
    }

    private void LoadMore_Click(object sender, RoutedEventArgs e) => AppendPage();

    private void Detail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int modId }) return;
        OpenDetail(modId, null);
    }

    private void OpenFallback(string url)
    {
        _fallback ??= new DownloadFallbackController(DownloadFallbackBar,
            target => UiTask.Safe(() => SafeUri.LaunchHttpAsync(target)));
        _fallback.Show(url);
    }

    private void ModList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not NexusItem item) return;
        OpenDetail(item.ModId, item);
    }

    private void OpenDetail(int modId, NexusItem? item)
    {
        try
        {
            ListViewBase activeList = _gridMode ? ModGrid : ModList;
            if (item is not null && activeList.ContainerFromItem(item) is FrameworkElement container)
            {
                Microsoft.UI.Xaml.Media.Animation.ConnectedAnimationService
                    .GetForCurrentView()
                    .PrepareToAnimate("nexusDetail", container);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("准备 N 网详情动画失败: " + ex.Message);
        }

        Frame.Navigate(typeof(NexusDetailPage), new NexusDetailArgs
        {
            ModId = modId,
            Name = item?.Name ?? "",
            ThumbnailUrl = item?.Thumbnail?.UriSource?.ToString() ?? "",
        });
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_downloading) return;
            if (sender is not Button { Tag: int modId }) return;
            var key = State.Config.NexusApiKey;
            if (string.IsNullOrWhiteSpace(key)) return;

            var item = Items.FirstOrDefault(i => i.ModId == modId);
            var dialog = new ContentDialog
            {
                Title = Localization.T("下载并导入"),
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = string.Format(Localization.T("将下载「{0}」的最新主文件并导入。"), item?.Name ?? "mod " + modId) + "\n\n" +
                           Localization.T("免费账号需要带授权 key 的下载链接；如果失败会提示改用网页下载。"),
                },
                PrimaryButtonText = Localization.T("下载"),
                CloseButtonText = Localization.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await Ui.Dialogs.ShowAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;
            if (_downloading) return;

            _downloading = true;
            SetBusy(true);
            try
            {
                var progress = new Progress<string>(text => StatusText.Text = text);
                var (record, error) = await NexusInstaller.InstallAsync(
                    State.Config.NexusGameDomain, modId, null, key, progress);
                if (record is not null)
                {
                    StatusText.Text = string.Format(Localization.T("已导入「{0}」"), record.Name);
                    if (item is not null && !item.IsInstalled)
                    {
                        var idx = Items.IndexOf(item);
                        if (idx >= 0)
                        {
                            item.IsInstalled = true;
                            Items[idx] = item;
                        }
                    }
                }
                else if (DownloadFallbackController.IsPremiumOnly(error))
                {
                    StatusText.Text = Localization.T("免费账号需要通过网页下载。");
                    OpenFallback($"https://www.nexusmods.com/{State.Config.NexusGameDomain}/mods/{modId}?tab=files");
                }
                else
                {
                    StatusText.Text = Localization.T("下载失败: ") + (error ?? Localization.T("未知错误"));
                }
            }
            catch (Exception ex)
            {
                Log.Error("下载导入失败", ex);
                StatusText.Text = Localization.T("下载失败: ") + ex.Message;
            }
            finally
            {
                _downloading = false;
                SetBusy(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Download_Click", ex);
        }
    }
}
