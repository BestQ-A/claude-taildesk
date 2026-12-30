using System.IO;

namespace ClaudeTailDesk;

internal static class ClientDataPaths
{
    internal const string OverrideVariable = "CLAUDE_TAILDESK_DATA_DIR";
    const string Hosts = "hosts.json", View = "view.json", Browser = "WebView2";
    static string Root => Resolve(Environment.GetEnvironmentVariable(OverrideVariable), File.GetAttributes);
    internal static string HostsFile => Path.Combine(Root, Hosts);
    internal static string ViewFile => Path.Combine(Root, View);
    internal static string BrowserFolder => Path.Combine(Root, Browser);

    internal static string Resolve(string? value, Func<string, FileAttributes> attributes)
    {
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                       "ClaudeTailDesk");
        // Reject UNC, device and drive-relative paths before probing the filesystem.
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(value) || !char.IsAsciiLetter(value[0])) return fallback;
        try
        {
            string drive = Path.GetPathRoot(value)!;
            if (new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                return fallback;

            // Walk from the drive down so a junction is rejected before looking up any child.
            string root = drive;
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var part in value[drive.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(invalid) >= 0) return fallback;
                root = Path.Combine(root, part);
                if (!SafeEntry(root, directory:true)) return fallback;
            }
            if (!SafeEntry(Path.Combine(root, Hosts), directory:false) ||
                !SafeEntry(Path.Combine(root, View), directory:false) ||
                !SafeEntry(Path.Combine(root, Browser), directory:true)) return fallback;
            return Path.GetFullPath(root);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return fallback;
        }

        bool SafeEntry(string path, bool directory)
        {
            try
            {
                var flags = attributes(path);
                return !flags.HasFlag(FileAttributes.ReparsePoint) && flags.HasFlag(FileAttributes.Directory) == directory;
            }
            // A new data directory and its files need not exist yet.
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
        }
    }
}
