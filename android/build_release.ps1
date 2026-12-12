# Build installable SubVeil Android APK (bundles best.onnx from weights/)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $root
$assetsDir = Join-Path $root 'app\src\main\assets'
$distDir = Join-Path $root 'dist'

$modelSrc = Join-Path $repoRoot 'weights\best.onnx'
$modelDst = Join-Path $assetsDir 'best.onnx'
if (Test-Path $modelSrc) {
    New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
    Copy-Item $modelSrc $modelDst -Force
    Write-Host "Copied best.onnx to $modelDst"
} elseif (-not (Test-Path $modelDst)) {
    throw "best.onnx not found in $modelSrc or $modelDst. Place your trained model there first."
}

Push-Location $root
try {
    # Forward standard HTTP_PROXY / HTTPS_PROXY env vars to JVM/Gradle if present
    $proxyArgs = @()
    $proxyUrl = if ($env:HTTPS_PROXY) { $env:HTTPS_PROXY } elseif ($env:HTTP_PROXY) { $env:HTTP_PROXY } else { $null }
    if ($proxyUrl) {
        try {
            $uri = [System.Uri]$proxyUrl
            if ($uri.Host -and $uri.Port -gt 0) {
                $jvmProxy = "-Dhttp.proxyHost=$($uri.Host) -Dhttp.proxyPort=$($uri.Port) -Dhttps.proxyHost=$($uri.Host) -Dhttps.proxyPort=$($uri.Port)"
                $env:GRADLE_OPTS = "$($env:GRADLE_OPTS) $jvmProxy".Trim()
                $proxyArgs += @(
                    "-Dhttp.proxyHost=$($uri.Host)",
                    "-Dhttp.proxyPort=$($uri.Port)",
                    "-Dhttps.proxyHost=$($uri.Host)",
                    "-Dhttps.proxyPort=$($uri.Port)"
                )
            }
        } catch {}
    }

    Write-Host '=== Running unit tests & building Release APK ==='
    & .\gradlew.bat testDebugUnitTest assembleRelease --no-daemon @proxyArgs
    if ($LASTEXITCODE -ne 0) { throw "Gradle build failed with exit code $LASTEXITCODE" }
} finally {
    Pop-Location
}

$apkSrc = Join-Path $root 'app\build\outputs\apk\release\app-release.apk'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
$apkDst = Join-Path $distDir 'SubVeil-android-v1.0.0.apk'
Copy-Item $apkSrc $apkDst -Force

Write-Host "`n=== Android Release Artifact ($distDir) ==="
Get-ChildItem $distDir | Select-Object Name, @{N='Size (MB)';E={[math]::Round($_.Length/1MB, 2)}}
