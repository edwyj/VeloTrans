<#
.SYNOPSIS
    下载 VeloTrans 所需的开源离线运行时与模型：
    - LLM: llama.cpp (Vulkan win-x64) + Hy-MT3-1.8B-Q4_K_M.gguf
    - TTS: speech.cpp v0.21.0 (Vulkan win-x64) + Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf (中/英/日，24 kHz 流式，9 音色)
    - OCR: PP-OCRv6 多语言
.PARAMETER Only
    all | llm | tts | tts-light | ocr（默认 all）。
.PARAMETER Mirror
    下载策略：auto（默认，主站不通自动切国内镜像）| huggingface | modelscope。
.PARAMETER Force
    已存在时强制重新下载覆盖。
#>
param(
    [ValidateSet("all", "llm", "tts", "tts-light", "ocr")]
    [string]$Only = "all",
    [ValidateSet("auto", "huggingface", "modelscope")]
    [string]$Mirror = "auto",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$RuntimeRoot = Join-Path $RepoRoot "runtime"
$LlamaDir = Join-Path $RuntimeRoot "llama"
$ModelsRoot = Join-Path $RuntimeRoot "models"
$PinnedLlamaVulkanUrl = "https://github.com/ggml-org/llama.cpp/releases/download/b13815/llama-b13815-bin-win-vulkan-x64.zip"

function Download-FileFromCandidates {
    param(
        [string[]]$Urls,
        [string]$DestPath
    )
    $dir = Split-Path -Parent $DestPath
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    if ((Test-Path $DestPath) -and -not $Force) {
        $len = (Get-Item $DestPath).Length
        if ($len -gt 0) {
            Write-Host "[Skip] $DestPath ($len bytes)"
            return
        }
    }

    $tmp = "$DestPath.part"
    $failures = @()
    for ($i = 0; $i -lt $Urls.Count; $i++) {
        $url = $Urls[$i]
        Write-Host "[Download ($($i + 1)/$($Urls.Count))] $url -> $DestPath"
        try {
            if (Get-Command curl.exe -ErrorAction SilentlyContinue) {
                $contentType = & curl.exe -fL --connect-timeout 10 --retry 2 --retry-delay 2 -C - -o $tmp -w "%{content_type}" $url
                if ($LASTEXITCODE -ne 0) { throw "curl exit code $LASTEXITCODE" }
                if ($contentType -match "text/html") {
                    Remove-Item $tmp -Force -ErrorAction SilentlyContinue
                    throw "unexpected text/html response"
                }
            } else {
                Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing -TimeoutSec 30
            }
            if (-not (Test-Path $tmp) -or (Get-Item $tmp).Length -le 0) {
                throw "downloaded file is empty"
            }
            Move-Item -Path $tmp -Destination $DestPath -Force
            return
        } catch {
            $failures += "$url => $($_.Exception.Message)"
            Write-Warning "Source failed ($($i + 1)/$($Urls.Count)): $($_.Exception.Message)"
        }
    }

    throw "All download sources failed for $DestPath`: $($failures -join '; ')"
}

function Get-GitHubAssetUrls {
    param([string]$GithubUrl)
    $proxy = "https://gh-proxy.com/$GithubUrl"
    if ($Mirror -eq "modelscope") { return @($proxy, $GithubUrl) }
    return @($GithubUrl, $proxy)
}

if ($Only -in @("all", "llm")) {
    # 1. llama-server.exe (Vulkan win-x64)
    $serverExe = Join-Path $LlamaDir "llama-server.exe"
    if (-not (Test-Path $serverExe) -or $Force) {
        $githubZipUrl = $PinnedLlamaVulkanUrl
        try {
            Write-Host "[Query] Fetching latest llama.cpp Vulkan win-x64 release..."
            $headers = @{ "User-Agent" = "VeloTrans-Fetcher" }
            $releases = Invoke-RestMethod -Uri "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10" -Headers $headers -TimeoutSec 8
            foreach ($r in $releases) {
                $asset = $r.assets | Where-Object { $_.name -like "*bin-win-vulkan-x64.zip" } | Select-Object -First 1
                if ($asset -and $asset.browser_download_url) {
                    $githubZipUrl = $asset.browser_download_url
                    Write-Host "[Resolved] $($r.tag_name) -> $($asset.name)"
                    break
                }
            }
        } catch {
            Write-Warning "GitHub API unavailable, using pinned release b13815: $($_.Exception.Message)"
        }

        $zipName = Split-Path -Leaf ([System.Uri]$githubZipUrl).LocalPath
        $zipPath = Join-Path $RuntimeRoot $zipName
        Download-FileFromCandidates -Urls (Get-GitHubAssetUrls $githubZipUrl) -DestPath $zipPath

        $tmpExtract = Join-Path $RuntimeRoot "_extract_llama_tmp"
        if (Test-Path $tmpExtract) { Remove-Item $tmpExtract -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tmpExtract | Out-Null

        Write-Host "[Extract] $zipPath"
        Expand-Archive -Path $zipPath -DestinationPath $tmpExtract -Force

        New-Item -ItemType Directory -Force -Path $LlamaDir | Out-Null
        $binDir = Get-ChildItem $tmpExtract -Recurse -Filter "llama-server.exe" | Select-Object -First 1 | ForEach-Object { $_.Directory.FullName }
        if (-not $binDir) {
            throw "llama-server.exe not found inside extracted archive $zipPath"
        }

        Copy-Item (Join-Path $binDir "llama-server.exe") -Destination $LlamaDir -Force
        Get-ChildItem $binDir -Filter "*.dll" | ForEach-Object {
            Copy-Item $_.FullName -Destination $LlamaDir -Force
        }

        Remove-Item $tmpExtract -Recurse -Force
        Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "[Skip] llama-server.exe already exists at $serverExe"
    }

    Write-Host "--- llama.cpp Runtime Files ---"
    Get-ChildItem $LlamaDir -File | Select-Object Name, Length | Format-Table -AutoSize

    # 2. Hy-MT3-1.8B-Q4_K_M.gguf (多源自动故障转移)
    $llmTarget = Join-Path $ModelsRoot "llm\Hy-MT3-1.8B-Q4_K_M.gguf"
    $hfUrl = "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf"
    $hfMirrorUrl = "https://hf-mirror.com/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf"
    $msUrl = "https://www.modelscope.cn/models/Tencent-Hunyuan/Hy-MT3-1.8B-GGUF/resolve/master/Hy-MT3-1.8B-Q4_K_M.gguf"
    $llmCandidates = if ($Mirror -eq "modelscope") {
        @($msUrl, $hfMirrorUrl, $hfUrl)
    } else {
        @($hfUrl, $msUrl, $hfMirrorUrl)
    }
    Download-FileFromCandidates -Urls $llmCandidates -DestPath $llmTarget

    Write-Host "--- LLM Model File ---"
    Get-Item $llmTarget | Select-Object Name, Length | Format-Table -AutoSize
}

if ($Only -in @("all", "tts")) {
    # 1. speech.cpp v0.21.0 (Vulkan win-x64)
    $speechDir = Join-Path $RuntimeRoot "speech"
    $speechExe = Join-Path $speechDir "speech.exe"
    $speechZipUrl = "https://github.com/nyosegawa/speech.cpp/releases/download/v0.21.0/speech-0.21.0-windows-x64-vulkan.zip"

    if (-not (Test-Path $speechExe) -or $Force) {
        $speechZipName = Split-Path -Leaf ([System.Uri]$speechZipUrl).LocalPath
        $speechZipPath = Join-Path $RuntimeRoot $speechZipName
        Download-FileFromCandidates -Urls (Get-GitHubAssetUrls $speechZipUrl) -DestPath $speechZipPath

        $tmpExtract = Join-Path $RuntimeRoot "_extract_speech_tmp"
        if (Test-Path $tmpExtract) { Remove-Item $tmpExtract -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tmpExtract | Out-Null

        Write-Host "[Extract] $speechZipPath"
        Expand-Archive -Path $speechZipPath -DestinationPath $tmpExtract -Force

        New-Item -ItemType Directory -Force -Path $speechDir | Out-Null
        $binDir = Get-ChildItem $tmpExtract -Recurse -Filter "speech.exe" | Select-Object -First 1 | ForEach-Object { $_.Directory.FullName }
        if (-not $binDir) {
            throw "speech.exe not found inside extracted archive $speechZipPath"
        }

        Copy-Item (Join-Path $binDir "speech.exe") -Destination $speechDir -Force
        Get-ChildItem $binDir -Filter "*.dll" | ForEach-Object {
            Copy-Item $_.FullName -Destination $speechDir -Force
        }

        Remove-Item $tmpExtract -Recurse -Force
        Remove-Item $speechZipPath -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "[Skip] speech.exe already exists at $speechExe"
    }

    Write-Host "--- speech.cpp Runtime Files ---"
    Get-ChildItem $speechDir -File | Select-Object Name, Length | Format-Table -AutoSize

    # 2. Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf (多源自动故障转移)
    $ttsModelPath = Join-Path $ModelsRoot "tts\qwen3-tts\Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf"
    $qwenHfUrl = "https://huggingface.co/sakasegawa/Qwen3-TTS-12Hz-0.6B-CustomVoice-GGUF/resolve/main/Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf"
    $qwenHfMirrorUrl = "https://hf-mirror.com/sakasegawa/Qwen3-TTS-12Hz-0.6B-CustomVoice-GGUF/resolve/main/Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf"
    $qwenCandidates = if ($Mirror -eq "modelscope") {
        @($qwenHfMirrorUrl, $qwenHfUrl)
    } else {
        @($qwenHfUrl, $qwenHfMirrorUrl)
    }
    Download-FileFromCandidates -Urls $qwenCandidates -DestPath $ttsModelPath

    Write-Host "--- Qwen3-TTS Model File ---"
    Get-Item $ttsModelPath | Select-Object Name, Length | Format-Table -AutoSize
}

if ($Only -eq "tts-light") {
    # 轻量纯 CPU 双模型包：Kokoro v1.1 FP32 (中/英) + Supertonic 3 int8 (日文)
    $kokoroTargetDir = Join-Path $ModelsRoot "tts\kokoro-multi-lang-v1_1"
    $kokoroArchive = Join-Path $ModelsRoot "tts\kokoro-multi-lang-v1_1.tar.bz2"
    $kokoroUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_1.tar.bz2"
    $kokoroMarker = Join-Path $kokoroTargetDir "model.onnx"

    if (-not (Test-Path $kokoroMarker) -or $Force) {
        Download-FileFromCandidates -Urls (Get-GitHubAssetUrls $kokoroUrl) -DestPath $kokoroArchive
        New-Item -ItemType Directory -Force -Path $kokoroTargetDir | Out-Null
        $tempExtract = Join-Path $ModelsRoot "tts\_extract_kokoro_tmp"
        if (Test-Path $tempExtract) { Remove-Item $tempExtract -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $tempExtract | Out-Null

        Write-Host "[Extract] $kokoroArchive"
        & tar.exe -xjf $kokoroArchive -C $tempExtract
        if ($LASTEXITCODE -ne 0) { throw "tar.exe extraction failed ($LASTEXITCODE)" }

        $inner = Get-ChildItem $tempExtract -Directory | Select-Object -First 1
        $sourceRoot = if ($inner) { $inner.FullName } else { $tempExtract }
        Get-ChildItem $sourceRoot -Force | ForEach-Object {
            Copy-Item $_.FullName -Destination $kokoroTargetDir -Recurse -Force
        }
        Remove-Item $tempExtract -Recurse -Force
        Remove-Item $kokoroArchive -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host "[Skip] Kokoro FP32 TTS already extracted at $kokoroTargetDir"
    }

    $ttsTargetDir = Join-Path $ModelsRoot "tts\supertonic-3-tts-int8"
    $ttsArchive = Join-Path $ModelsRoot "tts\sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2"
    $ttsUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2"
    $marker = Join-Path $ttsTargetDir "tts.json"

    if (-not (Test-Path $marker) -or $Force) {
        Download-FileFromCandidates -Urls (Get-GitHubAssetUrls $ttsUrl) -DestPath $ttsArchive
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
        Download-FileFromCandidates -Urls @($item.Url) -DestPath (Join-Path $ocrDir $item.Name)
    }

    Write-Host "--- OCR Files ---"
    Get-ChildItem $ocrDir -File | Select-Object Name, Length | Format-Table -AutoSize
}

Write-Host "Done."
