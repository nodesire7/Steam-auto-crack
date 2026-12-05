# Builds the SteamAutoCrack release packages.
#
#   .\build.ps1                     # framework dependent + standalone, into .\dist
#   .\build.ps1 -Mode standalone    # only the self contained build
#   .\build.ps1 -Mode framework     # only the small build (needs .NET 10 Desktop Runtime)
#
# The resulting exe is a single file. The SteamAPICheckBypass DLLs are bundled into it
# (IncludeAllContentForSelfExtract), so no extra folder is required next to the exe.

param(
    [ValidateSet('framework', 'standalone', 'both')]
    [string]$Mode = 'both',
    [string]$Output = (Join-Path $PSScriptRoot 'dist'),
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$guiProject = Join-Path $root 'SteamAutoCrack\SteamAutoCrack.csproj'
$cliProject = Join-Path $root 'SteamAutoCrack.CLI\SteamAutoCrack.CLI.csproj'

function Invoke-Publish {
    param(
        [string]$Project,
        [string]$Destination,
        [bool]$SelfContained
    )

    $arguments = @(
        'publish', $Project,
        '-c', 'Release',
        '-p:Platform=x86',
        '-r', 'win-x86',
        "-p:SelfContained=$($SelfContained.ToString().ToLower())",
        '-p:PublishSingleFile=true',
        '-p:DebugType=none',
        '-p:GenerateDocumentationFile=false',
        '-o', $Destination,
        '--nologo'
    )

    if ($SelfContained) { $arguments += '-p:EnableCompressionInSingleFile=true' }
    if ($Version) { $arguments += "-p:Version=$Version" }

    Write-Host "> dotnet $($arguments -join ' ')" -ForegroundColor DarkGray
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Project" }
}

function New-ReleaseZip {
    param(
        [string]$SourceExe,
        [string]$Name
    )

    $staging = Join-Path $Output ("stage-" + $Name)
    if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
    New-Item -ItemType Directory -Force $staging | Out-Null

    Copy-Item $SourceExe (Join-Path $staging 'SteamAutoCrack.exe') -Force

    # Optional: ship the emulator files when a local Goldberg folder exists, so a fresh
    # install works without any download.
    $goldberg = Join-Path $root 'Goldberg'
    if (Test-Path $goldberg) {
        Copy-Item $goldberg (Join-Path $staging 'Goldberg') -Recurse -Force
    }

    $zip = Join-Path $Output ($Name + '.zip')
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zip -CompressionLevel Optimal
    Remove-Item -Recurse -Force $staging

    $size = [math]::Round((Get-Item $zip).Length / 1MB, 2)
    Write-Host "  -> $zip ($size MB)" -ForegroundColor Green
}

if (-not (Test-Path $Output)) { New-Item -ItemType Directory -Force $Output | Out-Null }
$Output = (Resolve-Path $Output).Path

$targets = @()
if ($Mode -eq 'framework' -or $Mode -eq 'both') { $targets += @{ Name = 'framework'; SelfContained = $false } }
if ($Mode -eq 'standalone' -or $Mode -eq 'both') { $targets += @{ Name = 'standalone'; SelfContained = $true } }

foreach ($target in $targets) {
    $publishDir = Join-Path $Output ('publish-' + $target.Name)
    if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }

    Write-Host ("=== SteamAutoCrack ({0}) ===" -f $target.Name) -ForegroundColor Cyan
    Invoke-Publish -Project $guiProject -Destination $publishDir -SelfContained $target.SelfContained
    $exe = Join-Path $publishDir 'SteamAutoCrack.exe'
    if (-not (Test-Path $exe)) { throw "published exe not found: $exe" }

    $zipName = if ($target.SelfContained) { 'SteamAutoCrack-standalone' } else { 'SteamAutoCrack' }
    New-ReleaseZip -SourceExe $exe -Name $zipName

    # The CLI shares the core, so it is published with the same settings.
    $cliDir = Join-Path $Output ('cli-' + $target.Name)
    if (Test-Path $cliDir) { Remove-Item -Recurse -Force $cliDir }
    Invoke-Publish -Project $cliProject -Destination $cliDir -SelfContained $target.SelfContained
}

Write-Host ''
Write-Host 'Done. Output:' -ForegroundColor Cyan
Get-ChildItem $Output -Filter '*.zip' | ForEach-Object {
    Write-Host ("  {0}  {1:N2} MB" -f $_.Name, ($_.Length / 1MB))
}
