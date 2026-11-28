using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CmakeLibManager.Core;

/// <summary>A dependency as declared in a .cmake file: set(LIB_NAME ..), set(GIT_REPO ..), set(GIT_TAG ..).</summary>
public sealed record Declaration(string LibName, string? GitRepo, string? GitTag, string? Description, string File);

public enum McpRegistration { Added, Updated, AlreadyPresent }

/// <summary>A project created from QT_cmake_library_template (any template version).</summary>
public sealed class TemplateProject
{
    public required string Root { get; init; }
    public required string LibraryName { get; init; }
    /// <summary>LIBRARY_VERSION from the root CMakeLists.txt.</summary>
    public required string LibraryVersion { get; init; }
    public required string TemplateVersion { get; init; }
    /// <summary>Visible configure presets of CMakePresets.json (empty for old CMakeSettings.json projects).</summary>
    public required IReadOnlyList<string> ConfigurePresets { get; init; }
    /// <summary>Preset selected in Visual Studio (.vs/ProjectSettings.json), if known.</summary>
    public string? ActivePreset { get; init; }
    /// <summary>Binary dir whose CMakeCache.txt was read; null when the project was never configured.</summary>
    public string? BuildDir { get; init; }
    /// <summary>FETCHCONTENT_BASE_DIR: where the &lt;name&gt;-src clones live.</summary>
    public string? DependencyCacheDir { get; init; }
    public required IReadOnlyDictionary<string, string> CMakeCache { get; init; }
    /// <summary>Declarations by LIB_NAME (case-insensitive). The project's own files win over transitive ones.</summary>
    public required IReadOnlyDictionary<string, Declaration> Declarations { get; init; }
    /// <summary>Declarations that lost to an earlier one with the same LIB_NAME (diamond dependencies).</summary>
    public IReadOnlyList<Declaration> OtherDeclarations { get; init; } = [];
    /// <summary>Changeable values in the project's own dependencies/*.cmake files (never in fetched clones).</summary>
    public required IReadOnlyList<Setting> Settings { get; init; }
    /// <summary>The project's dependency folder: one .cmake file per direct dependency.</summary>
    public string DependenciesDir => Path.Combine(Root, "dependencies");

    /// <summary>Walks up from <paramref name="startDir"/> to the first CMakeLists.txt carrying "## Template version:".</summary>
    public static TemplateProject? Find(string startDir)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(startDir)); dir != null; dir = dir.Parent)
        {
            var cmakeLists = Path.Combine(dir.FullName, "CMakeLists.txt");
            if (!File.Exists(cmakeLists)) continue;
            var text = File.ReadAllText(cmakeLists);
            var version = Regex.Match(text, @"Template version:\s*([0-9.]+)");
            // VS passes folders as "E:\x\MyLib\": without trimming, the parent folder (consumers) would be the project itself.
            if (version.Success) return Load(Path.TrimEndingDirectorySeparator(dir.FullName), text, version.Groups[1].Value);
        }
        return null;
    }

    static TemplateProject Load(string root, string cmakeLists, string templateVersion)
    {
        var libraryName = Regex.Match(cmakeLists, @"set\(\s*LIBRARY_NAME\s+([^\s)]+)").Groups[1].Value;
        var libraryVersion = Regex.Match(cmakeLists, @"set\(\s*LIBRARY_VERSION\s+""?([^\s"")]+)").Groups[1].Value;
        var preset = ReadActivePreset(root);
        var buildDir = FindBuildDir(root, preset);
        var cache = buildDir == null ? new Dictionary<string, string>() : ReadCMakeCache(Path.Combine(buildDir, "CMakeCache.txt"));
        var depCache = cache.TryGetValue("FETCHCONTENT_BASE_DIR", out var d) && d != "" ? Path.GetFullPath(d) : null;
        if (cache.TryGetValue("GIT_EXECUTABLE", out var git) && File.Exists(git)) Git.Fallback ??= git;

        var declarations = new Dictionary<string, Declaration>(StringComparer.OrdinalIgnoreCase);
        var others = new List<Declaration>();
        void Add(Declaration? decl)
        {
            // The library's own <LIBRARY_NAME>.cmake (published for consumers) is not a dependency of itself.
            if (decl != null && !decl.LibName.Equals(libraryName, StringComparison.OrdinalIgnoreCase)
                && !declarations.TryAdd(decl.LibName, decl))
                others.Add(decl);
        }
        foreach (var f in CMakeFiles(root, depCache)) Add(ParseDeclaration(f));
        // Transitive declarations: only from the clones of declared dependencies, since a removed dependency's clone stays in the cache.
        // ponytail: project files win, then transitive ones in discovery order. Real CMake uses "first populated wins"
        // in include order, so differing GIT_TAGs are only reported (Dependency.TagConflicts), not resolved.
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var more = depCache != null; more;)
        {
            more = false;
            foreach (var name in declarations.Keys.Where(read.Add).ToList())
            {
                more = true;
                var depDir = Path.Combine(depCache!, name.ToLowerInvariant() + "-src", "dependencies");
                if (Directory.Exists(depDir))
                    foreach (var f in Directory.GetFiles(depDir, "*.cmake")) Add(ParseDeclaration(f));
            }
        }

        return new TemplateProject
        {
            Root = root,
            LibraryName = libraryName,
            LibraryVersion = libraryVersion,
            TemplateVersion = templateVersion,
            ConfigurePresets = ReadPresets(root),
            ActivePreset = preset,
            BuildDir = buildDir,
            DependencyCacheDir = depCache,
            CMakeCache = cache,
            Declarations = declarations,
            OtherDeclarations = others,
            Settings = Directory.Exists(Path.Combine(root, "dependencies"))
                ? Directory.GetFiles(Path.Combine(root, "dependencies"), "*.cmake").OrderBy(f => f).SelectMany(Setting.Parse).ToList()
                : [],
        };
    }

    /// <summary>Every dependency the project or one of its dependencies declares. Clones nothing declares any more are left out.</summary>
    public IReadOnlyList<Dependency> GetDependencies() =>
        Declarations.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(MakeDependency).ToList();

    Dependency MakeDependency(string name)
    {
        Declarations.TryGetValue(name, out var decl);
        name = decl?.LibName ?? name;
        var lower = name.ToLowerInvariant();

        // Local source, same priority as the template: CMake's per-dependency override,
        // then USE_LOCAL_DEPENDENCIES + LOCAL_DEPENDENCIES_PATH/<LIB_NAME>.
        string? local = null;
        if (CMakeCache.TryGetValue("FETCHCONTENT_SOURCE_DIR_" + name.ToUpperInvariant(), out var overrideDir) && overrideDir != "")
            local = Path.GetFullPath(overrideDir);
        else if (IsOn("USE_LOCAL_DEPENDENCIES")
                 && CMakeCache.TryGetValue("LOCAL_DEPENDENCIES_PATH", out var localRoot) && localRoot != ""
                 && Directory.Exists(Path.Combine(Path.GetFullPath(localRoot, Root), name)))
            local = Path.Combine(Path.GetFullPath(localRoot, Root), name);

        var source = local ?? (DependencyCacheDir == null ? null : Path.Combine(DependencyCacheDir, lower + "-src"));
        var all = decl == null ? [] : OtherDeclarations.Where(x => x.LibName.Equals(decl.LibName, StringComparison.OrdinalIgnoreCase)).Prepend(decl).ToList();
        return new Dependency(name, source, local != null, decl)
        {
            DeclaredBy = decl == null ? null : DeclaredBy(decl),
            TagConflicts = all.Select(x => x.GitTag).Distinct().Count() > 1
                ? all.Select(x => $"{x.GitTag ?? "?"} ({DeclaredBy(x) ?? "this project"})").ToList()
                : [],
        };
    }

    /// <summary>The dependency whose clone holds <paramref name="d"/>'s file (&lt;cache&gt;/otherlib-src/dependencies/X.cmake), null for the project's own files.</summary>
    string? DeclaredBy(Declaration d)
    {
        if (DependencyCacheDir == null || !d.File.StartsWith(DependencyCacheDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        var lower = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(d.File)))![..^"-src".Length];
        return Declarations.TryGetValue(lower, out var owner) ? owner.LibName : lower;
    }

    /// <summary>The project's dependency files, without order.cmake.</summary>
    public List<string> DependencyFiles() => !Directory.Exists(DependenciesDir) ? [] : Directory.GetFiles(DependenciesDir, "*.cmake")
        .Where(f => !Path.GetFileName(f).Equals("order.cmake", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Copies a catalog file into dependencies/, like CmakeLibCreator does. The next build configures and downloads it.</summary>
    public void AddDependency(CatalogEntry entry)
    {
        if (entry.Name.Equals(LibraryName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{LibraryName} can't depend on itself");
        var target = Path.Combine(DependenciesDir, Path.GetFileName(entry.File));
        if (File.Exists(target)) throw new InvalidOperationException($"{entry.Name} is already a dependency ({target})");
        Directory.CreateDirectory(DependenciesDir);
        File.Copy(entry.File, target);
        RequestReconfigure();
    }

    /// <summary>Deletes dependencies/&lt;name&gt;.cmake. Its clone stays in the shared cache; the next build configures without it.</summary>
    public void RemoveDependency(string name)
    {
        var file = DependencyFiles().FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"'{name}' has no file in {DependenciesDir}");
        File.Delete(file);
        RequestReconfigure();
    }

    // dependencies.cmake collects dependencies/*.cmake with a plain file(GLOB), which CMake doesn't watch.
    // CMakeLists.txt is an input of every build, so a newer one makes the next build re-run the configure step.
    void RequestReconfigure() => File.SetLastWriteTimeUtc(Path.Combine(Root, "CMakeLists.txt"), DateTime.UtcNow);

    /// <summary>Server key in .mcp.json; Claude Code prefixes the tools with it (mcp__clm-MyLib__list_dependencies).</summary>
    public string McpServerKey => "clm-" + LibraryName;

    /// <summary>
    /// Adds the clm MCP server to &lt;root&gt;/.mcp.json, creating the file if needed. Never overwrites an existing entry.
    /// The entry from before the rename to CmakeLibManager ("tdeps-&lt;LIBRARY_NAME&gt;" with one of tdeps' default commands)
    /// is replaced by the new one (Updated). Throws (file untouched) when the file is not valid JSON.
    /// </summary>
    public McpRegistration RegisterMcpServer()
    {
        var file = Path.Combine(Root, ".mcp.json");
        var json = File.Exists(file)
            ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidDataException($"{file} is not a JSON object")
            : new JsonObject();
        if (json["mcpServers"] is not JsonObject servers)
        {
            if (json["mcpServers"] != null) throw new InvalidDataException($"'mcpServers' in {file} is not an object");
            json["mcpServers"] = servers = new JsonObject();
        }
        var result = McpRegistration.Added;
        var oldKey = "tdeps-" + LibraryName;
        if (servers[oldKey] is JsonObject old && old["command"]?.GetValue<string>() is "tdeps" or @"${LOCALAPPDATA}\tdeps\bin\tdeps.exe")
        {
            servers.Remove(oldKey);
            result = McpRegistration.Updated;
        }
        if (servers[McpServerKey] != null)
        {
            if (result != McpRegistration.Updated) return McpRegistration.AlreadyPresent;
        }
        // No --project: Claude Code starts the server in the project folder, and the file stays machine independent.
        else servers[McpServerKey] = new JsonObject { ["command"] = McpCommand, ["args"] = new JsonArray("mcp") };
        File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return result;
    }

    /// <summary>What .mcp.json starts: the clm the VS extension installs (<see cref="ClmInstall"/>). Claude Code expands ${VAR}, so it suits every user.</summary>
    public const string McpCommand = @"${LOCALAPPDATA}\CmakeLibManager\bin\clm.exe";

    static List<string> ReadPresets(string root)
    {
        var file = Path.Combine(root, "CMakePresets.json");
        if (!File.Exists(file)) return [];
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("configurePresets", out var presets)) return [];
            return presets.EnumerateArray()
                .Where(p => !(p.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True))
                .Select(p => p.GetProperty("name").GetString()!)
                .ToList();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
    }

    bool IsOn(string var) => CMakeCache.TryGetValue(var, out var v) && Setting.IsTrue(v);

    /// <summary>The cached value when it differs from the .cmake default (the build uses the cached one), else null.</summary>
    public string? CacheOverride(Setting s) =>
        CMakeCache.TryGetValue(s.Name, out var c) && (s.IsBool ? Setting.IsTrue(c) != s.IsOn : c != s.Value) ? c : null;

    /// <summary>
    /// Changes a setting in its .cmake file (so a fresh clone gets it) and in the CMakeCache.txt of every configured build,
    /// because option() and set(CACHE) never replace a cached value. Both files are inputs of the build,
    /// so the next build re-runs CMake by itself. Returns the build folders whose cache changed.
    /// </summary>
    public List<string> SetSetting(string name, string value)
    {
        var s = Settings.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"unknown setting '{name}'. Known: {string.Join(", ", Settings.Select(x => x.Name))}");
        return WriteCaches(s.Name, Setting.WriteDefault(s.File, s.Name, value));
    }

    /// <summary>Sets <paramref name="name"/> in every configured build's CMakeCache.txt that has it. Returns those build folders.</summary>
    internal List<string> WriteCaches(string name, string value)
    {
        var changed = new List<string>();
        foreach (var dir in ConfiguredBuildDirs(Root))
        {
            var file = Path.Combine(dir, "CMakeCache.txt");
            var text = File.ReadAllText(file);
            var updated = Regex.Replace(text, $@"(?m)^({Regex.Escape(name)}:[A-Z]+=)[^\r\n]*", m => m.Groups[1].Value + value);
            if (updated == text) continue;
            File.WriteAllText(file, updated);
            changed.Add(Path.GetFileName(dir));
        }
        return changed;
    }

    static string? ReadActivePreset(string root)
    {
        var file = Path.Combine(root, ".vs", "ProjectSettings.json");
        if (!File.Exists(file)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("CurrentProjectSetting", out var p) ? p.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // Template 1.7 uses build/<preset>; older projects use VS's default out/build/<preset>.
    static List<string> ConfiguredBuildDirs(string root) =>
        new[] { Path.Combine(root, "build"), Path.Combine(root, "out", "build") }
            .Where(Directory.Exists)
            .SelectMany(Directory.GetDirectories)
            .Where(dir => File.Exists(Path.Combine(dir, "CMakeCache.txt")))
            .ToList();

    static string? FindBuildDir(string root, string? preset)
    {
        var configured = ConfiguredBuildDirs(root);
        return configured.FirstOrDefault(dir => Path.GetFileName(dir).Equals(preset, StringComparison.OrdinalIgnoreCase))
            ?? configured.OrderByDescending(dir => File.GetLastWriteTimeUtc(Path.Combine(dir, "CMakeCache.txt"))).FirstOrDefault();
    }

    /// <summary>Reads NAME:TYPE=VALUE entries of a CMakeCache.txt.</summary>
    public static Dictionary<string, string> ReadCMakeCache(string file)
    {
        var result = new Dictionary<string, string>();
        foreach (var line in File.ReadLines(file))
        {
            if (line.StartsWith("//") || line.StartsWith('#')) continue;
            var m = Regex.Match(line, @"^([^:=]+):[A-Z]+=(.*)$");
            if (m.Success) result[m.Groups[1].Value] = m.Groups[2].Value;
        }
        return result;
    }

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
        { "build", "out", "installation", "bin", "lib", "include", "cache" };

    // *.cmake files of the project itself: skips build output and fetched sources (old layouts keep them under dependencies/).
    static IEnumerable<string> CMakeFiles(string dir, string? depCache)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*.cmake")) yield return f;
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            var name = Path.GetFileName(sub);
            if (name.StartsWith('.') || SkipDirs.Contains(name)
                || name.EndsWith("-src") || name.EndsWith("-build") || name.EndsWith("-subbuild")
                || string.Equals(Path.GetFullPath(sub), depCache, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var f in CMakeFiles(sub, depCache)) yield return f;
        }
    }

    public static Declaration? ParseDeclaration(string file)
    {
        var raw = File.ReadAllText(file);
        // Strip comments first: cmake/utility.cmake carries a whole example dependency inside #[[ ]].
        var code = Regex.Replace(raw, @"#\[(=*)\[.*?\]\1\]", "", RegexOptions.Singleline);
        code = Regex.Replace(code, @"#[^\n]*", "");

        string? Var(string name)
        {
            var m = Regex.Match(code, $@"\bset\(\s*{name}\s+""?([^\s"")]+)");
            return m.Success && !m.Groups[1].Value.Contains("${") ? m.Groups[1].Value : null;
        }

        var libName = Var("LIB_NAME");
        return libName == null ? null : new Declaration(libName, Var("GIT_REPO"), Var("GIT_TAG"), ReadDescription(file), file);
    }

    /// <summary>The "## description: ..." line of a dependency file (CmakeLibCreator shows it as tooltip).</summary>
    public static string? ReadDescription(string file)
    {
        var m = Regex.Match(File.ReadAllText(file), @"^##\s*description:\s*(.*?)\s*$", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value : null;
    }
}
