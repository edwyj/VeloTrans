using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using VeloTrans.Core.Configuration;
using VeloTrans.Core.Paths;

namespace VeloTrans.App.Runtime;

public enum RuntimeComponentKind
{
    Llm,
    Tts,
    Ocr,
}

public enum DownloadMirror
{
    HuggingFace,
    ModelScope,
}

public sealed record ComponentStatus(
    RuntimeComponentKind Kind,
    string DisplayName,
    string Description,
    string EstimatedSizeText,
    bool IsReady,
    string MissingSummary);

public sealed record AssetDownloadProgress(
    RuntimeComponentKind Component,
    string CurrentFile,
    long BytesReceived,
    long? TotalBytes,
    double SpeedBytesPerSec,
    double OverallPercent,
    string StatusText);

/// <summary>
/// 离线运行时与模型资产检查、断点续传下载与解压管理器。
/// 支持从 Hugging Face / ModelScope（国内加速）图形化一键拉取 LLM、TTS 与 OCR 资产。
/// </summary>
public static class RuntimeAssetManager
{
    private const string LlamaReleaseApiUrl = "https://api.github.com/repos/ggml-org/llama.cpp/releases/latest";

    private const string HyMtHuggingFaceUrl =
        "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf";

    private const string HyMtModelScopeUrl =
        "https://www.modelscope.cn/models/Tencent-Hunyuan/Hy-MT3-1.8B-GGUF/resolve/master/Hy-MT3-1.8B-Q4_K_M.gguf";

    private const string KokoroArchiveUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_1.tar.bz2";

    private const string SupertonicArchiveUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2";

    private static readonly (string Name, string Url)[] OcrFiles =
    [
        ("PP-OCRv6_det_small.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx"),
        ("ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
        ("PP-OCRv6_rec_small.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx"),
        ("ppocrv6_dict.txt", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt"),
    ];

    private static readonly string[] KokoroRequiredFiles =
    [
        "model.onnx",
        "voices.bin",
        "tokens.txt",
        "lexicon-us-en.txt",
        "lexicon-zh.txt",
    ];

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VeloTrans/0.1.0");
        return client;
    }

    public static string BuildHyMtModelUrl(DownloadMirror mirror)
        => mirror == DownloadMirror.ModelScope ? HyMtModelScopeUrl : HyMtHuggingFaceUrl;

    /// <summary>从 GitHub Releases latest JSON 中提取 <c>bin-win-vulkan-x64.zip</c> 下载链接。</summary>
    public static string ParseLlamaVulkanAssetUrl(string releaseJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseJson);
        using JsonDocument doc = JsonDocument.Parse(releaseJson);
        if (!doc.RootElement.TryGetProperty("assets", out JsonElement assets)
            || assets.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("GitHub Releases 响应中缺少 assets 字段。");
        }

        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out JsonElement nameEl)
                || !asset.TryGetProperty("browser_download_url", out JsonElement urlEl))
            {
                continue;
            }

            string? name = nameEl.GetString();
            string? url = urlEl.GetString();
            if (!string.IsNullOrEmpty(name)
                && !string.IsNullOrEmpty(url)
                && name.EndsWith("bin-win-vulkan-x64.zip", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }
        }

        throw new InvalidOperationException("未在 llama.cpp 最新版本中找到 bin-win-vulkan-x64.zip 资产。");
    }

    /// <summary>检查 LLM / TTS / OCR 三大离线组件是否已就绪。</summary>
    public static IReadOnlyList<ComponentStatus> InspectStatus(
        AppConfig config,
        string? baseDir = null,
        string? localAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        // 1. LLM
        List<string> llmMissing = [];
        string serverPath = PathResolver.ResolvePath(config.Llm.ServerPath, baseDir, localAppDataOverride);
        string modelPath = PathResolver.ResolvePath(config.Llm.ModelPath, baseDir, localAppDataOverride);
        if (!File.Exists(serverPath))
        {
            llmMissing.Add("llama-server.exe");
        }

        if (!File.Exists(modelPath))
        {
            llmMissing.Add(Path.GetFileName(modelPath));
        }

        // 2. TTS (Kokoro FP32 中/英 + Supertonic 3 日文)
        List<string> ttsMissing = [];
        string kokoroDir = PathResolver.ResolvePath(config.Tts.ModelDir, baseDir, localAppDataOverride);
        bool kokoroOk = KokoroRequiredFiles.All(f => File.Exists(Path.Combine(kokoroDir, f)));
        if (!kokoroOk)
        {
            ttsMissing.Add("Kokoro 中/英模型");
        }

        string jaDir = PathResolver.ResolvePath(config.Tts.JapaneseModelDir, baseDir, localAppDataOverride);
        if (!File.Exists(Path.Combine(jaDir, "tts.json")))
        {
            ttsMissing.Add("Supertonic 日文模型");
        }

        // 3. OCR (PP-OCRv6)
        List<string> ocrMissing = [];
        string ocrDir = PathResolver.ResolvePath(config.Ocr.ModelDir, baseDir, localAppDataOverride);
        foreach ((string name, _) in OcrFiles)
        {
            if (!File.Exists(Path.Combine(ocrDir, name)))
            {
                ocrMissing.Add(name);
            }
        }

        return
        [
            new ComponentStatus(
                RuntimeComponentKind.Llm,
                "核心翻译引擎（LLM）",
                "llama.cpp Vulkan 后端 + 腾讯混元 Hy-MT3-1.8B-Q4_K_M",
                "约 1.18 GB",
                llmMissing.Count == 0,
                llmMissing.Count == 0 ? "已就绪" : $"缺少：{string.Join("、", llmMissing)}"),
            new ComponentStatus(
                RuntimeComponentKind.Tts,
                "离线语音朗读（TTS）",
                "Kokoro v1.1 FP32（中/英，24 kHz）+ Supertonic 3（日文）",
                "约 530 MB",
                ttsMissing.Count == 0,
                ttsMissing.Count == 0 ? "已就绪" : $"缺少：{string.Join("、", ttsMissing)}"),
            new ComponentStatus(
                RuntimeComponentKind.Ocr,
                "离线截图识别（OCR）",
                "PP-OCRv6 多语种模型（中 / 英 / 日）",
                "约 28 MB",
                ocrMissing.Count == 0,
                ocrMissing.Count == 0 ? "已就绪" : $"缺少 {ocrMissing.Count} 个文件"),
        ];
    }

    /// <summary>核心翻译引擎（LLM）是否缺失（用于决定首次启动是否自动弹出引导窗）。</summary>
    public static bool HasMissingCoreAssets(
        AppConfig config,
        string? baseDir = null,
        string? localAppDataOverride = null)
        => InspectStatus(config, baseDir, localAppDataOverride)
            .Any(c => c.Kind == RuntimeComponentKind.Llm && !c.IsReady);

    /// <summary>按顺序下载并解压指定组件到运行时根目录。</summary>
    public static async Task DownloadComponentsAsync(
        IReadOnlyList<RuntimeComponentKind> components,
        DownloadMirror mirror,
        IProgress<AssetDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (components.Count == 0)
        {
            return;
        }

        string runtimeRoot = Path.Combine(PathResolver.GetRuntimeBaseDirectory(), "runtime");
        Directory.CreateDirectory(runtimeRoot);

        int count = components.Count;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            RuntimeComponentKind kind = components[i];
            double basePct = i * 100.0 / count;
            double spanPct = 100.0 / count;

            switch (kind)
            {
                case RuntimeComponentKind.Llm:
                    await DownloadLlmAsync(runtimeRoot, mirror, progress, basePct, spanPct, ct).ConfigureAwait(false);
                    break;
                case RuntimeComponentKind.Tts:
                    await DownloadTtsAsync(runtimeRoot, progress, basePct, spanPct, ct).ConfigureAwait(false);
                    break;
                case RuntimeComponentKind.Ocr:
                    await DownloadOcrAsync(runtimeRoot, progress, basePct, spanPct, ct).ConfigureAwait(false);
                    break;
            }
        }

        progress?.Report(new AssetDownloadProgress(
            components[^1],
            string.Empty,
            0,
            null,
            0,
            100,
            "全部选定组件已准备就绪。"));
    }

    private static async Task DownloadLlmAsync(
        string runtimeRoot,
        DownloadMirror mirror,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct)
    {
        string llamaDir = Path.Combine(runtimeRoot, "llama");
        string llmModelPath = Path.Combine(runtimeRoot, "models", "llm", "Hy-MT3-1.8B-Q4_K_M.gguf");

        // 1. llama.cpp Vulkan x64
        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.Llm, "llama.cpp", 0, null, 0, basePct, "正在查询 llama.cpp 最新 Vulkan 版本…"));

        string releaseJson;
        using (HttpResponseMessage resp = await Http.GetAsync(LlamaReleaseApiUrl, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            releaseJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        string zipUrl = ParseLlamaVulkanAssetUrl(releaseJson);
        string zipName = Path.GetFileName(new Uri(zipUrl).LocalPath);
        string zipPath = Path.Combine(runtimeRoot, zipName);

        await DownloadFileWithResumeAsync(
            zipUrl, zipPath, RuntimeComponentKind.Llm, progress, basePct, spanPct * 0.15, ct).ConfigureAwait(false);

        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.Llm, zipName, 0, null, 0, basePct + spanPct * 0.15, "正在解压 llama.cpp…"));

        string tmpExtract = Path.Combine(runtimeRoot, "_extract_llama_tmp");
        try
        {
            if (Directory.Exists(tmpExtract))
            {
                Directory.Delete(tmpExtract, recursive: true);
            }

            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, tmpExtract, overwriteFiles: true), ct)
                .ConfigureAwait(false);

            string? serverFile = Directory.EnumerateFiles(tmpExtract, "llama-server.exe", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (serverFile is null)
            {
                throw new InvalidOperationException("解压后未找到 llama-server.exe。");
            }

            string binDir = Path.GetDirectoryName(serverFile)!;
            Directory.CreateDirectory(llamaDir);
            File.Copy(serverFile, Path.Combine(llamaDir, "llama-server.exe"), overwrite: true);
            foreach (string dll in Directory.EnumerateFiles(binDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                File.Copy(dll, Path.Combine(llamaDir, Path.GetFileName(dll)), overwrite: true);
            }
        }
        finally
        {
            TryDeleteDirectory(tmpExtract);
            TryDeleteFile(zipPath);
        }

        // 2. Hy-MT3-1.8B-Q4_K_M.gguf
        string modelUrl = BuildHyMtModelUrl(mirror);
        await DownloadFileWithResumeAsync(
            modelUrl,
            llmModelPath,
            RuntimeComponentKind.Llm,
            progress,
            basePct + spanPct * 0.18,
            spanPct * 0.82,
            ct).ConfigureAwait(false);
    }

    private static async Task DownloadTtsAsync(
        string runtimeRoot,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct)
    {
        string ttsRoot = Path.Combine(runtimeRoot, "models", "tts");
        Directory.CreateDirectory(ttsRoot);

        // 1. Kokoro v1.1 FP32
        string kokoroDir = Path.Combine(ttsRoot, "kokoro-multi-lang-v1_1");
        string kokoroArchive = Path.Combine(ttsRoot, "kokoro-multi-lang-v1_1.tar.bz2");
        await DownloadFileWithResumeAsync(
            KokoroArchiveUrl, kokoroArchive, RuntimeComponentKind.Tts, progress, basePct, spanPct * 0.65, ct)
            .ConfigureAwait(false);

        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.Tts, "kokoro-multi-lang-v1_1.tar.bz2", 0, null, 0, basePct + spanPct * 0.65,
            "正在解压 Kokoro 中/英语音模型…"));
        await ExtractTarBz2Async(kokoroArchive, kokoroDir, ct).ConfigureAwait(false);

        // 2. Supertonic 3 int8 (日文)
        string jaDir = Path.Combine(ttsRoot, "supertonic-3-tts-int8");
        string jaArchive = Path.Combine(ttsRoot, "supertonic-3-tts-int8.tar.bz2");
        await DownloadFileWithResumeAsync(
            SupertonicArchiveUrl, jaArchive, RuntimeComponentKind.Tts, progress,
            basePct + spanPct * 0.70, spanPct * 0.25, ct)
            .ConfigureAwait(false);

        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.Tts, "supertonic-3-tts-int8.tar.bz2", 0, null, 0, basePct + spanPct * 0.95,
            "正在解压 Supertonic 日文语音模型…"));
        await ExtractTarBz2Async(jaArchive, jaDir, ct).ConfigureAwait(false);
    }

    private static async Task DownloadOcrAsync(
        string runtimeRoot,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct)
    {
        string ocrDir = Path.Combine(runtimeRoot, "models", "ocr");
        Directory.CreateDirectory(ocrDir);

        double each = spanPct / OcrFiles.Length;
        for (int i = 0; i < OcrFiles.Length; i++)
        {
            (string name, string url) = OcrFiles[i];
            await DownloadFileWithResumeAsync(
                url,
                Path.Combine(ocrDir, name),
                RuntimeComponentKind.Ocr,
                progress,
                basePct + each * i,
                each,
                ct).ConfigureAwait(false);
        }
    }

    private static async Task DownloadFileWithResumeAsync(
        string url,
        string destPath,
        RuntimeComponentKind component,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(dir);
        string fileName = Path.GetFileName(destPath);
        string partPath = destPath + ".part";

        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
        }

        using HttpResponseMessage response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
        {
            // 已完整下载，直接落盘。
            File.Move(partPath, destPath, overwrite: true);
            return;
        }

        response.EnsureSuccessStatusCode();

        bool append = response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
        if (!append)
        {
            existingBytes = 0;
        }

        long? totalBytes = response.Content.Headers.ContentLength is long cl
            ? (append ? existingBytes + cl : cl)
            : null;

        await using (Stream netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (FileStream fs = new(
            partPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true))
        {
            byte[] buffer = new byte[81920];
            long received = existingBytes;
            long lastReportBytes = received;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;

            while (true)
            {
                int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;

                long elapsedMs = sw.ElapsedMilliseconds;
                if (elapsedMs - lastReportMs >= 150)
                {
                    double dtSec = Math.Max(0.05, (elapsedMs - lastReportMs) / 1000.0);
                    double speed = (received - lastReportBytes) / dtSec;
                    double frac = totalBytes is > 0 ? Math.Clamp((double)received / totalBytes.Value, 0, 1) : 0;
                    progress?.Report(new AssetDownloadProgress(
                        component,
                        fileName,
                        received,
                        totalBytes,
                        speed,
                        basePct + spanPct * frac,
                        FormatStatusText(fileName, received, totalBytes, speed)));

                    lastReportBytes = received;
                    lastReportMs = elapsedMs;
                }
            }

            await fs.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(partPath, destPath, overwrite: true);
    }

    private static string FormatStatusText(string fileName, long received, long? total, double speed)
    {
        string recText = FormatBytes(received);
        string speedText = $"{FormatBytes((long)Math.Max(0, speed))}/s";
        return total is > 0
            ? $"正在下载 {fileName}：{recText} / {FormatBytes(total.Value)}（{speedText}）"
            : $"正在下载 {fileName}：{recText}（{speedText}）";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        }

        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / (1024.0 * 1024):F1} MB";
        }

        if (bytes >= 1024)
        {
            return $"{bytes / 1024.0:F0} KB";
        }

        return $"{bytes} B";
    }

    private static async Task ExtractTarBz2Async(string archivePath, string targetDir, CancellationToken ct)
    {
        string parent = Path.GetDirectoryName(archivePath)!;
        string tempExtract = Path.Combine(parent, $"_extract_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempExtract);

        try
        {
            string tarExe = File.Exists(@"C:\Windows\System32\tar.exe")
                ? @"C:\Windows\System32\tar.exe"
                : "tar.exe";

            var psi = new ProcessStartInfo
            {
                FileName = tarExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("-xjf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(tempExtract);

            using Process process = Process.Start(psi)
                ?? throw new InvalidOperationException("无法启动 tar.exe 解压语音模型压缩包。");
            string stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"tar.exe 解压失败（退出码 {process.ExitCode}）：{stderr.Trim()}");
            }

            string[] subDirs = Directory.GetDirectories(tempExtract);
            string sourceRoot = subDirs.Length == 1 ? subDirs[0] : tempExtract;

            Directory.CreateDirectory(targetDir);
            CopyDirectoryRecursive(sourceRoot, targetDir);
        }
        finally
        {
            TryDeleteDirectory(tempExtract);
            TryDeleteFile(archivePath);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 清理临时目录失败（忽略）：{ex.Message}");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 清理临时文件失败（忽略）：{ex.Message}");
        }
    }
}
