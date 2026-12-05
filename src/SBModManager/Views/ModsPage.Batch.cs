using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SBModManager.Services;
using SBModManager.ViewModels;

namespace SBModManager.Views;

public sealed partial class ModsPage
{
    private bool IsMultiSelect => ModList is not null && ModList.SelectionMode == ListViewSelectionMode.Multiple;

    private List<ModItem> GetSelectedModItems()
    {
        if (ModList is null) return new List<ModItem>();
        if (IsMultiSelect)
        {
            return ModList.SelectedItems.OfType<ModItem>().ToList();
        }
        return ModList.SelectedItem is ModItem single
            ? new List<ModItem> { single }
            : new List<ModItem>();
    }

    private void EnterMultiSelect()
    {
        if (ModList is null) return;
        if (ModList.SelectionMode != ListViewSelectionMode.Multiple)
        {
            ModList.SelectionMode = ListViewSelectionMode.Multiple;
        }
        MultiSelectButton.IsChecked = true;
        BatchActionBar.Visibility = Visibility.Visible;
        UpdateBatchBar();
    }

    private void ExitMultiSelect()
    {
        if (ModList is null) return;
        var keep = ModList.SelectedItems.OfType<ModItem>().LastOrDefault();
        ModList.SelectedItems.Clear();
        ModList.SelectionMode = ListViewSelectionMode.Single;
        if (keep is not null && Mods.Contains(keep))
        {
            ModList.SelectedItem = keep;
        }
        MultiSelectButton.IsChecked = false;
        BatchActionBar.Visibility = Visibility.Collapsed;
        UpdateBatchBar();
    }

    private void UpdateBatchBar()
    {
        if (BatchActionBar is null || ModList is null) return;
        if (!IsMultiSelect)
        {
            BatchActionBar.Visibility = Visibility.Collapsed;
            return;
        }

        BatchActionBar.Visibility = Visibility.Visible;
        var selectedCount = ModList.SelectedItems.Count;
        BatchSelectionText.Text = string.Format(Localization.T("已选 {0} / {1} 项"), selectedCount, Mods.Count);
        var hasSelection = selectedCount > 0;
        BatchEnableButton.IsEnabled = hasSelection;
        BatchDisableButton.IsEnabled = hasSelection;
        BatchTagButton.IsEnabled = hasSelection;
        BatchDeleteButton.IsEnabled = hasSelection;
    }

    private void MultiSelectButton_Click(object sender, RoutedEventArgs e)
    {
        if (MultiSelectButton.IsChecked == true)
        {
            EnterMultiSelect();
        }
        else
        {
            ExitMultiSelect();
        }
    }

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (Mods.Count == 0)
        {
            ShowMessage(InfoBarSeverity.Informational, Localization.T("提示"), Localization.T("当前列表没有可选模组。"));
            return;
        }

        if (IsMultiSelect && ModList.SelectedItems.Count == Mods.Count)
        {
            ModList.SelectedItems.Clear();
            UpdateBatchBar();
            return;
        }

        EnterMultiSelect();
        ModList.SelectAll();
        UpdateBatchBar();
    }

    private void SelectAll_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (XamlRoot is null) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox or AutoSuggestBox or PasswordBox or RichEditBox or TextBlock or RichTextBlock) return;
        if (ModsView.Visibility != Visibility.Visible || Mods.Count == 0) return;

        EnterMultiSelect();
        ModList.SelectAll();
        UpdateBatchBar();
        args.Handled = true;
    }

    private void ExitMultiSelect_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!IsMultiSelect || XamlRoot is null) return;
        if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > 0) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox or AutoSuggestBox or PasswordBox or RichEditBox) return;
        ExitMultiSelect();
        args.Handled = true;
    }

    private void ExitMultiSelect_Click(object sender, RoutedEventArgs e) => ExitMultiSelect();

    private void BatchSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (!IsMultiSelect) EnterMultiSelect();
        ModList.SelectAll();
        UpdateBatchBar();
    }

    private void BatchInvert_Click(object sender, RoutedEventArgs e)
    {
        if (!IsMultiSelect) EnterMultiSelect();
        var current = ModList.SelectedItems.OfType<ModItem>().ToHashSet();
        ModList.SelectedItems.Clear();
        foreach (var item in Mods)
        {
            if (!current.Contains(item))
            {
                ModList.SelectedItems.Add(item);
            }
        }
        UpdateBatchBar();
    }

    private void BatchClear_Click(object sender, RoutedEventArgs e)
    {
        ModList.SelectedItems.Clear();
        UpdateBatchBar();
    }

    private async void BatchEnable_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_batchBusy) return;
            if (!EnsureGame(out _)) return;
            var targets = GetSelectedModItems().Where(m => !m.Enabled).ToList();
            if (targets.Count == 0)
            {
                ShowMessage(InfoBarSeverity.Informational, Localization.T("提示"), Localization.T("所选模组都已处于启用状态。"));
                return;
            }
            if (targets.Count >= 2)
            {
                if (!await ConfirmAsync(Localization.T("启用所选模组"),
                    string.Format(Localization.T("确定要启用选中的 {0} 个未启用模组吗？"), targets.Count)))
                {
                    return;
                }
            }
            if (_batchBusy) return;

            _batchBusy = true;
            SetBusy(true);
            var enabledCount = 0;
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
                        enabledCount++;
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
                UpdateBatchBar();
                UpdateDetails(_detailItem);
            }

            ShowMessage(failed.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                Localization.T("批量启用完成"),
                failed.Count == 0
                    ? string.Format(Localization.T("已成功启用 {0} 个选中模组。"), enabledCount)
                    : string.Format(Localization.T("已启用 {0} 个，以下 {1} 个未启用:"), enabledCount, failed.Count) +
                      "\n" + string.Join(Environment.NewLine, failed.Take(8)));
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: BatchEnable_Click", ex);
        }
    }

    private async void BatchDisable_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_batchBusy) return;
            var targets = GetSelectedModItems().Where(m => m.Enabled).ToList();
            if (targets.Count == 0)
            {
                ShowMessage(InfoBarSeverity.Informational, Localization.T("提示"), Localization.T("所选模组中没有已启用的模组。"));
                return;
            }
            if (targets.Count >= 2)
            {
                if (!await ConfirmAsync(Localization.T("停用所选模组"),
                    string.Format(Localization.T("确定要停用选中的 {0} 个已启用模组吗？"), targets.Count)))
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
                UpdateBatchBar();
                UpdateDetails(_detailItem);
            }

            ShowMessage(InfoBarSeverity.Success, Localization.T("批量停用完成"),
                string.Format(Localization.T("已停用 {0} 个选中模组。"), targets.Count));
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("操作失败"), ex.Message);
            Log.Error("界面操作失败: BatchDisable_Click", ex);
        }
    }

    private async void BatchTag_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_batchBusy) return;
            var targets = GetSelectedModItems();
            if (targets.Count == 0) return;

            var input = new TextBox
            {
                PlaceholderText = Localization.T("输入标签名（多个用逗号分隔）"),
            };
            var modeBox = new ComboBox { SelectedIndex = 0, MinWidth = 180 };
            modeBox.Items.Add(new ComboBoxItem { Content = Localization.T("添加标签"), Tag = "add" });
            modeBox.Items.Add(new ComboBoxItem { Content = Localization.T("移除标签"), Tag = "remove" });

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = string.Format(Localization.T("将对已选中的 {0} 个模组批量修改标签："), targets.Count),
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(modeBox);
            panel.Children.Add(input);

            var dialog = new ContentDialog
            {
                Title = Localization.T("批量编辑标签"),
                Content = panel,
                PrimaryButtonText = Localization.T("确定"),
                CloseButtonText = Localization.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await Ui.Dialogs.ShowAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            var tags = input.Text
                .Split(new[] { ',', '，', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (tags.Count == 0) return;

            if (_batchBusy) return;
            var remove = (modeBox.SelectedItem as ComboBoxItem)?.Tag as string == "remove";
            _batchBusy = true;
            SetBusy(true);
            try
            {
                await Task.Run(() =>
                {
                    foreach (var item in targets)
                    {
                        var changed = false;
                        foreach (var tag in tags)
                        {
                            if (remove)
                            {
                                if (item.Record.Tags.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) > 0)
                                {
                                    changed = true;
                                }
                            }
                            else if (!item.Record.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                            {
                                item.Record.Tags.Add(tag);
                                changed = true;
                            }
                        }
                        if (changed) ModStore.Save(item.Record);
                    }
                });
                Reload();
                ShowMessage(InfoBarSeverity.Success, Localization.T("标签已更新"),
                    string.Format(Localization.T("已为 {0} 个模组更新标签。"), targets.Count));
            }
            finally
            {
                _batchBusy = false;
                SetBusy(false);
            }
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("操作失败"), ex.Message);
            Log.Error("界面操作失败: BatchTag_Click", ex);
        }
    }

    private async void BatchDelete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_batchBusy) return;
            var targets = GetSelectedModItems();
            if (targets.Count == 0) return;

            var msg = string.Format(Localization.T("确定要从模组库中永久删除选中的 {0} 个模组吗？"), targets.Count) +
                      "\n" + Localization.T("其中已启用的模组也会一并从游戏目录移除。");
            if (!await ConfirmAsync(Localization.T("批量删除模组"), msg)) return;
            if (_batchBusy) return;

            _batchBusy = true;
            SetBusy(true);
            var deleted = 0;
            var errors = new List<string>();
            try
            {
                await Task.Run(() =>
                {
                    foreach (var item in targets)
                    {
                        try
                        {
                            ModActions.Delete(item.Record);
                            deleted++;
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{item.Name}: {ex.Message}");
                        }
                    }
                });
                Reload();
                ShowMessage(errors.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                    Localization.T("批量删除完成"),
                    errors.Count == 0
                        ? string.Format(Localization.T("已删除 {0} 个模组。"), deleted)
                        : string.Format(Localization.T("已删除 {0} 个，{1} 个失败:"), deleted, errors.Count) +
                          "\n" + string.Join(Environment.NewLine, errors.Take(6)));
            }
            finally
            {
                _batchBusy = false;
                SetBusy(false);
            }
        }
        catch (Exception ex)
        {
            ShowMessage(InfoBarSeverity.Error, Localization.T("删除失败"), ex.Message);
            Log.Error("界面操作失败: BatchDelete_Click", ex);
        }
    }
}
