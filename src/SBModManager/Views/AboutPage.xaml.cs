using Microsoft.UI.Xaml.Controls;
using SBModManager.Services;

namespace SBModManager.Views;

public sealed partial class AboutPage : Page, ILanguageAwarePage
{
    public AboutPage()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshDynamicText();
        RefreshDynamicText();
    }

    public void OnLanguageChanged() => RefreshDynamicText();

    private void RefreshDynamicText()
    {
        VersionLine.Text = $"v{AppUpdater.CurrentVersion} · WinUI 3 · .NET 8 · Windows App SDK 1.8";
        LibraryPathLine.Text = string.Format(Localization.T("模组库位置: {0}"), AppPaths.ModsRoot);
    }
}
