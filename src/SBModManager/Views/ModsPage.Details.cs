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


namespace SBModManager.Views;

public sealed partial class ModsPage
{
    private void AddFomodDescription(Panel panel, FomodPlugin plugin)
    {
        if (string.IsNullOrWhiteSpace(plugin.Description)) return;
        panel.Children.Add(new TextBlock
        {
            Text = plugin.Description,
            Margin = new Thickness(28, 0, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Style = ResourceStyle("CaptionTextBlockStyle"),
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
        });
    }

    private void UpdateDetails(ModItem? item)
    {
        _detailItem = item;
        if (item is null)
        {
            DetailsEmpty.Visibility = Visibility.Visible;
            DetailsScroll.Visibility = Visibility.Collapsed;
            return;
        }
        DetailsEmpty.Visibility = Visibility.Collapsed;
        DetailsScroll.Visibility = Visibility.Visible;
        DetailName.Text = item.Name;
        DetailSubtitle.Text = item.Subtitle;
        DetailMeta.Text = item.ImportedText + "   ·   " + item.FileCountText +
                          (State.IsEnabled(item.Record.Id) ? "   ·   " + Localization.T("当前已部署") : "");
        DetailSource.Text = string.IsNullOrWhiteSpace(item.SourceText)
            ? ""
            : string.Format(Localization.T("来源: {0}"), item.SourceText);
        DetailPreview.Source = null;
        DetailPreview.Visibility = Visibility.Collapsed;
        var previews = item.Record.PreviewImages.Count > 0
            ? item.Record.PreviewImages
            : (string.IsNullOrWhiteSpace(item.Record.PreviewImage) ? new List<string>() : new List<string> { item.Record.PreviewImage });
        PreviewMoreButton.Visibility = previews.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (previews.Count > 0 &&
            PathGuard.TryCombineUnderRoot(item.Record.ModDir, previews[0], out var previewPath) &&
            File.Exists(previewPath))
        {
            try
            {
                DetailPreview.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(previewPath));
                DetailPreview.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Log.Warn("加载预览图失败: " + ex.Message);
            }
        }
        DetailTargetsText.Text = string.Join(Environment.NewLine, item.TargetPaths);
        DetailTags.Text = item.Record.Tags.Count == 0
            ? Localization.T("标签: （未设置）")
            : string.Format(Localization.T("标签: {0}"), string.Join(" · ", item.Record.Tags));
        var cnsParts = new List<string>();
        if (item.Record.CnsFits.Count > 0) cnsParts.Add(Localization.T("服装") + ": " + string.Join(" / ", item.Record.CnsFits.Take(6)));
        if (item.Record.CnsCharacters.Count > 0) cnsParts.Add(Localization.T("角色") + ": " + string.Join(" / ", item.Record.CnsCharacters));
        if (item.Record.CnsOutfitTypes.Count > 0) cnsParts.Add(Localization.T("类型") + ": " + string.Join(" / ", item.Record.CnsOutfitTypes.Take(4)));
        if (item.Record.CnsRequirements.Count > 0) cnsParts.Add(Localization.T("依赖") + ": " + string.Join(" / ", item.Record.CnsRequirements.Take(4)));
        DetailCns.Text = cnsParts.Count == 0 ? "" : "CNS  " + string.Join("   ·   ", cnsParts);
        DetailCns.Visibility = DetailCns.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var deps = DependencyChecker.Check(item.Record);
        DetailDeps.Text = deps.Count == 0
            ? ""
            : Localization.T("缺少依赖") + ": " + string.Join(" / ", deps.Select(d => d.Missing)) +
              (deps.Any(d => d.Blocking) ? Localization.T("（启用前需要先装）") : "");
        DetailDeps.Visibility = DetailDeps.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DetailNotes.Text = string.IsNullOrWhiteSpace(item.Record.Notes) ? "" : Localization.T("备注") + ": " + item.Record.Notes;
        var showUpdate = item.Record.UpdateAvailable && !item.Record.IgnoreUpdate;
        UpdateModButton.Visibility = showUpdate ? Visibility.Visible : Visibility.Collapsed;
        IgnoreUpdateButton.Content = item.Record.IgnoreUpdate ? Localization.T("恢复更新提示") : Localization.T("忽略此更新");
        IgnoreUpdateButton.Visibility = item.Record.UpdateAvailable || item.Record.IgnoreUpdate
            ? Visibility.Visible
            : Visibility.Collapsed;
        NexusPageButton.Visibility = item.Record.NexusModId is > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailNexusThumb.Source = null;
        DetailNexusThumb.Visibility = Visibility.Collapsed;
        if (Ui.SafeUri.TryCreateHttp(item.Record.NexusThumbnailUrl, out var thumbUri))
        {
            try
            {
                DetailNexusThumb.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(thumbUri);
                DetailNexusThumb.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Log.Warn("加载 Nexus 缩略图失败: " + ex.Message);
            }
        }
        DetailUpdate.Text = item.Record.IgnoreUpdate
            ? Localization.T("已忽略此模组的更新提示")
            : item.Record.UpdateAvailable
            ? string.Format(Localization.T("可更新: {0} → {1}"),
                item.VersionLabel, item.Record.LatestVersion)
            : (item.Record.LastCheckedAt is { } checkedAt
                ? string.Format(Localization.T("已是最新（检查于 {0}）"),
                    checkedAt.LocalDateTime.ToString("MM-dd HH:mm"))
                : "");
        DetailUpdate.Visibility = string.IsNullOrEmpty(DetailUpdate.Text) ? Visibility.Collapsed : Visibility.Visible;

        _suppressVersionChange = true;
        try
        {
            var siblings = Mods
                .Where(m => m.Record.Id != item.Record.Id &&
                            !string.IsNullOrWhiteSpace(m.Record.GroupKey) &&
                            string.Equals(m.Record.GroupKey, item.Record.GroupKey, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.Record.ImportedAt)
                .ToList();
            if (siblings.Count == 0)
            {
                VersionPanel.Visibility = Visibility.Collapsed;
                VersionBox.ItemsSource = null;
            }
            else
            {
                var versions = new List<ModItem> { item };
                versions.AddRange(siblings);
                VersionPanel.Visibility = Visibility.Visible;
                VersionBox.ItemsSource = versions;
                VersionBox.SelectedItem = item;
            }
        }
        finally
        {
            _suppressVersionChange = false;
        }

        // This pane is rebuilt in code on every selection and starts out collapsed, so the
        // one-time Apply that runs on navigation never sees its controls: translate it here,
        // and again after layout has realised the ScrollViewer's content.
        Localization.ApplyDeferred(DetailsScroll);
    }

    private void OpenModDir_Click(object sender, RoutedEventArgs e)
    {
        if (_detailItem is ModItem item)
        {
            GameLocator.OpenFolder(item.Record.ModDir);
        }
    }

    private Task<bool> ConfirmAsync(string title, string message)
        => Ui.Dialogs.ConfirmAsync(XamlRoot, title, message);

    private async void VersionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
        if (_suppressVersionChange) return;
        if (VersionBox.SelectedItem is not ModItem selected) return;
        if (_detailItem is ModItem current && current.Record.Id == selected.Record.Id) return;

        if (!selected.Enabled)
        {
            await SetModEnabledAsync(selected, true);
        }
        if (!IsMultiSelect)
        {
            ModList.SelectedItem = selected;
        }
        UpdateDetails(selected);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: VersionBox_SelectionChanged", ex);
        }
    }

    private async void EditMeta_Click(object sender, RoutedEventArgs e)
    {
        try
        {
        if (_detailItem is not ModItem item)
        {
            ShowMessage(InfoBarSeverity.Warning, Localization.T("未选择模组"), Localization.T("先在左侧选择一个模组。"));
            return;
        }

        var localTag = CollectionInstaller.LocalTag;
        var tags = new List<string>(item.Record.Tags);

        // Existing user tags across the library, most used first, for one-click adding.
        var suggestions = State.Library
            .SelectMany(r => r.Tags)
            .Where(t => !string.IsNullOrWhiteSpace(t) &&
                        !t.StartsWith("合集:", StringComparison.OrdinalIgnoreCase))
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Key)
            .Take(16)
            .ToList();

        var tagPanel = new StackPanel { Spacing = 4 };
        var suggestPanel = new StackPanel { Spacing = 6 };
        var tagInput = new TextBox
        {
            PlaceholderText = Localization.T("输入标签后按回车添加，例如：服装"),
        };
        var tagHint = new TextBlock
        {
            Text = string.Format(Localization.T("「{0}」是默认合集标签，不可移除；其它标签点 × 删除。"), localTag),
            TextWrapping = TextWrapping.Wrap,
            Style = ResourceStyle("CaptionTextBlockStyle"),
            Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
        };

        void AddTag(string raw)
        {
            var text = (raw ?? "").Trim();
            if (text.Length == 0) return;
            if (text.Length > 24) text = text[..24];
            if (!tags.Any(t => string.Equals(t, text, StringComparison.OrdinalIgnoreCase)))
            {
                tags.Add(text);
            }
        }

        void RebuildSuggestions()
        {
            suggestPanel.Children.Clear();
            var available = suggestions
                .Where(t => !tags.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (available.Count == 0)
            {
                suggestPanel.Children.Add(new TextBlock
                {
                    Text = Localization.T("（暂无其它可用标签）"),
                    Style = ResourceStyle("CaptionTextBlockStyle"),
                    Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
                });
                return;
            }

            // Lay the quick-add buttons out in rows of four.
            for (var i = 0; i < available.Count; i += 4)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (var tag in available.Skip(i).Take(4))
                {
                    var add = new Button
                    {
                        Content = "+ " + tag,
                        Padding = new Thickness(8, 2, 8, 2),
                        FontSize = 12,
                    };
                    add.Click += (_, _) =>
                    {
                        AddTag(tag);
                        RebuildChips();
                    };
                    row.Children.Add(add);
                }
                suggestPanel.Children.Add(row);
            }
        }

        void RebuildChips()
        {
            tagPanel.Children.Clear();
            if (tags.Count == 0)
            {
                tagPanel.Children.Add(new TextBlock
                {
                    Text = Localization.T("（还没有标签，输入后按回车添加）"),
                    Style = ResourceStyle("CaptionTextBlockStyle"),
                    Foreground = ResourceBrush("TextFillColorSecondaryBrush"),
                });
            }

            foreach (var tag in tags.ToList())
            {
                var isLocal = string.Equals(tag, localTag, StringComparison.OrdinalIgnoreCase);

                var chipRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                chipRow.Children.Add(new TextBlock { Text = tag, VerticalAlignment = VerticalAlignment.Center });

                if (isLocal)
                {
                    chipRow.Children.Add(new TextBlock
                    {
                        Text = Localization.T("默认"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Style = ResourceStyle("CaptionTextBlockStyle"),
                        Foreground = ResourceBrush("TextFillColorTertiaryBrush"),
                    });
                }
                else
                {
                    var remove = new Button
                    {
                        Content = new FontIcon { Glyph = "\uE711", FontSize = 10 },
                        Padding = new Thickness(4, 2, 4, 2),
                        Background = null,
                        BorderThickness = new Thickness(0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    ToolTipService.SetToolTip(remove, Localization.T("移除标签"));
                    remove.Click += (_, _) =>
                    {
                        tags.Remove(tag);
                        RebuildChips();
                    };
                    chipRow.Children.Add(remove);
                }

                tagPanel.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(10, 4, 10, 4),
                    CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(1),
                    BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush"),
                    Background = ResourceBrush("SubtleFillColorSecondaryBrush"),
                    Child = chipRow,
                });
            }

            RebuildSuggestions();
        }

        tagInput.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter)
            {
                return;
            }

            args.Handled = true;
            AddTag(tagInput.Text);
            tagInput.Text = "";
            RebuildChips();
        };

        RebuildChips();

        var notesBox = new TextBox
        {
            Text = item.Record.Notes,
            AcceptsReturn = true,
            Height = 96,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = Localization.T("自定义备注（仅本地保存）"),
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = Localization.T("标签") });
        panel.Children.Add(tagPanel);
        panel.Children.Add(tagInput);
        panel.Children.Add(tagHint);
        panel.Children.Add(new TextBlock { Text = Localization.T("快速添加已有标签") });
        panel.Children.Add(suggestPanel);
        panel.Children.Add(new TextBlock { Text = Localization.T("备注") });
        panel.Children.Add(notesBox);

        var dialog = new ContentDialog
        {
            Title = Localization.T("编辑标签 / 备注"),
            Content = new ScrollViewer { MaxHeight = 480, Content = panel },
            PrimaryButtonText = Localization.T("保存"),
            CloseButtonText = Localization.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await Ui.Dialogs.ShowAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        // The default local collection tag is part of the collection membership and is kept.
        if (item.Record.Tags.Any(t => string.Equals(t, localTag, StringComparison.OrdinalIgnoreCase)) &&
            !tags.Any(t => string.Equals(t, localTag, StringComparison.OrdinalIgnoreCase)))
        {
            tags.Insert(0, localTag);
        }

        item.Record.Tags = tags;
        item.Record.Notes = notesBox.Text.Trim();
        ModStore.Save(item.Record);
        item.Refresh();
        RebuildMods();
        UpdateDetails(item);
        ShowMessage(InfoBarSeverity.Success, Localization.T("已保存"), string.Format(Localization.T("「{0}」的标签与备注已更新。"), item.Name));
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: EditMeta_Click", ex);
        }
    }

    private async void OpenGallery_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_detailItem is not ModItem item) return;
            var previews = item.Record.PreviewImages.Count > 0
                ? item.Record.PreviewImages
                : (string.IsNullOrWhiteSpace(item.Record.PreviewImage) ? new List<string>() : new List<string> { item.Record.PreviewImage });
            var paths = previews
                .Select(rel => PathGuard.TryCombineUnderRoot(item.Record.ModDir, rel, out var full) ? full : null)
                .Where(p => p is not null && File.Exists(p))
                .Select(p => p!)
                .ToList();
            if (paths.Count == 0) return;

            var image = new Image
            {
                MaxHeight = 520,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
            };
            var caption = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Style = ResourceStyle("CaptionTextBlockStyle"),
            };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(image);
            panel.Children.Add(caption);

            var index = 0;
            void Show(int i)
            {
                index = (i + paths.Count) % paths.Count;
                try
                {
                    image.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(paths[index]));
                }
                catch
                {
                    // ignore broken image
                }
                caption.Text = $"{index + 1} / {paths.Count}   {Path.GetFileName(paths[index])}";
            }
            Show(0);

            var dialog = new ContentDialog
            {
                Title = item.Name,
                Content = panel,
                PrimaryButtonText = Localization.T("下一张"),
                SecondaryButtonText = Localization.T("上一张"),
                CloseButtonText = Localization.T("关闭"),
                DefaultButton = ContentDialogButton.Primary,
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                Show(index + 1);
                args.Cancel = true;
            };
            dialog.SecondaryButtonClick += (_, args) =>
            {
                Show(index - 1);
                args.Cancel = true;
            };
            await Ui.Dialogs.ShowAsync(dialog, XamlRoot);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: OpenGallery_Click", ex);
        }
    }

    private void DetailPreview_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        => OpenGallery_Click(sender, new RoutedEventArgs());


}
