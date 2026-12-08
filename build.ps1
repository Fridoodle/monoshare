$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$sdk = Join-Path $env:LOCALAPPDATA 'MonoClipBuild/dotnet/dotnet.exe'
if (!(Test-Path $sdk)) { $sdk = 'dotnet' }
# NativeAOT finds the MSVC linker through vswhere, which Visual Studio does not put on PATH.
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;$env:PATH"
& $sdk run --project tests/Monoshare.Tests
if ($LASTEXITCODE) { throw 'Tests failed' }
if (Test-Path dist) { Remove-Item -Recurse -Force dist }
& $sdk publish src/Monoshare -c Release -o dist/monoshare
if ($LASTEXITCODE) { throw 'Publish failed' }
Copy-Item LICENSE dist/monoshare/LICENSE.txt
$version = ([xml](Get-Content src/Monoshare/Monoshare.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
Compress-Archive -Path dist/monoshare -DestinationPath "dist/monoshare-$version-win-x64-portable.zip"
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) { & $iscc /Q "/DVersion=$version" installer/monoshare.iss; if ($LASTEXITCODE) { throw 'Installer failed' } }
else { Write-Warning 'Inno Setup 6 not found: skipped the installer' }
Write-Host "App:      dist/monoshare/monoshare.exe ($([math]::Round((Get-Item dist/monoshare/monoshare.exe).Length / 1MB, 1)) MB)"
Write-Host "Download: dist/monoshare-$version-win-x64-portable.zip"
if ($iscc) { Write-Host "Setup:    dist/MonoShare-$version-setup.exe" }
