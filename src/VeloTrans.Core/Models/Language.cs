namespace VeloTrans.Core;

/// <summary>支持的语言。</summary>
public enum Language
{
    /// <summary>自动（待检测 / 未指定）。</summary>
    Auto = 0,
    Chinese = 1,
    English = 2,
    Japanese = 3,
}

/// <summary>LLM 推理设备策略。</summary>
public enum DeviceMode
{
    /// <summary>按显存与 GPU 负载自动在 GPU / CPU 之间决策。</summary>
    Auto = 0,
    /// <summary>强制纯 CPU（llama-server 传 -dev none，0 显存占用）。</summary>
    CpuOnly = 1,
}

/// <summary>引擎生命周期状态：Stopped → Starting → Warm(GPU|CPU) → Stopped。</summary>
public enum EngineState
{
    Stopped = 0,
    Starting = 1,
    WarmGpu = 2,
    WarmCpu = 3,
}

/// <summary>引擎状态快照。作为 <see cref="ILlmEngine.StatusChanged"/> 的事件参数广播。</summary>
/// <param name="State">当前生命周期状态。</param>
/// <param name="ActiveProvider">生效中的推理提供方（如 "GPU"、"CPU"），未运行时为 null。</param>
/// <param name="FreeVramMb">最近一次探测到的剩余显存（MB），未知时为 null。</param>
/// <param name="LastError">最近一次错误信息，无错误时为 null。</param>
public sealed record EngineStatusSnapshot(
    EngineState State,
    string? ActiveProvider,
    long? FreeVramMb,
    string? LastError)
{
    /// <summary>引擎尚未启动时的初始快照。</summary>
    public static EngineStatusSnapshot Initial { get; } = new(EngineState.Stopped, null, null, null);
}

/// <summary>一次翻译请求。</summary>
/// <param name="SourceText">原文。</param>
/// <param name="SourceLanguage">源语种；<see cref="Language.Auto"/> 表示由本地规则检测。</param>
/// <param name="TargetLanguage">目标语种；<see cref="Language.Auto"/> 表示按源语种自动推导。</param>
public sealed record TranslationRequest(
    string SourceText,
    Language SourceLanguage = Language.Auto,
    Language TargetLanguage = Language.Auto);
