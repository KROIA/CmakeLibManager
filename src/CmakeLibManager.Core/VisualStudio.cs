using System.Diagnostics;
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

    /// <summary>
    /// Builds like Ctrl+Shift+B in the VS that has the project open (Build.BuildSolution: in Open Folder it builds the CMake
    /// project; Build.BuildAll is a different command that VS sometimes ignores), waits for the build to end and returns the
    /// Error List's errors. When something went wrong it adds the end of the Build output pane.
    /// Without a VS that has the project open it builds with cmake --build instead (<see cref="CmakeBuild"/>).
    /// </summary>
    public static async Task<string> BuildAsync(TemplateProject p, CancellationToken ct = default)
    {
        if (TryFind(p) is not { } found) return await CmakeBuild.BuildAsync(p, ct);
        dynamic dte = found;
        // Build.Cancel is enabled while VS builds and BuildState 2 = in progress, but neither reliably for CMake builds in
        // Open Folder: ninja/cmake processes started by this build and new file times count too.
        bool VsBuilding() => Call(() => (bool)dte.Commands.Item("Build.Cancel").IsAvailable || (int)dte.Solution.SolutionBuild.BuildState == 2);
        if (VsBuilding()) return "Visual Studio is already building. Try again when it is done.";
        if (!Call(() => (bool)dte.Commands.Item("Build.BuildSolution").IsAvailable))
            return "Visual Studio can't build right now: Build is disabled (CMake may still be generating, see its Output window). Try again shortly.";
        var stale = await UnitTests.StaleExesAsync(p);
        var outputs = UnitTests.ProjectExes(p).Select(t => t.Exe).Append(Path.Combine(p.BuildDir ?? p.Root, ".ninja_log")).ToList();
        var triggered = DateTime.Now;
        bool Building() => VsBuilding() || BuildProcessSince(triggered);
        bool Wrote() => outputs.Any(f => File.GetLastWriteTime(f) > triggered);
        Call(() => { dte.ExecuteCommand("Build.BuildSolution", ""); return 0; });

        // Out-of-date exes give VS 2 min to start (it may re-run CMake first); once started, the build may take as long as it
        // takes. ponytail: 0.5 s polls; a build that starts and ends between two polls is caught by the file times.
        var startLimit = TimeSpan.FromSeconds(stale.Count > 0 ? 120 : 15);
        var seen = false;
        while (true)
        {
            await Task.Delay(500, ct);
            var building = Building();
            seen |= building || Wrote();
            if (building) continue;
            if (seen || DateTime.Now - triggered > startLimit || (stale.Count > 0 && (await UnitTests.StaleExesAsync(p)).Count == 0)) break;
        }

        var where = $"Visual Studio ({Call(() => (string)dte.Solution.FullName)}, preset {p.ActivePreset ?? "?"})";
        stale = await UnitTests.StaleExesAsync(p);
        var (errors, warnings, errorsHidden) = Call(() => ReadErrorList((object)dte));
        string Details() => (errors.Count > 0 ? "\nErrors:\n" + string.Join("\n", errors) : "")
            + (Call(() => BuildOutputTail((object)dte, 50)) is { Length: > 0 } tail ? "\nBuild output (end):\n" + tail : "");
        string StaleText() => $"{string.Join(", ", stale)} {(stale.Count == 1 ? "is" : "are")} still older than {(stale.Count == 1 ? "its" : "their")} sources";
        if (!seen && stale.Count > 0)
            throw new InvalidOperationException($"Visual Studio did not start a build in {where} within {startLimit.TotalSeconds:0} s: {StaleText()}. "
                + "VS may be busy (CMake generation, a modal dialog): check it, or ask the user to press Ctrl+Shift+B." + Details());

        var head = (seen ? "Build finished" : "Visual Studio showed no running build (the exes were up to date)")
            + $" in {where}: {errors.Count} error{(errors.Count == 1 ? "" : "s")}, {warnings} warning{(warnings == 1 ? "" : "s")} in the Error List."
            + (errorsHidden ? " The Error List's Errors filter is off, so errors are not counted: turn it on in Visual Studio." : "");
        if (errors.Count > 0 || stale.Count > 0)
            return head + (stale.Count > 0 ? $"\n{StaleText()} after the build (a failed or partial build, or a source no target uses)." : "") + Details();
        if (errorsHidden) return head;
        // Built: copy the Qt DLLs the template's POST_BUILD deploy missed, so every exe runs from the build folder.
        return head + "\n" + string.Join("\n", await QtDeploy.RunAsync(p, ct: ct));
    }

    /// <summary>A ninja or cmake process that started after <paramref name="since"/> still runs (VS's CMake build).</summary>
    static bool BuildProcessSince(DateTime since) =>
        Process.GetProcessesByName("ninja").Concat(Process.GetProcessesByName("cmake")).Any(pr =>
        {
            try { return pr.StartTime >= since.AddSeconds(-1); }
            catch { return false; }   // ended meanwhile, or not ours to inspect
            finally { pr.Dispose(); }
        });

    /// <summary>
    /// Calls on DTE2 members, which only early binding reaches (DTE's IDispatch knows only DTE members, and ErrorItems or
    /// OutputWindow have no type info dynamic can use): they go through VS's own interop assemblies next to devenv.exe.
    /// Types are named with namespace, e.g. "EnvDTE80.DTE2" or "EnvDTE.OutputWindow".
    /// </summary>
    static Func<object, string, string, object[], object> Interop(object dte)
    {
        var dir = Path.Combine(Path.GetDirectoryName((string)((dynamic)dte).FullName)!, "PublicAssemblies");
        var assemblies = new[] { "envdte80.dll", "envdte.dll" }.Select(f => Assembly.LoadFrom(Path.Combine(dir, f))).ToArray();
        return (o, type, method, args) => assemblies.Select(a => a.GetType(type)).First(t => t != null)!.GetMethod(method)!
            .Invoke(o, BindingFlags.DoNotWrapExceptions, null, args, null)!;
    }

    /// <summary>The Error List's errors (at most 50) and warning count, as far as its filters show them.</summary>
    static (List<string> Errors, int Warnings, bool ErrorsHidden) ReadErrorList(object dte)
    {
        var get = Interop(dte);
        var errorList = get(get(dte, "EnvDTE80.DTE2", "get_ToolWindows", []), "EnvDTE80.ToolWindows", "get_ErrorList", []);
        var items = get(errorList, "EnvDTE80.ErrorList", "get_ErrorItems", []);
        var errors = new List<string>();
        var warnings = 0;
        for (int i = 1, n = (int)get(items, "EnvDTE80.ErrorItems", "get_Count", []); i <= n; i++)
        {
            var e = get(items, "EnvDTE80.ErrorItems", "Item", [i]);
            var level = Convert.ToInt32(get(e, "EnvDTE80.ErrorItem", "get_ErrorLevel", []));
            if (level == ErrorLevelMedium) warnings++;
            else if (level == ErrorLevelHigh && errors.Count < 50)
                errors.Add($"{get(e, "EnvDTE80.ErrorItem", "get_FileName", [])}({get(e, "EnvDTE80.ErrorItem", "get_Line", [])}): {get(e, "EnvDTE80.ErrorItem", "get_Description", [])}");
        }
        return (errors, warnings, !(bool)get(errorList, "EnvDTE80.ErrorList", "get_ShowErrors", []));
    }

    const string BuildPane = "{1BD8A850-02D1-11D1-BEE7-00A0C913D1F8}";   // the Output window's "Build" pane, in every VS language

    /// <summary>The last <paramref name="lines"/> lines of the Output window's Build pane; "" when it has none.</summary>
    static string BuildOutputTail(object dte, int lines)
    {
        var get = Interop(dte);
        var output = get(get(dte, "EnvDTE80.DTE2", "get_ToolWindows", []), "EnvDTE80.ToolWindows", "get_OutputWindow", []);
        var panes = get(output, "EnvDTE.OutputWindow", "get_OutputWindowPanes", []);
        for (int i = 1, n = (int)get(panes, "EnvDTE.OutputWindowPanes", "get_Count", []); i <= n; i++)
        {
            var pane = get(panes, "EnvDTE.OutputWindowPanes", "Item", [i]);
            if (!string.Equals((string)get(pane, "EnvDTE.OutputWindowPane", "get_Guid", []), BuildPane, StringComparison.OrdinalIgnoreCase)) continue;
            var doc = get(pane, "EnvDTE.OutputWindowPane", "get_TextDocument", []);
            var start = get(get(doc, "EnvDTE.TextDocument", "get_StartPoint", []), "EnvDTE.TextPoint", "CreateEditPoint", []);
            var text = (string)get(start, "EnvDTE.EditPoint", "GetText", [get(doc, "EnvDTE.TextDocument", "get_EndPoint", [])]);
            return string.Join("\n", text.TrimEnd().Split('\n').TakeLast(lines).Select(l => l.TrimEnd('\r')));
        }
        return "";
    }

    static dynamic Find(TemplateProject p) =>
        TryFind(p) ?? throw new InvalidOperationException($"No running Visual Studio has {p.Root} open (File > Open > Folder).");

    static object? TryFind(TemplateProject p)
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
            try { if (Belongs(p.Root, Call(() => (string)dte.Solution.FullName))) return o; }
            catch (InvalidOperationException) { /* a VS that is starting or closing */ }
        }
        return null;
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
