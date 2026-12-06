using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>Release helpers: pin the dependencies that follow a branch to the commit that was tested (and back), and the library version.</summary>
public static class Release
{
    const string FrozenMark = "# clm-frozen:";
    // set(GIT_TAG <value>) on a line that is not commented out, optionally followed by "# clm-frozen: <branch>"
    // (or "# tdeps-frozen: <branch>", written before the rename to CmakeLibManager).
    static readonly Regex GitTagRx = new(@"(?m)^(?<pre>[^#\n]*?\bset\(\s*GIT_TAG\s+)(?<value>[^\s)]+)(?<post>\s*\))(?<frozen>[^\S\n]*#\s*(?:clm|tdeps)-frozen:\s*(?<branch>\S+))?");
    static readonly Regex VersionRx = new(@"(?m)^(?<pre>[^#\n]*?\bset\(\s*LIBRARY_VERSION\s+""?)(?<value>[^\s"")]+)");

    /// <summary>
    /// Every dependency the project declares itself whose GIT_TAG follows the branch its clone is on gets the clone's commit
    /// as GIT_TAG, so a fresh clone of this version builds exactly what was tested. The branch stays in a comment for Unfreeze.
    /// <paramref name="deps"/> must be refreshed.
    /// </summary>
    public static List<string> Freeze(IEnumerable<Dependency> deps)
    {
        var lines = new List<string>();
        foreach (var d in deps.Where(d => d.DeclaredBy == null && d.Declaration != null))
        {
            if (d.Head == null) { lines.Add($"{d.Name}: not downloaded, GIT_TAG {d.WantedRef} left as it is"); continue; }
            if (!FollowsBranch(d)) continue;   // already a tag or commit
            if (FreezeProblem(d) is { } problem) { lines.Add($"{d.Name}: not frozen, the clone {problem}"); continue; }
            var error = Rewrite(d.Declaration!.File, GitTagRx, "set(GIT_TAG ...)",
                m => $"{m.Groups["pre"].Value}{d.Head.Hash}{m.Groups["post"].Value}  {FrozenMark} {m.Groups["value"].Value}");
            lines.Add(error ?? $"{d.Name}: {d.UpstreamBranch} -> {d.Head.Short}");
        }
        return lines;
    }

    static bool FollowsBranch(Dependency d) => d.Upstream != null && d.WantedRef == d.UpstreamBranch;

    static string? FreezeProblem(Dependency d) =>
        d.IsLocal ? "uses a local folder" : d.Dirty ? "has uncommitted changes" : d.Ahead > 0 ? $"has {d.Ahead} commit(s) that are not pushed" : null;

    /// <summary>Puts every GIT_TAG that Freeze pinned back to its branch.</summary>
    public static List<string> Unfreeze(TemplateProject p)
    {
        var lines = new List<string>();
        foreach (var d in p.Declarations.Values.Where(d => p.DependencyCacheDir == null || !d.File.StartsWith(p.DependencyCacheDir, StringComparison.OrdinalIgnoreCase)))
        {
            var match = GitTagRx.Match(File.ReadAllText(d.File));
            if (!match.Groups["branch"].Success) continue;
            var error = Rewrite(d.File, GitTagRx, "set(GIT_TAG ...)", m => $"{m.Groups["pre"].Value}{m.Groups["branch"].Value}{m.Groups["post"].Value}");
            lines.Add(error ?? $"{d.LibName}: back to {match.Groups["branch"].Value}");
        }
        return lines;
    }

    /// <summary>Sets LIBRARY_VERSION in CMakeLists.txt. <paramref name="version"/> is x.y.z or major / minor / patch (bumps the current one).</summary>
    public static string SetVersion(TemplateProject p, string version)
    {
        var parts = p.LibraryVersion.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).Concat([0, 0, 0]).Take(3).ToArray();
        var next = version switch
        {
            "major" => $"{parts[0] + 1}.0.0",
            "minor" => $"{parts[0]}.{parts[1] + 1}.0",
            "patch" => $"{parts[0]}.{parts[1]}.{parts[2] + 1}",
            _ when Regex.IsMatch(version, @"^\d+(\.\d+){0,3}$") => version,
            _ => throw new ArgumentException($"'{version}' is no version: use x.y.z, major, minor or patch"),
        };
        var error = Rewrite(Path.Combine(p.Root, "CMakeLists.txt"), VersionRx, "set(LIBRARY_VERSION ...)", m => m.Groups["pre"].Value + next);
        return error == null ? next : throw new InvalidOperationException(error);
    }

    /// <summary>
    /// Publishes LIBRARY_VERSION as release v&lt;version&gt;: commit "Release vX", annotated tag vX, push the branch and the
    /// tag together, then the GitHub release with notes (the given text, the commits since the previous tag, the dependency
    /// versions). Dependencies keep following their branches unless <paramref name="freeze"/> (only when the user asks): then
    /// the tag pins them to the commits their clones are on and a second commit unfreezes them.
    /// <paramref name="dryRun"/> only checks and returns the plan.
    /// A run that stopped half way (tag made but not pushed, or pushed without a GitHub release) continues where it stopped.
    /// </summary>
    public static async Task<(bool Ok, List<string> Lines)> PublishAsync(TemplateProject p, string? notes, bool dryRun, bool freeze = false)
    {
        var tag = "v" + p.LibraryVersion;
        var lines = new List<string> { $"Release {tag} of {p.LibraryName}{(dryRun ? " (dry run: nothing is changed)" : "")}" };
        (bool, List<string>) Stop(string why) { lines.Add("Stopped: " + why); return (false, lines); }
        Task<GitResult> G(params string[] args) => Git.RunAsync(p.Root, args);
        async Task Must(params string[] args)
        {
            var r = await G(args);
            if (!r.Ok) throw new InvalidOperationException($"git {args[0]}: {(r.Err.Length > 0 ? r.Err : r.Out)}");
        }
        const string Again = "set a new version first (set_version / clm version patch)";

        var branch = (await G("symbolic-ref", "--short", "-q", "HEAD")).Out;
        if (branch == "") return Stop("not on a branch (detached HEAD)");
        var remote = (await G("config", $"branch.{branch}.remote")).Out;
        var merge = (await G("config", $"branch.{branch}.merge")).Out;
        if (remote == "" || merge == "") return Stop($"{branch} has no upstream branch: push it once (git push -u origin {branch})");
        if (await G("fetch", "-q", remote) is { Ok: false } fetch) return Stop($"git fetch {remote}: {fetch.Err}");
        var behind = (await G("rev-list", "--count", "HEAD..@{u}")).Out;
        if (behind is not ("" or "0")) return Stop($"{branch} is {behind} commit(s) behind {remote}: pull first");
        var lsRemote = await G("ls-remote", "--tags", remote, $"refs/tags/{tag}");
        if (!lsRemote.Ok) return Stop($"git ls-remote {remote}: {lsRemote.Err}");
        var pushed = lsRemote.Out != "";
        var tagged = (await G("rev-parse", "-q", "--verify", $"refs/tags/{tag}")).Ok;
        var repo = GitHubRepo.Parse((await G("remote", "get-url", remote)).Out);
        var github = repo == null ? null : Issues.ForRelease(p, repo);

        var frozen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // dry run: what freezing would write
        IReadOnlyList<Dependency> deps = [];
        if (pushed)
        {
            if (github == null) return Stop($"{tag} is already pushed: {Again}");
            try { if (await github.ReleaseUrlAsync(tag) is { } url) return Stop($"{tag} is already released ({url}): {Again}"); }
            catch (InvalidOperationException e) { return Stop(e.Message); }
            lines.Add($"{tag} is already pushed, only its GitHub release is missing (an earlier run stopped): creating it.");
        }
        else if (tagged) lines.Add($"{tag} was made here but not pushed (an earlier run stopped): pushing it.");
        else
        {
            // Only the version and the dependency files go into the release commit; anything else is the user's to commit.
            var blocking = (await G("status", "--porcelain")).Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => (Code: l[..2], Path: l[3..].Trim('"')))
                .Where(f => f.Code == "??" ? f.Path.StartsWith("dependencies/") : f.Path != "CMakeLists.txt" && !(f.Path.StartsWith("dependencies/") && f.Path.EndsWith(".cmake")))
                .Select(f => f.Path).ToList();
            if (blocking.Count > 0) return Stop($"commit or stash these first (the release commit only takes CMakeLists.txt and changed dependencies/*.cmake): {string.Join(", ", blocking)}");
            if (freeze)
            {
                deps = p.GetDependencies();
                await Task.WhenAll(deps.Select(d => d.RefreshAsync(fetch: true)));
                var own = deps.Where(d => d.DeclaredBy == null && d.Declaration != null).ToList();
                var problems = own.Select(d => d.Head == null ? $"{d.Name} is not downloaded (configure the project)"
                    : FollowsBranch(d) && FreezeProblem(d) is { } why ? $"{d.Name}: the clone {why}" : null).OfType<string>().ToList();
                if (problems.Count > 0) return Stop("the dependencies can't be frozen: " + string.Join("; ", problems));
                foreach (var d in own.Where(FollowsBranch)) frozen[d.Name] = $"{d.Head!.Short} ({d.UpstreamBranch})";
            }
        }

        if (dryRun)
        {
            var step = 0;
            if (!tagged && !pushed)
            {
                if (freeze) lines.Add($"{++step}. " + (frozen.Count == 0 ? "freeze: no dependency follows a branch" : "freeze " + string.Join(", ", frozen.Select(f => $"{f.Key} -> {f.Value}"))));
                lines.Add($"{++step}. commit \"Release {tag}\" (the version{(freeze ? " and the frozen dependency files" : "")}, if changed) and tag it {tag}");
                if (!freeze) lines.Add($"   dependencies stay on their branches (GIT_TAG unchanged); freeze only on request");
                if (frozen.Count > 0) lines.Add($"{++step}. unfreeze and commit \"Unfreeze dependencies after {tag}\"");
            }
            if (!pushed) lines.Add($"{++step}. push {branch} and {tag} to {remote} together");
            lines.Add($"{++step}. " + (github == null ? $"no GitHub release ({remote} is not on GitHub): the pushed tag is the release"
                : $"create the GitHub release {tag} in {repo} with these notes:\n\n{await NotesAsync(p, tagged || pushed ? tag : "HEAD", notes, frozen)}"));
            lines.Add("\nNothing was changed. Publishing pushes and creates a public release: only once the user agrees, "
                + "run clm release --yes (MCP: publish_release with dryRun=false).");
            return (true, lines);
        }

        try
        {
            if (!tagged && !pushed)
            {
                var froze = freeze ? Freeze(deps) : [];
                if (froze.Any(l => l.Contains("left unchanged")))
                {
                    Unfreeze(TemplateProject.Find(p.Root) ?? p);
                    return Stop(string.Join("; ", froze));
                }
                await Must("add", "-u");   // checked above: the only tracked changes are CMakeLists.txt and dependencies/*.cmake
                var changed = !(await G("diff", "--cached", "--quiet")).Ok;
                if (changed) await Must("commit", "-q", "-m", $"Release {tag}");
                await Must("tag", "-a", tag, "-m", $"{p.LibraryName} {tag}");
                lines.Add((froze.Count > 0 ? $"Froze {string.Join(", ", froze)}. " : "") + (changed ? $"Committed \"Release {tag}\", tagged {tag}." : $"Tagged {tag}."));
                if (freeze && Unfreeze(TemplateProject.Find(p.Root) ?? p).Count > 0)
                {
                    await Must("commit", "-q", "-m", $"Unfreeze dependencies after {tag}", "--", "dependencies");
                    lines.Add($"Unfroze the dependencies and committed \"Unfreeze dependencies after {tag}\".");
                }
            }
            if (!pushed)
            {
                if (await G("push", "-q", "--atomic", remote, $"HEAD:{merge}", $"refs/tags/{tag}") is { Ok: false } push)
                    return Stop($"git push: {push.Err}\nThe commits and the tag are made here: publish again to push them.");
                lines.Add($"Pushed {branch} and {tag} to {remote}.");
            }
        }
        catch (InvalidOperationException e) { return Stop(e.Message + "\nPublish again to continue from here."); }

        if (github == null) { lines.Add($"{remote} is not on GitHub: no GitHub release, the pushed tag is the release."); return (true, lines); }
        try { lines.Add($"GitHub release: {await github.CreateReleaseAsync(tag, await NotesAsync(p, tag, notes, frozen))}"); }
        catch (InvalidOperationException e) { return Stop($"GitHub release: {e.Message}\n{tag} is pushed: publish again to create the release."); }
        return (true, lines);
    }

    /// <summary>Release notes: the given text, the commits since the previous tag, the dependency versions at <paramref name="rev"/>.</summary>
    static async Task<string> NotesAsync(TemplateProject p, string rev, string? notes, IReadOnlyDictionary<string, string> preview)
    {
        var prev = (await Git.RunAsync(p.Root, "describe", "--tags", "--abbrev=0", rev == "HEAD" ? "HEAD" : rev + "^")).Out;
        var commits = (await Git.RunAsync(p.Root, "log", "--no-merges", "--format=%h %s", "-n", "60", prev == "" ? rev : $"{prev}..{rev}")).Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(c => !Regex.IsMatch(c, @"^\S+ (Release v|Unfreeze dependencies after v)")).ToList();
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(notes)) sb.Append(notes.Trim()).Append("\n\n");
        sb.Append(prev == "" ? "## Changes\n" : $"## Changes since {prev}\n");
        // ponytail: first 50 commits; a release that big is described by hand (notes) anyway.
        foreach (var c in commits.Take(50)) sb.Append($"- {c}\n");
        if (commits.Count > 50) sb.Append($"- ... and {commits.Count - 50} more\n");
        if (commits.Count == 0) sb.Append("- no commits\n");

        var deps = new List<string>();
        foreach (var d in p.Declarations.Values.Where(d => p.DependencyCacheDir == null || !d.File.StartsWith(p.DependencyCacheDir, StringComparison.OrdinalIgnoreCase)).OrderBy(d => d.LibName))
        {
            if (preview.TryGetValue(d.LibName, out var v)) { deps.Add($"- {d.LibName} {v}"); continue; }
            // Dry run: the files as they are now, uncommitted edits included, since the release commit takes them.
            var text = rev == "HEAD" ? await File.ReadAllTextAsync(d.File)
                : await Git.RunAsync(p.Root, "show", $"{rev}:{Path.GetRelativePath(p.Root, d.File).Replace('\\', '/')}") is { Ok: true } shown ? shown.Out : "";
            var m = GitTagRx.Match(text);
            if (!m.Success) continue;
            var value = m.Groups["value"].Value;
            deps.Add($"- {d.LibName} {(Regex.IsMatch(value, "^[0-9a-f]{40}$") ? value[..7] : value)}{(m.Groups["branch"].Success ? $" ({m.Groups["branch"].Value})" : "")}");
        }
        if (deps.Count > 0) sb.Append("\n## Dependencies\n").AppendJoin("\n", deps).Append('\n');
        return sb.ToString().TrimEnd();
    }

    /// <summary>Replaces the single match of <paramref name="rx"/> in <paramref name="file"/>. Returns a problem, or null when written.</summary>
    static string? Rewrite(string file, Regex rx, string what, MatchEvaluator replace)
    {
        var text = File.ReadAllText(file);
        var matches = rx.Matches(text);
        if (matches.Count != 1) return $"{Path.GetFileName(file)}: left unchanged, expected one {what} line, found {matches.Count}";
        File.WriteAllText(file, rx.Replace(text, replace, 1));
        return null;
    }
}
