# Developing WorldEngine

This page is for people who build or change the mod. Players need only the
[README](../README.md).

## Layout

- `src/WorldEngine.Core`: everything that runs without the game: downloading,
  planning, the Import report and the panel model (every text the panel shows
  is in `src/WorldEngine.Core/Panel/PanelTexts.cs`). It must never reference a
  CS2 or Unity assembly. Its tests are in `tests/WorldEngine.Core.Tests`.
- `src/WorldEngine.Mod`: everything that touches CS2. It fills the panel model
  and applies the plan to the map.
- `ui/WorldEngine.UI`: the panel. It only draws what the panel model says.

Terms such as Import, Layer, Detail level and Forced are defined in the
[glossary](../GLOSSARY.md). The panel shows "Generate" for an Import, "Road
Detail" for the Detail level and "rough" for Forced.

## Building

- `dotnet run --project tests/WorldEngine.Core.Tests -c Release -- panel` builds
  Core and runs one test suite (here the panel model). Without a suite name it
  runs every suite, which takes a long time.
- `npm ci` and `npm run build` in `ui/WorldEngine.UI` build the panel into its
  `dist` folder without touching the game.
- Building the Mod project, building the solution, or running
  `scripts/build.ps1` copies the mod into the installed game's Mods folder.

To check that the Mod compiles without installing it, run from the repository
root in PowerShell, with the game path of your installation:

    $env:CS2_GAME_PATH = 'C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II'
    dotnet msbuild src/WorldEngine.Mod/WorldEngine.Mod.csproj -t:Restore -nologo -v:q
    dotnet msbuild src/WorldEngine.Mod/WorldEngine.Mod.csproj -t:Compile -p:Configuration=Release -m:1 -nodeReuse:false -nologo -v:m

This proves only that the code compiles.

## Version

The version, now 0.9.0-beta.7, is written in four places, which must agree:

- `src/WorldEngine.Mod/WorldEngine.Mod.csproj` (`Version`). The SDK makes the
  assembly and file versions 0.9.0.0 from it and keeps the full text, with the
  commit after "+", in the informational version. The panel's version line and
  the problem report show that informational version.
- `ui/WorldEngine.UI/mod.json` (`version`).
- `src/WorldEngine.Mod/Properties/PublishConfiguration.xml` (`ModVersion`, and
  `GameVersion` for the game version it was tested on).
- `src/WorldEngine.Core/Providers/Networking/ClientIdentity.cs` (`Version`,
  sent in the User-Agent to the data services). The panel model tests check it.

## Repository address

The public repository's address, `Aelerity/WorldEngine`, is
`ProblemReport.Repository` in `src/WorldEngine.Core/Panel/ProblemReport.cs`;
Report a problem opens new issues there. If the address changes, change every
place that writes it, in one pass before the release:

- `src/WorldEngine.Core/Panel/ProblemReport.cs` (`Repository`).
- `tests/WorldEngine.Core.Tests/ProblemReportTests.cs` (two checks of the
  address).
- `src/WorldEngine.Mod/Properties/PublishConfiguration.xml` (the source code
  link in `LongDescription`).
- `README.md` (the issues link).
- `docs/MOD_PAGE.md` (the source code, known issues and issues links).
- `docs/adr/0001-overhaul.md` (the link to issue 32).
- This page.

## Public tree

The public repository holds only the release. `scripts/build-public-tree.ps1`
builds its tree from the committed files of this repository: it copies an
allow-list (the mod, interface and test sources, the build scripts, the
solution and build properties, the player documents, this page, the mod page,
the decision records, `.gitignore` and the issue template) unchanged, lists the
committed files it left out, and then scans every copied file. The scan fails,
naming file and line, on the owner's first name as a word, the Windows user
name, any email address other than GitHub no-reply addresses
(`...@users.noreply.github.com`) and `noreply@anthropic.com`, and any path
under a user folder (`C:\Users\<name>`, `/Users/<name>`, `/home/<name>`, also with
forward slashes, escaped or URL-encoded; the placeholders `name`, `Public` and
names starting with `exampl` are allowed). The two personal words are never
written in the repository; they are given on the command line. The copies
are the files as committed at HEAD, byte for byte; edits not yet committed are
not copied.

    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-public-tree.ps1 -OutputPath <empty folder outside the repository> -OwnerFirstName <first name>

`-WindowsUserName` defaults to the current user. `-CheckOnly` scans an
existing tree without copying. Exit code 0 means clean, 1 identifying text
found, 2 refused (no first name, or the output folder is inside the repository
or not empty). `scripts/test-public-tree.ps1` tests the script with made-up
names.

The script creates no repository, makes no commit and pushes nothing. The
owner makes the public starting commit from the tree, authored as the handle
`Aelerity` with GitHub's no-reply address (shown in GitHub's email settings,
of the form `<id>+Aelerity@users.noreply.github.com`), with a message that ends
with the co-author line, for example from inside the tree:

    git init
    git add -A
    git -c user.name=Aelerity -c user.email=<id>+Aelerity@users.noreply.github.com commit -m "WorldEngine 0.9.0-beta.1" -m "Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>"

If anything in the tree is changed by hand, run the script with `-CheckOnly`
over it again before the commit.
