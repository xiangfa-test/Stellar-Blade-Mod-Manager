using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SBModManager.Models;
using SBModManager.Services;

namespace SBModManager.Views;

public sealed partial class ModsPage
{
    /// <summary>Single-shot timer used to debounce search-box rebuilds.</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchRebuildTimer;

    private void DetailSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _splitterDragging = true;
        _splitterStartX = e.GetCurrentPoint(ModsView).Position.X;
        _splitterStartWidth = DetailColumn.ActualWidth;
        DetailSplitter.CapturePointer(e.Pointer);
        DetailSplitterLine.Opacity = 1;
        e.Handled = true;
    }

    private void DetailSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging) return;

        var pointerX = e.GetCurrentPoint(ModsView).Position.X;
        var delta = _splitterStartX - pointerX; // dragging left widens the details pane
        var available = ModsView.ActualWidth;
        var maxDetail = Math.Max(MinDetailWidth, available - MinListWidth - DetailSplitter.ActualWidth - 40);
        var width = Math.Clamp(_splitterStartWidth + delta, MinDetailWidth, maxDetail);

        DetailColumn.Width = new GridLength(width);
        e.Handled = true;
    }

    private void DetailSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging) return;
        _splitterDragging = false;
        DetailSplitter.ReleasePointerCapture(e.Pointer);
        DetailSplitterLine.Opacity = 0.55;
        SaveDetailWidth();
        e.Handled = true;
    }

    private void DetailSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _splitterDragging = false;
        DetailSplitterLine.Opacity = 0.55;
    }

    private void DetailSplitter_PointerEntered(object sender, PointerRoutedEventArgs e)
        => DetailSplitterLine.Opacity = 1;

    private void DetailSplitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging)
        {
            DetailSplitterLine.Opacity = 0.55;
        }
    }

    private void DetailSplitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        DetailColumn.Width = new GridLength(DefaultDetailWidth);
        SaveDetailWidth();
        e.Handled = true;
    }

    private void SaveDetailWidth()
    {
        try
        {
            State.Config.ModsDetailWidth = DetailColumn.ActualWidth;
            State.SaveConfig();
        }
        catch
        {
            // best effort
        }
    }

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            ScheduleModsRebuild();
        }
    }

    /// <summary>
    /// Typing used to rebuild the whole list (including the full conflict analysis) on every
    /// keystroke, which made the search box laggy. Restart a single-shot 250 ms timer instead so
    /// only the last keystroke triggers a rebuild. The timer runs on the UI thread and does not
    /// block input while pending.
    /// </summary>
    private void ScheduleModsRebuild()
    {
        if (DispatcherQueue is null)
        {
            RebuildMods();
            return;
        }

        var timer = _searchRebuildTimer;
        if (timer is null)
        {
            timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(250);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                _searchRebuildTimer?.Stop();
                RebuildMods();
            };
            _searchRebuildTimer = timer;
        }
        else
        {
            // A newer keystroke supersedes the pending rebuild window.
            timer.Stop();
        }

        timer.Start();
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var available = e.NewSize.Width;
        if (available <= 0) return;
        var current = DetailColumn.ActualWidth > 0 ? DetailColumn.ActualWidth : DetailColumn.Width.Value;
        if (_lastAvailableWidth <= 0 || _lastAvailableWidth == available)
        {
            _lastAvailableWidth = available;
            return;
        }

        var ratio = current / _lastAvailableWidth;
        var max = Math.Max(MinDetailWidth, available * 0.45);
        var target = Math.Clamp(ratio * available, MinDetailWidth, max);
        DetailColumn.Width = new GridLength(target);
        State.Config.ModsDetailWidth = target;
        _lastAvailableWidth = available;
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressFilterRebuild || Localization.IsApplying) return;
        if (sender is ComboBox cb && cb.SelectedIndex < 0) return;
        RebuildMods();
    }

    private void UpdateCnsFilters()
    {
        _suppressFilterRebuild = true;
        try
        {
            var selectedRole = RoleFilter.SelectedIndex > 0 ? RoleFilter.SelectedItem as string : null;
            var selectedType = TypeFilter.SelectedIndex > 0 ? TypeFilter.SelectedItem as string : null;

            var roles = State.Library.SelectMany(r => r.CnsCharacters)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var types = State.Library.SelectMany(r => r.CnsOutfitTypes)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var allRolesLabel = Localization.T("全部角色");
            var allTypesLabel = Localization.T("全部类型");
            RoleFilter.ItemsSource = new[] { allRolesLabel }.Concat(roles).ToList();
            TypeFilter.ItemsSource = new[] { allTypesLabel }.Concat(types).ToList();
            RoleFilter.SelectedItem = selectedRole is not null && roles.Contains(selectedRole, StringComparer.OrdinalIgnoreCase)
                ? selectedRole
                : allRolesLabel;
            TypeFilter.SelectedItem = selectedType is not null && types.Contains(selectedType, StringComparer.OrdinalIgnoreCase)
                ? selectedType
                : allTypesLabel;
            // Hide CNS-only dropdowns when the library contains no CNS outfits so the filter bar stays clean.
            RoleFilter.Visibility = roles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TypeFilter.Visibility = types.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _suppressFilterRebuild = false;
        }
    }

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilterRebuild = true;
        try
        {
            SearchBox.Text = "";
            StateFilter.SelectedIndex = 0;
            ModTypeFilter.SelectedIndex = 0;
            if (RoleFilter.Items.Count > 0) RoleFilter.SelectedIndex = 0;
            if (TypeFilter.Items.Count > 0) TypeFilter.SelectedIndex = 0;
        }
        finally
        {
            _suppressFilterRebuild = false;
        }
        RebuildMods();
    }

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SearchBox.Focus(FocusState.Programmatic);
        args.Handled = true;
    }

    private void RefreshAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Reload();
        ShowMessage(InfoBarSeverity.Informational, Localization.T("已刷新"), Localization.T("模组库与游戏目录已重新扫描。"));
        args.Handled = true;
    }

    private void DeleteAccel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (XamlRoot is null) return;
        if (ModsView.Visibility != Visibility.Visible) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox or AutoSuggestBox or PasswordBox or RichEditBox or TextBlock or RichTextBlock) return;
        if (IsMultiSelect)
        {
            if (ModList.SelectedItems.Count == 0) return;
            args.Handled = true;
            BatchDelete_Click(this, new RoutedEventArgs());
            return;
        }
        if (_detailItem is null) return;
        args.Handled = true;
        DeleteMod_Click(this, new RoutedEventArgs());
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        Reload();
        ShowMessage(InfoBarSeverity.Informational, Localization.T("已刷新"), Localization.T("模组库与游戏目录已重新扫描。"));
    }

    private void Selector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var external = sender.SelectedItem is { } item && sender.Items.IndexOf(item) > 0;
        ModsView.Visibility = external ? Visibility.Collapsed : Visibility.Visible;
        ExternalView.Visibility = external ? Visibility.Visible : Visibility.Collapsed;
        if (external && IsMultiSelect)
        {
            ExitMultiSelect();
        }
        if (BatchActionBar is not null && external)
        {
            BatchActionBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (GameDir is null)
        {
            ShowMessage(InfoBarSeverity.Warning, Localization.T("未设置游戏目录"), Localization.T("请先在「设置」中指定游戏安装目录。"));
            return;
        }
        GameLocator.OpenFolder(Deployer.PaksModsDir(GameDir));
    }

    private void OpenLibraryFolder_Click(object sender, RoutedEventArgs e)
        => GameLocator.OpenFolder(AppPaths.ModsRoot);

    private void OpenGameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (GameDir is null)
        {
            ShowMessage(InfoBarSeverity.Warning, Localization.T("未设置游戏目录"), Localization.T("请先在「设置」中指定游戏安装目录。"));
            return;
        }
        GameLocator.OpenFolder(GameDir);
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Log.OpenLogFolder();

    private void More_Click(object sender, RoutedEventArgs e)
    {
        // Flyout is shown by the button itself.
    }

    private void LaunchGame_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GameLocator.Launch(GameDir, State.Config.LaunchMode);
            ShowMessage(InfoBarSeverity.Informational, Localization.T("正在启动"), Localization.T("已发送启动请求，请稍候…"));
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("启动失败"), ex.Message);
        }
    }
}
