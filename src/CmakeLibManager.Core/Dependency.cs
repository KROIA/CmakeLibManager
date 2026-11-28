using System.Globalization;
using System.Text.Json.Serialization;

namespace CmakeLibManager.Core;

public sealed record Commit(string Hash, DateTimeOffset Date, string Author, string Subject)
{
    public string Short => Hash.Length > 7 ? Hash[..7] : Hash;
}

/// <summary>Files changed between two commits, grouped by what they mean for the next build.</summary>
public sealed record Changes([property: JsonPropertyName("cmake")] int CMake, int Headers, int Other)
{
    public static readonly Changes None = new(0, 0, 0);
    [JsonIgnore] public bool Any => CMake + Headers + Other > 0;

    public static Changes Classify(IEnumerable<string> files)
    {
        int cmake = 0, headers = 0, other = 0;
        foreach (var f in files)
        {
            var name = Path.GetFileName(f);
            if (name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".cmake", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".cmake.in", StringComparison.OrdinalIgnoreCase)) cmake++;
            else if (Path.GetExtension(name).ToLowerInvariant() is ".h" or ".hpp" or ".hxx" or ".inl") headers++;
            else other++;
        }
        return new Changes(cmake, headers, other);
    }

    public override string ToString() => string.Join(", ", new[]
    {
        Headers > 0 ? $"{Headers} header{(Headers == 1 ? "" : "s")}" : null,
        Other > 0 ? $"{Other} other" : null,
        CMake > 0 ? $"{CMake} cmake" : null,
    }.Where(s => s != null));
}

public enum DepState { UpToDate, Behind, Pinned, Retarget, Dirty, Diverged, Local, NotDownloaded, NoRepo, Error }

public sealed record UpdateResult(bool Ok, string Message, Changes Changes)
{
    public static UpdateResult Fail(string message) => new(false, message, Changes.None);
}

/// <summary>
/// One dependency and its clone (the FetchContent &lt;name&gt;-src folder, or a local folder).
/// Updating never touches the CMake cache: it moves the clone, and Ninja rebuilds only what changed.
/// </summary>
public sealed class Dependency(string name, string? sourceDir, bool isLocal, Declaration? declaration)
{
    public string Name { get; } = name;
    public string? SourceDir { get; } = sourceDir;
    public bool IsLocal { get; } = isLocal;
    public Declaration? Declaration { get; } = declaration;
    /// <summary>The dependency that declares this one (a transitive dependency), null when the project declares it.</summary>
    public string? DeclaredBy { get; init; }
    /// <summary>"tag (declared by)" of every declaration when they ask for different GIT_TAGs, else empty.</summary>
    public IReadOnlyList<string> TagConflicts { get; init; } = [];

    // Filled by RefreshAsync.
    public Commit? Head { get; private set; }
    /// <summary>Tracked remote branch, e.g. "origin/main"; null when pinned to a tag or commit.</summary>
    public string? Upstream { get; private set; }
    public IReadOnlyList<string> Tags { get; private set; } = [];
    public int Ahead { get; private set; }
    public int Behind { get; private set; }
    public bool Dirty { get; private set; }
    /// <summary>Commits on the upstream that the clone does not have yet, newest first.</summary>
    public IReadOnlyList<Commit> Incoming { get; private set; } = [];
    public Changes IncomingChanges { get; private set; } = Changes.None;
    /// <summary>Full paths of the files an update changes (new commits, or the switch to a changed GIT_TAG). BuildImpact turns them into recompiles.</summary>
    public IReadOnlyList<string> IncomingFiles { get; private set; } = [];
    /// <summary>Last git problem (e.g. fetch failed); the rest of the status is still valid.</summary>
    public string? Error { get; private set; }

    public string? UpstreamBranch => Upstream?.Split('/', 2) is [_, var branch] ? branch : null;
    /// <summary>GIT_TAG from the .cmake file.</summary>
    public string? WantedRef => Declaration?.GitTag;
    public string? CurrentRef => UpstreamBranch ?? Tags.FirstOrDefault() ?? Head?.Short;

    /// <summary>
    /// GIT_TAG was changed in the .cmake file but the clone still sits on the old ref.
    /// CMake alone never notices: the template reuses an existing -src folder as is.
    /// </summary>
    public bool NeedsRetarget => !IsLocal && Head != null && WantedRef != null
        && !WantedRef.StartsWith('-')   // would be read as a git option
        && WantedRef != UpstreamBranch && !Tags.Contains(WantedRef)
        && !Head.Hash.StartsWith(WantedRef, StringComparison.OrdinalIgnoreCase);

    public DepState State =>
        Head == null ? (Error != null ? DepState.Error : Declaration is { GitRepo: null } ? DepState.NoRepo : DepState.NotDownloaded)
        : IsLocal ? DepState.Local
        : Dirty ? DepState.Dirty
        : Ahead > 0 ? DepState.Diverged
        : NeedsRetarget ? DepState.Retarget
        : Upstream == null || (WantedRef != null && WantedRef != UpstreamBranch) ? DepState.Pinned   // GIT_TAG is a tag or commit (e.g. frozen)
        : Behind > 0 ? DepState.Behind
        : DepState.UpToDate;

    /// <summary>Short state for tables (CLI, VS tool window).</summary>
    public string StateText => State switch
    {
        DepState.UpToDate => "up to date",
        DepState.Behind => $"{Behind} behind",
        DepState.Pinned => $"pinned {Tags.FirstOrDefault() ?? Head?.Short}",
        DepState.Retarget => $"wants {WantedRef}",
        DepState.Dirty => "local edits!",
        DepState.Diverged => $"{Ahead} local commit(s)",
        DepState.Local => "local folder",
        DepState.NotDownloaded => "not downloaded",
        DepState.NoRepo => "no repo",
        _ => "error",
    };

    /// <summary>One line explaining an unusual state, or null.</summary>
    public string? Note =>
        Error ?? (IsLocal ? $"local folder: {SourceDir}"
        : State == DepState.Retarget ? $"{Path.GetFileName(Declaration!.File)} asks for {WantedRef}, the clone is on {CurrentRef}"
        : State == DepState.Dirty ? $"uncommitted changes in {SourceDir}"
        : TagConflicts.Count > 0 ? $"GIT_TAG conflict: {string.Join(", ", TagConflicts)}. The first one CMake includes is used."
        : null);

    /// <summary>The last update or revert made with clm can be undone.</summary>
    public bool CanRevert { get; private set; }

    bool IsClone => SourceDir != null
        && (Directory.Exists(Path.Combine(SourceDir, ".git")) || File.Exists(Path.Combine(SourceDir, ".git")));

    /// <param name="fetch">git fetch first. Only remote refs move, the working tree stays, so nothing rebuilds.</param>
    public async Task RefreshAsync(bool fetch)
    {
        Error = null;
        Head = null;
        if (!IsClone) return;   // not downloaded yet, or a local folder that is not a git clone
        var dir = SourceDir!;

        if (fetch)
        {
            var f = await Git.RunAsync(dir, "fetch", "--quiet", "--tags", "--force", "origin");
            if (!f.Ok) Error = "fetch failed: " + FirstLine(f.Err);
        }

        Head = (await LogAsync("-1", "HEAD")).FirstOrDefault();
        if (Head == null) { Error ??= "cannot read HEAD"; return; }

        var upstream = await Git.RunAsync(dir, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        Upstream = upstream.Ok ? upstream.Out : null;
        var tags = await Git.RunAsync(dir, "tag", "--points-at", "HEAD");
        Tags = tags.Ok ? tags.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        Dirty = (await Git.RunAsync(dir, "status", "--porcelain", "--untracked-files=no")).Out != "";
        CanRevert = File.Exists(await PreviousFileAsync());

        Ahead = Behind = 0;
        Incoming = [];
        IncomingChanges = Changes.None;
        IncomingFiles = [];
        if (Upstream != null)
        {
            var counts = (await Git.RunAsync(dir, "rev-list", "--left-right", "--count", "HEAD...@{u}")).Out
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (counts.Length == 2) { Ahead = int.Parse(counts[0]); Behind = int.Parse(counts[1]); }
        }

        // What UpdateAsync would move to: the changed GIT_TAG first, else the branch's newest commit.
        var to = NeedsRetarget ? await RetargetRefAsync() : Behind > 0 ? "@{u}" : null;
        if (to != null)
        {
            Incoming = await LogAsync($"HEAD..{to}");
            var files = await DiffFilesAsync("HEAD", to);
            IncomingChanges = Changes.Classify(files);
            IncomingFiles = files.Select(f => Path.GetFullPath(Path.Combine(dir, f))).ToList();
        }
    }

    /// <summary>GIT_TAG as a ref of the clone: the remote branch when it is one, else the tag or commit itself.</summary>
    async Task<string> RetargetRefAsync() =>
        (await Git.RunAsync(SourceDir!, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{WantedRef}")).Ok ? $"origin/{WantedRef}" : WantedRef!;

    /// <summary>Moves the clone to the newest commit of its branch, or to a changed GIT_TAG. Refuses when work could be lost.</summary>
    public async Task<UpdateResult> UpdateAsync()
    {
        if (Head == null || SourceDir == null) return UpdateResult.Fail("not downloaded yet: configure the project once");
        if (IsLocal) return UpdateResult.Fail($"uses your local folder {SourceDir}; update it there");
        if (Dirty) return UpdateResult.Fail($"has uncommitted changes in {SourceDir}; commit or discard them first, an update could lose them");
        if (Ahead > 0) return UpdateResult.Fail($"has {Ahead} local commit(s) that are not on {Upstream}; push or drop them first");

        var from = Head;
        var fromBranch = await CurrentBranchAsync();
        GitResult r;
        if (NeedsRetarget)
        {
            var isBranch = (await Git.RunAsync(SourceDir, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{WantedRef}")).Ok;
            r = isBranch
                ? await Git.RunAsync(SourceDir, "checkout", "-q", "-B", WantedRef!, "--track", $"origin/{WantedRef}")
                : await Git.RunAsync(SourceDir, "checkout", "-q", "--detach", WantedRef!);
        }
        else if (State == DepState.Pinned) return UpdateResult.Fail($"pinned to {Tags.FirstOrDefault() ?? Head.Short}; change GIT_TAG in {Declaration?.File ?? "its .cmake file"} to move it");
        else if (Behind == 0) return new UpdateResult(true, "already up to date", Changes.None);
        else r = await Git.RunAsync(SourceDir, "merge", "-q", "--ff-only", "@{u}");

        if (!r.Ok) return UpdateResult.Fail(FirstLine(r.Err));
        return await FinishMoveAsync(from, fromBranch);
    }

    /// <summary>Returns to the commit before the last update or revert (so a second revert redoes it).</summary>
    public async Task<UpdateResult> RevertAsync()
    {
        if (Head == null || SourceDir == null) return UpdateResult.Fail("not downloaded");
        if (IsLocal) return UpdateResult.Fail($"uses your local folder {SourceDir}; revert it there");
        if (Dirty) return UpdateResult.Fail($"has uncommitted changes in {SourceDir}; commit or discard them first");
        var file = await PreviousFileAsync();
        if (!File.Exists(file)) return UpdateResult.Fail("nothing to revert: no update was made with clm");

        var lines = File.ReadAllLines(file);
        var (sha, branch) = (lines[0], lines.ElementAtOrDefault(1) ?? "");
        var from = Head;
        var fromBranch = await CurrentBranchAsync();
        var r = branch == ""
            ? await Git.RunAsync(SourceDir, "checkout", "-q", "--detach", sha)
            : await Git.RunAsync(SourceDir, "checkout", "-q", "-B", branch, sha);   // keeps the branch's upstream
        if (!r.Ok) return UpdateResult.Fail(FirstLine(r.Err));
        return await FinishMoveAsync(from, fromBranch);
    }

    async Task<UpdateResult> FinishMoveAsync(Commit from, string fromBranch)
    {
        // Remember where we came from inside .git: it disappears together with the clone, which is right.
        await File.WriteAllLinesAsync(await PreviousFileAsync(), [from.Hash, fromBranch]);
        await RefreshAsync(fetch: false);
        var changes = await DiffAsync(from.Hash, "HEAD");
        return new UpdateResult(true, $"{from.Short} -> {Head!.Short}", changes);
    }

    async Task<string> CurrentBranchAsync()
    {
        var r = await Git.RunAsync(SourceDir!, "symbolic-ref", "-q", "--short", "HEAD");
        return r.Ok ? r.Out : "";
    }

    // The name from before the rename to CmakeLibManager, kept so updates made back then can still be reverted.
    async Task<string> PreviousFileAsync() =>
        Path.Combine((await Git.RunAsync(SourceDir!, "rev-parse", "--absolute-git-dir")).Out, "TDEPS_PREVIOUS");

    async Task<Changes> DiffAsync(string a, string b) => Changes.Classify(await DiffFilesAsync(a, b));

    async Task<string[]> DiffFilesAsync(string a, string b)
    {
        var r = await Git.RunAsync(SourceDir!, "diff", "--name-only", a, b);
        return r.Ok ? r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }

    async Task<List<Commit>> LogAsync(params string[] range)
    {
        var r = await Git.RunAsync(SourceDir!, ["log", "--format=%H%x1f%cI%x1f%an%x1f%s", .. range]);
        if (!r.Ok) return [];
        return r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\x1f'))
            .Where(p => p.Length == 4)
            .Select(p => new Commit(p[0], DateTimeOffset.Parse(p[1], CultureInfo.InvariantCulture), p[2], p[3]))
            .ToList();
    }

    static string FirstLine(string s) => s.Split('\n', 2)[0].Trim();
}
