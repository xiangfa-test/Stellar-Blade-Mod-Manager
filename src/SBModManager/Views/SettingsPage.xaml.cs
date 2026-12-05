using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SBModManager.Services;
using Windows.System;
using SBModManager.Ui;

namespace SBModManager.Views;

public sealed partial class SettingsPage : Page, ILanguageAwarePage
{
    private bool _loading;
    private bool _migratingLibrary;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadSettings();
    }

    private IAppState State => AppServices.State;

    /// <summary>Re-render text this page built in code after a live language switch.</summary>
    public void OnLanguageChanged() => LoadSettings();

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            GameDirText.Text = State.GameDir is { } dir
                ? Localization.T("当前:") + " " + dir
                : Localization.T("尚未设置。点击「自动检测」或「浏览…」选择 StellarBlade 安装目录（包含 SB.exe 的目录）。");

            HardLinkToggle.IsOn = State.Config.UseHardLinks;
            NexusKeyBox.Password = State.Config.NexusApiKey ?? "";
            if (CredentialProtector.LastUnprotectFailed && string.IsNullOrEmpty(State.Config.NexusApiKey))
            {
                NexusKeyBox.PlaceholderText = Localization.T("已保存的 API Key 无法解密，请重新输入并保存");
            }
            ElevateToggle.IsOn = State.Config.ElevateOnStartup;
            NxmToggle.IsOn = State.Config.HandleNxmLinks;
            LaunchModeBox.SelectedIndex = State.Config.LaunchMode == "direct" ? 1 : 0;
            UpdateStatusText.Text = Localization.T("当前版本") + " " + AppUpdater.CurrentVersion;
            AutoUpdateToggle.IsOn = State.Config.AutoCheckUpdates;
            PakPrefixToggle.IsOn = State.Config.PakOrderPrefixEnabled;
            CrashCaptureToggle.IsOn = State.Config.CaptureGameCrashes;
            StartMenuToggle.IsOn = StartMenuShortcut.Exists();
            LanguageBox.SelectedIndex = (State.Config.Language == "en-US") ? 1 : 0;
            DebugToggle.IsOn = State.Config.ShowDebugPage;
            DataPathText.Text = AppPaths.Root;
            if (!string.IsNullOrWhiteSpace(AppPaths.LibraryFallbackWarning))
            {
                LibraryDirText.Text = string.Format(
                    Localization.T("当前（已回退默认）: {0}（原配置 {1} 不可用）"),
                    AppPaths.ModsRoot,
                    State.Config.LibraryDir ?? "");
            }
            else if (AppPaths.IsCustomModsRoot)
            {
                LibraryDirText.Text = Localization.T("当前（自定义）:") + " " + AppPaths.ModsRoot;
            }
            else
            {
                LibraryDirText.Text = string.Format(
                    Localization.T("当前（默认）: {0} — 建议改到与游戏同盘以节省 C 盘空间并启用硬链接。"),
                    AppPaths.ModsRoot);
            }
            ResetLibraryButton.IsEnabled = !_migratingLibrary &&
                (AppPaths.IsCustomModsRoot || !string.IsNullOrWhiteSpace(State.Config.LibraryDir));
            BrowseLibraryButton.IsEnabled = !_migratingLibrary;
            ThemeBox.SelectedIndex = State.Config.Theme switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0,
            };
        }
        finally
        {
            _loading = false;
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var hwnd = App.MainWindow is null
                ? IntPtr.Zero
                : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var folder = FileDialogService.PickFolder(hwnd, Localization.T("选择《剑星》安装目录（包含 SB.exe）"));
            if (string.IsNullOrWhiteSpace(folder)) return;
            if (!GameLocator.IsValidGameDir(folder))
            {
                ShowError(Localization.T("该目录不是有效的《剑星》安装目录（需要包含 SB.exe 与 SB/Content/Paks）。"));
                return;
            }
            SetGameDir(folder);
            LoadSettings();
        }
        catch (Exception ex)
        {
            Log.Error("选择游戏目录失败", ex);
            ShowError(Localization.T("打开目录选择框失败:") + " " + ex.Message);
        }
    }

    private void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        var dir = GameLocator.AutoDetect();
        if (dir is null)
        {
            ShowError(Localization.T("未找到游戏目录。请手动选择 StellarBlade 安装位置。"));
            return;
        }
        SetGameDir(dir);
        LoadSettings();
    }

    private void SetGameDir(string dir)
    {
        State.Config.GameDir = dir;
        State.Config.AutoDetectGame = true;
        State.SaveConfig();
        Log.Info("设置游戏目录: " + dir);
    }

    private async void BrowseLibrary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_migratingLibrary) return;
            var hwnd = App.MainWindow is null
                ? IntPtr.Zero
                : WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var folder = FileDialogService.PickFolder(hwnd, Localization.T("选择模组库存储目录"));
            if (string.IsNullOrWhiteSpace(folder)) return;
            await SwitchLibraryDirAsync(folder);
        }
        catch (Exception ex)
        {
            Log.Error("更改模组库目录失败", ex);
            ShowError(Localization.T("更改模组库目录失败:") + " " + ex.Message);
        }
    }

    private async void ResetLibrary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_migratingLibrary) return;
            await SwitchLibraryDirAsync(null);
        }
        catch (Exception ex)
        {
            Log.Error("恢复默认模组库目录失败", ex);
            ShowError(Localization.T("更改模组库目录失败:") + " " + ex.Message);
        }
    }

    private async Task SwitchLibraryDirAsync(string? targetDir)
    {
        var reset = string.IsNullOrWhiteSpace(targetDir);
        var desired = reset ? AppPaths.DefaultModsRoot : targetDir!;

        // If the configured custom dir was unavailable and we are already using default, resetting just clears the broken config.
        if (reset && !AppPaths.IsCustomModsRoot && !string.IsNullOrWhiteSpace(State.Config.LibraryDir))
        {
            State.Config.LibraryDir = null;
            AppPaths.SetCustomModsRoot(null);
            State.SaveConfig();
            LoadSettings();
            ShowInfo(Localization.T("模组库已更新"), Localization.T("已恢复为默认模组库目录。"));
            return;
        }

        var validationError = LibraryLocationService.ValidateTarget(desired, State.GameDir, AppPaths.ModsRoot);
        if (validationError is not null)
        {
            ShowError(validationError);
            return;
        }

        var existingMods = LibraryLocationService.CountModsIn(AppPaths.ModsRoot);
        var migrateExisting = false;

        if (existingMods > 0)
        {
            var canMigrate = !LibraryLocationService.IsParentOrChild(AppPaths.ModsRoot, desired);
            var body = string.Format(
                Localization.T("当前模组库中有 {0} 个已导入模组：\n\n原目录：{1}\n新目录：{2}"),
                existingMods, AppPaths.ModsRoot, desired);
            if (canMigrate)
            {
                body += "\n\n" + Localization.T("• 迁移现有模组：安全复制到新目录并更新已启用模组的部署，再清理旧目录。\n• 仅切换路径：保留原目录文件不变，直接读取新目录中的模组。");
            }
            else
            {
                body += "\n\n" + Localization.T("提示：新旧目录存在父子包含关系，不能自动迁移文件，仅支持直接切换路径。");
            }

            var dialog = new ContentDialog
            {
                Title = reset ? Localization.T("恢复默认模组库目录") : Localization.T("更改模组库目录"),
                Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = canMigrate ? Localization.T("迁移现有模组并切换") : Localization.T("仅切换路径"),
                SecondaryButtonText = canMigrate ? Localization.T("仅切换路径") : "",
                CloseButtonText = Localization.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            var choice = await Ui.Dialogs.ShowAsync(dialog, XamlRoot);
            if (choice == ContentDialogResult.None) return;
            migrateExisting = canMigrate && choice == ContentDialogResult.Primary;
        }

        _migratingLibrary = true;
        BrowseLibraryButton.IsEnabled = false;
        ResetLibraryButton.IsEnabled = false;
        LibraryMigrateProgress.Visibility = Visibility.Visible;
        LibraryMigrateProgress.IsIndeterminate = !migrateExisting;
        LibraryMigrateProgress.Value = 0;
        LibraryDirText.Text = migrateExisting
            ? Localization.T("正在迁移模组库，请勿关闭程序…")
            : Localization.T("正在切换模组库目录…");

        try
        {
            var progress = new Progress<(int Done, int Total, string Name)>(p =>
            {
                if (p.Total > 0)
                {
                    LibraryMigrateProgress.IsIndeterminate = false;
                    LibraryMigrateProgress.Value = p.Done * 100.0 / p.Total;
                    LibraryDirText.Text = string.Format(
                        Localization.T("正在迁移模组（{0}/{1}）…"), p.Done, p.Total);
                }
            });

            var result = await Task.Run(() => LibraryLocationService.SwitchTo(targetDir, migrateExisting, progress));
            if (!result.Success)
            {
                ShowError(result.Error ?? Localization.T("未知错误"));
                return;
            }

            var lines = new List<string>
            {
                string.Format(Localization.T("模组库目录已切换为：\n{0}"), result.NewPath),
            };
            if (migrateExisting)
            {
                lines.Add(string.Format(Localization.T("已迁移 {0} 个模组。"), result.MigratedCount));
                if (result.SkippedCount > 0)
                {
                    lines.Add(string.Format(Localization.T("跳过 {0} 个目标目录中已存在的同 ID 模组。"), result.SkippedCount));
                }
            }
            if (result.Redeployed)
            {
                lines.Add(Localization.T("已自动重建已启用模组的部署。"));
            }
            if (result.Warnings.Count > 0)
            {
                lines.Add("");
                lines.AddRange(result.Warnings.Take(5));
            }
            ShowInfo(Localization.T("模组库已更新"), string.Join("\n", lines));
        }
        finally
        {
            _migratingLibrary = false;
            LibraryMigrateProgress.IsIndeterminate = false;
            LibraryMigrateProgress.Visibility = Visibility.Collapsed;
            LoadSettings();
        }
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (State.GameDir is null)
        {
            ShowError(Localization.T("尚未设置有效的游戏目录。"));
            return;
        }
        var build = GameLocator.ReadSteamBuildId(State.GameDir);
        var mods = Deployer.PaksModsDir(State.GameDir);
        var ue4ss = Deployer.IsUe4ssInstalled(State.GameDir);
        var lines = new List<string>
        {
            Localization.T("游戏目录有效 ✓"),
            Localization.T("~mods 目录:") + " " + (Directory.Exists(mods) ? Localization.T("存在") : Localization.T("不存在（首次启用模组时会自动创建）")),
            Localization.T("UE4SS 运行库:") + " " + (ue4ss ? Localization.T("已安装") : Localization.T("未安装")),
        };
        if (!string.IsNullOrEmpty(build)) lines.Add("Steam buildid: " + build);
        ShowInfo(Localization.T("安装检查"), string.Join(Environment.NewLine, lines));
    }

    private void HardLink_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.Config.UseHardLinks = HardLinkToggle.IsOn;
        State.SaveConfig();
    }

    private void LaunchMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        // Ignore the transient empty selection used to refresh the closed ComboBox after a
        // language switch (see Localization.Apply), otherwise it would overwrite the value.
        if (LaunchModeBox.SelectedItem is not ComboBoxItem selected) return;
        var tag = selected.Tag as string ?? "steam";
        State.Config.LaunchMode = tag;
        State.SaveConfig();
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        // Same guard: an empty selection must not be treated as "follow system", which would
        // flash the theme while the ComboBox refreshes itself.
        if (ThemeBox.SelectedIndex < 0) return;
        State.Config.Theme = ThemeBox.SelectedIndex switch
        {
            1 => "light",
            2 => "dark",
            _ => "system",
        };
        State.SaveConfig();
        if (App.MainWindow?.Content is FrameworkElement root)
        {
            root.RequestedTheme = State.Config.Theme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }
    }

    private void OpenGameDir_Click(object sender, RoutedEventArgs e)
    {
        if (State.GameDir is null) { ShowError(Localization.T("尚未设置游戏目录。")); return; }
        GameLocator.OpenFolder(State.GameDir);
    }

    private void OpenLibrary_Click(object sender, RoutedEventArgs e) => GameLocator.OpenFolder(AppPaths.ModsRoot);

    private void OpenDataDir_Click(object sender, RoutedEventArgs e) => GameLocator.OpenFolder(AppPaths.Root);

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (State.GameDir is null) { ShowError(Localization.T("尚未设置游戏目录。")); return; }
        GameLocator.OpenFolder(Deployer.PaksModsDir(State.GameDir));
    }

    private void OpenConfig_Click(object sender, RoutedEventArgs e) => GameLocator.OpenFolder(AppPaths.GameConfigDir);

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => Log.OpenLogFolder();

    private void ShowInfo(string title, string message)
        => Ui.Dialogs.ShowInfo(XamlRoot, title, message);

    private void ShowError(string message) => ShowInfo(Localization.T("提示"), message);

    private void SaveNexusKey_Click(object sender, RoutedEventArgs e)
    {
        State.Config.NexusApiKey = string.IsNullOrWhiteSpace(NexusKeyBox.Password)
            ? null
            : NexusKeyBox.Password.Trim();
        if (State.Config.NexusApiKey is null && State is AppState app)
        {
            app.ClearPreservedApiKey();
        }
        State.SaveConfig();
        ShowInfo(Localization.T("已保存"), State.Config.NexusApiKey is null
            ? Localization.T("已清除 Nexus API Key。")
            : Localization.T("Nexus API Key 已保存在本机配置中。"));
    }

    private void Elevate_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.Config.ElevateOnStartup = ElevateToggle.IsOn;
        State.SaveConfig();
    }

    private void Nxm_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var exe = Environment.ProcessPath;
        try
        {
            if (NxmToggle.IsOn)
            {
                if (string.IsNullOrWhiteSpace(exe))
                {
                    throw new InvalidOperationException(Localization.T("无法确定当前程序路径。"));
                }
                var previous = NxmHandler.Register(exe);
                if (!string.IsNullOrWhiteSpace(previous))
                {
                    State.Config.PreviousNxmHandler = previous;
                }
                State.Config.HandleNxmLinks = true;
                State.SaveConfig();
                ShowInfo(Localization.T("已接管 nxm:// 链接"),
                    Localization.T("现在 Nexus 的「Mod Manager Download」会交给本工具。") + "\n" +
                    Localization.T("关闭此开关可恢复原来的处理程序（例如 Vortex）。"));
            }
            else
            {
                NxmHandler.Unregister(State.Config.PreviousNxmHandler);
                State.Config.HandleNxmLinks = false;
                State.Config.PreviousNxmHandler = null;
                State.SaveConfig();
                ShowInfo(Localization.T("已恢复 nxm:// 链接"), Localization.T("已把 nxm:// 处理程序恢复为之前的程序。"));
            }
        }
        catch (Exception ex)
        {
            Log.Error("切换 nxm:// 接管失败", ex);
            _loading = true;
            NxmToggle.IsOn = !NxmToggle.IsOn;
            _loading = false;
            ShowError(Localization.T("切换失败:") + " " + ex.Message);
        }
    }


    private AppUpdateInfo? _pendingUpdate;

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        ApplyUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = Localization.T("正在检查最新版本…");
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.IsIndeterminate = true;
        try
        {
            var info = await AppUpdater.CheckAsync();
            _pendingUpdate = info;
            if (info.IsNewer)
            {
                UpdateStatusText.Text = string.Format(Localization.T("发现新版本 {0}（当前 {1}）"), info.Tag, AppUpdater.CurrentVersion);
                ApplyUpdateButton.IsEnabled = info.Package is not null;
            }
            else
            {
                UpdateStatusText.Text = string.Format(Localization.T("已是最新版本（{0}）"), AppUpdater.CurrentVersion);
            }
        }
        catch (Exception ex)
        {
            Log.Error("检查应用更新失败", ex);
            UpdateStatusText.Text = Localization.T("检查失败:") + " " + ex.Message;
        }
        finally
        {
            UpdateProgress.IsIndeterminate = false;
            UpdateProgress.Visibility = Visibility.Collapsed;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void ApplyUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_pendingUpdate is not { IsNewer: true, Package: not null } update)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                Title = Localization.T("更新到 ") + update.Tag,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = string.Format(Localization.T("将下载 {0}，校验 SHA256 后关闭管理器、覆盖程序文件并自动重启。"), update.Package.Name) + "\n" +
                           Localization.T("模组库、设置和游戏目录都不会受影响；更新期间请不要强制结束进程。"),
                },
                PrimaryButtonText = Localization.T("下载并更新"),
                CloseButtonText = Localization.T("取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await Ui.Dialogs.ShowAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
            {
                return;
            }

            ApplyUpdateButton.IsEnabled = false;
            CheckUpdateButton.IsEnabled = false;
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateProgress.IsIndeterminate = false;
            UpdateProgress.Value = 0;
            try
            {
                var progress = new Progress<double>(percent =>
                {
                    UpdateStatusText.Text = string.Format(Localization.T("下载中 {0}%…"), percent.ToString("0"));
                    UpdateProgress.Value = percent;
                });
                var staged = await AppUpdater.PrepareAsync(update, progress);
                UpdateStatusText.Text = Localization.T("更新已下载，正在重启应用…");
                UpdateProgress.IsIndeterminate = true;
                AppUpdater.StartUpdater(staged);
                await Task.Delay(600);
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                Log.Error("应用更新失败", ex);
                UpdateStatusText.Text = Localization.T("更新失败:") + " " + ex.Message;
                UpdateProgress.IsIndeterminate = false;
                UpdateProgress.Visibility = Visibility.Collapsed;
                ApplyUpdateButton.IsEnabled = true;
                CheckUpdateButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: ApplyUpdate_Click", ex);
        }
    }

    private void ResetWindowSize_Click(object sender, RoutedEventArgs e)
    {
        State.Config.WindowWidth = 0;
        State.Config.WindowHeight = 0;
        State.Config.WindowSizePromptDone = false;
        State.Config.RememberWindowSize = false;
        State.SaveConfig();

        (App.MainWindow as MainWindow)?.ResetWindowSize();
    }

    private void Debug_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.Config.ShowDebugPage = DebugToggle.IsOn;
        State.SaveConfig();
        (App.MainWindow as MainWindow)?.ApplyDebugVisibility();
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (LanguageBox.SelectedItem is not ComboBoxItem item) return;
        var tag = item.Tag as string ?? "zh-CN";
        if (tag == State.Config.Language) return;

        State.Config.Language = tag;
        State.SaveConfig();
        (App.MainWindow as MainWindow)?.ApplyLanguage();
    }

    private void StartMenu_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var want = StartMenuToggle.IsOn;
        var ok = want ? StartMenuShortcut.Create() : StartMenuShortcut.Remove();
        if (!ok)
        {
            _loading = true;
            StartMenuToggle.IsOn = !want;
            _loading = false;
            ShowInfo(Localization.T("操作失败"), want
                ? Localization.T("无法创建开始菜单快捷方式（需要管理员权限，请允许 UAC 提示）。")
                : Localization.T("无法删除开始菜单快捷方式。"));
            return;
        }

        State.Config.StartMenuShortcutEnabled = want;
        State.SaveConfig();
        ShowInfo(want ? Localization.T("已添加") : Localization.T("已移除"),
            want ? Localization.T("已创建开始菜单快捷方式。") : Localization.T("已移除开始菜单快捷方式。"));
    }

    private void CrashCapture_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.Config.CaptureGameCrashes = CrashCaptureToggle.IsOn;
        State.SaveConfig();
        if (CrashCaptureToggle.IsOn) GameCrashWatcher.Start();
    }

    private void OpenCrashes_Click(object sender, RoutedEventArgs e)
        => GameLocator.OpenFolder(Path.Combine(AppPaths.Root, "crashes"));

    private void PakPrefix_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.Config.PakOrderPrefixEnabled = PakPrefixToggle.IsOn;
        State.SaveConfig();
    }

    private void AutoUpdate_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.Config.AutoCheckUpdates = AutoUpdateToggle.IsOn;
        State.SaveConfig();
    }

    private async void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        try
        {
        var url = _pendingUpdate?.ReleaseUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = $"https://github.com/{AppUpdater.Repository}/releases/latest";
        }
        await Ui.SafeUri.LaunchHttpAsync(url);
        }
        catch (Exception ex)
        {
            Log.Error("界面操作失败: OpenRelease_Click", ex);
        }
    }
}
