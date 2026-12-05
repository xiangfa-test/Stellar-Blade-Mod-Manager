namespace SBModManager.Services;

/// <summary>
/// Path boundary checks used wherever external input (archives, FOMOD manifests, mod metadata,
/// profile ids) is turned into filesystem paths. Because the manager often runs elevated, any
/// unguarded traversal would turn into an arbitrary file read/write/delete as Administrator.
/// </summary>
public static class PathGuard
{
    private static readonly char[] InvalidSegmentChars =
    {
        '\\', '/', ':', '*', '?', '"', '<', '>', '|', '\0',
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>True when <paramref name="segment"/> is a single safe path segment (no separators, no "..", no reserved names).</summary>
    public static bool IsSafeSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        var trimmed = segment.Trim();
        if (trimmed is "." or "..") return false;
        if (trimmed.TrimEnd('.').Length == 0) return false;
        if (trimmed.IndexOfAny(InvalidSegmentChars) >= 0) return false;
        if (trimmed.Any(char.IsControl)) return false;

        var baseName = trimmed.Split('.')[0];
        return !ReservedDeviceNames.Contains(baseName);
    }

    /// <summary>
    /// Combine <paramref name="rootDir"/> and a relative path, rejecting absolute paths, drive
    /// specifiers, control characters, and any <c>..</c> traversal that escapes <paramref name="rootDir"/>.
    /// </summary>
    public static bool TryCombineUnderRoot(string rootDir, string? relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        if (relativePath.Any(char.IsControl)) return false;

        var normalized = relativePath.Replace('/', '\\');
        if (Path.IsPathRooted(normalized) || normalized.Contains(':'))
        {
            return false;
        }

        var parts = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (var part in parts)
        {
            if (!IsSafeSegment(part)) return false;
        }

        try
        {
            var root = NormalizeRoot(rootDir);
            var candidate = Path.GetFullPath(Path.Combine(root, string.Join('\\', parts)));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Same as <see cref="TryCombineUnderRoot"/>, throwing when the path escapes <paramref name="rootDir"/>.</summary>
    public static string CombineUnderRoot(string rootDir, string? relativePath, string context)
    {
        if (!TryCombineUnderRoot(rootDir, relativePath, out var full))
        {
            throw new InvalidOperationException($"拒绝越界路径（{context}）: {relativePath}");
        }
        return full;
    }

    /// <summary>Verify an already-computed path lies strictly beneath <paramref name="rootDir"/>.</summary>
    public static bool IsUnderRoot(string rootDir, string? candidatePath, bool allowEqual = false)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }
        try
        {
            var root = NormalizeRoot(rootDir);
            var full = Path.GetFullPath(candidatePath);
            if (allowEqual && string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string EnsureUnderRoot(string rootDir, string candidatePath, string context)
    {
        if (!IsUnderRoot(rootDir, candidatePath))
        {
            throw new InvalidOperationException($"拒绝越界路径（{context}）: {candidatePath}");
        }
        return Path.GetFullPath(candidatePath);
    }

    /// <summary>
    /// Resolve any NTFS symlink/junction along <paramref name="path"/> (walking up to the nearest
    /// existing ancestor when the leaf does not exist yet).
    /// </summary>
    public static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var current = full;
        var tail = new Stack<string>();

        while (!string.IsNullOrEmpty(current) && !ExistsOrReparsePoint(current))
        {
            var name = Path.GetFileName(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (!string.IsNullOrEmpty(name)) tail.Push(name);
            current = parent;
        }

        // Walk every existing ancestor from root to leaf so intermediate junctions/symlinks (including dangling ones) are resolved.
        var resolved = ResolveExistingChain(current);
        while (tail.Count > 0)
        {
            resolved = Path.Combine(resolved, tail.Pop());
        }
        return Path.GetFullPath(resolved);
    }

    private static bool ExistsOrReparsePoint(string path)
    {
        if (Directory.Exists(path) || File.Exists(path)) return true;
        try
        {
            // Dangling symlinks/junctions return false for File.Exists/Directory.Exists,
            // but File.GetAttributes succeeds and exposes FileAttributes.ReparsePoint.
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveExistingChain(string existingPath)
    {
        if (string.IsNullOrWhiteSpace(existingPath)) return existingPath;
        var root = Path.GetPathRoot(existingPath) ?? "";
        var rel = existingPath.Length > root.Length ? existingPath[root.Length..] : "";
        var segments = rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

        var acc = root;
        foreach (var seg in segments)
        {
            var next = Path.Combine(acc, seg);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(next);
            }
            catch
            {
                acc = next;
                continue;
            }

            if ((attrs & FileAttributes.ReparsePoint) == 0)
            {
                acc = next;
                continue;
            }

            // Reparse point detected: resolve strictly (fail closed if unreadable/unresolvable).
            FileSystemInfo? target = (attrs & FileAttributes.Directory) != 0
                ? Directory.ResolveLinkTarget(next, returnFinalTarget: true)
                : File.ResolveLinkTarget(next, returnFinalTarget: true);
            if (target is not null)
            {
                acc = Path.GetFullPath(target.FullName);
                continue;
            }

            // Dangling symlink: LinkTarget holds the raw target even when the final target doesn't exist yet.
            var info = (attrs & FileAttributes.Directory) != 0
                ? (FileSystemInfo)new DirectoryInfo(next)
                : new FileInfo(next);
            if (!string.IsNullOrWhiteSpace(info.LinkTarget))
            {
                acc = Path.IsPathRooted(info.LinkTarget)
                    ? Path.GetFullPath(info.LinkTarget)
                    : Path.GetFullPath(Path.Combine(acc, info.LinkTarget));
                continue;
            }

            throw new InvalidOperationException("无法解析符号链接/联接点目标: " + next);
        }
        return acc;
    }

    private static string NormalizeRoot(string rootDir)
    {
        var full = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }
}
