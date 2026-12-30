# VeloTrans

> Ultra-lightweight, 100% offline, green & portable Windows desktop translator built with native `.NET 10 + WPF + Win32` (no WebView2, no Electron, no OpenCV).

面向 Windows 的**极轻、100% 离线、绿色便携、不抢显存**的桌面翻译工具。

针对传统桌面翻译软件 UI 过重、响应慢、划词交互 Bug、本地模型需手动启停、在线 TTS 频繁断连等痛点，VeloTrans 将翻译、OCR、TTS 三大推理管线全部收敛到纯原生桌面应用内，做到开箱即用、零网络依赖、空闲显存归零。

---

## 核心特性

- **纯原生极轻架构**：基于 `.NET 10`（`net10.0-windows10.0.19041.0`）+ WPF + Win32 P/Invoke，不引入 WebView2 / Electron / CEF / OpenCV。
- **GPU / CPU 自动调度与显存零泄漏**：
  - LLM 推理运行在独立的 `llama-server.exe` 子进程中（绑定 Windows **Job Object** `KILL_ON_JOB_CLOSE`，主进程退出/崩溃绝不残留僵尸进程）。
  - 启动前通过 **NVML + DXGI** 实时探测显存与 GPU 利用率（< 2 ms）：空闲且显存充足时绑定独显 Vulkan（`-dev Vulkan0 --no-warmup`），否则显式传 `-dev none` 纯 CPU 运行（0 显存）。
  - 支持空闲超时回收（默认 `900s`）与低显存主动礼让（`< 1024 MB` 自动退出归还显存）。
- **高质量离线多语种 TTS（纯 CPU，0 显存）**：
  - 中/英文：默认 **Kokoro v1.1 FP32**（24 kHz，103 音色，8 线程，实测 x86 CPU **RTF ≈ 0.34–0.39**，无 int8 量化底噪）。
  - 日文：**Supertonic 3 int8**（44.1 kHz，原生 `ja`，`NumSteps = 5`）。
  - 流式首句短切（`SplitForStreaming`）+ 启动 2 秒后后台预热 + **WASAPI 并行静音预热 / 280 ms 前导静音 / 150 ms 尾部排空**，避免声卡/蓝牙冷唤醒吞首字与切尾音。
  - **三层英文 OOV（未登录词）兜底**：内置 481 条高频技术词/缩写词典 + 1,931 条 `qq` 前缀音节音素表 + 动态 `EnglishOovPreprocessor`（符号词 `C#`/`C++`/`.NET`、纯英文数字读法展开、驼峰/字母数字拆分、专有名词如 `Martel` / `Lumina` / `Zelda` 音节级读音猜测）。
- **离线多语种 OCR 与异构 DPI 截图**：
  - 默认 **RapidOcrNet + PP-OCRv6**（中/英/日，ONNX 纯 CPU），可选 `Windows.Media.Ocr` 兜底。
  - 纯 Win32 GDI `PerMonitorV2` 截图选区遮罩，支持异构 DPI 多屏与负坐标竖屏副屏精准物理像素定位，内置智能换行合并（英文补空格、中日无缝拼接）。
- **Win11 原生毛玻璃弹窗与流畅交互**：
  - Win11 22H2+ DWM 原生 Acrylic 毛玻璃 + 系统圆角（Win10 自动回退纯色卡片），跟随系统深/浅色主题。
  - 划词无损取词（等待修饰键释放 + 40 字节对齐 `SendInput` + 剪贴板序列号轮询 + 原剪贴板无损还原）。
  - 按需挂载 `WH_MOUSE_LL` 实现**外部双击关闭**（防误触）；划词与 OCR 弹窗默认不强制全选原文，仅独立输入呼出保留全选。
  - 语种一键互换（`⇄`）、可拖拽调整宽高、折叠原文单行预览条、可视化热键录入与冲突校验、开机自启、便携 `config.json`。

---

## 系统架构

```mermaid
flowchart TB
    Hotkey["全局热键 (划词 / 输入弹窗 / 截图 OCR)"] --> App

    subgraph App["VeloTrans.App.exe (.NET 10 + WPF + Win32)"]
        Win32["VeloTrans.Win32<br/>JobObject / NVML+DXGI / Hotkey / GDI 截图 / 无损取词"]
        UI["极简浮窗 (DWM Acrylic) / 截图遮罩 / 设置窗 / 托盘"]
        Core["VeloTrans.Core<br/>配置 / 路径解析 / 语种检测 / Prompt 模板 / 段落合并"]
        TTS["VeloTrans.Engine.Tts (纯 CPU)<br/>Kokoro v1.1 FP32 + Supertonic 3 + OOV 兜底 + WASAPI"]
        OCR["VeloTrans.Engine.Ocr (纯 CPU)<br/>RapidOcrNet (PP-OCRv6) + WinRT 兜底"]
        LLM["VeloTrans.Engine.Llm<br/>GPU/CPU 调度 / Vulkan 独显绑定 / SSE 流式客户端"]
    end

    LLM -->|"JobObject 托管 + 127.0.0.1 随机端口 SSE"| Server["llama-server.exe (Vulkan 后端)<br/>Hy-MT3-1.8B-Q4_K_M.gguf"]
```

---

## 实测性能参考

测试环境：双显卡笔记本（RTX 5060 Laptop 8 GB + Intel 核显），Windows 11，24 逻辑线程。

| 指标 | 实测数据 | 说明 |
| :--- | :--- | :--- |
| **LLM GPU 冷启动 + 首条翻译** | **1,443 ms**（优化前 4,850 ms） | 独显 `-dev Vulkan0 --no-warmup` + 30 ms 健康轮询（提速 **3.4×**） |
| **LLM GPU 热态首字** | **~52 ms** | SSE 流式实时输出 |
| **空闲显存占用** | **0 MB** | 子进程按需拉起，空闲/礼让时彻底退出进程 |
| **Kokoro v1.1 FP32 短句合成** | **783 ms**（RTF **0.34**） | 中文 11 字，x86 CPU 8 线程（比 int8 快 2.3–3×） |
| **Kokoro v1.1 FP32 长句合成** | **2,826 ms**（RTF **0.39**） | 中文 34 字；配合 `SplitForStreaming` 首子句提前出声 |
| **未预热托盘空闲内存** | **~122 MB** WorkingSet / **~69 MB** Private | 2s 后预热 Kokoro FP32 约 628 MB（0 显存） |

---

## 默认快捷键

可在托盘 → **设置…** 中可视化录制自定义快捷键（支持冲突检测与持久化至 `config.json`）：

| 功能 | 默认快捷键 |
| :--- | :--- |
| 划词翻译 | `Alt+D` |
| 独立输入弹窗 | `Alt+Space` |
| 截图 OCR 翻译 | `Alt+S` |
| 关闭弹窗 / 取消截图 | `Esc` 或连续点击弹窗外部 2 次（未置顶） |

---

## 快速开始

### 方式一：普通用户安装版（推荐）
1. 前往 [GitHub Releases](https://github.com/edwyj/VeloTrans/releases) 下载 **`VeloTrans-Setup-x.y.z-x64.exe`**（默认无需管理员权限，安装至 `%LocalAppData%\Programs\VeloTrans`）。
2. 双击安装，自动创建开始菜单与桌面快捷方式（可选开机自启）。
3. 首次启动若未检测到离线模型，会自动弹出**图形化引导窗口**：支持切换 **Hugging Face / ModelScope（国内加速）**、断点续传、一键下载全部缺失组件（LLM / TTS / OCR）。
   - 安装版将配置与离线模型保存在 `%LocalAppData%\VeloTrans\`，覆盖升级不丢配置、不重下模型；卸载时可选择是否保留。
   - 若需绿色便携模式，下载 `VeloTrans-x.y.z-win-x64-portable.zip` 解压即可（内含 `portable.flag`，配置与模型均存放在程序同目录）。

### 方式二：从源码构建

#### 1. 环境要求
- Windows 10 2004 (19041) / Windows 11 x64
- 从源码构建需安装 **.NET 10 SDK**（如需编译安装包需 Inno Setup 6）

#### 2. 下载离线运行时与模型
克隆仓库后可直接启动应用在图形界面下载，或运行一键拉取脚本到 `runtime/`：

```powershell
# 全部下载（默认 Hugging Face）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1

# 仅下载指定模块
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only llm
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only tts
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only ocr

# 国内网络可切换 ModelScope 镜像（针对 Hy-MT3 LLM）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only llm -Mirror modelscope
```

详见 [runtime/README.md](runtime/README.md)。

#### 3. 编译与运行测试

```powershell
# Release 编译
dotnet build VeloTrans.sln -c Release

# 运行无需本地模型的纯单元测试（与 GitHub Actions CI 一致）
dotnet test tests/VeloTrans.Tests/VeloTrans.Tests.csproj -c Release --no-build --filter "Category!=Integration"

# 资产齐备后运行全量测试（含真实 LLM / TTS / OCR 集成测试）
dotnet test tests/VeloTrans.Tests/VeloTrans.Tests.csproj -c Release --no-build
```

#### 4. 打包安装包与便携版

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-release.ps1 -CreatePortableZip
```

输出位于 `dist/`：
- `dist/VeloTrans-Setup-0.1.0-x64.exe`：标准 Windows 安装程序（Inno Setup）。
- `dist/VeloTrans-0.1.0-win-x64-portable.zip`：轻量便携压缩包（自包含 .NET 10 运行时）。
- `dist/VeloTrans-win-x64-lite` / `dist/VeloTrans-win-x64-full`：便携目录（重打包会自动保留已有 `config.json`）。

---

## 配置说明（`config.json`）

程序首次运行会在可执行文件同目录读取 `config.json`（模板见 [config.example.json](config.example.json)），所有修改也可通过设置界面完成：

- `hotkeys`：`selectionTranslate` / `inputPopup` / `screenshotOcr`
- `llm`：`deviceMode`（`Auto` / `CpuOnly`）、`minFreeVramMb`（默认 `2048`）、`yieldVramThresholdMb`（默认 `1024`）、`maxGpuUtilPercent`（默认 `85`）、`idleTimeoutSeconds`（默认 `900`）及采样参数
- `tts`：`engine`（`Auto` / `Kokoro` / `Matcha` / `Supertonic3`）、`modelDir`、`japaneseModelDir`、`speakerId`、`speed`、`idleTimeoutSeconds`（默认 `900`）
- `ocr`：`engine`（`RapidOcr` / `WinRt`）、`autoMergeLines`、`idleTimeoutSeconds`（默认 `300`）
- `ui`：`theme`（`System` / `Light` / `Dark`）、`startWithWindows`、`alwaysOnTop`、`popupWidth`、`popupOutputMaxHeight`、`collapseSource`

---

## 项目结构

```text
VeloTrans/
├── .github/workflows/ci.yml      # GitHub Actions CI (build + unit tests)
├── docs/DESIGN.md                # 架构与详细设计文档 (v1.2)
├── runtime/                      # 本地离线二进制与模型目录（不入 Git）
├── scripts/
│   ├── fetch-runtime.ps1         # 一键下载 llama.cpp / LLM / TTS / OCR 资产
│   └── build-release.ps1         # 打包 Lite / Full 便携发行版
├── src/
│   ├── VeloTrans.Core/           # 配置、路径解析、语种检测、Prompt、段落合并与接口
│   ├── VeloTrans.Win32/          # JobObject、NVML+DXGI 监测、全局热键、无损取词、GDI 截图
│   ├── VeloTrans.Engine.Llm/     # llama-server 生命周期、独显选择、SSE 流式客户端
│   ├── VeloTrans.Engine.Tts/     # Kokoro/Supertonic/Matcha、WASAPI 预热、OOV 与音节表
│   ├── VeloTrans.Engine.Ocr/     # RapidOcrNet (PP-OCRv6)、WinRT 兜底
│   └── VeloTrans.App/            # WPF 托盘、Acrylic 浮窗、截图遮罩、设置窗
├── tests/VeloTrans.Tests/        # xUnit 单元测试与本地模型集成测试
├── config.example.json
├── CONTRIBUTING.md
├── THIRD_PARTY_NOTICES.md
└── LICENSE
```

---

## 贡献与协议

欢迎提交 Issue 与 Pull Request，参与前请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。

- 代码协议：[MIT License](LICENSE)
- 第三方组件与模型协议：见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
