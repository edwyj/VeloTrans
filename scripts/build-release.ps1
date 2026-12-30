param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SkipFull,
    [switch]$SkipInstaller,
    [switch]$CreatePortableZip
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$slnPath = Join-Path $repoRoot "VeloTrans.sln"
$appProj = Join-Path $repoRoot "src\VeloTrans.App\VeloTrans.App.csproj"
$issPath = Join-Path $repoRoot "installer\VeloTrans.iss"
if (-not (Test-Path $slnPath) -or -not (Test-Path $appProj)) {
    throw "Cannot locate VeloTrans.sln or VeloTrans.App.csproj under $repoRoot"
}

[xml]$projXml = Get-Content $appProj -Raw -Encoding UTF8
$appVersion = ($projXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $appVersion) { $appVersion = "0.1.0" }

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

Write-Host "==> Publishing VeloTrans.App ($Configuration, $Runtime, self-contained, v$appVersion)..."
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

function Copy-VcRuntimeDlls {
    param([string]$Destination)
    $mandatory = @(
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "msvcp140.dll",
        "msvcp140_1.dll"
    )
    $optional = @(
        "msvcp140_2.dll",
        "msvcp140_atomic_wait.dll",
        "concrt140.dll"
    )
    $searchDirs = @()
    if ([System.Environment]::Is64BitProcess) {
        $searchDirs += (Join-Path $env:SystemRoot "System32")
    } else {
        $searchDirs += (Join-Path $env:SystemRoot "Sysnative")
    }
    $vsBase = "C:\Program Files\Microsoft Visual Studio"
    if (Test-Path $vsBase) {
        $vsRedist = Get-ChildItem -Path $vsBase -Directory -Filter "Microsoft.VC*.CRT" -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'Redist.*MSVC.*\\x64\\Microsoft\.VC.*\.CRT$' } |
            Sort-Object FullName -Descending |
            Select-Object -ExpandProperty FullName
        if ($vsRedist) {
            $searchDirs += $vsRedist
        }
    }

    foreach ($dll in ($mandatory + $optional)) {
        $found = $null
        foreach ($dir in $searchDirs) {
            $candidate = Join-Path $dir $dll
            if (Test-Path $candidate) {
                $found = $candidate
                break
            }
        }
        if ($found) {
            Copy-Item -Path $found -Destination (Join-Path $Destination $dll) -Force
            Write-Host "    Bundled $dll (from $found)"
        } elseif ($mandatory -contains $dll) {
            throw "Required x64 VC++ runtime DLL not found: $dll (searched: $($searchDirs -join ', '))"
        }
    }
}

Write-Host "==> Bundling app-local x64 VC++ runtime DLLs..."
Copy-VcRuntimeDlls -Destination $liteDir

Write-Host "==> Copying portable config template, portable.flag, and runtime fetcher into lite package..."
Copy-Item (Join-Path $repoRoot "config.example.json") (Join-Path $liteDir "config.example.json") -Force
New-Item -ItemType File -Path (Join-Path $liteDir "portable.flag") -Force | Out-Null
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

function Find-Iscc {
    $candidates = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

if (-not $SkipFull) {
    Write-Host "==> Assembling full portable package..."
    Copy-TreeClean -Source $liteDir -Destination $fullDir

    $runtimeSrc = Join-Path $repoRoot "runtime"
    $runtimeDst = Join-Path $fullDir "runtime"
    Copy-TreeClean -Source (Join-Path $runtimeSrc "llama") -Destination (Join-Path $runtimeDst "llama")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\llm") -Destination (Join-Path $runtimeDst "models\llm")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\tts\kokoro-multi-lang-v1_1") -Destination (Join-Path $runtimeDst "models\tts\kokoro-multi-lang-v1_1")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\tts\supertonic-3-tts-int8") -Destination (Join-Path $runtimeDst "models\tts\supertonic-3-tts-int8")
    Copy-TreeClean -Source (Join-Path $runtimeSrc "models\ocr") -Destination (Join-Path $runtimeDst "models\ocr")

    $required = @(
        "VeloTrans.App.exe",
        "config.example.json",
        "portable.flag",
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "runtime\llama\llama-server.exe",
        "runtime\models\llm\Hy-MT3-1.8B-Q4_K_M.gguf",
        "runtime\models\tts\kokoro-multi-lang-v1_1\model.onnx",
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

$portableZipPath = $null
if ($CreatePortableZip) {
    $portableZipPath = Join-Path $distRoot "VeloTrans-$appVersion-$Runtime-portable.zip"
    if (Test-Path $portableZipPath) { Remove-Item $portableZipPath -Force }
    Write-Host "==> Creating portable zip: $portableZipPath"
    Compress-Archive -Path (Join-Path $liteDir "*") -DestinationPath $portableZipPath -CompressionLevel Optimal
}

$installerPath = $null
if (-not $SkipInstaller) {
    $iscc = Find-Iscc
    if ($iscc -and (Test-Path $issPath)) {
        $installerName = "VeloTrans-Setup-$appVersion-x64.exe"
        $installerPath = Join-Path $distRoot $installerName
        $isccStage = Join-Path $env:TEMP ("velotrans-iscc-" + [guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Path $isccStage -Force | Out-Null
        try {
            Write-Host "==> Building Inno Setup installer via $iscc (staging in $isccStage)..."
            & $iscc "/DMyAppVersion=$appVersion" "/DPublishDir=$liteDir" "/DOutputDir=$isccStage" $issPath
            if ($LASTEXITCODE -ne 0) {
                throw "ISCC failed with exit code $LASTEXITCODE"
            }
            $stagedInstaller = Join-Path $isccStage $installerName
            if (-not (Test-Path $stagedInstaller)) {
                throw "Expected staged installer not found: $stagedInstaller"
            }
            Copy-Item -Path $stagedInstaller -Destination $installerPath -Force
        } finally {
            if (Test-Path $isccStage) {
                Remove-Item $isccStage -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } else {
        Write-Host "==> [Skip] Inno Setup (ISCC.exe) not found; skipping installer generation."
    }
}

Write-Host ""
Write-Host "=== Build Release Summary ==="
Write-Host ("Lite: {0} ({1} MB)" -f $liteDir, (Get-DirSizeMB $liteDir))
if (-not $SkipFull) {
    Write-Host ("Full: {0} ({1} MB)" -f $fullDir, (Get-DirSizeMB $fullDir))
}
if ($portableZipPath -and (Test-Path $portableZipPath)) {
    Write-Host ("Portable Zip: {0} ({1} MB)" -f $portableZipPath, [math]::Round((Get-Item $portableZipPath).Length / 1MB, 1))
}
if ($installerPath -and (Test-Path $installerPath)) {
    Write-Host ("Installer: {0} ({1} MB)" -f $installerPath, [math]::Round((Get-Item $installerPath).Length / 1MB, 1))
}
Write-Host "Done."
