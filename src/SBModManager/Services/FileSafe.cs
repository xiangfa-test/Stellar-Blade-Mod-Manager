using System.Text;
using System.Text.RegularExpressions;

namespace SBModManager.Services;

/// <summary>
/// Crash-safe text writes. A plain <see cref="File.WriteAllText(string, string)"/> truncates the
/// target before writing, so a process kill (or a full disk) mid-write leaves a half-finished
/// JSON file behind. Every state file here is parsed strictly, and a truncated one silently
/// degrades to "no config" / "no profiles" / "mod metadata unreadable" — the user then sees
/// settings reset or mods vanish. Writing a sibling temp file and renaming it over the target
/// makes each save atomic, so readers only ever see the previous or the new content.
/// </summary>
public static class FileSafe
{
    /// <summary>UTF-8 without BOM, matching what File.WriteAllText used before.</summary>
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex TempFilePattern = new(
        @"\.tmp-[0-9a-f]{8}$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const int MaxAttempts = 5;

    /// <summary>Clear the ReadOnly attribute before overwriting or deleting a file.</summary>
    public static void ClearReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // caller will handle any subsequent I/O error
        }
    }

    /// <summary>Delete a single file, stripping ReadOnly first.</summary>
    public static void DeleteFileForce(string path)
    {
        if (!File.Exists(path)) return;
        ClearReadOnly(path);
        File.Delete(path);
    }

    /// <summary>Recursively delete a directory, clearing ReadOnly attributes without traversing reparse points.</summary>
    public static void DeleteDirectoryForce(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            var rootAttr = File.GetAttributes(directory);
            if ((rootAttr & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(directory, recursive: false);
                return;
            }
        }
        catch
        {
            // Fall through to standard deletion.
        }

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        foreach (var file in Directory.EnumerateFiles(directory, "*", opts))
        {
            ClearReadOnly(file);
        }
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>Read a text file with short backoff retries for transient AV/indexer sharing locks.</summary>
    public static string ReadAllTextWithRetry(string path, int maxAttempts = MaxAttempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < maxAttempts)
            {
                Thread.Sleep(40 * attempt);
            }
        }
    }

    /// <summary>
    /// Write <paramref name="contents"/> to <paramref name="path"/> atomically.
    /// Throws when the file cannot be replaced, so callers keep their existing error handling.
    /// </summary>
    public static void WriteAllText(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, Utf8NoBom, 1024, leaveOpen: true))
                {
                    writer.Write(contents);
                    writer.Flush();
                }
                // Flush before the rename so a power loss cannot reorder data behind the directory entry.
                stream.Flush(flushToDisk: true);
            }

            Commit(temp, path);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Same contract as <see cref="File.WriteAllLines(string, IEnumerable{string})"/>.</summary>
    public static void WriteAllLines(string path, IEnumerable<string> lines)
    {
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            builder.Append(line).Append(Environment.NewLine);
        }
        WriteAllText(path, builder.ToString());
    }

    /// <summary>Move the finished temp file onto the target, retrying around AV / search indexers.</summary>
    private static void Commit(string temp, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(target))
                {
                    File.Move(temp, target);
                    return;
                }

                ClearReadOnly(target);
                try
                {
                    // Atomic on NTFS: either the old or the new file stays in place.
                    File.Replace(temp, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // File.Replace refuses some targets (network shares, odd filters): fall back to a move.
                    File.Move(temp, target, overwrite: true);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MaxAttempts)
            {
                Thread.Sleep(40 * attempt);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            DeleteFileForce(path);
        }
        catch
        {
            // A leftover temp file is harmless; CleanupStale removes it on the next start.
        }
    }

    /// <summary>
    /// Remove temp files left behind when a previous run was killed mid-save.
    /// Only touches our exact <c>*.tmp-???????? </c> hex suffix (excluding user mod payloads and
    /// game-file backups) and only files older than <paramref name="olderThan"/>.
    /// </summary>
    public static int CleanupStale(string root, TimeSpan? olderThan = null)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(root)) return 0;
            var cutoff = DateTime.UtcNow - (olderThan ?? TimeSpan.FromHours(1));
            var backupsRoot = Path.GetFullPath(Path.Combine(root, "backups")).TrimEnd('\\') + '\\';
            var modsRoot = Path.GetFullPath(Path.Combine(root, "mods")).TrimEnd('\\') + '\\';
            var activeModsRoot = Path.GetFullPath(AppPaths.ModsRoot).TrimEnd('\\') + '\\';
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
            };

            foreach (var file in Directory.EnumerateFiles(root, "*.tmp-*", options))
            {
                try
                {
                    var name = Path.GetFileName(file);
                    if (!TempFilePattern.IsMatch(name)) continue;

                    var full = Path.GetFullPath(file);
                    if (full.StartsWith(backupsRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    var inMods = full.StartsWith(modsRoot, StringComparison.OrdinalIgnoreCase) ||
                                 full.StartsWith(activeModsRoot, StringComparison.OrdinalIgnoreCase);
                    if (inMods &&
                        !name.StartsWith(ModStore.MetaFileName + ".tmp-", StringComparison.OrdinalIgnoreCase))
                    {
                        // Never touch arbitrary payload files inside imported mod directories.
                        continue;
                    }

                    if (File.GetLastWriteTimeUtc(full) > cutoff) continue;
                    DeleteFileForce(full);
                    removed++;
                }
                catch
                {
                    // locked or already gone: leave it for next time
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"清理临时写入文件失败: {ex.Message}");
        }
        return removed;
    }
}
