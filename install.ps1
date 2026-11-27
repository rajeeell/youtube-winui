<#
  Builds FluentTube from source and installs it for the current user, with a Start menu shortcut.
  For people who cloned the repo. Everyone else: download FluentTube-win-Setup.exe from the Releases page.

  Usage (from the repo folder):   powershell -ExecutionPolicy Bypass -File .\install.ps1
  Requires the .NET 10 SDK:       winget install Microsoft.DotNet.SDK.10
#>
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$target = Join-Path $env:LOCALAPPDATA 'Programs\FluentTube'
$out = Join-Path $repo 'publish'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or -not (dotnet --list-sdks | Select-String '^10\.')) {
    throw 'The .NET 10 SDK is required. Install it with:  winget install Microsoft.DotNet.SDK.10'
}

Write-Host 'Building FluentTube (Release, x64)...'
dotnet publish (Join-Path $repo 'YouTubeApp') -c Release -p:Platform=x64 -r win-x64 --self-contained -o $out
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

Get-Process FluentTube -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$target*" } | Stop-Process -Force
Write-Host "Installing to $target..."
New-Item -ItemType Directory -Force $target | Out-Null
robocopy $out $target /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'Copy failed.' }

$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'FluentTube.lnk'))
$lnk.TargetPath = Join-Path $target 'FluentTube.exe'
$lnk.WorkingDirectory = $target
$lnk.IconLocation = (Join-Path $target 'FluentTube.exe') + ',0'
$lnk.Description = 'FluentTube'
$lnk.Save()

Write-Host 'Done. FluentTube is in your Start menu.' -ForegroundColor Green
