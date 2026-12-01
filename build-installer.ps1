param(
    [string]$Configuration = "Release",
    [string]$Platform = "x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = $PSScriptRoot
$stagingRoot = Join-Path $repoRoot "artifacts\installer-staging"
$payloadStaging = Join-Path $stagingRoot "payload"
$publishOutDir = Join-Path $stagingRoot "installer-publish"
$installerPayloadDir = Join-Path $repoRoot "src\Forrest.Installer\Payload"
$payloadZipPath = Join-Path $installerPayloadDir "payload.zip"
$payloadHashPath = Join-Path $installerPayloadDir "payload.sha256"

Write-Host "==> 1. Cleaning staging and temporary payload directories..."
if (Test-Path $stagingRoot) {
    Remove-Item -Path $stagingRoot -Recurse -Force
}
if (Test-Path $installerPayloadDir) {
    Remove-Item -Path $installerPayloadDir -Recurse -Force
}

New-Item -ItemType Directory -Path $payloadStaging -Force | Out-Null
New-Item -ItemType Directory -Path $publishOutDir -Force | Out-Null
New-Item -ItemType Directory -Path $installerPayloadDir -Force | Out-Null

try {
    Write-Host "==> 2. Publishing Forrest.App ($Configuration, win-x64, self-contained + WindowsAppSDK self-contained)..."
    dotnet publish (Join-Path $repoRoot "src\Forrest.App\Forrest.App.csproj") `
        -c $Configuration `
        -r win-x64 `
        --self-contained true `
        -p:WindowsAppSDKSelfContained=true `
        -p:Platform=$Platform `
        -o $payloadStaging
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for Forrest.App." }

    Write-Host "==> 3. Publishing Forrest.NativeHost ($Configuration, win-x64, single-file self-contained)..."
    dotnet publish (Join-Path $repoRoot "src\Forrest.NativeHost\Forrest.NativeHost.csproj") `
        -c $Configuration `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:Platform=$Platform `
        -o $payloadStaging
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for Forrest.NativeHost." }

    Write-Host "==> 4. Bundling MV3 Browser Extension into payload/Extension/..."
    $extSource = Join-Path $repoRoot "src\Forrest.Extension"
    $extTarget = Join-Path $payloadStaging "Extension"
    Copy-Item -Path $extSource -Destination $extTarget -Recurse -Force

    if (-not (Test-Path (Join-Path $payloadStaging "Forrest.App.exe"))) {
        throw "Missing Forrest.App.exe in payload staging."
    }
    if (-not (Test-Path (Join-Path $payloadStaging "Forrest.NativeHost.exe"))) {
        throw "Missing Forrest.NativeHost.exe in payload staging."
    }
    if (-not (Test-Path (Join-Path $extTarget "manifest.json"))) {
        throw "Missing Extension\manifest.json in payload staging."
    }

    Write-Host "==> 5. Compressing offline payload and generating SHA-256..."
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $payloadStaging,
        $payloadZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)

    $payloadSha256 = (Get-FileHash -Path $payloadZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($payloadHashPath, $payloadSha256, $utf8NoBom)
    Write-Host "    Payload ZIP: $payloadZipPath ($('{0:N2}' -f ((Get-Item $payloadZipPath).Length / 1MB)) MB)"
    Write-Host "    Payload SHA-256: $payloadSha256"

    Write-Host "==> 6. Publishing Forrest.Installer single-file offline executable..."
    dotnet publish (Join-Path $repoRoot "src\Forrest.Installer\Forrest.Installer.csproj") `
        -c $Configuration `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:Platform=$Platform `
        -o $publishOutDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for Forrest.Installer." }

    $publishedInstallerExe = Join-Path $publishOutDir "Forrest.Installer.exe"
    if (-not (Test-Path $publishedInstallerExe)) {
        throw "Expected installer executable not found at '$publishedInstallerExe'."
    }

    $stagedSetupExe = Join-Path $stagingRoot "Forrest-Setup-x64.exe"
    Copy-Item -Path $publishedInstallerExe -Destination $stagedSetupExe -Force

    $installerSha256 = (Get-FileHash -Path $stagedSetupExe -Algorithm SHA256).Hash.ToLowerInvariant()
    $stagedHashFile = Join-Path $stagingRoot "Forrest-Setup-x64.exe.sha256"
    [System.IO.File]::WriteAllText($stagedHashFile, "$installerSha256 *Forrest-Setup-x64.exe`r`n", $utf8NoBom)

    Write-Host "==> 7. Copying final offline installer to Desktop..."
    $desktopDir = [Environment]::GetFolderPath("Desktop")
    $desktopOutDir = Join-Path $desktopDir "Forrest Installer"
    New-Item -ItemType Directory -Path $desktopOutDir -Force | Out-Null

    $desktopExe = Join-Path $desktopOutDir "Forrest-Setup-x64.exe"
    $desktopHash = Join-Path $desktopOutDir "Forrest-Setup-x64.exe.sha256"
    Copy-Item -Path $stagedSetupExe -Destination $desktopExe -Force
    Copy-Item -Path $stagedHashFile -Destination $desktopHash -Force

    $finalSizeMb = [Math]::Round((Get-Item $desktopExe).Length / 1MB, 2)
    Write-Host ""
    Write-Host "SUCCESS: Standalone Offline Installer created!"
    Write-Host "  Path:    $desktopExe"
    Write-Host "  Size:    $finalSizeMb MB"
    Write-Host "  SHA-256: $installerSha256"
}
finally {
    Write-Host "==> 8. Cleaning temporary src/Forrest.Installer/Payload/ artifacts..."
    if (Test-Path $installerPayloadDir) {
        Remove-Item -Path $installerPayloadDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
