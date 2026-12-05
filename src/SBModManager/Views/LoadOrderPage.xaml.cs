using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SBModManager.Models;
using SBModManager.Services;

namespace SBModManager.Views;

public sealed class LoadOrderItem : INotifyPropertyChanged
{
    private string _priorityText = "";

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string EnabledText { get; set; } = "";
    public bool Enabled { get; set; }

    public string PriorityText
    {
        get => _priorityText;
        set
        {
            if (_priorityText == value) return;
            _priorityText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PriorityText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class LoadOrderPage : Page, ILanguageAwarePage
{
    public ObservableCollection<LoadOrderItem> Items { get; } = new();

    private static IAppState State => AppServices.State;

    public LoadOrderPage()
    {
        InitializeComponent();
        OrderList.ItemsSource = Items;
        Loaded += (_, _) => Reload();
    }

    /// <summary>Re-render text this page built in code after a live language switch.</summary>
    public void OnLanguageChanged() => Reload();

    private void Reload()
    {
        var selectedId = (OrderList.SelectedItem as LoadOrderItem)?.Id;
        Items.Clear();

        var ordered = State.Library
            .OrderBy(m => m.Priority)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
        {
            var record = ordered[i];
            Items.Add(new LoadOrderItem
            {
                Id = record.Id,
                Name = record.Name,
                Subtitle = Ui.ModTypeText.Of(record.Type) + (string.IsNullOrWhiteSpace(record.Version) ? "" : "  ·  v" + record.Version.TrimStart('v', 'V')),
                EnabledText = State.IsEnabled(record.Id) ? Localization.T("已启用") : Localization.T("未启用"),
                Enabled = State.IsEnabled(record.Id),
                PriorityText = i.ToString(),
            });
        }

        if (selectedId is not null)
        {
            OrderList.SelectedItem = Items.FirstOrDefault(i => i.Id == selectedId);
        }

        StatusText.Text = string.Format(Localization.T("{0} 个模组，拖动排序后点「应用顺序」。"), Items.Count);
        EmptyOrderPanel.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        Reload();
    }

    private void Top_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        MoveSelectedTo(0);
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        MoveSelected(-1);
    }

    private void Down_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        MoveSelected(+1);
    }

    private void Bottom_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        MoveSelectedTo(Items.Count - 1);
    }

    private void MoveSelected(int delta)
    {
        if (_applying) return;
        if (OrderList.SelectedItem is not LoadOrderItem item) return;
        var index = Items.IndexOf(item);
        MoveSelectedTo(index + delta);
    }

    private void MoveSelectedTo(int target)
    {
        if (_applying) return;
        if (OrderList.SelectedItem is not LoadOrderItem item) return;
        var index = Items.IndexOf(item);
        if (index < 0 || target < 0 || target >= Items.Count || index == target) return;

        Items.Move(index, target);
        OrderList.SelectedItem = item;
        SaveOrder();
    }

    private void OrderList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (_applying) return;
        SaveOrder();
    }

    private void SaveOrder(bool markPending = true)
    {
        var changed = false;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            item.PriorityText = i.ToString();
            var record = State.Library.FirstOrDefault(r => r.Id == item.Id);
            if (record is null) continue;
            if (record.Priority == i) continue;
            record.Priority = i;
            ModStore.Save(record);
            changed = true;
        }

        State.ReloadLibrary();
        if (markPending && changed)
        {
            PendingOrderBar.IsOpen = true;
            StatusText.Text = Localization.T("顺序已保存（尚未应用到游戏目录）。");
        }
    }

    private bool _applying;

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_applying) return;
            if (State.GameDir is not { } gameDir)
            {
                StatusText.Text = Localization.T("请先在设置里选择游戏目录。");
                return;
            }

            _applying = true;
            SetOrderEditingEnabled(false);
            try
            {
                SaveOrder(markPending: false);
                StatusText.Text = Localization.T("正在按加载顺序重建部署…");
                var (ok, failed) = await Task.Run(() => Deployer.RedeployAll(gameDir));
                State.ReloadLibrary();
                Reload();
                PendingOrderBar.IsOpen = false;
                StatusText.Text = string.Format(Localization.T("已按加载顺序重建部署：成功 {0}，失败 {1}。"), ok, failed);

                if (failed > 0)
                {
                    var dialog = new ContentDialog
                    {
                        Title = Localization.T("部分模组部署失败"),
                        Content = new TextBlock
                        {
                            TextWrapping = TextWrapping.Wrap,
                            Text = string.Format(Localization.T("成功 {0} 个，失败 {1} 个。"), ok, failed) + "\n" +
                                   Localization.T("请查看日志或「模组管理 → 冲突链分析」了解冲突情况。"),
                        },
                        CloseButtonText = Localization.T("好"),
                    };
                    await Ui.Dialogs.ShowAsync(dialog, XamlRoot);
                }
            }
            finally
            {
                _applying = false;
                SetOrderEditingEnabled(true);
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: Apply_Click", ex);
        }
    }

    private void SetOrderEditingEnabled(bool enabled)
    {
        ApplyButton.IsEnabled = enabled;
        TopButton.IsEnabled = enabled;
        UpButton.IsEnabled = enabled;
        DownButton.IsEnabled = enabled;
        BottomButton.IsEnabled = enabled;
        RefreshButton.IsEnabled = enabled;
        OrderList.CanDragItems = enabled;
        OrderList.CanReorderItems = enabled;
    }
}
