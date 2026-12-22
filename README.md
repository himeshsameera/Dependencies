# Dependencies - modern Dependency Walker
Modern rewrite of [Dependency Walker](http://www.dependencywalker.com/).<br>
Shows dependencies of executables and DLLs, together with their imports and exports.<br>
It is a great tool for finding which DLLs are needed by a specific executable.<br>
<img src="doc/GuiWindow.png" width="70%" height="70%"/>

## Features
* Requires Windows 10 or higher
* Direct, forwarded, and delayed load dependencies are supported. Dynamic loading via `LoadLibrary` is not supported.
* Support of api set schema redirection since 1.5
* Checks between Api Imports and Exports.
* Partial support for side-by-side (SxS) assembly resolution, including private and shared assemblies.
* Managed assembly and P/Invoke dependency analysis. Modern .NET shared frameworks are selected by hostfxr.

When you open a DLL directly, Dependencies uses the DLL's own runtime configuration or the default for its SDK or shared framework.
It doesn't scan nearby applications' manifests. To see how a particular application resolves the DLL, open the application instead.

In the GUI, expand a module to discover its dependencies. Selecting a module only updates the import and export panes.
You can expand the same module independently in different branches. Circular dependencies appear as leaves.

## History of this fork
The `Dependencies` tool was originally developed by [lucasg/Dependencies](https://github.com/lucasg/Dependencies).<br>
Since development stopped, many issues and unmerged pull requests have accumulated.
This fork aims to fix bugs and keep the tool working.

## How to install
* Download and extract the binaries from the [latest release](https://github.com/himeshsameera/Dependencies/releases)
* Use`DependenciesGui.exe` to run the GUI
* Use `Dependencies.exe` to use it from a console (run `Dependencies.exe -help` to get the usage information)

### Alternative: install via winget
You can also install this program via winget
```
winget install -e --id lucasg.Dependencies
```

## How to build

### Prerequisites

- Visual Studio 2026 with .NET 11 SDK
- [Git](https://git-scm.com/) 2.49 or higher (required for `git clone --revision`)

Open `Dependencies.slnx` using Visual Studio 2026, or run `./build.ps1` in PowerShell.
