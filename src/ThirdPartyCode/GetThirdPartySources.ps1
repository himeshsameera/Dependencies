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
Get-ThirdPartySource MobilePackageGen https://github.com/MobileTooling/MobilePackageGen.git d03c567cfe6fad1dc0314e5b03bc695b3da46e9a LibSxS.patch

# LLVM 23.1.8. Fetch only the standalone Demangle component from the monorepo.
$llvm = Join-Path $Destination 'llvm-project'
if (!(Test-Path -LiteralPath "$llvm/.git")) {
  git clone -c advice.detachedHead=false --revision=8bd1f7f0e77138b8a5a310dd1d74e74510aa32a3 --depth 1 --no-tags --filter=blob:none --sparse https://github.com/llvm/llvm-project.git $llvm
  if ($LASTEXITCODE -ne 0) { throw "Cloning LLVM failed with exit code $LASTEXITCODE" }
}
if (!(Test-Path -LiteralPath "$llvm/llvm/lib/Demangle/Demangle.cpp")) {
  git -C $llvm sparse-checkout set llvm/include/llvm/Demangle llvm/lib/Demangle
  if ($LASTEXITCODE -ne 0) { throw "Checking out LLVMDemangle failed with exit code $LASTEXITCODE" }
}
