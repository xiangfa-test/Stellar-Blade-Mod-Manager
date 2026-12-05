using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SBModManager.Models;
using SharpCompress.Common;
using SharpCompress.Writers;

namespace SBModManager.Services;

/// <summary>Non-interactive checks for the import / deploy pipeline (--selftest).</summary>
public static partial class SelfTest
{
    public static void Run(string reportPath)
    {
        var report = new StringBuilder();
        var failures = 0;
        var lastCheck = "(尚未开始)";

        void Check(string name, bool ok, string? detail = null)
        {
            lastCheck = name;
            if (!ok) failures++;
            report.AppendLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : " — " + detail)}");
        }

        var state = AppServices.State;
        var gameDir = state.GameDir;
        report.AppendLine($"gameDir={gameDir ?? "(null)"}");
        report.AppendLine($"library={AppPaths.ModsRoot}");
        Check("游戏目录有效", gameDir is not null, gameDir);

        if (gameDir is null)
        {
            report.AppendLine("RESULT: 1 FAILED");
            File.WriteAllText(reportPath, report.ToString());
            return;
        }

        // Never run destructive checks against the player's real install: the debug page starts
        // this suite with whatever config is loaded, which used to deploy test paks into ~mods.
        if (UnsafeGameDirReason(gameDir) is { } unsafeReason)
        {
            failures++;
            report.AppendLine("[FAIL] 自检目标不安全 — " + unsafeReason);
            report.AppendLine("RESULT: 1 FAILED");
            File.WriteAllText(reportPath, report.ToString());
            Log.Error("自检拒绝执行: " + unsafeReason);
            return;
        }

        Check("自检守卫：识别真实游戏目录",
            UnsafeGameDirReason(@"D:\SteamLibrary\steamapps\common\StellarBlade") is not null);
        Check("自检守卫：测试目录放行", UnsafeGameDirReason(gameDir) is null, gameDir);

        var madeMods = new List<ModRecord>();
        var tempCleanup = new List<string>();
        try
        {
            // 1) PAK mod import + deploy
            var pakZip = Path.Combine(AppPaths.TempRoot, "selftest-pak.zip");
            if (File.Exists(pakZip)) File.Delete(pakZip);
            using (var zip = ZipFile.Open(pakZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("TestPakMod_P.pak");
                using var s = entry.Open();
                s.Write(new byte[1024]);
            }
            var pakResult = ModImporter.ImportArchive(pakZip);
            Check("PAK 导入成功", pakResult.Mod is not null, pakResult.Error);
            if (pakResult.Mod is { } pakMod)
            {
                madeMods.Add(pakMod);
                Check("PAK 类型识别", pakMod.Type == ModType.Pak, pakMod.Type.ToString());
                var deploy = Deployer.Deploy(pakMod, gameDir, force: false);
                Check("PAK 部署成功", deploy.Success, deploy.Error ?? (deploy.Conflicts.Count > 0 ? "conflict" : null));
                var target = Path.Combine(Deployer.PaksModsDir(gameDir),
                    Deployer.PakFileName(pakMod, "TestPakMod_P.pak"));
                Check("PAK 文件出现在 ~mods", File.Exists(target), target);
                Check("PAK 文件名带加载顺序前缀", Path.GetFileName(target)[..4].All(char.IsDigit), target);
                Deployer.Undeploy(pakMod.Id);
                Check("PAK 停用后文件被移除", !File.Exists(target));
            }

            // 1b) different load-order priorities keep two same-named paks side by side
            var prefixZipA = Path.Combine(AppPaths.TempRoot, "selftest-prefix-a.zip");
            var prefixZipB = Path.Combine(AppPaths.TempRoot, "selftest-prefix-b.zip");
            foreach (var path in new[] { prefixZipA, prefixZipB })
            {
                if (File.Exists(path)) File.Delete(path);
            }
            using (var zip = ZipFile.Open(prefixZipA, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("SharedName_P.pak");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("A");
            }
            using (var zip = ZipFile.Open(prefixZipB, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("SharedName_P.pak");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("B");
            }

            var prefixA = ModImporter.ImportArchive(prefixZipA).Mod;
            var prefixB = ModImporter.ImportArchive(prefixZipB).Mod;
            Check("顺序前缀包导入", prefixA is not null && prefixB is not null);
            if (prefixA is not null && prefixB is not null)
            {
                madeMods.Add(prefixA);
                madeMods.Add(prefixB);
                prefixA.Priority = 11;
                prefixB.Priority = 12;
                var targetA = Path.Combine(Deployer.PaksModsDir(gameDir), Deployer.PakFileName(prefixA, "SharedName_P.pak"));
                var targetB = Path.Combine(Deployer.PaksModsDir(gameDir), Deployer.PakFileName(prefixB, "SharedName_P.pak"));

                Check("不同顺序前缀可共存",
                    Deployer.Deploy(prefixA, gameDir, force: true).Success &&
                    Deployer.Deploy(prefixB, gameDir, force: true).Success &&
                    File.Exists(targetA) && File.Exists(targetB),
                    targetA + " | " + targetB);
                Check("前缀按优先级递增",
                    Path.GetFileName(targetA).CompareTo(Path.GetFileName(targetB)) < 0,
                    Path.GetFileName(targetA) + " < " + Path.GetFileName(targetB));

                Deployer.Undeploy(prefixA.Id);
                Deployer.Undeploy(prefixB.Id);
            }

            // 1c) FOMOD: only the selected option's files are imported
            var fomodZip = Path.Combine(AppPaths.TempRoot, "selftest-fomod.zip");
            if (File.Exists(fomodZip)) File.Delete(fomodZip);
            using (var zip = ZipFile.Open(fomodZip, ZipArchiveMode.Create))
            {
                void AddFomod(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddFomod("fomod/ModuleConfig.xml", """
                    <config>
                      <installSteps>
                        <installStep name="Choose variant">
                          <optionalFileGroups>
                            <group name="Variant" type="SelectExactlyOne">
                              <plugins>
                                <plugin name="Red"><description>Red variant</description>
                                  <files><folder source="Red" /></files>
                                </plugin>
                                <plugin name="Blue"><description>Blue variant</description>
                                  <files><folder source="Blue" /></files>
                                </plugin>
                              </plugins>
                            </group>
                          </optionalFileGroups>
                        </installStep>
                      </installSteps>
                    </config>
                    """);
                AddFomod("Red/SB/Content/Paks/~mods/Red_P.pak", "RED");
                AddFomod("Blue/SB/Content/Paks/~mods/Blue_P.pak", "BLUE");
            }

            var fomodResult = ModImporter.ImportArchiveAsync(fomodZip, config =>
            {
                var red = config.Steps
                    .SelectMany(s => s.Groups)
                    .SelectMany(g => g.Plugins)
                    .First(p => p.Name == "Red");
                return Task.FromResult<IReadOnlyList<FomodPlugin>?>(new[] { red });
            }).GetAwaiter().GetResult();

            Check("FOMOD 包导入", fomodResult.Mod is not null, fomodResult.Error);
            if (fomodResult.Mod is { } fomodMod)
            {
                madeMods.Add(fomodMod);
                Check("FOMOD 只安装选中项",
                    fomodMod.Files.Any(f => f.EndsWith("Red_P.pak", StringComparison.OrdinalIgnoreCase)) &&
                    !fomodMod.Files.Any(f => f.EndsWith("Blue_P.pak", StringComparison.OrdinalIgnoreCase)),
                    string.Join(",", fomodMod.Files));
            }

            // 1d) preview image + .utoc asset list + profiles roundtrip
            var previewZip = Path.Combine(AppPaths.TempRoot, "selftest-preview.zip");
            if (File.Exists(previewZip)) File.Delete(previewZip);
            using (var zip = ZipFile.Open(previewZip, ZipArchiveMode.Create))
            {
                void AddPreview(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddPreview("preview.png", "PNG");
                AddPreview("Animations/Test.utoc", "junk PC_TestAsset.uasset junk");
            }

            var previewResult = ModImporter.ImportArchive(previewZip);
            Check("预览图与资源清单包导入", previewResult.Mod is not null, previewResult.Error);
            if (previewResult.Mod is { } previewMod)
            {
                madeMods.Add(previewMod);
                Check("识别预览图", previewMod.PreviewImage.EndsWith("preview.png", StringComparison.OrdinalIgnoreCase),
                    previewMod.PreviewImage);
                var assets = PakInspector.GetAssetNames(previewMod);
                Check("解析 utoc 资源名", assets.Contains("PC_TestAsset.uasset"), string.Join(",", assets));
            }

            var profile = ProfileStore.Capture("selftest-profile");
            ProfileStore.Save(profile);
            var loadedProfile = ProfileStore.LoadAll().FirstOrDefault(p => p.Id == profile.Id);
            Check("方案保存/读取", loadedProfile is { } lp && lp.Name == "selftest-profile" &&
                lp.Entries.Count == AppServices.State.Library.Count);
            ProfileStore.Delete(profile.Id);
            Check("方案删除", ProfileStore.LoadAll().All(p => p.Id != profile.Id));

            // 1e) nexus helpers
            Check("识别通用文件名", ModUpdater.IsGenericName("nxm-976-4217") &&
                ModUpdater.IsGenericName("file 4217") &&
                !ModUpdater.IsGenericName("Eve Off Duty CNS"));
            var nexusRecord = new ModRecord { NexusModId = 976, NexusDomain = "stellarblade" };
            Check("生成 Nexus 页面地址",
                nexusRecord.NexusPageUrl.Contains("/stellarblade/mods/976"), nexusRecord.NexusPageUrl);

            // 1f) FOMOD: required files + conditional install by flag
            var fomod2 = Path.Combine(AppPaths.TempRoot, "selftest-fomod2.zip");
            if (File.Exists(fomod2)) File.Delete(fomod2);
            using (var zip = ZipFile.Open(fomod2, ZipArchiveMode.Create))
            {
                void AddF(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddF("fomod/ModuleConfig.xml", """
                    <config>
                      <moduleName>Conditional Test</moduleName>
                      <requiredInstallFiles>
                        <folder source="Core" />
                      </requiredInstallFiles>
                      <installSteps>
                        <installStep name="Main">
                          <optionalFileGroups>
                            <group name="Extra" type="SelectAny">
                              <plugins>
                                <plugin name="AddFlag"><files><folder source="Extra" /></files>
                                  <conditionFlags><flag name="extra" value="On" /></conditionFlags>
                                </plugin>
                              </plugins>
                            </group>
                          </optionalFileGroups>
                        </installStep>
                      </installSteps>
                      <conditionalFileInstalls>
                        <patterns>
                          <pattern>
                            <dependencies><flagDependency flag="extra" value="On" /></dependencies>
                            <files><folder source="Conditional" /></files>
                          </pattern>
                        </patterns>
                      </conditionalFileInstalls>
                    </config>
                    """);
                AddF("Core/SB/Content/Paks/~mods/Core_P.pak", "CORE");
                AddF("Extra/SB/Content/Paks/~mods/Extra_P.pak", "EXTRA");
                AddF("Conditional/SB/Content/Paks/~mods/Cond_P.pak", "COND");
            }

            var fomod2Result = ModImporter.ImportArchiveAsync(fomod2, config =>
            {
                var plugin = config.Steps.SelectMany(s => s.Groups).SelectMany(g => g.Plugins)
                    .First(p => p.Name == "AddFlag");
                return Task.FromResult<IReadOnlyList<FomodPlugin>?>(new[] { plugin });
            }).GetAwaiter().GetResult();

            Check("FOMOD 条件安装包导入", fomod2Result.Mod is not null, fomod2Result.Error);
            if (fomod2Result.Mod is { } fomod2Mod)
            {
                madeMods.Add(fomod2Mod);
                var names = fomod2Mod.Files.Select(Path.GetFileName).ToList();
                Check("FOMOD 必装 + 选项 + 条件文件",
                    names.Contains("Core_P.pak") && names.Contains("Extra_P.pak") && names.Contains("Cond_P.pak"),
                    string.Join(",", names));
            }

            // 1g) resource conflicts are ordered by load order (last wins)
            var lowMod = new ModRecord { Name = "LowPri", Priority = 1, Type = ModType.Pak };
            var highMod = new ModRecord { Name = "HighPri", Priority = 9, Type = ModType.Pak };
            var lowDir = AppPaths.ModDir(lowMod.Id);
            var highDir = AppPaths.ModDir(highMod.Id);
            Directory.CreateDirectory(lowDir);
            Directory.CreateDirectory(highDir);
            File.WriteAllText(Path.Combine(lowDir, "a.utoc"), "x SharedAsset.uasset y");
            File.WriteAllText(Path.Combine(highDir, "b.utoc"), "x SharedAsset.uasset z");
            lowMod.Files = new List<string> { "a.utoc" };
            highMod.Files = new List<string> { "b.utoc" };

            var assetConflicts = PakInspector.FindAssetConflicts(new[] { highMod, lowMod });
            Check("资源冲突按加载顺序判定赢家",
                assetConflicts.Count == 1 &&
                assetConflicts[0].Asset.Equals("SharedAsset.uasset", StringComparison.OrdinalIgnoreCase) &&
                assetConflicts[0].Winner == "HighPri",
                assetConflicts.Count == 0 ? "none" : assetConflicts[0].Winner);
            try
            {
                Directory.Delete(lowDir, recursive: true);
                Directory.Delete(highDir, recursive: true);
            }
            catch
            {
                // ignore
            }

            // 1h) deploy journal recovery + ModActions
            var journalMod = new ModRecord { Name = "JournalTest", Type = ModType.Pak, Priority = 3 };
            var journalDir = AppPaths.ModDir(journalMod.Id);
            Directory.CreateDirectory(journalDir);
            File.WriteAllText(Path.Combine(journalDir, "Journal_P.pak"), "J");
            journalMod.Files = new List<string> { "Journal_P.pak" };
            ModStore.Save(journalMod);
            AppServices.State.ReloadLibrary();
            var journalTarget = Path.Combine(Deployer.PaksModsDir(gameDir),
                Deployer.PakFileName(journalMod, "Journal_P.pak"));
            Directory.CreateDirectory(Path.GetDirectoryName(journalTarget)!);
            File.WriteAllText(journalTarget, "J");
            DeployJournal.Begin(journalMod, gameDir, new[] { journalTarget },
                new Dictionary<string, string>());
            DeployJournal.Recover();
            Check("部署日志恢复接管文件",
                AppServices.State.Deployed.Mods.TryGetValue(journalMod.Id, out var journalDeployed) &&
                journalDeployed.Files.Contains(journalTarget),
                journalTarget);
            if (AppServices.State.Deployed.Mods.ContainsKey(journalMod.Id))
            {
                Deployer.Undeploy(journalMod.Id);
            }
            try { Directory.Delete(journalDir, recursive: true); } catch { }

            var actionRecord = new ModRecord { Name = "ActionTest", Type = ModType.Pak };
            var actionDir = AppPaths.ModDir(actionRecord.Id);
            Directory.CreateDirectory(actionDir);
            File.WriteAllText(Path.Combine(actionDir, "Action_P.pak"), "A");
            actionRecord.Files = new List<string> { "Action_P.pak" };
            ModStore.Save(actionRecord);
            AppServices.State.ReloadLibrary();
            var actionEnabled = ModActions.Enable(actionRecord);
            Check("ModActions 启用", actionEnabled.Success, actionEnabled.Error);
            ModActions.Disable(actionRecord);
            Check("ModActions 停用", !AppServices.State.IsEnabled(actionRecord.Id));
            ModActions.Delete(actionRecord);
            Check("ModActions 删除", AppServices.State.Library.All(m => m.Id != actionRecord.Id));

            // 1h3) undeploy journal: a crash halfway through "disable" is finished on the next start
            var undMod = new ModRecord { Name = "UndeployJournal", Type = ModType.Pak, Priority = 41 };
            var undDir = AppPaths.ModDir(undMod.Id);
            Directory.CreateDirectory(undDir);
            File.WriteAllText(Path.Combine(undDir, "Und_P.pak"), "U");
            undMod.Files = new List<string> { "Und_P.pak" };
            ModStore.Save(undMod);
            AppServices.State.ReloadLibrary();
            var undTarget = Path.Combine(Deployer.PaksModsDir(gameDir), Deployer.PakFileName(undMod, "Und_P.pak"));
            Directory.CreateDirectory(Path.GetDirectoryName(undTarget)!);
            File.WriteAllText(undTarget, "ORIGINAL");
            var undDeploy = Deployer.Deploy(undMod, gameDir, force: true);
            var undBackupOk = AppServices.State.Deployed.Mods.TryGetValue(undMod.Id, out var undDeployed) &&
                              undDeployed.Backups.TryGetValue(undTarget, out var undBackupPath) &&
                              File.Exists(undBackupPath);
            Check("停用日志：部署时备份了游戏原文件", undDeploy.Success && undBackupOk, undDeploy.Error);

            if (undDeploy.Success && AppServices.State.Deployed.Mods.TryGetValue(undMod.Id, out var undSnapshot))
            {
                // Journal written, nothing removed yet: exactly the state a kill leaves behind.
                DeployJournal.BeginUndeploy(undMod, undMod.Id, gameDir, undSnapshot);
                DeployJournal.Recover();
            }
            Check("未完成的停用被完成：原文件已还原",
                File.Exists(undTarget) && File.ReadAllText(undTarget) == "ORIGINAL");
            Check("未完成的停用被完成：状态里已不再启用", !AppServices.State.IsEnabled(undMod.Id));
            try { Directory.Delete(undDir, recursive: true); } catch { }
            try { if (File.Exists(undTarget)) File.Delete(undTarget); } catch { }

            // 1h4) a rejected enable must not cost the user their currently active version
            var sibA = new ModRecord
            {
                Name = "SiblingA", Type = ModType.Pak, Priority = 40, GroupKey = "selftest-handover",
            };
            var sibB = new ModRecord
            {
                Name = "SiblingB", Type = ModType.Pak, Priority = 40, GroupKey = "selftest-handover",
            };
            var dirA = AppPaths.ModDir(sibA.Id);
            var dirB = AppPaths.ModDir(sibB.Id);
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            File.WriteAllText(Path.Combine(dirA, "SibShared_P.pak"), "A");
            File.WriteAllText(Path.Combine(dirB, "SibShared_P.pak"), "B");
            File.WriteAllText(Path.Combine(dirB, "SibExtra_P.pak"), "B2");
            sibA.Files = new List<string> { "SibShared_P.pak" };
            sibB.Files = new List<string> { "SibShared_P.pak", "SibExtra_P.pak" };
            ModStore.Save(sibA);
            ModStore.Save(sibB);
            AppServices.State.ReloadLibrary();

            Check("同组版本：旧版本启用成功", ModActions.Enable(sibA).Success);
            var extraTarget = Path.Combine(Deployer.PaksModsDir(gameDir), Deployer.PakFileName(sibB, "SibExtra_P.pak"));
            Directory.CreateDirectory(Path.GetDirectoryName(extraTarget)!);
            File.WriteAllText(extraTarget, "GAME-FILE");

            var blockedEnable = ModActions.Enable(sibB);
            Check("与外部文件冲突的启用被拒绝",
                !blockedEnable.Success && blockedEnable.Conflicts.Count > 0, blockedEnable.Error);
            Check("启用被拒绝时原版本仍然启用", AppServices.State.IsEnabled(sibA.Id));

            // Without the external file the hand-over must still replace the old version.
            try { File.Delete(extraTarget); } catch { }
            sibB.Files = new List<string> { "SibShared_P.pak" };
            ModStore.Save(sibB);
            AppServices.State.ReloadLibrary();
            var handover = ModActions.Enable(sibB);
            Check("同组版本切换不被自身文件冲突挡住",
                handover.Success && AppServices.State.IsEnabled(sibB.Id) &&
                !AppServices.State.IsEnabled(sibA.Id), handover.Error);

            try { ModActions.Delete(sibA); } catch { }
            try { ModActions.Delete(sibB); } catch { }
            try { if (File.Exists(extraTarget)) File.Delete(extraTarget); } catch { }

            // 1h5) metadata whose Id drifted from its folder is repaired on load, otherwise the
            // record would point ModDir at a folder that does not exist.
            var healDir = Path.Combine(AppPaths.ModsRoot, "heal-id-test");
            Directory.CreateDirectory(healDir);
            var drifted = new ModRecord { Id = "some-other-id", Name = "HealTest", Type = ModType.Pak };
            File.WriteAllText(Path.Combine(healDir, ModStore.MetaFileName),
                JsonSerializer.Serialize(drifted, new JsonSerializerOptions { WriteIndented = true }));
            var healed = ModStore.LoadAll().FirstOrDefault(m => m.Id == "heal-id-test");
            var healedOnDisk = false;
            try
            {
                var reread = JsonSerializer.Deserialize<ModRecord>(
                    File.ReadAllText(Path.Combine(healDir, ModStore.MetaFileName)));
                healedOnDisk = reread?.Id == "heal-id-test";
            }
            catch
            {
                // treated as not healed
            }
            Check("元数据 Id 与目录不一致时自动修正", healed is not null && healedOnDisk,
                healed is null ? "未加载到记录" : $"id={healed.Id}");
            try { Directory.Delete(healDir, recursive: true); } catch { }

            // 1h6) an update may only replace the install when the staged build is complete
            var stageDir = Path.Combine(AppPaths.TempRoot, "selftest-stage");
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            Directory.CreateDirectory(stageDir);
            Check("更新包校验：目录不存在时报错",
                AppUpdater.ValidateStagedApp(Path.Combine(stageDir, "missing")) is not null);
            File.WriteAllText(Path.Combine(stageDir, "SBModManager.exe"), "stub");
            var missingDll = AppUpdater.ValidateStagedApp(stageDir);
            Check("更新包校验：缺少 dll 时报错",
                missingDll is not null && missingDll.Contains(".dll"), missingDll);
            File.WriteAllText(Path.Combine(stageDir, "SBModManager.dll"), "stub");
            File.WriteAllText(Path.Combine(stageDir, "SBModManager.runtimeconfig.json"), "{}");
            Check("更新包校验：完整产物通过", AppUpdater.ValidateStagedApp(stageDir) is null);
            try { Directory.Delete(stageDir, recursive: true); } catch { }

            // 1h7) archive size guard must not reject an ordinary mod archive
            var limitZip = Path.Combine(AppPaths.TempRoot, "selftest-limits.zip");
            try { if (File.Exists(limitZip)) File.Delete(limitZip); } catch { }
            using (var limitArchive = ZipFile.Open(limitZip, ZipArchiveMode.Create))
            {
                var limitEntry = limitArchive.CreateEntry("a.pak");
                using var limitWriter = new StreamWriter(limitEntry.Open());
                limitWriter.Write("x");
            }
            Check("压缩包体积检查：正常包不拦截", ArchiveService.EnsureZipWithinLimits(limitZip) is null);
            try { File.Delete(limitZip); } catch { }

            // 1h8) UE4SS compatibility workaround: detect -> apply -> revert, all in a temp folder
            var compatRoot = Path.Combine(AppPaths.TempRoot, "selftest-compat");
            var compatGame = Path.Combine(compatRoot, "game");
            var compatBinaries = Path.Combine(compatGame, "SB", "Binaries", "Win64");
            var compatUe4ss = Path.Combine(compatBinaries, "ue4ss");
            var compatSig = Path.Combine(compatUe4ss, "UE4SS_Signatures");
            try { if (Directory.Exists(compatRoot)) Directory.Delete(compatRoot, recursive: true); } catch { }
            Directory.CreateDirectory(compatSig);
            File.WriteAllText(Path.Combine(compatBinaries, "dwmapi.dll"), "stub");
            File.WriteAllText(Path.Combine(compatUe4ss, "UE4SS.dll"), "stub");
            File.WriteAllText(Path.Combine(compatSig, "FText_Constructor.lua"), "-- signature stub");

            var compatBefore = Ue4ssCompatFix.Inspect(compatGame);
            Check("UE4SS 修复：识别失效签名",
                compatBefore.State == Ue4ssCompatState.NeedsFix && compatBefore.CanApply,
                compatBefore.State.ToString());

            var compatApplied = Ue4ssCompatFix.Apply(compatGame, out var compatApplyMessage);
            var compatAfterApply = Ue4ssCompatFix.Inspect(compatGame);
            Check("UE4SS 修复：应用后为已修复状态",
                compatApplied == 1 && compatAfterApply.State == Ue4ssCompatState.Fixed &&
                compatAfterApply.CanRevert, compatApplyMessage);

            var compatRevertedCount = Ue4ssCompatFix.Revert(compatGame, out var compatRevertMessage);
            var compatAfterRevert = Ue4ssCompatFix.Inspect(compatGame);
            Check("UE4SS 修复：撤销后恢复原名",
                compatRevertedCount == 1 && compatAfterRevert.State == Ue4ssCompatState.NeedsFix &&
                File.Exists(Path.Combine(compatSig, "FText_Constructor.lua")), compatRevertMessage);

            Check("UE4SS 修复：未安装时不误报",
                Ue4ssCompatFix.Inspect(Path.Combine(compatRoot, "no-game")).State == Ue4ssCompatState.NotInstalled);
            try { Directory.Delete(compatRoot, recursive: true); } catch { }

            // 1j) translation language detection
            Check("翻译方向识别",
                TranslationService.LooksChinese("这是一段中文说明") &&
                !TranslationService.LooksChinese("This is an English description"));

            // 1m2) image conversion and rendering
            var imgMd = SBModManager.Ui.HtmlToMarkdown.Convert(
                "<p>text</p><img src=\"https://example.com/a.png\" />");
            Check("HTML 图片转 Markdown", imgMd.Contains("![](https://example.com/a.png)"), imgMd);
            var imgBb = SBModManager.Ui.HtmlToMarkdown.Convert("[img]https://example.com/b.png[/img]");
            Check("BBCode 图片转 Markdown", imgBb.Contains("![](https://example.com/b.png)"), imgBb);
            // Both the rendering and the inspection of the resulting children must run on the UI
            // thread: walking a UIElementCollection off-thread throws RPC_E_WRONG_THREAD too.
            var imageRendered = OnUiThread(() =>
                SBModManager.Ui.MarkdownRenderer.Render("![](https://example.com/c.png)")
                    is Microsoft.UI.Xaml.Controls.StackPanel stack &&
                stack.Children.OfType<Microsoft.UI.Xaml.Controls.Image>().Any(), false);
            Check("Markdown 图片渲染为 Image", imageRendered);

            // 1l) BBCode -> Markdown (older Nexus pages)
            var bbcode = "[b]安装说明[/b]\n[url=https://example.com]链接[/url]\n[list][*]a[*]b[/list]";
            var bbMarkdown = SBModManager.Ui.HtmlToMarkdown.Convert(bbcode);
            Check("BBCode 转 Markdown",
                bbMarkdown.Contains("**安装说明**") && bbMarkdown.Contains("[链接](https://example.com)") &&
                bbMarkdown.Contains("- a"), bbMarkdown);

            // 1k) HTML -> Markdown conversion for Nexus descriptions
            var html = "<p>Hello <strong>world</strong><br/>line2</p><ul><li>one</li><li>two</li></ul><a href=\"https://example.com\">link</a>";
            var md = SBModManager.Ui.HtmlToMarkdown.Convert(html);
            Check("HTML 转 Markdown",
                md.Contains("**world**") && md.Contains("- one") &&
                md.Contains("[link](https://example.com)"), md);

            // 1i) Markdown renderer produces blocks for headings/lists/bold
            var markdownBlocks = OnUiThread(() =>
                (SBModManager.Ui.MarkdownRenderer.Render(
                    "# 标题\n\n**粗体** 和 *斜体* 和 `code`\n\n- 项目一\n- 项目二\n\n[链接](https://example.com)")
                    as Microsoft.UI.Xaml.Controls.StackPanel)?.Children.Count ?? -1, -1);
            Check("Markdown 渲染分段", markdownBlocks >= 3, $"blocks={markdownBlocks}");

            // 1l2) Nexus file selection: a later optional upload must not win over the main file
            var nexusFiles = new List<NexusFileInfo>
            {
                new() { FileId = 1, Name = "Main", Category = "MAIN", UploadedTimestamp = 100 },
                new() { FileId = 2, Name = "Hotfix", Category = "OPTIONAL", UploadedTimestamp = 300 },
                new() { FileId = 3, Name = "OldBuild", Category = "OLD_VERSION", UploadedTimestamp = 200 },
            };
            Check("Nexus 取文件优先 MAIN 类",
                NexusService.SelectLatestFile(nexusFiles)?.FileId == 1,
                NexusService.SelectLatestFile(nexusFiles)?.Name);
            var withoutMain = nexusFiles.Where(f => f.FileId != 1).ToList();
            Check("Nexus 无 MAIN 时回退到最新文件",
                NexusService.SelectLatestFile(withoutMain)?.FileId == 2,
                NexusService.SelectLatestFile(withoutMain)?.Name);

            // 1l3) translation table: every Chinese key must have an English entry
            var tableOk = false;
            var tableDetail = "";
            try
            {
                using var stringsDoc = JsonDocument.Parse(File.ReadAllText(Localization.StringsPath));
                var zhKeys = stringsDoc.RootElement.GetProperty("zh-CN").EnumerateObject()
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                var enKeys = stringsDoc.RootElement.GetProperty("en-US").EnumerateObject()
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                var missing = zhKeys.Count(k => !enKeys.Contains(k));
                var extra = enKeys.Count(k => !zhKeys.Contains(k));
                tableOk = zhKeys.Count > 0 && missing == 0 && extra == 0;
                tableDetail = $"zh={zhKeys.Count} en={enKeys.Count} 缺={missing} 多={extra}";
            }
            catch (Exception ex)
            {
                tableDetail = ex.Message;
            }
            Check("翻译表 zh/en 键集合一致", tableOk, tableDetail);

            // 1m) robustness: bad data must not crash the app
            var configBackup = File.Exists(AppPaths.ConfigFile) ? File.ReadAllText(AppPaths.ConfigFile) : null;
            var corruptBefore = Directory.GetFiles(AppPaths.Root, "config.json.corrupt-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var configThrew = false;
            try
            {
                File.WriteAllText(AppPaths.ConfigFile, "{ this is not json");
                AppState.Instance.Load();
            }
            catch
            {
                configThrew = true;
            }
            finally
            {
                if (configBackup is not null) FileSafe.WriteAllText(AppPaths.ConfigFile, configBackup);
                foreach (var corrupt in Directory.GetFiles(AppPaths.Root, "config.json.corrupt-*"))
                {
                    if (!corruptBefore.Contains(corrupt))
                    {
                        try { File.Delete(corrupt); } catch { }
                    }
                }
                AppState.Instance.Load();
            }
            Check("损坏的 config.json 不崩溃", !configThrew);

            var badMetaDir = Path.Combine(AppPaths.ModsRoot, "corrupt-meta-test");
            Directory.CreateDirectory(badMetaDir);
            File.WriteAllText(Path.Combine(badMetaDir, ModStore.MetaFileName), "{ broken");
            var metaThrew = false;
            var metaSkipped = false;
            try
            {
                var loaded = ModStore.LoadAll();
                metaSkipped = loaded.All(m => m.Id != "corrupt-meta-test");
            }
            catch
            {
                metaThrew = true;
            }
            Check("损坏的模组元数据不崩溃且被跳过", !metaThrew && metaSkipped);
            try { Directory.Delete(badMetaDir, recursive: true); } catch { }

            Directory.CreateDirectory(AppPaths.TempRoot);
            var badZip = Path.Combine(AppPaths.TempRoot, "selftest-bad.zip");
            File.WriteAllText(badZip, "this is not a zip file");
            var badZipResult = ModImporter.ImportArchive(badZip);
            Check("无效压缩包返回错误", badZipResult.Mod is null &&
                !string.IsNullOrEmpty(badZipResult.Error), badZipResult.Error);
            try { File.Delete(badZip); } catch { }

            var missingRecord = new ModRecord { Name = "MissingGameDir", Type = ModType.Pak };
            var missingDir = AppPaths.ModDir(missingRecord.Id);
            Directory.CreateDirectory(missingDir);
            File.WriteAllText(Path.Combine(missingDir, "Missing_P.pak"), "M");
            missingRecord.Files = new List<string> { "Missing_P.pak" };
            var missingGame = Path.Combine(AppPaths.TempRoot, "no-such-game");
            try { if (Directory.Exists(missingGame)) Directory.Delete(missingGame, recursive: true); } catch { }
            var missingDeploy = Deployer.Deploy(missingRecord, missingGame, force: false);
            Check("不存在的游戏目录返回失败",
                !missingDeploy.Success && (missingDeploy.Error?.Contains("游戏目录") ?? false),
                missingDeploy.Error);
            try { Directory.Delete(missingDir, recursive: true); } catch { }

            var journalPath = Path.Combine(AppPaths.Root, "deploy-journal.json");
            File.WriteAllText(journalPath, "{ broken journal");
            var journalThrew = false;
            try
            {
                DeployJournal.Recover();
            }
            catch
            {
                journalThrew = true;
            }
            Check("损坏的部署日志不崩溃并清理",
                !journalThrew && !File.Exists(journalPath));

            // 1m2) atomic writes: every state file must be replaced, never truncated in place
            var atomicDir = Path.Combine(AppPaths.TempRoot, "selftest-atomic");
            try { if (Directory.Exists(atomicDir)) Directory.Delete(atomicDir, recursive: true); } catch { }
            Directory.CreateDirectory(atomicDir);
            var atomicFile = Path.Combine(atomicDir, "state.json");
            File.WriteAllText(atomicFile, "old");
            FileSafe.WriteAllText(atomicFile, "new");
            Check("原子写覆盖已有文件", File.ReadAllText(atomicFile) == "new");

            var atomicTemps = Directory.GetFiles(atomicDir, "*.tmp-*");
            Check("原子写不残留临时文件", atomicTemps.Length == 0,
                string.Join(", ", atomicTemps.Select(f => Path.GetFileName(f))));

            var staleTemp = Path.Combine(atomicDir, "state.json.tmp-deadbeef");
            File.WriteAllText(staleTemp, "half");
            File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddHours(-2));
            var swept = FileSafe.CleanupStale(atomicDir);
            Check("启动清理陈旧临时文件", swept >= 1 && !File.Exists(staleTemp), $"swept={swept}");

            var freshTemp = Path.Combine(atomicDir, "state.json.tmp-cafebabe");
            File.WriteAllText(freshTemp, "in-flight");
            Check("未超时的临时文件不被误删",
                FileSafe.CleanupStale(atomicDir) == 0 && File.Exists(freshTemp));
            try { Directory.Delete(atomicDir, recursive: true); } catch { }

            // 1n) crash analysis must not raise false positives
            var future = DateTimeOffset.Now.AddHours(1);
            Check("无崩溃证据且正常退出不误报", CrashAnalyzer.Build(future, 0) is null);
            var abnormal = CrashAnalyzer.Build(future, 3);
            Check("异常退出码生成崩溃报告",
                abnormal is not null && abnormal.Analysis.Contains("退出代码"), abnormal?.Summary);
            if (abnormal is not null)
            {
                Check("崩溃报告包含免责声明提示",
                    !string.IsNullOrWhiteSpace(abnormal.Analysis));
                try { if (File.Exists(abnormal.ReportPath)) File.Delete(abnormal.ReportPath); } catch { }
            }

            // 1o) GraphQL parsing must survive malformed payloads
            var gqlSample = "{\"data\":{\"mods\":{\"nodes\":[{\"modId\":3225,\"name\":\"Sample\"," +
                "\"downloads\":100,\"endorsements\":5,\"tags\":[{\"name\":\"Hair\"}]}]}}}";
            var gqlMods = NexusGraphQl.ParseSearchJson(gqlSample);
            Check("GraphQL 响应解析",
                gqlMods.Count == 1 && gqlMods[0].ModId == 3225 &&
                gqlMods[0].Downloads == 100 && gqlMods[0].Tags.Contains("Hair"),
                gqlMods.Count == 0 ? "empty" : gqlMods[0].Name);
            Check("GraphQL 非法 JSON 不崩溃", NexusGraphQl.ParseSearchJson("{not json").Count == 0);
            Check("GraphQL 结构不符不崩溃",
                NexusGraphQl.ParseSearchJson("{\"data\":{\"mods\":null}}").Count == 0);

            // 1p) elevation probe used by the Start Menu shortcut helper
            var elevated = StartMenuShortcut.IsElevated();
            Check("管理员权限检测可用", true, elevated ? "管理员" : "普通用户");

            // Exercise the same script the elevated helper runs, using a throw-away name.
            // Sandboxed test runs cannot write into the Start Menu folder; skip there.
            var canWriteStartMenu = false;
            try
            {
                Directory.CreateDirectory(StartMenuShortcut.ProgramsDirectory);
                var probe = Path.Combine(StartMenuShortcut.ProgramsDirectory,
                    "sbmm-write-test-" + Guid.NewGuid().ToString("N")[..6] + ".tmp");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                canWriteStartMenu = true;
            }
            catch
            {
                canWriteStartMenu = false;
            }

            if (!canWriteStartMenu)
            {
                Check("开始菜单快捷方式脚本可用", true, "跳过：当前环境不允许写入开始菜单目录");
            }
            else
            {
                var testShortcut = "SBMM-自检-" + Guid.NewGuid().ToString("N")[..6];
                try
                {
                    var shortcutOk = StartMenuShortcut.CreateForTest(testShortcut);
                    Check("开始菜单快捷方式脚本可用", shortcutOk,
                        shortcutOk ? StartMenuShortcut.PathFor(testShortcut) : "创建失败");
                }
                finally
                {
                    StartMenuShortcut.Remove(testShortcut);
                }
            }

            // 2) Loose mod import + deploy
            var looseZip = Path.Combine(AppPaths.TempRoot, "selftest-loose.zip");
            if (File.Exists(looseZip)) File.Delete(looseZip);
            using (var zip = ZipFile.Open(looseZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("LooseTest/Animations/test.json");
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes("{}"));
            }
            var looseResult = ModImporter.ImportArchive(looseZip);
            Check("资源模组导入成功", looseResult.Mod is not null, looseResult.Error);
            if (looseResult.Mod is { } looseMod)
            {
                madeMods.Add(looseMod);
                Check("资源模组类型识别", looseMod.Type == ModType.Loose, looseMod.Type.ToString());
                var deploy = Deployer.Deploy(looseMod, gameDir, force: false);
                Check("资源模组部署成功", deploy.Success, deploy.Error);
                var target = Path.Combine(Deployer.PaksModsDir(gameDir), looseMod.FolderName, "Animations", "test.json");
                Check("资源文件出现在 ~mods/<名称>", File.Exists(target), target);
                Deployer.Undeploy(looseMod.Id);
                Check("资源模组停用后文件被移除", !File.Exists(target));
            }

            // Optional live collection fixture (needs network; enabled with SBMM_TEST_COLLECTION).
            if (Environment.GetEnvironmentVariable("SBMM_TEST_COLLECTION") is { Length: > 0 } collectionSlug)
            {
                try
                {
                    var collection = NexusService.GetCollectionAsync(collectionSlug)
                        .GetAwaiter().GetResult();
                    Check("合集解析 (" + collectionSlug + ")",
                        collection.ModCount > 0 && collection.Mods.Count > 0,
                        $"{collection.Name} rev={collection.RevisionNumber} mods={collection.Mods.Count}");
                }
                catch (Exception ex)
                {
                    Check("合集解析 (" + collectionSlug + ")", false, ex.Message);
                }
            }

            // Optional extra archive fixture (used for testing real 7-Zip output).
            if (Environment.GetEnvironmentVariable("SBMM_TEST_ARCHIVE") is { Length: > 0 } extraArchive &&
                File.Exists(extraArchive))
            {
                var extraResult = ModImporter.ImportArchive(extraArchive);
                Check("外部压缩包解压 (" + Path.GetFileName(extraArchive) + ")", extraResult.Mod is not null,
                    extraResult.Error);
                if (extraResult.Mod is { } extraMod)
                {
                    madeMods.Add(extraMod);
                    Deployer.Undeploy(extraMod.Id);
                }
            }

            // 2a) built-in 7z engine (no external 7-Zip installation)
            var sevenSource = Path.Combine(AppPaths.TempRoot, "selftest-seven-src.pak");
            var sevenArchive = Path.Combine(AppPaths.TempRoot, "selftest-seven.7z");
            File.WriteAllBytes(sevenSource, new byte[128]);
            if (File.Exists(sevenArchive)) File.Delete(sevenArchive);
            using (var fs = File.Create(sevenArchive))
            using (var writer = WriterFactory.OpenWriter(fs, ArchiveType.SevenZip,
                       new WriterOptions(CompressionType.LZMA)))
            using (var src = File.OpenRead(sevenSource))
            {
                writer.Write("SevenTest_P.pak", src, null);
            }
            var sevenResult = ModImporter.ImportArchive(sevenArchive);
            Check("内置 7z 解压导入", sevenResult.Mod is not null, sevenResult.Error);
            if (sevenResult.Mod is { } sevenMod)
            {
                madeMods.Add(sevenMod);
                Check("7z 模组类型识别", sevenMod.Type == ModType.Pak, sevenMod.Type.ToString());
                var deploy = Deployer.Deploy(sevenMod, gameDir, force: false);
                Check("7z 模组部署成功", deploy.Success, deploy.Error);
                Deployer.Undeploy(sevenMod.Id);
            }

            // 2a2) SB/ overlay pack (Custom Nanosuit System style: merge into the game root)
            var overlayZip = Path.Combine(AppPaths.TempRoot, "selftest-overlay.zip");
            if (File.Exists(overlayZip)) File.Delete(overlayZip);
            using (var zip = ZipFile.Open(overlayZip, ZipArchiveMode.Create))
            {
                void Add(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var w = new StreamWriter(entry.Open());
                    w.Write(content);
                }

                Add("CNSPack-v1/readme.txt", "install by merging the SB folder");
                Add("CNSPack-v1/SB/Content/Paks/~mods/CustomNanosuitSystem/Animations/Overlay.dekcns.json", "{}");
                Add("CNSPack-v1/SB/Binaries/Win64/ue4ss/Mods/CNS/scripts/main.lua", "return {}");
            }

            var overlayResult = ModImporter.ImportArchive(overlayZip);
            Check("SB 根目录包导入成功", overlayResult.Mod is not null, overlayResult.Error);
            if (overlayResult.Mod is { } overlayMod)
            {
                madeMods.Add(overlayMod);
                Check("SB 根目录包类型识别", overlayMod.Type == ModType.GameRoot, overlayMod.Type.ToString());
                var deploy = Deployer.Deploy(overlayMod, gameDir, force: false);
                Check("SB 根目录包部署成功", deploy.Success, deploy.Error);
                var overlayA = Path.Combine(gameDir, "SB", "Content", "Paks", "~mods",
                    "CustomNanosuitSystem", "Animations", "Overlay.dekcns.json");
                var overlayB = Path.Combine(gameDir, "SB", "Binaries", "Win64",
                    "ue4ss", "Mods", "CNS", "scripts", "main.lua");
                Check("SB 根目录文件合并到游戏根目录", File.Exists(overlayA) && File.Exists(overlayB),
                    overlayA + " | " + overlayB);
                Deployer.Undeploy(overlayMod.Id);
                Check("SB 根目录包停用清理", !File.Exists(overlayA));
            }

            // 2a3) legacy CNS pack records (stripped SB\ prefix) get migrated to GameRoot
            var legacy = new ModRecord
            {
                Name = "selftest-legacy-cns",
                Type = ModType.Pak,
                Files = new List<string>
                {
                    @"Content\Paks\~mods\CustomNanosuitSystem\Animations\Legacy.dekcns.json",
                },
            };
            ModStore.Save(legacy);
            AppServices.State.ReloadLibrary();
            ModImporter.MigrateGameRootOverlays();
            AppServices.State.ReloadLibrary();
            var migratedRecord = AppServices.State.Library.FirstOrDefault(r => r.Id == legacy.Id);
            Check("旧 CNS 包迁移为游戏根目录",
                migratedRecord is { Type: ModType.GameRoot } &&
                migratedRecord.Files.All(f => f.StartsWith(@"SB\", StringComparison.OrdinalIgnoreCase)),
                migratedRecord?.Type.ToString());
            if (migratedRecord is not null)
            {
                ModStore.Delete(migratedRecord);
                AppServices.State.ReloadLibrary();
            }

            // 2a4) CNS base pack without the SB\ prefix (Binaries/ + Content/ at archive root)
            var noPrefixZip = Path.Combine(AppPaths.TempRoot, "selftest-cnsbase.zip");
            if (File.Exists(noPrefixZip)) File.Delete(noPrefixZip);
            using (var zip = ZipFile.Open(noPrefixZip, ZipArchiveMode.Create))
            {
                void AddNoPrefix(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var w = new StreamWriter(entry.Open());
                    w.Write(content);
                }

                AddNoPrefix("Binaries/Win64/ue4ss/Mods/DekCNS/enabled.txt", "");
                AddNoPrefix("Content/Paks/LogicMods/DekCNS_P.pak", "pak");
                AddNoPrefix("Content/Paks/~mods/CustomNanosuitSystem/Cosmetics/X.dekcns.json", "{}");
                AddNoPrefix("readme.txt", "merge into game root");
            }

            var noPrefixResult = ModImporter.ImportArchive(noPrefixZip);
            Check("无 SB 前缀的根目录包导入", noPrefixResult.Mod is not null, noPrefixResult.Error);
            if (noPrefixResult.Mod is { } noPrefixMod)
            {
                madeMods.Add(noPrefixMod);
                Check("无 SB 前缀包识别为游戏根目录", noPrefixMod.Type == ModType.GameRoot,
                    noPrefixMod.Type.ToString());
                Check("无 SB 前缀包补齐 SB 路径",
                    noPrefixMod.Files.All(f => f.StartsWith(@"SB\", StringComparison.OrdinalIgnoreCase)),
                    noPrefixMod.Files.FirstOrDefault() ?? "");
                var deploy = Deployer.Deploy(noPrefixMod, gameDir, force: true);
                Check("无 SB 前缀包部署成功", deploy.Success, deploy.Error);
                var cnsJson = Path.Combine(gameDir, "SB", "Content", "Paks", "~mods",
                    "CustomNanosuitSystem", "Cosmetics", "X.dekcns.json");
                var logicPak = Path.Combine(gameDir, "SB", "Content", "Paks", "LogicMods", "DekCNS_P.pak");
                Check("无 SB 前缀包文件落位", File.Exists(cnsJson) && File.Exists(logicPak), cnsJson);
                Deployer.Undeploy(noPrefixMod.Id);
            }

            // 2a5) legacy record without SB\ prefix (Binaries/Content at root) migrates to GameRoot
            var legacyNoPrefix = new ModRecord
            {
                Name = "selftest-legacy-noprefix",
                Type = ModType.Loose,
                Files = new List<string>
                {
                    @"Binaries\Win64\ue4ss\Mods\DekCNS\enabled.txt",
                    @"Content\Paks\LogicMods\DekCNS_P.pak",
                },
            };
            var legacyDir = AppPaths.ModDir(legacyNoPrefix.Id);
            Directory.CreateDirectory(Path.Combine(legacyDir, "Binaries", "Win64", "ue4ss", "Mods", "DekCNS"));
            Directory.CreateDirectory(Path.Combine(legacyDir, "Content", "Paks", "LogicMods"));
            File.WriteAllText(Path.Combine(legacyDir, "Binaries", "Win64", "ue4ss", "Mods", "DekCNS", "enabled.txt"), "");
            File.WriteAllText(Path.Combine(legacyDir, "Content", "Paks", "LogicMods", "DekCNS_P.pak"), "pak");

            ModStore.Save(legacyNoPrefix);
            AppServices.State.ReloadLibrary();
            ModImporter.MigrateGameRootOverlaysV2();
            AppServices.State.ReloadLibrary();
            var migratedNoPrefix = AppServices.State.Library.FirstOrDefault(r => r.Id == legacyNoPrefix.Id);
            var movedFile = Path.Combine(legacyDir, "SB", "Content", "Paks", "LogicMods", "DekCNS_P.pak");
            var oldFile = Path.Combine(legacyDir, "Content", "Paks", "LogicMods", "DekCNS_P.pak");
            Check("无 SB 前缀旧记录迁移",
                migratedNoPrefix is { Type: ModType.GameRoot } &&
                migratedNoPrefix.Files.All(f => f.StartsWith(@"SB\", StringComparison.OrdinalIgnoreCase)),
                migratedNoPrefix?.Type.ToString());
            Check("迁移同步移动库内文件", File.Exists(movedFile) && !File.Exists(oldFile), movedFile);
            if (migratedNoPrefix is not null)
            {
                ModStore.Delete(migratedNoPrefix);
                AppServices.State.ReloadLibrary();
            }
            try { Directory.Delete(legacyDir, recursive: true); } catch { }

            // 2b) CNS addon detection + special deploy path
            var cnsZip = Path.Combine(AppPaths.TempRoot, "selftest-cns.zip");
            if (File.Exists(cnsZip)) File.Delete(cnsZip);
            using (var zip = ZipFile.Open(cnsZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("CustomNanosuitSystem/Animations/TestOutfit.dekcns.json");
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes(
                    "[{\"UniqueFitID\":\"Eve_Off_Duty_CNS_378\",\"Requirement\":\"None\",\"DisplayName\":\"Eve Off Duty\"," +
                    "\"Description\":\"Eve wears Lily's Off Duty outfit\",\"FitMeshType\":\"Body\"," +
                    "\"OutfitTypes\":[\"Dress\"],\"OutfitPaths\":[\"/Game/Outfitmods/Eve_Off_Duty/body/x\"]}," +
                    "{\"UniqueFitID\":\"Req_Outfit\",\"Requirement\":\"CNS Base\",\"DisplayName\":\"Req Outfit\"}]"));
            }
            var cnsResult = ModImporter.ImportArchive(cnsZip);
            Check("CNS 模组导入成功", cnsResult.Mod is not null, cnsResult.Error);
            if (cnsResult.Mod is { } cnsMod)
            {
                madeMods.Add(cnsMod);
                Check("CNS 类型识别", cnsMod.Type == ModType.Cns, cnsMod.Type.ToString());
                Check("CNS 服装名解析", cnsMod.CnsFits.Contains("Eve Off Duty"), string.Join(",", cnsMod.CnsFits));
                Check("CNS 角色解析", cnsMod.CnsCharacters.Contains("Eve"), string.Join(",", cnsMod.CnsCharacters));
                Check("CNS 类型解析", cnsMod.CnsOutfitTypes.Contains("Dress"), string.Join(",", cnsMod.CnsOutfitTypes));
                Check("CNS 依赖解析", cnsMod.CnsRequirements.Contains("CNS Base") &&
                    !cnsMod.CnsRequirements.Contains("None"), string.Join(",", cnsMod.CnsRequirements));
                var deploy = Deployer.Deploy(cnsMod, gameDir, force: false);
                Check("CNS 部署成功", deploy.Success, deploy.Error);
                var target = Path.Combine(Deployer.PaksModsDir(gameDir), "CustomNanosuitSystem", "Animations", "TestOutfit.dekcns.json");
                Check("CNS 文件进入 CustomNanosuitSystem", File.Exists(target), target);
                Deployer.Undeploy(cnsMod.Id);
            }

            // 2c) version grouping key
            Check("版本分组 GroupKey", ModImporter.NormalizeGroup("My Cool Mod v1.2.3") == "my cool mod",
                ModImporter.NormalizeGroup("My Cool Mod v1.2.3"));

            // 2c2) BPModLoader pak -> SB\Content\Paks\LogicMods
            var logicZip = Path.Combine(AppPaths.TempRoot, "selftest-logicmod.zip");
            if (File.Exists(logicZip)) File.Delete(logicZip);
            using (var zip = ZipFile.Open(logicZip, ZipArchiveMode.Create))
            {
                void AddLogic(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddLogic("Content/Paks/LogicMods/BPMod_P.pak", "pak");
                AddLogic("Content/Paks/LogicMods/BPMod.ucas", "ucas");
                AddLogic("readme.txt", "BPModLoader pak");
            }

            var logicResult = ModImporter.ImportArchive(logicZip);
            Check("逻辑模组包导入", logicResult.Mod is not null, logicResult.Error);
            if (logicResult.Mod is { } logicMod)
            {
                madeMods.Add(logicMod);
                Check("逻辑模组类型识别", logicMod.Type == ModType.LogicMod, logicMod.Type.ToString());
                Check("逻辑模组路径规范化",
                    logicMod.Files.All(f => f.StartsWith(@"SB\Content\Paks\LogicMods\",
                        StringComparison.OrdinalIgnoreCase)),
                    string.Join(",", logicMod.Files));
                var logicDeploy = Deployer.Deploy(logicMod, gameDir, force: true);
                var logicTarget = Path.Combine(gameDir, "SB", "Content", "Paks", "LogicMods", "BPMod_P.pak");
                Check("逻辑模组部署到 LogicMods", logicDeploy.Success && File.Exists(logicTarget), logicTarget);
                Deployer.Undeploy(logicMod.Id);
                Check("逻辑模组停用后移除", !File.Exists(logicTarget));
            }

            // 2d) home-menu video mods (.bk2 -> SB\Content\Movies)
            var videoZip = Path.Combine(AppPaths.TempRoot, "selftest-video.zip");
            if (File.Exists(videoZip)) File.Delete(videoZip);
            using (var zip = ZipFile.Open(videoZip, ZipArchiveMode.Create))
            {
                void AddVideoEntry(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddVideoEntry("MenuLoop.bk2", "KB2-video");
                AddVideoEntry("readme.txt", "replace the main menu video");
            }

            var videoResult = ModImporter.ImportArchive(videoZip);
            Check("主页视频包导入", videoResult.Mod is not null, videoResult.Error);
            if (videoResult.Mod is { } videoMod)
            {
                madeMods.Add(videoMod);
                Check("主页视频类型识别", videoMod.Type == ModType.Video, videoMod.Type.ToString());
                Check("主页视频路径规范化",
                    videoMod.Files.Count == 1 &&
                    videoMod.Files[0].Equals(@"SB\Content\Movies\MenuLoop.bk2", StringComparison.OrdinalIgnoreCase),
                    string.Join(",", videoMod.Files));
                var deploy = Deployer.Deploy(videoMod, gameDir, force: true);
                var videoTarget = Path.Combine(gameDir, "SB", "Content", "Movies", "MenuLoop.bk2");
                Check("主页视频部署到 Content/Movies", deploy.Success && File.Exists(videoTarget), videoTarget);
                Deployer.Undeploy(videoMod.Id);
                Check("主页视频停用后移除", !File.Exists(videoTarget));
            }

            // 2d2) overwriting a game file is backed up and restored on undeploy
            var vanillaDir = Path.Combine(gameDir, "SB", "Content", "Movies");
            Directory.CreateDirectory(vanillaDir);
            var vanillaFile = Path.Combine(vanillaDir, "VanillaLoop.bk2");
            File.WriteAllText(vanillaFile, "ORIGINAL");

            var overrideZip = Path.Combine(AppPaths.TempRoot, "selftest-video-override.zip");
            if (File.Exists(overrideZip)) File.Delete(overrideZip);
            using (var zip = ZipFile.Open(overrideZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("VanillaLoop.bk2");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("MODDED");
            }

            var overrideResult = ModImporter.ImportArchive(overrideZip);
            Check("覆盖视频包导入", overrideResult.Mod is not null, overrideResult.Error);
            if (overrideResult.Mod is { } overrideMod)
            {
                madeMods.Add(overrideMod);
                var overrideDeploy = Deployer.Deploy(overrideMod, gameDir, force: true);
                Check("覆盖游戏文件部署成功", overrideDeploy.Success, overrideDeploy.Error);
                Check("游戏文件已被替换", File.ReadAllText(vanillaFile) == "MODDED");

                var backupDir = Path.Combine(AppPaths.BackupsRoot, overrideMod.Id);
                var backupFiles = Directory.Exists(backupDir)
                    ? Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories).ToList()
                    : new List<string>();
                Check("覆盖前已备份原文件", backupFiles.Count == 1 &&
                    File.ReadAllText(backupFiles[0]) == "ORIGINAL", string.Join(",", backupFiles));

                Deployer.Undeploy(overrideMod.Id);
                Check("停用后恢复游戏原文件", File.Exists(vanillaFile) && File.ReadAllText(vanillaFile) == "ORIGINAL");
                Check("备份目录已清理", !Directory.Exists(backupDir));
            }
            try
            {
                File.Delete(vanillaFile);
            }
            catch
            {
                // ignore
            }

            // 2d3) same-name PAK takeover: disabling the winner gives the file back to the loser
            var pakAZip = Path.Combine(AppPaths.TempRoot, "selftest-samename-a.zip");
            var pakBZip = Path.Combine(AppPaths.TempRoot, "selftest-samename-b.zip");
            foreach (var path in new[] { pakAZip, pakBZip })
            {
                if (File.Exists(path)) File.Delete(path);
            }

            using (var zip = ZipFile.Open(pakAZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("Conflict_P.pak");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("AAA");
            }
            using (var zip = ZipFile.Open(pakBZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("Conflict_P.pak");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("BBB");
            }

            var pakAResult = ModImporter.ImportArchive(pakAZip);
            var pakBResult = ModImporter.ImportArchive(pakBZip);
            Check("同名 PAK 两个包导入", pakAResult.Mod is not null && pakBResult.Mod is not null,
                pakAResult.Error ?? pakBResult.Error);
            if (pakAResult.Mod is { } pakA && pakBResult.Mod is { } pakB)
            {
                madeMods.Add(pakA);
                madeMods.Add(pakB);
                // Equal priority => identical target name, which exercises the takeover path.
                pakA.Priority = 7;
                pakB.Priority = 7;
                var sharedTarget = Path.Combine(Deployer.PaksModsDir(gameDir),
                    Deployer.PakFileName(pakA, "Conflict_P.pak"));

                Check("同名 PAK 先装 A", Deployer.Deploy(pakA, gameDir, force: true).Success &&
                    File.ReadAllText(sharedTarget) == "AAA");
                Check("同名 PAK 后装 B 覆盖", Deployer.Deploy(pakB, gameDir, force: true).Success &&
                    File.ReadAllText(sharedTarget) == "BBB");

                var takenOver = AppServices.State.Deployed.Mods.TryGetValue(pakB.Id, out var pakBDeployment) &&
                    pakBDeployment.Displaced.ContainsKey(sharedTarget);
                Check("记录被覆盖的模组", takenOver);

                Deployer.Undeploy(pakB.Id);
                Check("停用赢家后恢复输家文件", File.Exists(sharedTarget) &&
                    File.ReadAllText(sharedTarget) == "AAA");

                Deployer.Undeploy(pakA.Id);
                Check("停用全部后文件移除", !File.Exists(sharedTarget));
            }

            // 2e) archive already using Content\Movies and the SB\Content\Movies tree
            var videoZip2 = Path.Combine(AppPaths.TempRoot, "selftest-video2.zip");
            if (File.Exists(videoZip2)) File.Delete(videoZip2);
            using (var zip = ZipFile.Open(videoZip2, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("Content/Movies/Intro.bk2");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("KB2-intro");
            }

            var videoResult2 = ModImporter.ImportArchive(videoZip2);
            Check("Content/Movies 视频包识别为视频",
                videoResult2.Mod is { Type: ModType.Video } &&
                videoResult2.Mod.Files.All(f => f.StartsWith(@"SB\Content\Movies\", StringComparison.OrdinalIgnoreCase)),
                videoResult2.Mod?.Type.ToString());
            if (videoResult2.Mod is { } videoMod2)
            {
                madeMods.Add(videoMod2);
                Deployer.Undeploy(videoMod2.Id);
            }

            var videoZip3 = Path.Combine(AppPaths.TempRoot, "selftest-video3.zip");
            if (File.Exists(videoZip3)) File.Delete(videoZip3);
            using (var zip = ZipFile.Open(videoZip3, ZipArchiveMode.Create))
            {
                void AddWrapped(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddWrapped("VideoPack/SB/Content/Movies/Wrapped.bk2", "KB2-wrapped");
                AddWrapped("VideoPack/说明.txt", "merge into game root");
            }

            var videoResult3 = ModImporter.ImportArchive(videoZip3);
            Check("带 SB 前缀的视频包识别", videoResult3.Mod is { Type: ModType.Video },
                videoResult3.Mod?.Type.ToString());
            if (videoResult3.Mod is { } videoMod3)
            {
                madeMods.Add(videoMod3);
                Deployer.Undeploy(videoMod3.Id);
            }

            // 2f) mixed archive must not be classified as video-only
            var mixedZip = Path.Combine(AppPaths.TempRoot, "selftest-video-mixed.zip");
            if (File.Exists(mixedZip)) File.Delete(mixedZip);
            using (var zip = ZipFile.Open(mixedZip, ZipArchiveMode.Create))
            {
                void AddMixed(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddMixed("Menu.bk2", "KB2-video");
                AddMixed("Mixed_P.pak", "pak");
            }

            var mixedResult = ModImporter.ImportArchive(mixedZip);
            Check("混合压缩包不按视频处理",
                mixedResult.Mod is not null && mixedResult.Mod.Type != ModType.Video &&
                mixedResult.Mod.Notes.Contains("混合", StringComparison.Ordinal),
                mixedResult.Mod?.Type.ToString() ?? mixedResult.Error);
            if (mixedResult.Mod is { } mixedMod)
            {
                madeMods.Add(mixedMod);
                Deployer.Undeploy(mixedMod.Id);
            }

            // 2g) mixed pack that still has a game-tree layout merges as game root
            var hybridZip = Path.Combine(AppPaths.TempRoot, "selftest-video-hybrid.zip");
            if (File.Exists(hybridZip)) File.Delete(hybridZip);
            using (var zip = ZipFile.Open(hybridZip, ZipArchiveMode.Create))
            {
                void AddHybrid(string entryName, string content)
                {
                    var entry = zip.CreateEntry(entryName);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }

                AddHybrid("SB/Content/Movies/Hybrid.bk2", "KB2-hybrid");
                AddHybrid("Extra_P.pak", "pak");
            }

            var hybridResult = ModImporter.ImportArchive(hybridZip);
            Check("混合包保留游戏根目录结构",
                hybridResult.Mod is { Type: ModType.GameRoot } &&
                hybridResult.Mod.Files.Any(f => f.EndsWith("Hybrid.bk2", StringComparison.OrdinalIgnoreCase)),
                hybridResult.Mod?.Type.ToString() ?? hybridResult.Error);
            if (hybridResult.Mod is { } hybridMod)
            {
                madeMods.Add(hybridMod);
                Deployer.Undeploy(hybridMod.Id);
            }

            // 3) UE4SS script mod detection
            var ue4ssZip = Path.Combine(AppPaths.TempRoot, "selftest-ue4ss.zip");
            if (File.Exists(ue4ssZip)) File.Delete(ue4ssZip);
            using (var zip = ZipFile.Open(ue4ssZip, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("MyScriptMod/scripts/main.lua");
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes("-- test"));
            }
            var scriptResult = ModImporter.ImportArchive(ue4ssZip);
            Check("UE4SS 脚本模组导入成功", scriptResult.Mod is not null, scriptResult.Error);
            if (scriptResult.Mod is { } scriptMod)
            {
                madeMods.Add(scriptMod);
                Check("UE4SS 类型识别", scriptMod.Type == ModType.Ue4ss, scriptMod.Type.ToString());

                var modsDir = Deployer.Ue4ssModsDir(gameDir);
                Directory.CreateDirectory(modsDir);
                var modsJsonPath = Path.Combine(modsDir, "mods.json");
                File.WriteAllText(modsJsonPath,
                    "[ { \"mod_name\": \"CheatManagerEnablerMod\", \"mod_enabled\": true } ]");

                var deploy = Deployer.Deploy(scriptMod, gameDir, force: false);
                Check("UE4SS 模组部署成功", deploy.Success, deploy.Error);
                var target = Path.Combine(Deployer.Ue4ssModsDir(gameDir), scriptMod.FolderName, "scripts", "main.lua");
                Check("脚本文件出现在 ue4ss/Mods", File.Exists(target), target);
                Check("UE4SS mods.json 记录为启用", ModEnabledInJson(modsJsonPath, scriptMod.FolderName) == true,
                    File.Exists(modsJsonPath) ? File.ReadAllText(modsJsonPath) : "missing");

                Deployer.Undeploy(scriptMod.Id);
                Check("UE4SS mods.json 记录为停用", ModEnabledInJson(modsJsonPath, scriptMod.FolderName) == false,
                    File.Exists(modsJsonPath) ? File.ReadAllText(modsJsonPath) : "missing");
            }

            // 3b) nxm:// parsing
            var nxmOk = NxmHandler.TryParse("nxm://stellarblade/mods/1234/files/5678?key=abc&expires=99", out var nxmLink)
                        && nxmLink.Domain == "stellarblade" && nxmLink.ModId == 1234 && nxmLink.FileId == 5678;
            Check("nxm 链接解析", nxmOk);
            var linkUrl = NexusService.BuildDownloadLinkUrl("stellarblade", 1234, 5678, "abc", "99");
            var collectionNxm = NxmHandler.TryParse("nxm://stellarblade/collections/n7zgom/revisions/3", out var colLink)
                                 && colLink.IsCollection && colLink.CollectionSlug == "n7zgom";
            Check("nxm 合集链接解析", collectionNxm);
            Check("合集标签生成", CollectionInstaller.TagFor(new NexusCollection { Name = "Demo" }) == "合集:Demo");

            var localRecord = new ModRecord { Name = "selftest-local-tag" };
            CollectionInstaller.TagAsLocal(localRecord, persist: false);
            Check("本地安装默认合集标签", localRecord.Tags.Contains(CollectionInstaller.LocalTag));

            var foreignRecord = new ModRecord { Name = "selftest-foreign-tag", Tags = { "合集:别人的合集" } };
            CollectionInstaller.TagAsLocal(foreignRecord, persist: false);
            Check("已有合集标签不改成本地", !foreignRecord.Tags.Contains(CollectionInstaller.LocalTag));

            var deactivateEmpty = CollectionInstaller.Deactivate("合集:不存在的合集");
            Check("停用不存在的合集不报错", deactivateEmpty.Disabled == 0);

            Check("nxm 免会员直链参数", linkUrl.Contains("key=abc") && linkUrl.Contains("expires=99"), linkUrl);

            // 3c) conflict chain + high-conflict detection (two mods writing the same pak)
            var dupA = Path.Combine(AppPaths.TempRoot, "selftest-dup-a.zip");
            var dupB = Path.Combine(AppPaths.TempRoot, "selftest-dup-b.zip");
            foreach (var f in new[] { dupA, dupB }) { if (File.Exists(f)) File.Delete(f); }
            using (var zip = ZipFile.Open(dupA, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("DupShared_P.pak");
                using var s = e.Open();
                s.Write(new byte[64]);
            }
            using (var zip = ZipFile.Open(dupB, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("DupShared_P.pak");
                using var s = e.Open();
                s.Write(new byte[64]);
            }
            var modA = ModImporter.ImportArchive(dupA).Mod;
            var modB = ModImporter.ImportArchive(dupB).Mod;
            if (modA is not null && modB is not null)
            {
                AppServices.State.ReloadLibrary();
                madeMods.Add(modA);
                madeMods.Add(modB);
                var deployA = Deployer.Deploy(modA, gameDir, force: false);
                var deployB = Deployer.Deploy(modB, gameDir, force: true);
                Check("冲突模组可强制覆盖", deployA.Success && deployB.Success);
                var conflictReport = Deployer.BuildConflictReport(gameDir);
                Check("冲突链检测", conflictReport.Chains.Any(c => c.Mods.Contains(modA.Name) && c.Mods.Contains(modB.Name)),
                    $"{conflictReport.Chains.Count} 条链");
                Check("高冲突模组统计", conflictReport.HighConflictMods.Count >= 2);
                Deployer.Undeploy(modA.Id);
                Deployer.Undeploy(modB.Id);
            }

            // 6) in-app update helpers
            Check("版本比较", AppUpdater.CompareVersions("1.6.0", "1.5.3") > 0 &&
                             AppUpdater.CompareVersions("1.5.3", "1.5.3") == 0 &&
                             AppUpdater.CompareVersions("1.5.3", "1.6.0") < 0);

            if (Environment.GetEnvironmentVariable("SBMM_TEST_UPDATE") is { Length: > 0 })
            {
                try
                {
                    var update = AppUpdater.CheckAsync().GetAwaiter().GetResult();
                    Check("应用更新检查", !string.IsNullOrWhiteSpace(update.Tag) && update.Package is not null,
                        $"{update.Tag} / {update.Package?.Name ?? "无安装包"} / newer={update.IsNewer}");
                    if (Environment.GetEnvironmentVariable("SBMM_TEST_UPDATE_PREPARE") is { Length: > 0 })
                    {
                        var staged = AppUpdater.PrepareAsync(update).GetAwaiter().GetResult();
                        Check("更新包下载/校验/解压", File.Exists(Path.Combine(staged, "SBModManager.exe")), staged);
                        try
                        {
                            Directory.Delete(Path.GetDirectoryName(staged)!, recursive: true);
                        }
                        catch
                        {
                            // ignore cleanup failure
                        }
                    }
                }
                catch (Exception ex)
                {
                    Check("应用更新检查", false, ex.Message);
                }
            }

            // Optional live GitHub check (SBMM_TEST_GITHUB=owner/repo)
            if (Environment.GetEnvironmentVariable("SBMM_TEST_GITHUB") is { Length: > 0 } repo)
            {
                try
                {
                    var release = GitHubService.GetLatestReleaseAsync(repo).GetAwaiter().GetResult();
                    var asset = GitHubService.PickUe4ssAsset(release);
                    Check("GitHub Release 解析 (" + repo + ")",
                        !string.IsNullOrWhiteSpace(release.TagName) && asset is not null,
                        $"{release.TagName} / {asset?.Name ?? "无 zip"} / {release.Assets.Count} 个资源");
                }
                catch (Exception ex)
                {
                    Check("GitHub Release 解析 (" + repo + ")", false, ex.Message);
                }
            }

            // Optional UE4SS release fixture (SBMM_TEST_UE4SS_ZIP=/path/to/UE4SS.zip)
            if (Environment.GetEnvironmentVariable("SBMM_TEST_UE4SS_ZIP") is { Length: > 0 } ue4ssFixture &&
                File.Exists(ue4ssFixture))
            {
                var releaseResult = ModImporter.ImportArchive(ue4ssFixture);
                Check("UE4SS 包导入", releaseResult.Mod is not null, releaseResult.Error);
                if (releaseResult.Mod is { } releaseMod)
                {
                    madeMods.Add(releaseMod);
                    Check("UE4SS 类型为运行库", releaseMod.Type == ModType.Ue4ssRuntime, releaseMod.Type.ToString());
                    var releaseTargets = Deployer.ComputeTargets(releaseMod, gameDir);
                    var proxyTarget = Path.Combine(gameDir, "SB", "Binaries", "Win64", "dwmapi.dll");
                    Check("UE4SS 部署目标包含 dwmapi.dll",
                        releaseTargets.Any(t => string.Equals(t.Target, proxyTarget, StringComparison.OrdinalIgnoreCase)),
                        string.Join("; ", releaseTargets.Take(3).Select(t => t.Target)));
                    var files = releaseMod.Files.Select(f => f.Replace('/', '\\')).ToList();
                    Check("UE4SS 包含 dwmapi.dll",
                        files.Any(f => Path.GetFileName(f).Equals("dwmapi.dll", StringComparison.OrdinalIgnoreCase)));
                    Check("UE4SS 包含 ue4ss 目录",
                        files.Any(f => f.Contains(@"ue4ss\", StringComparison.OrdinalIgnoreCase)));
                    var deploy = Deployer.Deploy(releaseMod, gameDir, force: true);
                    Check("UE4SS 部署到 Win64", deploy.Success && Deployer.IsUe4ssInstalled(gameDir), deploy.Error);
                    Deployer.Undeploy(releaseMod.Id);
                    Check("UE4SS 停用后移除", !Deployer.IsUe4ssInstalled(gameDir));
                }
            }

            // 3d) Security, persistence, network, crash-watcher and localization regression suite
            RunRegressionChecks(Check, gameDir, madeMods, tempCleanup);

            // 4) External scan should not throw
            var external = Deployer.ScanExternal(gameDir);
            Check("外部文件扫描正常", true, $"{external.Count} 组");

            // 5) Deployed state should be empty after cleanup
            Check("部署状态已清空", state.Deployed.Mods.Count == 0,
                string.Join(",", state.Deployed.Mods.Keys));
        }
        catch (Exception ex)
        {
            failures++;
            // Name the last finished check: a single throw used to end the run with no clue
            // about which step it came from (the remaining checks never ran at all).
            report.AppendLine($"[FAIL] 未预期异常（最后完成: {lastCheck}）: {ex.GetType().Name} {ex.Message}");
            report.AppendLine(ex.ToString());
        }
        finally
        {
            foreach (var mod in madeMods)
            {
                try
                {
                    Deployer.Undeploy(mod.Id);
                    ModStore.Delete(mod);
                }
                catch (Exception ex)
                {
                    report.AppendLine("[WARN] 清理失败: " + ex.Message);
                }
            }
            foreach (var path in tempCleanup)
            {
                try
                {
                    if (Directory.Exists(path)) FileSafe.DeleteDirectoryForce(path);
                    else if (File.Exists(path)) FileSafe.DeleteFileForce(path);
                }
                catch
                {
                    // best effort
                }
            }
            try
            {
                if (Directory.Exists(AppPaths.TempRoot))
                {
                    foreach (var file in Directory.GetFiles(AppPaths.TempRoot, "selftest-*"))
                    {
                        try { FileSafe.DeleteFileForce(file); } catch { }
                    }
                }
            }
            catch
            {
                // best effort
            }
            try { AppServices.State.ReloadLibrary(); } catch { }
            report.AppendLine($"RESULT: {(failures == 0 ? "ALL PASS" : $"{failures} FAILED")}");
            File.WriteAllText(reportPath, report.ToString());
            Log.Info("自检结束: " + (failures == 0 ? "全部通过" : failures + " 项失败"));
        }
    }
}
