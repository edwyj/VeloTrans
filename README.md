<div align="center">

<img src="docs/assets/logo.png" alt="VeloTrans Logo" width="96" height="96" />

# VeloTrans

**面向 Windows 的极轻、100% 离线、不抢显存的原生桌面翻译工具**

*Ultra-lightweight, 100% offline Windows desktop translator built with native `.NET 10 + WPF + Win32`.*
*No WebView2 · No Electron · No OpenCV · Zero idle VRAM.*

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

VeloTrans 专为解决传统桌面翻译软件「**UI 过重、响应慢、划词 Bug 多、本地模型需手动启停、在线 TTS 频繁断连**」等痛点而设计。它将 **本地大模型翻译（LLM）+ 离线多语种朗读（TTS）+ 离线截图识别（OCR）** 全部收敛到纯原生桌面应用内，做到开箱即用、零网络依赖、空闲显存归零。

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

<table>
  <tr>
    <td width="50%" valign="top">
      <strong>⚡ 纯原生极轻架构</strong><br />
      基于 <code>.NET 10 + WPF + Win32</code>，不引入 WebView2、Electron、CEF 或 OpenCV。未预热托盘常驻内存仅 <strong>~69 MB Private</strong>。
    </td>
    <td width="50%" valign="top">
      <strong>🎮 GPU / CPU 智能调度与 0 显存残留</strong><br />
      启动前通过 <strong>NVML + DXGI</strong> 探测显存与利用率（&lt; 2 ms）：空闲时绑定独显 Vulkan（<code>-dev Vulkan0 --no-warmup</code>），繁忙或无独显自动切纯 CPU（<code>-dev none</code>）；空闲超时或低显存时彻底退出子进程归还显存。
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>🔊 高质量离线多语种 TTS（纯 CPU）</strong><br />
      中/英文默认 <strong>Kokoro v1.1 FP32</strong>（24 kHz，RTF ≈ 0.34–0.39），日文采用 <strong>Supertonic 3 int8</strong>。配合首句短切、后台预热与 WASAPI 静音预热/尾部排空防吞字，内置 481 条技术词典 + 1,931 条音节表解决 <code>C#</code> / <code>RTX5060</code> / <code>Martel</code> 等 OOV 读音。
    </td>
    <td width="50%" valign="top">
      <strong>📷 离线 OCR 与多屏异构 DPI 截图</strong><br />
      默认 <strong>RapidOcrNet + PP-OCRv6</strong>（中/英/日，纯 CPU），可选 <code>Windows.Media.Ocr</code> 兜底。纯 Win32 GDI <code>PerMonitorV2</code> 遮罩精准适配多屏与负坐标竖屏副屏，内置智能换行合并。
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>🪟 细腻的桌面交互体验</strong><br />
      Win11 22H2+ DWM 原生 Acrylic 毛玻璃与系统圆角；40 字节对齐 <code>SendInput</code> 无损划词取词（还原原剪贴板）；外部双击关闭防误触；语种一键互换（<code>⇄</code>）、锚点无抖动缩放、双击右下角恢复自适应高度、可视化热键录制与冲突校验。
    </td>
    <td width="50%" valign="top">
      <strong>📦 开箱即用的安装包与便携模式</strong><br />
      支持 <strong>简体中文 / English 自动跟随系统语言</strong> 的无管理员权限安装向导，内置 x64 VC++ 运行库（纯净 Windows 无需额外安装）。图形化模型管理窗支持<strong>主站不通自动切换国内镜像</strong>与断点续传，覆盖升级不丢配置和模型。
    </td>
  </tr>
</table>

---

## 快速开始

### 普通用户：安装版（推荐）

1. 前往 [GitHub Releases](https://github.com/edwyj/VeloTrans/releases) 下载 **`VeloTrans-Setup-x.y.z-x64.exe`**。
2. 双击安装（自动跟随系统语言显示**简体中文 / English**，无需管理员权限，默认安装至 `%LocalAppData%\Programs\VeloTrans`）。
3. 首次启动会自动弹出 **离线模型管理** 引导窗口，点击 **「一键下载全部缺失」** 即可完成全部本地组件配置：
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

测试环境：双显卡笔记本（RTX 5060 Laptop 8 GB + Intel 核显），Windows 11，24 逻辑线程。

| 指标 | 实测数据 | 说明 |
| :--- | :---: | :--- |
| **LLM GPU 冷启动 + 首条翻译** | **1,443 ms** | 独显 `-dev Vulkan0 --no-warmup`（优化前 4,850 ms，提速 **3.4×**） |
| **LLM GPU 热态首字** | **~52 ms** | SSE 流式实时输出 |
| **空闲显存占用** | **0 MB** | 子进程绑定 `JobObject`，空闲 900s 或显存不足自动退出 |
| **Kokoro v1.1 FP32 短句合成** | **783 ms**（RTF **0.34**） | 中文 11 字，x86 CPU 8 线程（比 int8 快 2.3–3×） |
| **Kokoro v1.1 FP32 长句合成** | **2,826 ms**（RTF **0.39**） | 中文 34 字；配合 `SplitForStreaming` 首子句提前出声 |
| **未预热托盘空闲内存** | **~122 MB** WS / **~69 MB** Private | 2s 后后台预热 Kokoro FP32 约 628 MB（0 显存） |

---

## 默认快捷键

可在托盘 → **设置…** 中可视化录制修改（支持冲突检测并持久化至 `config.json`）：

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
# 仅下载指定模块：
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
- **`tts`**：`engine`（`Auto` / `Kokoro` / `Matcha` / `Supertonic3`）、`modelDir`、`japaneseModelDir`、`speakerId`、`speed`、`idleTimeoutSeconds`（默认 `900`）
- **`ocr`**：`engine`（`RapidOcr` / `WinRt`）、`autoMergeLines`、`idleTimeoutSeconds`（默认 `300`）
- **`ui`**：`theme`（`System` / `Light` / `Dark`）、`startWithWindows`、`alwaysOnTop`、`popupWidth`、`popupOutputMaxHeight`、`collapseSource`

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
│   ├── VeloTrans.Engine.Tts/       # Kokoro/Supertonic/Matcha、WASAPI 预热、OOV 音节表
│   ├── VeloTrans.Engine.Ocr/       # RapidOcrNet (PP-OCRv6)、WinRT 兜底
│   └── VeloTrans.App/              # WPF 托盘、Acrylic 浮窗、模型管理窗、设置窗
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
