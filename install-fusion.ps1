# Installs the built fusion module into the fusion test build of VRCFaceTracking (never the daily or Steam build):
#   %APPDATA%\VRCFaceTracking-Fusion\CustomLibs\<ModuleId>\  (DLL + module.json)
# and moves the stock Virtual Desktop module out of CustomLibs (to ..\disabled-modules), because two modules waiting
# on the same Streamer event may take frames from each other. VRCFaceTracking must be closed.
param(
    [string]$Configuration = "Release",
    [string]$DataFolder = (Join-Path $env:APPDATA "VRCFaceTracking-Fusion")
)
$ErrorActionPreference = "Stop"

if ((Split-Path $DataFolder -Leaf) -ne "VRCFaceTracking-Fusion") {
    throw "Refusing to install into $DataFolder (only the fusion test build's folder)"
}
if (Get-Process -Name VRCFaceTracking -ErrorAction SilentlyContinue) {
    throw "Close VRCFaceTracking first"
}

$stockId = "91a90618-b020-4064-8832-809b2ca2b3bc"
$build = Join-Path $PSScriptRoot "bin\$Configuration\net7.0-windows"
$meta = Get-Content (Join-Path $PSScriptRoot "module.json") -Raw | ConvertFrom-Json
$id = ([guid]$meta.ModuleId).ToString()
$customLibs = Join-Path $DataFolder "CustomLibs"
$target = Join-Path $customLibs $id

$stock = Join-Path $customLibs $stockId
if (Test-Path $stock) {
    $disabled = Join-Path $DataFolder "disabled-modules"
    New-Item -ItemType Directory -Force $disabled | Out-Null
    $dest = Join-Path $disabled $stockId
    if (Test-Path $dest) { $dest = "$dest-$(Get-Date -Format yyyyMMdd-HHmmss)" }
    Move-Item $stock $dest
    Write-Host "Moved the stock Virtual Desktop module to $dest"
}

New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $build "VirtualDesktop.FaceTracking.dll") $target -Force
Copy-Item (Join-Path $build "VirtualDesktop.FaceTracking.pdb") $target -Force

# The metadata VRCFaceTracking keeps for an installed module (TrackingModuleMetadata), marked local so the module
# store never offers to "update" it.
$installed = [ordered]@{
    ModuleId          = $id
    LastUpdated       = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    Version           = $meta.Version
    IsLocal           = $true
    Downloads         = 0
    Ratings           = 0
    Rating            = 0
    AuthorName        = $meta.AuthorName
    ModuleName        = $meta.ModuleName
    ModuleDescription = $meta.ModuleDescription
    UsageInstructions = $meta.UsageInstructions
    DownloadUrl       = $meta.DownloadUrl
    ModulePageUrl     = $meta.ModulePageUrl
    DllFileName       = $meta.DllFileName
    FileHash          = $null
}
$installed | ConvertTo-Json | Set-Content (Join-Path $target "module.json") -Encoding utf8
Write-Host "Installed $($meta.ModuleName) $($meta.Version) to $target"
