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
    // Every build edge, output <- its explicit and implicit inputs (not order-only), plus object <- headers.
    readonly Dictionary<string, HashSet<string>> inputsByOutput = new(StringComparer.OrdinalIgnoreCase);
    string buildDir = "";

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
        var impact = new BuildImpact { buildDir = Path.GetFullPath(buildDir) };
        string Full(string path) => Path.GetFullPath(Path.Combine(buildDir, path.Trim()));
        void Input(string output, string input)
        {
            if (!impact.inputsByOutput.TryGetValue(output, out var set)) impact.inputsByOutput[output] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(input);
        }
        void Add(string file, string obj)
        {
            if (!impact.objectsByFile.TryGetValue(file, out var set)) impact.objectsByFile[file] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(obj);
            Input(obj, file);
        }

        // build <outputs> [| implicit outputs]: <rule> <inputs> [| implicit inputs] [|| order-only inputs]
        foreach (Match m in Regex.Matches(buildNinja.Replace("${cmake_ninja_workdir}", ""), @"^build (?<outs>(?:\$.|[^$:\r\n])+): \S+(?<ins>[^\r\n]*)", RegexOptions.Multiline))
        {
            var ins = Tokens(m.Groups["ins"].Value).TakeWhile(t => t != "||").Where(t => t != "|").Select(t => Full(Unescape(t))).ToList();
            foreach (var o in Tokens(m.Groups["outs"].Value).Where(t => t != "|"))
                foreach (var i in ins) Input(Full(Unescape(o)), i);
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
    static IEnumerable<string> Tokens(string ninjaList) => Regex.Matches(ninjaList, @"(?:\$.|[^$\s])+").Select(t => t.Value);

    static readonly HashSet<string> SourceTypes = new(StringComparer.OrdinalIgnoreCase) { ".h", ".hpp", ".hxx", ".inl", ".c", ".cc", ".cpp", ".cxx", ".ui", ".qrc" };

    /// <summary>
    /// True when a source or header the output is built from, through its objects and the libraries it links, is newer than
    /// the output: the last build did not include the current code. Only files of this output count, not its neighbours.
    /// ponytail: file times, not `ninja -n` (the template's CONFIGURE_DEPENDS globs make every dry run re-run CMake first).
    /// Files the build dir generates are skipped; CMakeLists edits only re-run CMake.
    /// </summary>
    public bool Stale(string output)
    {
        var built = File.GetLastWriteTimeUtc(output);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var todo = new Stack<string>([Path.GetFullPath(output)]);
        while (todo.TryPop(out var f))
        {
            if (!seen.Add(f)) continue;
            if (inputsByOutput.TryGetValue(f, out var ins)) foreach (var i in ins) todo.Push(i);
            else if (SourceTypes.Contains(Path.GetExtension(f)) && !f.StartsWith(buildDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && File.GetLastWriteTimeUtc(f) > built) return true;
        }
        return false;
    }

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
