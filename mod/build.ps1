# Builds the mod into dist\DeepSpire\ :  DeepSpire.dll + DeepSpire.pck + DeepSpire.json
# That folder is the whole mod: copy it into the game's mods folder and it works.
#
#   .\build.ps1             release build
#   .\build.ps1 -Install    also copy it into the game's mods folder (the game must be closed)
#   .\build.ps1 -Dev        debug build (contains the developer screenshot tool)
#
# Needs: .NET 9 SDK, and the MegaDot editor (the STS2 build of Godot 4.5.1, from megadot.megacrit.com).
param(
    [switch]$Install,
    [switch]$Dev,
    [string]$Editor = $(if ($env:MEGADOT) { $env:MEGADOT } else { "C:\Dev\Tools\MegaDot_4.5.1-m.14\MegaDot_v4.5.1-stable_mono_win64_console.exe" }),
    [string]$GameDir = "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2"
)
$ErrorActionPreference = "Stop"

$root = $PSScriptRoot
$config = if ($Dev) { "Debug" } else { "Release" }
$out = Join-Path $root "dist\DeepSpire"
$pack = Join-Path $root "pack"
$pck = Join-Path $out "DeepSpire.pck"
New-Item -ItemType Directory -Force $out | Out-Null

# 1. code -> DeepSpire.dll
dotnet build (Join-Path $root "DeepSpire.csproj") -c $config --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
Copy-Item (Join-Path $root "bin\$config\net9.0\DeepSpire.dll") $out -Force

# 2. UI scenes, theme, icons, texts -> DeepSpire.pck
if (-not (Test-Path $Editor)) { throw "MegaDot editor not found at $Editor (pass -Editor or set the MEGADOT environment variable)" }
if (Test-Path $pck) { Remove-Item $pck -Force }
& $Editor --headless --path $pack --import | Out-Null
& $Editor --headless --path $pack --export-pack "DeepSpire" $pck | Out-Null
if (-not (Test-Path $pck)) { throw "the editor did not produce $pck" }

# 3. manifest
Copy-Item (Join-Path $root "DeepSpire.json") $out -Force

Write-Host "Built ($config):"
Get-ChildItem $out | ForEach-Object { Write-Host ("  {0,-16} {1,8} bytes" -f $_.Name, $_.Length) }

if ($Install) {
    if (Get-Process -Name "SlayTheSpire2" -ErrorAction SilentlyContinue) { throw "The game is running. Close it, then run this again." }
    $target = Join-Path $GameDir "mods\DeepSpire"
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item (Join-Path $out "*") $target -Force
    Write-Host "Installed to $target"
}
