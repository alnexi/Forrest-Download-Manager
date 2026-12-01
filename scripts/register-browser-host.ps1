param(
    [string[]]$ChromiumExtensionId = @("ggjgjlpnjdggafbeefdjphbmnojoachi"),
    [string]$Configuration = "Release",
    [string]$Platform = "x64"
)

$ErrorActionPreference = "Stop"

$hostIdentifier = "com.alnexi.forrest_dm"
$firefoxExtensionId = "forrest-dm@alnexi.dev"

$repoRoot = Split-Path -Parent $PSScriptRoot
$nativeHostExe = Join-Path $repoRoot "src\Forrest.NativeHost\bin\$Platform\$Configuration\net10.0\Forrest.NativeHost.exe"
if (-not (Test-Path $nativeHostExe)) {
    $fallbackExe = Join-Path $repoRoot "src\Forrest.NativeHost\bin\$Configuration\net10.0\Forrest.NativeHost.exe"
    if (Test-Path $fallbackExe) {
        $nativeHostExe = $fallbackExe
    }
    else {
        throw "Forrest.NativeHost.exe not found at '$nativeHostExe'. Build first: dotnet build Forrest.sln -p:Platform=$Platform --configuration $Configuration"
    }
}

$nativeHostExe = (Resolve-Path $nativeHostExe).Path

$manifestDir = Join-Path $env:LOCALAPPDATA "ForrestDM\NativeHost"
New-Item -ItemType Directory -Path $manifestDir -Force | Out-Null

$normalizedOrigins = @()
foreach ($rawId in $ChromiumExtensionId) {
    if ([string]::IsNullOrWhiteSpace($rawId)) { continue }
    $id = $rawId.Trim()
    if ($id -match '^chrome-extension://') {
        $id = $id.Substring('chrome-extension://'.Length)
    }
    $id = $id.Trim('/')
    if (-not [string]::IsNullOrWhiteSpace($id)) {
        $origin = "chrome-extension://$id/"
        if ($normalizedOrigins -notcontains $origin) {
            $normalizedOrigins += $origin
        }
    }
}

$chromiumManifestPath = Join-Path $manifestDir "$hostIdentifier.chromium.json"
$firefoxManifestPath = Join-Path $manifestDir "$hostIdentifier.firefox.json"

$chromiumManifest = [ordered]@{
    name            = $hostIdentifier
    description     = "Forrest Download Manager Native Messaging Host"
    path            = $nativeHostExe
    type            = "stdio"
    allowed_origins = $normalizedOrigins
}

$firefoxManifest = [ordered]@{
    name               = $hostIdentifier
    description        = "Forrest Download Manager Native Messaging Host"
    path               = $nativeHostExe
    type               = "stdio"
    allowed_extensions = @($firefoxExtensionId)
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($chromiumManifestPath, ($chromiumManifest | ConvertTo-Json -Depth 4), $utf8NoBom)
[System.IO.File]::WriteAllText($firefoxManifestPath, ($firefoxManifest | ConvertTo-Json -Depth 4), $utf8NoBom)

$registrations = @(
    @{ Browser = "Google Chrome";   SubKey = "HKCU:\Software\Google\Chrome\NativeMessagingHosts\$hostIdentifier";                 Manifest = $chromiumManifestPath },
    @{ Browser = "Microsoft Edge";  SubKey = "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostIdentifier";                Manifest = $chromiumManifestPath },
    @{ Browser = "Brave";           SubKey = "HKCU:\Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\$hostIdentifier"; Manifest = $chromiumManifestPath },
    @{ Browser = "Mozilla Firefox"; SubKey = "HKCU:\Software\Mozilla\NativeMessagingHosts\$hostIdentifier";                       Manifest = $firefoxManifestPath }
)

foreach ($entry in $registrations) {
    if (-not (Test-Path $entry.SubKey)) {
        New-Item -Path $entry.SubKey -Force | Out-Null
    }
    Set-ItemProperty -Path $entry.SubKey -Name "(Default)" -Value $entry.Manifest
    Write-Output "Registered $($entry.Browser): $($entry.SubKey) -> $($entry.Manifest)"
}

Write-Output "Chromium manifest: $chromiumManifestPath"
Write-Output "Firefox manifest:  $firefoxManifestPath"
Write-Output "Native Host binary: $nativeHostExe"
