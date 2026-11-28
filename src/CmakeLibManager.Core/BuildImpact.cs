using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>
/// What the next build recompiles when files change, from Ninja's records of the last build:
/// build.ninja (object file &lt;- its source) and `ninja -t deps` (object file &lt;- every header it included).
/// Exact for files that were built before; targets that link a recompiled target also relink.
/// </summary>
public sealed class BuildImpact
{
    readonly Dictionary<string, HashSet<string>> objectsByFile = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the active build is not a Ninja build or was never built.</summary>
    public static async Task<BuildImpact?> LoadAsync(TemplateProject p)
    {
        if (p.BuildDir == null || !p.CMakeCache.TryGetValue("CMAKE_MAKE_PROGRAM", out var ninja)
            || !Path.GetFileNameWithoutExtension(ninja).Equals("ninja", StringComparison.OrdinalIgnoreCase)) return null;
        var buildNinja = Path.Combine(p.BuildDir, "build.ninja");
        if (!File.Exists(buildNinja)) return null;
        // -n (dry run): never opens Ninja's logs for writing, which could compact them under a build VS is running.
        var deps = await Git.ExecAsync(ninja, ["-n", "-C", p.BuildDir, "-t", "deps"]);
        return deps.Ok ? Parse(p.BuildDir, await File.ReadAllTextAsync(buildNinja), deps.Out) : null;
    }

    public static BuildImpact Parse(string buildDir, string buildNinja, string ninjaDeps)
    {
        var impact = new BuildImpact();
        string Full(string path) => Path.GetFullPath(Path.Combine(buildDir, path.Trim()));
        void Add(string file, string obj)
        {
            if (!impact.objectsByFile.TryGetValue(file, out var set)) impact.objectsByFile[file] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(obj);
        }

        // build <object>: CXX_COMPILER__<target>_<config> <source> || ...   ("$ " and "$:" escape spaces and colons)
        foreach (Match m in Regex.Matches(buildNinja, @"^build (?<out>(?:\$.|[^$:\s])+): \w*COMPILER\w* (?<in>(?:\$.|[^$\s|])+)", RegexOptions.Multiline))
            Add(Full(Unescape(m.Groups["in"].Value)), Full(Unescape(m.Groups["out"].Value)));

        // <object>: #deps 3, deps mtime ... (VALID)   followed by one indented header per line
        string? current = null;
        foreach (var line in ninjaDeps.Split('\n'))
        {
            if (line.Length == 0) continue;
            if (!char.IsWhiteSpace(line[0])) current = line.Contains(": #deps") ? Full(line[..line.IndexOf(": #deps", StringComparison.Ordinal)]) : null;
            else if (current != null && line.Trim().Length > 0) Add(Full(line), current);
        }
        return impact;
    }

    internal static string Unescape(string ninjaPath) => Regex.Replace(ninjaPath, @"\$(.)", "$1");

    /// <summary>Object files to recompile per target (CMakeFiles/&lt;target&gt;.dir), most first.</summary>
    public List<(string Target, int Files)> Targets(IEnumerable<string> changedFiles)
    {
        var objects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in changedFiles)
            if (objectsByFile.TryGetValue(Path.GetFullPath(f), out var set)) objects.UnionWith(set);
        // Only compiled objects: Qt's AUTOMOC steps (<target>_autogen/timestamp) also record headers, but they only re-run moc.
        return objects
            .Select(o => Regex.Match(o, @"[\\/]CMakeFiles[\\/](?<t>[^\\/]+)\.dir[\\/]"))
            .Where(m => m.Success)
            .GroupBy(m => m.Groups["t"].Value)
            .Select(g => (g.Key, g.Count()))
            .OrderByDescending(t => t.Item2).ThenBy(t => t.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>"38 files to recompile: MyLib 30, OtherLib 8" (CLI, MCP and VS use the same text).</summary>
    public string Describe(IEnumerable<string> changedFiles)
    {
        var targets = Targets(changedFiles);
        var total = targets.Sum(t => t.Files);
        return total == 0 ? "nothing to recompile (no compiled file of the last build is or includes a changed file)"
            : $"{total} file{(total == 1 ? "" : "s")} to recompile: " + string.Join(", ", targets.Select(t => $"{t.Target} {t.Files}"));
    }
}
