using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

public sealed record GitHubRepo(string Owner, string Name)
{
    public override string ToString() => $"{Owner}/{Name}";

    public bool Is(GitHubRepo other) => ToString().Equals(other.ToString(), StringComparison.OrdinalIgnoreCase);

    /// <summary>owner/name of a github.com URL (https or ssh, with or without .git); null for other hosts and local folders.</summary>
    public static GitHubRepo? Parse(string? url)
    {
        var m = Regex.Match(url?.Trim() ?? "", @"github\.com[/:]([\w.-]+)/([\w.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase);
        return m.Success ? new(m.Groups[1].Value, m.Groups[2].Value) : null;
    }
}

public sealed record IssueComment(string Author, DateTimeOffset Created, string Body);

public sealed record Issue(int Number, string Title, string State, IReadOnlyList<string> Labels, string Author, DateTimeOffset Created,
    int CommentCount, string Url, string Body);

/// <summary>
/// The GitHub issues of this project's repo or of a dependency's: notes like "OtherLib needs X" that an agent working on that
/// library picks up later. Signs in with the GitHub login git already has (Git Credential Manager). Creating is limited to
/// repos of the project's own owner unless the user allowed other owners (<see cref="UserSettings"/>); closing to the
/// project's own repo.
/// </summary>
public sealed class Issues
{
    static readonly HttpClient Http = new() { BaseAddress = new Uri("https://api.github.com/") };

    readonly TemplateProject project;
    string? token;

    /// <summary>The repo whose issues these are.</summary>
    public GitHubRepo Repo { get; }

    /// <summary>The project's own repo (its origin remote), when that is on GitHub.</summary>
    public GitHubRepo? Home { get; }

    Issues(TemplateProject project, GitHubRepo repo, GitHubRepo? home) => (this.project, Repo, Home) = (project, repo, home);

    /// <summary>The issues of <paramref name="dependency"/>'s repo, or of the project's own repo when it is empty, "." or the project's name.</summary>
    public static async Task<Issues> OpenAsync(TemplateProject p, string? dependency)
    {
        var home = GitHubRepo.Parse((await Git.RunAsync(p.Root, "remote", "get-url", "origin")).Out);
        if (string.IsNullOrEmpty(dependency) || dependency == "." || dependency.Equals(p.LibraryName, StringComparison.OrdinalIgnoreCase))
            return new(p, home ?? throw new InvalidOperationException($"{p.LibraryName} has no GitHub repo as its origin remote."), home);
        if (!p.Declarations.TryGetValue(dependency, out var d))
            throw new InvalidOperationException($"'{dependency}' is not a dependency of {p.LibraryName}. Known: {string.Join(", ", p.Declarations.Keys.Order())}");
        var repo = GitHubRepo.Parse(d.GitRepo) ?? throw new InvalidOperationException($"{d.LibName}'s repository ({d.GitRepo ?? "none"}) is not on GitHub.");
        return new(p, repo, home);
    }

    /// <summary>Creating issues: in the project owner's repos, elsewhere only when the user allowed it.</summary>
    public static bool MayWrite(GitHubRepo target, GitHubRepo? home, UserSettings settings) =>
        settings.AllowIssuesOnOtherOwners || (home != null && target.Owner.Equals(home.Owner, StringComparison.OrdinalIgnoreCase));

    /// <summary>Open (or closed / all) issues, newest first. Pull requests are left out.</summary>
    public async Task<List<Issue>> ListAsync(string state = "open")
    {
        // ponytail: first 100 only; follow the Link header if a repo ever has more.
        var items = (await SendAsync(HttpMethod.Get, $"repos/{Repo}/issues?state={state}&per_page=100")).AsArray();
        return items.Where(i => i!["pull_request"] == null).Select(i => ToIssue(i!)).ToList();
    }

    public async Task<(Issue Issue, List<IssueComment> Comments)> GetAsync(int number)
    {
        var issue = ToIssue(await SendAsync(HttpMethod.Get, $"repos/{Repo}/issues/{number}"));
        var comments = (await SendAsync(HttpMethod.Get, $"repos/{Repo}/issues/{number}/comments?per_page=100")).AsArray()
            .Select(c => new IssueComment((string)c!["user"]!["login"]!, (DateTimeOffset)c["created_at"]!, (string?)c["body"] ?? "")).ToList();
        return (issue, comments);
    }

    /// <summary>A new issue labelled bug or enhancement, signed with the project that reported it.</summary>
    public async Task<Issue> CreateAsync(string title, string body, string kind)
    {
        var label = kind.ToLowerInvariant() switch
        {
            "bug" => "bug",
            "feature" or "enhancement" => "enhancement",
            _ => throw new InvalidOperationException($"kind must be bug or feature, not '{kind}'."),
        };
        RequireWrite();
        // Who asked, for whoever works on it; left out where it would name a private repo in a public issue.
        if (Home != null && !Home.Is(Repo) && (await IsPrivateAsync(Repo) || !await IsPrivateAsync(Home)))
            body += $"\n\n---\nReported from {Home} (CmakeLibManager).";
        return ToIssue(await SendAsync(HttpMethod.Post, $"repos/{Repo}/issues", new { title, body, labels = new[] { label } }));
    }

    /// <summary>
    /// Closing: only the project's own issues. A project may file issues for its dependencies, but whether one is done is
    /// for whoever works on that library to say.
    /// </summary>
    public static bool MayClose(GitHubRepo target, GitHubRepo? home) => home != null && target.Is(home);

    /// <summary>Closes one of the project's own issues as done (or not planned), with an optional comment first, e.g. the commit that fixed it.</summary>
    public async Task<Issue> CloseAsync(int number, string? comment, bool notPlanned = false)
    {
        if (!MayClose(Repo, Home))
            throw new InvalidOperationException($"{Repo} is not {project.LibraryName}'s own repo: its issues are closed by whoever works on that library, not from here.");
        if (!string.IsNullOrWhiteSpace(comment)) await SendAsync(HttpMethod.Post, $"repos/{Repo}/issues/{number}/comments", new { body = comment });
        return ToIssue(await SendAsync(HttpMethod.Patch, $"repos/{Repo}/issues/{number}",
            new { state = "closed", state_reason = notPlanned ? "not_planned" : "completed" }));
    }

    // ponytail: releases live here because this is the project's GitHub client; rename the class to GitHub if a third API joins.
    /// <summary>The repo a release is pushed to; releases are only made in it.</summary>
    public static Issues ForRelease(TemplateProject p, GitHubRepo repo) => new(p, repo, repo);

    /// <summary>The page of <paramref name="tag"/>'s GitHub release, or null when it has none.</summary>
    public async Task<string?> ReleaseUrlAsync(string tag)
    {
        try { return (string?)(await SendAsync(HttpMethod.Get, $"repos/{Repo}/releases/tags/{Uri.EscapeDataString(tag)}"))["html_url"]; }
        catch (NotFoundException) { return null; }
    }

    /// <summary>Creates the GitHub release of a pushed tag; returns its page.</summary>
    public async Task<string> CreateReleaseAsync(string tag, string body) =>
        (string)(await SendAsync(HttpMethod.Post, $"repos/{Repo}/releases", new { tag_name = tag, name = tag, body }))["html_url"]!;

    sealed class NotFoundException(string message) : InvalidOperationException(message);

    void RequireWrite()
    {
        if (!MayWrite(Repo, Home, UserSettings.Load()))
            throw new InvalidOperationException(
                $"{Repo} is not a repo of {Home?.Owner ?? $"{project.LibraryName}'s owner"}: creating issues there is off. " +
                "Only the user can allow it: Visual Studio tool window > Settings > 'Allow issues in other owners' repos'.");
    }

    async Task<bool> IsPrivateAsync(GitHubRepo repo)
    {
        try { return (bool)(await SendAsync(HttpMethod.Get, $"repos/{repo}"))["private"]!; }
        catch (InvalidOperationException) { return true; }   // can't tell: assume private
    }

    async Task<JsonNode> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.UserAgent.ParseAdd("CmakeLibManager");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ??= await TokenAsync());
        if (body != null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return JsonNode.Parse(text)!;
            var message = JsonNode.Parse(text)?["message"]?.ToString() ?? text;
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new NotFoundException($"GitHub: 404 {message} ({method} {path})");
            throw new InvalidOperationException(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "GitHub rejected git's stored login. Fetch or push a GitHub repo once so git signs in again."
                : $"GitHub: {(int)response.StatusCode} {message} ({method} {path})");
        }
        catch (HttpRequestException e) { throw new InvalidOperationException($"GitHub is not reachable: {e.Message}"); }
    }

    /// <summary>The GitHub login git uses for github.com (Git Credential Manager may ask the user to sign in once).</summary>
    async Task<string> TokenAsync()
    {
        var r = await Git.RunWithInputAsync(project.Root, "protocol=https\nhost=github.com\n\n", "credential", "fill");
        return r.Out.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("password=", StringComparison.Ordinal))?["password=".Length..]
            ?? throw new InvalidOperationException("git has no GitHub login stored. Fetch or push a GitHub repo once so Git Credential Manager signs you in.");
    }

    static Issue ToIssue(JsonNode i) => new(
        (int)i["number"]!, (string)i["title"]!, (string)i["state"]!,
        i["labels"]!.AsArray().Select(l => (string)l!["name"]!).ToList(),
        (string)i["user"]!["login"]!, (DateTimeOffset)i["created_at"]!, (int)i["comments"]!, (string)i["html_url"]!, (string?)i["body"] ?? "");
}
