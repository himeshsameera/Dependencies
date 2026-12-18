param([Parameter(Mandatory = $true)][string] $Destination)

$ErrorActionPreference = 'Stop'

function Get-ThirdPartySource([string] $Name, [string] $Url, [string] $Revision, [string[]] $Folders, [string] $Patch) {
  $path = Join-Path $Destination $Name
  if (-not (Test-Path -LiteralPath "$path/.git")) {
    git clone -c advice.detachedHead=false --revision=$Revision --depth 1 --no-tags --filter=blob:none --sparse $Url $path
    if ($LASTEXITCODE -ne 0) { throw "Cloning '$Name' failed with exit code $LASTEXITCODE" }
  }

  git -C $path sparse-checkout set --cone @Folders
  if ($LASTEXITCODE -ne 0) { throw "Sparse checkout of '$Name' failed with exit code $LASTEXITCODE" }

  if ($Patch) {
    # A cached checkout may predate the current patch.
    git -C $path apply --check --reverse --quiet --ignore-whitespace "$PSScriptRoot/$Patch"
    if ($LASTEXITCODE -eq 0) { return }

    git -C $path apply --ignore-whitespace --whitespace=nowarn "$PSScriptRoot/$Patch"
    if ($LASTEXITCODE -ne 0) { throw "Applying $Patch failed with exit code $LASTEXITCODE" }
  }
}

Get-ThirdPartySource processhacker https://github.com/winsiderss/systeminformer.git 6fa25354cf78ba4c35d8725fbe2344bb848a6fd4 `
  -Folders 'phlib', 'phnt/include' -Patch ProcessHacker.patch
Get-ThirdPartySource MobilePackageGen https://github.com/MobileTooling/MobilePackageGen.git d03c567cfe6fad1dc0314e5b03bc695b3da46e9a `
  -Folders 'src/LibSxS'
Get-ThirdPartySource llvm-project https://github.com/llvm/llvm-project.git 8bd1f7f0e77138b8a5a310dd1d74e74510aa32a3 `
  -Folders 'llvm/include/llvm/Demangle', 'llvm/lib/Demangle'
