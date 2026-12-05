using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SBModManager.Services;
using SBModManager.Ui;

namespace SBModManager.Views;

/// <summary>Parameters handed to <see cref="NexusDetailPage"/> from the browse list.</summary>
public sealed class NexusDetailArgs
{
    public int ModId { get; init; }
    public string Name { get; init; } = "";
    public string ThumbnailUrl { get; init; } = "";
}

public sealed class NexusDetailFileRow
{
    public int FileId { get; set; }
    public string Name { get; set; } = "";
    public string CategoryLabel { get; set; } = "";
    public string Meta { get; set; } = "";
}

/// <summary>Full-screen Nexus mod detail, expanded from the browse list.</summary>
public sealed partial class NexusDetailPage : Page, ILanguageAwarePage
{
    public System.Collections.ObjectModel.ObservableCollection<NexusDetailFileRow> FileRows { get; } = new();
    private int _modId;
    private string _thumbnailFallback = "";
    private string _domain = "stellarblade";
    private NexusModDetail? _detail;
    private List<NexusFileInfo> _files = new();
    private string? _translated;
    private string _originalSummary = "";
    private DownloadFallbackController? _fallback;
    private CancellationTokenSource? _pageCts;
    private bool _leftPage;
    private bool _downloading;

    private static IAppState State => AppServices.State;

    public NexusDetailPage()
    {
        InitializeComponent();
        FilesList.ItemsSource = FileRows;
        Unloaded += (_, _) => CancelPageWork();
    }

    public void OnLanguageChanged()
    {
        TranslateButton.Content = _translated is not null ? Localization.T("原文") : Localization.T("翻译");
        if (_detail is not null) MetaText.Text = _detail.MetaText();
        RenderFilesList();
    }

    private void CancelPageWork()
    {
        _leftPage = true;
        _downloading = false;
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = null;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _leftPage = false;
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        _pageCts = new CancellationTokenSource();

        var initialTitle = "";
        switch (e.Parameter)
        {
            case NexusDetailArgs args:
                _modId = args.ModId;
                _thumbnailFallback = args.ThumbnailUrl;
                initialTitle = args.Name;
                break;
            case int modId:
                _modId = modId;
                break;
        }

        _domain = State.Config.NexusGameDomain;
        TitleText.Text = string.IsNullOrWhiteSpace(initialTitle) ? Localization.T("加载中…") : initialTitle;

        if (e.NavigationMode == NavigationMode.New)
        {
            void OnDetailLoaded(object sender, RoutedEventArgs args)
            {
                Loaded -= OnDetailLoaded;
                var animation = ConnectedAnimationService.GetForCurrentView().GetAnimation("nexusDetail");
                animation?.TryStart(HeroHost);
            }
            Loaded += OnDetailLoaded;
        }

        UiTask.Safe(() => LoadAsync(_pageCts.Token));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CancelPageWork();
        try
        {
            ConnectedAnimationService.GetForCurrentView().PrepareToAnimate("nexusDetailBack", HeroHost);
        }
        catch
        {
            // animation is best-effort
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var key = State.Config.NexusApiKey;
        if (string.IsNullOrWhiteSpace(key))
        {
            TitleText.Text = Localization.T("需要 Nexus API Key");
            StatusText.Text = Localization.T("请先在「设置」里填写 Nexus API Key。");
            DownloadButton.IsEnabled = false;
            TranslateButton.IsEnabled = false;
            return;
        }

        BusyRing.IsActive = true;
        try
        {
            _detail = await NexusDetailService.GetAsync(_domain, _modId, key, ct);
            if (_leftPage || ct.IsCancellationRequested) return;
            if (_detail is null)
            {
                TitleText.Text = Localization.T("模组 ") + _modId;
                StatusText.Text = Localization.T("详情加载失败（检查网络或 API Key）。");
                return;
            }

            TitleText.Text = _detail.Name;
            MetaText.Text = _detail.MetaText();
            _originalSummary = _detail.Summary;
            SummaryText.Text = _detail.Summary;
            WebButton.IsEnabled = true;

            var heroUrl = !string.IsNullOrWhiteSpace(_detail.PictureUrl)
                ? _detail.PictureUrl
                : _thumbnailFallback;

            if (string.IsNullOrWhiteSpace(heroUrl))
            {
                var info = await NexusService.GetModInfoAsync(_domain, _modId, key, ct);
                if (_leftPage || ct.IsCancellationRequested) return;
                if (!string.IsNullOrWhiteSpace(info?.PictureUrl))
                {
                    heroUrl = info.Value.PictureUrl;
                }
            }
            if (SafeUri.TryCreateHttp(heroUrl, out var picture))
            {
                HeroImage.Source = new BitmapImage(picture);
            }
            else
            {
                HeroHost.Height = 140;
            }

            var rawDesc = _detail.Description;
            var markdown = await Task.Run(() => HtmlToMarkdown.Convert(rawDesc), ct);
            if (_leftPage || ct.IsCancellationRequested) return;
            DescriptionHost.Content = MarkdownRenderer.Render(
                string.IsNullOrWhiteSpace(markdown) ? Localization.T("（该模组没有说明）") : markdown);
            TranslateButton.IsEnabled = !string.IsNullOrWhiteSpace(markdown);

            var files = _detail.Files;
            if (files.Count == 0)
            {
                files = await NexusGraphQl.GetModFilesAsync(_domain, _modId, ct);
                if (_leftPage || ct.IsCancellationRequested) return;
            }
            _files = files;
            RenderFilesList();
        }
        catch (OperationCanceledException)
        {
            // navigated away
        }
        catch (Exception ex)
        {
            if (_leftPage) return;
            Log.Error("加载 N 网详情失败", ex);
            StatusText.Text = Localization.T("详情加载失败: ") + ex.Message;
        }
        finally
        {
            if (!_leftPage) BusyRing.IsActive = false;
        }
    }

    private void RenderFilesList()
    {
        FileRows.Clear();
        if (_files.Count == 0)
        {
            FilesCard.Visibility = Visibility.Collapsed;
            FilesEmptyText.Visibility = Visibility.Visible;
            FilesEmptyText.Text = Localization.T("（没有读取到文件信息，可点「打开网页」查看）");
            return;
        }

        FilesEmptyText.Visibility = Visibility.Collapsed;
        FilesCard.Visibility = Visibility.Visible;
        foreach (var f in _files
            .OrderByDescending(x => string.Equals(x.Category, "MAIN", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.UploadedTimestamp)
            .Take(20))
        {
            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(f.Version)) metaParts.Add("v" + f.Version.TrimStart('v', 'V'));
            if (f.UploadedTimestamp > 0)
            {
                metaParts.Add(DateTimeOffset.FromUnixTimeSeconds(f.UploadedTimestamp).LocalDateTime.ToString("yyyy-MM-dd"));
            }

            FileRows.Add(new NexusDetailFileRow
            {
                FileId = f.FileId,
                Name = string.IsNullOrWhiteSpace(f.Name) ? $"File #{f.FileId}" : f.Name,
                CategoryLabel = string.IsNullOrWhiteSpace(f.Category) ? Localization.T("文件") : DescribeCategory(f.Category),
                Meta = string.Join("  ·  ", metaParts),
            });
        }
        Localization.ApplyDeferred(FilesList);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }

    private async void OpenWeb_Click(object sender, RoutedEventArgs e)
    {
        try
        {
        await SafeUri.LaunchHttpAsync($"https://www.nexusmods.com/{Uri.EscapeDataString(_domain)}/mods/{_modId}");
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: OpenWeb_Click", ex);
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await DownloadSpecificAsync(null);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Download_Click", ex);
        }
    }

    private async void DownloadFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: int fileId }) return;
            var file = _files.FirstOrDefault(f => f.FileId == fileId);
            if (file is null) return;
            await DownloadSpecificAsync(file);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: DownloadFile_Click", ex);
        }
    }

    private async Task DownloadSpecificAsync(NexusFileInfo? specificFile)
    {
        if (_downloading) return;
        var key = State.Config.NexusApiKey;
        if (string.IsNullOrWhiteSpace(key) || _leftPage) return;

        var ct = _pageCts?.Token ?? CancellationToken.None;
        _downloading = true;
        BusyRing.IsActive = true;
        DownloadButton.IsEnabled = false;
        FilesList.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(text =>
            {
                if (!_leftPage) StatusText.Text = text;
            });
            var (record, error) = await NexusInstaller.InstallAsync(
                _domain, _modId, _detail, key, progress, ct, specificFile);
            if (_leftPage || ct.IsCancellationRequested) return;
            if (record is not null)
            {
                StatusText.Text = string.Format(Localization.T("已导入「{0}」。"), record.Name);
            }
            else if (DownloadFallbackController.IsPremiumOnly(error))
            {
                StatusText.Text = Localization.T("免费账号需要通过网页下载。");
                OpenFallback($"https://www.nexusmods.com/{Uri.EscapeDataString(_domain)}/mods/{_modId}?tab=files");
            }
            else
            {
                StatusText.Text = Localization.T("下载失败: ") + (error ?? Localization.T("未知错误"));
            }
        }
        catch (OperationCanceledException)
        {
            // left page
        }
        catch (Exception ex)
        {
            if (_leftPage) return;
            Log.Error("下载导入失败", ex);
            StatusText.Text = Localization.T("下载失败: ") + ex.Message;
        }
        finally
        {
            _downloading = false;
            if (!_leftPage)
            {
                BusyRing.IsActive = false;
                DownloadButton.IsEnabled = true;
                FilesList.IsEnabled = true;
            }
        }
    }

    private static string DescribeCategory(string category) => category.ToUpperInvariant() switch
    {
        "MAIN" => Localization.T("主文件"),
        "UPDATE" => Localization.T("更新"),
        "OPTIONAL" => Localization.T("可选"),
        "MISCELLANEOUS" => Localization.T("其他"),
        "ARCHIVED" => Localization.T("旧版"),
        "OLD_VERSION" => Localization.T("旧版"),
        _ => category,
    };

    private void OpenFallback(string url)
    {
        _fallback ??= new DownloadFallbackController(DownloadFallbackBar,
            target => UiTask.Safe(() => SafeUri.LaunchHttpAsync(target)));
        _fallback.Show(url);
    }

    private async void Translate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_detail is null || _leftPage) return;

            if (_translated is not null)
            {
                var origMd = await Task.Run(() => HtmlToMarkdown.Convert(_detail.Description));
                if (_leftPage) return;
                DescriptionHost.Content = MarkdownRenderer.Render(origMd);
                SummaryText.Text = _originalSummary;
                _translated = null;
                TranslateButton.Content = Localization.T("翻译");
                return;
            }

            var ct = _pageCts?.Token ?? CancellationToken.None;
            BusyRing.IsActive = true;
            TranslateButton.IsEnabled = false;
            StatusText.Text = Localization.T("正在翻译…");
            try
            {
                var rawDesc = _detail.Description;
                var plain = await Task.Run(() => TranslationService.StripMarkdown(HtmlToMarkdown.Convert(rawDesc)), ct);
                if (_leftPage || ct.IsCancellationRequested) return;
                var summary = _originalSummary;

                var toEnglish = TranslationService.LooksChinese(plain + " " + summary);
                var from = toEnglish ? "zh-CN" : "en";
                var to = toEnglish ? "en" : "zh-CN";

                var result = string.IsNullOrWhiteSpace(plain)
                    ? null
                    : await TranslationService.TranslateAsync(plain, from, to, ct);
                var translatedSummary = string.IsNullOrWhiteSpace(summary)
                    ? ""
                    : await TranslationService.TranslateAsync(summary, from, to, ct) ?? summary;
                if (_leftPage || ct.IsCancellationRequested) return;

                if (string.IsNullOrWhiteSpace(result) && string.IsNullOrWhiteSpace(translatedSummary))
                {
                    StatusText.Text = Localization.T("翻译服务不可用（可能超限），已复制原文。");
                    try
                    {
                        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        package.SetText(plain);
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                    }
                    catch { /* clipboard busy */ }
                    return;
                }

                if (!string.IsNullOrWhiteSpace(translatedSummary))
                {
                    SummaryText.Text = translatedSummary;
                }

                if (!string.IsNullOrWhiteSpace(result))
                {
                    _translated = result;
                    DescriptionHost.Content = new TextBlock
                    {
                        Text = result,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    };
                }

                TranslateButton.Content = Localization.T("原文");
                StatusText.Text = Localization.T("已翻译（机器翻译，仅供参考）。");
            }
            catch (OperationCanceledException)
            {
                // left page
            }
            catch (Exception ex)
            {
                if (_leftPage) return;
                Log.Error("翻译失败", ex);
                StatusText.Text = Localization.T("翻译失败: ") + ex.Message;
            }
            finally
            {
                if (!_leftPage)
                {
                    BusyRing.IsActive = false;
                    TranslateButton.IsEnabled = true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Translate_Click", ex);
        }
    }
}
