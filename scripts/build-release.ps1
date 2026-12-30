param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SkipFull
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "VeloTrans.sln"
$appProj = Join-Path $repoRoot "src\VeloTrans.App\VeloTrans.App.csproj"
if (-not (Test-Path $slnPath) -or -not (Test-Path $appProj)) {
    throw "Cannot locate VeloTrans.sln or VeloTrans.App.csproj under $repoRoot"
}

$distRoot = Join-Path $repoRoot "dist"
$liteDir = Join-Path $distRoot "VeloTrans-$Runtime-lite"
$fullDir = Join-Path $distRoot "VeloTrans-$Runtime-full"

$liteConfigBackup = $null
$fullConfigBackup = $null
$liteExistingConfig = Join-Path $liteDir "config.json"
$fullExistingConfig = Join-Path $fullDir "config.json"
if (Test-Path $liteExistingConfig) {
    $liteConfigBackup = Get-Content -Path $liteExistingConfig -Raw -Encoding UTF8
}
if ((-not $SkipFull) -and (Test-Path $fullExistingConfig)) {
    $fullConfigBackup = Get-Content -Path $fullExistingConfig -Raw -Encoding UTF8
}

Write-Host "==> Cleaning dist output folders..."
if (Test-Path $liteDir) { Remove-Item $liteDir -Recurse -Force }
if ((-not $SkipFull) -and (Test-Path $fullDir)) { Remove-Item $fullDir -Recurse -Force }
New-Item -ItemType Directory -Path $liteDir -Force | Out-Null

Write-Host "==> Publishing VeloTrans.App ($Configuration, $Runtime, self-contained)..."
dotnet publish $appProj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -o $liteDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Remove bundled PP-OCRv5 latin models auto-copied by RapidOcrNet.targets (we use PP-OCRv6 multilingual).
$bundledV5 = Join-Path $liteDir "models\v5"
if (Test-Path $bundledV5) {
    Remove-Item $bundledV5 -Recurse -Force
    $modelsParent = Join-Path $liteDir "models"
    if ((Test-Path $modelsParent) -and -not (Get-ChildItem $modelsParent -Force)) {
        Remove-Item $modelsParent -Force
    }
}

Write-Host "==> Copying portable config template and runtime fetcher into lite package..."
Copy-Item (Join-Path $repoRoot "config.example.json") (Join-Path $liteDir "config.example.json") -Force
$liteScripts = Join-Path $liteDir "scripts"
New-Item -ItemType Directory -Path $liteScripts -Force | Out-Null
Copy-Item (Join-Path $repoRoot "scripts\fetch-runtime.ps1") (Join-Path $liteScripts "fetch-runtime.ps1") -Force

function Copy-TreeClean {
    param([string]$Source, [string]$Destination)
    if (-not (Test-Path $Source)) {
        throw "Required runtime directory missing: $Source"
    }
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -Path $Source -Recurse -File | Where-Object { $_.Name -ne ".gitkeep" } | ForEach-Object {
        $rel = $_.FullName.Substring($Source.Length).TrimStart('\', '/')
        $target = Join-Path $Destination $rel
        $targetParent = Split-Path -Parent $target
        if (-not (Test-Path $targetParent)) {
            New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
        }
        Copy-Item $_.FullName $target -Force
    }
}

function Get-DirSizeMB {
    param([string]$Path)
    $bytes = (Get-ChildItem $Path -Recurse -File -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
    if (-not $bytes) { return 0 }
    return [math]::Round($bytes / 1MB, 1)
}

if (-not $SkipFull) {
    Write-Host "==> Assembling full portable package..."
    Copy-TreeClean -Source $liteDir -Destination $fullDir

    $runtimeSrc = Join-Path $repoRoot "runtime"
    $runtimeDst = Join-Path $fullDir "runtime"
    Copy-TreeClean -Source (Join-Path $runtimeSrc "llama") -Destination (Join-Path $runtimeDst "llama")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\llm") -Destination (Join-Path $runtimeDst "models\llm")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\tts\matcha-icefall-zh-en") -Destination (Join-Path $runtimeDst "models\tts\matcha-icefall-zh-en")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\tts\supertonic-3-tts-int8") -Destination (Join-Path $runtimeDst "models\tts\supertonic-3-tts-int8")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\ocr") -Destination (Join-Path $runtimeDst "models\ocr")

    $required = @(
        "VeloTrans.App.exe",
        "config.example.json",
        "runtime\llama\llama-server.exe",
        "runtime\models\llm\Hy-MT3-1.8B-Q4_K_M.gguf",
        "runtime\models\tts\matcha-icefall-zh-en\model-steps-3.onnx",
        "runtime\models\tts\matcha-icefall-zh-en\vocos-16khz-univ.onnx",
        "runtime\models\tts\matcha-icefall-zh-en\lexicon-us-en.txt",
        "runtime\models\tts\supertonic-3-tts-int8\tts.json",
        "runtime\models\ocr\PP-OCRv6_rec_small.onnx"
    )
    foreach ($rel in $required) {
        $fullPath = Join-Path $fullDir $rel
        if (-not (Test-Path $fullPath)) {
            throw "Missing required file in full package: $fullPath"
        }
    }
}

if ($null -ne $liteConfigBackup) {
    Set-Content -Path $liteExistingConfig -Value $liteConfigBackup -Encoding UTF8 -NoNewline
    Write-Host "==> Preserved existing config.json in lite package."
}
if ((-not $SkipFull) -and ($null -ne $fullConfigBackup)) {
    Set-Content -Path $fullExistingConfig -Value $fullConfigBackup -Encoding UTF8 -NoNewline
    Write-Host "==> Preserved existing config.json in full package."
}

Write-Host ""
Write-Host "=== Build Release Summary ==="
Write-Host ("Lite: {0} ({1} MB)" -f $liteDir, (Get-DirSizeMB $liteDir))
if (-not $SkipFull) {
    Write-Host ("Full: {0} ({1} MB)" -f $fullDir, (Get-DirSizeMB $fullDir))
}
Write-Host "Done."
