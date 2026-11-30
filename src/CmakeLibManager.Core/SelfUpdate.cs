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
    /// PowerShell command that waits until every Visual Studio has closed, then installs the VSIX into the VS of
    /// <paramref name="ideDir"/> (devenv.exe's folder) and shows the result. VisualStudio.Extensibility extensions are
    /// per-machine (Common7\IDE\VSExtensions): only the VS Installer, elevated, installs them. VSIXInstaller just hands over
    /// to it and exits with 1, and its silent hand-off (--quiet, not elevated) installs nothing, so setup.exe is started
    /// here directly: elevated (UAC prompt) and --passive, so its own progress window shows; unsigned (the VSIX is) needs --allowUnsignedExtensions there. Log: %TEMP%\dd_setup_*.log.
    /// </summary>
    public static string InstallWhenClosedCommand(string ideDir, string vsix, Version version)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var installPath = Path.GetFullPath(Path.Combine(ideDir, "..", ".."));
        var args = $"modify --installPath \"{installPath}\" --vsix \"{vsix}\" --passive --norestart --allowUnsignedExtensions";
        // VS's ServiceHub processes end a moment after devenv; the installer would wait for them (at most 20 s here).
        return $$"""
            while (Get-Process devenv -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 500 }
            for ($i = 0; $i -lt 40 -and (Get-Process ServiceHub.*, Microsoft.ServiceHub.Controller -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
            Add-Type -AssemblyName System.Windows.Forms
            $setup = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\setup.exe'
            try { $p = Start-Process $setup -ArgumentList {{Q(args)}} -Verb RunAs -PassThru; $null = $p.Handle; $p.WaitForExit(); $code = $p.ExitCode }
            catch { $code = 'no admin rights given' }
            if ($code -eq 0 -or $code -eq 3010) { [Windows.Forms.MessageBox]::Show('CmakeLibManager {{version}} is installed. Start Visual Studio to use it.', 'CmakeLibManager update', 'OK', 'Information') }
            else { [Windows.Forms.MessageBox]::Show("Installing CmakeLibManager {{version}} failed ($code). Log: the newest $env:TEMP\dd_setup_*.log. Or install it by hand from the release page.", 'CmakeLibManager update', 'OK', 'Error') }
            """;
    }
}
