namespace CmakeLibManager.Core;

/// <summary>A dependency file of the template's catalog, e.g. dependencies/OtherLib.cmake on the "dependencies" branch.</summary>
public sealed record CatalogEntry(string Name, string? Description, string File);

/// <summary>
/// The template's dependency catalog (the same one CmakeLibCreator offers), kept as a shallow clone of the
/// "dependencies" branch in %LOCALAPPDATA%\CmakeLibManager\catalog.
/// </summary>
public static class Catalog
{
    public const string TemplateRepo = "https://github.com/KROIA/QT_cmake_library_template.git";
    public const string Branch = "dependencies";
    public static string DefaultDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CmakeLibManager", "catalog");

    /// <summary>Downloads or updates the catalog, then lists it. Offline the last copy is listed, with the error.</summary>
    public static async Task<(List<CatalogEntry> Entries, string? Error)> LoadAsync(bool fetch = true, string? dir = null, string repo = TemplateRepo)
    {
        dir ??= DefaultDir;
        string? error = null;
        if (!Directory.Exists(Path.Combine(dir, ".git")))
        {
            var parent = Path.GetDirectoryName(dir)!;
            Directory.CreateDirectory(parent);
            var r = await Git.RunAsync(parent, "clone", "--quiet", "--depth", "1", "--single-branch", "--branch", Branch, repo, dir);
            if (!r.Ok) return ([], "catalog download failed: " + r.Err.Split('\n')[0]);
        }
        else if (fetch)
        {
            var r = await Git.RunAsync(dir, "fetch", "--quiet", "--depth", "1", "origin", Branch);
            if (r.Ok) r = await Git.RunAsync(dir, "reset", "--quiet", "--hard", "FETCH_HEAD");
            if (!r.Ok) error = "catalog update failed, showing the last copy: " + r.Err.Split('\n')[0];
        }

        var folder = Path.Combine(dir, "dependencies");
        var entries = !Directory.Exists(folder) ? [] : Directory.GetFiles(folder, "*.cmake")
            .Where(f => !Path.GetFileName(f).Equals("order.cmake", StringComparison.OrdinalIgnoreCase))
            .Select(f => new CatalogEntry(Path.GetFileNameWithoutExtension(f), TemplateProject.ReadDescription(f), f))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (entries, error);
    }
}
