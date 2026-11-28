namespace CmakeLibManager.Core;

/// <summary>
/// The clm.exe that .mcp.json starts (<see cref="TemplateProject.McpCommand"/>). The VS extension brings a self-contained
/// copy and puts it here, at a path that does not change with extension updates.
/// </summary>
public static class ClmInstall
{
    public static string Target => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CmakeLibManager", "bin", "clm.exe");

    /// <summary>Copies <paramref name="bundled"/> to <paramref name="target"/> unless the same file is there. True when copied.</summary>
    public static bool Ensure(string bundled, string? target = null)
    {
        target ??= Target;
        var (b, t) = (new FileInfo(bundled), new FileInfo(target));
        if (t.Exists && t.Length == b.Length && t.LastWriteTimeUtc == b.LastWriteTimeUtc) return false;   // File.Copy keeps the time
        Directory.CreateDirectory(t.DirectoryName!);
        foreach (var old in Directory.GetFiles(t.DirectoryName!, t.Name + ".old*"))
            try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* still running */ }
        // Windows lets a running exe be renamed but not overwritten: running servers keep their file, new ones start the new copy.
        if (t.Exists) File.Move(target, $"{target}.old{DateTime.UtcNow.Ticks}");
        File.Copy(bundled, target);
        return true;
    }
}
