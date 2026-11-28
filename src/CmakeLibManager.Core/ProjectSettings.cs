using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>
/// A project-wide setting in the root CMakeLists.txt. Kind: bool, choice or list (Value then holds the items, space separated).
/// Choices: allowed values; for QT_MODULES the installed modules (empty when unknown). Note: when the build uses another value.
/// </summary>
public sealed record ProjectSetting(string Name, string Kind, string Value, string Doc, IReadOnlyList<string> Choices, string? Note)
{
    public bool IsOn => Setting.IsTrue(Value);
    public IReadOnlyList<string> Items => Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// The root CMakeLists.txt settings the template marks &lt;AUTO_REPLACED&gt;, which CmakeLibCreator's template upgrade
/// carries over (unmarked ones like QT_MAJOR_VERSION it resets, so they are left out): C++ standard, Qt, examples, unit tests.
/// </summary>
public static class ProjectSettings
{
    public const string Bool = "bool", Choice = "choice", List = "list";
    static readonly string[] Standards = ["14", "17", "20", "23"];

    static readonly (string Name, string Kind, string Doc)[] Known =
    [
        ("CMAKE_CXX_STANDARD", Choice, "C++ standard. Changing it recompiles everything."),
        ("QT_ENABLE", Bool, "Use Qt."),
        ("QT_MODULES", List, "Qt modules the library uses (find_package components). Changing them re-runs CMake and recompiles the library."),
        ("QT_DEPLOY", Bool, "Copy the Qt DLLs next to the built exes (windeployqt)."),
        ("COMPILE_EXAMPLES", Bool, "Build the examples."),
        ("COMPILE_UNITTESTS", Bool, "Build the unit tests."),
    ];

    // set(NAME value) or set_if_not_defined(NAME value) on a line that is not commented out; QT_MODULES spans lines.
    static Regex Rx(string name) => new($@"(?m)^(?<pre>[^#\n]*?\b(?<fn>set|set_if_not_defined)\(\s*{name})(?<value>\s[^)]*)\)");

    static string ValueOf(Match m) =>
        string.Join(" ", Regex.Replace(m.Groups["value"].Value, "#[^\n]*", "").Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim('"')));

    public static List<ProjectSetting> Read(TemplateProject p)
    {
        var text = File.ReadAllText(Path.Combine(p.Root, "CMakeLists.txt"));
        var result = new List<ProjectSetting>();
        foreach (var (name, kind, doc) in Known)
        {
            var matches = Rx(name).Matches(text);
            if (matches.Count != 1) continue;   // not in this template version, or set more than once
            var value = ValueOf(matches[0]);
            // set_if_not_defined: a preset's cacheVariables or a cache entry wins over the file.
            string? note = null;
            if (matches[0].Groups["fn"].Value == "set_if_not_defined"
                && (PresetValues(p.Root, name).Append(p.CMakeCache.GetValueOrDefault(name)).FirstOrDefault(v => v != null && !Same(v, value, kind)) is { } other))
                note = $"the build uses {other} (from CMakePresets.json or the build cache); setting it here changes those too";
            var choices = kind == Choice ? Standards.Append(value).Distinct().Order().ToList() : kind == List ? QtModules(p, text) : [];
            result.Add(new(name, kind, value, doc, choices, note));
        }
        return result;
    }

    static bool Same(string a, string b, string kind) => kind == Bool ? Setting.IsTrue(a) == Setting.IsTrue(b) : a == b;

    /// <summary>
    /// Changes a setting in CMakeLists.txt. A set_if_not_defined one also in CMakePresets.json / CMakeUserPresets.json and the
    /// build caches that define it, since those win. The next build re-runs CMake by itself. Returns what changed.
    /// </summary>
    public static List<string> Set(TemplateProject p, string name, string value)
    {
        var known = Known.FirstOrDefault(k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (known.Name == null) throw new ArgumentException($"unknown project setting '{name}'. Known: {string.Join(", ", Known.Select(k => k.Name))}");
        var file = Path.Combine(p.Root, "CMakeLists.txt");
        var text = File.ReadAllText(file);
        var matches = Rx(known.Name).Matches(text);
        if (matches.Count != 1) throw new ArgumentException($"CMakeLists.txt has {matches.Count} set({known.Name} ...) lines, expected one");

        string token, cached;
        switch (known.Kind)
        {
            case Bool:
                if (!Setting.IsBoolWord(value)) throw new ArgumentException($"{known.Name} is ON or OFF, not '{value}'");
                cached = Setting.IsTrue(value) ? "ON" : "OFF";
                token = " " + cached;
                break;
            case Choice:
                if (!Standards.Contains(value.Trim())) throw new ArgumentException($"{known.Name} is one of {string.Join(", ", Standards)}, not '{value}'");
                token = " " + (cached = value.Trim());
                break;
            default:
                var modules = value.Split((char[])[' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
                var installed = QtModules(p, text);
                // The installed spelling, so "network" becomes Network.
                modules = modules.Select(m => installed.FirstOrDefault(i => i.Equals(m, StringComparison.OrdinalIgnoreCase)) ?? m).Distinct().ToList();
                var bad = modules.Where(m => !Regex.IsMatch(m, @"^\w+$") || (installed.Count > 0 && !installed.Contains(m))).ToList();
                if (bad.Count > 0) throw new ArgumentException($"not {(installed.Count > 0 ? "an installed" : "a")} Qt module: {string.Join(", ", bad)}"
                    + (installed.Count > 0 ? $". Installed: {string.Join(" ", installed)}" : ""));
                if (modules.Count == 0) throw new ArgumentException("QT_MODULES needs at least one module (QT_ENABLE OFF turns Qt off)");
                cached = string.Join(";", modules);
                token = string.Concat(modules.Select(m => "\n  " + m)) + "\n";   // the template's layout: one module per line
                break;
        }
        var v = matches[0].Groups["value"];
        File.WriteAllText(file, text[..v.Index] + token + text[(v.Index + v.Length)..]);
        var changed = new List<string> { "CMakeLists.txt" };
        if (matches[0].Groups["fn"].Value != "set_if_not_defined") return changed;

        // ponytail: string and true/false cacheVariables only; the {"type": .., "value": ..} form is left as it is.
        foreach (var presets in new[] { "CMakePresets.json", "CMakeUserPresets.json" }.Select(f => Path.Combine(p.Root, f)).Where(File.Exists))
        {
            var json = File.ReadAllText(presets);
            var updated = Regex.Replace(json, $@"""{known.Name}""\s*:\s*(?:""[^""]*""|true|false)", $"\"{known.Name}\": \"{cached}\"");
            if (updated == json) continue;
            File.WriteAllText(presets, updated);
            changed.Add(Path.GetFileName(presets));
        }
        changed.AddRange(p.WriteCaches(known.Name, cached).Select(b => $"the cache of {b}"));
        return changed;
    }

    static IEnumerable<string> PresetValues(string root, string name) =>
        new[] { "CMakePresets.json", "CMakeUserPresets.json" }.Select(f => Path.Combine(root, f)).Where(File.Exists)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), $@"""{name}""\s*:\s*(?:""(?<v>[^""]*)""|(?<v>true|false))").Select(m => m.Groups["v"].Value));

    /// <summary>The modules of the Qt the build found (Qt5Core_DIR / Qt6Core_DIR in its cache: lib/cmake/Qt5&lt;Module&gt;); empty when unknown.</summary>
    public static List<string> QtModules(TemplateProject p) => QtModules(p, File.ReadAllText(Path.Combine(p.Root, "CMakeLists.txt")));

    static List<string> QtModules(TemplateProject p, string cmakeLists)
    {
        var major = p.CMakeCache.GetValueOrDefault("QT_MAJOR_VERSION")
            ?? (Rx("QT_MAJOR_VERSION").Match(cmakeLists) is { Success: true } m ? ValueOf(m) : "5");
        if (!p.CMakeCache.TryGetValue($"Qt{major}Core_DIR", out var core) || !Directory.Exists(core)) return [];
        // ponytail: a name filter; it also lets through a few helper packages (Qt5QmlImportScanner, Qt6HostInfo).
        return Directory.GetDirectories(Path.GetDirectoryName(Path.GetFullPath(core))!, $"Qt{major}*")
            .Select(d => Path.GetFileName(d)[(2 + major.Length)..])
            .Where(n => n.Length > 0 && !Regex.IsMatch(n, "(Private|Tools|Support|Internals)$|^Bundled"))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
