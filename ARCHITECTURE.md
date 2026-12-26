# Gotta Manage Plus Architecture

## Overview

Gotta Manage Plus (GMP) is a desktop application for installing and managing mods for **Baldi's Basics Plus**. The application detects the game installation, creates and switches between profiles, saves the state of the game directory, allows for enabling/disabling mods, importing local files, and browsing the Baldi's Basics Plus mod category on GameBanana.

The application also identifies the game version by reading `globalgamemanagers`, generates manifest files for mods, applies basic content-based security, and provides profile export/import functionality.

**Confirmed tech stack:**

- .NET 10 / C# with `LangVersion=latest`
- Avalonia UI 12.0.4 (desktop); includes Fluent, Material, Svg, Inter Fonts, and TreeDataGrid
- CommunityToolkit.Mvvm for observable properties and commands
- Microsoft.Extensions.DependencyInjection and Microsoft.Extensions.Http
- HTTP via `IHttpClientFactory` for the GameBanana `apiv12` API
- Serilog with console (Debug) and file-based logging
- SharpCompress and Tomlyn for file handling and data formats
- File.TypeChecker, ByteSize, and MessageBox.Avalonia
- JSON/TOML handled via local source generators
- Distributed for Windows, macOS, and Linux; includes NSIS scripts, `build.bat`, and packaging via WSL

There is no database. State is persisted in JSON/TOML files and local directories.

## Structure and Responsibilities

| Path | Responsibility |
|---|---|
| `Program.cs`, `App.axaml.cs`, `App.Services.cs`, `App.SchemeHandle.cs`, `App.Resources.cs` | Initialization, single-instance mutex, theming, URL handlers, dependency injection (DI) registration, logging, and constants. |
| `Views/` | Avalonia screens and dialogs (`.axaml`) with minimal code-behind. |
| `ViewModels/` | UI state and MVVM command orchestration. `MainWindowViewModel` controls pages/profiles; `MyModsViewModel` manages mods; `SettingsViewModel` handles configuration. |
| `Factories/` | Page creation and `PlusEnvironment` detection/validation. |
| `Services/GameEnvironmentServices/` | Linking to the game executable, handling snapshots, performing comparisons, and reading/writing to the current directory. |
| `Services/ProfileServices/` | Profile creation, cloning, switching, exporting, importing, and persistence. |
| `Services/ModServices/` | File extraction/generation, manifest reading, security, and the installation, activation, and uninstallation of mods. |
| `Services/APIServices/GamebananaApiService.cs` | Queries, images, metadata, and downloads from GameBanana. |
| `Services/ExplorerServices/` | Selecting/opening files and directories via `TopLevel.StorageProvider` and `Launcher`. |
| `Models/` | Persisted entities and UI models: environments, profiles, manifests, results, logs, and GameBanana data. |
| `Interfaces/` | Contracts for environments and profile management. Most concrete services do not yet have an associated interface. |
| `Utils/` | JSON converters, path handling, collections, logging, GameBanana models, and source generators. |
| `Styles/` | Light/dark themes, reusable controls, and Avalonia converters. |
| `Assets/` | Icons, fonts, images, and SVG resources used by the interface. |
| `NSI_Setup/` | NSIS installer for Windows. |
| `AppSettings.json` | Local configuration copied to output/publish directory. |
| `Documentation/TestModItem.json` | Test mod loaded only in Debug builds. |
| `bin/`, `obj/` | Generated build artifacts; not a source of configuration. |

## Main Workflow

### Initialization

1. `Program.Main` creates a mutex to prevent multiple instances.
2. Avalonia launches the application via `App`.
3. `App.OnFrameworkInitializationCompleted` registers services, view models, and HTTP clients in the `ServiceCollection`.
4. `DialogService` receives `MainWindowViewModel` as a provider.
5. `MainWindow` receives the `MainWindowViewModel`.
6. `MainWindowViewModel` reads `BaldiPlusExecutablePath` from `AppSettings.json`, creates the environment via `PlusEnvironmentFactory`, and identifies the version by reading the `globalgamemanagers` binary file.
7. If the executable is not configured, the Settings page opens, prompting the user to select the game folder/executable.

### Mod Management

1. The user selects or confirms a profile in `MainWindowViewModel`.
2. `ProfileManager` uses scanning, creation, extraction, and saving services to switch the profile.
3. `MyModsViewModel` loads the `ModManifest` files for the active profile.
4. When a mod is enabled/disabled, `ModActivator` modifies the game files and updates the list state.
5. When a local file is added, `MyModsViewModel` sends the file to `ModInstaller`.
6. `ModInstaller` extracts the file using `ModArchiveExtractor`, reads `manifest.json` via `ManifestLoader`, runs `SecurityScanner`, installs resources through `ResourceInstaller`, and registers the manifest to the active profile.
7. When adding via GameBanana, `ModSelectionDialogViewModel` queries `GamebananaApiService`, constructs a `ModItem`, downloads the selected file, and invokes the same `ModInstaller`. ### Profile cycle

`GameEnvironmentController -> ProfileManager -> ProfileRepository -> snapshot/environment parsers -> game directory and profile files`.

## How to run

### Prerequisites

- .NET 10.0.100 SDK or a compatible SDK as specified in `global.json`; the current environment has been validated using SDK 10.0.402.
- Access to the *Baldi's Basics Plus* executable.
- Network access to `https://gamebanana.com/` for the catalog and downloads.
- Supported operating systems: Windows, Linux, or macOS.

### Development

```bash
dotnet restore GottaManagePlus.sln
dotnet build GottaManagePlus.sln
dotnet run --project GottaManagePlus.csproj
```

The current build from the `main` branch has been validated with zero errors and zero warnings.

### Publishing

On Windows, there is a `build.bat` file that publishes the application for Windows x64, macOS x64, and Linux x64, and attempts to generate NSIS, `.app`, `.deb`, and `.rpm` packages.

```bat
build.bat
```

These scripts have external dependencies on NSIS/makensis, WSL, and tools such as `dpkg-deb` or `rpmbuild`, where applicable.

### Configuration

There are no mandatory `.env` files or environment variables required by the code. An `AppSettings.json` file must be present in the application's output directory and should contain the following:

```json
{
"BaldiPlusExecutablePath": "",
"CurrentProfileSet": "",
"NumberOfRowsPerMod": 6
}
```

- `BaldiPlusExecutablePath`: The full path to `BALDI.exe` (Windows), `BALDI.app` (macOS), or `BALDI.x86_64` (Linux).
- `CurrentProfileSet`: The preferred profile used when switching environments.
- `NumberOfRowsPerMod`: A value constrained to the range of 4–6 by the `SettingsService`.
- `Theme` and `CancelOnSecurityIssues` are included in the model and can be saved via the UI. The repository does not use API keys, tokens, or `.env` files. The game executable is required for the core experience.

## Current Status and Branch Map

`main` and `origin/main` are synchronized at commit `69ba2a7` and represent the most up-to-date primary branch. `origin/HEAD` points to `main`. The local working tree was clean at the time of analysis.

| Branch | Observed State | Existing Work | Recommendation |
|---|---|---|---|
| `main` | Up-to-date primary branch; Debug build compiles. | Recent refactoring, download/installation pipeline, Result pattern, profiles, snapshots, patcher `.index` files, and core integration with GameBanana. | Use as a base for resuming work and stabilization. |
| `origin/gmp-validation-filter-ba3e2` | Unmerged; latest commit `aa68282`. | Adds `HideNonGMPValidatedMods` to settings and a corresponding checkbox on the Settings page. No implementation found for using this flag to query or filter mods. | Review and complete before merging: connect the filter to the catalog/list, or remove the incomplete work. |
| `access-hidden-game-logs-e008f` / `origin/access-hidden-game-logs-e008f` | Unmerged; latest commit `9c75dcd`. | Adds path constants and buttons to open GMP and Unity logs on Windows, macOS, and Linux. | Merge after testing on all three platforms—specifically Unity detection on Linux—and review the handling of existing directories. |

There are no additional local branches beyond `main` and `access-hidden-game-logs-e008f`; the filter branch exists only on the remote.