using System.Runtime.Serialization;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.Extensibility.Shell.FileDialog;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.ProjectSystem.Query;
using CmakeLibManager.Core;

namespace CmakeLibManager.VS;

/// <summary>Remote UI control; its XAML is the embedded resource CmakeLibManager.VS.DependenciesControl.xaml.</summary>
internal sealed class DependenciesControl(DependenciesViewModel viewModel) : RemoteUserControl(viewModel);

[DataContract]
internal sealed class DependenciesViewModel : NotifyPropertyChangedObject
{
    readonly VisualStudioExtensibility vs;
    readonly SemaphoreSlim gate = new(1, 1);
    string? chosenFolder;
    TemplateProject? project;
    Dictionary<string, Dependency> deps = [];
    (string Root, DateTime Time) lastFetch;
    List<CatalogEntry> catalog = [];
    List<Consumer> consumers = [];
    string? consumersOf;   // project root the consumers were searched for
    BuildImpact? impact;
    readonly HashSet<string> mcpChecked = new(StringComparer.OrdinalIgnoreCase);
    static bool updateChecked;   // once per VS session
    AvailableUpdate? update;

    public string? ProjectRoot => project?.Root;
    public bool FetchDue => project != null && (lastFetch.Root != project.Root || DateTime.Now - lastFetch.Time > TimeSpan.FromMinutes(5));

    public DependenciesViewModel(VisualStudioExtensibility vs)
    {
        this.vs = vs;
        RefreshCommand = new AsyncCommand((_, ct) => LoadAsync(fetch: true, ct));
        UpdateAllCommand = new AsyncCommand((_, ct) => RunAsync("Update all", async () =>
        {
            var lines = new List<string>();
            foreach (var d in deps.Values.Where(d => d.State is DepState.Behind or DepState.Retarget))
                lines.Add(Describe(d, await d.UpdateAsync()));
            return lines.Count == 0 ? "Nothing to update." : string.Join("\n", lines) + BuildHint;
        }, ct));
        ChooseFolderCommand = new AsyncCommand(async (_, ct) =>
        {
            var folder = await vs.Shell().ShowOpenFolderDialogAsync(new FolderDialogOptions { Title = "Template project folder" }, ct);
            if (folder == null) return;
            chosenFolder = folder;
            await LoadAsync(fetch: true, ct);
        });
        ShowCatalogCommand = new AsyncCommand((_, ct) =>
        {
            Panel(catalog: true);
            return RunAsync("Loading the template's catalog", async () =>
            {
                var (entries, error) = await Catalog.LoadAsync();
                catalog = entries;
                return error ?? "Add copies the dependency's .cmake file into dependencies/. The next build downloads it.";
            }, ct);
        });
        HideCommand = new AsyncCommand((_, _) => { Panel(); return Task.CompletedTask; });
        ShowConsumersCommand = new AsyncCommand((_, ct) =>
        {
            Panel(consumers: true);
            return RunAsync("Looking for projects that use this library", async () =>
            {
                consumers = await Consumers.FindAsync(project!, fetch: true);
                consumersOf = project.Root;
                return $"{consumers.Count} project{(consumers.Count == 1 ? "" : "s")} in {Path.GetDirectoryName(project!.Root)} use{(consumers.Count == 1 ? "s" : "")} {project.LibraryName}.";
            }, ct);
        });
        ShowReleaseCommand = new AsyncCommand((_, _) => { Panel(release: true); return Task.CompletedTask; });
        ShowProjectCommand = new AsyncCommand((_, _) => { Panel(project: true); return Task.CompletedTask; });
        ShowSettingsCommand = new AsyncCommand((_, _) =>
        {
            Panel(settings: true);
            allowOtherOwners = UserSettings.Load().AllowIssuesOnOtherOwners;   // may have been changed in another VS
            RaiseNotifyPropertyChangedEvent(nameof(AllowIssuesOnOtherOwners));
            return Task.CompletedTask;
        });
        FreezeCommand = new AsyncCommand((_, ct) => RunAsync("Freeze", async () =>
        {
            var lines = Release.Freeze(deps.Values);
            await ReloadAsync();
            return lines.Count == 0 ? "Nothing to freeze: every GIT_TAG is already a tag or commit."
                : string.Join("\n", lines) + "\nCommit the .cmake files with the release, then Unfreeze to follow the branches again.";
        }, ct));
        UnfreezeCommand = new AsyncCommand((_, ct) => RunAsync("Unfreeze", async () =>
        {
            var lines = Release.Unfreeze(project!);
            await ReloadAsync();
            return lines.Count == 0 ? "Nothing is frozen." : string.Join("\n", lines);
        }, ct));
        BumpPatchCommand = new AsyncCommand((_, ct) => SetVersionAsync("patch", ct));
        BumpMinorCommand = new AsyncCommand((_, ct) => SetVersionAsync("minor", ct));
        BumpMajorCommand = new AsyncCommand((_, ct) => SetVersionAsync("major", ct));
        InstallUpdateCommand = new AsyncCommand((_, ct) => InstallUpdateAsync(ct));
        UpdatePageCommand = new AsyncCommand((_, _) =>
        {
            if (update != null) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(update.PageUrl) { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        });
        PublishCommand = new AsyncCommand(async (_, ct) =>
        {
            // The plan (checks, notes) first, then the user's OK: a push and a public release can't be taken back.
            (bool Ok, List<string> Lines) plan = default;
            await RunAsync("Checking the release", async () => { plan = await Release.PublishAsync(project!, null, dryRun: true); return string.Join("\n", plan.Lines); }, ct);
            if (!plan.Ok) return;
            var text = string.Join("\n", plan.Lines.SkipLast(1)).Split('\n');   // the last line tells clm / Claude how to go on
            if (!await vs.Shell().ShowPromptAsync(string.Join("\n", text.Take(40)) + (text.Length > 40 ? "\n…" : "") + "\n\nPublish now? This pushes and creates a public release.",
                PromptOptions.OKCancel, ct))
            {
                Message = "Not published.";
                return;
            }
            await RunAsync("Publishing", async () =>
            {
                var (_, lines) = await Release.PublishAsync(project!, null, dryRun: false);
                await ReloadAsync();
                return string.Join("\n", lines);
            }, ct);
        });
    }

    void Panel(bool catalog = false, bool consumers = false, bool release = false, bool settings = false, bool project = false) =>
        (ShowCatalog, ShowConsumers, ShowRelease, ShowSettings, ShowProject) = (catalog, consumers, release, settings, project);   // one at a time

    [DataMember] public AsyncCommand PublishCommand { get; }
    [DataMember] public AsyncCommand InstallUpdateCommand { get; }
    [DataMember] public AsyncCommand UpdatePageCommand { get; }
    string updateText = "";
    [DataMember] public string UpdateText { get => updateText; set => SetProperty(ref updateText, value); }
    bool hasUpdate;
    [DataMember] public bool HasUpdate { get => hasUpdate; set => SetProperty(ref hasUpdate, value); }
    bool canInstallUpdate;
    [DataMember] public bool CanInstallUpdate { get => canInstallUpdate; set => SetProperty(ref canInstallUpdate, value); }
    [DataMember] public AsyncCommand ShowProjectCommand { get; }
    bool showProject;
    [DataMember] public bool ShowProject { get => showProject; set => SetProperty(ref showProject, value); }
    [DataMember] public ObservableList<ProjectSettingRow> ProjectRows { get; } = [];

    [DataMember] public AsyncCommand RefreshCommand { get; }
    [DataMember] public AsyncCommand UpdateAllCommand { get; }
    [DataMember] public AsyncCommand ChooseFolderCommand { get; }
    [DataMember] public AsyncCommand ShowCatalogCommand { get; }
    [DataMember] public AsyncCommand HideCommand { get; }
    [DataMember] public AsyncCommand ShowConsumersCommand { get; }
    [DataMember] public AsyncCommand ShowReleaseCommand { get; }
    [DataMember] public AsyncCommand ShowSettingsCommand { get; }
    bool showSettings;
    [DataMember] public bool ShowSettings { get => showSettings; set => SetProperty(ref showSettings, value); }
    bool allowOtherOwners = UserSettings.Load().AllowIssuesOnOtherOwners;
    /// <summary>Saved to %LOCALAPPDATA%\CmakeLibManager\settings.json, which clm (Claude's MCP server) reads; only changed here.</summary>
    [DataMember]
    public bool AllowIssuesOnOtherOwners
    {
        get => allowOtherOwners;
        set
        {
            if (!SetProperty(ref allowOtherOwners, value)) return;
            var settings = UserSettings.Load();
            settings.AllowIssuesOnOtherOwners = value;
            try { settings.Save(); Message = value ? "Claude may now create issues in other owners' GitHub repos." : "Issues only in repos of the project's own owner."; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Message = $"Settings not saved: {e.Message}"; }
        }
    }
    [DataMember] public AsyncCommand FreezeCommand { get; }
    [DataMember] public AsyncCommand UnfreezeCommand { get; }
    [DataMember] public AsyncCommand BumpPatchCommand { get; }
    [DataMember] public AsyncCommand BumpMinorCommand { get; }
    [DataMember] public AsyncCommand BumpMajorCommand { get; }
    [DataMember] public ObservableList<ConsumerRow> ConsumerRows { get; } = [];
    string consumersNote = "";
    [DataMember] public string ConsumersNote { get => consumersNote; set => SetProperty(ref consumersNote, value); }
    bool hasConsumersNote;
    [DataMember] public bool HasConsumersNote { get => hasConsumersNote; set => SetProperty(ref hasConsumersNote, value); }
    bool showConsumers;
    [DataMember] public bool ShowConsumers { get => showConsumers; set => SetProperty(ref showConsumers, value); }
    bool showRelease;
    [DataMember] public bool ShowRelease { get => showRelease; set => SetProperty(ref showRelease, value); }
    string version = "";
    /// <summary>LIBRARY_VERSION; typing a new one sets it in CMakeLists.txt.</summary>
    [DataMember]
    public string Version
    {
        get => version;
        set { if (SetProperty(ref version, value) && project != null && value != project.LibraryVersion) _ = SetVersionAsync(value, CancellationToken.None); }
    }
    [DataMember] public ObservableList<DependencyRow> Rows { get; } = [];
    [DataMember] public ObservableList<CatalogRow> CatalogRows { get; } = [];
    bool showCatalog;
    [DataMember] public bool ShowCatalog { get => showCatalog; set => SetProperty(ref showCatalog, value); }

    string header = "";
    [DataMember] public string Header { get => header; set => SetProperty(ref header, value); }
    string message = "";
    [DataMember] public string Message { get => message; set => SetProperty(ref message, value); }
    bool idle = true;
    [DataMember] public bool Idle { get => idle; set => SetProperty(ref idle, value); }

    const string BuildHint = "\nBuild as usual: only changed files and the targets that depend on them recompile.";

    /// <summary>Finds the project of the open folder and fills the table. False when no template project is open.</summary>
    public async Task<bool> LoadAsync(bool fetch, CancellationToken ct)
    {
        if (!updateChecked) { updateChecked = true; _ = CheckForUpdateAsync(); }
        await gate.WaitAsync(ct);
        Idle = false;
        try
        {
            var candidates = await CandidateFoldersAsync(ct);
            project = candidates.Select(TemplateProject.Find).FirstOrDefault(p => p != null);
            if (project == null)
            {
                Header = "No template project open";
                Message = "Looked in: " + (candidates.Count == 0 ? "(no open folder)" : string.Join(", ", candidates))
                    + "\nA template project has '## Template version:' in its root CMakeLists.txt. Use 'Choose folder…' to pick one.";
                Rows.Clear();
                deps = [];
                return false;
            }

            Header = $"{project.LibraryName} {project.LibraryVersion}   template {project.TemplateVersion}   preset {project.ActivePreset ?? "?"}";
            var mcp = RegisterMcpOnce();
            Version = project.LibraryVersion;
            if (project.DependencyCacheDir == null)
            {
                Message = "Not configured yet (no CMakeCache.txt under build/ or out/build/). Configure the project once." + mcp;
                Rows.Clear();
                deps = [];
                return true;
            }

            Message = fetch ? "Fetching…" : "";
            await ReadDependenciesAsync(fetch);
            if (fetch) lastFetch = (project.Root, DateTime.Now);
            ShowRows();
            var behind = deps.Values.Count(d => d.State is DepState.Behind or DepState.Retarget);
            Message = (behind == 0 ? "Everything is up to date." : $"{behind} dependenc{(behind == 1 ? "y" : "ies")} can be updated.")
                + (lastFetch.Root == project.Root ? $"  Fetched {lastFetch.Time:HH:mm}." : "  Not fetched yet.") + mcp;
            return true;
        }
        catch (Exception e)
        {
            Message = "Error: " + e.Message;
            return project != null;
        }
        finally
        {
            Idle = true;
            gate.Release();
        }
    }

    async Task ReadDependenciesAsync(bool fetch)
    {
        var list = project!.GetDependencies();
        await Task.WhenAll(list.Select(d => d.RefreshAsync(fetch)));
        deps = list.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        impact = deps.Values.Any(d => d.IncomingFiles.Count > 0) ? await BuildImpact.LoadAsync(project) : null;
    }

    /// <summary>
    /// Once per session: puts the clm.exe this extension brings where .mcp.json starts it, then adds the project's server
    /// to its .mcp.json (once per project). Returns a note for the message line.
    /// </summary>
    string RegisterMcpOnce()
    {
        if (!mcpChecked.Add(project!.Root)) return "";
        try
        {
            if (mcpChecked.Count == 1)
            {
                // Next to CmakeLibManager.VS.dll (Release VSIX only); the extension host's own folder is elsewhere.
                var bundled = Path.Combine(Path.GetDirectoryName(typeof(DependenciesViewModel).Assembly.Location)!, "clm", "clm.exe");
                if (File.Exists(bundled)) ClmInstall.Ensure(bundled);
            }
            if (!File.Exists(ClmInstall.Target)) return "";
            return project.RegisterMcpServer() switch
            {
                McpRegistration.Added => $"\nAdded the '{project.McpServerKey}' server to .mcp.json: Claude Code in this folder can now check and update dependencies, and open files and build in this Visual Studio.",
                McpRegistration.Updated => $"\n.mcp.json: the old 'tdeps-{project.LibraryName}' server is now '{project.McpServerKey}'. Restart Claude Code in this folder and approve it.",
                _ => "",
            };
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return $"\nclm / .mcp.json left unchanged: {e.Message}";
        }
    }

    /// <summary>Looks for a newer release of this extension on GitHub; shows the update line when there is one.</summary>
    async Task CheckForUpdateAsync()
    {
        try
        {
            update = await SelfUpdate.CheckAsync(typeof(DependenciesViewModel).Assembly.GetName().Version!);
            if (update == null) return;
            UpdateText = $"CmakeLibManager {update.Version} is available (installed: {typeof(DependenciesViewModel).Assembly.GetName().Version!.ToString(3)}).";
            (HasUpdate, CanInstallUpdate) = (true, true);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            /* offline or GitHub unreachable: no update line, the next VS session tries again */
        }
    }

    /// <summary>
    /// Downloads the VSIX and starts a waiter that installs it once every Visual Studio has closed. The waiter is started
    /// through WMI, so it is not a child of this extension host and outlives VS. The next VS start brings the new clm.exe,
    /// and the running clm MCP servers switch to it by themselves.
    /// </summary>
    async Task InstallUpdateAsync(CancellationToken ct)
    {
        if (update == null || !CanInstallUpdate) return;
        CanInstallUpdate = false;
        try
        {
            UpdateText = $"Downloading CmakeLibManager {update.Version}…";
            var vsix = await SelfUpdate.DownloadAsync(update, ct);
            var ideDir = System.Diagnostics.Process.GetProcessesByName("devenv")
                .Select(p => { try { return Path.GetDirectoryName(p.MainModule!.FileName); } catch { return null; } finally { p.Dispose(); } })
                .FirstOrDefault(d => d != null && File.Exists(Path.Combine(d, "VSIXInstaller.exe")))
                ?? throw new InvalidOperationException("VSIXInstaller.exe not found next to devenv.exe.");
            var script = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(SelfUpdate.InstallWhenClosedCommand(ideDir, vsix, update.Version)));
            using var startup = new System.Management.ManagementClass("Win32_ProcessStartup").CreateInstance();
            startup["ShowWindow"] = (ushort)0;   // hidden
            using var processes = new System.Management.ManagementClass("Win32_Process");
            var result = processes.InvokeMethod("Create", [$"powershell.exe -NoProfile -ExecutionPolicy Bypass -EncodedCommand {script}", null, startup, null]);
            if (Convert.ToInt32(result) != 0) throw new InvalidOperationException($"could not start the installer (Win32_Process.Create returned {result}).");
            UpdateText = $"CmakeLibManager {update.Version} is downloaded. Close Visual Studio (every window) and accept the admin prompt: "
                + "the Visual Studio Installer then installs it (it changes only this extension) and a message says when it is done.";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            UpdateText = $"Update failed: {e.Message}  Install it by hand from the release page.";
            CanInstallUpdate = true;
        }
    }

    internal Task AddAsync(CatalogEntry entry, CancellationToken ct) => RunAsync($"Adding {entry.Name}", async () =>
    {
        project!.AddDependency(entry);
        await ReloadAsync();
        return $"Added {entry.Name} (dependencies/{Path.GetFileName(entry.File)}). The next build re-runs CMake and downloads it.";
    }, ct);

    internal async Task RemoveAsync(string name, string file, CancellationToken ct)
    {
        var ok = await vs.Shell().ShowPromptAsync(
            $"Remove {name} from {project!.LibraryName}?\n\nThis deletes dependencies/{Path.GetFileName(file)}. The next build re-runs CMake without it; "
            + "code that still uses it will no longer build. Its clone stays in the dependency cache, so adding it again downloads nothing.",
            PromptOptions.OKCancel, ct);
        if (!ok) return;
        await RunAsync($"Removing {name}", async () =>
        {
            project.RemoveDependency(Path.GetFileNameWithoutExtension(file));
            await ReloadAsync();
            return $"Removed {name}. The next build re-runs CMake without it.";
        }, ct);
    }

    Task SetVersionAsync(string to, CancellationToken ct) => RunAsync("Version", async () =>
    {
        var from = project!.LibraryVersion;
        var v = Release.SetVersion(project, to);
        await ReloadAsync();
        Version = v;
        return $"{project.LibraryName} {from} -> {v} (LIBRARY_VERSION in CMakeLists.txt). The next build re-runs CMake by itself.";
    }, ct);

    internal Task UpdateConsumerAsync(Consumer c, CancellationToken ct) => RunAsync($"Updating {c.Dependency.Name} in {c.Project.LibraryName}", async () =>
    {
        await c.Dependency.RefreshAsync(fetch: false);
        var r = await c.Dependency.UpdateAsync();
        return $"{c.Project.LibraryName}: {Describe(c.Dependency, r)}" + (r.Ok && r.Changes.Any ? $"\nBuild {c.Project.LibraryName} as usual: only what changed recompiles." : "");
    }, ct);

    async Task ReloadAsync()
    {
        project = TemplateProject.Find(project!.Root) ?? project;
        await ReadDependenciesAsync(fetch: false);
    }

    internal Task UpdateAsync(string name, CancellationToken ct) => RunAsync(name, async () =>
    {
        var d = deps[name];
        await d.RefreshAsync(fetch: false);   // update to what the table showed, not to whatever was pushed since
        var r = await d.UpdateAsync();
        return Describe(d, r) + (r.Ok && r.Changes.Any ? BuildHint : "");
    }, ct);

    internal Task RevertAsync(string name, CancellationToken ct) => RunAsync(name, async () =>
    {
        var d = deps[name];
        await d.RefreshAsync(fetch: false);
        var r = await d.RevertAsync();
        return Describe(d, r) + (r.Ok && r.Changes.Any ? BuildHint : "");
    }, ct);

    /// <summary>Called by a settings checkbox or text box: new default in the .cmake file and in the build caches.</summary>
    internal void ApplySetting(string name, string value) => _ = RunAsync(name, () =>
    {
        var builds = project!.SetSetting(name, value);
        project = TemplateProject.Find(project.Root) ?? project;   // re-read the new values
        return Task.FromResult($"{name} = {value} in its .cmake file"
            + (builds.Count > 0 ? $" and in the cache of {string.Join(", ", builds)}" : "")
            + ".\nThe next build re-runs CMake by itself.");
    }, CancellationToken.None);

    /// <summary>Called by a project setting control: CMakeLists.txt (and presets / caches where those win).</summary>
    internal void ApplyProjectSetting(string name, string value) => _ = RunAsync(name, () =>
    {
        var changed = ProjectSettings.Set(project!, name, value);
        project = TemplateProject.Find(project.Root) ?? project;
        return Task.FromResult($"{name} = {value} in {string.Join(", ", changed)}.\nThe next build re-runs CMake by itself"
            + (name is "CMAKE_CXX_STANDARD" or "QT_MODULES" ? " and recompiles the project." : "."));
    }, CancellationToken.None);

    async Task RunAsync(string what, Func<Task<string>> action, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        Idle = false;
        Message = $"{what}…";
        try { Message = await action(); }
        catch (Exception e) { Message = $"{what}: error: {e.Message}"; }
        finally
        {
            ShowRows();
            Idle = true;
            gate.Release();
        }
    }

    static string Describe(Dependency d, UpdateResult r) =>
        r.Ok ? $"{d.Name}: {r.Message}{(r.Changes.Any ? $"  ({r.Changes})" : "")}" : $"{d.Name}: not changed - {r.Message}";

    /// <summary>One node per dependency, plus one per dependencies/*.cmake file without LIB_NAME (e.g. OpenSSL); and the catalog.</summary>
    void ShowRows()
    {
        var open = Rows.Where(r => r.Expanded).Select(r => r.Name).ToHashSet();
        var commits = Rows.Where(r => r.ShowCommits).Select(r => r.Name).ToHashSet();
        Rows.Clear();
        CatalogRows.Clear();
        ProjectRows.Clear();
        if (project == null) return;
        foreach (var s in ProjectSettings.Read(project)) ProjectRows.Add(new ProjectSettingRow(s, this));
        var files = project.DependencyFiles();
        var byFile = project.Settings.ToLookup(s => s.File, StringComparer.OrdinalIgnoreCase);
        var nodes = deps.Values.Select(d => new DependencyRow(d.Name, d, d.Declaration?.File, byFile[d.Declaration?.File ?? ""], project, this)
            { Rebuild = impact != null && d.IncomingFiles.Count > 0 ? impact.Describe(d.IncomingFiles) : "" }).ToList();
        var used = deps.Values.Select(d => d.Declaration?.File).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        nodes.AddRange(files.Where(f => !used.Contains(f))
            .Select(f => new DependencyRow(Path.GetFileNameWithoutExtension(f), null, f, byFile[f], project, this)));
        var have = files.Select(Path.GetFileNameWithoutExtension).Append(project.LibraryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in catalog.Where(e => !have.Contains(e.Name))) CatalogRows.Add(new CatalogRow(e, this));
        ConsumerRows.Clear();
        var searched = consumersOf == project.Root;
        foreach (var c in searched ? consumers : []) ConsumerRows.Add(new ConsumerRow(c, this));
        ConsumersNote = searched && consumers.Count == 0 ? $"No template project in {Path.GetDirectoryName(project.Root)} uses {project.LibraryName}." : "";
        HasConsumersNote = ConsumersNote.Length > 0;
        foreach (var n in nodes.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            n.Expanded = open.Contains(n.Name);
            n.ShowCommits = commits.Contains(n.Name);
            Rows.Add(n);
        }
    }

    /// <summary>The open folder (VS reports it as the solution directory), then a folder picked by hand.</summary>
    async Task<List<string>> CandidateFoldersAsync(CancellationToken ct)
    {
        var result = new List<string>();
        try
        {
            var solutions = await vs.Workspaces().QuerySolutionAsync(s => s.With(x => x.Directory).With(x => x.Path), ct);
            foreach (var s in solutions)
            {
                if (!string.IsNullOrEmpty(s.Directory)) result.Add(s.Directory);
                if (!string.IsNullOrEmpty(s.Path)) result.Add(Directory.Exists(s.Path) ? s.Path : Path.GetDirectoryName(s.Path)!);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { /* no solution or folder open */ }
        if (chosenFolder != null) result.Add(chosenFolder);
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>A tree node: a dependency (state, update) and its settings, or a settings-only .cmake file.</summary>
[DataContract]
internal sealed class DependencyRow : NotifyPropertyChangedObject
{
    public DependencyRow(string name, Dependency? d, string? file, IEnumerable<Setting> settings, TemplateProject project, DependenciesViewModel owner)
    {
        Name = name;
        State = d?.StateText ?? "";
        Note = d?.Note ?? "";
        Via = d?.DeclaredBy ?? "";
        if (d?.Head is { } head)
            Current = $"{head.Short}  {head.Date:yyyy-MM-dd}" + (d.UpstreamBranch is { } branch ? $"  {branch}" : "");
        if (d?.Incoming is [var latest, ..])
        {
            Latest = $"{latest.Short}  {latest.Date:yyyy-MM-dd}";
            Changes = $"{d.Incoming.Count} new commit{(d.Incoming.Count == 1 ? "" : "s")}: {d.IncomingChanges}";
            Commits = string.Join("\n", d.Incoming.Select(c => $"{c.Short}  {c.Date:MM-dd}  {c.Subject}  ({c.Author})"));
        }
        CanUpdate = d?.State is DepState.Behind or DepState.Retarget;
        CanRevert = d is { CanRevert: true, IsLocal: false };
        Attention = d?.State is DepState.Behind or DepState.Retarget or DepState.Dirty or DepState.Diverged or DepState.Error;
        foreach (var s in settings) Settings.Add(new SettingRow(s, project.CacheOverride(s), owner));
        UpdateCommand = new AsyncCommand((_, ct) => owner.UpdateAsync(Name, ct));
        RevertCommand = new AsyncCommand((_, ct) => owner.RevertAsync(Name, ct));
        // Only the project's own dependency files; transitive ones belong to the dependency that declares them.
        CanRemove = file != null && string.Equals(Path.GetDirectoryName(file), project.DependenciesDir, StringComparison.OrdinalIgnoreCase);
        RemoveCommand = new AsyncCommand((_, ct) => CanRemove ? owner.RemoveAsync(Name, file!, ct) : Task.CompletedTask);
        RemoveToolTip = $"Remove this dependency: deletes dependencies/{Path.GetFileName(file)} (asks first).\nThe next build re-runs CMake without it. Its clone stays in the dependency cache.";
        // GIT_REPO as fetched. Only http(s): the value comes from a .cmake file and is handed to the shell.
        if (Uri.TryCreate(d?.Declaration?.GitRepo, UriKind.Absolute, out var repo) && repo.Scheme is "http" or "https")
            GitUrl = repo.AbsoluteUri;
        OpenGitCommand = new AsyncCommand((_, _) =>
        {
            if (HasGitUrl) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(GitUrl) { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        });
    }

    [DataMember] public string Name { get; }
    [DataMember] public string State { get; }
    [DataMember] public string Note { get; }
    [DataMember] public bool HasNote => Note.Length > 0;
    [DataMember] public string Via { get; }
    [DataMember] public bool HasVia => Via.Length > 0;
    [DataMember] public string Current { get; } = "";
    [DataMember] public bool HasCurrent => Current.Length > 0;
    [DataMember] public string Latest { get; } = "";
    [DataMember] public bool HasLatest => Latest.Length > 0;
    [DataMember] public string Rebuild { get; init; } = "";
    [DataMember] public bool HasRebuild => Rebuild.Length > 0;
    [DataMember] public string Changes { get; } = "";
    [DataMember] public string Commits { get; } = "";
    [DataMember] public bool HasCommits => Commits.Length > 0;
    [DataMember] public bool CanUpdate { get; }
    [DataMember] public bool CanRevert { get; }
    [DataMember] public bool Attention { get; }
    [DataMember] public ObservableList<SettingRow> Settings { get; } = [];
    [DataMember] public bool HasSettings => Settings.Count > 0;
    [DataMember] public AsyncCommand UpdateCommand { get; }
    [DataMember] public AsyncCommand RevertCommand { get; }
    [DataMember] public bool CanRemove { get; }
    [DataMember] public AsyncCommand RemoveCommand { get; }
    [DataMember] public string RemoveToolTip { get; }
    [DataMember] public string GitUrl { get; } = "";
    [DataMember] public bool HasGitUrl => GitUrl.Length > 0;
    [DataMember] public string GitToolTip => "Open the repository in the web browser (the URL the dependency is fetched from):\n" + GitUrl;
    [DataMember] public AsyncCommand OpenGitCommand { get; }

    bool expanded;
    [DataMember] public bool Expanded { get => expanded; set => SetProperty(ref expanded, value); }
    bool showCommits;
    [DataMember] public bool ShowCommits { get => showCommits; set => SetProperty(ref showCommits, value); }
}

/// <summary>Child node: a checkbox for ON/OFF settings, a text box for paths and strings. Changing it applies it.</summary>
[DataContract]
internal sealed class SettingRow : NotifyPropertyChangedObject
{
    readonly DependenciesViewModel owner;

    public SettingRow(Setting s, string? cacheOverride, DependenciesViewModel owner)
    {
        this.owner = owner;
        Name = s.Name;
        IsBool = s.IsBool;
        on = s.IsOn;
        text = s.Value;
        ToolTip = (s.Doc is { Length: > 0 } ? s.Doc + "\n" : "") + $"Default in {Path.GetFileName(s.File)}; changing it also updates the build cache.";
        Note = cacheOverride == null ? "" : $"the build still uses {(cacheOverride == "" ? "an empty value" : cacheOverride)} (cached)";
    }

    [DataMember] public string Name { get; }
    [DataMember] public bool IsBool { get; }
    [DataMember] public bool IsText => !IsBool;
    [DataMember] public string ToolTip { get; }
    [DataMember] public string Note { get; }
    [DataMember] public bool HasNote => Note.Length > 0;

    bool on;
    [DataMember] public bool On { get => on; set { if (SetProperty(ref on, value)) owner.ApplySetting(Name, value ? "ON" : "OFF"); } }
    string text;
    [DataMember] public string Text { get => text; set { if (SetProperty(ref text, value)) owner.ApplySetting(Name, value); } }
}

/// <summary>A project setting: checkbox (bool), combo box (C++ standard) or Qt module chips plus an "add" combo box. Changing it applies it.</summary>
[DataContract]
internal sealed class ProjectSettingRow : NotifyPropertyChangedObject
{
    readonly DependenciesViewModel owner;
    readonly IReadOnlyList<string> items;

    public ProjectSettingRow(ProjectSetting s, DependenciesViewModel owner)
    {
        this.owner = owner;
        items = s.Items;
        Name = s.Name;
        IsBool = s.Kind == ProjectSettings.Bool;
        IsChoice = s.Kind == ProjectSettings.Choice;
        IsList = s.Kind == ProjectSettings.List;
        ToolTip = s.Doc + "\nIn the root CMakeLists.txt.";
        Note = s.Note ?? "";
        on = s.IsOn;
        choice = s.Value;
        foreach (var c in s.Choices) (IsList ? AddChoices : Choices).Add(c);
        foreach (var i in items) AddChoices.Remove(i);
        foreach (var m in items)
            Modules.Add(new ModuleChip(m, new AsyncCommand((_, _) => { owner.ApplyProjectSetting(Name, string.Join(" ", items.Where(x => x != m))); return Task.CompletedTask; })));
    }

    [DataMember] public string Name { get; }
    [DataMember] public bool IsBool { get; }
    [DataMember] public bool IsChoice { get; }
    [DataMember] public bool IsList { get; }
    [DataMember] public string ToolTip { get; }
    [DataMember] public string Note { get; }
    [DataMember] public bool HasNote => Note.Length > 0;
    [DataMember] public ObservableList<string> Choices { get; } = [];
    [DataMember] public ObservableList<string> AddChoices { get; } = [];
    [DataMember] public ObservableList<ModuleChip> Modules { get; } = [];

    bool on;
    [DataMember] public bool On { get => on; set { if (SetProperty(ref on, value)) owner.ApplyProjectSetting(Name, value ? "ON" : "OFF"); } }
    string choice;
    [DataMember] public string Choice { get => choice; set { if (!string.IsNullOrEmpty(value) && SetProperty(ref choice, value)) owner.ApplyProjectSetting(Name, value); } }
    /// <summary>Picking a module in the "add" combo box adds it.</summary>
    [DataMember]
    public string? AddModule
    {
        get => null;
        set { if (!string.IsNullOrEmpty(value)) owner.ApplyProjectSetting(Name, string.Join(" ", items.Append(value))); }
    }
}

[DataContract]
internal sealed class ModuleChip(string name, AsyncCommand remove)
{
    [DataMember] public string Label { get; } = name + "  ×";
    [DataMember] public string ToolTip { get; } = $"Remove the Qt module {name}. The next build re-runs CMake and recompiles the project.";
    [DataMember] public AsyncCommand RemoveCommand { get; } = remove;
}

/// <summary>A catalog entry that is not a dependency yet.</summary>
[DataContract]
internal sealed class CatalogRow(CatalogEntry entry, DependenciesViewModel owner)
{
    [DataMember] public string Name { get; } = entry.Name;
    [DataMember] public string Description { get; } = entry.Description ?? "";
    [DataMember] public string ToolTip { get; } = (entry.Description is { Length: > 0 } d ? d + "\n\n" : "")
        + $"Add copies {Path.GetFileName(entry.File)} from the template's 'dependencies' branch into dependencies/.\nThe next build re-runs CMake and downloads it.";
    [DataMember] public AsyncCommand AddCommand { get; } = new((_, ct) => owner.AddAsync(entry, ct));
}

/// <summary>Another template project that uses this library; Update moves its copy forward.</summary>
[DataContract]
internal sealed class ConsumerRow(Consumer c, DependenciesViewModel owner)
{
    [DataMember] public string Name { get; } = c.Project.LibraryName;
    [DataMember] public string State { get; } = c.StateText + (c.Dependency.Head is { } h ? $"  {h.Short} {h.Date:yyyy-MM-dd}" : "");
    [DataMember] public string ToolTip { get; } = c.Project.Root + (c.Dependency.DeclaredBy is { } via ? $"\nuses it through {via}" : "");
    [DataMember] public bool CanUpdate { get; } = c.Dependency.State is DepState.Behind or DepState.Retarget;
    [DataMember] public string UpdateToolTip { get; } = $"Move {c.Project.LibraryName}'s copy of {c.Dependency.Name} to the newest commit.\nThe next build of {c.Project.LibraryName} recompiles only what changed.";
    [DataMember] public AsyncCommand UpdateCommand { get; } = new((_, ct) => owner.UpdateConsumerAsync(c, ct));
}
