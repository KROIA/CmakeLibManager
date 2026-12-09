using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>
/// Builds the active preset's build folder without Visual Studio running: `cmake --build` with the cmake, ninja and MSVC
/// that VS configured it with (CMakeCache.txt), in the environment of VS's VsDevCmd.bat for that compiler. Needs a build
/// folder VS has configured once; a changed CMakeLists.txt re-runs the configure step by itself, as in VS.
/// </summary>
public static class CmakeBuild
{
    static readonly Regex ErrorRx = new(@"(\berror [A-Z]+\d+:|\bfatal error\b|: error:|^FAILED: )", RegexOptions.IgnoreCase);
    // <VS>\VC\Tools\MSVC\<ver>\bin\Host<host>\<target>\cl.exe
    static readonly Regex ClRx = new(@"^(?<vs>.+)[\\/]VC[\\/]Tools[\\/]MSVC[\\/](?<ver>[^\\/]+)[\\/]bin[\\/]Host(?<host>[^\\/]+)[\\/](?<target>[^\\/]+)[\\/]cl\.exe$", RegexOptions.IgnoreCase);

    public static async Task<string> BuildAsync(TemplateProject p, CancellationToken ct = default)
    {
        var cacheFile = p.BuildDir == null ? "" : Path.Combine(p.BuildDir, "CMakeCache.txt");
        if (!File.Exists(cacheFile))
            throw new InvalidOperationException("No configured build folder: open the project in Visual Studio once so it configures the preset.");
        var cache = TemplateProject.ReadCMakeCache(cacheFile);
        var cmake = cache.GetValueOrDefault("CMAKE_COMMAND") is { Length: > 0 } c && File.Exists(c) ? c : "cmake";
        var env = await MsvcEnvAsync(cache.GetValueOrDefault("CMAKE_CXX_COMPILER") ?? "", ct);

        var r = await Git.ExecAsync(cmake, ["--build", p.BuildDir!], workDir: p.BuildDir, env: env, ct: ct);
        var output = (r.Out + "\n" + r.Err).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        var errors = output.Where(l => ErrorRx.IsMatch(l)).Distinct().Take(50).ToList();
        var stale = await UnitTests.StaleExesAsync(p);
        var head = $"{(r.Ok ? "Build finished" : "Build failed")} with cmake --build (no Visual Studio has the project open; preset {p.ActivePreset ?? "?"}, {p.BuildDir}): "
            + $"{errors.Count} error line{(errors.Count == 1 ? "" : "s")}.";
        if (!r.Ok || stale.Count > 0)
            return head
                + (stale.Count > 0 ? $"\n{string.Join(", ", stale)} {(stale.Count == 1 ? "is" : "are")} still older than {(stale.Count == 1 ? "its" : "their")} sources after the build." : "")
                + (errors.Count > 0 ? "\nErrors:\n" + string.Join("\n", errors) : "")
                + "\nBuild output (end):\n" + string.Join("\n", output.TakeLast(50));
        return head + "\n" + string.Join("\n", await QtDeploy.RunAsync(p, ct: ct));
    }

    /// <summary>The environment VsDevCmd.bat sets up for the compiler the build was configured with (INCLUDE, LIB, PATH, ...).</summary>
    static async Task<Dictionary<string, string>> MsvcEnvAsync(string compiler, CancellationToken ct)
    {
        var m = ClRx.Match(compiler);
        if (!m.Success) throw new InvalidOperationException($"The build's compiler is not an MSVC of Visual Studio ({compiler}); build it in Visual Studio.");
        var devCmd = Path.Combine(m.Groups["vs"].Value, "Common7", "Tools", "VsDevCmd.bat");
        if (!File.Exists(devCmd)) throw new InvalidOperationException($"{devCmd} not found: the Visual Studio this build was configured with is gone.");
        var r = await Git.ExecAsync("cmd.exe", ["/d", "/c", "call", devCmd, "-no_logo", $"-arch={m.Groups["target"].Value}",
            $"-host_arch={m.Groups["host"].Value}", $"-vcvars_ver={m.Groups["ver"].Value}", "&&", "set"], timeout: TimeSpan.FromMinutes(1), ct: ct);
        var env = r.Out.Split('\n').Select(l => l.TrimEnd('\r').Split('=', 2)).Where(kv => kv.Length == 2 && kv[0].Length > 0)
            .ToDictionary(kv => kv[0], kv => kv[1], StringComparer.OrdinalIgnoreCase);
        if (!r.Ok || !env.ContainsKey("INCLUDE"))
            throw new InvalidOperationException($"VsDevCmd.bat failed: {(r.Out + r.Err).Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim()}");
        return env;
    }
}
