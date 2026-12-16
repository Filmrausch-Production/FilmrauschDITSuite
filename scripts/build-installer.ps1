param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    Write-Host "=== Building Filmrausch DIT Suite v$Version Installer ===" -ForegroundColor Yellow

    # 1. Verify vpk CLI is installed
    if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
        Write-Host "Installing Velopack CLI (vpk)..." -ForegroundColor Cyan
        dotnet tool install -g vpk
    }

    # 2. Run automated verification suite
    Write-Host "Running 16/16 TestRunner quality gate..." -ForegroundColor Cyan
    dotnet build FilmrauschDITSuite.TestRunner -c Release
    dotnet run --project FilmrauschDITSuite.TestRunner -c Release --no-build -- --ci

    # 3. Publish self-contained win-x64 binary (no trimming)
    $publishDir = Join-Path $repoRoot "publish\win-x64"
    $releasesDir = Join-Path $repoRoot "Releases"
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $releasesDir | Out-Null

    Write-Host "Publishing self-contained win-x64 binary..." -ForegroundColor Cyan
    dotnet publish FilmrauschDITSuite.UI/FilmrauschDITSuite.UI.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishTrimmed=false `
        -p:PublishReadyToRun=true `
        -p:Version=$Version `
        -o $publishDir

    # 4. Pack Setup.exe + delta .nupkg (use separate PackId so install dir %LOCALAPPDATA%\FilmrauschDITSuiteApp never collides with user data in %LOCALAPPDATA%\FilmrauschDITSuite!)
    Write-Host "Packing Filmrausch DIT Suite Setup.exe via Velopack..." -ForegroundColor Cyan
    vpk pack `
        -u FilmrauschDITSuiteApp `
        -v $Version `
        --runtime win-x64 `
        -p $publishDir `
        -e FilmrauschDITSuite.exe `
        -i (Join-Path $repoRoot "FilmrauschDITSuite.UI\Assets\filmrausch.ico") `
        --packTitle "Filmrausch DIT Suite" `
        --packAuthors "Filmrausch Production" `
        -o $releasesDir

    Write-Host ""
    Write-Host "SUCCESS! Installer ready in: $releasesDir" -ForegroundColor Green
    Get-ChildItem $releasesDir | Select-Object Name, Length | Format-Table -AutoSize
}
finally {
    Pop-Location
}
