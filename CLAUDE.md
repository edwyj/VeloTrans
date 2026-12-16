# VeloTrans 工程开发规范（给 Claude Code）

## 1. 总体原则
- 本项目是面向 Windows 的极轻全离线桌面翻译工具，详细架构与参数见 `docs/DESIGN.md`。
- 严格遵循“极轻、零显存泄漏、无僵尸进程、无冗余依赖”原则：
  - **严禁**引入 WebView2、Electron、CEF、OpenCVSharp 等重型依赖。
  - **严禁**把 GPU/CUDA/Vulkan 上下文初始化在主进程内；LLM 推理必须通过受托管子进程 `llama-server.exe` 运行，TTS 与 OCR 必须纯 CPU 运行。
- 每次只执行 `.claude-tasks/` 中指定的当前批次任务，不要擅自提前写后续批次的复杂功能或改乱已完成模块。

## 2. 目标框架与解决方案结构
- 本机安装的是 **.NET 10 SDK**（没有 .NET 8 Desktop Runtime），因此：
  - Windows / WPF / Win32 / WinRT 相关项目目标框架统一使用：`net10.0-windows10.0.19041.0`
  - 纯跨平台核心库与测试项目可使用：`net10.0`（若测试需要测 Win32/WPF/OCR/TTS，测试项目直接用 `net10.0-windows10.0.19041.0`）
- 所有 `.csproj` 开启 `<Nullable>enable</Nullable>` 与 `<ImplicitUsings>enable</ImplicitUsings>`。
- 解决方案 `VeloTrans.sln` 标准项目划分：
  - `src/VeloTrans.Core` — 配置、路径解析、语种检测、Prompt 模板、段落合并、核心接口（`ILlmEngine`, `ITtsEngine`, `IOcrEngine`）
  - `src/VeloTrans.Win32` — `JobObjectGuard`、`GpuMonitor`(NVML+DXGI)、`GlobalHotkeyManager`、`SelectionCapturer`、`ScreenCaptureHelper`
  - `src/VeloTrans.Engine.Llm` — `LlamaServerManager`、状态机、GPU/CPU 调度、空闲回收、显存礼让、`LlamaSseClient`
  - `src/VeloTrans.Engine.Tts` — `sherpa-onnx` 离线 TTS、分句流式播放、WASAPI 播放、空闲释放
  - `src/VeloTrans.Engine.Ocr` — `RapidOcrNet` 离线 OCR、WinRT OCR 兜底、空闲释放
  - `src/VeloTrans.App` — WPF 托盘、极简单卡片浮窗、截图选区遮罩、设置窗、`app.manifest`
  - `tests/VeloTrans.Tests` — xUnit 单元测试与集成测试

## 3. 编码与 Win32 铁律
- 所有 P/Invoke 结构体必须严格按 x64 对齐，`SendInput` 的 `INPUT` 必须包含完整 union（`Marshal.SizeOf<INPUT>() == 40`），不可省略 `MOUSEINPUT`/`HARDWAREINPUT`。
- 非托管句柄（GDI `HBITMAP`、DC、JobObject、NVML 库句柄、WASAPI 设备、ONNX 会话）必须用 `SafeHandle` 或 `IDisposable` 严格释放。
- `llama-server.exe` 纯 CPU 模式**必须**传 `-dev none`（而非仅 `-ngl 0`），确保 0 显存占用；所有子进程创建后立即绑定到 `JobObjectGuard`。
- 所有异步流式请求（翻译、TTS）必须支持 `CancellationToken` 抢占，避免并发状态竞争与 UI 线程卡死。
- 所有相对资产路径（模型、`llama-server.exe`）必须支持基于 `AppContext.BaseDirectory` 解析，且在开发态（`bin/Debug/...`）支持向上查找到包含 `runtime/` 的目录，保证测试和直接运行都能找到 `runtime/`。

## 4. 交付自检要求
每次任务结束前必须亲自运行：
```powershell
dotnet build VeloTrans.sln
dotnet test VeloTrans.sln --no-build
```
确认编译 0 Error、测试全部通过后再结束输出，并如实列出修改的文件、测试结果与任何未覆盖项。
