using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

public enum TestOutcome { Passed, Failed, Crashed, TimedOut, NotBuilt }

/// <summary>
/// One unit test exe's run. Its exit code is no shell status: the template's test mains end with
/// `return results.getSuccess();`, so 1 = all passed and 0 = a test failed. <see cref="Outcome"/> is the verdict.
/// </summary>
public sealed record TestRun(string Name, string Exe, TestOutcome Outcome, string Exit, int Passed, int Failed,
    IReadOnlyList<string> Failures, IReadOnlyList<string> Notes, string Output, TimeSpan Duration)
{
    public string OutcomeText => UnitTests.Text(Outcome);
}

/// <summary>Runs the unit test exes (unittests/*) of the active build and judges each by the UnitTest library's result line.</summary>
public static class UnitTests
{
    /// <summary>Goes with every result: a raw exit code of 1 is otherwise read as a failure.</summary>
    public const string ExitCodes = "These test exes return exit code 1 when all their tests PASSED and 0 when a test FAILED "
        + "(main returns results.getSuccess()). Exit code 1 means success here, not an error.";

    public static string Text(TestOutcome o) => o switch
    {
        TestOutcome.Passed => "PASSED",
        TestOutcome.Failed => "FAILED",
        TestOutcome.Crashed => "CRASHED",
        TestOutcome.TimedOut => "TIMED OUT",
        _ => "NOT BUILT",
    };

    /// <summary>"RESULT: ALL TESTS PASSED (...)" or "RESULT: TESTS FAILED (MyLibTest FAILED; ...)": the first line of every report.</summary>
    public static string Headline(IReadOnlyList<TestRun> runs)
    {
        var bad = runs.Where(r => r.Outcome != TestOutcome.Passed).ToList();
        var counts = $"{runs.Sum(r => r.Passed)} tests passed, {runs.Sum(r => r.Failed)} failed";
        return bad.Count == 0
            ? $"RESULT: ALL TESTS PASSED ({runs.Count} test exe{(runs.Count == 1 ? "" : "s")}, {counts})"
            : $"RESULT: TESTS FAILED ({string.Join(", ", bad.Select(r => $"{r.Name} {r.OutcomeText}"))}; {counts})";
    }

    /// <summary>The report the CLI prints.</summary>
    public static string Describe(IReadOnlyList<TestRun> runs)
    {
        var sb = new StringBuilder(Headline(runs)).Append("\n\n");
        var w = runs.Max(r => r.Name.Length) + 2;
        foreach (var r in runs)
        {
            var detail = r.Outcome is TestOutcome.Passed or TestOutcome.Failed ? $"{r.Passed} passed, {r.Failed} failed" : r.Exit;
            sb.Append($"  {r.OutcomeText,-10} {r.Name.PadRight(w)}{detail}{(r.Duration > TimeSpan.Zero ? $"   {r.Duration.TotalSeconds:0.0} s" : "")}\n");
            sb.Append($"      {r.Exe}\n");
            foreach (var f in r.Failures) sb.Append($"      {f}\n");
            foreach (var n in r.Notes) sb.Append($"      note: {n}\n");
        }
        return sb.Append('\n').Append(ExitCodes).ToString();
    }

    // build <exe>: CXX_EXECUTABLE_LINKER__<target>_<config> unittests\<folder>\CMakeFiles\...   (only the project's own unittests/)
    static readonly Regex LinkRx = new(@"^build (?<exe>(?:\$.|[^$:\s])+\.exe): \w*EXECUTABLE_LINKER\w* (?<dir>unittests[\\/][^\\/\s]+)[\\/]", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>The unit test exes the build links, from its build.ninja: name (exe file name), full path, source folder (unittests/X).</summary>
    public static List<(string Name, string Exe, string Folder)> Find(string buildDir, string buildNinja) =>
        LinkRx.Matches(buildNinja)
            .Select(m => (Exe: Path.GetFullPath(Path.Combine(buildDir, BuildImpact.Unescape(m.Groups["exe"].Value))), Folder: m.Groups["dir"].Value.Replace('\\', '/')))
            .DistinctBy(t => t.Exe, StringComparer.OrdinalIgnoreCase)
            .Select(t => (Path.GetFileNameWithoutExtension(t.Exe), t.Exe, t.Folder))
            .OrderBy(t => t.Item1, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // Same link lines, for every exe of the project's own examples/ and unittests/.
    static readonly Regex ProjectExeRx = new(@"^build (?<exe>(?:\$.|[^$:\s])+\.exe): \w*EXECUTABLE_LINKER\w* (?<dir>(?:examples|unittests)[\\/][^\\/\s]+)[\\/]", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    /// <summary>The project's own exes (examples/, unittests/) the active build links: full path, source folder.</summary>
    public static List<(string Exe, string Dir)> ProjectExes(TemplateProject p)
    {
        var buildNinja = p.BuildDir == null ? "" : Path.Combine(p.BuildDir, "build.ninja");
        if (!File.Exists(buildNinja)) return [];
        return ProjectExeRx.Matches(File.ReadAllText(buildNinja))
            .Select(m => (Path.GetFullPath(Path.Combine(p.BuildDir!, BuildImpact.Unescape(m.Groups["exe"].Value))), m.Groups["dir"].Value))
            .DistinctBy(t => t.Item1, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>File names of the project's exes (examples/, unittests/) that are missing or older than core/ or their own folder.</summary>
    public static List<string> StaleExes(TemplateProject p) =>
        ProjectExes(p).Where(t => !File.Exists(t.Exe) || Stale(t.Exe, Path.Combine(p.Root, "core"), Path.Combine(p.Root, t.Dir)))
            .Select(t => Path.GetFileName(t.Exe)).ToList();

    static readonly HashSet<string> SourceTypes = new(StringComparer.OrdinalIgnoreCase) { ".h", ".hpp", ".c", ".cc", ".cpp", ".cxx", ".ui", ".qrc", ".txt", ".cmake" };

    // ponytail: file times of the library (core/) and the test's folder. Not `ninja -n`: the template's CONFIGURE_DEPENDS globs
    // make every dry run "re-run CMake" first. Misses moved dependency clones; status shows those.
    static bool Stale(string exe, params string[] dirs)
    {
        var built = File.GetLastWriteTimeUtc(exe);
        return dirs.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Any(f => SourceTypes.Contains(Path.GetExtension(f)) && File.GetLastWriteTimeUtc(f) > built);
    }

    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);

    /// <summary>Runs every unit test exe of the active build (or the one named), one after another.</summary>
    public static async Task<List<TestRun>> RunAsync(TemplateProject p, string? name, TimeSpan timeout, CancellationToken ct = default)
    {
        var buildNinja = p.BuildDir == null ? "" : Path.Combine(p.BuildDir, "build.ninja");
        if (!File.Exists(buildNinja))
            throw new InvalidOperationException($"{p.LibraryName} has no Ninja build of the active preset ({p.ActivePreset ?? "?"}) yet: build it first.");
        var all = Find(p.BuildDir!, await File.ReadAllTextAsync(buildNinja, ct));
        if (all.Count == 0)
            throw new InvalidOperationException($"The active build ({Path.GetFileName(p.BuildDir)}) has no unit test exes: no unittests/ folder, or COMPILE_UNITTESTS is OFF.");
        var chosen = string.IsNullOrEmpty(name) ? all : all.Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (chosen.Count == 0) throw new InvalidOperationException($"no unit test exe '{name}'. Known: {string.Join(", ", all.Select(t => t.Name))}");

        // No "has stopped working" or "DLL not found" dialogs (the test exes inherit the error mode): the run reports them instead.
        // ponytail: debug CRT assertion dialogs still appear; the timeout ends those runs.
        SetErrorMode(0x8003);   // SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX
        var qt = QtDeploy.QtPrefix(Path.Combine(p.BuildDir!, "CMakeCache.txt"));
        var runs = new List<TestRun>();
        foreach (var (n, exe, folder) in chosen)
        {
            var deploy = await QtDeploy.RunAsync(p, [exe], ct);   // copies Qt DLLs the template's deploy missed
            var run = await RunOneAsync(n, exe, timeout, File.Exists(exe) && Stale(exe, Path.Combine(p.Root, "core"), Path.Combine(p.Root, folder)), ct, qt);
            runs.Add(run with { Notes = [.. run.Notes, .. deploy.Where(l => l.Contains("failed"))] });
        }
        return runs;
    }

    /// <summary>
    /// Runs one test exe in its own folder and judges it. Qt's bin folder goes on PATH after the exe's folder (Windows looks
    /// there first), so DLLs windeployqt didn't copy next to it still load, and its plugins folder on QT_PLUGIN_PATH.
    /// </summary>
    public static async Task<TestRun> RunOneAsync(string name, string exe, TimeSpan timeout, bool stale = false, CancellationToken ct = default, string? qtPrefix = null)
    {
        if (!File.Exists(exe)) return new(name, exe, TestOutcome.NotBuilt, "", 0, 0, [], ["not built yet: build first (build_in_vs / clm build)"], "", TimeSpan.Zero);
        var watch = Stopwatch.StartNew();
        var env = qtPrefix == null ? null : new Dictionary<string, string>
        {
            ["PATH"] = Path.Combine(qtPrefix, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["QT_PLUGIN_PATH"] = Path.Combine(qtPrefix, "plugins"),
        };
        var r = await Git.ExecAsync(exe, [], workDir: Path.GetDirectoryName(exe), timeout: timeout, ct: ct, env: env);
        var (result, passed, failed, failures) = Parse(r.Out);
        var (outcome, exit, note) = Judge(r.ExitCode, r.TimedOut, result, timeout);
        var notes = new List<string>();
        if (note != null) notes.Add(note);
        if (stale) notes.Add("the exe is older than its sources: this is the result of the last build, not of the current code. Build first (build_in_vs / clm build)");
        return new(name, exe, outcome, exit, passed, failed, failures, notes, r.Out + (r.Err.Length > 0 ? "\n--- stderr\n" + r.Err : ""), watch.Elapsed);
    }

    /// <summary>
    /// The verdict. The UnitTest library's last line ` | "All Tests" Testresult: PASS|FAIL` decides; without it the exit code
    /// (1 = passed, 0 = failed). Any other exit code is a crash.
    /// </summary>
    public static (TestOutcome Outcome, string Exit, string? Note) Judge(int exitCode, bool timedOut, bool? resultLine, TimeSpan timeout)
    {
        if (timedOut) return (TestOutcome.TimedOut, "", $"killed after {timeout.TotalSeconds:0} s: a test hangs or waits (network, input, or a dialog such as a debug assertion)");
        var exit = ExitText(exitCode);
        if (exitCode is not (0 or 1))
            return (TestOutcome.Crashed, exit, resultLine == true ? "all tests had passed: it crashed afterwards (e.g. while shutting down)" : null);
        if (resultLine == null)
            return (exitCode == 1 ? TestOutcome.Passed : TestOutcome.Failed, exit, "no \"All Tests\" result line in its output: judged by the exit code alone");
        return (resultLine.Value ? TestOutcome.Passed : TestOutcome.Failed, exit,
            (exitCode == 1) != resultLine.Value ? $"its exit code says {(exitCode == 1 ? "passed" : "failed")}; the result line wins" : null);
    }

    static string ExitText(int code) => code switch
    {
        1 => "exit 1 (= PASSED)",
        0 => "exit 0 (= FAILED)",
        _ => $"exit {(code is >= 0 and < 256 ? code.ToString() : $"0x{(uint)code:X8}")}" + (Crashes.TryGetValue((uint)code, out var what) ? $" ({what})" : ""),
    };

    static readonly Dictionary<uint, string> Crashes = new()
    {
        [3] = "abort() was called, e.g. a failed assert or qFatal",
        [0xC0000005] = "access violation",
        [0xC0000135] = "a DLL was not found: Qt not deployed next to the exe? (QT_DEPLOY)",
        [0xC000007B] = "a DLL of the wrong architecture",
        [0xC00000FD] = "stack overflow",
        [0xC0000094] = "integer division by zero",
        [0xC0000374] = "heap corruption",
        [0xC0000409] = "fail fast / buffer overrun, also abort() in newer runtimes",
        [0x80000003] = "breakpoint, e.g. a debug assertion",
        [0xE06D7363] = "unhandled C++ exception",
    };

    //  +-All Tests: PASS               a node; " | " per depth: 0 = All Tests, 1 = test class, deeper = test functions / sub tests
    //  |  | Line [42]: message FAIL    an assertion of the node one level up (a message may span lines; the state ends the last)
    //  | "All Tests" Testresult: PASS  the overall result
    static readonly Regex NodeRx = new(@"^(?<bars>(?: \| )*) \+-(?<name>.*): (?<r>PASS|FAIL)\s*$");
    static readonly Regex EndRx = new(@"^(?<bars>(?: \| )*) \| ""(?<name>.*)"" Testresult: (?<r>PASS|FAIL)\s*$");
    static readonly Regex AssertRx = new(@"^(?<bars>(?: \| )+) Line \[(?<line>\d+)\]: (?<msg>.*?)\s*$");

    /// <summary>The overall result (null: no result line), passed and failed tests (leaf nodes), and the failures.</summary>
    public static (bool? Result, int Passed, int Failed, List<string> Failures) Parse(string output)
    {
        bool? result = null;
        var names = new List<string>();   // current path, by depth
        var nodes = new List<(int Depth, bool Pass, string Path)>();
        var failures = new List<string>();
        var failedPaths = new HashSet<string>();
        (string Path, string Text)? open = null;   // assertion whose state has not come yet
        string PathAt(int depth) => string.Join(" > ", names.Take(depth + 1).Skip(1));
        void Close(string text, string state)
        {
            if (state == "FAIL" && open != null) { failures.Add($"{open.Value.Path}: {text}"); failedPaths.Add(open.Value.Path); }
            open = null;
        }

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (EndRx.Match(line) is { Success: true } end)
            {
                if (end.Groups["bars"].Length == 0 && end.Groups["name"].Value == "All Tests") result = end.Groups["r"].Value == "PASS";
                open = null;
                continue;
            }
            if (NodeRx.Match(line) is { Success: true } node)
            {
                var depth = node.Groups["bars"].Length / 3;
                if (names.Count > depth) names.RemoveRange(depth, names.Count - depth);
                while (names.Count < depth) names.Add("?");
                names.Add(node.Groups["name"].Value);
                nodes.Add((depth, node.Groups["r"].Value == "PASS", PathAt(depth)));
                open = null;
                continue;
            }
            string? body = null;
            if (AssertRx.Match(line) is { Success: true } assert)
            {
                open = (PathAt(assert.Groups["bars"].Length / 3 - 1), $"Line [{assert.Groups["line"].Value}]: ");
                body = assert.Groups["msg"].Value;
            }
            else if (open != null) body = Regex.Replace(line, @"^(?: \| )*\s*", "").TrimEnd();   // continuation: bars, then spaces under "Line [N]: "
            if (body == null || open == null) continue;
            var state = Regex.Match(body, @"\s?\b(PASS|FAIL)$");
            var text = open.Value.Text + (state.Success ? body[..state.Index] : body);
            if (state.Success) Close(text.TrimEnd(), state.Groups[1].Value);
            else open = (open.Value.Path, text + " ");
        }

        // Tests are the leaves below "All Tests"; a failed one without a failed assertion line (e.g. an exception) is listed by name.
        var leaves = nodes.Where((n, i) => n.Depth > 0 && (i == nodes.Count - 1 || nodes[i + 1].Depth <= n.Depth)).ToList();
        failures.AddRange(leaves.Where(n => !n.Pass && !failedPaths.Contains(n.Path)).Select(n => $"{n.Path}: FAIL"));
        // ponytail: first 30 failures; the output tail shows the rest.
        return (result, leaves.Count(n => n.Pass), leaves.Count(n => !n.Pass), failures.Take(30).ToList());
    }

    /// <summary>The last <paramref name="lines"/> lines of a run's output.</summary>
    public static string Tail(string output, int lines) => string.Join("\n", output.Split('\n').TakeLast(lines));
}
