<#
.SYNOPSIS
    下载 VeloTrans 所需的开源离线模型（TTS: Matcha-Icefall 中英极速 + Supertonic 3 int8 日文, OCR: PP-OCRv6 多语言）。
.PARAMETER Only
    all | tts | ocr（默认 all）。
.PARAMETER Force
    已存在时强制重新下载覆盖。
#>
param(
    [ValidateSet("all", "tts", "ocr")]
    [string]$Only = "all",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ModelsRoot = Join-Path $RepoRoot "runtime\models"

function Download-File {
    param([string]$Url, [string]$DestPath)
    $dir = Split-Path -Parent $DestPath
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    if ((Test-Path $DestPath) -and -not $Force) {
        $len = (Get-Item $DestPath).Length
        if ($len -gt 0) {
            Write-Host "[Skip] $DestPath ($len bytes)"
            return
        }
    }
    Write-Host "[Download] $Url -> $DestPath"
    $tmp = "$DestPath.part"
    if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
        & curl.exe -fL --retry 3 --retry-delay 2 -o $tmp $Url
        if ($LASTEXITCODE -ne 0) { throw "curl failed ($LASTEXITCODE) for $Url" }
    } else {
        Invoke-WebRequest -Uri $Url -OutFile $tmp -UseBasicParsing
    }
    Move-Item -Path $tmp -Destination $DestPath -Force
}

if ($Only -in @("all", "tts")) {
    # 1. Matcha-Icefall 中英双语 + Vocos 16kHz + Misaki 英文词典（RTF ≈ 0.03，零 OOV）
    $matchaTargetDir = Join-Path $ModelsRoot "tts\matcha-icefall-zh-en"
    $matchaArchive = Join-Path $ModelsRoot "tts\matcha-icefall-zh-en.tar.bz2"
    $matchaUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/matcha-icefall-zh-en.tar.bz2"
    $matchaVocoderUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/vocoder-models/vocos-16khz-univ.onnx"
    $matchaEnLexUrl = "https://huggingface.co/csukuangfj/kokoro-multi-lang-v1_1/resolve/main/lexicon-us-en.txt"
    $matchaMarker = Join-Path $matchaTargetDir "model-steps-3.onnx"

    if (-not (Test-Path $matchaMarker) -or $Force) {
        Download-File -Url $matchaUrl -DestPath $matchaArchive
        New-Item -ItemType Directory -Force -Path $matchaTargetDir | Out-Null
        $tempExtract = Join-Path $ModelsRoot "tts\_extract_matcha_tmp"
        if (Test-Path $tempExtract) { Remove-Item $tempExtract -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tempExtract | Out-Null

        Write-Host "[Extract] $matchaArchive"
        & tar.exe -xjf $matchaArchive -C $tempExtract
        if ($LASTEXITCODE -ne 0) { throw "tar.exe extraction failed ($LASTEXITCODE)" }

        $inner = Get-ChildItem $tempExtract -Directory | Select-Object -First 1
        $sourceRoot = if ($inner) { $inner.FullName } else { $tempExtract }
        Get-ChildItem $sourceRoot -Force | ForEach-Object {
            Copy-Item $_.FullName -Destination $matchaTargetDir -Recurse -Force
        }
        Remove-Item $tempExtract -Recurse -Force
        Remove-Item $matchaArchive -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "[Skip] Matcha TTS already extracted at $matchaTargetDir"
    }

    Download-File -Url $matchaVocoderUrl -DestPath (Join-Path $matchaTargetDir "vocos-16khz-univ.onnx")
    Download-File -Url $matchaEnLexUrl -DestPath (Join-Path $matchaTargetDir "lexicon-us-en.txt")

    Write-Host "--- Matcha TTS Files ---"
    Get-ChildItem $matchaTargetDir -File | Select-Object Name, Length | Format-Table -AutoSize

    # 2. Supertonic 3 int8（日文专用，因 Supertonic 3 不含中文）
    $ttsTargetDir = Join-Path $ModelsRoot "tts\supertonic-3-tts-int8"
    $ttsArchive = Join-Path $ModelsRoot "tts\sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2"
    $ttsUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2"

    $marker = Join-Path $ttsTargetDir "tts.json"
    if (-not (Test-Path $marker) -or $Force) {
        Download-File -Url $ttsUrl -DestPath $ttsArchive
        New-Item -ItemType Directory -Force -Path $ttsTargetDir | Out-Null
        $tempExtract = Join-Path $ModelsRoot "tts\_extract_tmp"
        if (Test-Path $tempExtract) { Remove-Item $tempExtract -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tempExtract | Out-Null

        Write-Host "[Extract] $ttsArchive"
        & tar.exe -xjf $ttsArchive -C $tempExtract
        if ($LASTEXITCODE -ne 0) { throw "tar.exe extraction failed ($LASTEXITCODE)" }

        $inner = Get-ChildItem $tempExtract -Directory | Select-Object -First 1
        $sourceRoot = if ($inner) { $inner.FullName } else { $tempExtract }
        Get-ChildItem $sourceRoot -Force | ForEach-Object {
            Copy-Item $_.FullName -Destination $ttsTargetDir -Recurse -Force
        }
        Remove-Item $tempExtract -Recurse -Force
        Remove-Item $ttsArchive -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "[Skip] Supertonic 3 TTS already extracted at $ttsTargetDir"
    }

    Write-Host "--- Supertonic 3 TTS Files ---"
    Get-ChildItem $ttsTargetDir -File | Select-Object Name, Length | Format-Table -AutoSize
}

if ($Only -in @("all", "ocr")) {
    $ocrDir = Join-Path $ModelsRoot "ocr"
    New-Item -ItemType Directory -Force -Path $ocrDir | Out-Null

    $ocrFiles = @(
        @{ Name = "PP-OCRv6_det_small.onnx"; Url = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx" },
        @{ Name = "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"; Url = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx" },
        @{ Name = "PP-OCRv6_rec_small.onnx"; Url = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx" },
        @{ Name = "ppocrv6_dict.txt"; Url = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt" }
    )

    foreach ($item in $ocrFiles) {
        Download-File -Url $item.Url -DestPath (Join-Path $ocrDir $item.Name)
    }

    Write-Host "--- OCR Files ---"
    Get-ChildItem $ocrDir -File | Select-Object Name, Length | Format-Table -AutoSize
}
