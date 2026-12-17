Function Info($msg) {
  Write-Host -ForegroundColor DarkGreen "`nINFO: $msg`n"
}

Function Error($msg) {
  Write-Host -ForegroundColor Red "`n`nERROR: $msg"
  exit 1
}

Function CheckReturnCodeOfPreviousCommand($msg) {
  if ($LASTEXITCODE -ne 0) {
    Error "${msg}. Error code: $LASTEXITCODE"
  }
}

Function GetVersion() {
  try { $tag = git -C $PSScriptRoot describe --exact-match --tags HEAD 2> $null } catch { $tag = $null }
  if (-not $tag) {
    Info "The commit is not tagged. Use 'v0.0-dev' as a version instead"
    $tag = "v0.0-dev"
  }

  return $tag.Substring(1)
}

Function BuildAndTest($configuration, $platform) {
  Info "Build and test $configuration $platform"

  Info "Run msbuild $configuration $platform"
  msbuild /nologo `
          /verbosity:minimal `
          /restore `
          /property:Configuration=$configuration `
          /property:Platform=$platform `
          /property:Version=$version `
          $root/Dependencies.slnx
  CheckReturnCodeOfPreviousCommand "build failed"

  if ($platform -eq 'ARM64' -and -not $isArm64Host) {
    Info "ARM64 cross-build complete. Running these tests requires an ARM64 Windows host."
    return
  }

  Info "Run 'dotnet test' $configuration $platform"
  dotnet test --nologo `
              --no-build `
              --configuration $configuration `
              /property:Platform=$platform `
              -verbosity:minimal `
              --logger:"console;verbosity=normal" `
              $root/src/Test/Test.csproj `
              -- RunConfiguration.TreatNoTestsAsError=true
  CheckReturnCodeOfPreviousCommand "tests failed"
}

Function Publish-Release($platform, $processHackerPlatform) {
  $rid = "win-$($platform.ToLowerInvariant())"
  Info "Publish self-contained release for $rid"

  # Stage only this publish, even if a previous build left files in the output tree.
  $staging = New-Item -ItemType Directory -Path "$buildDir/publish-$rid-$([guid]::NewGuid())"
  if ($staging.Parent.FullName -ne $buildDir) { throw "Unexpected staging directory: $staging" }
  $publishDir = $staging.FullName
  try {
    # The GUI references the CLI, so the SDK publishes both apphosts and their manifests.
    msbuild /nologo `
            /verbosity:minimal `
            /restore `
            /target:Publish `
            /property:Configuration=Release `
            /property:Platform=$platform `
            /property:Version=$version `
            /property:RuntimeIdentifier=$rid `
            /property:SelfContained=true `
            /property:PublishDir=$publishDir `
            $root/src/DependenciesGui/DependenciesGui.csproj
    CheckReturnCodeOfPreviousCommand "publish failed"

    # ClrPhlib links dynamically to the Visual C++ runtime.
    Copy-Item -Path "$env:VCToolsRedistDir/$platform/Microsoft.VC*.CRT/*.dll" -Destination $publishDir
    Copy-Item -LiteralPath "$processHackerDir/$processHackerPlatform/peview.exe" -Destination $publishDir
    Copy-Item -LiteralPath "$processHackerDir/$processHackerPlatform/LICENSE.txt" -Destination "$publishDir/peview.LICENSE.txt"
    Copy-Item -LiteralPath "$root/LICENSE" -Destination $publishDir

    $archiveName = Join-Path $buildDir "dependencies_v${version}_$platform.zip"
    Info "Create zip archive '$archiveName'"
    $files = Get-ChildItem -LiteralPath $publishDir | Where-Object Extension -ne '.pdb'
    Compress-Archive -LiteralPath $files.FullName -DestinationPath $archiveName -Force
  }
  finally {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
  }
}

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$root = Resolve-Path "$PSScriptRoot"
$buildDir = Join-Path $root 'build'
$version = GetVersion
$isArm64Host = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64'

Info "Version: '$version'"

Info "Open Visual Studio Developer PowerShell"

$vswhereCommand = Get-Command -Name "${Env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$installationPath = & $vswhereCommand -prerelease -latest -property installationPath
& "$installationPath\Common7\Tools\Launch-VsDevShell.ps1" -SkipAutomaticLocation

BuildAndTest Release x64
BuildAndTest Debug x64

BuildAndTest Release ARM64
BuildAndTest Debug ARM64

Info "Download Process Hacker binaries"
$processHackerDir = "$buildDir/processhacker-bin"
Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/winsiderss/systeminformer/releases/download/v4.0.26241.138/systeminformer-4.0.26241.138-bin.zip" `
                  -OutFile "$processHackerDir.zip"
Expand-Archive -LiteralPath "$processHackerDir.zip" -DestinationPath $processHackerDir -Force

Publish-Release x64 amd64
Publish-Release ARM64 arm64
