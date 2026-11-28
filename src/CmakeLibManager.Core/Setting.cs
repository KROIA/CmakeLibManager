using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>
/// A value the user may change in one of the project's dependencies/*.cmake files:
/// option(VAR "doc" ON), set(VAR value CACHE TYPE "doc") and set(VAR True) inside dep().
/// Values that are computed (${..}), FORCEd or set more than once in the file are left out.
/// </summary>
public sealed record Setting(string Name, string Value, bool IsBool, string? Doc, string File)
{
    public bool IsOn => IsTrue(Value);

    public static bool IsTrue(string v) => v.ToUpperInvariant() is "ON" or "1" or "TRUE" or "YES" or "Y";
    internal static bool IsBoolWord(string v) => IsTrue(v) || v.ToUpperInvariant() is "OFF" or "0" or "FALSE" or "NO" or "N";

    static readonly Regex OptionRx = new(@"\boption\(\s*(?<name>\w+)\s+""(?<doc>[^""]*)""\s*(?<value>\w*)\s*\)");
    static readonly Regex CacheRx = new(@"\bset\(\s*(?<name>\w+)\s+(?<value>""[^""]*""|[^\s""()]+)\s+CACHE\s+(?<type>\w+)\s+""(?<doc>[^""]*)""\s*(?<force>FORCE)?\s*\)");
    static readonly Regex FlagRx = new(@"\bset\(\s*(?<name>\w+)\s+(?<value>(?i:true|false|on|off|yes|no))\s*\)");

    public static List<Setting> Parse(string file) => Find(file, System.IO.File.ReadAllText(file)).Select(f => f.Setting).ToList();

    static List<(Setting Setting, Group Value, string Type)> Find(string file, string text)
    {
        // Comments blanked out, not removed, so match positions still point into the original text.
        var code = Regex.Replace(text, @"#\[(=*)\[.*?\]\1\]|#[^\n]*", m => Regex.Replace(m.Value, @"[^\r\n]", " "), RegexOptions.Singleline);
        var seen = new List<string>();
        var found = new List<(Setting, Group, string)>();
        foreach (Match m in OptionRx.Matches(code))
        {
            seen.Add(m.Groups["name"].Value);
            var v = m.Groups["value"].Value;
            found.Add((new Setting(m.Groups["name"].Value, v == "" ? "OFF" : v, true, m.Groups["doc"].Value, file), m.Groups["value"], "BOOL"));
        }
        foreach (Match m in CacheRx.Matches(code))
        {
            seen.Add(m.Groups["name"].Value);
            var v = m.Groups["value"].Value.Trim('"');
            if (m.Groups["force"].Success || v.Contains("${")) continue;
            var type = m.Groups["type"].Value.ToUpperInvariant();
            found.Add((new Setting(m.Groups["name"].Value, v, type == "BOOL", m.Groups["doc"].Value, file), m.Groups["value"], type));
        }
        foreach (Match m in FlagRx.Matches(code))
        {
            seen.Add(m.Groups["name"].Value);
            found.Add((new Setting(m.Groups["name"].Value, m.Groups["value"].Value, true, null, file), m.Groups["value"], ""));
        }
        return found.Where(f => seen.Count(n => n == f.Item1.Name) == 1).OrderBy(f => f.Item2.Index).ToList();
    }

    /// <summary>Writes <paramref name="value"/> as the new default into the .cmake file. Returns the value as CMake caches it.</summary>
    internal static string WriteDefault(string file, string name, string value)
    {
        var text = System.IO.File.ReadAllText(file);
        var (s, group, type) = Find(file, text).FirstOrDefault(f => f.Setting.Name == name);
        if (s == null) throw new ArgumentException($"{name} is no longer a plain setting in {Path.GetFileName(file)}");

        string token, cached;
        if (s.IsBool)
        {
            if (!IsBoolWord(value)) throw new ArgumentException($"{name} is ON or OFF, not '{value}'");
            var on = IsTrue(value);
            token = s.Value.ToUpperInvariant() switch   // keep the file's spelling
            {
                "TRUE" or "FALSE" => on ? "True" : "False",
                "YES" or "NO" => on ? "YES" : "NO",
                _ => on ? "ON" : "OFF",
            };
            cached = on ? "ON" : "OFF";
        }
        else
        {
            if (type is "PATH" or "FILEPATH") value = value.Replace('\\', '/');
            // Inside a quoted CMake argument these would escape, expand or end the string.
            if (value.IndexOfAny(['"', '\\', '\r', '\n']) >= 0 || value.Contains("${"))
                throw new ArgumentException($"{name}: quotes, backslashes, line breaks and ${{}} are not supported");
            token = $"\"{value}\"";
            cached = value;
        }
        if (group.Length == 0) token = " " + token;   // option(VAR "doc") without a value
        System.IO.File.WriteAllText(file, text[..group.Index] + token + text[(group.Index + group.Length)..]);
        return cached;
    }
}
