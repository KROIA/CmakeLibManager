using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace CmakeLibManager.Core;

/// <summary>
/// The running Visual Studio that has the project open, through its automation object (DTE) in the Running Object Table:
/// open a file at a line, run Build All and read the Error List. No extension needed; Windows only.
/// </summary>
public static class VisualStudio
{
    const int ErrorLevelHigh = 4, ErrorLevelMedium = 2;   // vsBuildErrorLevel: error, warning

    /// <summary>True when VS's open folder (or a solution in it) is the project at <paramref name="root"/>.</summary>
    public static bool Belongs(string root, string solution)
    {
        if (solution == "") return false;
        var s = Path.TrimEndingDirectorySeparator(Path.GetFullPath(solution));
        return s.Equals(root, StringComparison.OrdinalIgnoreCase) || s.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Opens <paramref name="file"/> (relative to the project root) in the VS that has the project open, at <paramref name="line"/> when > 0.</summary>
    public static string Open(TemplateProject p, string file, int line = 0)
    {
        var path = Path.GetFullPath(file, p.Root);
        if (!File.Exists(path)) throw new FileNotFoundException($"{path} does not exist.");
        var dte = Find(p);
        Call(() =>
        {
            dte.ItemOperations.OpenFile(path, "{00000000-0000-0000-0000-000000000000}");   // vsViewKindPrimary
            if (line > 0) dte.ActiveDocument.Selection.GotoLine(line, false);
            return 0;
        });
        return $"Opened {path}{(line > 0 ? $" at line {line}" : "")} in Visual Studio.";
    }

    /// <summary>Build All (Ctrl+Shift+B) in the VS that has the project open; waits for it and returns the Error List's errors.</summary>
    public static async Task<string> BuildAsync(TemplateProject p, CancellationToken ct = default)
    {
        var dte = Find(p);
        // Build.Cancel is enabled exactly while VS builds; BuildState 2 = in progress (solution builds).
        bool Running() => Call(() => (bool)dte.Commands.Item("Build.Cancel").IsAvailable || (int)dte.Solution.SolutionBuild.BuildState == 2);
        if (Running()) return "Visual Studio is already building. Try again when it is done.";
        if (!Call(() => (bool)dte.Commands.Item("Build.BuildAll").IsAvailable))
            return "Visual Studio can't build right now: Build All is disabled (CMake may still be generating, see its Output window). Try again shortly.";
        var stale = UnitTests.StaleExes(p);
        var log = Path.Combine(p.BuildDir ?? p.Root, ".ninja_log");   // ninja writes it whenever it runs a step
        var triggered = DateTime.UtcNow;
        bool Ran() => File.GetLastWriteTimeUtc(log) > triggered;
        Call(() => { dte.ExecuteCommand("Build.BuildAll", ""); return 0; });

        // ponytail: polls every 0.5 s; a build that starts and ends between two polls counts as "no build seen", which the
        // exe times and .ninja_log then catch. Out-of-date exes get 2 min for the build to start: VS may re-run CMake first.
        var wait = TimeSpan.FromSeconds(stale.Count > 0 ? 120 : 15);
        var start = DateTime.UtcNow;
        var seen = false;
        while (true)
        {
            await Task.Delay(500, ct);
            var running = Running();
            seen |= running;
            if (!running && (seen || DateTime.UtcNow - start > wait || (stale.Count > 0 && UnitTests.StaleExes(p).Count == 0))) break;
        }

        var where = $"Visual Studio ({Call(() => (string)dte.Solution.FullName)}, preset {p.ActivePreset ?? "?"})";
        stale = UnitTests.StaleExes(p);
        if (!seen && !Ran() && stale.Count > 0)
            throw new InvalidOperationException($"Build All did not start a build in {where} within {wait.TotalSeconds:0} s: "
                + $"{string.Join(", ", stale)} {(stale.Count == 1 ? "is" : "are")} still older than {(stale.Count == 1 ? "its" : "their")} sources. "
                + "VS may be busy (CMake generation, a modal dialog): check it, or ask the user to press Ctrl+Shift+B.");

        var (errors, warnings, errorsHidden) = Call(() => ReadErrorList((object)dte));
        var head = (seen ? "Build finished" : "Visual Studio showed no running build (the exes were up to date)")
            + $" in {where}: {errors.Count} error{(errors.Count == 1 ? "" : "s")}, {warnings} warning{(warnings == 1 ? "" : "s")} in the Error List."
            + (errorsHidden ? " The Error List's Errors filter is off, so errors are not counted: turn it on in Visual Studio." : "");
        if (errors.Count > 0) return head + "\n" + string.Join("\n", errors);
        if (errorsHidden) return head;
        if (stale.Count > 0)
            head += $"\nWarning: {string.Join(", ", stale)} {(stale.Count == 1 ? "is" : "are")} still older than {(stale.Count == 1 ? "its" : "their")} sources after the build"
                + " (a failed or partial build, or a source no target uses).";
        // Built: copy the Qt DLLs the template's POST_BUILD deploy missed, so every exe runs from the build folder.
        return head + "\n" + string.Join("\n", await QtDeploy.RunAsync(p, ct: ct));
    }

    /// <summary>
    /// The Error List hangs off DTE2, which only early binding reaches (DTE's IDispatch knows only DTE members, and ErrorItems
    /// has no type info dynamic can use): calls go through VS's own interop assembly next to devenv.exe. It lists what the
    /// Error List's filters show.
    /// </summary>
    static (List<string> Errors, int Warnings, bool ErrorsHidden) ReadErrorList(object dte)
    {
        var envDte80 = Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName((string)((dynamic)dte).FullName)!, "PublicAssemblies", "envdte80.dll"));
        object Get(object o, string type, string method, params object[] args) =>
            envDte80.GetType("EnvDTE80." + type)!.GetMethod(method)!.Invoke(o, BindingFlags.DoNotWrapExceptions, null, args, null)!;

        var errorList = Get(Get(dte, "DTE2", "get_ToolWindows"), "ToolWindows", "get_ErrorList");
        var items = Get(errorList, "ErrorList", "get_ErrorItems");
        var errors = new List<string>();
        var warnings = 0;
        for (int i = 1, n = (int)Get(items, "ErrorItems", "get_Count"); i <= n; i++)
        {
            var e = Get(items, "ErrorItems", "Item", i);
            var level = Convert.ToInt32(Get(e, "ErrorItem", "get_ErrorLevel"));
            if (level == ErrorLevelMedium) warnings++;
            else if (level == ErrorLevelHigh && errors.Count < 50)
                errors.Add($"{Get(e, "ErrorItem", "get_FileName")}({Get(e, "ErrorItem", "get_Line")}): {Get(e, "ErrorItem", "get_Description")}");
        }
        return (errors, warnings, !(bool)Get(errorList, "ErrorList", "get_ShowErrors"));
    }

    static dynamic Find(TemplateProject p)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Visual Studio automation needs Windows.");
        Marshal.ThrowExceptionForHR(GetRunningObjectTable(0, out var rot));
        Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var ctx));
        rot.EnumRunning(out var monikers);
        var m = new IMoniker[1];
        while (monikers.Next(1, m, IntPtr.Zero) == 0)
        {
            m[0].GetDisplayName(ctx, null, out var name);
            if (!name.StartsWith("!VisualStudio.DTE.", StringComparison.Ordinal)) continue;   // one per running VS: !VisualStudio.DTE.17.0:<pid>
            rot.GetObject(m[0], out var o);
            dynamic dte = o;
            try { if (Belongs(p.Root, Call(() => (string)dte.Solution.FullName))) return dte; }
            catch (InvalidOperationException) { /* a VS that is starting or closing */ }
        }
        throw new InvalidOperationException($"No running Visual Studio has {p.Root} open (File > Open > Folder).");
    }

    /// <summary>
    /// VS rejects automation calls while it is busy (RPC_E_CALL_REJECTED, RPC_E_SERVERCALL_RETRYLATER): retry for up to 10 s.
    /// Any other failure (COM, late binding, a missing assembly) becomes an InvalidOperationException, which CLI and MCP show.
    /// </summary>
    static T Call<T>(Func<T> f)
    {
        for (var i = 0; ; i++)
            try { return f(); }
            catch (COMException e) when (i < 40 && (uint)e.HResult is 0x80010001 or 0x8001010A) { Thread.Sleep(250); }
            catch (Exception e) when (e is not InvalidOperationException)
            {
                throw new InvalidOperationException($"Visual Studio automation failed: {e.Message} ({e.GetType().Name}, 0x{e.HResult:X8})", e);
            }
    }

    [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable rot);
    [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx ctx);
}
