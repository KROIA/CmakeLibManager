using System.Text.Json;

namespace CmakeLibManager.Core;

/// <summary>A newer CmakeLibManager release on GitHub.</summary>
public sealed record AvailableUpdate(Version Version, string VsixUrl, string PageUrl);

/// <summary>
/// Updates of the VS extension itself, from the GitHub releases of KROIA/CmakeLibManager (tag v&lt;VSIX version&gt;,
/// asset CmakeLibManager.VS.vsix, see .github/workflows/release.yml). The new clm.exe comes with the VSIX.
/// </summary>
public static class SelfUpdate
{
    public const string Repo = "KROIA/CmakeLibManager";
    static readonly HttpClient Http = CreateHttp();

    static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CmakeLibManager");   // GitHub refuses requests without one
        return http;
    }

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CmakeLibManager", "update");

    /// <summary>The latest release when it is newer than <paramref name="current"/>; null when not, or when it has no VSIX.</summary>
    public static async Task<AvailableUpdate?> CheckAsync(Version current, CancellationToken ct = default)
    {
        var json = await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct);
        return Parse(json, current);
    }

    /// <summary>The update in a GitHub "latest release" response, if it is newer than <paramref name="current"/>.</summary>
    public static AvailableUpdate? Parse(string releaseJson, Version current)
    {
        var r = JsonDocument.Parse(releaseJson).RootElement;
        if (!Version.TryParse(r.GetProperty("tag_name").GetString()?.TrimStart('v'), out var latest)) return null;
        if (Normalize(latest) <= Normalize(current)) return null;
        var vsix = r.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("name").GetString()?.EndsWith(".vsix", StringComparison.OrdinalIgnoreCase) == true);
        return vsix.ValueKind == JsonValueKind.Undefined ? null
            : new(latest, vsix.GetProperty("browser_download_url").GetString()!, r.GetProperty("html_url").GetString() ?? "");
    }

    // 0.8.0 (tag) and 0.8.0.0 (assembly version) are the same version.
    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>Downloads the VSIX to %LOCALAPPDATA%\CmakeLibManager\update and returns its path.</summary>
    public static async Task<string> DownloadAsync(AvailableUpdate update, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"CmakeLibManager.VS-{update.Version}.vsix");
        var part = path + ".part";
        await using (var src = await Http.GetStreamAsync(update.VsixUrl, ct))
        await using (var dst = File.Create(part))
            await src.CopyToAsync(dst, ct);
        File.Move(part, path, overwrite: true);   // a broken download never looks finished
        return path;
    }

    /// <summary>
    /// PowerShell command that waits until every Visual Studio has closed, then installs the VSIX with VSIXInstaller
    /// (log: %TEMP%\CmakeLibManager-install.log). VSIXInstaller refuses while VS runs, hence the wait.
    /// </summary>
    public static string InstallWhenClosedCommand(string installer, string vsix)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        // The pause after VS exits: its ServiceHub processes end a moment later, and VSIXInstaller waits for them otherwise.
        return $"while (Get-Process devenv -ErrorAction SilentlyContinue) {{ Start-Sleep 2 }}; Start-Sleep 5; "
            + $"& {Q(installer)} /quiet /logFile:CmakeLibManager-install.log {Q(vsix)}";
    }
}
