using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using VeloTrans.App.Runtime;
using VeloTrans.Core.Configuration;
using Xunit;

namespace VeloTrans.Tests;

public class RuntimeAssetManagerTests
{
    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"velotrans-assets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void InspectStatus_EmptyInstalledDir_ReportsAllComponentsMissing()
    {
        string appDir = TempDir();
        string fakeLocalAppData = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(appDir, "installed.flag"), "");
            AppConfig config = AppConfig.CreateDefault();

            IReadOnlyList<ComponentStatus> statuses = RuntimeAssetManager.InspectStatus(config, appDir, fakeLocalAppData);
            Assert.Equal(3, statuses.Count);
            Assert.All(statuses, s => Assert.False(s.IsReady));
            Assert.True(RuntimeAssetManager.HasMissingCoreAssets(config, appDir, fakeLocalAppData));
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
            Directory.Delete(fakeLocalAppData, recursive: true);
        }
    }

    [Fact]
    public void InspectStatus_AllFilesPresent_ReportsAllReady()
    {
        string appDir = TempDir();
        string fakeLocalAppData = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(appDir, "installed.flag"), "");
            string dataRoot = Path.Combine(fakeLocalAppData, "VeloTrans");
            AppConfig config = AppConfig.CreateDefault();

            static void Touch(string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "ok");
            }

            Touch(Path.Combine(dataRoot, config.Llm.ServerPath));
            Touch(Path.Combine(dataRoot, config.Llm.ModelPath));

            Touch(Path.Combine(dataRoot, config.Tts.QwenServerPath));
            Touch(Path.Combine(dataRoot, config.Tts.QwenModelPath));

            foreach (string f in new[]
                     {
                         "PP-OCRv6_det_small.onnx",
                         "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx",
                         "PP-OCRv6_rec_small.onnx",
                         "ppocrv6_dict.txt",
                     })
            {
                Touch(Path.Combine(dataRoot, config.Ocr.ModelDir, f));
            }

            IReadOnlyList<ComponentStatus> statuses = RuntimeAssetManager.InspectStatus(config, appDir, fakeLocalAppData);
            Assert.All(statuses, s => Assert.True(s.IsReady));
            Assert.False(RuntimeAssetManager.HasMissingCoreAssets(config, appDir, fakeLocalAppData));
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
            Directory.Delete(fakeLocalAppData, recursive: true);
        }
    }

    [Fact]
    public void ParseLlamaVulkanAssetUrl_ArraySkipsNonVulkanReleaseAndSelectsVulkanZip()
    {
        const string json = """
            [
              {
                "tag_name": "v1.2.0",
                "assets": [
                  { "name": "source-only.tar.gz", "browser_download_url": "https://example.com/src.tar.gz" }
                ]
              },
              {
                "tag_name": "b13815",
                "assets": [
                  { "name": "llama-b13815-bin-win-cpu-x64.zip", "browser_download_url": "https://example.com/cpu.zip" },
                  { "name": "llama-b13815-bin-win-vulkan-x64.zip", "browser_download_url": "https://example.com/vulkan.zip" }
                ]
              }
            ]
            """;

        string url = RuntimeAssetManager.ParseLlamaVulkanAssetUrl(json);
        Assert.Equal("https://example.com/vulkan.zip", url);
    }

    [Fact]
    public void BuildAssetUrls_RespectsAutoDomesticAndOfficialStrategies()
    {
        IReadOnlyList<string> autoLlm = RuntimeAssetManager.BuildHyMtModelUrls(DownloadMirror.Auto);
        Assert.Equal(3, autoLlm.Count);
        Assert.Contains("huggingface.co", autoLlm[0]);
        Assert.Contains("modelscope.cn", autoLlm[1]);
        Assert.Contains("hf-mirror.com", autoLlm[2]);

        IReadOnlyList<string> domesticLlm = RuntimeAssetManager.BuildHyMtModelUrls(DownloadMirror.DomesticFirst);
        Assert.Contains("modelscope.cn", domesticLlm[0]);
        Assert.Contains("hf-mirror.com", domesticLlm[1]);
        Assert.Contains("huggingface.co", domesticLlm[2]);

        const string gh = "https://github.com/example/repo/releases/download/v1/asset.zip";
        IReadOnlyList<string> autoGh = RuntimeAssetManager.BuildGitHubAssetUrls(gh, DownloadMirror.Auto);
        Assert.Equal(gh, autoGh[0]);
        Assert.StartsWith("https://gh-proxy.com/", autoGh[1]);

        IReadOnlyList<string> domGh = RuntimeAssetManager.BuildGitHubAssetUrls(gh, DownloadMirror.DomesticFirst);
        Assert.StartsWith("https://gh-proxy.com/", domGh[0]);
        Assert.Equal(gh, domGh[1]);

        IReadOnlyList<string> autoQwen = RuntimeAssetManager.BuildQwenTtsModelUrls(DownloadMirror.Auto);
        Assert.Equal(2, autoQwen.Count);
        Assert.Contains("huggingface.co", autoQwen[0]);
        Assert.Contains("hf-mirror.com", autoQwen[1]);

        IReadOnlyList<string> officialQwen = RuntimeAssetManager.BuildQwenTtsModelUrls(DownloadMirror.OfficialFirst);
        Assert.Contains("huggingface.co", officialQwen[0]);
        Assert.Contains("hf-mirror.com", officialQwen[1]);

        IReadOnlyList<string> domQwen = RuntimeAssetManager.BuildQwenTtsModelUrls(DownloadMirror.DomesticFirst);
        Assert.Contains("hf-mirror.com", domQwen[0]);
        Assert.Contains("huggingface.co", domQwen[1]);
    }

    [Fact]
    public void InspectTtsTierStatus_AndRecommendTtsTier_HandleDualTiers()
    {
        string appDir = TempDir();
        string fakeLocalAppData = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(appDir, "installed.flag"), "");
            string dataRoot = Path.Combine(fakeLocalAppData, "VeloTrans");
            AppConfig config = AppConfig.CreateDefault();

            static void Touch(string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "ok");
            }

            // Nothing installed: recommend by discrete GPU presence
            Assert.Equal(TtsModelTier.Qwen3Hd, RuntimeAssetManager.RecommendTtsTier(config, hasDiscreteGpu: true, appDir, fakeLocalAppData));
            Assert.Equal(TtsModelTier.LightweightCpu, RuntimeAssetManager.RecommendTtsTier(config, hasDiscreteGpu: false, appDir, fakeLocalAppData));
            Assert.False(RuntimeAssetManager.InspectTtsTierStatus(config, TtsModelTier.LightweightCpu, appDir, fakeLocalAppData).IsReady);

            // Install Lightweight tier only: prefer Lightweight even on GPU machine
            foreach (string f in new[] { "model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "lexicon-zh.txt" })
            {
                Touch(Path.Combine(dataRoot, config.Tts.ModelDir, f));
            }
            Touch(Path.Combine(dataRoot, config.Tts.JapaneseModelDir, "tts.json"));

            ComponentStatus light = RuntimeAssetManager.InspectTtsTierStatus(config, TtsModelTier.LightweightCpu, appDir, fakeLocalAppData);
            Assert.True(light.IsReady);
            Assert.Equal(RuntimeComponentKind.TtsLight, light.Kind);
            Assert.Equal(TtsModelTier.LightweightCpu, RuntimeAssetManager.RecommendTtsTier(config, hasDiscreteGpu: true, appDir, fakeLocalAppData));
        }
        finally
        {
            Directory.Delete(appDir, recursive: true);
            Directory.Delete(fakeLocalAppData, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadFromCandidatesAsync_PrimaryFailsOrReturnsHtml_AutoFallsBackToMirror()
    {
        string dir = TempDir();
        try
        {
            string dest = Path.Combine(dir, "model.bin");
            byte[] payload = Encoding.ASCII.GetBytes("GGUF-OK-DATA");
            List<string> requested = [];

            var handler = new StubHandler(req =>
            {
                string u = req.RequestUri!.ToString();
                requested.Add(u);
                if (u.Contains("primary.example"))
                {
                    throw new HttpRequestException("simulated blocked host");
                }

                if (u.Contains("html-err.example"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("<html>blocked</html>", Encoding.UTF8, "text/html"),
                    };
                }

                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                };
                ok.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return ok;
            });

            using var client = new HttpClient(handler);
            await RuntimeAssetManager.DownloadFromCandidatesAsync(
                ["https://primary.example/m", "https://html-err.example/m", "https://mirror.example/m"],
                dest,
                RuntimeComponentKind.Llm,
                progress: null,
                basePct: 0,
                spanPct: 100,
                CancellationToken.None,
                httpClient: client,
                headerTimeout: TimeSpan.FromSeconds(3));

            Assert.Equal(3, requested.Count);
            Assert.True(File.Exists(dest));
            Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
            Assert.False(File.Exists(dest + ".part"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadFromCandidatesAsync_ExistingPartFile_ResumesWithRange206()
    {
        string dir = TempDir();
        try
        {
            string dest = Path.Combine(dir, "resume.bin");
            await File.WriteAllBytesAsync(dest + ".part", Encoding.ASCII.GetBytes("HELLO "));
            long? sentRangeFrom = null;

            var handler = new StubHandler(req =>
            {
                sentRangeFrom = req.Headers.Range?.Ranges.FirstOrDefault()?.From;
                byte[] rest = Encoding.ASCII.GetBytes("WORLD");
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(rest),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return resp;
            });

            using var client = new HttpClient(handler);
            await RuntimeAssetManager.DownloadFromCandidatesAsync(
                ["https://mirror.example/resume.bin"],
                dest,
                RuntimeComponentKind.Ocr,
                progress: null,
                basePct: 0,
                spanPct: 100,
                CancellationToken.None,
                httpClient: client);

            Assert.Equal(6, sentRangeFrom);
            Assert.Equal("HELLO WORLD", await File.ReadAllTextAsync(dest));
            Assert.False(File.Exists(dest + ".part"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CopyBundledVcRuntimeDlls_CopiesOnlyKnownRuntimeDlls()
    {
        string src = TempDir();
        string dst = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(src, "vcruntime140.dll"), "vc1");
            File.WriteAllText(Path.Combine(src, "msvcp140.dll"), "ms1");
            File.WriteAllText(Path.Combine(src, "unrelated.dll"), "skip");

            int copied = RuntimeAssetManager.CopyBundledVcRuntimeDlls(src, dst);

            Assert.Equal(2, copied);
            Assert.True(File.Exists(Path.Combine(dst, "vcruntime140.dll")));
            Assert.True(File.Exists(Path.Combine(dst, "msvcp140.dll")));
            Assert.False(File.Exists(Path.Combine(dst, "unrelated.dll")));
        }
        finally
        {
            Directory.Delete(src, recursive: true);
            Directory.Delete(dst, recursive: true);
        }
    }

    [Fact]
    public void FormatStatusText_IncludesActiveHostAndSpeed()
    {
        string text = RuntimeAssetManager.FormatStatusText(
            "Hy-MT3-1.8B-Q4_K_M.gguf",
            "modelscope.cn",
            10L * 1024 * 1024,
            100L * 1024 * 1024,
            10.2 * 1024 * 1024);

        Assert.Contains("modelscope.cn · ", text);
        Assert.Contains("MB/s", text);
        Assert.Contains("Hy-MT3-1.8B-Q4_K_M.gguf", text);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
