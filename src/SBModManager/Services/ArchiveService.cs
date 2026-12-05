using System.Diagnostics;
using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace SBModManager.Services;

public static class ArchiveService
{
    public static readonly string[] ArchiveExtensions = { ".zip", ".7z", ".rar" };
    public static readonly string[] PakExtensions = { ".pak", ".ucas", ".utoc" };

    /// <summary>A mod archive with more entries than this is treated as hostile, not as a mod.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>Upper bound on the total uncompressed size we are willing to write.</summary>
    public const long MaxTotalBytes = 32L * 1024 * 1024 * 1024;

    public static bool IsArchive(string path)
        => ArchiveExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static bool IsPakPart(string path)
        => PakExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static bool IsRunningElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string? Find7Zip()
    {
        var elevated = IsRunningElevated();
        var candidates = new List<string>
        {
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe",
            @"C:\Program Files\Bandizip\bz.exe",
            @"C:\Program Files (x86)\Bandizip\bz.exe",
        };
        // Only trust user-writable install locations / PATH when not running elevated.
        if (!elevated)
        {
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Programs\7-Zip\7z.exe"));
        }
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        if (elevated) return null;

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exe = Path.Combine(dir.Trim('"'), "7z.exe");
                if (File.Exists(exe)) return exe;
            }
            catch
            {
                // ignore malformed PATH entries
            }
        }
        return null;
    }

    /// <summary>Thrown when an archive violates path-traversal or decompression-bomb limits.</summary>
    internal sealed class ArchiveSecurityException(string message) : Exception(message);

    /// <summary>
    /// Safely extract a ZIP archive with path-traversal protection and cumulative byte/entry limits.
    /// Never falls back to external tools. Throws <see cref="InvalidOperationException"/> on violation.
    /// </summary>
    public static void ExtractZipSafe(string zipPath, string destDir, long maxBytes = MaxTotalBytes, int maxEntries = MaxEntries)
    {
        Directory.CreateDirectory(destDir);
        var limitError = EnsureZipWithinLimits(zipPath, maxBytes, maxEntries);
        if (limitError is not null)
        {
            throw new InvalidOperationException(limitError);
        }

        var destFull = NormalizeDest(destDir);
        using var zip = ZipFile.OpenRead(zipPath);
        // Pre-validate every entry path before creating any file on disk so a later malicious entry
        // can never be bypassed by an earlier IO error falling back to another extractor.
        var fileEntries = new List<(ZipArchiveEntry Entry, string Target)>();
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName) ||
                entry.FullName.EndsWith('/') ||
                entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            var target = CombineSafe(destFull, entry.FullName);
            if (target is null)
            {
                throw new ArchiveSecurityException("压缩包包含非法路径: " + entry.FullName);
            }
            fileEntries.Add((entry, target));
            if (fileEntries.Count > maxEntries)
            {
                throw new ArchiveSecurityException($"压缩包条目过多（超过 {maxEntries}），已取消解压。");
            }
        }

        long totalBytes = 0;
        foreach (var (entry, target) in fileEntries)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            FileSafe.ClearReadOnly(target);
            using var input = entry.Open();
            using var output = File.Create(target);
            CopyLimited(input, output, ref totalBytes, maxBytes);
        }
    }

    /// <summary>Extract an archive into destDir. Returns an error message or null.</summary>
    public static string? Extract(string archive, string destDir)
    {
        Directory.CreateDirectory(destDir);
        var ext = Path.GetExtension(archive).ToLowerInvariant();
        var errors = new List<string>();

        // Fast path: the framework's own ZIP implementation with live byte & traversal enforcement.
        if (ext == ".zip")
        {
            var limitError = EnsureZipWithinLimits(archive);
            if (limitError is not null)
            {
                Log.Warn($"拒绝解压 {Path.GetFileName(archive)}: {limitError}");
                return limitError;
            }

            try
            {
                ExtractZipSafe(archive, destDir);
                return null;
            }
            catch (ArchiveSecurityException secEx)
            {
                Log.Warn($"拒绝解压 {Path.GetFileName(archive)}: {secEx.Message}");
                return secEx.Message;
            }
            catch (Exception ex)
            {
                errors.Add("ZIP 内置解压: " + ex.Message);
                Log.Warn("ZIP 内置解压失败，尝试内置 7z 引擎: " + ex.Message);
            }
        }

        // Built-in 7z/RAR/ZIP engine (SharpCompress): no external 7-Zip installation needed.
        string? builtinError;
        try
        {
            builtinError = ExtractBuiltin(archive, destDir);
        }
        catch (ArchiveSecurityException secEx)
        {
            // Security rejections (Zip-Slip / decompression bomb) must NEVER fall back to 7z/Bandizip.
            Log.Warn($"拒绝解压 {Path.GetFileName(archive)}: {secEx.Message}");
            return secEx.Message;
        }

        if (builtinError is null)
        {
            Log.Info($"内置解压完成: {Path.GetFileName(archive)}");
            return null;
        }
        errors.Add("内置 7z 引擎: " + builtinError);
        Log.Warn("内置 7z 引擎解压失败，尝试外部工具: " + builtinError);

        var sevenZip = Find7Zip();
        if (sevenZip is null)
        {
            return $"无法解压 {ext}：{string.Join("；", errors)}\n" +
                   "可以尝试把模组重新打包为 .zip，或安装 7-Zip 后重试。";
        }

        try
        {
            var isBandizip = Path.GetFileName(sevenZip).Equals("bz.exe", StringComparison.OrdinalIgnoreCase);
            var fullArchive = Path.GetFullPath(archive);
            if (!isBandizip)
            {
                var precheckError = Precheck7ZipArchive(sevenZip, fullArchive, destDir);
                if (precheckError is not null)
                {
                    Log.Warn($"拒绝通过 7-Zip 解压 {Path.GetFileName(archive)}: {precheckError}");
                    return precheckError;
                }
            }

            var psi = new ProcessStartInfo(sevenZip)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(fullArchive) ?? destDir,
            };
            if (isBandizip)
            {
                psi.ArgumentList.Add("x");
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-p:");
                psi.ArgumentList.Add("-o:" + destDir);
                psi.ArgumentList.Add(fullArchive);
            }
            else
            {
                psi.ArgumentList.Add("x");
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add("-o" + destDir);
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(fullArchive);
            }

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动解压程序。");
            if (!p.WaitForExit(120_000))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch
                {
                    // already gone
                }
                return "解压超时（超过 120 秒），已终止解压程序。";
            }
            if (p.ExitCode != 0)
            {
                return $"解压失败（7-Zip 退出码 {p.ExitCode}）：{string.Join("；", errors)}";
            }

            // Post-scan extracted directory: reject any symlinks/junctions (ReparsePoint) created by elevated 7z.
            if (ContainsReparsePoint(destDir))
            {
                try { FileSafe.DeleteDirectoryForce(destDir); } catch { }
                return "压缩包包含符号链接/联接点，出于安全原因已拒绝解压。";
            }
            return null;
        }
        catch (Exception ex)
        {
            return "解压失败：" + ex.Message;
        }
    }

    private static string? Precheck7ZipArchive(string sevenZipExe, string fullArchive, string destDir)
    {
        try
        {
            var psi = new ProcessStartInfo(sevenZipExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("l");
            psi.ArgumentList.Add("-slt");
            psi.ArgumentList.Add("-p");
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(fullArchive);

            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(30_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return "检查压缩包清单超时。";
            }
            if (p.ExitCode != 0) return null;

            var destFull = NormalizeDest(destDir);
            var entryCount = 0;
            long totalBytes = 0;
            var inEntries = false;
            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line == "----------")
                {
                    inEntries = true;
                    continue;
                }
                if (!inEntries) continue;

                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    var entryPath = line["Path = ".Length..];
                    entryCount++;
                    if (entryCount > MaxEntries)
                    {
                        return $"压缩包条目过多（超过 {MaxEntries}），已取消解压。";
                    }
                    if (!string.IsNullOrEmpty(entryPath) && CombineSafe(destFull, entryPath) is null)
                    {
                        return "压缩包包含非法路径: " + entryPath;
                    }
                }
                else if (line.StartsWith("Size = ", StringComparison.Ordinal) &&
                         long.TryParse(line["Size = ".Length..], out var sz) && sz > 0)
                {
                    totalBytes += sz;
                    if (totalBytes > MaxTotalBytes)
                    {
                        return "压缩包解压后体积过大，已取消解压。";
                    }
                }
                else if (line.StartsWith("Symbolic Link = ", StringComparison.Ordinal) &&
                         line.Length > "Symbolic Link = ".Length)
                {
                    return "压缩包包含符号链接，出于安全原因已拒绝解压。";
                }
                else if (line.StartsWith("Attributes = ", StringComparison.Ordinal) &&
                         line["Attributes = ".Length..].Contains('L'))
                {
                    return "压缩包包含符号链接属性条目，已拒绝解压。";
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool ContainsReparsePoint(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", opts))
        {
            try
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeDest(string destDir)
    {
        var destFull = Path.GetFullPath(destDir);
        if (!destFull.EndsWith(Path.DirectorySeparatorChar))
        {
            destFull += Path.DirectorySeparatorChar;
        }
        return destFull;
    }

    /// <summary>
    /// Extract with the bundled SharpCompress engine (7z, rar, zip and others).
    /// Tries random-access archives first (required for 7z), then the streaming reader,
    /// and rejects path traversal and decompression bombs in both cases without fallback.
    /// </summary>
    private static string? ExtractBuiltin(string archive, string destDir)
    {
        var destFull = NormalizeDest(destDir);

        var archiveError = TryExtractArchive(archive, destFull);
        if (archiveError is null)
        {
            Log.Info($"内置 7z 引擎解压完成: {Path.GetFileName(archive)}");
            return null;
        }

        var readerError = TryExtractReader(archive, destFull);
        if (readerError is null)
        {
            Log.Info($"内置流式解压完成: {Path.GetFileName(archive)}");
            return null;
        }

        return archiveError + "；" + readerError;
    }

    private static string? TryExtractArchive(string archive, string destFull)
    {
        try
        {
            using var stream = File.OpenRead(archive);
            using var archiveObj = ArchiveFactory.OpenArchive(stream, new ReaderOptions());
            var count = 0;
            long totalBytes = 0;
            foreach (var entry in archiveObj.Entries)
            {
                if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) continue;

                var target = CombineSafe(destFull, entry.Key);
                if (target is null)
                {
                    throw new ArchiveSecurityException("压缩包包含非法路径: " + entry.Key);
                }

                count++;
                if (count > MaxEntries)
                {
                    throw new ArchiveSecurityException($"压缩包条目过多（超过 {MaxEntries}），已取消解压。");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                FileSafe.ClearReadOnly(target);
                using (var input = entry.OpenEntryStream())
                using (var output = File.Create(target))
                {
                    CopyLimited(input, output, ref totalBytes, MaxTotalBytes);
                }
            }

            return count == 0 ? "压缩包内没有文件。" : null;
        }
        catch (ArchiveSecurityException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static string? TryExtractReader(string archive, string destFull)
    {
        try
        {
            using var stream = File.OpenRead(archive);
            using var reader = ReaderFactory.OpenReader(stream, new ReaderOptions());
            var count = 0;
            long totalBytes = 0;
            while (reader.MoveToNextEntry())
            {
                var entry = reader.Entry;
                if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) continue;

                var target = CombineSafe(destFull, entry.Key);
                if (target is null)
                {
                    throw new ArchiveSecurityException("压缩包包含非法路径: " + entry.Key);
                }

                count++;
                if (count > MaxEntries)
                {
                    throw new ArchiveSecurityException($"压缩包条目过多（超过 {MaxEntries}），已取消解压。");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                FileSafe.ClearReadOnly(target);
                using (var input = reader.OpenEntryStream())
                using (var output = File.Create(target))
                {
                    CopyLimited(input, output, ref totalBytes, MaxTotalBytes);
                }
            }

            return count == 0 ? "压缩包内没有文件。" : null;
        }
        catch (ArchiveSecurityException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }


    /// <summary>
    /// Cheap pre-flight for ZIP files: reject archives whose entry count or total uncompressed
    /// size suggests a decompression bomb. Returns an error message, or null when it looks sane.
    /// </summary>
    public static string? EnsureZipWithinLimits(string archive, long maxBytes = MaxTotalBytes, int maxEntries = MaxEntries)
    {
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var count = 0;
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                count++;
                if (count > maxEntries) return $"压缩包条目过多（超过 {maxEntries}），已取消解压。";
                if (entry.Length < 0) return "压缩包解压后体积异常，已取消解压。";
                try
                {
                    total = checked(total + entry.Length);
                }
                catch (OverflowException)
                {
                    return "压缩包解压后体积过大，已取消解压。";
                }
                if (total > maxBytes) return "压缩包解压后体积过大，已取消解压。";
            }
        }
        catch (Exception ex)
        {
            // A zip we cannot even enumerate is handled by the extractor below; do not block it.
            Log.Warn("检查压缩包体积失败（继续尝试解压）: " + ex.Message);
        }
        return null;
    }

    /// <summary>Copy while counting cumulative archive bytes, so multi-file bombs cannot fill the disk.</summary>
    private static void CopyLimited(Stream input, Stream output, ref long totalBytes, long maxBytes)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalBytes += read;
            if (totalBytes > maxBytes)
            {
                throw new ArchiveSecurityException("压缩包解压后体积过大，已取消解压。");
            }
            output.Write(buffer, 0, read);
        }
    }

    private static string? CombineSafe(string destFullWithSeparator, string entryKey)
    {
        var trimmed = (entryKey ?? "").TrimStart('/', '\\');
        if (string.IsNullOrEmpty(trimmed)) return null;
        return PathGuard.TryCombineUnderRoot(destFullWithSeparator, trimmed, out var full) ? full : null;
    }
}
