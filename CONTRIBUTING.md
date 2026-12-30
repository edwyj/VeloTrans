# 贡献指南

感谢关注并参与 **VeloTrans** 的开发！以下是项目架构约束、代码规范与本地测试流程。

## 1. 总体架构原则
- 本项目是面向 Windows 的极轻全离线桌面翻译工具，详细设计见 [docs/DESIGN.md](docs/DESIGN.md)。
- 严格遵循“极轻、零显存泄漏、无僵尸进程、无冗余依赖”原则：
  - **严禁**引入 WebView2、Electron、CEF、OpenCVSharp 等重型依赖。
  - **严禁**在主进程内初始化 GPU/CUDA/Vulkan 上下文；LLM 推理必须通过受托管子进程 `llama-server.exe` 运行，TTS 与 OCR 保持纯 CPU。

## 2. 目标框架与目录划分
- 开发环境需要 **.NET 10 SDK**：
  - Windows / WPF / Win32 / WinRT 相关项目：`net10.0-windows10.0.19041.0`
  - 核心纯逻辑库 `VeloTrans.Core`：`net10.0`
- 所有 `.csproj` 开启 `<Nullable>enable</Nullable>` 与 `<ImplicitUsings>enable</ImplicitUsings>`。
- 解决方案 `VeloTrans.sln` 分层：
  - `src/VeloTrans.Core` — 配置、路径解析、语种检测、Prompt 模板、段落合并、核心接口（`ILlmEngine`、`ITtsEngine`、`IOcrEngine`）
  - `src/VeloTrans.Win32` — `JobObjectGuard`、`GpuMonitor`（NVML+DXGI）、`GlobalHotkeyManager`、`SelectionCapturer`、`ScreenCaptureHelper`
  - `src/VeloTrans.Engine.Llm` — `LlamaServerManager`、`LlamaDeviceSelector`、空闲回收、显存礼让、`LlamaSseClient`
  - `src/VeloTrans.Engine.Tts` — `sherpa-onnx` 离线 TTS（Kokoro v1.1 FP32 / Supertonic 3 / 可选 Matcha）、WASAPI 播放会话、`EnglishOovPreprocessor` 与内置词典/音节表
  - `src/VeloTrans.Engine.Ocr` — `RapidOcrNet` 离线 OCR、WinRT OCR 兜底、`CompositeOcrEngine`
  - `src/VeloTrans.App` — WPF 托盘、DWM Acrylic 浮窗、截图选区遮罩、设置窗、`app.manifest`
  - `tests/VeloTrans.Tests` — xUnit 单元测试与 `[Trait("Category", "Integration")]` 集成测试

## 3. 编码与 Win32 规范
- 所有 P/Invoke 结构体必须严格按 x64 对齐；`SendInput` 的 `INPUT` 必须包含完整 union（`Marshal.SizeOf<INPUT>() == 40`）。
- 非托管句柄（GDI `HBITMAP`、DC、JobObject、NVML 库句柄、WASAPI 设备、ONNX 会话）必须通过 `SafeHandle` 或 `IDisposable` 严格释放。
- `llama-server.exe` 纯 CPU 模式**必须**显式传 `-dev none`（而非仅 `-ngl 0`），确保 0 显存占用；子进程创建后必须立即绑定到 `JobObjectGuard`。
- 所有异步流式请求（翻译、TTS）必须支持 `CancellationToken` 抢占，避免并发状态竞争与 UI 线程阻塞。
- 相对资产路径基于 `AppContext.BaseDirectory` 解析，开发态支持向上查找到包含 `runtime/` 的目录。
- 修改 `src/VeloTrans.Engine.Tts/Assets/lexicon-tech-en.txt` 或 `lexicon-syllables-en.txt` 时，必须保持 UTF-8 无 BOM + LF、纯小写字母 key，且仅使用 Kokoro `tokens.txt` 的合法 Misaki IPA 音素（单元测试会自动校验）。

## 4. 提交前自检
```powershell
dotnet build VeloTrans.sln -c Release

# 与 CI 一致的纯单元测试
dotnet test tests/VeloTrans.Tests/VeloTrans.Tests.csproj -c Release --no-build --filter "Category!=Integration"

# 若本机已拉取 runtime/ 资产，可跑全量测试
dotnet test tests/VeloTrans.Tests/VeloTrans.Tests.csproj -c Release --no-build
```

请确保：
1. 编译 **0 警告、0 错误**。
2. 依赖本地模型/二进制的新增测试统一标记 `[Trait("Category", "Integration")]`，保证 CI 绿灯。
3. 提交信息遵循约定式格式（`feat:` / `fix:` / `perf:` / `docs:` / `chore:` 等）。
