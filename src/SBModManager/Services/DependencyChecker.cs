using SBModManager.Models;

namespace SBModManager.Services;

public sealed class DependencyIssue
{
    public string ModName { get; init; } = "";
    public string Missing { get; init; } = "";
    public string Hint { get; init; } = "";
    public bool Blocking { get; init; }

    public override string ToString() => $"「{ModName}」缺少 {Missing}";
}

/// <summary>
/// Checks what a mod needs before it can work: CNS base for CNS outfits, UE4SS for script mods,
/// and CNS json Requirement entries. Results are advisory but block obvious no-op installs.
/// </summary>
public static class DependencyChecker
{

    /// <summary>Resolved live from the composition root, so tests can swap it via AppServices.WithState.</summary>
    private static IAppState State => AppServices.State;

    public static List<DependencyIssue> Check(ModRecord record)
    {
        var state = State;
        var issues = new List<DependencyIssue>();

        var isSelfCnsBase = IsCnsBaseRecord(record);
        var needsCns = !isSelfCnsBase &&
                       (record.CnsFits.Count > 0 ||
                        record.CnsCharacters.Count > 0 ||
                        record.CnsOutfitTypes.Count > 0 ||
                        record.Files.Any(f => f.EndsWith(".dekcns.json", StringComparison.OrdinalIgnoreCase) ||
                                              f.EndsWith(".dekani.json", StringComparison.OrdinalIgnoreCase)));

        var hasCnsBase = isSelfCnsBase || HasCnsBase(state, record.Id);
        var reportedMissingCns = false;
        if (needsCns && !hasCnsBase)
        {
            issues.Add(new DependencyIssue
            {
                ModName = record.Name,
                Missing = "Custom Nanosuit System 基础包",
                Hint = "在 N 网安装并启用 CNS 基础包（含 ue4ss/Mods/DekCNS）后重试。",
                Blocking = true,
            });
            reportedMissingCns = true;
        }

        if (record.Type == ModType.Ue4ss && !Deployer.IsUe4ssInstalled(state.GameDir ?? ""))
        {
            issues.Add(new DependencyIssue
            {
                ModName = record.Name,
                Missing = "UE4SS 运行库",
                Hint = "到「运行环境」安装 UE4SS（ue4ss 文件夹 + dwmapi.dll）。",
                Blocking = true,
            });
        }

        foreach (var requirement in record.CnsRequirements)
        {
            if (string.IsNullOrWhiteSpace(requirement)) continue;
            if (IsBuiltInGameRequirement(requirement)) continue;

            if (requirement.Contains("CNS", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasCnsBase && !reportedMissingCns)
                {
                    issues.Add(new DependencyIssue
                    {
                        ModName = record.Name,
                        Missing = "CNS 基础包（json Requirement: " + requirement + "）",
                        Hint = "先安装并启用 Custom Nanosuit System 基础包。",
                        Blocking = true,
                    });
                    reportedMissingCns = true;
                }
                continue;
            }

            var satisfied = state.Library.Any(m =>
                !string.Equals(m.Id, record.Id, StringComparison.OrdinalIgnoreCase) &&
                m.Name.Contains(requirement, StringComparison.OrdinalIgnoreCase));
            if (!satisfied)
            {
                issues.Add(new DependencyIssue
                {
                    ModName = record.Name,
                    Missing = requirement,
                    Hint = "Nexus 页面的 Requirements 里通常有对应前置。",
                    Blocking = false,
                });
            }
        }

        return issues;
    }

    /// <summary>
    /// DekCNS json <c>Requirement</c> fields often hold game-internal unlock flags (e.g. CheckSaveData)
    /// or official DLC identifiers (NikkeDLC / NierDLC / TachyonDLC), not third-party Nexus mods.
    /// </summary>
    internal static bool IsBuiltInGameRequirement(string requirement)
    {
        var trimmed = requirement.Trim();
        if (trimmed.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (trimmed.StartsWith("CheckSaveData", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (trimmed.EndsWith("DLC", StringComparison.OrdinalIgnoreCase) &&
            trimmed.Length <= 24 &&
            !trimmed.Contains(' '))
        {
            return true;
        }
        return false;
    }

    private static bool IsCnsBaseRecord(ModRecord m)
    {
        if (m.Type == ModType.Ue4ss &&
            string.Equals(m.FolderName, "DekCNS", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return m.Files.Any(f =>
            f.Contains(@"ue4ss\Mods\DekCNS", StringComparison.OrdinalIgnoreCase) ||
            f.Contains(@"ue4ss/Mods/DekCNS", StringComparison.OrdinalIgnoreCase) ||
            f.EndsWith(@"DekCNS\scripts\main.lua", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasCnsBase(IAppState state, string excludeModId)
    {
        // Check if DekCNS script is already deployed in the game folder.
        if (state.GameDir is { } gameDir)
        {
            var dekCnsDir = Path.Combine(Deployer.Ue4ssModsDir(gameDir), "DekCNS");
            if (Directory.Exists(dekCnsDir)) return true;
        }

        // Otherwise check installed CNS base mods in the library, excluding this outfit itself.
        return state.Library.Any(m =>
            !string.Equals(m.Id, excludeModId, StringComparison.OrdinalIgnoreCase) &&
            IsCnsBaseRecord(m));
    }
}
