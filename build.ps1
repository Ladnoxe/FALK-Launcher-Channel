# Builds dist\FalkLauncher.exe and dist\FalkLauncherSetup.exe. Needs Windows and the .NET 10 SDK. Nothing is uploaded.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot; $tmp = "$root\artifacts\build"; $dist = "$root\dist"
New-Item -ItemType Directory -Force "$tmp\pack", $dist | Out-Null
dotnet publish "$root\src\Launcher" -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o "$tmp\launcher"
if ($LASTEXITCODE) { throw 'launcher failed' }
dotnet build "$root\src\Setup" -c Release -o "$tmp\stub"
if ($LASTEXITCODE) { throw 'uninstaller failed' }
Copy-Item "$tmp\launcher\FalkLauncher.exe" "$tmp\pack" -Force
Copy-Item "$tmp\stub\FalkLauncherSetup.exe" "$tmp\pack\uninstall.exe" -Force
Compress-Archive "$tmp\pack\*" "$tmp\payload.zip" -CompressionLevel Fastest -Force
dotnet build "$root\src\Setup" -c Release --no-incremental "-p:Payload=$tmp\payload.zip" -o "$tmp\setup"
if ($LASTEXITCODE) { throw 'installer failed' }
Copy-Item "$tmp\launcher\FalkLauncher.exe", "$tmp\setup\FalkLauncherSetup.exe" $dist -Force