using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using CmakeLibManager.Core;

// Self-check of the update path on throwaway repos:
// a fake "remote" library plus a fake template project whose dependency cache holds a clone of it.
// Run: dotnet run --project tests/CoreCheck
var tmp = Directory.CreateTempSubdirectory("clm-check-").FullName;
try
{
    var remote = Path.Combine(tmp, "remote");
    var proj = Path.Combine(tmp, "proj");
    var cache = Path.Combine(proj, "build", "dependencies", "cache");
    var clone = Path.Combine(cache, "foo-src");
    Directory.CreateDirectory(remote);
    Directory.CreateDirectory(Path.Combine(proj, "dependencies"));
    Directory.CreateDirectory(Path.Combine(proj, "build", "x64-Debug"));

    await Must(tmp, "init", "-q", "-b", "main", remote);
    await Commit(remote, "Foo.h", "v1", "initial");
    await Must(tmp, "clone", "-q", remote, clone);

    File.WriteAllText(Path.Combine(proj, "CMakeLists.txt"), "## Template version: 1.7.2\nset(LIBRARY_NAME App)  # <AUTO_REPLACED>\nset(LIBRARY_VERSION \"1.2.3\")  # <AUTO_REPLACED>\n");
    File.WriteAllText(Path.Combine(proj, "App.cmake"), "set(LIB_NAME App)\nset(GIT_REPO https://example.invalid/App.git)\n");
    WriteFooDeclaration("main");
    File.WriteAllText(Path.Combine(proj, "build", "x64-Debug", "CMakeCache.txt"),
        $"# comment\nFETCHCONTENT_BASE_DIR:PATH={cache.Replace('\\', '/')}\nFETCHCONTENT_SOURCE_DIR_FOO:PATH=\nFOO_FEATURE:BOOL=ON\nFOO_DIR:PATH=\n");

    await Commit(remote, "Foo.h", "v2", "change header");

    var project = TemplateProject.Find(Path.Combine(proj, "dependencies"))!;
    Check(project.LibraryName == "App" && project.TemplateVersion == "1.7.2", "project found from a sub folder");
    var deps = project.GetDependencies();
    Check(deps.Count == 1 && deps[0].Name == "Foo", "own App.cmake is not a dependency, Foo is");

    var foo = deps[0];
    await foo.RefreshAsync(fetch: true);
    Check(foo.State == DepState.Behind && foo.Behind == 1, "status: 1 behind");
    Check(foo.Incoming[0].Subject == "change header" && foo.IncomingChanges.Headers == 1, "status: incoming commit and changed header");
    Check(foo.IncomingFiles.SequenceEqual([Path.Combine(clone, "Foo.h")]), "status: the changed files, as full paths");

    var before = foo.Head!.Hash;
    var r = await foo.UpdateAsync();
    Check(r.Ok && foo.State == DepState.UpToDate && r.Changes.Headers == 1, "update fast-forwards the clone");

    r = await foo.RevertAsync();
    Check(r.Ok && foo.Head!.Hash == before && foo.State == DepState.Behind, "revert goes back and the branch is behind again");

    File.WriteAllText(Path.Combine(clone, "Foo.h"), "my edit");
    await foo.RefreshAsync(fetch: false);
    r = await foo.UpdateAsync();
    Check(!r.Ok && File.ReadAllText(Path.Combine(clone, "Foo.h")) == "my edit", "update refuses and keeps local edits");
    await Must(clone, "checkout", "--", "Foo.h");

    // GIT_TAG changed in the .cmake file: CMake would keep using the old clone, update must switch it.
    await Must(remote, "tag", "v2.0");
    WriteFooDeclaration("v2.0");
    foo = TemplateProject.Find(proj)!.GetDependencies()[0];
    await foo.RefreshAsync(fetch: true);
    Check(foo.State == DepState.Retarget && foo.IncomingFiles.Count == 1, "changed GIT_TAG is detected, with the files it changes");
    r = await foo.UpdateAsync();
    Check(r.Ok && foo.State == DepState.Pinned && foo.Tags.Contains("v2.0"), "update checks out the new tag");

    // Freeze for a release: GIT_TAG main -> the clone's commit (branch kept in a comment), and back.
    WriteFooDeclaration("main");
    await Must(clone, "checkout", "-q", "main");
    await Commit(remote, "Foo.h", "v3", "after the release");
    var release = TemplateProject.Find(proj)!;
    var releaseDeps = release.GetDependencies();
    await Task.WhenAll(releaseDeps.Select(d => d.RefreshAsync(fetch: true)));
    var frozenAt = releaseDeps[0].Head!.Hash;
    var frozen = Release.Freeze(releaseDeps);
    foo = TemplateProject.Find(proj)!.GetDependencies()[0];
    await foo.RefreshAsync(fetch: false);
    Check(frozen.Count == 1 && foo.WantedRef == frozenAt && foo.State == DepState.Pinned && !(await foo.UpdateAsync()).Ok
        && File.ReadAllText(Path.Combine(proj, "dependencies", "Foo.cmake")).Contains($"set(GIT_TAG {frozenAt})  # clm-frozen: main   # comment"),
        "freeze pins GIT_TAG to the tested commit; a frozen dependency is pinned, not behind");
    var unfrozen = Release.Unfreeze(TemplateProject.Find(proj)!);
    foo = TemplateProject.Find(proj)!.GetDependencies()[0];
    await foo.RefreshAsync(fetch: false);
    Check(unfrozen.Count == 1 && foo.WantedRef == "main" && foo.State == DepState.Behind
        && File.ReadAllText(Path.Combine(proj, "dependencies", "Foo.cmake")).Contains("set(GIT_TAG main)   # comment"),
        "unfreeze puts the branch back");
    var fooFile = Path.Combine(proj, "dependencies", "Foo.cmake");
    File.WriteAllText(fooFile, File.ReadAllText(fooFile).Replace("set(GIT_TAG main)", $"set(GIT_TAG {frozenAt})  # tdeps-frozen: main"));
    Check(Release.Unfreeze(TemplateProject.Find(proj)!).Count == 1 && File.ReadAllText(fooFile).Contains("set(GIT_TAG main)   # comment"),
        "unfreeze also reads the mark written before the rename (# tdeps-frozen:)");
    WriteFooDeclaration("v2.0");
    await Must(clone, "checkout", "-q", "--detach", "v2.0");

    var version = Release.SetVersion(TemplateProject.Find(proj)!, "minor");
    Check(version == "1.3.0" && File.ReadAllText(Path.Combine(proj, "CMakeLists.txt")).Contains("set(LIBRARY_VERSION \"1.3.0\")")
        && Release.SetVersion(TemplateProject.Find(proj)!, "2.0") == "2.0" && TemplateProject.Find(proj)!.LibraryVersion == "2.0",
        "version: bump and set LIBRARY_VERSION");
    try { Release.SetVersion(TemplateProject.Find(proj)!, "next"); Check(false, "a bad version is refused"); }
    catch (ArgumentException) { Check(true, "a bad version is refused"); }

    // Consumers: template projects next to this one that use it.
    var user = Path.Combine(tmp, "user");
    Directory.CreateDirectory(Path.Combine(user, "dependencies"));
    File.WriteAllText(Path.Combine(user, "CMakeLists.txt"), "## Template version: 1.7.2\nset(LIBRARY_NAME User)\n");
    File.WriteAllText(Path.Combine(user, "dependencies", "App.cmake"), "set(LIB_NAME App)\nset(GIT_TAG main)\n");
    var consumers = await Consumers.FindAsync(TemplateProject.Find(proj)!, fetch: false);
    Check(consumers.Count == 1 && consumers[0].Project.LibraryName == "User" && consumers[0].StateText == "not configured",
        "consumers: the projects next to this one that use it");

    // Settings: the default changes in the .cmake file and the value in the build's CMakeCache.txt.
    var p2 = TemplateProject.Find(proj)!;
    Check(string.Join(",", p2.Settings.Select(s => s.Name)) == "FOO_FEATURE,FOO_DIR,NO_EXAMPLES",
        "settings: option, set CACHE and set(X True); not commented, FORCEd, computed or duplicated ones");
    var builds = p2.SetSetting("foo_feature", "OFF");
    var fooCmake = File.ReadAllText(Path.Combine(proj, "dependencies", "Foo.cmake"));
    var cacheText = File.ReadAllText(Path.Combine(proj, "build", "x64-Debug", "CMakeCache.txt"));
    Check(builds.SequenceEqual(["x64-Debug"]) && fooCmake.Contains("""option(FOO_FEATURE "Foo's feature" OFF)""") && cacheText.Contains("FOO_FEATURE:BOOL=OFF\n"),
        "option: new default in the .cmake file and in the cache");
    p2.SetSetting("FOO_DIR", @"C:\some dir");
    p2.SetSetting("NO_EXAMPLES", "off");
    fooCmake = File.ReadAllText(Path.Combine(proj, "dependencies", "Foo.cmake"));
    cacheText = File.ReadAllText(Path.Combine(proj, "build", "x64-Debug", "CMakeCache.txt"));
    Check(fooCmake.Contains("""set(FOO_DIR "C:/some dir" CACHE PATH""") && cacheText.Contains("FOO_DIR:PATH=C:/some dir\n")
        && fooCmake.Contains("set(NO_EXAMPLES False)") && fooCmake.Contains("# set(FOO_COMMENTED ON)"),
        "path setting quoted with forward slashes, True/False spelling kept, comments untouched");
    try { p2.SetSetting("FOO_FEATURE", "maybe"); Check(false, "bad bool value is refused"); }
    catch (ArgumentException) { Check(true, "bad bool value is refused"); }

    // Project settings: the root CMakeLists.txt; set_if_not_defined ones also where a preset or the cache would win.
    var rootCMake = Path.Combine(proj, "CMakeLists.txt");
    var cacheFile = Path.Combine(proj, "build", "x64-Debug", "CMakeCache.txt");
    var presetsFile = Path.Combine(proj, "CMakePresets.json");
    var qtCmake = Path.Combine(tmp, "qt", "lib", "cmake");
    foreach (var m in new[] { "Qt5", "Qt5Core", "Qt5Gui", "Qt5Network", "Qt5Sql", "Qt5LinguistTools", "Qt5AccessibilitySupport" }) Directory.CreateDirectory(Path.Combine(qtCmake, m));
    File.AppendAllText(rootCMake, "set(QT_ENABLE ON)\t# <AUTO_REPLACED>\nset_if_not_defined(QT_DEPLOY ON)  # <AUTO_REPLACED>\n# Needed QT modules  # <AUTO_REPLACED>\n"
        + "set(QT_MODULES\n  Core\n  Gui\n)\nset(CMAKE_CXX_STANDARD 20)  # <AUTO_REPLACED>\nset(CMAKE_CXX_STANDARD_REQUIRED ON)\n"
        + "set_if_not_defined(COMPILE_UNITTESTS ON)\nset_if_not_defined(QT_MAJOR_VERSION 5)\n");
    File.AppendAllText(cacheFile, $"QT_DEPLOY:UNINITIALIZED=ON\nQt5Core_DIR:PATH={Path.Combine(qtCmake, "Qt5Core").Replace('\\', '/')}\n");
    File.WriteAllText(presetsFile, """{ "configurePresets": [ { "name": "base", "hidden": true, "cacheVariables": { "QT_DEPLOY": "ON" } } ] }""");
    var p3 = TemplateProject.Find(proj)!;
    var ps = ProjectSettings.Read(p3);
    Check(string.Join(",", ps.Select(s => $"{s.Name}={s.Value}")) == "CMAKE_CXX_STANDARD=20,QT_ENABLE=ON,QT_MODULES=Core Gui,QT_DEPLOY=ON,COMPILE_UNITTESTS=ON"
        && ps.First(s => s.Name == "QT_MODULES").Choices.SequenceEqual(["Core", "Gui", "Network", "Sql"]) && ps.All(s => s.Note == null),
        "project settings are read from CMakeLists.txt; Qt modules from the Qt the build found, without tools and support packages");
    var changedAt = ProjectSettings.Set(p3, "qt_deploy", "off");
    Check(changedAt.SequenceEqual(["CMakeLists.txt", "CMakePresets.json", "the cache of x64-Debug"])
        && File.ReadAllText(rootCMake).Contains("set_if_not_defined(QT_DEPLOY OFF)  # <AUTO_REPLACED>")
        && File.ReadAllText(presetsFile).Contains("\"QT_DEPLOY\": \"OFF\"") && File.ReadAllText(cacheFile).Contains("QT_DEPLOY:UNINITIALIZED=OFF\n"),
        "a set_if_not_defined setting changes in CMakeLists.txt, the preset and the cache (those win over the file)");
    File.WriteAllText(presetsFile, File.ReadAllText(presetsFile).Replace("\"OFF\"", "true"));
    Check(ProjectSettings.Read(TemplateProject.Find(proj)!).First(s => s.Name == "QT_DEPLOY").Note?.Contains("uses true") == true,
        "a preset that overrides the file is noted");
    ProjectSettings.Set(p3, "QT_MODULES", "core, network");
    ProjectSettings.Set(p3, "CMAKE_CXX_STANDARD", "23");
    var rootText = File.ReadAllText(rootCMake);
    Check(rootText.Contains("set(QT_MODULES\n  Core\n  Network\n)") && rootText.Contains("set(CMAKE_CXX_STANDARD 23)  # <AUTO_REPLACED>")
        && rootText.Contains("set(CMAKE_CXX_STANDARD_REQUIRED ON)") && ProjectSettings.Set(p3, "QT_ENABLE", "OFF").SequenceEqual(["CMakeLists.txt"]),
        "Qt modules one per line in the installed spelling; set() settings change only in CMakeLists.txt");
    Check(ArgThrows(() => ProjectSettings.Set(p3, "QT_MODULES", "Core Charts")) && ArgThrows(() => ProjectSettings.Set(p3, "QT_MODULES", " "))
        && ArgThrows(() => ProjectSettings.Set(p3, "CMAKE_CXX_STANDARD", "21")) && ArgThrows(() => ProjectSettings.Set(p3, "LIBRARY_NAME", "x")),
        "modules that are not installed, an empty list, unknown standards and settings are refused");

    // Rebuild preview from Ninja's records: object <- source (build.ninja, "$ " / "$:" escapes) and object <- headers (ninja -t deps).
    var bd = Path.Combine(tmp, "my build");
    var ninjaText = $"""
        build {Esc(bd)}\lib\CMakeFiles\Lib.dir\a.cpp.obj: CXX_COMPILER__Lib_unscanned_Debug {Esc(tmp)}\src\a.cpp || order
        build lib\Lib.lib: CXX_STATIC_LIBRARY_LINKER__Lib_Debug lib\CMakeFiles\Lib.dir\a.cpp.obj
        """;
    var depsText = """
        lib/CMakeFiles/Lib.dir/a.cpp.obj: #deps 1, deps mtime 1 (VALID)
            ../inc/a.h

        app/CMakeFiles/App.dir/main.cpp.obj: #deps 2, deps mtime 1 (VALID)
            ../inc/a.h
            ../inc/b.h

        lib/Lib_autogen/timestamp: #deps 1, deps mtime 1 (VALID)
            ../inc/a.h
        """;
    var impact = BuildImpact.Parse(bd, ninjaText, depsText);
    Check(impact.Describe([Path.Combine(tmp, "inc", "a.h")]) == "2 files to recompile: App 1, Lib 1"
        && impact.Describe([Path.Combine(tmp, "src", "a.cpp")]) == "1 file to recompile: Lib 1"
        && impact.Targets([Path.Combine(tmp, "inc", "c.h")]).Count == 0,
        "rebuild preview: headers and sources map to their objects, moc steps are not counted");

    // Unit tests: found in build.ninja, judged by the UnitTest library's result line (exit code 1 = passed), run in their folder.
    var found = UnitTests.Find(bd, $"""
        build {Esc(bd)}\Debug\MyLibTest.exe: CXX_EXECUTABLE_LINKER__MyLibTest_Debug unittests\MyLibTest\CMakeFiles\MyLibTest.dir\main.cpp.obj | x
        build MyLibTest.exe: phony {Esc(bd)}\Debug\MyLibTest.exe
        build Debug\Example.exe: CXX_EXECUTABLE_LINKER__Example_Debug examples\Example\CMakeFiles\Example.dir\main.cpp.obj
        """);
    Check(found.Count == 1 && found[0] == ("MyLibTest", Path.Combine(bd, "Debug", "MyLibTest.exe"), "unittests/MyLibTest"),
        "unit test exes are found in build.ninja (no examples, no phony aliases)");

    // build_in_vs: exes older than a source or header they are built from show that a build did not run. Only their own
    // inputs count: App and Tool share examples/App/, and Tool links neither App's files nor the library (issue #1).
    var pbd = Path.Combine(proj, "build", "x64-Debug");
    var staleNinja = $"""
        build ..\Debug\Lib.lib: CXX_STATIC_LIBRARY_LINKER__Lib_Debug core\CMakeFiles\Lib.dir\src\lib.cpp.obj
        build core\CMakeFiles\Lib.dir\src\lib.cpp.obj: CXX_COMPILER__Lib_unscanned_Debug {Esc(proj)}\core\src\lib.cpp || order
        build ..\Debug\App.exe: CXX_EXECUTABLE_LINKER__App_Debug examples\App\CMakeFiles\App.dir\main.cpp.obj | ..\Debug\Lib.lib || order
        build examples\App\CMakeFiles\App.dir\main.cpp.obj: CXX_COMPILER__App_unscanned_Debug {Esc(proj)}\examples\App\main.cpp || ${"${cmake_ninja_workdir}"}order
        build examples\App\CMakeFiles\App.dir\App_autogen\mocs_compilation.cpp.obj: CXX_COMPILER__App_unscanned_Debug {Esc(pbd)}\examples\App\App_autogen\mocs_compilation.cpp
        build ..\Debug\Tool.exe: CXX_EXECUTABLE_LINKER__Tool_Debug examples\App\CMakeFiles\Tool.dir\tool.cpp.obj
        build examples\App\CMakeFiles\Tool.dir\tool.cpp.obj: CXX_COMPILER__Tool_unscanned_Debug {Esc(proj)}\examples\App\tool.cpp
        build ..\Debug\T.exe: CXX_EXECUTABLE_LINKER__T_Debug unittests\T\CMakeFiles\T.dir\main.cpp.obj | ..\Debug\Lib.lib
        build unittests\T\CMakeFiles\T.dir\main.cpp.obj: CXX_COMPILER__T_unscanned_Debug {Esc(proj)}\unittests\T\main.cpp
        build T.exe: phony ..\Debug\T.exe
        """;
    var staleDeps = """
        examples/App/CMakeFiles/App.dir/main.cpp.obj: #deps 1, deps mtime 1 (VALID)
            ../../examples/App/app.h

        unittests/T/CMakeFiles/T.dir/main.cpp.obj: #deps 1, deps mtime 1 (VALID)
            ../../core/inc/lib.h
        """;
    File.WriteAllText(Path.Combine(pbd, "build.ninja"), staleNinja);
    var staleFiles = new[] { "core/src/lib.cpp", "core/inc/lib.h", "examples/App/main.cpp", "examples/App/app.h", "examples/App/tool.cpp",
        "unittests/T/main.cpp", "build/x64-Debug/examples/App/App_autogen/mocs_compilation.cpp" };
    var staleExes = new[] { "build/Debug/App.exe", "build/Debug/Tool.exe", "build/Debug/T.exe" };
    var now = DateTime.UtcNow;
    foreach (var f in staleFiles.Concat(staleExes))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(proj, f))!);
        File.WriteAllText(Path.Combine(proj, f), "");
        File.SetLastWriteTimeUtc(Path.Combine(proj, f), now.AddHours(staleExes.Contains(f) ? -1 : -2));
    }
    var staleProj = TemplateProject.Find(proj)!;
    var staleBuild = BuildImpact.Parse(pbd, staleNinja, staleDeps);
    string StaleAfterEdit(string? file)
    {
        if (file != null) File.SetLastWriteTimeUtc(Path.Combine(proj, file), now);
        var result = string.Join(" ", UnitTests.StaleExes(staleProj, staleBuild).Order());
        if (file != null) File.SetLastWriteTimeUtc(Path.Combine(proj, file), now.AddHours(-2));
        return result;
    }
    Check(StaleAfterEdit(null) == "" && StaleAfterEdit("examples/App/main.cpp") == "App.exe" && StaleAfterEdit("examples/App/tool.cpp") == "Tool.exe",
        "build_in_vs: an exe older than its own source is found, another exe of the same folder is not (issue #1)");
    Check(StaleAfterEdit("examples/App/app.h") == "App.exe" && StaleAfterEdit("core/inc/lib.h") == "T.exe"
        && StaleAfterEdit("core/src/lib.cpp") == "App.exe T.exe" && StaleAfterEdit("build/x64-Debug/examples/App/App_autogen/mocs_compilation.cpp") == "",
        "build_in_vs: headers (ninja -t deps) and linked libraries count; files the build generates do not");
    File.Delete(Path.Combine(proj, "build/Debug/Tool.exe"));
    Check(StaleAfterEdit(null) == "Tool.exe", "build_in_vs: a missing exe counts as out of date");
    File.Delete(Path.Combine(pbd, "build.ninja"));
    var hour = TimeSpan.FromHours(1);
    Check(UnitTests.Judge(1, false, null, hour).Outcome == TestOutcome.Passed && UnitTests.Judge(0, false, null, hour).Outcome == TestOutcome.Failed
        && UnitTests.Judge(1, false, false, hour).Outcome == TestOutcome.Failed && UnitTests.Judge(0, false, true, hour).Outcome == TestOutcome.Passed
        && UnitTests.Judge(unchecked((int)0xC0000005), false, true, hour) is { Outcome: TestOutcome.Crashed, Exit: var crash } && crash.Contains("access violation")
        && UnitTests.Judge(1, true, null, hour).Outcome == TestOutcome.TimedOut,
        "verdict: exit code 1 = passed, 0 = failed, the result line wins, other codes are crashes");
    var testDir = Path.Combine(tmp, "tests");
    Directory.CreateDirectory(testDir);
    // Qt's bin folder goes on the test run's PATH (windeployqt may not copy every DLL into build/<Config>).
    Directory.CreateDirectory(Path.Combine(testDir, "Qt", "bin"));
    File.WriteAllText(Path.Combine(testDir, "QtCache.txt"), $"Qt5Core_DIR:PATH={Path.Combine(testDir, "Qt").Replace('\\', '/')}/lib/cmake/Qt5Core\n");
    Check(QtDeploy.QtPrefix(Path.Combine(testDir, "QtCache.txt")) == Path.Combine(testDir, "Qt"), "the Qt prefix comes from Qt5Core_DIR in CMakeCache.txt");
    File.WriteAllText(Path.Combine(testDir, "out.txt"), """
        Running 2 tests...
         +-All Tests: FAIL
         |  +-TST_a: FAIL
         |  |  +-TST_a::ok: PASS
         |  |  |  Line [10]: is it? PASS
         |  |  | "TST_a::ok" Testresult: PASS
         |  |  +--------------------------------------
         |  |  +-TST_a::bad: FAIL
         |  |  |  Line [20]: Expected (a) to equal (b)
         |  |  |             a = 1 FAIL
         |  |  |  Line [21]: a message without state
         |  |  | "TST_a::bad" Testresult: FAIL
         |  |  +-TST_a::thrown: FAIL
         |  | "TST_a" Testresult: FAIL
         |  +-TST_b: PASS
         |  |  +-TST_b::one: PASS
         | "All Tests" Testresult: FAIL
         +--------------------------------------
        """);
    File.WriteAllText(Path.Combine(testDir, "fails.bat"), "@type out.txt\r\n@exit /b 0\r\n");   // relative: runs in its own folder
    File.WriteAllText(Path.Combine(testDir, "passes.bat"), "@echo  +-All Tests: PASS\r\n@echo  ^| \"All Tests\" Testresult: PASS\r\n@exit /b 1\r\n");
    File.WriteAllText(Path.Combine(testDir, "hangs.bat"), "@ping -n 30 127.0.0.1 >nul\r\n");
    var fails = await UnitTests.RunOneAsync("fails", Path.Combine(testDir, "fails.bat"), hour);
    var passes = await UnitTests.RunOneAsync("passes", Path.Combine(testDir, "passes.bat"), hour);
    var hangs = await UnitTests.RunOneAsync("hangs", Path.Combine(testDir, "hangs.bat"), TimeSpan.FromSeconds(1));
    Check(fails is { Outcome: TestOutcome.Failed, Passed: 2, Failed: 2 }
        && fails.Failures.SequenceEqual(["TST_a > TST_a::bad: Line [20]: Expected (a) to equal (b) a = 1", "TST_a > TST_a::thrown: FAIL"]),
        "a failed run: tests counted, failing assertion (over two lines) and failed test listed");
    Check(passes is { Outcome: TestOutcome.Passed, Exit: "exit 1 (= PASSED)" } && hangs.Outcome == TestOutcome.TimedOut && hangs.Duration < TimeSpan.FromSeconds(15),
        "exit code 1 with a PASS line is a pass; a hanging exe is killed");
    Check(UnitTests.Headline([fails, passes]) == "RESULT: TESTS FAILED (fails FAILED; 2 tests passed, 2 failed)"
        && UnitTests.Headline([passes]).StartsWith("RESULT: ALL TESTS PASSED") && UnitTests.Describe([passes]).Contains("Exit code 1 means success here"),
        "the report starts with an unmistakable result and explains the exit codes");

    // Catalog: a shallow clone of the template's "dependencies" branch; add copies a file, remove deletes it.
    var catalogRepo = Path.Combine(tmp, "template");
    Directory.CreateDirectory(Path.Combine(catalogRepo, "dependencies"));
    await Must(tmp, "init", "-q", "-b", "dependencies", catalogRepo);
    File.WriteAllText(Path.Combine(catalogRepo, "dependencies", "App.cmake"), "set(LIB_NAME App)\n");
    await Commit(catalogRepo, "dependencies/Bar.cmake", "## description: the bar library\nfunction(dep)\n    set(LIB_NAME Bar)\nendfunction()\n", "catalog");
    var catalogDir = Path.Combine(tmp, "catalog");
    var (catalog, catalogError) = await Catalog.LoadAsync(dir: catalogDir, repo: catalogRepo);
    Check(catalogError == null && string.Join(",", catalog.Select(e => e.Name)) == "App,Bar" && catalog[1].Description == "the bar library",
        "catalog is cloned and lists its files with their description");
    await Commit(catalogRepo, "dependencies/Baz.cmake", "set(LIB_NAME Baz)\n", "new entry");
    (catalog, catalogError) = await Catalog.LoadAsync(dir: catalogDir, repo: catalogRepo);
    Check(catalogError == null && catalog.Any(e => e.Name == "Baz"), "catalog refresh picks up new entries");

    var cmakeLists = Path.Combine(proj, "CMakeLists.txt");
    File.SetLastWriteTimeUtc(cmakeLists, DateTime.UtcNow.AddDays(-1));
    p2.AddDependency(catalog.First(e => e.Name == "Bar"));
    Check(File.Exists(Path.Combine(proj, "dependencies", "Bar.cmake")) && File.GetLastWriteTimeUtc(cmakeLists) > DateTime.UtcNow.AddMinutes(-1)
        && TemplateProject.Find(proj)!.Declarations.ContainsKey("Bar"), "add copies the file and makes the next build reconfigure");
    Check(Throws(() => p2.AddDependency(catalog.First(e => e.Name == "Bar"))) && Throws(() => p2.AddDependency(catalog.First(e => e.Name == "App"))),
        "add refuses a dependency that is already there, and the project itself");
    p2.RemoveDependency("bar");
    Check(!File.Exists(Path.Combine(proj, "dependencies", "Bar.cmake")) && Throws(() => p2.RemoveDependency(@"..\CMakeLists")),
        "remove deletes only files in dependencies/");

    // A fetched dependency declares Foo with another GIT_TAG (diamond), and a dependency of its own.
    var bar = Path.Combine(cache, "bar-src", "dependencies");
    Directory.CreateDirectory(bar);
    File.WriteAllText(Path.Combine(bar, "Foo.cmake"), "set(LIB_NAME Foo)\nset(GIT_TAG v9)\n");
    File.WriteAllText(Path.Combine(bar, "Qux.cmake"), "set(LIB_NAME Qux)\n");
    Check(TemplateProject.Find(proj)!.GetDependencies().All(x => x.Name is not ("bar" or "Bar" or "Qux")),
        "the clone of a removed dependency (and what it declares) is left out");
    var barFile = Path.Combine(proj, "dependencies", "Bar.cmake");
    File.WriteAllText(barFile, "set(LIB_NAME Bar)\n");
    var transitive = TemplateProject.Find(proj)!.GetDependencies();
    var fooDep = transitive.First(x => x.Name == "Foo");
    Check(fooDep.TagConflicts.SequenceEqual(["v2.0 (this project)", "v9 (Bar)"]) && fooDep.DeclaredBy == null
        && transitive.First(x => x.Name == "Qux").DeclaredBy == "Bar", "differing GIT_TAGs are reported, transitive dependencies name their parent");
    File.Delete(barFile);
    Check(TemplateProject.Find(proj + Path.DirectorySeparatorChar)!.Root == proj, "the project root has no trailing separator (VS passes one)");
    Check(VisualStudio.Belongs(proj, proj + Path.DirectorySeparatorChar) && VisualStudio.Belongs(proj, Path.Combine(proj, "build", "x.sln"))
        && !VisualStudio.Belongs(proj, proj + "2") && !VisualStudio.Belongs(proj, tmp) && !VisualStudio.Belongs(proj, ""),
        "a VS instance belongs to the project when its open folder or solution is in it");
    Directory.Delete(Path.Combine(cache, "bar-src"), recursive: true);

    // .mcp.json: merged into an existing file, other servers kept, never registered twice.
    var mcpJson = Path.Combine(proj, ".mcp.json");
    File.WriteAllText(mcpJson, """{ "mcpServers": { "other": { "command": "x" } } }""");
    Check(project.RegisterMcpServer() == McpRegistration.Added && project.RegisterMcpServer() == McpRegistration.AlreadyPresent,
        "init-mcp adds the server once");
    var mcpText = File.ReadAllText(mcpJson);
    Check(mcpText.Contains("\"other\"") && mcpText.Contains("\"clm-App\"") && mcpText.Contains("${LOCALAPPDATA}\\\\CmakeLibManager\\\\bin\\\\clm.exe"),
        "init-mcp keeps the other servers and starts the clm the extension installs");
    File.WriteAllText(mcpJson, """{ "mcpServers": { "tdeps-App": { "command": "${LOCALAPPDATA}\\tdeps\\bin\\tdeps.exe", "args": ["mcp"] }, "other": { "command": "x" } } }""");
    Check(project.RegisterMcpServer() == McpRegistration.Updated && !File.ReadAllText(mcpJson).Contains("tdeps")
        && File.ReadAllText(mcpJson).Contains("\"clm-App\"") && File.ReadAllText(mcpJson).Contains("\"x\"")
        && project.RegisterMcpServer() == McpRegistration.AlreadyPresent,
        "the server from before the rename (tdeps-App) becomes clm-App; others are left alone");

    // The extension's clm copy: copied once, and a running copy (open without delete-sharing denied) is renamed, not overwritten.
    var bundled = Path.Combine(tmp, "bundle", "clm.exe");
    var installed = Path.Combine(tmp, "install", "bin", "clm.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
    File.WriteAllText(bundled, "v1");
    Check(ClmInstall.Ensure(bundled, installed) && !ClmInstall.Ensure(bundled, installed), "clm is copied once");
    File.WriteAllText(bundled, "v2 longer");
    using (new FileStream(installed, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))   // like a running exe
        Check(ClmInstall.Ensure(bundled, installed) && File.ReadAllText(installed) == "v2 longer"
            && Directory.GetFiles(Path.GetDirectoryName(installed)!, "clm.exe.old*").Length == 1,
            "a newer clm replaces a running one by renaming it");

    // git not on PATH: CMake's GIT_EXECUTABLE is used.
    var realGit = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Select(dir => Path.Combine(dir, "git.exe")).First(File.Exists);
    var savedPath = Environment.GetEnvironmentVariable("PATH");
    Environment.SetEnvironmentVariable("PATH", Environment.SystemDirectory);
    var noGit = await Git.RunAsync(proj, "--version");
    Git.Fallback = realGit;
    var viaCMake = await Git.RunAsync(proj, "--version");
    Git.Fallback = null;
    Environment.SetEnvironmentVariable("PATH", savedPath);
    Check(!noGit.Ok && noGit.Err.Contains("not found") && viaCMake.Ok, "without git on PATH, CMake's GIT_EXECUTABLE is used");

    // Issues: which repo, who may write, the user's setting, stdin for git credential fill.
    Check(GitHubRepo.Parse("https://github.com/me/OtherLib.git")?.ToString() == "me/OtherLib"
          && GitHubRepo.Parse("git@github.com:me/OtherLib.git")?.ToString() == "me/OtherLib"
          && GitHubRepo.Parse("https://github.com/other/ThirdLib/")?.ToString() == "other/ThirdLib"
          && GitHubRepo.Parse("https://gitlab.com/a/b.git") == null && GitHubRepo.Parse(@"C:\libs\Foo") == null, "GitHub repo URLs are recognised");
    var mine = new GitHubRepo("Me", "MyLib");
    Check(Issues.MayWrite(new("me", "OtherLib"), mine, new()) && !Issues.MayWrite(new("other", "ThirdLib"), mine, new())
          && Issues.MayWrite(new("other", "ThirdLib"), mine, new() { AllowIssuesOnOtherOwners = true })
          && !Issues.MayWrite(new("Me", "OtherLib"), null, new()), "issues only in the project owner's repos unless the setting allows others");
    Check(Issues.MayClose(new("me", "mylib"), mine) && !Issues.MayClose(new("Me", "OtherLib"), mine) && !Issues.MayClose(mine, null),
        "only the project's own issues can be closed, not a dependency's");
    var settingsFile = Path.Combine(tmp, "settings", "settings.json");
    Check(!UserSettings.Load(settingsFile).AllowIssuesOnOtherOwners, "settings default to off");
    new UserSettings { AllowIssuesOnOtherOwners = true }.Save(settingsFile);
    var loaded = UserSettings.Load(settingsFile).AllowIssuesOnOtherOwners;
    File.WriteAllText(settingsFile, "{ broken");
    Check(loaded && !UserSettings.Load(settingsFile).AllowIssuesOnOtherOwners, "settings are saved, and a broken file means off");
    var hashed = await Git.RunWithInputAsync(proj, "hello\n", "hash-object", "--stdin");
    Check(hashed.Out == "ce013625030ba8dba906f756967f9e9ca394464a", "git gets stdin input");
    Check(await ThrowsAsync(() => Issues.OpenAsync(project, "")) && await ThrowsAsync(() => Issues.OpenAsync(project, "Foo"))
          && await ThrowsAsync(() => Issues.OpenAsync(project, "Nope")), "no issues without a GitHub repo (no origin, local Foo, unknown name)");

    // MCP server started the way Claude Code does it: `clm mcp` in (a sub folder of) the project.
    var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;   // Debug / Release
    var clm = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "clm", "bin", config, "net8.0", "clm.exe"));
    await using (var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
    {
        Name = "clm", Command = clm, Arguments = ["mcp"], WorkingDirectory = Path.Combine(proj, "dependencies"),
    })))
    {
        Check(client.ServerInfo?.Name == "clm-App", "MCP server is named after its project");
        var tools = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet();
        Check(tools.SetEquals(["project_info", "list_dependencies", "dependency_changes", "update_dependency", "revert_dependency",
            "list_settings", "set_setting", "list_catalog", "add_dependency", "remove_dependency",
            "list_consumers", "freeze_dependencies", "unfreeze_dependencies", "set_version", "publish_release", "open_in_vs", "build_in_vs",
            "deploy_qt", "run_unit_tests", "list_project_settings", "set_project_setting", "list_issues", "get_issue", "create_issue", "close_issue", "release_cycle"]), "MCP lists the tools");
        var prompt = await client.GetPromptAsync("release_cycle", new Dictionary<string, object?> { ["version"] = "v2.1.0", ["issues"] = "3,7" });
        var promptText = string.Concat(prompt.Messages.Select(m => (m.Content as TextContentBlock)?.Text));
        Check(promptText.Contains("App") && promptText.Contains("version 2.1.0") && promptText.Contains("issues 3,7") && promptText.Contains("STOP"),
            "MCP prompt release_cycle names project, version and issues");
        var testCall = await client.CallToolAsync("run_unit_tests", new Dictionary<string, object?>());
        Check(testCall.IsError == true && string.Concat(testCall.Content.OfType<TextContentBlock>().Select(b => b.Text)).Contains("no Ninja build"), "MCP run_unit_tests explains why it can't");
        var issueCall = await client.CallToolAsync("create_issue", new Dictionary<string, object?> { ["title"] = "t", ["body"] = "b", ["kind"] = "bug", ["dependency"] = "Foo" });
        Check(issueCall.IsError == true && string.Concat(issueCall.Content.OfType<TextContentBlock>().Select(b => b.Text)).Contains("not on GitHub"), "MCP create_issue explains why it can't");
        var closeTool = (await client.ListToolsAsync()).First(t => t.Name == "close_issue");
        Check(!closeTool.JsonSchema.GetProperty("properties").TryGetProperty("dependency", out _), "MCP close_issue can't be pointed at a dependency");

        var call = await client.CallToolAsync("list_dependencies", new Dictionary<string, object?> { ["fetch"] = false });
        var text = string.Concat(call.Content.OfType<TextContentBlock>().Select(b => b.Text));
        Check(call.IsError != true && text.Contains("\"App\"") && text.Contains("\"Foo\"") && text.Contains("Pinned"), "MCP list_dependencies names project and Foo");

        call = await client.CallToolAsync("update_dependency", new Dictionary<string, object?> { ["name"] = "Nope" });
        text = string.Concat(call.Content.OfType<TextContentBlock>().Select(b => b.Text));
        Check(call.IsError == true && text.Contains("Known: Foo"), "MCP: unknown dependency is an error that lists the known ones");
    }

    // MCP after an update: the relay swaps in the replaced clm.exe without dropping the connection (a copy, touched here).
    var clmCopy = Path.Combine(tmp, "clm-bin");
    foreach (var f in Directory.GetFiles(Path.GetDirectoryName(clm)!)) { Directory.CreateDirectory(clmCopy); File.Copy(f, Path.Combine(clmCopy, Path.GetFileName(f))); }
    await using (var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
    {
        Name = "clm", Command = Path.Combine(clmCopy, "clm.exe"), Arguments = ["mcp"], WorkingDirectory = proj
    })))
    {
        var changed = new TaskCompletionSource();
        await using var _ = client.RegisterNotificationHandler("notifications/tools/list_changed", (_, _) => { changed.TrySetResult(); return ValueTask.CompletedTask; });
        await client.CallToolAsync("project_info", new Dictionary<string, object?>());
        File.SetLastWriteTimeUtc(Path.Combine(clmCopy, "clm.exe"), DateTime.UtcNow.AddMinutes(1));
        var swapped = await Task.WhenAny(changed.Task, Task.Delay(30000)) == changed.Task;
        var after = await client.CallToolAsync("project_info", new Dictionary<string, object?>());
        Check(swapped && after.IsError != true && string.Concat(after.Content.OfType<TextContentBlock>().Select(b => b.Text)).Contains("App"),
            "MCP relay restarts the server when clm.exe is replaced and keeps the connection");
    }

    // The same with an MCP 2026-07-28 client, as Claude Code is now: stateless (server/discover, _meta on every request) and a
    // subscriptions/listen request that stays open all session. The relay used to wait for its answer and never swapped.
    {
        using var relay = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(clmCopy, "clm.exe"), "mcp")
            { WorkingDirectory = proj, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        const string meta = """ "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"check","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}""";
        async Task<string?> ReadUntil(string text)
        {
            using var timeout = new CancellationTokenSource(30000);
            try { while (await relay.StandardOutput.ReadLineAsync(timeout.Token) is { } line) if (line.Contains(text)) return line; }
            catch (OperationCanceledException) { }
            return null;
        }
        relay.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{""" + meta + "}}");
        relay.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":"L7","method":"subscriptions/listen","params":{"notifications":{"toolsListChanged":true},""" + meta + "}}");
        relay.StandardInput.Flush();
        var acked = await ReadUntil("subscriptions/acknowledged") != null;
        File.SetLastWriteTimeUtc(Path.Combine(clmCopy, "clm.exe"), DateTime.UtcNow.AddMinutes(2));
        var changedLine = await ReadUntil("tools/list_changed");
        relay.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{""" + meta + "}}");
        relay.StandardInput.Flush();
        var listed = await ReadUntil("\"publish_release\"");
        relay.StandardInput.Close();
        if (!relay.WaitForExit(10000)) relay.Kill(true);
        Check(acked && changedLine != null && changedLine.Contains("\"io.modelcontextprotocol/subscriptionId\":\"L7\"") && listed != null,
            "MCP relay swaps with a 2026-07-28 client too: subscriptions/listen doesn't block it, list_changed goes to the subscription");
    }

    var latestRelease = """{ "tag_name": "v0.9.0", "html_url": "https://x/r", "assets": [ { "name": "clm.exe", "browser_download_url": "https://x/clm.exe" }, { "name": "CmakeLibManager.VS.vsix", "browser_download_url": "https://x/a.vsix" } ] }""";
    Check(SelfUpdate.Parse(latestRelease, new Version(0, 8, 0, 0))?.VsixUrl == "https://x/a.vsix" && SelfUpdate.Parse(latestRelease, new Version(0, 9, 0, 0)) == null
        && SelfUpdate.Parse(latestRelease.Replace(".vsix", ".zip"), new Version(0, 8, 0)) == null, "self-update: a newer release with a VSIX, not the same version");
    Check(SelfUpdate.InstallWhenClosedCommand(@"C:\VS\Common7\IDE", @"C:\u\a.vsix", new Version(0, 9, 1))
            .Contains("""'modify --installPath "C:\VS" --vsix "C:\u\a.vsix" --passive --norestart --allowUnsignedExtensions' -Verb RunAs"""),
        "self-update: the VS Installer installs the VSIX into this VS, elevated (VSIXInstaller only hands over to it)");

    // Release: freeze, commit, tag, unfreeze, push to the upstream (a bare repo here, so no GitHub release).
    WriteFooDeclaration("main");
    await Must(clone, "checkout", "-q", "main");
    var origin = Path.Combine(tmp, "origin.git");
    await Must(tmp, "init", "-q", "--bare", "-b", "main", origin);
    File.WriteAllText(Path.Combine(proj, ".gitignore"), "build/\n");
    await Must(proj, "init", "-q", "-b", "main");
    await Must(proj, "config", "user.name", "check");
    await Must(proj, "config", "user.email", "check@example.invalid");
    await Must(proj, "add", "-A");
    await Must(proj, "commit", "-q", "-m", "initial");
    await Must(proj, "remote", "add", "origin", origin);
    await Must(proj, "push", "-q", "-u", "origin", "main");
    Release.SetVersion(TemplateProject.Find(proj)!, "3.0.0");
    var stray = Path.Combine(proj, "dependencies", "New.cmake");
    File.WriteAllText(stray, "## not committed");
    var (okStray, strayLines) = await Release.PublishAsync(TemplateProject.Find(proj)!, null, dryRun: true);
    File.Delete(stray);
    var (okPlan, plan) = await Release.PublishAsync(TemplateProject.Find(proj)!, "Big release.", dryRun: true, freeze: true);
    Check(!okStray && strayLines[^1].Contains("dependencies/New.cmake") && okPlan && string.Join("\n", plan).Contains("freeze Foo -> ")
        && string.Join("\n", plan).Contains("not on GitHub") && (await Git.RunAsync(proj, "tag")).Out == "" && File.ReadAllText(fooFile).Contains("set(GIT_TAG main)"),
        "release dry run: refuses an uncommitted dependency file, plans the steps, changes nothing");
    var (okRelease, _) = await Release.PublishAsync(TemplateProject.Find(proj)!, "Big release.", dryRun: false, freeze: true);
    Check(okRelease && (await Git.RunAsync(proj, "log", "--format=%s")).Out == "Unfreeze dependencies after v3.0.0\nRelease v3.0.0\ninitial"
        && (await Git.RunAsync(proj, "show", "v3.0.0:dependencies/Foo.cmake")).Out.Contains("# clm-frozen: main")
        && (await Git.RunAsync(proj, "show", "v3.0.0:CMakeLists.txt")).Out.Contains("set(LIBRARY_VERSION \"3.0.0\")")
        && File.ReadAllText(fooFile).Contains("set(GIT_TAG main)") && (await Git.RunAsync(proj, "status", "--porcelain")).Out == ""
        && (await Git.RunAsync(origin, "ls-remote", "--tags", origin)).Out.Contains("refs/tags/v3.0.0")
        && (await Git.RunAsync(origin, "rev-parse", "main")).Out == (await Git.RunAsync(proj, "rev-parse", "HEAD")).Out,
        "release: frozen and versioned at the tag, unfrozen after it, branch and tag pushed");
    var (okAgain, again) = await Release.PublishAsync(TemplateProject.Find(proj)!, null, dryRun: true);
    Check(!okAgain && again[^1].Contains("already pushed"), "the same version can't be released twice");
    Release.SetVersion(TemplateProject.Find(proj)!, "3.0.1");
    var (okPlain, plainPlan) = await Release.PublishAsync(TemplateProject.Find(proj)!, null, dryRun: true);
    var (okPlainRelease, _) = await Release.PublishAsync(TemplateProject.Find(proj)!, null, dryRun: false);
    Check(okPlain && !string.Join("\n", plainPlan).Contains("freeze Foo") && okPlainRelease
        && (await Git.RunAsync(proj, "log", "-1", "--format=%s")).Out == "Release v3.0.1"
        && (await Git.RunAsync(proj, "show", "v3.0.1:dependencies/Foo.cmake")).Out.Contains("set(GIT_TAG main)")
        && (await Git.RunAsync(proj, "status", "--porcelain")).Out == "",
        "release without freeze: dependencies stay on their branch in the tag, no unfreeze commit");

    Console.WriteLine("\nall checks passed");
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    Environment.ExitCode = 1;
}
finally
{
    // git marks object files read-only; clear that so the temp folder can be deleted.
    foreach (var f in Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
    Directory.Delete(tmp, recursive: true);
}

void WriteFooDeclaration(string tag) =>
    File.WriteAllText(Path.Combine(tmp, "proj", "dependencies", "Foo.cmake"), $$"""
        ## description: test dependency
        option(FOO_FEATURE "Foo's feature" ON)
        set(FOO_DIR "" CACHE PATH "Where Foo lives")
        set(FOO_WHERE ${CMAKE_SOURCE_DIR} CACHE PATH "computed")
        function(dep LIBRARY_MACRO_NAME SHARED_LIB STATIC_LIB STATIC_PROFILE_LIB INCLUDE_PATHS)
            set(LIB_NAME Foo)
            set(GIT_REPO {{Path.Combine(tmp, "remote").Replace('\\', '/')}})
            set(GIT_TAG {{tag}})   # comment
            set(NO_EXAMPLES True)
            # set(FOO_COMMENTED ON)
            set(FOO_FORCED ON CACHE BOOL "forced" FORCE)
            if(X)
                set(FOO_TWICE ON)
            else()
                set(FOO_TWICE OFF)
            endif()
            downloadStandardLibrary()
        endfunction()
        """);

static async Task Commit(string repo, string file, string content, string message)
{
    File.WriteAllText(Path.Combine(repo, file), content);
    await Must(repo, "add", "-A");
    await Must(repo, "-c", "user.name=check", "-c", "user.email=check@example.invalid", "commit", "-q", "-m", message);
}

static async Task Must(string repo, params string[] args)
{
    var r = await Git.RunAsync(repo, args);
    if (!r.Ok) throw new Exception($"git {string.Join(' ', args)} failed: {r.Err}");
}

static string Esc(string path) => path.Replace("$", "$$").Replace(":", "$:").Replace(" ", "$ ");

static bool Throws(Action action)
{
    try { action(); return false; }
    catch (InvalidOperationException) { return true; }
}

static bool ArgThrows(Action action)
{
    try { action(); return false; }
    catch (ArgumentException) { return true; }
}

static async Task<bool> ThrowsAsync(Func<Task> action)
{
    try { await action(); return false; }
    catch (InvalidOperationException) { return true; }
}

static void Check(bool condition, string what)
{
    if (!condition) throw new Exception("FAILED: " + what);
    Console.WriteLine("ok  " + what);
}
