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

            foreach (string f in new[] { "model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "lexicon-zh.txt" })
            {
                Touch(Path.Combine(dataRoot, config.Tts.ModelDir, f));
            }

            Touch(Path.Combine(dataRoot, config.Tts.JapaneseModelDir, "tts.json"));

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
    public void ParseLlamaVulkanAssetUrl_SelectsWinVulkanX64Zip()
    {
        const string json = """
            {
              "tag_name": "b9999",
              "assets": [
                { "name": "llama-b9999-bin-win-cpu-x64.zip", "browser_download_url": "https://example.com/cpu.zip" },
                { "name": "llama-b9999-bin-win-vulkan-x64.zip", "browser_download_url": "https://example.com/vulkan.zip" }
              ]
            }
            """;

        string url = RuntimeAssetManager.ParseLlamaVulkanAssetUrl(json);
        Assert.Equal("https://example.com/vulkan.zip", url);
    }

    [Fact]
    public void BuildHyMtModelUrl_SupportsHuggingFaceAndModelScope()
    {
        Assert.Contains("huggingface.co", RuntimeAssetManager.BuildHyMtModelUrl(DownloadMirror.HuggingFace));
        Assert.Contains("modelscope.cn", RuntimeAssetManager.BuildHyMtModelUrl(DownloadMirror.ModelScope));
    }
}
