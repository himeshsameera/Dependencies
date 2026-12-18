Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$buildFolder = Resolve-Path "$PSScriptRoot/../../../build"
$iconsFolder = Resolve-Path "$PSScriptRoot"

$imageMagickFolder = "$buildFolder/ImageMagick"
$magickExe = "$imageMagickFolder/magick.exe"

if (!(Test-Path -LiteralPath $magickExe -PathType Leaf)) {
  $archivePath = "$imageMagickFolder.7z"
  New-Item -ItemType Directory -Path $imageMagickFolder -Force > $null
  Write-Host "Downloading ImageMagick"
  Invoke-WebRequest -UseBasicParsing `
                    -Uri "https://github.com/ImageMagick/ImageMagick/releases/download/7.1.2-35/ImageMagick-7.1.2-35-portable-Q16-HDRI-x64.7z" `
                    -OutFile $archivePath
  tar -xf $archivePath -C $imageMagickFolder
}

$iconResolutions = 16,20,24,32,40,48,64,256

Write-Host "Generating Dependencies.ico"
& $magickExe -background none `
       -size 256x256 "$iconsFolder/ApplicationConnectionDiagram.svg" `
       -depth 8 `
       -define "icon:auto-resize=$($iconResolutions -join ',')" `
       $iconsFolder/Dependencies.ico
if ($LASTEXITCODE -ne 0) {
  throw "Failed to generate '$iconsFolder/Dependencies.ico' (exit code $LASTEXITCODE)."
}
