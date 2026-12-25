# Build the .NET port's Windows executable (single-file, self-contained).
# Usage (from repo root):
#   powershell -ExecutionPolicy Bypass -File .\scripts\build_exe_dotnet.ps1
#
# Final artifacts:
#   dist\dotnet\fabric-tools.exe
#   dist\dotnet\fabric-tools.zip (the same exe, for release downloads)
#
# Kept apart from the Python build's dist\fabric-tools.exe until the cutover.

param(
    [switch]$SkipSmoke
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Project = Join-Path $RepoRoot "dotnet\src\FabricTools.Cli\FabricTools.Cli.csproj"
$PublishDir = Join-Path $RepoRoot "dist\dotnet"
$Exe = Join-Path $PublishDir "fabric-tools.exe"
$Zip = Join-Path $PublishDir "fabric-tools.zip"

if (Test-Path $PublishDir) {
    Remove-Item -Recurse -Force $PublishDir
}

Write-Host "Publishing $Project (win-x64, single-file)..."
& dotnet publish $Project -p:PublishProfile=win-x64
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path $Exe)) {
    throw "Expected $Exe after publish"
}

$Extra = Get-ChildItem $PublishDir | Where-Object { $_.Name -ne "fabric-tools.exe" }
if ($Extra) {
    throw "Publish output should be one file; also found: $($Extra.Name -join ', ')"
}

if (-not $SkipSmoke) {
    Write-Host "Smoke test..."
    & $Exe --version
    if ($LASTEXITCODE -ne 0) {
        throw "Smoke test failed: --version exit code $LASTEXITCODE"
    }
}

Compress-Archive -Path $Exe -DestinationPath $Zip -CompressionLevel Optimal

foreach ($File in $Exe, $Zip) {
    $SizeMb = [math]::Round((Get-Item $File).Length / 1MB, 1)
    Write-Host "Built $File ($SizeMb MB)"
}
