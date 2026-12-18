# Dependencies - modern Dependency Walker
Modern rewrite of [Dependency Walker](http://www.dependencywalker.com/).<br>
Shows dependencies of executables and DLLs, together with their imports and exports.<br>
It is a great tool for finding which DLLs are needed by a specific executable.<br>
<img src="doc/GuiWindow.png" width="70%" height="70%"/>

## Limitations
* Requires Windows 10 or higher
* Only direct, forwarded, and delayed load dependencies are supported. Dynamic loading via `LoadLibrary` is not supported.
* Support of api set schema redirection since 1.5
* Checks between Api Imports and Exports.
* Minimal support for searching Sxs private manifests only.

## History of this fork
The `Dependencies` tool was originally developed by [lucasg/Dependencies](https://github.com/lucasg/Dependencies).<br>
Since development stopped, many issues and unmerged pull requests have accumulated.
This fork aims to fix bugs and keep the tool working.

## How to install
* Download the x64 or ARM64 ZIP for your Windows PC from the [latest release](https://github.com/himeshsameera/Dependencies/releases).
* Extract the entire archive. It includes the .NET 11 Desktop Runtime and the Visual C++ runtime.
* Launch `DependenciesGui.exe` for the GUI or run `Dependencies.exe -help` in a console for CLI usage.

### Alternative: install via winget
You can also install this program via winget
```
winget install -e --id lucasg.Dependencies
```

## Analyzing files

Each GUI tab keeps parsed module information in memory and releases the files after reading them.
You can rebuild a DLL while the tab is open. Press F5 to read the updated files.
The CLI also keeps data in memory for one run and accepts the legacy `-cache` switch for compatibility.

With `-json`, the `-manifest` command returns the embedded XML as a string in `Manifest`, or an empty string if no manifest exists.
The `-apisets` and `-apisetsdll` commands return a `Schema` array. Each entry contains the contract name in `Key`
and an array of host DLL names in `Value`.

Press F10 to toggle between the original symbols and names decoded by LLVM.
Import matching always uses the original names and ordinals.

## GUI dependency tree

Opening a file loads its direct dependencies. Expand a module to load its children on demand.
To analyze a whole branch, right-click any module, including the root, and choose **Recursive analisys**.
The scan includes delay-loaded dependencies and leaves the tree's expansion state unchanged.

Under **Options > Properties**, enable **Recursive analisys by default** to run a scan when opening or refreshing a file.
Both manual and automatic scans use the same depth setting. Clear **infinite** to limit the number of levels
below the starting module. A depth of 1 loads direct dependencies, and 2 also loads their children.

## How to build

### Prerequisites

- Visual Studio 2026 with .NET desktop development, Desktop development with C++, the Windows SDK, and MSVC v145 build tools and C++/CLI support for x64 and ARM64
- .NET 11 SDK
- [Git](https://git-scm.com/) 2.49 or higher (required for `git clone --revision`)

Open `Dependencies.slnx` in Visual Studio 2026 for development. To build the releases, run `./build.ps1` in PowerShell.
The script builds Debug and Release for both architectures and runs the tests for each supported by the host.
It publishes the GUI and CLI together in two self-contained archives, `build/dependencies_v<version>_x64.zip` and `build/dependencies_v<version>_ARM64.zip`.
