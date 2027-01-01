namespace VeloTrans.Core.Configuration;

/// <summary>全局热键配置。</summary>
public sealed class HotkeysConfig
{
    /// <summary>划词翻译，默认 Alt+D。</summary>
    public string SelectionTranslate { get; set; } = "Alt+D";

    /// <summary>输入弹窗，默认 Alt+Space。</summary>
    public string InputPopup { get; set; } = "Alt+Space";

    /// <summary>截图 OCR，默认 Alt+S。</summary>
    public string ScreenshotOcr { get; set; } = "Alt+S";
}

/// <summary>翻译（llama-server）配置。</summary>
public sealed class LlmConfig
{
    public string ModelPath { get; set; } = "runtime/models/llm/Hy-MT3-1.8B-Q4_K_M.gguf";
    public string ServerPath { get; set; } = "runtime/llama/llama-server.exe";
    public DeviceMode DeviceMode { get; set; } = DeviceMode.Auto;

    /// <summary>Auto 模式下启用 GPU 所需的最小剩余显存（MB）。</summary>
    public int MinFreeVramMb { get; set; } = 2048;

    /// <summary>Warm(GPU) 且空闲时，剩余显存低于该值即主动释放显存（MB）。</summary>
    public int YieldVramThresholdMb { get; set; } = 1024;

    /// <summary>Auto 模式下启用 GPU 的利用率上限（百分比）。</summary>
    public int MaxGpuUtilPercent { get; set; } = 85;

    /// <summary>无请求多久后回收 llama-server（秒）；显存紧张时会通过 YieldVramThresholdMb 立即礼让。</summary>
    public int IdleTimeoutSeconds { get; set; } = 900;

    public int ContextSize { get; set; } = 4096;

    /// <summary>CPU 线程数；0 表示自动（物理核心数 75%，上限 8）。</summary>
    public int CpuThreads { get; set; } = 0;

    public double Temperature { get; set; } = 0.7;
    public double TopP { get; set; } = 0.6;
    public int TopK { get; set; } = 20;
    public double MinP { get; set; } = 0.0;
    public double RepeatPenalty { get; set; } = 1.05;
}

/// <summary>离线 TTS 配置。</summary>
public sealed class TtsConfig
{
    /// <summary>路由策略：Auto（Qwen3-TTS 可用时优先走 Qwen3，否则回退 Kokoro / Supertonic3 / Matcha）/ Qwen3 / Kokoro / Matcha / Supertonic3。</summary>
    public string Engine { get; set; } = "Auto";

    /// <summary>Qwen3-TTS（speech.cpp）本地推理服务端路径。</summary>
    public string QwenServerPath { get; set; } = "runtime/speech/speech.exe";

    /// <summary>Qwen3-TTS GGUF 模型路径（24 kHz 流式，10 语种，9 音色）。</summary>
    public string QwenModelPath { get; set; } = "runtime/models/tts/qwen3-tts/Qwen3-TTS-12Hz-0.6B-CustomVoice-Q5_K.gguf";

    /// <summary>中文默认音色（Qwen3-TTS）。</summary>
    public string ChineseVoice { get; set; } = "serena";

    /// <summary>英文默认音色（Qwen3-TTS）。</summary>
    public string EnglishVoice { get; set; } = "aiden";

    /// <summary>日文默认音色（Qwen3-TTS）。</summary>
    public string JapaneseVoice { get; set; } = "ono_anna";

    /// <summary>传统备用 TTS 模型目录（Kokoro v1.1 FP32，24 kHz）。</summary>
    public string ModelDir { get; set; } = "runtime/models/tts/kokoro-multi-lang-v1_1";

    /// <summary>日文专用 TTS 模型目录（Supertonic 3 int8）。</summary>
    public string JapaneseModelDir { get; set; } = "runtime/models/tts/supertonic-3-tts-int8";

    /// <summary>音色 ID；0 表示按语种自动选择原生音色。</summary>
    public int SpeakerId { get; set; } = 0;

    public double Speed { get; set; } = 1.0;

    /// <summary>朗读音量（0.0 ~ 2.0，默认 1.0；超过 1.0 时自动软限幅防破音，支持播放中实时调整）。</summary>
    public double Volume { get; set; } = 1.0;

    public int IdleTimeoutSeconds { get; set; } = 900;
}

/// <summary>离线 OCR 配置。</summary>
public sealed class OcrConfig
{
    public string Engine { get; set; } = "RapidOcr";
    public string ModelDir { get; set; } = "runtime/models/ocr";
    public bool AutoMergeLines { get; set; } = true;
    public int IdleTimeoutSeconds { get; set; } = 300;
}

/// <summary>界面配置。</summary>
public sealed class UiConfig
{
    /// <summary>主题：System / Light / Dark。</summary>
    public string Theme { get; set; } = "System";
    public bool StartWithWindows { get; set; } = false;
    public bool AlwaysOnTop { get; set; } = false;

    /// <summary>翻译弹窗宽度（DIP，钳制在 380~860）。</summary>
    public double PopupWidth { get; set; } = 480;

    /// <summary>译文区域最大高度（DIP，钳制在 140~540）。</summary>
    public double PopupOutputMaxHeight { get; set; } = 280;

    /// <summary>划词 / OCR 弹窗是否默认折叠原文区。</summary>
    public bool CollapseSource { get; set; } = false;

    /// <summary>是否启动时自动检查新版本（默认关闭，保持 100% 离线）。</summary>
    public bool AutoCheckUpdates { get; set; } = false;
}

/// <summary>应用根配置，字段与仓库根目录 config.example.json 一一对应。</summary>
public sealed class AppConfig
{
    public HotkeysConfig Hotkeys { get; set; } = new();
    public LlmConfig Llm { get; set; } = new();
    public TtsConfig Tts { get; set; } = new();
    public OcrConfig Ocr { get; set; } = new();
    public UiConfig Ui { get; set; } = new();

    /// <summary>创建一份与 config.example.json 内容一致的默认配置。</summary>
    public static AppConfig CreateDefault() => new();
}
