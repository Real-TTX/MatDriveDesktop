# Builds MatDriveShell.dll (MSVC, the static CRT: nothing to install next to it) and the sparse package MatDriveShell.msix (makeappx of the Windows SDK).
# Needs Visual Studio's C++ tools and the Windows SDK: the GitHub runner windows-latest has both (desktop.yml); this PC has neither.
#   pwsh src/MatDriveShell/build.ps1 -Version 0.1.42.0 -Out artifacts/shell
param(
    [string] $Version = '0.1.0.0',
    # The package's publisher: the subject of the certificate it is signed with (docs/DESIGN.md "Windows 11's context menu").
    [string] $Publisher = 'CN=Matthias Schmoldt',
    [string] $Out = 'artifacts/shell'
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = (Resolve-Path (Join-Path $here '../..')).Path
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path

# --- the DLL ---------------------------------------------------------------------------------------------------------------------------------------
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio with the C++ tools was not found' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
$obj = Join-Path $Out 'obj'
New-Item -ItemType Directory -Force $obj | Out-Null

$compile = "cl /nologo /utf-8 /std:c++17 /O2 /W4 /WX /EHsc /MT /DUNICODE /D_UNICODE /LD `"$here\MatDriveShell.cpp`" /Fo`"$obj\\`" /Fe`"$Out\MatDriveShell.dll`" /link /NOLOGO /DEF:`"$here\MatDriveShell.def`""
cmd /c "`"$vcvars`" >nul && $compile"
if ($LASTEXITCODE -ne 0) { throw "cl failed ($LASTEXITCODE)" }

# --- the sparse package ----------------------------------------------------------------------------------------------------------------------------
$package = Join-Path $Out 'package'
Remove-Item -Recurse -Force $package -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force (Join-Path $package 'Assets') | Out-Null
Copy-Item (Join-Path $repo 'branding/png/matdrive-48.png') (Join-Path $package 'Assets/Square44x44Logo.png')
Copy-Item (Join-Path $repo 'branding/png/matdrive-256.png') (Join-Path $package 'Assets/Square150x150Logo.png')
Copy-Item (Join-Path $repo 'branding/png/matdrive-64.png') (Join-Path $package 'Assets/StoreLogo.png')
$manifest = (Get-Content -Raw -Encoding utf8 (Join-Path $here 'package/AppxManifest.xml')).Replace('{VERSION}', $Version).Replace('{PUBLISHER}', [Security.SecurityElement]::Escape($Publisher))
[IO.File]::WriteAllText((Join-Path $package 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))

$kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$makeappx = Get-ChildItem $kits -Directory | Where-Object { $_.Name -match '^10\.' -and (Test-Path (Join-Path $_.FullName 'x64\makeappx.exe')) } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 | ForEach-Object { Join-Path $_.FullName 'x64\makeappx.exe' }
if (-not $makeappx) { throw 'makeappx.exe of the Windows SDK was not found' }
& $makeappx pack /d $package /p (Join-Path $Out 'MatDriveShell.msix') /nv /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)" }

Remove-Item -Recurse -Force $obj
Get-ChildItem $Out -File | ForEach-Object { '{0}  {1:N0} bytes' -f $_.Name, $_.Length }
