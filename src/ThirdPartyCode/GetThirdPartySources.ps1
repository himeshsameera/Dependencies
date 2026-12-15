param([Parameter(Mandatory = $true)][string] $Destination)

$ErrorActionPreference = 'Stop'

function Get-ThirdPartySource([string] $Name, [string] $Url, [string] $Revision, [string] $Patch) {
  $path = Join-Path $Destination $Name
  if (Test-Path -LiteralPath "$path/.git") {
    return
  }

  git clone -c advice.detachedHead=false --revision=$Revision --depth 1 --no-tags $Url $path
  if ($LASTEXITCODE -ne 0) { throw "Cloning '$Name' failed with exit code $LASTEXITCODE" }

  if ($Patch) {
    git -C $path apply --ignore-whitespace --whitespace=nowarn "$PSScriptRoot/$Patch"
    if ($LASTEXITCODE -ne 0) { throw "Applying $Patch failed with exit code $LASTEXITCODE" }
  }
}

New-Item -ItemType Directory -Path $Destination -Force | Out-Null

Get-ThirdPartySource processhacker https://github.com/winsiderss/systeminformer.git 6fa25354cf78ba4c35d8725fbe2344bb848a6fd4 ProcessHacker.patch
Get-ThirdPartySource demumble https://github.com/nico/demumble.git 9628c34f00dc25755954ee47383a5a55fed8389d
Get-ThirdPartySource llvm-demangle https://github.com/llvm-mirror/llvm.git 77c5e43bd2babdfeaf60abc7dd37b3587a147c42
Get-ThirdPartySource MobilePackageGen https://github.com/MobileTooling/MobilePackageGen.git d03c567cfe6fad1dc0314e5b03bc695b3da46e9a LibSxS.patch
