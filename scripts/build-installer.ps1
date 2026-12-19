param(
    [string]$Version = "1.1.2"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
        throw "Invalid semantic version '$Version'. Expected X.Y.Z."
    }

    Write-Host "=== Building Filmrausch DIT Suite v$Version Installer ===" -ForegroundColor Yellow

    # Load optional git-ignored .env.local so local installer builds bake in OAuth App IDs cleanly
    $envLocal = Join-Path $repoRoot ".env.local"
    if (Test-Path $envLocal) {
        foreach ($line in Get-Content $envLocal) {
            $t = $line.Trim()
            if ($t -eq "" -or $t.StartsWith("#")) { continue }
            $idx = $t.IndexOf("=")
            if ($idx -gt 0) {
                $k = $t.Substring(0, $idx).Trim()
                $v = $t.Substring($idx + 1).Trim().Trim('"').Trim("'")
                [Environment]::SetEnvironmentVariable($k, $v, "Process")
            }
        }
    }

    # 1. Verify vpk CLI is installed
    if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
        Write-Host "Installing Velopack CLI (vpk)..." -ForegroundColor Cyan
        dotnet tool install -g vpk
    }

    # 2. Run automated verification suite
    Write-Host "Running TestRunner quality gate..." -ForegroundColor Cyan
    dotnet build FilmrauschDITSuite.TestRunner -c Release
    if ($LASTEXITCODE -ne 0) { throw "TestRunner build failed ($LASTEXITCODE)" }
    dotnet run --project FilmrauschDITSuite.TestRunner -c Release --no-build -- --ci
    if ($LASTEXITCODE -ne 0) { throw "TestRunner quality gate failed ($LASTEXITCODE)" }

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
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

    # 4. Pack Setup.exe + delta .nupkg with Filmrausch dark-and-gold splash
    Write-Host "Packing Filmrausch DIT Suite Setup.exe via Velopack..." -ForegroundColor Cyan
    vpk pack `
        -u FilmrauschDITSuiteApp `
        -v $Version `
        --runtime win-x64 `
        -p $publishDir `
        -e FilmrauschDITSuite.exe `
        -i (Join-Path $repoRoot "FilmrauschDITSuite.UI\Assets\filmrausch.ico") `
        --splashImage (Join-Path $repoRoot "FilmrauschDITSuite.UI\Assets\installer-splash.png") `
        --splashProgressColor "#DFCA9B" `
        --packTitle "Filmrausch DIT Suite" `
        --packAuthors "Filmrausch Production" `
        -o $releasesDir
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed ($LASTEXITCODE)" }

    Write-Host ""
    Write-Host "SUCCESS! Installer ready in: $releasesDir" -ForegroundColor Green
    Get-ChildItem $releasesDir | Select-Object Name, Length | Format-Table -AutoSize
}
finally {
    Pop-Location
}
