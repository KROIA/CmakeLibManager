namespace CmakeLibManager.Core;

/// <summary>Another template project that uses this library, with its copy of it.</summary>
public sealed record Consumer(TemplateProject Project, Dependency Dependency)
{
    /// <summary>The dependency's state, or "not configured" when the consumer was never configured on this machine.</summary>
    public string StateText => Project.DependencyCacheDir == null ? "not configured" : Dependency.StateText;
}

public static class Consumers
{
    /// <summary>
    /// Template projects in the folders next to <paramref name="library"/> (or under <paramref name="searchRoot"/>) that use it,
    /// directly or through another dependency. Each one's clone is refreshed, so its State says whether it is behind.
    /// </summary>
    public static async Task<List<Consumer>> FindAsync(TemplateProject library, string? searchRoot = null, bool fetch = true)
    {
        searchRoot ??= Path.GetDirectoryName(library.Root)!;
        var found = new List<Consumer>();
        foreach (var dir in Directory.GetDirectories(searchRoot))
        {
            var cmakeLists = Path.Combine(dir, "CMakeLists.txt");
            if (Path.GetFullPath(dir).Equals(library.Root, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(cmakeLists) || !File.ReadAllText(cmakeLists).Contains("Template version:")) continue;
            var project = TemplateProject.Find(dir);
            if (project == null || !project.Root.Equals(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) continue;
            var dep = project.GetDependencies().FirstOrDefault(d => d.Name.Equals(library.LibraryName, StringComparison.OrdinalIgnoreCase));
            if (dep != null) found.Add(new Consumer(project, dep));
        }
        await Task.WhenAll(found.Select(c => c.Dependency.RefreshAsync(fetch)));
        return found.OrderBy(c => c.Project.LibraryName, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
