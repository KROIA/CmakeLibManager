using System.Text.Json;

namespace CmakeLibManager.Core;

/// <summary>
/// The user's clm settings for every project on this computer (%LOCALAPPDATA%\CmakeLibManager\settings.json). Only the VS tool
/// window's Settings panel changes them; CLI and MCP only read them, so Claude can't switch a guard off itself.
/// </summary>
public sealed class UserSettings
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CmakeLibManager", "settings.json");

    /// <summary>Issues may be created and closed in GitHub repos of other owners than the project's own (default off).</summary>
    public bool AllowIssuesOnOtherOwners { get; set; }

    /// <summary>The saved settings; defaults (everything off) when the file is missing or broken.</summary>
    public static UserSettings Load(string? path = null)
    {
        try { return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(path ?? DefaultPath)) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
