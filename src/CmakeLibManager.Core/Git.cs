using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CmakeLibManager.Core;

public sealed record GitResult(int ExitCode, string Out, string Err, bool TimedOut = false)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Runs git.exe: uses the user's credentials and config, works with any host.</summary>
public static class Git
{
    const int NotFound = -1;

    /// <summary>
    /// CMake's GIT_EXECUTABLE (set when a project is loaded): used when git is not on PATH, e.g. a machine where CMake found
    /// git outside PATH. ponytail: one per process, the first configured project's; fine while every project uses the same git.
    /// </summary>
    public static string? Fallback { get; set; }

    // quotepath=false: file names with umlauts come back as plain UTF-8, not "\303\244"-escaped.
    public static Task<GitResult> RunAsync(string repo, params string[] args) => RunWithInputAsync(repo, null, args);

    /// <summary>RunAsync with text for git's stdin (git credential fill).</summary>
    public static async Task<GitResult> RunWithInputAsync(string repo, string? input, params string[] args)
    {
        string[] all = ["-c", "core.quotepath=false", "-C", repo, .. args];
        var r = await ExecAsync("git", all, input);
        return r.ExitCode == NotFound && Fallback != null ? await ExecAsync(Fallback, all, input) : r;
    }

    /// <summary>
    /// Runs any tool (git, ninja, a test exe) the same way: own stdin, no window, output captured.
    /// After <paramref name="timeout"/> the process tree is killed (TimedOut, with the output so far).
    /// </summary>
    public static async Task<GitResult> ExecAsync(string exe, IEnumerable<string> args, string? input = null,
        string? workDir = null, TimeSpan? timeout = null, CancellationToken ct = default, IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir ?? "",
            // Own (empty) stdin: an inherited one is the MCP protocol pipe, and git blocks on it.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Never wait for a terminal credential prompt: VS and MCP run this without a terminal.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;

        Process p;
        try { p = Process.Start(psi)!; }
        catch (Win32Exception) { return new GitResult(NotFound, "", $"{exe} was not found"); }

        using (p)
        {
            if (input != null) await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout != null) limit.CancelAfter(timeout.Value);
            try { await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(CancellationToken.None);
                ct.ThrowIfCancellationRequested();
                return new GitResult(p.ExitCode, (await stdout).TrimEnd(), (await stderr).TrimEnd(), TimedOut: true);
            }
            return new GitResult(p.ExitCode, (await stdout).TrimEnd(), (await stderr).TrimEnd());
        }
    }
}
