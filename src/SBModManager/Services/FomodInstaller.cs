using System.Xml;
using System.Xml.Linq;

namespace SBModManager.Services;

public sealed class FomodFileEntry
{
    public string Source { get; init; } = "";
    public string Destination { get; init; } = "";
    public bool IsFolder { get; init; }
}

public sealed class FomodFlag
{
    public string Name { get; init; } = "";
    public string Value { get; init; } = "";
}

public sealed class FomodPlugin
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Type { get; init; } = "";
    public List<FomodFileEntry> Entries { get; init; } = new();
    public List<FomodFlag> Flags { get; init; } = new();
}

public sealed class FomodGroup
{
    public string Name { get; init; } = "";
    /// <summary>SelectExactlyOne / SelectAtMostOne / SelectAny / SelectAll.</summary>
    public string Type { get; init; } = "SelectExactlyOne";
    public List<FomodPlugin> Plugins { get; init; } = new();
}

public sealed class FomodStep
{
    public string Name { get; init; } = "";
    public List<FomodGroup> Groups { get; init; } = new();
    /// <summary>Step is only shown when these conditions hold.</summary>
    public List<FomodDependency> Visible { get; init; } = new();
}

public sealed class FomodDependency
{
    /// <summary>flag / file / game.</summary>
    public string Kind { get; init; } = "flag";
    public string Name { get; init; } = "";
    public string Value { get; init; } = "";
    public bool Negate { get; init; }
}

public sealed class FomodPattern
{
    public List<FomodDependency> Dependencies { get; init; } = new();
    public List<FomodFileEntry> Entries { get; init; } = new();
}

public sealed class FomodConfig
{
    public string ModuleName { get; init; } = "";
    public List<FomodFileEntry> Required { get; init; } = new();
    public List<FomodStep> Steps { get; init; } = new();
    public List<FomodPattern> Conditional { get; init; } = new();

    public bool HasChoices => Steps.Any(step => step.Groups.Any(g => g.Plugins.Count > 1)) ||
                              Conditional.Count > 0;
}

/// <summary>
/// FOMOD installer: supports required files, option groups, condition flags, step visibility and
/// conditional file installs. Script installers (script-extender) are not executed.
/// </summary>
public static class FomodInstaller
{
    /// <summary>
    /// Locate the effective FOMOD root directory: either <paramref name="directory"/> itself or a
    /// single wrapper subfolder when the archive packed everything under one top folder.
    /// </summary>
    public static string? FindRoot(string directory)
    {
        if (HasModuleConfig(directory)) return directory;
        try
        {
            var entries = Directory.EnumerateFileSystemEntries(directory).ToList();
            if (entries.Count == 1 && Directory.Exists(entries[0]) && HasModuleConfig(entries[0]))
            {
                return entries[0];
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private static bool HasModuleConfig(string directory)
        => File.Exists(Path.Combine(directory, "fomod", "ModuleConfig.xml")) ||
           File.Exists(Path.Combine(directory, "FOMOD", "ModuleConfig.xml"));

    public static bool IsFomod(string directory) => FindRoot(directory) is not null;

    public static FomodConfig? Load(string directory)
    {
        try
        {
            var fomodRoot = FindRoot(directory);
            if (fomodRoot is null) return null;
            var path = Path.Combine(fomodRoot, "fomod", "ModuleConfig.xml");
            if (!File.Exists(path)) path = Path.Combine(fomodRoot, "FOMOD", "ModuleConfig.xml");
            if (!File.Exists(path)) return null;

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 10 * 1024 * 1024,
            };
            using var reader = XmlReader.Create(path, settings);
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root is null) return null;

            var steps = new List<FomodStep>();
            foreach (var stepNode in root.Descendants().Where(e => Local(e) == "installStep"))
            {
                var groups = new List<FomodGroup>();
                foreach (var groupNode in stepNode.Descendants().Where(e => Local(e) == "group"))
                {
                    var plugins = groupNode.Descendants().Where(e => Local(e) == "plugin")
                        .Select(ParsePlugin)
                        .ToList();
                    groups.Add(new FomodGroup
                    {
                        Name = Attr(groupNode, "name"),
                        Type = string.IsNullOrWhiteSpace(Attr(groupNode, "type"))
                            ? "SelectExactlyOne"
                            : Attr(groupNode, "type"),
                        Plugins = plugins,
                    });
                }

                steps.Add(new FomodStep
                {
                    Name = Attr(stepNode, "name"),
                    Groups = groups,
                    Visible = ParseDependencies(stepNode, "visible"),
                });
            }

            var required = new List<FomodFileEntry>();
            var requiredNode = root.Descendants().FirstOrDefault(e => Local(e) == "requiredInstallFiles");
            if (requiredNode is not null) required.AddRange(ParseEntries(requiredNode));

            var patterns = new List<FomodPattern>();
            var conditionalNode = root.Descendants().FirstOrDefault(e => Local(e) == "conditionalFileInstalls");
            if (conditionalNode is not null)
            {
                foreach (var patternNode in conditionalNode.Descendants().Where(e => Local(e) == "pattern"))
                {
                    patterns.Add(new FomodPattern
                    {
                        Dependencies = patternNode.Descendants()
                            .Where(e => Local(e) is "flagDependency" or "fileDependency" or "gameDependency")
                            .Select(ParseDependency)
                            .ToList(),
                        Entries = ParseEntries(patternNode),
                    });
                }
            }

            return new FomodConfig
            {
                ModuleName = root.Descendants().FirstOrDefault(e => Local(e) == "moduleName")?.Value.Trim() ?? "",
                Required = required,
                Steps = steps,
                Conditional = patterns,
            };
        }
        catch (Exception ex)
        {
            Log.Warn("解析 FOMOD 配置失败: " + ex.Message);
            return null;
        }
    }

    private static FomodPlugin ParsePlugin(XElement pluginNode)
    {
        var flags = new List<FomodFlag>();
        foreach (var flagNode in pluginNode.Descendants().Where(e => Local(e) == "flag"))
        {
            var flagValue = Attr(flagNode, "value");
            if (string.IsNullOrWhiteSpace(flagValue)) flagValue = flagNode.Value.Trim();
            flags.Add(new FomodFlag
            {
                Name = Attr(flagNode, "name"),
                Value = flagValue,
            });
        }

        var typeDescriptor = pluginNode.Descendants().FirstOrDefault(e => Local(e) == "typeDescriptor");
        var typeName = "";
        if (typeDescriptor is not null)
        {
            var typeElement = typeDescriptor.Descendants().FirstOrDefault(e => Local(e) == "type");
            typeName = typeElement is not null ? Attr(typeElement, "name") : Attr(typeDescriptor, "name");
        }

        return new FomodPlugin
        {
            Name = Attr(pluginNode, "name"),
            Description = pluginNode.Descendants().FirstOrDefault(e => Local(e) == "description")?.Value.Trim() ?? "",
            Type = typeName,
            Entries = ParseEntries(pluginNode),
            Flags = flags,
        };
    }

    private static List<FomodFileEntry> ParseEntries(XElement container)
    {
        var entries = new List<FomodFileEntry>();
        foreach (var node in container.Descendants())
        {
            if (Local(node) == "file")
            {
                entries.Add(new FomodFileEntry
                {
                    Source = Attr(node, "source"),
                    Destination = Attr(node, "destination"),
                    IsFolder = false,
                });
            }
            else if (Local(node) == "folder")
            {
                entries.Add(new FomodFileEntry
                {
                    Source = Attr(node, "source"),
                    Destination = Attr(node, "destination"),
                    IsFolder = true,
                });
            }
        }
        return entries;
    }

    private static List<FomodDependency> ParseDependencies(XElement container, string property)
    {
        var node = container.Descendants().FirstOrDefault(e => Local(e) == property);
        if (node is null) return new List<FomodDependency>();

        return node.Descendants()
            .Where(e => Local(e) is "flagDependency" or "fileDependency" or "gameDependency")
            .Select(ParseDependency)
            .ToList();
    }

    private static FomodDependency ParseDependency(XElement node)
    {
        var kind = Local(node) switch
        {
            "fileDependency" => "file",
            "gameDependency" => "game",
            _ => "flag",
        };

        return new FomodDependency
        {
            Kind = kind,
            Name = kind == "file" ? Attr(node, "file") : Attr(node, "flag"),
            Value = kind == "game" ? Attr(node, "version") : Attr(node, "value"),
            Negate = false,
        };
    }

    /// <summary>Copy required files, selected options and matching conditional files into staging.</summary>
    public static int Apply(string sourceRoot, string staging, IEnumerable<FomodPlugin> selected,
        FomodConfig? config = null)
    {
        var effectiveSourceRoot = FindRoot(sourceRoot) ?? sourceRoot;
        var chosen = selected.ToList();
        var copied = 0;

        if (config is not null)
        {
            foreach (var entry in config.Required)
            {
                copied += CopyEntry(effectiveSourceRoot, staging, entry);
            }
        }

        foreach (var plugin in chosen)
        {
            foreach (var entry in plugin.Entries)
            {
                copied += CopyEntry(effectiveSourceRoot, staging, entry);
            }
        }

        if (config is not null && config.Conditional.Count > 0)
        {
            var flags = chosen
                .SelectMany(p => p.Flags)
                .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);

            foreach (var pattern in config.Conditional)
            {
                if (!Matches(pattern.Dependencies, flags, effectiveSourceRoot, staging)) continue;
                foreach (var entry in pattern.Entries)
                {
                    copied += CopyEntry(effectiveSourceRoot, staging, entry);
                }
            }
        }

        return copied;
    }

    private static bool Matches(IEnumerable<FomodDependency> dependencies, IReadOnlyDictionary<string, string> flags,
        string sourceRoot, string staging)
    {
        foreach (var dependency in dependencies)
        {
            var ok = dependency.Kind switch
            {
                "file" => (PathGuard.TryCombineUnderRoot(staging, dependency.Name, out var inStage) && File.Exists(inStage)) ||
                          (PathGuard.TryCombineUnderRoot(sourceRoot, dependency.Name, out var inSource) && File.Exists(inSource)),
                "game" => true, // game version checks are not meaningful for Stellar Blade FOMODs
                _ => MatchFlag(flags, dependency.Name, dependency.Value),
            };

            if (dependency.Negate) ok = !ok;
            if (!ok) return false;
        }
        return true;
    }

    private static bool MatchFlag(IReadOnlyDictionary<string, string> flags, string name, string expected)
    {
        if (flags.TryGetValue(name, out var value))
        {
            return string.IsNullOrWhiteSpace(expected) ||
                   string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
        }
        // Unset flags satisfy explicit Off / empty checks.
        return string.Equals(expected, "Off", StringComparison.OrdinalIgnoreCase);
    }

    private static int CopyEntry(string sourceRoot, string staging, FomodFileEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Source)) return 0;

        var source = PathGuard.CombineUnderRoot(sourceRoot, entry.Source, "FOMOD source");
        if (entry.IsFolder)
        {
            if (!Directory.Exists(source)) return 0;
            var folderTargetRoot = StagingFolderRoot(staging, entry.Destination);
            var copied = 0;
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, file);
                var destination = PathGuard.CombineUnderRoot(folderTargetRoot, rel, "FOMOD folder entry");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                FileSafe.ClearReadOnly(destination);
                File.Copy(file, destination, overwrite: true);
                copied++;
            }
            return copied;
        }

        if (!File.Exists(source)) return 0;
        var target = StagingPath(staging, entry, source);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        FileSafe.ClearReadOnly(target);
        File.Copy(source, target, overwrite: true);
        return 1;
    }

    private static void EnsureDestinationSafe(string rawDestination, string context)
    {
        if (string.IsNullOrWhiteSpace(rawDestination)) return;
        var trimmed = rawDestination.Replace('/', '\\').Trim();
        if (trimmed is "." or "\\" || trimmed.Equals("data", StringComparison.OrdinalIgnoreCase)) return;
        if (Path.IsPathRooted(trimmed) || trimmed.Contains(':') ||
            trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries).Any(p => p == ".."))
        {
            throw new InvalidOperationException($"拒绝越界路径（{context}）: {rawDestination}");
        }
    }

    private static string StagingFolderRoot(string staging, string rawDestination)
    {
        EnsureDestinationSafe(rawDestination, "FOMOD folder destination");
        var destination = rawDestination.Replace('/', '\\').Trim().Trim('\\');
        if (string.IsNullOrWhiteSpace(destination) ||
            destination.Equals("data", StringComparison.OrdinalIgnoreCase) ||
            destination.Equals(".", StringComparison.Ordinal))
        {
            return staging;
        }

        if (destination.StartsWith("SB", StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith("Content", StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith("Binaries", StringComparison.OrdinalIgnoreCase))
        {
            return PathGuard.CombineUnderRoot(staging, destination, "FOMOD folder destination");
        }

        return staging;
    }

    private static string StagingPath(string staging, FomodFileEntry entry, string sourceFile)
    {
        EnsureDestinationSafe(entry.Destination, "FOMOD file destination");
        var fileName = Path.GetFileName(sourceFile);
        var destination = entry.Destination.Replace('/', '\\').Trim().Trim('\\');
        if (string.IsNullOrWhiteSpace(destination) ||
            destination.Equals("data", StringComparison.OrdinalIgnoreCase) ||
            destination.Equals(".", StringComparison.Ordinal))
        {
            return PathGuard.CombineUnderRoot(staging, fileName, "FOMOD destination");
        }

        if (destination.StartsWith("SB", StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith("Content", StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith("Binaries", StringComparison.OrdinalIgnoreCase))
        {
            // Standard FOMOD <file destination="..."> often already includes the target filename.
            var destLooksLikeFile = Path.HasExtension(destination) ||
                                    destination.EndsWith("\\" + fileName, StringComparison.OrdinalIgnoreCase);
            var combinedRel = destLooksLikeFile ? destination : Path.Combine(destination, fileName);
            return PathGuard.CombineUnderRoot(staging, combinedRel, "FOMOD file destination");
        }

        return PathGuard.CombineUnderRoot(staging, fileName, "FOMOD destination");
    }

    private static string Local(XElement element) => element.Name.LocalName;

    private static string Attr(XElement element, string name)
        => element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
}
