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
    TtsLight,
    Ocr,
}

public enum TtsModelTier
{
    /// <summary>高清版：speech.cpp + Qwen3-TTS 0.6B（推荐独显，约 895 MB）。</summary>
    Qwen3Hd,

    /// <summary>轻量纯 CPU 版：Kokoro v1.1 FP32 + Supertonic 3（推荐无独显轻薄本，约 530 MB，纯 CPU 3× 实时）。</summary>
    LightweightCpu,
}

public enum DownloadMirror
{
    /// <summary>自动：优先官方主站，连不上/超时/错误页时自动切换国内镜像。</summary>
    Auto,

    /// <summary>国内镜像优先（ModelScope / HF-Mirror / gh-proxy.com）。</summary>
    DomesticFirst,

    /// <summary>海外官方优先（Hugging Face / GitHub），失败时自动回退备用镜像。</summary>
    OfficialFirst,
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
/// 离线运行时与模型资产检查、多源自动故障转移断点续传下载与解压管理器。
/// </summary>
public static class RuntimeAssetManager
{
    internal const string LlamaReleasesListApiUrl =
        "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10";

    // 当 GitHub API 不可达或限流时的已验证保底版本（直连与 gh-proxy.com 均实测 HTTP 206 + PK 魔数）。
    internal const string PinnedLlamaVulkanUrl =
        "https://github.com/ggml-org/llama.cpp/releases/download/b13815/llama-b13815-bin-win-vulkan-x64.zip";

    private const string GhProxyPrefix = "https://gh-proxy.com/";

    private const string HyMtHuggingFaceUrl =
        "https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf";

    private const string HyMtHfMirrorUrl =
        "https://hf-mirror.com/tencent/Hy-MT3-1.8B-GGUF/resolve/main/Hy-MT3-1.8B-Q4_K_M.gguf";

    private const string HyMtModelScopeUrl =
        "https://www.modelscope.cn/models/Tencent-Hunyuan/Hy-MT3-1.8B-GGUF/resolve/master/Hy-MT3-1.8B-Q4_K_M.gguf";

    internal const string SpeechCppZipUrl =
        "https://github.com/nyosegawa/speech.cpp/releases/download/v0.21.0/speech-0.21.0-windows-x64-vulkan.zip";

    private const string QwenTtsHfUrl =
        "https://huggingface.co/sakasegawa/Qwen3-TTS-12Hz-0.6B-CustomVoice-GGUF/resolve/main/Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf";

    private const string QwenTtsHfMirrorUrl =
        "https://hf-mirror.com/sakasegawa/Qwen3-TTS-12Hz-0.6B-CustomVoice-GGUF/resolve/main/Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf";

    private const string KokoroArchiveUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_1.tar.bz2";

    private const string SupertonicArchiveUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/sherpa-onnx-supertonic-3-tts-int8-2026-05-11.tar.bz2";

    private static readonly string[] KokoroRequiredFiles =
    [
        "model.onnx",
        "voices.bin",
        "tokens.txt",
        "lexicon-us-en.txt",
        "lexicon-zh.txt",
    ];

    private static readonly TimeSpan DefaultHeaderTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(8);

    private static readonly (string Name, string Url)[] OcrFiles =
    [
        ("PP-OCRv6_det_small.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx"),
        ("ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/cls/ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
        ("PP-OCRv6_rec_small.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx"),
        ("ppocrv6_dict.txt", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv6/rec/PP-OCRv6_rec_small/ppocrv6_dict.txt"),
    ];

    /// <summary>需要随应用程序一起分发的 x64 Microsoft VC++ 运行库 DLL 列表。</summary>
    public static readonly string[] BundledVcRuntimeDlls =
    [
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "msvcp140_2.dll",
        "msvcp140_atomic_wait.dll",
        "concrt140.dll",
    ];

    /// <summary>将源目录中存在的应用本地 VC++ 运行库 DLL 复制到目标目录，返回实际复制数量。</summary>
    public static int CopyBundledVcRuntimeDlls(string sourceDir, string targetDir)
    {
        ArgumentNullException.ThrowIfNull(sourceDir);
        ArgumentNullException.ThrowIfNull(targetDir);

        Directory.CreateDirectory(targetDir);
        if (!Directory.Exists(sourceDir))
        {
            return 0;
        }

        int copied = 0;
        foreach (string dll in BundledVcRuntimeDlls)
        {
            string src = Path.Combine(sourceDir, dll);
            if (!File.Exists(src))
            {
                continue;
            }

            File.Copy(src, Path.Combine(targetDir, dll), overwrite: true);
            copied++;
        }

        return copied;
    }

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

    public static string BuildHyMtModelUrl(DownloadMirror mirror) => BuildHyMtModelUrls(mirror)[0];

    /// <summary>按下载策略生成 Hy-MT3 模型候选下载源列表（全部实测支持 HTTP 206 + GGUF）。</summary>
    public static IReadOnlyList<string> BuildHyMtModelUrls(DownloadMirror mirror)
        => mirror == DownloadMirror.DomesticFirst
            ? [HyMtModelScopeUrl, HyMtHfMirrorUrl, HyMtHuggingFaceUrl]
            : [HyMtHuggingFaceUrl, HyMtModelScopeUrl, HyMtHfMirrorUrl];

    /// <summary>按下载策略生成 Qwen3-TTS 模型候选下载源列表（全部实测支持 HTTP 206 + GGUF）。</summary>
    public static IReadOnlyList<string> BuildQwenTtsModelUrls(DownloadMirror mirror)
        => mirror == DownloadMirror.DomesticFirst
            ? [QwenTtsHfMirrorUrl, QwenTtsHfUrl]
            : [QwenTtsHfUrl, QwenTtsHfMirrorUrl];

    /// <summary>按下载策略生成 GitHub Release 资产候选下载源列表（支持 gh-proxy.com 镜像兜底）。</summary>
    public static IReadOnlyList<string> BuildGitHubAssetUrls(string githubUrl, DownloadMirror mirror)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(githubUrl);
        string proxyUrl = GhProxyPrefix + githubUrl;
        return mirror == DownloadMirror.DomesticFirst
            ? [proxyUrl, githubUrl]
            : [githubUrl, proxyUrl];
    }

    /// <summary>
    /// 从 GitHub Releases JSON（兼容单个 release 对象或 releases 数组）中提取首个
    /// <c>bin-win-vulkan-x64.zip</c> 下载链接。
    /// </summary>
    public static string ParseLlamaVulkanAssetUrl(string releaseJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseJson);
        using JsonDocument doc = JsonDocument.Parse(releaseJson);
        JsonElement root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement release in root.EnumerateArray())
            {
                if (TryFindVulkanAssetInRelease(release, out string? url))
                {
                    return url!;
                }
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryFindVulkanAssetInRelease(root, out string? url))
            {
                return url!;
            }
        }

        throw new InvalidOperationException("未在 llama.cpp Release 响应中找到 bin-win-vulkan-x64.zip 资产。");
    }

    private static bool TryFindVulkanAssetInRelease(JsonElement release, out string? url)
    {
        url = null;
        if (release.ValueKind != JsonValueKind.Object
            || !release.TryGetProperty("assets", out JsonElement assets)
            || assets.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out JsonElement nameEl)
                || !asset.TryGetProperty("browser_download_url", out JsonElement urlEl))
            {
                continue;
            }

            string? name = nameEl.GetString();
            string? candidate = urlEl.GetString();
            if (!string.IsNullOrEmpty(name)
                && !string.IsNullOrEmpty(candidate)
                && name.EndsWith("bin-win-vulkan-x64.zip", StringComparison.OrdinalIgnoreCase))
            {
                url = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>检查指定 TTS 档位（高清版 Qwen3 / 轻量纯 CPU 版 Kokoro + Supertonic）是否就绪。</summary>
    public static ComponentStatus InspectTtsTierStatus(
        AppConfig config,
        TtsModelTier tier,
        string? baseDir = null,
        string? localAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (tier == TtsModelTier.LightweightCpu)
        {
            List<string> lightMissing = [];
            string kokoroDir = PathResolver.ResolvePath(config.Tts.ModelDir, baseDir, localAppDataOverride);
            bool kokoroOk = KokoroRequiredFiles.All(f => File.Exists(Path.Combine(kokoroDir, f)));
            if (!kokoroOk)
            {
                lightMissing.Add("Kokoro 中/英模型");
            }

            string jaDir = PathResolver.ResolvePath(config.Tts.JapaneseModelDir, baseDir, localAppDataOverride);
            if (!File.Exists(Path.Combine(jaDir, "tts.json")))
            {
                lightMissing.Add("Supertonic 日文模型");
            }

            return new ComponentStatus(
                RuntimeComponentKind.TtsLight,
                "语音朗读（TTS）",
                "Kokoro v1.1 FP32 + Supertonic 3（推荐无独显轻薄本，纯 CPU 3× 实时）",
                "约 530 MB",
                lightMissing.Count == 0,
                lightMissing.Count == 0 ? "已就绪" : $"缺少：{string.Join("、", lightMissing)}");
        }

        List<string> qwenMissing = [];
        string qwenServerPath = PathResolver.ResolvePath(config.Tts.QwenServerPath, baseDir, localAppDataOverride);
        string qwenModelPath = PathResolver.ResolvePath(config.Tts.QwenModelPath, baseDir, localAppDataOverride);
        if (!File.Exists(qwenServerPath))
        {
            qwenMissing.Add("speech.exe");
        }

        if (!File.Exists(qwenModelPath))
        {
            qwenMissing.Add(Path.GetFileName(qwenModelPath));
        }

        return new ComponentStatus(
            RuntimeComponentKind.Tts,
            "语音朗读（TTS）",
            "speech.cpp + Qwen3-TTS 0.6B（推荐独显，中 / 英 / 日，9 音色）",
            "约 895 MB",
            qwenMissing.Count == 0,
            qwenMissing.Count == 0 ? "已就绪" : $"缺少：{string.Join("、", qwenMissing)}");
    }

    /// <summary>根据已安装状态与独显情况推荐默认 TTS 档位。</summary>
    public static TtsModelTier RecommendTtsTier(
        AppConfig config,
        bool hasDiscreteGpu,
        string? baseDir = null,
        string? localAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (InspectTtsTierStatus(config, TtsModelTier.Qwen3Hd, baseDir, localAppDataOverride).IsReady)
        {
            return TtsModelTier.Qwen3Hd;
        }

        if (InspectTtsTierStatus(config, TtsModelTier.LightweightCpu, baseDir, localAppDataOverride).IsReady)
        {
            return TtsModelTier.LightweightCpu;
        }

        return hasDiscreteGpu ? TtsModelTier.Qwen3Hd : TtsModelTier.LightweightCpu;
    }

    /// <summary>检查 LLM / TTS（高清版 Qwen3）/ OCR 三大离线组件是否已就绪。</summary>
    public static IReadOnlyList<ComponentStatus> InspectStatus(
        AppConfig config,
        string? baseDir = null,
        string? localAppDataOverride = null)
        => InspectStatus(config, TtsModelTier.Qwen3Hd, baseDir, localAppDataOverride);

    /// <summary>检查 LLM / 指定档位 TTS / OCR 三大离线组件是否已就绪。</summary>
    public static IReadOnlyList<ComponentStatus> InspectStatus(
        AppConfig config,
        TtsModelTier ttsTier,
        string? baseDir = null,
        string? localAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);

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

        ComponentStatus ttsStatus = InspectTtsTierStatus(config, ttsTier, baseDir, localAppDataOverride);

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
                "翻译引擎（LLM）",
                "llama.cpp Vulkan 后端 + 腾讯混元 Hy-MT3-1.8B-Q4_K_M",
                "约 1.18 GB",
                llmMissing.Count == 0,
                llmMissing.Count == 0 ? "已就绪" : $"缺少：{string.Join("、", llmMissing)}"),
            ttsStatus,
            new ComponentStatus(
                RuntimeComponentKind.Ocr,
                "截图识别（OCR）",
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
        CancellationToken ct,
        string? targetRuntimeBaseDir = null)
    {
        if (components.Count == 0)
        {
            return;
        }

        string runtimeRoot = Path.Combine(targetRuntimeBaseDir ?? PathResolver.GetRuntimeBaseDirectory(), "runtime");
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
                    await DownloadTtsAsync(runtimeRoot, mirror, progress, basePct, spanPct, ct).ConfigureAwait(false);
                    break;
                case RuntimeComponentKind.TtsLight:
                    await DownloadLightweightTtsAsync(runtimeRoot, mirror, progress, basePct, spanPct, ct).ConfigureAwait(false);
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

    private static async Task<string> ResolveLlamaVulkanUrlAsync(
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        CancellationToken ct)
    {
        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.Llm, "llama.cpp", 0, null, 0, basePct, "正在查询 llama.cpp 最新 Vulkan 版本…"));

        try
        {
            using var apiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            apiCts.CancelAfter(ApiTimeout);
            using HttpResponseMessage resp = await Http.GetAsync(LlamaReleasesListApiUrl, apiCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string releaseJson = await resp.Content.ReadAsStringAsync(apiCts.Token).ConfigureAwait(false);
            return ParseLlamaVulkanAssetUrl(releaseJson);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[VeloTrans] 查询 llama.cpp 最新版本失败，回退至保底版本 b13815：{ex.Message}");
            progress?.Report(new AssetDownloadProgress(
                RuntimeComponentKind.Llm, "llama.cpp", 0, null, 0, basePct,
                "GitHub API 暂不可达，已自动选用已验证的 Vulkan 稳定版本（b13815）…"));
            return PinnedLlamaVulkanUrl;
        }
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

        // 1. llama.cpp Vulkan x64（自动主站 → 镜像）
        string githubZipUrl = await ResolveLlamaVulkanUrlAsync(progress, basePct, ct).ConfigureAwait(false);
        string zipName = Path.GetFileName(new Uri(githubZipUrl).LocalPath);
        string zipPath = Path.Combine(runtimeRoot, zipName);

        await DownloadFromCandidatesAsync(
            BuildGitHubAssetUrls(githubZipUrl, mirror),
            zipPath,
            RuntimeComponentKind.Llm,
            progress,
            basePct,
            spanPct * 0.15,
            ct).ConfigureAwait(false);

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
            CopyBundledVcRuntimeDlls(AppContext.BaseDirectory, llamaDir);
        }
        finally
        {
            TryDeleteDirectory(tmpExtract);
            TryDeleteFile(zipPath);
        }

        // 2. Hy-MT3-1.8B-Q4_K_M.gguf（HuggingFace / ModelScope / HF-Mirror 自动故障转移）
        await DownloadFromCandidatesAsync(
            BuildHyMtModelUrls(mirror),
            llmModelPath,
            RuntimeComponentKind.Llm,
            progress,
            basePct + spanPct * 0.18,
            spanPct * 0.82,
            ct).ConfigureAwait(false);
    }

    private static async Task DownloadTtsAsync(
        string runtimeRoot,
        DownloadMirror mirror,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct)
    {
        string speechDir = Path.Combine(runtimeRoot, "speech");
        string qwenModelPath = Path.Combine(
            runtimeRoot, "models", "tts", "qwen3-tts", "Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf");

        // 1. speech.cpp v0.21.0 Vulkan x64（自动主站 → gh-proxy 镜像）
        string zipName = Path.GetFileName(new Uri(SpeechCppZipUrl).LocalPath);
        string zipPath = Path.Combine(runtimeRoot, zipName);
        await DownloadFromCandidatesAsync(
            BuildGitHubAssetUrls(SpeechCppZipUrl, mirror),
            zipPath,
            RuntimeComponentKind.Tts,
            progress,
            basePct,
            spanPct * 0.08,
            ct).ConfigureAwait(false);

        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.Tts, zipName, 0, null, 0, basePct + spanPct * 0.08,
            "正在解压 speech.cpp 语音引擎…"));

        string tmpExtract = Path.Combine(runtimeRoot, "_extract_speech_tmp");
        try
        {
            if (Directory.Exists(tmpExtract))
            {
                Directory.Delete(tmpExtract, recursive: true);
            }

            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, tmpExtract, overwriteFiles: true), ct)
                .ConfigureAwait(false);

            string? serverFile = Directory.EnumerateFiles(tmpExtract, "speech.exe", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (serverFile is null)
            {
                throw new InvalidOperationException("解压后未找到 speech.exe。");
            }

            string binDir = Path.GetDirectoryName(serverFile)!;
            Directory.CreateDirectory(speechDir);
            File.Copy(serverFile, Path.Combine(speechDir, "speech.exe"), overwrite: true);
            foreach (string dll in Directory.EnumerateFiles(binDir, "*.dll", SearchOption.TopDirectoryOnly))
            {
                File.Copy(dll, Path.Combine(speechDir, Path.GetFileName(dll)), overwrite: true);
            }
            CopyBundledVcRuntimeDlls(AppContext.BaseDirectory, speechDir);
        }
        finally
        {
            TryDeleteDirectory(tmpExtract);
            TryDeleteFile(zipPath);
        }

        // 2. Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf（HuggingFace / HF-Mirror 自动故障转移）
        await DownloadFromCandidatesAsync(
            BuildQwenTtsModelUrls(mirror),
            qwenModelPath,
            RuntimeComponentKind.Tts,
            progress,
            basePct + spanPct * 0.10,
            spanPct * 0.90,
            ct).ConfigureAwait(false);
    }

    private static async Task DownloadLightweightTtsAsync(
        string runtimeRoot,
        DownloadMirror mirror,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct)
    {
        string ttsRoot = Path.Combine(runtimeRoot, "models", "tts");
        Directory.CreateDirectory(ttsRoot);

        // 1. Kokoro v1.1 FP32（纯 CPU 3× 实时，中/英）
        string kokoroDir = Path.Combine(ttsRoot, "kokoro-multi-lang-v1_1");
        string kokoroArchive = Path.Combine(ttsRoot, "kokoro-multi-lang-v1_1.tar.bz2");
        await DownloadFromCandidatesAsync(
            BuildGitHubAssetUrls(KokoroArchiveUrl, mirror),
            kokoroArchive,
            RuntimeComponentKind.TtsLight,
            progress,
            basePct,
            spanPct * 0.65,
            ct).ConfigureAwait(false);

        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.TtsLight, "kokoro-multi-lang-v1_1.tar.bz2", 0, null, 0, basePct + spanPct * 0.65,
            "正在解压 Kokoro 中/英语音模型…"));
        await ExtractTarBz2Async(kokoroArchive, kokoroDir, ct).ConfigureAwait(false);

        // 2. Supertonic 3 int8（纯 CPU，日文）
        string jaDir = Path.Combine(ttsRoot, "supertonic-3-tts-int8");
        string jaArchive = Path.Combine(ttsRoot, "supertonic-3-tts-int8.tar.bz2");
        await DownloadFromCandidatesAsync(
            BuildGitHubAssetUrls(SupertonicArchiveUrl, mirror),
            jaArchive,
            RuntimeComponentKind.TtsLight,
            progress,
            basePct + spanPct * 0.70,
            spanPct * 0.25,
            ct).ConfigureAwait(false);

        progress?.Report(new AssetDownloadProgress(
            RuntimeComponentKind.TtsLight, "supertonic-3-tts-int8.tar.bz2", 0, null, 0, basePct + spanPct * 0.95,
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
            await DownloadFromCandidatesAsync(
                [url],
                Path.Combine(ocrDir, name),
                RuntimeComponentKind.Ocr,
                progress,
                basePct + each * i,
                each,
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 依次尝试多个候选下载源，支持响应头短超时自动切源、拒绝 <c>text/html</c> 错误页以及 <c>.part</c> 断点续传。
    /// </summary>
    public static async Task DownloadFromCandidatesAsync(
        IReadOnlyList<string> candidateUrls,
        string destPath,
        RuntimeComponentKind component,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        CancellationToken ct,
        HttpClient? httpClient = null,
        TimeSpan? headerTimeout = null)
    {
        if (candidateUrls.Count == 0)
        {
            throw new ArgumentException("至少需要一个候选下载链接。", nameof(candidateUrls));
        }

        HttpClient client = httpClient ?? Http;
        TimeSpan connectHeaderTimeout = headerTimeout ?? DefaultHeaderTimeout;
        string fileName = Path.GetFileName(destPath);
        List<string> failures = [];

        for (int i = 0; i < candidateUrls.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string url = candidateUrls[i];
            string host = TryGetHost(url);

            try
            {
                await DownloadSingleWithResumeAsync(
                    client,
                    url,
                    destPath,
                    component,
                    progress,
                    basePct,
                    spanPct,
                    connectHeaderTimeout,
                    ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason = ex is OperationCanceledException ? $"连接超时（>{connectHeaderTimeout.TotalSeconds:0}s）" : ex.Message;
                failures.Add($"{host}: {reason}");
                Trace.WriteLine($"[VeloTrans] 下载源失败 ({i + 1}/{candidateUrls.Count}) {host}: {reason}");

                if (i + 1 < candidateUrls.Count)
                {
                    string nextHost = TryGetHost(candidateUrls[i + 1]);
                    progress?.Report(new AssetDownloadProgress(
                        component,
                        fileName,
                        0,
                        null,
                        0,
                        basePct,
                        $"源 {host} 不可用，正在自动切换备用镜像 {nextHost}（{i + 2}/{candidateUrls.Count}）…"));
                }
            }
        }

        throw new IOException($"所有下载源均失败（{fileName}）：{string.Join("；", failures)}");
    }

    private static async Task DownloadSingleWithResumeAsync(
        HttpClient client,
        string url,
        string destPath,
        RuntimeComponentKind component,
        IProgress<AssetDownloadProgress>? progress,
        double basePct,
        double spanPct,
        TimeSpan headerTimeout,
        CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(destPath)!;
        Directory.CreateDirectory(dir);
        string fileName = Path.GetFileName(destPath);
        string host = TryGetHost(url);
        string partPath = destPath + ".part";

        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
        }

        // 仅对等待响应头设短超时，避免主站被墙/丢包卡死；响应体流不设总超时以支持大文件下载。
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(headerTimeout);
        using HttpResponseMessage response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
        {
            File.Move(partPath, destPath, overwrite: true);
            return;
        }

        response.EnsureSuccessStatusCode();

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"服务端返回了 HTML 错误页而非模型文件（Content-Type: {mediaType}）");
        }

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
                        FormatStatusText(fileName, host, received, totalBytes, speed)));

                    lastReportBytes = received;
                    lastReportMs = elapsedMs;
                }
            }

            await fs.FlushAsync(ct).ConfigureAwait(false);
            if (received <= 0)
            {
                throw new InvalidDataException("下载内容为空。");
            }
        }

        File.Move(partPath, destPath, overwrite: true);
    }

    private static string TryGetHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : url;

    public static string FormatStatusText(string fileName, string host, long received, long? total, double speed)
    {
        string recText = FormatBytes(received);
        string speedText = $"{FormatBytes((long)Math.Max(0, speed))}/s";
        string meta = string.IsNullOrEmpty(host) ? speedText : $"{host} · {speedText}";
        return total is > 0
            ? $"正在下载 {fileName}：{recText} / {FormatBytes(total.Value)}（{meta}）"
            : $"正在下载 {fileName}：{recText}（{meta}）";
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
