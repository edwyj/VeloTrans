<div align="center">

<h1 align="center">
  <img src="docs/assets/logo.png" alt="VeloTrans Logo" width="96" height="96" />
  <br />
  VeloTrans
</h1>

**极轻、完全离线的 Windows 原生桌面翻译工具**

**无独显、纯 CPU 即可实时翻译与朗读** · 轻薄本同样流畅 · 有独显自动加速，闲置零显存。

*Ultra-lightweight, 100% offline Windows desktop translator built with native `.NET 10 + WPF + Win32`.*
*Real-time on CPU alone · Auto GPU boost when idle · Zero idle VRAM · No Electron or WebView2.*

<p>
  <a href="https://github.com/edwyj/VeloTrans/releases"><img src="https://img.shields.io/github/v/release/edwyj/VeloTrans?include_prereleases&label=Release&color=6366f1&style=flat-square" alt="Release" /></a>
  <a href="https://github.com/edwyj/VeloTrans/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/edwyj/VeloTrans/ci.yml?branch=main&label=CI&style=flat-square" alt="CI" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D4?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/Runtime-.NET%2010%20%2B%20WPF-512BD4?style=flat-square" alt="Runtime" />
  <img src="https://img.shields.io/badge/Offline-100%25%20Local-10B981?style=flat-square" alt="100% Offline" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-f59e0b?style=flat-square" alt="License" /></a>
</p>

<p>
  <a href="#界面预览">界面预览</a> ·
  <a href="#核心亮点">核心亮点</a> ·
  <a href="#快速开始">快速开始</a> ·
  <a href="#系统架构">系统架构</a> ·
  <a href="#实测性能">实测性能</a> ·
  <a href="#从源码构建">从源码构建</a>
</p>

</div>

---

VeloTrans 专为替代臃肿、慢响应、依赖云端接口的传统桌面翻译工具而设计，将**本地大模型翻译**、**离线语音朗读**与**截图 OCR** 整合进一个纯原生 Windows 应用。不挑硬件——**普通轻薄本仅靠纯 CPU 即可实时流式翻译与朗读**；配有独显时自动加速，不用即释放显存。

---

## 界面预览

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/assets/preview-dark.png" alt="VeloTrans 深色主题预览（英 → 中）" />
      <br />
      <sub><strong>深色主题</strong> · 英 → 中 · Win11 原生 Acrylic 毛玻璃</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/assets/preview-light.png" alt="VeloTrans 浅色主题预览（日 → 中）" />
      <br />
      <sub><strong>浅色主题</strong> · 日 → 中 · 自动跟随系统深浅色切换</sub>
    </td>
  </tr>
</table>

---

## 核心亮点

- **💻 轻薄本友好：无独显、纯 CPU 即可实时全功能运行**  
  翻译（实测 ~28 tok/s 流式出字，常规短句 1–2 秒完成）、语音朗读与截图 OCR **全部纯 CPU 可用**。没有独显或只有入门核显的轻薄本，一样能断网流畅使用。

- **⚡ 真正轻量，拒绝套壳**  
  基于 Windows 原生 `.NET 10 + WPF` 开发，不塞进浏览器内核（无 Electron / WebView2），安装包约 63 MB，托盘常驻安静省内存。

- **🎮 有独显自动加速，核显自动测速择优，闲置零显存**  
  检测到独显空闲时自动启用 Vulkan 加速，整段译文秒出；仅配备核显的轻薄本首次运行会在空闲时静默实测 CPU 与核显速度并缓存（择优使用，也可在「设置」里随时重测）；空闲自动退出翻译进程，**显存占用彻底归零**。

- **🔊 双档离线语音朗读（高清流式 / 轻量纯 CPU）**  
  - **高清版（Qwen3-TTS 0.6B `Q5_K`，基于 `speech.cpp`）**：真人级中 / 英 / 日自然语音，配独显时约 80 ms 流式开口（~6× 实时）、闲置自动释放显存；内置 9 款音色，中 / 英 / 日可独立选择并一键试听；纯 CPU 下自动整句合成避免卡顿。
  - **轻量纯 CPU 版（Kokoro v1.1 FP32 + Supertonic 3 int8）**：纯 CPU ~3× 实时、不到 1 秒开口，专为无独显轻薄本打造；「模型管理」按硬件自动推荐档位，支持 `0%–200%` 软限幅音量调节与中文数字读音规范化。

- **📷 精准离线截图 OCR 与原生交互**  
  离线多语种文字识别（中 / 英 / 日）精准适配多屏异构缩放与竖屏副屏，支持一键合并断行；Win11 原生毛玻璃质感、无损划词取词（自动还原剪贴板）、外部双击防误触关闭、语种一键互换与可视化快捷键录制。

- **📦 开箱即用，严守离线边界**  
  提供免管理员权限的中英文安装向导（内置运行库，纯净 Windows 直接可用）与绿色便携版；图形化模型管理支持主站不通自动切换国内镜像与断点续传；新版本检测默认关闭，**不开启绝不发起任何外网请求**。

---

## 快速开始

### 普通用户：安装版（推荐）

1. 前往 [GitHub Releases](https://github.com/edwyj/VeloTrans/releases) 下载 **`VeloTrans-Setup-x.y.z-x64.exe`**。
2. 双击安装（自动跟随系统语言显示**简体中文 / English**，无需管理员权限，默认安装至 `%LocalAppData%\Programs\VeloTrans`）。
3. 首次启动会自动弹出 **模型管理** 引导窗口，点击 **「一键下载全部」** 即可完成全部本地组件配置：
   - 根据本机是否具备独显，自动推荐下载 **高清版 TTS（Qwen3-TTS 0.6B，~895 MB）** 或 **轻量纯 CPU 版 TTS（Kokoro + Supertonic 3，~530 MB）**，双档也可按需并存。
   - 默认启用 **自动故障转移**：优先官方源（Hugging Face / GitHub），连接失败或超时自动切换至 **ModelScope / HF-Mirror / gh-proxy.com**，支持 `.part` 断点续传并实时显示当前下载域名与速度。
   - 安装版将配置与模型独立存放于 `%LocalAppData%\VeloTrans\`，**覆盖升级保留配置与模型**，卸载时可选择是否保留。

> [!TIP]
> **需要绿色便携版？** 下载 `VeloTrans-x.y.z-win-x64-portable.zip` 解压即用（内含 `portable.flag`），配置与模型均保存在程序同目录，方便随 U 盘迁移。

---

## 系统架构

<div align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/architecture-dark.svg" />
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/architecture-light.svg" />
    <img src="docs/assets/architecture-light.svg" alt="VeloTrans 系统架构图" width="100%" />
  </picture>
</div>

---

## 实测性能

测试环境：Windows 11，Intel Core i7-14650HX（24 线程），NVIDIA RTX 5060 Laptop 8 GB。

| 场景 / 指标 | 使用体感（普通用户） | 实测数据（开发者参考） | 技术说明 |
| :--- | :--- | :---: | :--- |
| **纯 CPU 翻译（轻薄本 / 无独显 / 显卡繁忙）** | **无需独显**，常规短句约 1–2 秒翻完，边翻边出字 | **~28.3 tok/s**（0 显存） | 纯 CPU `-dev none`，热态滞回 + 60s 冷却防反复切换 |
| **首次翻译（GPU 冷启动）** | 配独显时，打开后第一句约 **1.4 秒** | **1,443 ms** | 独显 `-dev Vulkan0 --no-warmup`（优化前 4,850 ms，提速 **3.4×**） |
| **日常连续翻译（GPU 热态）** | 约 **0.05 秒**开始蹦字，整段秒出 | 首字 **~52 ms** · **130.4 tok/s**（Prompt **827 tok/s**） | `GGML_VK_DISABLE_HOST_VISIBLE_VIDMEM=1` 防 WDDM 换出，SSE 流式输出 |
| **玩游戏 / 闲置显存占用** | 完全不抢显卡资源 | **0 MB VRAM** | 子进程绑定 `JobObject`，空闲 15 分钟或低显存自动彻底退出 |
| **离线语音朗读（高清版，独显 Vulkan）** | 约 **0.1 秒**流式开口，真人级中 / 英 / 日语音 | 首包 **~80–130 ms** · RTF **0.16–0.19**（~6× 实时，闲置 0 显存） | `speech.exe` + Qwen3-TTS 0.6B `Q5_K`，9 音色可选与试听，纯 CPU 下自动切换整句合成防卡顿 |
| **离线语音朗读（轻量纯 CPU 版，中 / 英）** | 点下不到 **1 秒**开口，长段边生成边播 | 短句 **783 ms**（RTF **0.34**）· 长句 **2,826 ms**（RTF **0.39**） | Kokoro v1.1 FP32（24 kHz，纯 CPU），`SplitForStreaming` 首子句抢先出声，支持 0%–200% 软限幅音量 |
| **后台常驻内存占用** | 轻巧省内存，无浏览器内核 | **~69 MB** Private / **~122 MB** WS（预热 TTS 后 ~628 MB，0 显存） | 纯 `.NET 10 + WPF`，无 WebView2 / Electron |

---

## 默认快捷键

可在托盘 → **设置** 中可视化录制修改（支持冲突检测并持久化至 `config.json`）：

| 功能 | 默认快捷键 |
| :--- | :---: |
| 划词翻译 | `Alt + D` |
| 独立输入弹窗 | `Alt + Space` |
| 截图 OCR 翻译 | `Alt + S` |
| 关闭弹窗 / 取消截图 | `Esc` 或连续点击外部 2 次（未置顶） |

---

## 从源码构建

**环境要求**：Windows 10 2004 (19041) / Windows 11 x64，**.NET 10 SDK**（编译安装包需额外安装 **Inno Setup 6**）。

```powershell
# 1. 下载离线运行时与模型（可选；也可启动后在图形界面下载）
#    -Mirror 支持 auto（默认，自动切镜像）/ huggingface / modelscope
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1
# 仅下载指定模块（tts 为高清版 Qwen3-TTS，tts-light 为轻量纯 CPU 版）：
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only llm -Mirror auto

# 2. Release 编译
dotnet build VeloTrans.sln -c Release

# 3. 运行纯单元测试（与 GitHub Actions CI 一致，无需本地模型）
dotnet test tests/VeloTrans.Tests/VeloTrans.Tests.csproj -c Release --no-build --filter "Category!=Integration"

# 4. 打包发行产物（自动打包 x64 VC++ 运行库，生成安装包与便携压缩包）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-release.ps1 -CreatePortableZip
```

构建产物位于 `dist/`：
- `VeloTrans-Setup-<version>-x64.exe` — Windows 安装程序（Inno Setup，暂存目录编译）
- `VeloTrans-<version>-win-x64-portable.zip` — 轻量便携压缩包（自包含 `.NET 10` 运行时）
- `VeloTrans-win-x64-lite/` 与 `VeloTrans-win-x64-full/` — 便携目录（重打包自动保留已有 `config.json`）

<details>
<summary><strong>配置说明（<code>config.json</code>）</strong></summary>

<br />

模板见 [config.example.json](config.example.json)，所有常用选项均可在设置窗修改：

- **`hotkeys`**：`selectionTranslate` / `inputPopup` / `screenshotOcr`
- **`llm`**：`deviceMode`（`Auto` / `CpuOnly`）、`minFreeVramMb`（默认 `2048`）、`yieldVramThresholdMb`（默认 `1024`）、`maxGpuUtilPercent`（默认 `85`）、`idleTimeoutSeconds`（默认 `900`）及采样参数
- **`tts`**：`engine`（`Auto` / `Qwen3` / `Lightweight` / `Kokoro` / `Matcha` / `Supertonic3`）、`qwenServerPath`、`qwenModelPath`、`chineseVoice`（默认 `serena`）、`englishVoice`（默认 `aiden`）、`japaneseVoice`（默认 `ono_anna`）、`modelDir`、`japaneseModelDir`、`speed`、`volume`（`0.0 ~ 2.0`，默认 `1.0`）、`idleTimeoutSeconds`（默认 `900`）
- **`ocr`**：`engine`（`RapidOcr` / `WinRt`）、`autoMergeLines`、`idleTimeoutSeconds`（默认 `300`）
- **`ui`**：`theme`（`System` / `Light` / `Dark`）、`startWithWindows`、`alwaysOnTop`、`popupWidth`、`popupOutputMaxHeight`、`collapseSource`、`autoCheckUpdates`（默认 `false`，保持纯离线）

</details>

<details>
<summary><strong>项目目录结构</strong></summary>

<br />

```text
VeloTrans/
├── .github/workflows/
│   ├── ci.yml                      # GitHub Actions CI（构建 + 纯单元测试）
│   └── release.yml                 # Tag 自动构建并发布 Setup.exe + portable.zip
├── docs/
│   ├── DESIGN.md                   # 架构与详细设计文档 (v1.2)
│   └── assets/                     # Logo、深浅色界面预览、双主题 SVG 架构图
├── installer/
│   ├── VeloTrans.iss               # Inno Setup 6 安装脚本（简中/英文自动跟随）
│   ├── installed.flag              # 安装模式标记
│   └── Languages/ChineseSimplified.isl
├── runtime/                        # 本地离线二进制与模型目录（不入 Git）
├── scripts/
│   ├── fetch-runtime.ps1           # 一键下载 llama.cpp / LLM / TTS / OCR 资产
│   └── build-release.ps1           # 打包 Lite / Full / Zip / Setup 安装包
├── src/
│   ├── VeloTrans.Core/             # 配置、双模式路径、语种检测、Prompt、段落合并
│   ├── VeloTrans.Win32/            # JobObject、NVML+DXGI 监测、热键、取词、GDI 截图
│   ├── VeloTrans.Engine.Llm/       # llama-server 生命周期、独显绑定、SSE 客户端
│   ├── VeloTrans.Engine.Tts/       # Qwen3-TTS / Kokoro / Supertonic / 中文数字规范化 / WASAPI
│   ├── VeloTrans.Engine.Ocr/       # RapidOcrNet (PP-OCRv6)、WinRT 兜底
│   └── VeloTrans.App/              # WPF 托盘、Acrylic 浮窗、模型管理、更新窗、设置窗
├── tests/VeloTrans.Tests/          # xUnit 单元测试与本地模型集成测试
├── config.example.json
├── CONTRIBUTING.md
├── THIRD_PARTY_NOTICES.md
└── LICENSE
```

</details>

---

## 贡献与协议

欢迎提交 Issue 与 Pull Request，参与前请阅读 [CONTRIBUTING.md](CONTRIBUTING.md) 与 [设计文档](docs/DESIGN.md)。

- 代码协议：[MIT License](LICENSE)
- 第三方组件与模型协议：[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
