using System.Text.Json;
using CmakeLibManager.Core;

const string Help = """
    clm - CmakeLibManager: dependencies, releases, builds and GitHub issues of QT_cmake_library_template projects

      clm [status] [-v]          show every dependency: up to date, N behind, pinned, local edits ...
                                 -v also lists the incoming commits
      clm update <name>... | --all
                                 move the dependency's clone to the newest commit of its branch
                                 (or to a changed GIT_TAG); --all updates everything that is safe
      clm revert <name>          go back to the commit before the last update (again = redo)
      clm project                the project settings in CMakeLists.txt: C++ standard, Qt, Qt modules ...
      clm set <VAR> <value>      change a project setting (clm project lists them; QT_MODULES "Core Gui")
                                 or a dependency setting (option / CACHE / set(X True)) in its .cmake
                                 file and in every build's CMakeCache.txt; status -v lists those
      clm impact <file>...       which files the next build recompiles if these files change (from Ninja's
                                 records of the last build); status -v shows it for every pending update
      clm catalog                list the template's dependency catalog ('dependencies' branch); * = added
      clm add <name>...          copy catalog dependencies into dependencies/; the next build downloads them
      clm remove <name>          delete dependencies/<name>.cmake; the next build configures without it
      clm consumers [--root <dir>]
                                 the template projects next to this one (or under <dir>) that use this
                                 library, and whether their copy is behind; update one with
                                 clm update <this library> --project <consumer>
      clm freeze                 for a release: GIT_TAG of every dependency that follows a branch becomes
                                 the commit its clone is on, so a fresh clone builds what you tested
      clm unfreeze               GIT_TAGs back to their branches
      clm version [x.y.z | major | minor | patch]
                                 show or set LIBRARY_VERSION in CMakeLists.txt
      clm release [--notes <text>] [--freeze] [--yes]
                                 publish LIBRARY_VERSION as v<version>: commit, tag, push, GitHub release with
                                 notes. Dependencies stay on their branches; --freeze pins them in the tag.
                                 Without --yes only shows the plan and notes
      clm open <file> [line]     open a file in the Visual Studio that has this project open
      clm build                  Build All in that Visual Studio, wait, print the Error List's errors, then deploy Qt
                                 (no VS open on the project: cmake --build with VS's toolchain)
      clm deploy                 copy the Qt DLLs each built exe needs next to it (windeployqt, missing files only)
      clm test [<name>] [--timeout <s>]
                                 run the unit test exes of the active build (one or all) and report
                                 PASSED / FAILED / CRASHED per exe (they exit with 1 when they pass)
      clm issues [<dep>] [--state closed|all]
                                 GitHub issues of this project's repo or of a dependency's repo
      clm issue <number> [<dep>] one issue with its comments
      clm report <dep|.> bug|feature <title> [<body>]
                                 file an issue in a dependency's repo (. = this project); only in repos of
                                 this project's owner unless allowed in the VS tool window's settings
      clm close-issue <number> [--comment <text>] [--not-planned]
                                 close one of this project's own issues, after posting the comment
                                 (a dependency's issues are closed by whoever works on that library)
      clm mcp                    run as MCP server (stdio) for this project; Claude Code starts it
      clm init-mcp               add the clm server to the project's .mcp.json (creates it if needed)

    Options:
      --project <dir>   project folder (default: current folder or a parent of it)
      --no-fetch        use what was fetched last time, no network
      --root <dir>      consumers: folder whose sub folders are searched (default: the parent of the project)

    Nothing here clears the CMake cache. After an update build as usual: only changed
    files and the targets that depend on them are recompiled.
    """;

var rest = args.ToList();
var projectDir = TakeValue(rest, "--project") ?? Environment.CurrentDirectory;
var searchRoot = TakeValue(rest, "--root");
var issueState = TakeValue(rest, "--state") ?? "open";
var comment = TakeValue(rest, "--comment");
var notes = TakeValue(rest, "--notes");
var timeout = TakeValue(rest, "--timeout");
var yes = rest.Remove("--yes");
var freezeRelease = rest.Remove("--freeze");
var notPlanned = rest.Remove("--not-planned");
var fetch = !rest.Remove("--no-fetch");
var verbose = rest.Remove("-v") | rest.Remove("--verbose");
var all = rest.Remove("--all");
var command = rest.Count > 0 ? rest[0] : "status";
var names = rest.Skip(1).ToList();

if (command is "help" or "-h" or "--help") { Console.WriteLine(Help); return 0; }
if (command is not ("status" or "update" or "revert" or "mcp" or "init-mcp" or "set" or "catalog" or "add" or "remove" or "impact" or "consumers" or "freeze" or "unfreeze" or "version" or "open" or "build" or "issues" or "issue" or "report" or "close-issue" or "project" or "release" or "test" or "deploy")) { Console.Error.WriteLine($"unknown command '{command}'\n\n{Help}"); return 1; }
// `clm mcp` is the relay Claude Code talks to; it runs the server itself as `clm mcp --worker` (McpRelay.cs).
if (command == "mcp") return rest.Remove("--worker") ? await Mcp.RunAsync(projectDir) : await McpRelay.RunAsync(projectDir);

var project = TemplateProject.Find(projectDir);
if (project == null)
{
    Console.Error.WriteLine($"No template project in {Path.GetFullPath(projectDir)} or its parents (looked for CMakeLists.txt with '## Template version:').");
    return 1;
}
if (command == "init-mcp")
{
    try
    {
        var added = project.RegisterMcpServer() != McpRegistration.AlreadyPresent;
        Console.WriteLine(added
            ? $"Added the '{project.McpServerKey}' server to {Path.Combine(project.Root, ".mcp.json")}. Restart Claude Code in that folder to use it."
            : $"{Path.Combine(project.Root, ".mcp.json")} already has a '{project.McpServerKey}' server; left unchanged.");
        if (!File.Exists(ClmInstall.Target))
            Console.WriteLine($"Note: .mcp.json starts {ClmInstall.Target}, which the Visual Studio extension installs (open the project in VS once).");
        return 0;
    }
    catch (Exception e) when (e is JsonException or InvalidDataException)
    {
        Console.Error.WriteLine($".mcp.json left unchanged: {e.Message}");
        return 1;
    }
}
if (command == "project")
{
    var settings = ProjectSettings.Read(project);
    if (settings.Count == 0) { Console.WriteLine("No known project setting (set(CMAKE_CXX_STANDARD ..), QT_MODULES ...) in CMakeLists.txt."); return 0; }
    var w = settings.Max(s => s.Name.Length) + 2;
    foreach (var s in settings)
        Console.WriteLine($"  {s.Name.PadRight(w)}{s.Value,-26}  {s.Doc}{(s.Note != null ? $"\n      note: {s.Note}" : "")}");
    var qt = settings.FirstOrDefault(s => s.Kind == ProjectSettings.List);
    if (qt is { Choices.Count: > 0 }) Console.WriteLine($"\nInstalled Qt modules: {string.Join(" ", qt.Choices)}");
    Console.WriteLine("\nChange one: clm set <NAME> <value>   (QT_MODULES takes the whole list: clm set QT_MODULES \"Core Gui Network\")");
    return 0;
}
if (command == "set")
{
    if (names.Count != 2) { Console.Error.WriteLine("clm set <VAR> <value>"); return 1; }
    try
    {
        if (ProjectSettings.Read(project).Any(s => s.Name.Equals(names[0], StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine($"{names[0]} = {names[1]} in {string.Join(", ", ProjectSettings.Set(project, names[0], names[1]))}.\nThe next build re-runs CMake by itself.");
            return 0;
        }
        var builds = project.SetSetting(names[0], names[1]);
        Console.WriteLine($"{names[0]} = {names[1]}" + (builds.Count > 0 ? $"  (also in the cache of {string.Join(", ", builds)})" : "")
            + "\nThe next build re-runs CMake by itself.");
        return 0;
    }
    catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 1; }
}
if (command is "catalog" or "add")
{
    var (catalog, error) = await Catalog.LoadAsync(fetch);
    if (error != null) Console.Error.WriteLine(error);
    if (catalog.Count == 0) return 1;
    var have = project.DependencyFiles().Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (command == "catalog")
    {
        var width = catalog.Max(e => e.Name.Length) + 2;
        foreach (var e in catalog) Console.WriteLine($"{(have.Contains(e.Name) ? "*" : " ")} {e.Name.PadRight(width)}{e.Description}");
        return 0;
    }
    if (names.Count == 0) { Console.Error.WriteLine("clm add <name>..."); return 1; }
    foreach (var n in names)
    {
        var entry = catalog.FirstOrDefault(e => e.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        if (entry == null) { Console.Error.WriteLine($"'{n}' is not in the catalog (clm catalog lists it)."); return 1; }
        try { project.AddDependency(entry); Console.WriteLine($"Added {entry.Name}."); }
        catch (InvalidOperationException e) { Console.Error.WriteLine(e.Message); return 1; }
    }
    Console.WriteLine("The next build re-runs CMake and downloads it.");
    return 0;
}
if (command == "remove")
{
    if (names.Count != 1) { Console.Error.WriteLine("clm remove <name>"); return 1; }
    try { project.RemoveDependency(names[0]); }
    catch (InvalidOperationException e) { Console.Error.WriteLine(e.Message); return 1; }
    Console.WriteLine($"Removed {names[0]}. The next build re-runs CMake without it; its clone stays in the dependency cache.");
    return 0;
}
if (command == "version")
{
    if (names.Count == 0) { Console.WriteLine($"{project.LibraryName} {project.LibraryVersion}"); return 0; }
    try { Console.WriteLine($"{project.LibraryName} {project.LibraryVersion} -> {Release.SetVersion(project, names[0])}. The next build re-runs CMake by itself."); return 0; }
    catch (Exception e) when (e is ArgumentException or InvalidOperationException) { Console.Error.WriteLine(e.Message); return 1; }
}
if (command == "release")
{
    var (released, lines) = await Release.PublishAsync(project, notes, dryRun: !yes, freezeRelease);
    Console.WriteLine(string.Join("\n", lines));
    return released ? 0 : 1;
}
if (command == "test")
{
    if (names.Count > 1 || (timeout != null && !int.TryParse(timeout, out _))) { Console.Error.WriteLine("clm test [<name>] [--timeout <seconds>]"); return 1; }
    try
    {
        var runs = await UnitTests.RunAsync(project, names.ElementAtOrDefault(0), TimeSpan.FromSeconds(timeout == null ? 300 : int.Parse(timeout)));
        Console.WriteLine(UnitTests.Describe(runs));
        foreach (var r in runs.Where(r => verbose || r.Outcome is TestOutcome.Crashed or TestOutcome.TimedOut))
            Console.WriteLine($"\n--- {r.Name} output{(verbose ? "" : " (last lines)")}:\n{(verbose ? r.Output : UnitTests.Tail(r.Output, 20))}");
        return runs.All(r => r.Outcome == TestOutcome.Passed) ? 0 : 1;   // clm's own exit code: 0 = all passed
    }
    catch (InvalidOperationException e) { Console.Error.WriteLine(e.Message); return 1; }
}
if (command == "deploy")
{
    Console.WriteLine(string.Join("\n", await QtDeploy.RunAsync(project)));
    return 0;
}
if (command is "open" or "build")
{
    try
    {
        if (command == "build") { Console.WriteLine(await VisualStudio.BuildAsync(project)); return 0; }
        if (names.Count is 0 or > 2 || (names.Count == 2 && !int.TryParse(names[1], out _))) { Console.Error.WriteLine("clm open <file> [line]"); return 1; }
        Console.WriteLine(VisualStudio.Open(project, Path.GetFullPath(names[0]), names.Count == 2 ? int.Parse(names[1]) : 0));
        return 0;
    }
    catch (Exception e) when (e is InvalidOperationException or FileNotFoundException or System.Runtime.InteropServices.COMException)
    {
        Console.Error.WriteLine(e.Message);
        return 1;
    }
}
if (command is "issues" or "issue" or "report" or "close-issue")
{
    var usage = command switch
    {
        "issues" => "clm issues [<dep>] [--state closed|all]",
        "issue" => "clm issue <number> [<dep>]",
        "report" => "clm report <dep|.> bug|feature <title> [<body>]",
        _ => "clm close-issue <number> [--comment <text>] [--not-planned]   (this project's own issues only)",
    };
    var number = 0;
    var bad = command switch
    {
        "issues" => names.Count > 1,
        "report" => names.Count is < 3 or > 4,
        "issue" => names.Count is 0 or > 2 || !int.TryParse(names[0], out number),
        _ => names.Count != 1 || !int.TryParse(names[0], out number),
    };
    if (bad) { Console.Error.WriteLine(usage); return 1; }
    try
    {
        var issues = await Issues.OpenAsync(project, command switch { "issues" => names.ElementAtOrDefault(0), "report" => names[0], "issue" => names.ElementAtOrDefault(1), _ => null });
        switch (command)
        {
            case "issues":
                var list = await issues.ListAsync(issueState);
                Console.WriteLine(list.Count == 0 ? $"{issues.Repo}: no {issueState} issues." : $"{issues.Repo}:");
                foreach (var i in list) Console.WriteLine($"  #{i.Number,-5}{i.Title}{(i.Labels.Count > 0 ? $"  [{string.Join(", ", i.Labels)}]" : "")}  ({i.Author}, {i.Created:yyyy-MM-dd}, {i.CommentCount} comments)");
                break;
            case "issue":
                var (issue, comments) = await issues.GetAsync(number);
                Console.WriteLine($"{issues.Repo}#{issue.Number} {issue.Title}  [{issue.State}{string.Concat(issue.Labels.Select(l => ", " + l))}]  {issue.Author}, {issue.Created:yyyy-MM-dd}\n{issue.Url}\n\n{issue.Body}");
                foreach (var c in comments) Console.WriteLine($"\n--- {c.Author}, {c.Created:yyyy-MM-dd HH:mm}\n{c.Body}");
                break;
            case "report":
                var created = await issues.CreateAsync(names[2], names.ElementAtOrDefault(3) ?? "", names[1]);
                Console.WriteLine($"Created {issues.Repo}#{created.Number}: {created.Url}");
                break;
            default:
                var closed = await issues.CloseAsync(number, comment, notPlanned);
                Console.WriteLine($"Closed {issues.Repo}#{closed.Number}{(notPlanned ? " as not planned" : "")}: {closed.Url}");
                break;
        }
        return 0;
    }
    catch (InvalidOperationException e) { Console.Error.WriteLine(e.Message); return 1; }
}
if (command == "unfreeze")
{
    var lines = Release.Unfreeze(project);
    Console.WriteLine(lines.Count == 0 ? "Nothing is frozen." : string.Join("\n", lines));
    return 0;
}
if (command == "consumers")
{
    var root = Path.GetFullPath(searchRoot ?? Path.GetDirectoryName(project.Root)!);
    var consumers = await Consumers.FindAsync(project, root, fetch);
    if (consumers.Count == 0) { Console.WriteLine($"No template project in {root} uses {project.LibraryName}."); return 0; }
    Console.WriteLine($"{project.LibraryName} is used by (projects in {root}):");
    var w = consumers.Max(c => c.Project.LibraryName.Length) + 2;
    foreach (var c in consumers)
        Console.WriteLine($"  {c.Project.LibraryName.PadRight(w)}{c.StateText,-16}{(c.Dependency.Head is { } h ? $"{h.Short} {h.Date:yyyy-MM-dd}" : ""),-20}"
            + (c.Dependency.DeclaredBy != null ? $"via {c.Dependency.DeclaredBy}  " : "") + c.Project.Root);
    if (consumers.Any(c => c.Dependency.State is DepState.Behind or DepState.Retarget))
        Console.WriteLine($"\nUpdate one: clm update {project.LibraryName} --project <its folder>");
    return 0;
}
if (command == "impact")
{
    if (names.Count == 0) { Console.Error.WriteLine("clm impact <file>..."); return 1; }
    var impact = await BuildImpact.LoadAsync(project);
    if (impact == null) { Console.Error.WriteLine("No Ninja build of the active preset was found (build it once)."); return 1; }
    Console.WriteLine(impact.Describe(names.Select(Path.GetFullPath)));
    return 0;
}
if (project.DependencyCacheDir == null)
{
    Console.Error.WriteLine($"{project.LibraryName} was not configured yet (no CMakeCache.txt under build/ or out/build/). Configure it once in Visual Studio.");
    return 1;
}

var deps = project.GetDependencies();
await Task.WhenAll(deps.Select(d => d.RefreshAsync(fetch)));

if (command == "freeze")
{
    var lines = Release.Freeze(deps);
    Console.WriteLine(lines.Count == 0 ? "Nothing follows a branch: every GIT_TAG is already a tag or commit." : string.Join("\n", lines));
    return 0;
}
if (command == "status") { PrintStatus(project, deps, verbose ? await BuildImpact.LoadAsync(project) : null, verbose); return 0; }

List<Dependency> targets;
if (all && command == "update")
    targets = deps.Where(d => d.State is DepState.Behind or DepState.Retarget).ToList();
else
{
    if (names.Count == 0) { Console.Error.WriteLine($"clm {command}: name a dependency{(command == "update" ? " or use --all" : "")}."); return 1; }
    targets = [];
    foreach (var n in names)
    {
        var d = deps.FirstOrDefault(x => x.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        if (d == null) { Console.Error.WriteLine($"unknown dependency '{n}'. Known: {string.Join(", ", deps.Select(x => x.Name))}"); return 1; }
        targets.Add(d);
    }
}
if (targets.Count == 0) { Console.WriteLine("Nothing to update."); return 0; }

var ok = true;
var cmakeChanged = false;
var moved = false;
foreach (var d in targets)
{
    var r = command == "update" ? await d.UpdateAsync() : await d.RevertAsync();
    ok &= r.Ok;
    moved |= r.Ok && r.Changes.Any;
    cmakeChanged |= r.Changes.CMake > 0;
    var detail = r.Changes.Any ? $"  ({r.Changes})" : "";
    Console.WriteLine(r.Ok ? $"{d.Name}: {r.Message}{detail}" : $"{d.Name}: not changed - {r.Message}");
}
if (moved)
{
    Console.WriteLine();
    Console.WriteLine("Build as usual: only changed files and the targets that depend on them recompile.");
    if (cmakeChanged) Console.WriteLine("CMake files changed: the next build re-runs the CMake configure step by itself.");
    Console.WriteLine("Don't use 'Delete Cache and Reconfigure': it downloads and rebuilds every dependency.");
}
return ok ? 0 : 1;


static void PrintStatus(TemplateProject project, IReadOnlyList<Dependency> deps, BuildImpact? impact, bool verbose)
{
    Console.WriteLine($"{project.LibraryName}  (template {project.TemplateVersion})  {project.Root}");
    Console.WriteLine($"dependency cache: {project.DependencyCacheDir}   (read from {Path.GetRelativePath(project.Root, project.BuildDir!)})");
    Console.WriteLine();

    var rows = deps.Select(d => new[]
    {
        d.Name,
        d.StateText,
        d.Head == null ? "" : $"{d.Head.Short} {d.Head.Date:yyyy-MM-dd}",
        d.Incoming.Count == 0 ? "" : $"{d.Incoming[0].Short} {d.Incoming[0].Date:yyyy-MM-dd}",
        d.IncomingChanges.ToString(),
    }).Prepend(new[] { "Dependency", "State", "Current", "Latest", "Incoming changes" }).ToList();
    var widths = Enumerable.Range(0, 5).Select(i => rows.Max(r => r[i].Length) + 2).ToArray();

    foreach (var (row, i) in rows.Select((r, i) => (r, i)))
    {
        Console.WriteLine(string.Concat(row.Select((cell, c) => cell.PadRight(widths[c]))).TrimEnd());
        if (i == 0) continue;
        var d = deps[i - 1];
        if (d.Note != null) Console.WriteLine($"    {d.Note}");
        if (!verbose) continue;
        if (d.DeclaredBy != null) Console.WriteLine($"    declared by {d.DeclaredBy}");
        foreach (var c in d.Incoming)
            Console.WriteLine($"    {c.Short}  {c.Date:yyyy-MM-dd HH:mm}  {c.Author,-16}  {c.Subject}");
        if (impact != null && d.IncomingFiles.Count > 0) Console.WriteLine($"    update: {impact.Describe(d.IncomingFiles)}");
        PrintSettings(project, project.Settings.Where(s => s.File == d.Declaration?.File));
    }
    if (!verbose) return;
    var used = deps.Select(d => d.Declaration?.File).ToHashSet();
    foreach (var file in project.Settings.Where(s => !used.Contains(s.File)).GroupBy(s => s.File))
    {
        Console.WriteLine(Path.GetFileNameWithoutExtension(file.Key));
        PrintSettings(project, file);
    }
}

static void PrintSettings(TemplateProject project, IEnumerable<Setting> settings)
{
    foreach (var s in settings)
    {
        var cached = project.CacheOverride(s);
        Console.WriteLine($"    {s.Name} = {s.Value}{(cached != null ? $"  (build cache: {cached})" : "")}{(s.Doc is { Length: > 0 } ? $"   {s.Doc}" : "")}");
    }
}

static string? TakeValue(List<string> list, string option)
{
    var i = list.IndexOf(option);
    if (i < 0 || i + 1 >= list.Count) return null;
    var value = list[i + 1];
    list.RemoveRange(i, 2);
    return value;
}
