# Builds a self-contained release and an MSI installer into .\publish
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools/publish.ps1
# To sign, set FLOE_CERT_THUMBPRINT to a code-signing certificate in your certificate store.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src\AppAudioClipper\AppAudioClipper.csproj'
$version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Select-Object -First 1
$appDir = Join-Path $root 'publish\app'
$outDir = Join-Path $root 'publish'

function Invoke-Signing($file) {
    if (-not $env:FLOE_CERT_THUMBPRINT) { return }
    $signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    if (-not $signtool) {
        $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe", "$env:USERPROFILE\.nuget\packages\microsoft.windows.sdk.buildtools\*\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Select-Object -Last 1 -ExpandProperty FullName
    }
    if (-not $signtool) { throw 'signtool.exe not found (install the Windows SDK).' }
    & $signtool sign /sha1 $env:FLOE_CERT_THUMBPRINT /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $file
    if ($LASTEXITCODE -ne 0) { throw "Signing failed: $file" }
}

if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:DebugType=none -o $appDir
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Invoke-Signing (Join-Path $appDir 'Floe.exe')
Invoke-Signing (Join-Path $appDir 'Floe.dll')

dotnet build (Join-Path $root 'installer\Floe.wixproj') -c Release -p:ProductVersion=$version -p:AppPublishDir=$appDir -o $outDir
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
$msi = Join-Path $outDir "Floe-$version-x64.msi"
Invoke-Signing $msi

Write-Host "Installer: $msi"
if (-not $env:FLOE_CERT_THUMBPRINT) { Write-Warning 'NOT SIGNED: Windows SmartScreen will warn customers.' }
if (Select-String -Path (Join-Path $root 'legal\*.txt') -Pattern '\[[A-Z]' -Quiet) { Write-Warning 'legal\ still has [PLACEHOLDERS]: do not ship this build.' }
