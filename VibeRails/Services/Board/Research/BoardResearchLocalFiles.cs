using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VibeRails.Services.Board.Research;

/// <summary>Local research file access. Never use a supplied path in a shell or open a URL or network share.</summary>
internal static class BoardResearchLocalFiles
{
    private const FileAttributes Forbidden = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Device
        | FileAttributes.Offline | (FileAttributes)0x00040000 /* recall on open */ | (FileAttributes)0x00400000 /* recall on data access */;
    private static readonly HashSet<string> SystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "ProgramData", "Program Files", "Program Files (x86)", "System Volume Information", "$Recycle.Bin",
        "System32", "SysWOW64", "Library", "System", "Applications", "Local Settings"
    };
    private static readonly HashSet<string> UnixRoots = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "boot", "dev", "etc", "lib", "lib64", "proc", "root", "run", "sbin", "sys", "usr", "var", "private" };

    internal static IEnumerable<string> CommonDirectories()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length != 0)
        {
            yield return Path.Combine(home, "Downloads");
            yield return Path.Combine(home, "OneDrive");
        }
        foreach (var variable in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } path) yield return path;
    }

    // Reject device paths, Windows drive-relative paths, alternate streams and traversal before
    // normalization. Test every component starting at the root so a parent link is never followed.
    private static bool Allowed(string path, bool directory)
    {
        if (path.Length is 0 or > 1024 || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return false;
        var root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || !char.IsAsciiLetter(root[0])
            || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))) return false;
        var parts = path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (!OperatingSystem.IsWindows() && UnixRoots.Contains(parts[0])) return false;
        var current = root;
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (!BoardResearchTextFiles.AllowedPart(part) || SystemNames.Contains(part)) return false;
            current = Path.Combine(current, part);
            if (OperatingSystem.IsWindows())
            {
                if (part.Contains('~')) return false; // 8.3 alias
                var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
                if (stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$"
                    || stem.Length == 4 && stem[..3] is "LPT" or "COM") return false;
            }
            var attributes = File.GetAttributes(current);
            if (!AllowedAttributes(current, attributes) || attributes.HasFlag(FileAttributes.Directory) != (directory || i < parts.Length - 1)) return false;
        }
        return true;
    }

    private static bool AllowedAttributes(string path, FileAttributes attributes)
    {
        if ((attributes & Forbidden) != 0) return false;
        if (!attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        if (!OperatingSystem.IsWindows()) return false;
        // OneDrive uses reparse points for ordinary local files too. Inspect metadata on the
        // reparse point itself, without following it. No other reparse tag grants access.
        const uint readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        using var handle = CreateFileW(path, readAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            openExisting, openReparsePoint | backupSemantics, IntPtr.Zero);
        return !handle.IsInvalid && IsAvailableCloudFile(handle);
    }

    private static bool IsAvailableCloudFile(SafeFileHandle handle)
    {
        const int fileAttributeTagInfo = 9;
        return GetFileInformationByHandleEx(handle, fileAttributeTagInfo, out var info, 8)
            && IsAvailableCloudFile(info.Attributes, info.Tag);
    }

    // IO_REPARSE_TAG_CLOUD and its 1–F variants use the four bits in CLOUD_MASK.
    internal static bool IsAvailableCloudFile(FileAttributes attributes, uint tag) =>
        (attributes & (Forbidden | FileAttributes.ReparsePoint)) == FileAttributes.ReparsePoint
        && (tag & ~0x0000F000u) == 0x9000001Au;

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo
    {
        internal FileAttributes Attributes;
        internal uint Tag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare sharing,
        IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out AttributeTagInfo info, uint size);

    internal static async Task<string?> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!Allowed(path, false) || !(await BoardResearchFileAccess.VisibleAsync([path], ct)).Contains(path)) return null;
            // A zero-length FIFO can block an open indefinitely on Unix. Empty files have no
            // source text to return either. Bound the read even if the file grows during it.
            var length = new FileInfo(path).Length;
            if (length is <= 0 or > BoardResearchTextFiles.MaxBytes) return null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var attributes = File.GetAttributes(stream.SafeFileHandle);
            if (!stream.CanSeek || stream.Length != length || !SameFile(stream.SafeFileHandle, path)
                || (attributes & Forbidden) != 0 || !Allowed(path, false)) return null;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) &&
                (!OperatingSystem.IsWindows() || !IsAvailableCloudFile(stream.SafeFileHandle))) return null;
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, ct);
            return BoardResearchTextFiles.DecodeText(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    // Recheck the open handle before reading to catch substituted links and short-name aliases.
    private static bool SameFile(SafeFileHandle handle, string path)
    {
        var expected = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            var buffer = new StringBuilder(2048);
            var count = GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, 0);
            return count > 0 && count < buffer.Capacity &&
                buffer.ToString().Equals(@"\\?\" + expected, StringComparison.OrdinalIgnoreCase);
        }
        if (OperatingSystem.IsLinux())
            return new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget == expected;
        if (OperatingSystem.IsMacOS())
        {
            const int getPath = 50; // F_GETPATH
            var bytes = new byte[1024]; // MAXPATHLEN
            // Darwin arm64 puts variadic arguments on the stack. Fill x2–x7 so the
            // buffer is the first stack argument even with a fixed P/Invoke signature.
            var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? FcntlArm64(handle, getPath, 0, 0, 0, 0, 0, 0, bytes)
                : fcntl(handle, getPath, bytes);
            if (result != 0) return false;
            var end = Array.IndexOf(bytes, (byte)0);
            return end > 0 && Encoding.UTF8.GetString(bytes, 0, end) == expected;
        }
        return true;
    }

    [DllImport("libc", ExactSpelling = true)]
    private static extern int fcntl(SafeFileHandle fd, int command, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "fcntl", ExactSpelling = true)]
    private static extern int FcntlArm64(SafeFileHandle fd, int command, nint x2, nint x3, nint x4,
        nint x5, nint x6, nint x7, [Out] byte[] buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, int length, uint flags);

    // Breadth first with a shared cap, so top-level files in each requested folder are visible
    // before any single project's build output consumes the discovery budget.
    internal static async IAsyncEnumerable<string> EnumerateAsync(IEnumerable<string> roots,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var pending = new List<string>();
        foreach (var root in roots.Where(Path.IsPathFullyQualified).Select(Path.TrimEndingDirectorySeparator))
        {
            try { if (Allowed(root, true)) pending.Add(root + Path.DirectorySeparatorChar); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var remaining = 15_000;
        while (pending.Count > 0)
        {
            var visible = await BoardResearchFileAccess.VisibleAsync(pending, ct);
            var level = pending;
            pending = [];
            foreach (var candidate in level)
            {
                ct.ThrowIfCancellationRequested();
                if (!visible.Contains(candidate) || !seen.Add(candidate)) continue;
                if (!Path.EndsInDirectorySeparator(candidate)) { yield return candidate; continue; }
                if (remaining == 0) continue;
                var path = Path.TrimEndingDirectorySeparator(candidate);
                try
                {
                    if (!Allowed(path, true)) continue;
                    foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos().Take(remaining))
                    {
                        ct.ThrowIfCancellationRequested();
                        remaining--;
                        if (!BoardResearchTextFiles.AllowedPart(entry.Name) || SystemNames.Contains(entry.Name)
                            || !AllowedAttributes(entry.FullName, entry.Attributes)) continue;
                        if (entry is DirectoryInfo)
                        {
                            if (entry.Name is not ("node_modules" or "obj" or "bin"))
                                pending.Add(entry.FullName + Path.DirectorySeparatorChar);
                        }
                        else pending.Add(entry.FullName);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { continue; }
            }
        }
    }
}
