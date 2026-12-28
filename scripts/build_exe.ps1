# Build the Windows release executable (single file, self-contained).
# Usage (from repo root):
#   powershell -ExecutionPolicy Bypass -File .\scripts\build_exe.ps1
#
# Final artifacts:
#   dist\fabric-tools.exe
#   dist\fabric-tools.zip (the same exe, for release downloads)

param(
    [switch]$SkipSmoke
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Project = Join-Path $RepoRoot "dotnet\src\FabricTools.Cli\FabricTools.Cli.csproj"
$DistDir = Join-Path $RepoRoot "dist"
$PublishDir = Join-Path $DistDir "publish"
$Exe = Join-Path $DistDir "fabric-tools.exe"
$Zip = Join-Path $DistDir "fabric-tools.zip"

if (Test-Path $PublishDir) {
    Remove-Item -Recurse -Force $PublishDir
}

Write-Host "Publishing $Project (win-x64, single-file)..."
& dotnet publish $Project -p:PublishProfile=win-x64
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$Published = Join-Path $PublishDir "fabric-tools.exe"
if (-not (Test-Path $Published)) {
    throw "Expected $Published after publish"
}

$Extra = Get-ChildItem $PublishDir | Where-Object { $_.Name -ne "fabric-tools.exe" }
if ($Extra) {
    throw "Publish output should be one file; also found: $($Extra.Name -join ', ')"
}

Move-Item -Force $Published $Exe
Remove-Item $PublishDir

if (-not $SkipSmoke) {
    Write-Host "Smoke test..."
    & $Exe --version
    if ($LASTEXITCODE -ne 0) {
        throw "Smoke test failed: --version exit code $LASTEXITCODE"
    }
}

Compress-Archive -Force -Path $Exe -DestinationPath $Zip -CompressionLevel Optimal

foreach ($File in $Exe, $Zip) {
    $SizeMb = [math]::Round((Get-Item $File).Length / 1MB, 1)
    Write-Host "Built $File ($SizeMb MB)"
}
