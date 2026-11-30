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

    /// <summary>The VS instance id (vswhere's instanceId) from devenv.isolation.ini in devenv.exe's folder.</summary>
    public static string InstanceId(string ideDir) =>
        File.ReadLines(Path.Combine(ideDir, "devenv.isolation.ini")).Select(l => l.Split('=', 2))
            .FirstOrDefault(kv => kv.Length == 2 && kv[0].Trim().Equals("InstallationID", StringComparison.OrdinalIgnoreCase))?[1].Trim()
        ?? throw new InvalidOperationException($"no InstallationID in {ideDir}\\devenv.isolation.ini.");

    /// <summary>
    /// PowerShell command that waits until every Visual Studio has closed, then installs the VSIX with the VSIXInstaller of
    /// <paramref name="ideDir"/> (devenv.exe's folder) into that VS instance, showing a progress window and the result
    /// (log: %TEMP%\CmakeLibManager-install.log). VSIXInstaller refuses while VS runs, hence the wait. Without /instanceIds
    /// it can't pick between the manifest's targets and hands over to the VS Installer, which asks for admin and does nothing.
    /// </summary>
    public static string InstallWhenClosedCommand(string ideDir, string vsix, Version version)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var installer = Path.Combine(ideDir, "VSIXInstaller.exe");
        var args = $"/quiet /instanceIds:{InstanceId(ideDir)} /logFile:CmakeLibManager-install.log \"{vsix}\"";
        // VS's ServiceHub processes end a moment after devenv; VSIXInstaller would wait for them (at most 20 s here).
        return $$"""
            while (Get-Process devenv -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 500 }
            for ($i = 0; $i -lt 40 -and (Get-Process ServiceHub.*, Microsoft.ServiceHub.Controller -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
            Add-Type -AssemblyName System.Windows.Forms
            [Windows.Forms.Application]::EnableVisualStyles()   # the marquee bar only moves with visual styles
            $f = New-Object Windows.Forms.Form -Property @{ Text = 'CmakeLibManager update'; Width = 440; Height = 110; StartPosition = 'CenterScreen'; TopMost = $true; FormBorderStyle = 'FixedDialog'; ControlBox = $false }
            $f.Controls.Add((New-Object Windows.Forms.ProgressBar -Property @{ Style = 'Marquee'; Dock = 'Bottom' }))
            $f.Controls.Add((New-Object Windows.Forms.Label -Property @{ Text = 'Installing CmakeLibManager {{version}} into Visual Studio...'; Dock = 'Fill'; TextAlign = 'MiddleCenter' }))
            $f.Show()
            $p = Start-Process {{Q(installer)}} -ArgumentList {{Q(args)}} -PassThru
            $null = $p.Handle   # keeps the exit code readable
            while (-not $p.HasExited) { [Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 100 }
            $f.Close()
            if ($p.ExitCode -eq 0) { [Windows.Forms.MessageBox]::Show('CmakeLibManager {{version}} is installed. Start Visual Studio to use it.', 'CmakeLibManager update', 'OK', 'Information') }
            else { [Windows.Forms.MessageBox]::Show("Installing CmakeLibManager {{version}} failed (exit code $($p.ExitCode)). Log: $env:TEMP\CmakeLibManager-install.log", 'CmakeLibManager update', 'OK', 'Error') }
            """;
    }
}
