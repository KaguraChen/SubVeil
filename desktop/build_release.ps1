# Build compact single-file SubVeil.exe (win-x64)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$distDir = Join-Path $root 'dist'

Write-Host '=== Publishing compact single-file SubVeil.exe ==='
dotnet publish (Join-Path $root 'SubVeil.csproj') `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -o $distDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Clean stray linker .lib and .pdb files emitted by ONNX Runtime / DirectML NuGet packages
Remove-Item (Join-Path $distDir '*.lib') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $distDir '*.pdb') -Force -ErrorAction SilentlyContinue

# Copy trained best.onnx beside SubVeil.exe if present in repo weights/
$modelSrc = Join-Path (Split-Path -Parent $root) 'weights\best.onnx'
if (Test-Path $modelSrc) {
    Copy-Item $modelSrc (Join-Path $distDir 'best.onnx') -Force
    Write-Host "Copied best.onnx to $distDir"
}

Write-Host "`n=== Release Artifacts ($distDir) ==="
Get-ChildItem $distDir | Select-Object Name, @{N='Size (MB)';E={[math]::Round($_.Length/1MB, 2)}}
