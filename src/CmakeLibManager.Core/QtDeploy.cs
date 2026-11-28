using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>
/// Copies the Qt DLLs and plugins each built exe needs next to it (windeployqt), so exes run straight from build/&lt;Config&gt;.
/// The template's POST_BUILD deploy runs only for the first exe of an output folder (siblings would overwrite the same DLLs
/// in parallel), so a sibling that needs more Qt modules (e.g. a test exe using Widgets) misses them. Here the exes go one
/// after another; windeployqt copies only what is missing or older.
/// </summary>
public static class QtDeploy
{
    static readonly Regex ExeRx = new(@"^build (?<exe>(?:\$.|[^$:\s])+\.exe): \w*EXECUTABLE_LINKER", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>The Qt install the build uses (C:/Qt/5.15.2/msvc2019_64), from Qt5Core_DIR / Qt6Core_DIR = &lt;prefix&gt;/lib/cmake/Qt5Core.</summary>
    public static string? QtPrefix(string cmakeCache)
    {
        if (!File.Exists(cmakeCache)) return null;
        var cache = TemplateProject.ReadCMakeCache(cmakeCache);
        var dir = new[] { "Qt6Core_DIR", "Qt5Core_DIR", "Qt6_DIR", "Qt5_DIR" }.Select(k => cache.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        if (dir == null) return null;
        var prefix = Path.GetFullPath(Path.Combine(dir, "../../.."));   // all four are <prefix>/lib/cmake/<package>
        return Directory.Exists(Path.Combine(prefix, "bin")) ? prefix : null;
    }

    /// <summary>
    /// Deploys Qt next to every exe the active build links (or only <paramref name="exes"/>). Returns one line per exe, or one
    /// line saying why nothing was done (no build, no Qt, QT_DEPLOY OFF).
    /// </summary>
    public static async Task<List<string>> RunAsync(TemplateProject p, IEnumerable<string>? exes = null, CancellationToken ct = default)
    {
        var buildNinja = p.BuildDir == null ? "" : Path.Combine(p.BuildDir, "build.ninja");
        if (!File.Exists(buildNinja)) return ["Qt deploy: no Ninja build of the active preset yet"];
        var cacheFile = Path.Combine(p.BuildDir!, "CMakeCache.txt");
        var cache = TemplateProject.ReadCMakeCache(cacheFile);
        if (cache.TryGetValue("QT_DEPLOY", out var on) && on.ToUpperInvariant() is "OFF" or "0" or "FALSE" or "NO")
            return ["Qt deploy: skipped, QT_DEPLOY is OFF"];
        var windeployqt = QtPrefix(cacheFile) is { } qt ? Path.Combine(qt, "bin", "windeployqt.exe") : null;
        if (windeployqt == null || !File.Exists(windeployqt)) return ["Qt deploy: skipped, the build uses no Qt (or its windeployqt.exe is missing)"];

        exes ??= ExeRx.Matches(await File.ReadAllTextAsync(buildNinja, ct))
            .Select(m => Path.GetFullPath(Path.Combine(p.BuildDir!, BuildImpact.Unescape(m.Groups["exe"].Value))));
        var lines = new List<string>();
        foreach (var exe in exes.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists))
        {
            // The template's flags (cmake/utility.cmake), minus --force: only missing or older files are copied.
            var r = await Git.ExecAsync(windeployqt, ["--no-compiler-runtime", "--translations", "de,en", "--no-system-d3d-compiler",
                "--no-opengl-sw", "--pdb", "--qmldir", p.Root, exe], workDir: Path.GetDirectoryName(exe), timeout: TimeSpan.FromMinutes(2), ct: ct);
            var name = Path.GetFileName(exe);
            if (r.Ok)
            {
                var copied = r.Out.Split('\n').Count(l => l.StartsWith("Updating ", StringComparison.Ordinal));
                lines.Add($"Qt deploy {name}: {(copied == 0 ? "up to date" : $"copied {copied} file{(copied == 1 ? "" : "s")}")}");
            }
            else if (!(r.Out + r.Err).Contains("does not seem to be a Qt executable"))
                lines.Add($"Qt deploy {name}: windeployqt failed: {(r.Err.Length > 0 ? r.Err : r.Out).Split('\n').LastOrDefault()?.Trim()}");
        }
        return lines;
    }
}
