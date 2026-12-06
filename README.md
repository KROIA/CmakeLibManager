# CmakeLibManager

Project tools for CMake libraries and apps built on [QT_cmake_library_template](https://github.com/KROIA/QT_cmake_library_template),
for you in Visual Studio and for Claude Code over MCP: update one dependency at a time without "Delete Cache and Reconfigure",
change settings, publish releases, run the unit tests, build in VS and file GitHub issues between libraries.

## Related repositories

<a href="https://github.com/KROIA/QT_cmake_library_template"><img src="docs/template_banner.svg" width="400" alt="QT_cmake_library_template: the CMake template these projects are made from"></a>
<a href="https://github.com/KROIA/CmakeLibCreator"><img src="docs/creator_banner.svg" width="400" alt="CmakeLibCreator: creates new projects, upgrades existing ones"></a>

The template's `dependencies` branch is the catalog that "Add dependency" offers. CmakeLibCreator creates projects and upgrades
them to a newer template; CmakeLibManager does neither and works on the projects in between.

## What it does

- **Dependencies:** shows each dependency's state (up to date, N commits behind, pinned, local edits) and the incoming commits.
  An update moves only that dependency's clone (`build/dependencies/cache/<name>-src`) to the newest commit; the next build
  recompiles what depends on it. The CMake cache is never cleared. Revert goes back to the commit before the last update.
- **Rebuild preview:** how many files the next build recompiles for a pending update, from Ninja's records of the last build.
- **Catalog:** add dependencies from the template's catalog, remove them again. Transitive dependencies and conflicting
  `GIT_TAG`s are shown.
- **Settings:** dependency options (`option()`, `set(... CACHE ...)`) and project settings (C++ standard, Qt on/off, Qt modules,
  Qt deploy, examples, unit tests). A change goes into the `.cmake` / `CMakeLists.txt` file and into every build's
  `CMakeCache.txt`, so it takes effect at the next build.
- **Releases:** set `LIBRARY_VERSION` and publish: commit, tag `v<version>`, push, GitHub release with the commits since the
  last tag. It shows the plan first and asks before pushing. Dependencies stay on their branches (e.g. `main`); only on request
  (`--freeze`, `freeze=true`, or Freeze before / Unfreeze after in VS) the tag pins them to the commits you tested.
- **Used by:** the template projects next to this one that use it, and whether their copy is behind.
- **Unit tests:** runs the test exes of the active build and reports PASSED / FAILED / CRASHED per exe.
  The template's test exes exit with **1 when they pass** and 0 when a test fails; the report says so in plain words.
- **Visual Studio from Claude Code:** open a file at a line, Build All, and get the Error List back.
- **GitHub issues:** list, read, create and close issues of the project or of a dependency, e.g. "OtherLib needs X"
  for whoever works on that library next. By default only in repos of the project's own owner (changeable in the tool window).

## Install

Download from the [latest release](https://github.com/KROIA/CmakeLibManager/releases/latest):

- **`CmakeLibManager.VS.vsix`**: the Visual Studio extension (VS 2022 17.14 or newer). Double-click it with VS closed.
  The tool window opens next to Solution Explorer when you open a template project folder (or via View > Other Windows).
  It brings `clm.exe` along, copies it to `%LOCALAPPDATA%\CmakeLibManager\bin` and adds a `clm-<LIBRARY_NAME>` server to the
  project's `.mcp.json`, so Claude Code in that folder gets the tools after approving the server once.
- **`clm.exe`**: the same command line tool, standalone (no .NET needed). For use without Visual Studio.
- **`CmakeLibManager.<version>.nupkg`**: `clm` as a dotnet tool (needs the .NET 8 runtime), installed from the download folder:
  `dotnet tool install -g CmakeLibManager --add-source <folder>`

## Command line

Run `clm` in a project folder (or pass `--project <dir>`). `clm help` lists everything; the main commands:

```
clm status [-v]                 dependency states (-v: incoming commits, rebuild preview, settings)
clm update <name>... | --all    move dependencies to the newest commit of their branch
clm revert <name>               back to the commit before the last update
clm project / clm set <VAR> <value>
                                project settings (QT_MODULES "Core Gui", CMAKE_CXX_STANDARD 20, ...) and dependency settings
clm catalog / add <name> / remove <name>
clm consumers                   projects next to this one that use it
clm version [x.y.z|major|minor|patch]
clm freeze / unfreeze
clm release [--notes <text>] [--yes]      without --yes only the plan
clm test [<name>] [--timeout <s>]         unit tests; exit code 0 only when all passed
clm open <file> [line] / clm build        in the Visual Studio that has the project open
clm issues / issue <n> / report / close-issue
clm init-mcp                    add the clm server to .mcp.json
```

## Claude Code (MCP)

`clm mcp` serves one project over stdio; `.mcp.json` starts it (the extension or `clm init-mcp` writes the entry).
Tools: `project_info`, `list_dependencies`, `dependency_changes`, `update_dependency`, `revert_dependency`, `list_settings`,
`set_setting`, `list_project_settings`, `set_project_setting`, `list_catalog`, `add_dependency`, `remove_dependency`,
`list_consumers`, `freeze_dependencies`, `unfreeze_dependencies`, `set_version`, `publish_release`, `run_unit_tests`,
`open_in_vs`, `build_in_vs`, `list_issues`, `get_issue`, `create_issue`, `close_issue`, `release_cycle`.

Prompt `release_cycle`: in Claude Code type `/mcp__clm-<Project>__release_cycle [version] [issues]` (e.g. `1.4.0 12,15`).
The agent reads the GitHub issues, judges them, plans a milestone with tasks on the
[kanban board](https://github.com/KROIA/ClaudeKanbanBoard), waits for your OK, then implements, builds, tests, writes the
changelog and docs, releases (the board's release steps, else `set_version` + `publish_release`, again after your OK) and
closes the issues. Asking in words ("process the issues and release 1.4.0") works too: the server instructions send Claude
to the `release_cycle` tool, which returns the same steps.

`publish_release` is a dry run unless called with `dryRun=false`. The guard for issues in other owners' repos can only be
changed in the VS tool window, not by Claude.

## Build from source

Windows, .NET 8 SDK or newer, git.

```
dotnet build CmakeLibManager.sln
dotnet run --project tests/CoreCheck            # self-check on throwaway git repos: "all checks passed"
dotnet build src/CmakeLibManager.VS -c Release  # VSIX in src/CmakeLibManager.VS/bin/Release/net8.0-windows8.0/
dotnet pack src/clm -c Release                  # dotnet tool package in nupkg/
powershell -NoProfile -STA -ExecutionPolicy Bypass -File tests\XamlCheck.ps1 <out.png>
                                                # renders the tool window with sample data (needs VS installed)
```

Layout: `src/CmakeLibManager.Core` holds all logic; `src/clm` is the CLI and MCP server; `src/CmakeLibManager.VS` is the
extension (VisualStudio.Extensibility, out of process). The CLI, MCP and the tool window show the same texts from Core.

## Releasing CmakeLibManager

Raise `<Version>` in `src/CmakeLibManager.VS/CmakeLibManager.VS.csproj` (VS only upgrades to a higher version) and, if `clm`
changed, in `src/clm/clm.csproj`. Commit, then tag with the VSIX version and push the tag:

```
git tag v0.7.0
git push origin v0.7.0
```

The [Release workflow](.github/workflows/release.yml) runs the self-check, builds the VSIX, `clm.exe` and the nupkg,
and attaches them to a GitHub release for the tag, with `changelogs/<version>.md` as its text. It fails if the tag doesn't
match the VSIX version or the changelog file is missing. Write the changelog in the format of
[the template](https://github.com/KROIA/ClaudeCodeTemplate/blob/main/ChangelogTemplates/Default.md) and link it in
[CHANGELOG.md](CHANGELOG.md).
