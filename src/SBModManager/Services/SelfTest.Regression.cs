using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SBModManager.Models;
using SBModManager.Ui;

namespace SBModManager.Services;

/// <summary>
/// Security, persistence, update, network, crash-watcher and localization regression checks
/// executed as part of <see cref="SelfTest.Run"/>. All tests here are offline and clean up after themselves.
/// </summary>
public static partial class SelfTest
{
    private static readonly Regex PlaceholderPattern = new(@"\{(\d+(?::[^}]+)?)\}", RegexOptions.Compiled);

    private delegate void CheckFn(string name, bool ok, string? detail = null);

    private static void RunRegressionChecks(
        CheckFn check,
        string gameDir,
        List<ModRecord> madeMods,
        List<string> tempCleanup)
    {
        var workRoot = Path.Combine(AppPaths.TempRoot, "selftest-reg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workRoot);
        tempCleanup.Add(workRoot);

        // ------------------------------------------------------------ 1. PathGuard & Safety Guard
        check("安全边界：PathGuard 拒绝路径穿越、绝对路径与 Windows 保留设备名",
            !PathGuard.TryCombineUnderRoot(workRoot, @"..\escape.txt", out _) &&
            !PathGuard.TryCombineUnderRoot(workRoot, @"a\..\..\escape.txt", out _) &&
            !PathGuard.TryCombineUnderRoot(workRoot, @"C:\Windows\System32\cmd.exe", out _) &&
            !PathGuard.TryCombineUnderRoot(workRoot, @"sub\CON.pak", out _) &&
            !PathGuard.IsSafeSegment("..") &&
            !PathGuard.IsSafeSegment("...") &&
            !PathGuard.IsSafeSegment("CON") &&
            !PathGuard.IsSafeSegment("NUL.txt") &&
            !PathGuard.IsSafeSegment("COM1") &&
            !PathGuard.IsSafeSegment(@"a\b") &&
            PathGuard.TryCombineUnderRoot(workRoot, @"sub/ok.pak", out var safeJoined) &&
            PathGuard.IsUnderRoot(workRoot, safeJoined));

        check("暂存目录隔离：ModStore 忽略迁移与备份临时目录",
            ModStore.IsStagingFolderName(".migrating-abc123") &&
            ModStore.IsStagingFolderName("mod123.bak-20261205") &&
            !ModStore.IsStagingFolderName("a1b2c3d4e5f6"));

        check("自检守卫：拒绝 %TEMP% 根本身与子串伪装路径",
            UnsafeGameDirReason(Path.GetTempPath()) is not null &&
            UnsafeGameDirReason(AppPaths.Root) is not null &&
            UnsafeGameDirReason(@"C:\my_scratch_backup\StellarBlade") is not null);

        // ------------------------------------------------------------ 2. SafeUri & QuoteArgument & NxmHandler
        check("安全链接：SafeUri 仅放行 http/https 并拦截危险协议",
            SafeUri.TryCreateHttp("https://www.nexusmods.com/stellarblade/mods/1", out _) &&
            SafeUri.TryCreateHttp("http://example.com/a", out _) &&
            !SafeUri.TryCreateHttp("file:///C:/Windows/win.ini", out _) &&
            !SafeUri.TryCreateHttp("ms-msdt:/id", out _) &&
            !SafeUri.TryCreateHttp(@"\\evil\share\a.exe", out _) &&
            !SafeUri.TryCreateHttp("https://example.com/\r\nfoo", out _));

        var qSpace = Program.QuoteArgument("a b");
        var qQuote = Program.QuoteArgument("a\"b");
        var qSlash = Program.QuoteArgument(@"C:\dir with space\");
        check("提权参数转义：空格、引号与末尾反斜杠",
            qSpace == "\"a b\"" &&
            qQuote == "\"a\\\"b\"" &&
            qSlash == "\"C:\\dir with space\\\\\"",
            $"{qSpace} | {qQuote} | {qSlash}");

        check("nxm 链接严格校验：拒绝越界域名、溢出与非 ASCII 数字",
            !NxmHandler.TryParse(@"nxm://..\evil/mods/1/files/2", out _) &&
            !NxmHandler.TryParse("nxm://stellarblade/mods/999999999999999999/files/1", out _) &&
            !NxmHandler.TryParse("nxm://stellarblade/mods/١٢٣/files/1", out _) &&
            NxmHandler.TryParse("nxm://stellarblade/mods/42/files/99", out var okNxm) &&
            okNxm.ModId == 42 && okNxm.FileId == 99);

        // ------------------------------------------------------------ 3. ArchiveService Zip-Slip & Zip-Bomb
        var slipZip = Path.Combine(workRoot, "zipslip.zip");
        using (var zip = ZipFile.Open(slipZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("../escaped.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("evil");
        }
        var slipDir = Path.Combine(workRoot, "slip-out");
        var slipErr = ArchiveService.Extract(slipZip, slipDir);
        check("归档安全：Zip-Slip 返回安全错误且不回退外部解压",
            slipErr is not null &&
            slipErr.Contains("非法路径", StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(workRoot, "escaped.txt")),
            slipErr);

        var bombZip = Path.Combine(workRoot, "zipbomb.zip");
        using (var zip = ZipFile.Open(bombZip, ZipArchiveMode.Create))
        {
            for (var i = 0; i < 4; i++)
            {
                var e = zip.CreateEntry($"chunk{i}.bin");
                using var s = e.Open();
                s.Write(new byte[4096]);
            }
        }
        var bombDir = Path.Combine(workRoot, "bomb-out");
        var bombBlocked = false;
        try
        {
            ArchiveService.ExtractZipSafe(bombZip, bombDir, maxBytes: 8192, maxEntries: 100);
        }
        catch (Exception ex) when (ex is ArchiveService.ArchiveSecurityException or InvalidOperationException)
        {
            bombBlocked = ex.Message.Contains("体积过大", StringComparison.Ordinal);
        }
        check("归档安全：多文件累计解压体积超限被拦截", bombBlocked);

        // ------------------------------------------------------------ 4. FOMOD & Deployer Path Traversal
        var evilFomod = Path.Combine(workRoot, "evil-fomod.zip");
        using (var zip = ZipFile.Open(evilFomod, ZipArchiveMode.Create))
        {
            void Add(string name, string body)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open());
                w.Write(body);
            }
            Add("fomod/ModuleConfig.xml", """
                <config>
                  <requiredInstallFiles>
                    <file source="good.pak" destination="../../evil_pwn.pak" />
                  </requiredInstallFiles>
                  <installSteps>
                    <installStep name="Step">
                      <optionalFileGroups>
                        <group name="G" type="SelectExactlyOne">
                          <plugins>
                            <plugin name="P"><files><folder source="good" destination="../escape" /></files></plugin>
                            <plugin name="P2"><files><folder source="good" /></files></plugin>
                          </plugins>
                        </group>
                      </optionalFileGroups>
                    </installStep>
                  </installSteps>
                </config>
                """);
            Add("good.pak", "P");
            Add("good/a.pak", "A");
        }
        var fomodRes = ModImporter.ImportArchiveAsync(evilFomod, cfg =>
        {
            var p = cfg.Steps.SelectMany(s => s.Groups).SelectMany(g => g.Plugins).First();
            return Task.FromResult<IReadOnlyList<FomodPlugin>?>(new[] { p });
        }).GetAwaiter().GetResult();
        if (fomodRes.Mod is not null) madeMods.Add(fomodRes.Mod);
        check("FOMOD 安全：越界 destination 被拦截",
            fomodRes.Mod is null && !File.Exists(Path.Combine(workRoot, "evil_pwn.pak")),
            fomodRes.Error);

        var evilDeployRecord = new ModRecord
        {
            Name = "EvilTarget",
            Type = ModType.GameRoot,
            Files = new List<string> { @"..\..\evil_outside.txt" },
        };
        var deployTraversalBlocked = false;
        try
        {
            Deployer.ComputeTargets(evilDeployRecord, gameDir);
        }
        catch (InvalidOperationException)
        {
            deployTraversalBlocked = true;
        }
        check("部署安全：ComputeTargets 拦截越界目标路径", deployTraversalBlocked);

        // ------------------------------------------------------------ 5. Multi-Mod Shared Vanilla Backup & Read-Only Deploy
        var vanillaDir = Path.Combine(gameDir, "SB", "Content", "Movies");
        Directory.CreateDirectory(vanillaDir);
        var vanillaShared = Path.Combine(vanillaDir, "RegSharedVanilla.bk2");
        File.WriteAllText(vanillaShared, "VANILLA-ORIG");
        tempCleanup.Add(vanillaShared);

        var modV1 = new ModRecord { Name = "RegVanilla1", Type = ModType.Video, Priority = 50 };
        var modV2 = new ModRecord { Name = "RegVanilla2", Type = ModType.Video, Priority = 51 };
        var dirV1 = AppPaths.ModDir(modV1.Id);
        var dirV2 = AppPaths.ModDir(modV2.Id);
        Directory.CreateDirectory(Path.Combine(dirV1, "SB", "Content", "Movies"));
        Directory.CreateDirectory(Path.Combine(dirV2, "SB", "Content", "Movies"));
        var srcV1 = Path.Combine(dirV1, "SB", "Content", "Movies", "RegSharedVanilla.bk2");
        var srcV2 = Path.Combine(dirV2, "SB", "Content", "Movies", "RegSharedVanilla.bk2");
        File.WriteAllText(srcV1, "MOD-V1");
        File.WriteAllText(srcV2, "MOD-V2");
        // Also test read-only file handling during deploy & delete!
        File.SetAttributes(srcV1, FileAttributes.ReadOnly);
        modV1.Files = new List<string> { @"SB\Content\Movies\RegSharedVanilla.bk2" };
        modV2.Files = new List<string> { @"SB\Content\Movies\RegSharedVanilla.bk2" };
        ModStore.Save(modV1);
        ModStore.Save(modV2);
        madeMods.Add(modV1);
        madeMods.Add(modV2);
        AppServices.State.ReloadLibrary();

        var dv1 = Deployer.Deploy(modV1, gameDir, force: true);
        var dv2 = Deployer.Deploy(modV2, gameDir, force: true);
        Deployer.RedeployAll(gameDir);
        // Undeploy modV1 first (the earlier deployer), then modV2 (the later overlayer) — vanilla MUST survive!
        Deployer.Undeploy(modV1.Id);
        var stillModV2 = File.Exists(vanillaShared) && File.ReadAllText(vanillaShared) == "MOD-V2";
        Deployer.Undeploy(modV2.Id);
        var vanillaRestored = File.Exists(vanillaShared) && File.ReadAllText(vanillaShared) == "VANILLA-ORIG";
        check("多模组覆盖原版文件：重建部署并错序停用后原版完整还原",
            dv1.Success && dv2.Success && stillModV2 && vanillaRestored,
            $"dv1={dv1.Success} dv2={dv2.Success} mid={stillModV2} restored={vanillaRestored}");

        // Delete read-only mod cleanly
        var roDeleted = false;
        try
        {
            ModStore.Delete(modV1);
            roDeleted = !Directory.Exists(dirV1);
        }
        catch
        {
            roDeleted = false;
        }
        check("只读文件：ModStore.Delete 可强制删除含只读属性的模组目录", roDeleted);
        madeMods.Remove(modV1);
        ModStore.Delete(modV2);
        madeMods.Remove(modV2);
        AppServices.State.ReloadLibrary();
        try { FileSafe.DeleteFileForce(vanillaShared); } catch { }

        // ------------------------------------------------------------ 6. DPAPI CredentialProtector Round-Trip
        var secretPlain = "sbmm-test-api-key-12345";
        var protectedVal = CredentialProtector.Protect(secretPlain);
        var unprotectedVal = CredentialProtector.Unprotect(protectedVal);
        var legacyPlainPass = CredentialProtector.Unprotect("legacy-plaintext-key");
        check("凭据保护：DPAPI 加解密往返与旧版明文兼容",
            protectedVal is not null &&
            protectedVal.StartsWith("dpapi:", StringComparison.Ordinal) &&
            protectedVal != secretPlain &&
            unprotectedVal == secretPlain &&
            legacyPlainPass == "legacy-plaintext-key");

        // ------------------------------------------------------------ 7. AppUpdater SemVer, CleanupRoot, Script
        check("更新器 SemVer：预发布版本低于正式版",
            AppUpdater.CompareVersions("1.14.3-beta.1", "1.14.3") < 0 &&
            AppUpdater.CompareVersions("1.14.3", "1.14.3-rc.1") > 0 &&
            AppUpdater.CompareVersions("1.14.3-alpha.1", "1.14.3-beta.1") < 0 &&
            AppUpdater.CompareVersions("v1.14.10", "v1.14.2") > 0);

        var fakeTempRoot = Path.Combine(workRoot, "fake-temp");
        var flatStage = Path.Combine(fakeTempRoot, "update-abc123");
        var nestedStage = Path.Combine(flatStage, "SBModManager");
        check("更新器清理边界：扁平与嵌套包均不误删 TempRoot",
            string.Equals(AppUpdater.ResolveCleanupRoot(flatStage, fakeTempRoot), flatStage, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(AppUpdater.ResolveCleanupRoot(nestedStage, fakeTempRoot), flatStage, StringComparison.OrdinalIgnoreCase) &&
            AppUpdater.ResolveCleanupRoot(fakeTempRoot, fakeTempRoot) is null);

        var psScript = AppUpdater.BuildUpdaterScript();
        check("更新脚本安全：使用环境变量传参且带 -LiteralPath",
            psScript.Contains("$env:SBMM_UPD_SOURCE", StringComparison.Ordinal) &&
            psScript.Contains("-LiteralPath", StringComparison.Ordinal));

        // ------------------------------------------------------------ 8. NexusService, NexusDetailService, TranslationService
        var col1 = NexusService.ParseCollectionRef("https://www.nexusmods.com/games/stellarblade/collections/abc123");
        var col2 = NexusService.ParseCollectionRef("https://next.nexusmods.com/stellarblade/collections/xyz789");
        check("合集链接解析：兼容 /games/<domain> 与旧格式",
            col1.Game == "stellarblade" && col1.Slug == "abc123" &&
            col2.Game == "stellarblade" && col2.Slug == "xyz789");

        using (var detailDoc = JsonDocument.Parse("{\"downloads\":\"12345\",\"size\":null,\"endorsements\":77}"))
        {
            var root = detailDoc.RootElement;
            check("N网详情数值解析：兼容字符串数字与 null",
                NexusDetailService.GetLong(root, "downloads") == 12345 &&
                NexusDetailService.GetLong(root, "size") == 0 &&
                NexusDetailService.GetLong(root, "endorsements") == 77);
        }

        var shortHead = "HEAD_LINE";
        var longBody = new string('汉', 220); // 660 UTF-8 bytes > 450
        var shortTail = "TAIL_LINE";
        var chunks = TranslationService.Split($"{shortHead}\n{longBody}\n{shortTail}");
        var rejoined = string.Join("", chunks).Replace("\n", "");
        check("翻译分段：超长行按 UTF-8 字节切分且不乱序",
            chunks.Count >= 3 &&
            chunks.All(c => Encoding.UTF8.GetByteCount(c) <= 450) &&
            chunks[0].StartsWith(shortHead, StringComparison.Ordinal) &&
            chunks[^1].TrimEnd('\n').EndsWith(shortTail, StringComparison.Ordinal) &&
            rejoined.Length == shortHead.Length + longBody.Length + shortTail.Length,
            $"chunks={chunks.Count}");

        // ------------------------------------------------------------ 9. GameCrashWatcher Window & PakInspector False Collision
        var exitTime = DateTimeOffset.UtcNow;
        check("崩溃窗口判定：以退出时间为准（游玩超 1 分钟后退出仍有效）",
            GameCrashWatcher.IsWithinPendingWindow(exitTime, exitTime.AddSeconds(10)) &&
            !GameCrashWatcher.IsWithinPendingWindow(exitTime, exitTime.AddSeconds(90)));

        var utocFile = Path.Combine(workRoot, "reg-assets.utoc");
        File.WriteAllBytes(utocFile, Encoding.ASCII.GetBytes("\0Game/A/\0Mesh.uasset\0Game/B/\0Mesh.uasset\0"));
        var paths = PakInspector.ExtractAssetPaths(utocFile);
        check("资源冲突扫描：提取完整路径且不同目录同名不误报",
            paths.Contains("Game/A/Mesh.uasset", StringComparer.OrdinalIgnoreCase) &&
            paths.Contains("Game/B/Mesh.uasset", StringComparer.OrdinalIgnoreCase) &&
            !paths.Contains("Mesh.uasset", StringComparer.OrdinalIgnoreCase),
            string.Join(",", paths));

        // ------------------------------------------------------------ 10. Localization Placeholder Parity & InfoBar Independence
        var phOk = true;
        var phDetail = "";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Localization.StringsPath));
            var enObj = doc.RootElement.GetProperty("en-US");
            foreach (var prop in enObj.EnumerateObject())
            {
                var kPh = PlaceholderPattern.Matches(prop.Name).Select(m => m.Value).OrderBy(s => s, StringComparer.Ordinal).ToList();
                var vPh = PlaceholderPattern.Matches(prop.Value.GetString() ?? "").Select(m => m.Value).OrderBy(s => s, StringComparer.Ordinal).ToList();
                if (!kPh.SequenceEqual(vPh, StringComparer.Ordinal))
                {
                    phOk = false;
                    phDetail = $"占位符不匹配: {prop.Name}";
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            phOk = false;
            phDetail = ex.Message;
        }
        check("翻译表占位符一致性：{0}/{1} 索引完全匹配", phOk, phDetail);

        var infoBarOk = OnUiThread(() =>
        {
            var bar = new Microsoft.UI.Xaml.Controls.InfoBar
            {
                Title = "已启用",
                Message = "已停用",
            };
            Localization.Apply(bar);
            return bar.Title != bar.Message;
        }, false);
        check("本地化隔离：InfoBar Title 与 Message 缓存互不覆盖", infoBarOk);

        // ------------------------------------------------------------ 10b. DependencyChecker built-in DLC & CNS self-check
        var cnsBaseSelf = new ModRecord
        {
            Name = "CustomNanosuitSystem",
            Type = ModType.GameRoot,
            Files = new List<string>
            {
                @"SB\Binaries\Win64\ue4ss\Mods\DekCNS\Scripts\main.lua",
                @"SB\Content\Paks\~mods\CustomNanosuitSystem\Cosmetics\Default.dekcns.json",
            },
            CnsRequirements = new List<string> { "CheckSaveData", "NikkeDLC", "NierDLC" },
        };
        check("依赖检测：CNS 基础包不自报缺失且过滤游戏内置 DLC/存档标记",
            DependencyChecker.Check(cnsBaseSelf).Count == 0 &&
            DependencyChecker.IsBuiltInGameRequirement("CheckSaveData-BS_02") &&
            DependencyChecker.IsBuiltInGameRequirement("NikkeDLC") &&
            !DependencyChecker.IsBuiltInGameRequirement("CustomBodyFramework"));

        // ------------------------------------------------------------ 11. Custom Mod Library Directory & Migration
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var driveRoot = Path.GetPathRoot(workRoot) ?? @"C:\";
        check("模组库路径校验：拦截磁盘根、系统目录、游戏目录与数据根目录",
            LibraryLocationService.ValidateTarget(driveRoot, gameDir) is not null &&
            LibraryLocationService.ValidateTarget(winDir, gameDir) is not null &&
            LibraryLocationService.ValidateTarget(gameDir, gameDir) is not null &&
            LibraryLocationService.ValidateTarget(Path.Combine(gameDir, "SB"), gameDir) is not null &&
            LibraryLocationService.ValidateTarget(AppPaths.Root, gameDir) is not null &&
            LibraryLocationService.ValidateTarget(AppPaths.BackupsRoot, gameDir) is not null &&
            LibraryLocationService.IsParentOrChild(workRoot, Path.Combine(workRoot, "child")));

        var origLibDir = AppServices.State.Config.LibraryDir;
        var origCustom = AppPaths.IsCustomModsRoot ? AppPaths.ModsRoot : null;
        var sandboxLibA = Path.Combine(Path.GetTempPath(), "sbmm-selftest-lib-a-" + Guid.NewGuid().ToString("N")[..8]);
        var sandboxLibB = Path.Combine(Path.GetTempPath(), "sbmm-selftest-lib-b-" + Guid.NewGuid().ToString("N")[..8]);
        tempCleanup.Add(sandboxLibA);
        tempCleanup.Add(sandboxLibB);
        var libMod = new ModRecord { Name = "RegCustomLibMod", Type = ModType.Pak, Priority = 60 };
        try
        {
            // Isolate into empty sandbox dirs under %TEMP% so this check never touches any live library.
            Directory.CreateDirectory(sandboxLibA);
            AppPaths.SetCustomModsRoot(sandboxLibA);
            AppServices.State.Config.LibraryDir = sandboxLibA;
            AppServices.State.ReloadLibrary();

            var libModOrigDir = AppPaths.ModDir(libMod.Id);
            Directory.CreateDirectory(libModOrigDir);
            File.WriteAllText(Path.Combine(libModOrigDir, "CustomLib_P.pak"), "LIB-DATA");
            libMod.Files = new List<string> { "CustomLib_P.pak" };
            ModStore.Save(libMod);
            AppServices.State.ReloadLibrary();
            var enabledBefore = ModActions.Enable(libMod);

            var sw1 = LibraryLocationService.SwitchTo(sandboxLibB, migrateExisting: true);
            var movedFile = Path.Combine(sandboxLibB, libMod.Id, "CustomLib_P.pak");
            var switchedOk = sw1.Success &&
                             AppPaths.IsCustomModsRoot &&
                             string.Equals(AppPaths.ModsRoot, sandboxLibB, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(AppServices.State.Config.LibraryDir, sandboxLibB, StringComparison.OrdinalIgnoreCase) &&
                             File.Exists(movedFile) &&
                             !Directory.Exists(libModOrigDir) &&
                             AppServices.State.Library.Any(m => m.Id == libMod.Id);
            check("自定义模组库：迁移并切换路径后模组与部署保持完整",
                enabledBefore.Success && switchedOk,
                sw1.Error ?? $"migrated={sw1.MigratedCount} redeployed={sw1.Redeployed}");

            var swBack = LibraryLocationService.SwitchTo(sandboxLibA, migrateExisting: true);
            var restoredFile = Path.Combine(sandboxLibA, libMod.Id, "CustomLib_P.pak");
            check("自定义模组库：迁回原目录后模组完整保留",
                swBack.Success &&
                string.Equals(AppPaths.ModsRoot, sandboxLibA, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(restoredFile) &&
                !Directory.Exists(Path.Combine(sandboxLibB, libMod.Id)),
                swBack.Error);
        }
        finally
        {
            try { ModActions.Delete(libMod); } catch { }
            AppPaths.SetCustomModsRoot(origCustom);
            AppServices.State.Config.LibraryDir = origLibDir;
            AppServices.State.SaveConfig();
            AppServices.State.ReloadLibrary();
        }

        // ------------------------------------------------------------ 12. ToggleBinding virtualization guard & Localization empty ToggleSwitch
        var toggleGuardOk = OnUiThread(() =>
        {
            var toggle = new Microsoft.UI.Xaml.Controls.ToggleSwitch
            {
                OnContent = "",
                OffContent = "",
            };
            Localization.Apply(toggle);
            var emptyPreserved = (toggle.OnContent as string) == "" && (toggle.OffContent as string) == "";

            var userEvents = 0;
            var syncedEvents = 0;
            toggle.Toggled += (_, _) =>
            {
                if (SBModManager.Ui.ToggleBinding.GetIsSyncing(toggle)) syncedEvents++;
                else userEvents++;
            };
            SBModManager.Ui.ToggleBinding.SetIsOn(toggle, true);
            SBModManager.Ui.ToggleBinding.SetIsOn(toggle, false);
            SBModManager.Ui.ToggleBinding.Sync(toggle, true);
            var afterProgrammatic = userEvents == 0 && syncedEvents == 3 && toggle.IsOn;
            toggle.IsOn = false; // simulates user toggle outside ToggleBinding
            return emptyPreserved && afterProgrammatic && userEvents == 1 && !SBModManager.Ui.ToggleBinding.GetIsSyncing(toggle);
        }, false);
        check("虚拟化开关守卫：保留空开关文案且容器复用不触发误启用", toggleGuardOk);
    }
}
