using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SBModManager.Ui;

/// <summary>
/// Attached binding helper for <see cref="ToggleSwitch"/> inside virtualized lists.
/// WinUI 3 ListView recycling updates compiled <c>{x:Bind}</c> properties before or out of order
/// with <see cref="FrameworkElement.DataContext"/>; binding <see cref="ToggleSwitch.IsOn"/>
/// directly causes <see cref="ToggleSwitch.Toggled"/> to fire synchronously with a stale
/// DataContext, silently enabling/disabling unrelated mods while scrolling.
/// Routing model updates through <see cref="IsOnProperty"/> marks <see cref="IsSyncingProperty"/>
/// for the duration of the programmatic assignment so <c>Toggled</c> handlers can ignore it.
/// </summary>
public static class ToggleBinding
{
    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.RegisterAttached(
            "IsOn",
            typeof(bool),
            typeof(ToggleBinding),
            new PropertyMetadata(false, OnIsOnChanged));

    public static readonly DependencyProperty IsSyncingProperty =
        DependencyProperty.RegisterAttached(
            "IsSyncing",
            typeof(bool),
            typeof(ToggleBinding),
            new PropertyMetadata(false));

    public static bool GetIsOn(DependencyObject obj) => (bool)obj.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject obj, bool value) => obj.SetValue(IsOnProperty, value);

    public static bool GetIsSyncing(DependencyObject obj) => (bool)obj.GetValue(IsSyncingProperty);

    private static void SetIsSyncing(DependencyObject obj, bool value) => obj.SetValue(IsSyncingProperty, value);

    public static void Sync(ToggleSwitch toggle, bool value)
    {
        if (toggle.IsOn == value) return;
        SetIsSyncing(toggle, true);
        try
        {
            toggle.IsOn = value;
        }
        finally
        {
            SetIsSyncing(toggle, false);
        }
    }

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ToggleSwitch toggle)
        {
            Sync(toggle, (bool)e.NewValue);
        }
    }
}
