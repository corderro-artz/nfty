namespace Nfty.Core.Output;

/// <summary>The only platform aliases accepted by the native local-path guards.</summary>
internal static class NativeLocalPath
{
    /// <summary>Normalizes the absolute spelling of macOS's built-in temporary directory
    /// aliases, after confirming the actual direct link and its directory target. Never
    /// follows an arbitrary user link: callers still check every remaining ancestor.</summary>
    internal static string Canonicalize(string path)
    {
        string full = Path.GetFullPath(path);
        return OperatingSystem.IsMacOS()
            ? CanonicalizeMacAlias(full, static alias => new DirectoryInfo(alias).LinkTarget, Directory.Exists)
            : full;
    }

    // Path.GetTempPath and the platform file picker can return /var/folders/... or /tmp/...
    // on macOS. Those roots are system links to /private/var and /private/tmp, respectively.
    // Accept exactly the named absolute roots, never a suffix/inner link or a link chain.
    // The callbacks allow the closed mapping itself to be tested on all three operating systems.
    internal static string CanonicalizeMacAlias(string full, Func<string, string?> directTarget,
        Func<string, bool> directoryExists)
    {
        string? alias = full == "/var" || full.StartsWith("/var/", StringComparison.Ordinal) ? "/var"
            : full == "/tmp" || full.StartsWith("/tmp/", StringComparison.Ordinal) ? "/tmp" : null;
        if (alias is null) return full;

        string expected = "/private" + alias;
        string? target = directTarget(alias);
        return (target == expected || target == expected[1..]) && directoryExists(expected)
            ? "/private" + full
            : full;
    }
}
