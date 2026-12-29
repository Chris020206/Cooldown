# Builds installer\output\CooldownSetup-<version>.exe. Needs the .NET 10 SDK and Inno Setup 6.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$publish = Join-Path $PSScriptRoot 'publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

# Self-contained, so users do not have to install .NET.
foreach ($app in 'Desktop', 'Service') {
    dotnet publish "$root\src\Cooldown.$app" -c Release -r win-x64 --self-contained true -p:DebugType=none -o "$publish\$($app.ToLower())"
    if ($LASTEXITCODE) { throw "Publishing Cooldown.$app failed." }
}

$version = ([xml](Get-Content "$root\Directory.Build.props")).SelectSingleNode('//Version').InnerText
$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) { throw 'Install Inno Setup 6 first: winget install JRSoftware.InnoSetup' }
& $iscc /Qp "/DAppVersion=$version" "$PSScriptRoot\cooldown.iss"
if ($LASTEXITCODE) { throw 'Building the installer failed.' }
