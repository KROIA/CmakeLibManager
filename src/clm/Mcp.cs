using System.ComponentModel;
using System.Reflection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using CmakeLibManager.Core;

/// <summary>
/// `clm mcp`: stdio MCP server bound to one project for its whole lifetime.
/// Claude Code starts one per project (from that project's .mcp.json); the server names itself
/// clm-&lt;LIBRARY_NAME&gt; and every result names the project, so parallel projects stay apart.
/// stdout belongs to the protocol: nothing else may write to it.
/// </summary>
sealed class Mcp(string root)
{
    public static async Task<int> RunAsync(string startDir)
    {
        var project = TemplateProject.Find(startDir);
        if (project == null)
        {
            Console.Error.WriteLine($"clm mcp: no template project in {Path.GetFullPath(startDir)} or its parents.");
            return 1;
        }

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = $"clm-{project.LibraryName}",
                Version = typeof(Mcp).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            },
            ServerInstructions = $"""
                Project tools for the CMake template project '{project.LibraryName}' in {project.Root}.
                Every tool acts on this project only; another project has its own clm server.
                Dependencies are git clones in the FetchContent cache. update_dependency moves one clone forward,
                and the next normal build recompiles only what changed. Never suggest Visual Studio's
                'Delete Cache and Reconfigure' to update dependencies: it downloads and rebuilds every dependency.
                The user works in Visual Studio (Open Folder). To build, use build_in_vs: it builds in their Visual Studio,
                which they see, and returns the errors. Without a Visual Studio open on the project, build_in_vs builds with
                cmake --build in VS's compiler environment. Don't run cmake or ninja yourself: a plain terminal lacks the
                compiler environment Visual Studio sets up. To show the user a place in the code, use open_in_vs.
                To run the unit tests, use run_unit_tests, not the test exes: they exit with 1 when they PASS (0 = failed),
                and run_unit_tests says plainly what passed.
                Finish normal work with a plain git commit: no push, no tag, no release. The user pushes by hand.
                Only when the user asks for a release: set_version, then publish_release (dry run first).
                When the user notes a bug or a wish for one of the libraries this project uses, create_issue files it in that
                library's GitHub repo, so whoever works on that library later finds it with list_issues there. When working on
                this library, list_issues shows what was asked of it; close_issue with a comment when done.
                When the user asks for the release cycle / to work through the issues and release them (in any words, e.g.
                "process the issues and release 1.4.0"), call release_cycle with the version and issues they named and follow
                the steps it returns. The user's message is the request for the milestone and the release.
                """,
            ToolCollection = new(),
            PromptCollection = new(),
        };
        var tools = new Mcp(project.Root);
        foreach (var method in typeof(Mcp).GetMethods().Where(m => m.GetCustomAttribute<McpServerToolAttribute>() != null))
            options.ToolCollection.Add(McpServerTool.Create(method, tools));
        foreach (var method in typeof(Mcp).GetMethods().Where(m => m.GetCustomAttribute<McpServerPromptAttribute>() != null))
            options.PromptCollection.Add(McpServerPrompt.Create(method, tools));

        await using var server = McpServer.Create(new StdioServerTransport(options.ServerInfo.Name), options);
        await server.RunAsync();
        return 0;
    }

    // Re-read on every call: .cmake files, presets and the cache change while the server runs.
    TemplateProject Project() => TemplateProject.Find(root) ?? throw new McpException($"{root} is no longer a template project");

    async Task<(TemplateProject, Dependency)> FindAsync(string name, bool fetch)
    {
        var project = Project();
        var deps = project.GetDependencies();
        var dep = deps.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"'{name}' is not a dependency of {project.LibraryName}. Known: {string.Join(", ", deps.Select(d => d.Name))}");
        await dep.RefreshAsync(fetch);
        return (project, dep);
    }

    [McpServerTool(Name = "project_info", ReadOnly = true)]
    [Description("Name, version, template version, CMake presets and folders of this project.")]
    public object ProjectInfo()
    {
        var p = Project();
        return new
        {
            project = p.LibraryName,
            version = p.LibraryVersion,
            templateVersion = p.TemplateVersion,
            root = p.Root,
            presets = p.ConfigurePresets,
            activePreset = p.ActivePreset,
            buildDir = p.BuildDir,
            dependencyCache = p.DependencyCacheDir,
        };
    }

    [McpServerTool(Name = "list_dependencies", ReadOnly = true, OpenWorld = true)]
    [Description("""
        Every dependency of this project: state, current and newest commit, and what kind of files changed upstream.
        state: UpToDate | Behind | Pinned (tag or commit, not updated) | Retarget (GIT_TAG was changed in its .cmake file,
        update_dependency applies it) | Dirty (uncommitted edits in the clone) | Diverged (local commits) |
        Local (uses a local folder, never modified) | NotDownloaded (configure first) | NoRepo | Error.
        """)]
    public async Task<object> ListDependencies(
        [Description("git fetch first (network). false = use the state of the last fetch.")] bool fetch = true)
    {
        var p = Project();
        var deps = p.GetDependencies();
        await Task.WhenAll(deps.Select(d => d.RefreshAsync(fetch)));
        return new { project = p.LibraryName, dependencies = deps.Select(Describe) };
    }

    [McpServerTool(Name = "dependency_changes", ReadOnly = true, OpenWorld = true)]
    [Description("Commits on a dependency's branch that this project does not have yet (newest first), the kind of files they change, and what the next build would recompile after update_dependency (rebuild, from Ninja's records of the last build). Full diff: git -C <sourceDir> diff HEAD @{u}")]
    public async Task<object> DependencyChanges(
        [Description("Dependency name as listed by list_dependencies")] string name,
        [Description("git fetch first (network)")] bool fetch = true)
    {
        var (p, d) = await FindAsync(name, fetch);
        var impact = d.IncomingFiles.Count == 0 ? null : await BuildImpact.LoadAsync(p);
        return new
        {
            project = p.LibraryName,
            name = d.Name,
            state = d.State.ToString(),
            sourceDir = d.SourceDir,
            rebuild = impact?.Describe(d.IncomingFiles),
            current = Brief(d.Head),
            commits = d.Incoming.Select(c => new { hash = c.Short, date = c.Date.ToString("yyyy-MM-dd HH:mm"), author = c.Author, subject = c.Subject }),
            changes = d.IncomingChanges,
        };
    }

    [McpServerTool(Name = "update_dependency", Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("""
        Fast-forwards one dependency's clone to the newest commit of its branch, or switches it to a GIT_TAG that was
        changed in its .cmake file. Refuses when the clone has uncommitted changes or local commits. No CMake cache is
        cleared: the next normal build recompiles only what changed. revert_dependency undoes it.
        """)]
    public async Task<object> UpdateDependency([Description("Dependency name as listed by list_dependencies")] string name)
    {
        var (p, d) = await FindAsync(name, fetch: true);
        return Result(p, d, await d.UpdateAsync());
    }

    [McpServerTool(Name = "revert_dependency", Destructive = false)]
    [Description("Moves a dependency's clone back to the commit before the last update_dependency or revert_dependency (a second call redoes it).")]
    public async Task<object> RevertDependency([Description("Dependency name as listed by list_dependencies")] string name)
    {
        var (p, d) = await FindAsync(name, fetch: false);
        return Result(p, d, await d.RevertAsync());
    }

    [McpServerTool(Name = "list_settings", ReadOnly = true)]
    [Description("Changeable dependency settings (option / set CACHE / set(X True)) in the project's dependencies/*.cmake files. cached = the value the build still uses when it differs from the file.")]
    public object ListSettings()
    {
        var p = Project();
        return new
        {
            project = p.LibraryName,
            settings = p.Settings.Select(s => new { name = s.Name, value = s.Value, isBool = s.IsBool, doc = s.Doc, file = Path.GetFileName(s.File), cached = p.CacheOverride(s) }),
        };
    }

    [McpServerTool(Name = "set_setting", Destructive = false, Idempotent = true)]
    [Description("Changes a setting listed by list_settings: its default in the .cmake file and its entry in every build's CMakeCache.txt. The next build re-runs CMake by itself.")]
    public object SetSetting(
        [Description("Setting name as listed by list_settings")] string name,
        [Description("New value: ON/OFF for bools, otherwise text or a path")] string value)
    {
        var p = Project();
        try { return new { project = p.LibraryName, name, value, buildCaches = p.SetSetting(name, value) }; }
        catch (ArgumentException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "list_catalog", ReadOnly = true, OpenWorld = true)]
    [Description("The template's dependency catalog (branch 'dependencies' of QT_cmake_library_template): name, description and whether this project has it.")]
    public async Task<object> ListCatalog()
    {
        var p = Project();
        var (entries, error) = await Catalog.LoadAsync();
        var have = p.DependencyFiles().Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new { project = p.LibraryName, error, catalog = entries.Select(e => new { name = e.Name, description = e.Description, added = have.Contains(e.Name) }) };
    }

    [McpServerTool(Name = "add_dependency", Destructive = false, OpenWorld = true)]
    [Description("Copies a catalog dependency's .cmake file into the project's dependencies/ folder. The next build re-runs CMake and downloads it.")]
    public async Task<object> AddDependency([Description("Name as listed by list_catalog")] string name)
    {
        var p = Project();
        var (entries, error) = await Catalog.LoadAsync();
        var entry = entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"'{name}' is not in the catalog. {error}");
        try { p.AddDependency(entry); }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
        return new { project = p.LibraryName, added = entry.Name, next = "Build as usual: CMake re-runs and downloads it." };
    }

    [McpServerTool(Name = "remove_dependency", Destructive = true)]
    [Description("Deletes dependencies/<name>.cmake from the project. The next build re-runs CMake without it; code that still uses it no longer builds. The clone stays in the dependency cache.")]
    public object RemoveDependency([Description("File name in dependencies/ without .cmake, usually the dependency name")] string name)
    {
        var p = Project();
        try { p.RemoveDependency(name); }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
        return new { project = p.LibraryName, removed = name };
    }

    [McpServerTool(Name = "list_consumers", ReadOnly = true, OpenWorld = true)]
    [Description("""
        The other template projects next to this one (sub folders of its parent folder) that use this library, directly or
        through another dependency, and the state of their copy (e.g. 3 behind). To update a consumer's copy, use the clm
        server of that project, or run: clm update <this library> --project <consumer root>.
        """)]
    public async Task<object> ListConsumers([Description("git fetch the consumers' copies first (network)")] bool fetch = true)
    {
        var p = Project();
        var consumers = await Consumers.FindAsync(p, fetch: fetch);
        return new
        {
            project = p.LibraryName,
            consumers = consumers.Select(c => new { project = c.Project.LibraryName, root = c.Project.Root, state = c.StateText, current = Brief(c.Dependency.Head), declaredBy = c.Dependency.DeclaredBy }),
        };
    }

    [McpServerTool(Name = "freeze_dependencies", Destructive = false, Idempotent = true)]
    [Description("""
        For a release: every dependency this project declares whose GIT_TAG follows a branch gets the commit its clone is on
        as GIT_TAG (the branch is kept in a '# clm-frozen: <branch>' comment), so a fresh clone builds exactly what was tested.
        Refuses clones with uncommitted changes or unpushed commits. unfreeze_dependencies goes back.
        """)]
    public async Task<object> FreezeDependencies()
    {
        var p = Project();
        var deps = p.GetDependencies();
        await Task.WhenAll(deps.Select(d => d.RefreshAsync(fetch: true)));
        return new { project = p.LibraryName, results = Release.Freeze(deps) };
    }

    [McpServerTool(Name = "unfreeze_dependencies", Destructive = false, Idempotent = true)]
    [Description("Puts every GIT_TAG that freeze_dependencies pinned back to its branch.")]
    public object UnfreezeDependencies()
    {
        var p = Project();
        return new { project = p.LibraryName, results = Release.Unfreeze(p) };
    }

    [McpServerTool(Name = "set_version", Destructive = false)]
    [Description("Sets LIBRARY_VERSION in the project's CMakeLists.txt, for a release the user asked for. The next build re-runs CMake (the version header is generated from it).")]
    public object SetVersion([Description("x.y.z, or major / minor / patch to bump the current version")] string version)
    {
        var p = Project();
        try { return new { project = p.LibraryName, from = p.LibraryVersion, to = Release.SetVersion(p, version) }; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "publish_release", Destructive = true, OpenWorld = true)]
    [Description("""
        Only when the user asks for a release; normal work ends with a plain git commit that the user pushes.
        Publishes LIBRARY_VERSION (see set_version) as release v<version>: commits "Release vX", tags vX, pushes the branch and the
        tag together, and creates the GitHub release with notes (your text, the commits since the previous tag, the dependency
        versions). Dependencies keep following their branches (e.g. main). freeze=true pins them to their current commits in the
        tag and unfreezes after it: use it only when the user explicitly asks to freeze or pin the dependencies. Always call it with dryRun=true first and show the user the plan
        and the notes; call dryRun=false only after the user agreed: a push and a public release can't be taken back.
        It stops before changing anything when other files have uncommitted changes, the branch is behind, or vX exists.
        A run that stopped half way (e.g. push rejected) continues where it stopped when called again.
        """)]
    public async Task<object> PublishRelease(
        [Description("A few lines on what is new, put above the generated notes; empty = generated notes only")] string notes = "",
        [Description("true = only check and return the plan and the notes, change nothing")] bool dryRun = true,
        [Description("true = pin the dependencies to their current commits in the tag; only when the user explicitly asks")] bool freeze = false)
    {
        var p = Project();
        var (ok, lines) = await Release.PublishAsync(p, notes, dryRun, freeze);
        return new { project = p.LibraryName, ok, dryRun, report = string.Join("\n", lines) };
    }

    [McpServerTool(Name = "run_unit_tests", Destructive = false, OpenWorld = true)]
    [Description("""
        Runs this project's unit test exes (unittests/*, from the active build) one after another and reports each as PASSED, FAILED,
        CRASHED, TIMED OUT or NOT BUILT, with the failing tests and assertion lines. Use this instead of starting a test exe
        yourself: these tests exit with 1 when they PASS and 0 when they fail, so a raw exit code misleads. Go by 'result' and
        each test's 'outcome'. It runs what was built last: build first (build_in_vs); an exe older than its sources is noted.
        """)]
    public async Task<object> RunUnitTests(
        [Description("Test exe name, e.g. MyLibTest; empty = all of them")] string name = "",
        [Description("Seconds one exe may run before it is killed")] int timeoutSeconds = 300,
        CancellationToken ct = default)
    {
        var p = Project();
        List<TestRun> runs;
        try { runs = await UnitTests.RunAsync(p, name, TimeSpan.FromSeconds(timeoutSeconds), ct); }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
        return new
        {
            project = p.LibraryName,
            result = UnitTests.Headline(runs),
            exitCodes = UnitTests.ExitCodes,
            tests = runs.Select(r => new
            {
                name = r.Name, exe = r.Exe, outcome = r.OutcomeText, passed = r.Passed, failed = r.Failed, failures = r.Failures, notes = r.Notes,
                exit = r.Exit, seconds = Math.Round(r.Duration.TotalSeconds, 1),
                outputTail = r.Outcome == TestOutcome.Passed ? null : UnitTests.Tail(r.Output, 40),
            }),
        };
    }

    [McpServerTool(Name = "list_project_settings", ReadOnly = true)]
    [Description("Project settings in the root CMakeLists.txt: C++ standard, Qt on/off, Qt modules (choices = the installed modules), Qt deployment, examples, unit tests. note = the build uses another value.")]
    public object ListProjectSettings()
    {
        var p = Project();
        return new { project = p.LibraryName, settings = ProjectSettings.Read(p).Select(s => new { name = s.Name, kind = s.Kind, value = s.Value, doc = s.Doc, choices = s.Choices, note = s.Note }) };
    }

    [McpServerTool(Name = "set_project_setting", Destructive = false, Idempotent = true)]
    [Description("""
        Changes a setting listed by list_project_settings in CMakeLists.txt (and in CMakePresets.json and the build caches where
        those would win). QT_MODULES takes the whole list, e.g. "Core Gui Network". The next build re-runs CMake by itself;
        a new C++ standard or Qt module list recompiles the project.
        """)]
    public object SetProjectSetting(
        [Description("Name as listed by list_project_settings")] string name,
        [Description("ON/OFF, a C++ standard (17, 20, 23), or the Qt modules separated by spaces")] string value)
    {
        var p = Project();
        try { return new { project = p.LibraryName, name, value, changed = ProjectSettings.Set(p, name, value) }; }
        catch (ArgumentException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "list_issues", ReadOnly = true, OpenWorld = true)]
    [Description("GitHub issues of this project's repo, or of a dependency's repo: number, title, labels, author, body. Pull requests are left out.")]
    public async Task<object> ListIssues(
        [Description("Dependency name; empty = this project")] string dependency = "",
        [Description("open, closed or all")] string state = "open")
    {
        var issues = await OpenIssuesAsync(dependency);
        try { return new { repo = issues.Repo.ToString(), issues = (await issues.ListAsync(state)).Select(DescribeIssue) }; }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "get_issue", ReadOnly = true, OpenWorld = true)]
    [Description("One GitHub issue with its comments, of this project's repo or of a dependency's repo.")]
    public async Task<object> GetIssue(
        [Description("Issue number")] int number,
        [Description("Dependency name; empty = this project")] string dependency = "")
    {
        var issues = await OpenIssuesAsync(dependency);
        try
        {
            var (issue, comments) = await issues.GetAsync(number);
            return new { repo = issues.Repo.ToString(), issue = DescribeIssue(issue), comments = comments.Select(c => new { author = c.Author, date = c.Created.ToString("yyyy-MM-dd HH:mm"), body = c.Body }) };
        }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "create_issue", Destructive = false, OpenWorld = true)]
    [Description("""
        Files a bug report or feature request in a dependency's GitHub repo (or this project's), labelled bug or enhancement,
        so whoever works on that library finds it with list_issues (and closes it there). Only in repos of this project's owner,
        unless the user allowed other owners in the Visual Studio tool window. Use it when the user asks to note something for a library.
        Issues in public repos are public: write for the library's maintainer (what, why, how to reproduce, which API), and
        leave out local paths, secrets and code from private projects. The project that reported it is added at the end.
        """)]
    public async Task<object> CreateIssue(
        [Description("Short summary")] string title,
        [Description("Markdown: what is wrong or wanted, why, how to reproduce / where in the library")] string body,
        [Description("bug or feature")] string kind,
        [Description("Dependency name; empty = this project")] string dependency = "")
    {
        var issues = await OpenIssuesAsync(dependency);
        try { return new { repo = issues.Repo.ToString(), created = DescribeIssue(await issues.CreateAsync(title, body, kind)) }; }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "close_issue", Destructive = false, OpenWorld = true)]
    [Description("Closes an issue of this project's own GitHub repo, after posting an optional comment (e.g. which commit did it). Issues of dependencies can't be closed from here: whoever works on that library closes them.")]
    public async Task<object> CloseIssue(
        [Description("Issue number")] int number,
        [Description("Comment posted before closing; empty = none")] string comment = "",
        [Description("true = closed as not planned instead of done")] bool notPlanned = false)
    {
        var issues = await OpenIssuesAsync("");
        try { return new { repo = issues.Repo.ToString(), closed = DescribeIssue(await issues.CloseAsync(number, comment, notPlanned)) }; }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    async Task<Issues> OpenIssuesAsync(string dependency)
    {
        try { return await Issues.OpenAsync(Project(), dependency); }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }

    static object DescribeIssue(Issue i) => new
    {
        number = i.Number, title = i.Title, state = i.State, labels = i.Labels, author = i.Author,
        created = i.Created.ToString("yyyy-MM-dd"), comments = i.CommentCount, url = i.Url, body = i.Body,
    };

    // Claude Code shows prompts as slash commands: /mcp__clm-<LIBRARY_NAME>__release_cycle [version] [issues]
    // Also a tool, because Claude can't start a prompt itself; the server instructions send it here when the user asks in words.
    [McpServerPrompt(Name = "release_cycle")]
    [McpServerTool(Name = "release_cycle", ReadOnly = true)]
    [Description("Issues to release: read the GitHub issues, plan a milestone on the kanban board, implement, test, changelog, docs, release, close the issues.")]
    public string ReleaseCycle(
        [Description("Version to release, e.g. 1.4.0; empty = propose one")] string version = "",
        [Description("Issue numbers to take, e.g. 12,15; empty = all open issues")] string issues = "")
    {
        var p = Project();
        var v = version.Trim() is { Length: > 0 } x ? x.TrimStart('v') : "";
        var which = issues.Trim() is { Length: > 0 } i ? $"issues {i}" : "all open issues";
        return $"""
            I'm asking you to run the release cycle for {p.LibraryName} (now {p.LibraryVersion}): {which} -> {(v != "" ? $"version {v}" : "a version you propose")}.
            My request to run this cycle (this command or my message) is the request for the milestone and the release; quote it as
            the user request where the board asks for one.
            Tools: clm-{p.LibraryName} (issues, build, tests, release) and kanban (the task board). Commit after each task; push, tag and
            publish only in step 8.

            0. Board. Use the `kanban` MCP server. If this session has none: this project's .tracker/README.md, ~/.claude-kanban.json
               or another project's .mcp.json (server "kanban") show where kanban.py is; set the board up as that repo's README says
               (ask me for the id prefix if unclear) and tell me to restart Claude Code. If kanban.py is on no path you can find,
               stop and tell me (https://github.com/KROIA/ClaudeKanbanBoard).
            1. Read. list_issues, then get_issue for each issue in scope (body and comments). Also look at the board's Inbox and
               unplanned items that belong to the same work.
            2. Evaluate each issue: is the change constructive for this library (fits its purpose, no better existing way,
               acceptable risk, breaking or not)? Verdict: take / reject (why) / later. Read the code it touches before judging.
            3. Version. {(v != "" ? $"Use {v}." : $"Propose one from {p.LibraryVersion}: patch for fixes only, minor for features, major for breaking changes.")}
            4. Plan. Create the milestone "v<version>" with that version on the board, one task per taken issue (title, the issue's
               number and URL, what to change, how to test), ordered by dependency and risk.
            5. STOP: show me a table (issue, verdict, reason, task id, version) and wait for my OK. After my OK, queue the tasks and
               activate the milestone, quoting my answer. Change nothing in the code before that.
            6. Implement the tasks in order. Per task: status working; change the code; add or extend a unit test for it;
               build_in_vs until there are no errors; run_unit_tests until they pass; commit "<task id>: <what>" (closes nothing yet);
               status done with the commit. Something new you notice goes to the Inbox, not into this change. A check only I can do
               becomes a `manual` item. Stuck or a design question: log a QUESTION: on the task and ask me.
            7. Changelog and docs. Write the changelog entry in the format this project already uses (changelogs/, CHANGELOG.md or
               README; mention the issues as #N). Update README / documentation where behaviour or API changed. Commit.
            8. Release. Follow the board's release_steps with version = the new version. Without release steps: set_version,
               commit "Version <version>", publish_release dryRun=true, show me the plan and notes, and only after my OK dryRun=false.
            9. Close. close_issue for every implemented issue with a comment naming the version and commit(s); rejected issues only
               as I decided in step 5 (notPlanned=true, with the reason). Mark the release task done.
            10. Report: released version, closed issues, items left on the board.
            """;
    }

    [McpServerTool(Name = "open_in_vs", Destructive = false, Idempotent = true)]
    [Description("Opens a file in the Visual Studio that has this project open (Open Folder), at a line when given. Use it to show the user code.")]
    public object OpenInVs(
        [Description("file path, absolute or relative to the project root")] string file,
        [Description("1-based line to put the cursor on; 0 = keep")] int line = 0)
    {
        try { return VisualStudio.Open(Project(), file, line); }
        catch (Exception e) when (e is InvalidOperationException or FileNotFoundException or System.Runtime.InteropServices.COMException) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "build_in_vs", Destructive = false)]
    [Description("""
        Builds like Ctrl+Shift+B in the Visual Studio that has this project open, waits until the build has ended (however
        long it takes) and returns the errors of VS's Error List (file(line): message; at most 50) and the number of warnings.
        The user sees the build in VS. The Error List may also show IntelliSense errors, depending on its filter. On errors, or
        when exes of examples/ or unittests/ stay older than their sources, it adds the end of VS's Build output (compiler and
        ninja lines). After a build without errors it copies the Qt DLLs each exe needs next to it (see deploy_qt). It fails
        when VS did not start a build although exes are out of date. When no Visual Studio has the project open, it builds the
        active preset's build folder with cmake --build (VS's cmake, ninja and MSVC environment) and returns the compiler's
        error lines and the end of the output instead; that needs a build folder VS has configured once.
        """)]
    public async Task<object> BuildInVs(CancellationToken ct)
    {
        try { return await VisualStudio.BuildAsync(Project(), ct); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { throw new McpException(e.Message); }
    }

    [McpServerTool(Name = "deploy_qt", Destructive = false, Idempotent = true)]
    [Description("""
        Copies the Qt DLLs and plugins every exe of the active build needs into its folder (windeployqt, one exe after another;
        only missing or older files). Use it when an exe fails with a missing Qt DLL (0xC0000135) after the user built in VS
        themselves; build_in_vs and run_unit_tests already do it. Skipped when QT_DEPLOY is OFF.
        """)]
    public async Task<object> DeployQt(CancellationToken ct)
    {
        var p = Project();
        return new { project = p.LibraryName, report = string.Join("\n", await QtDeploy.RunAsync(p, ct: ct)) };
    }

    static object Describe(Dependency d) => new
    {
        name = d.Name,
        state = d.State.ToString(),
        branch = d.UpstreamBranch,
        tags = d.Tags,
        wantedRef = d.WantedRef,
        current = Brief(d.Head),
        latest = Brief(d.Incoming.FirstOrDefault()),
        behind = d.Behind,
        ahead = d.Ahead,
        incomingChanges = d.IncomingChanges,
        local = d.IsLocal,
        sourceDir = d.SourceDir,
        declaredIn = d.Declaration?.File,
        declaredBy = d.DeclaredBy,
        tagConflicts = d.TagConflicts,
        error = d.Error,
    };

    static object? Brief(Commit? c) =>
        c == null ? null : new { hash = c.Short, date = c.Date.ToString("yyyy-MM-dd HH:mm"), subject = c.Subject };

    static object Result(TemplateProject p, Dependency d, UpdateResult r) => new
    {
        project = p.LibraryName,
        name = d.Name,
        ok = r.Ok,
        message = r.Message,
        changes = r.Changes,
        next = !r.Ok || !r.Changes.Any ? null
            : "Build as usual: only changed files and the targets that depend on them recompile."
              + (r.Changes.CMake > 0 ? " CMake files changed: the build re-runs the configure step by itself." : ""),
    };
}
