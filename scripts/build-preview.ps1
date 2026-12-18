param(
    [switch]$SelfContained,
    [switch]$Launch
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
    $previewDir = Join-Path $repoRoot "preview"
    $exePath = Join-Path $previewDir "FilmrauschDITSuite.exe"

    # Guard against overwriting an actively running preview exe
    $runningPreview = Get-Process -Name "FilmrauschDITSuite" -ErrorAction SilentlyContinue | Where-Object {
        try { $_.MainModule.FileName -eq $exePath } catch { $false }
    }
    if ($runningPreview) {
        Write-Host "Preview app is currently running (PID $($runningPreview.Id)). Close it first, then re-run build-preview.ps1." -ForegroundColor Yellow
        exit 1
    }

    # Load optional git-ignored .env.local (for FILMRAUSCH_GDRIVE_CLIENT_ID / SECRET during local preview builds)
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

    $shortSha = (git rev-parse --short HEAD 2>$null)
    if ([string]::IsNullOrWhiteSpace($shortSha)) { $shortSha = "local" }
    $stamp = Get-Date -Format "yyyyMMdd-HHmm"
    $infoVer = "preview-$shortSha-$stamp"

    Write-Host "=== Building Filmrausch DIT Suite Preview ($infoVer) ===" -ForegroundColor Yellow

    if (-not (Test-Path $previewDir)) {
        New-Item -ItemType Directory -Force -Path $previewDir | Out-Null
    }

    $publishArgs = @(
        "publish",
        "FilmrauschDITSuite.UI/FilmrauschDITSuite.UI.csproj",
        "-c", "Release",
        "-r", "win-x64",
        "-p:PublishTrimmed=false",
        "-p:InformationalVersion=$infoVer",
        "-o", $previewDir,
        "--nologo"
    )

    if ($SelfContained) {
        $publishArgs += @("--self-contained", "true")
    } else {
        $publishArgs += @("--self-contained", "false")
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    Write-Host ""
    Write-Host "SUCCESS! Preview binary updated:" -ForegroundColor Green
    Write-Host "  $exePath" -ForegroundColor Cyan
    Write-Host "  Build: $infoVer" -ForegroundColor DarkGray
    Write-Host "  Note: Close the installed Filmrausch DIT Suite (including System Tray) before launching the preview." -ForegroundColor DarkGray

    if ($Launch) {
        Start-Process -FilePath $exePath
    }
}
finally {
    Pop-Location
}
