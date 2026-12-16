# VeloTrans 开发设计文档（v1.1 定稿版）

## 1. 产品定位与量化目标

解决传统开源桌面翻译软件 UI 过重、响应慢、划词交互 Bug、本地模型需手动启停、在线 TTS 经常断连等痛点，打造一款**开箱即用、100% 离线、绿色便携、不抢显存**的 Windows 极轻桌面翻译工具。

| 指标 | 目标值 | 核心手段 |
| :--- | :--- | :--- |
| **托盘空闲内存** | **< 40 MB** | .NET 10 (`net10.0-windows10.0.19041.0`) + 原生 WPF/Win32（无 WebView2），推理引擎按需加载、空闲释放 |
| **空闲显存占用** | **0 MB** | `llama-server.exe` 独立子进程按需拉起，空闲或显存紧张时彻底退出进程归还全部显存 |
| **窗口呼出延迟** | **< 30 ms** | 浮窗常驻隐藏预热，呼出仅更新坐标与显示 |
| **划词取词耗时** | **< 60 ms** | 修饰键释放等待 + `SendInput` + 剪贴板序列号轮询 + 原剪贴板无损还原 |
| **翻译首字延迟** | GPU 热态 **< 150 ms** / CPU 热态 **< 300 ms** | Vulkan/CPU 后端 + `/v1/chat/completions` SSE 流式输出 |
| **离线完整性** | **0 网络请求** | 翻译（Hy-MT）、OCR（RapidOCR）、TTS（sherpa-onnx）全部本地执行 |

---

## 2. 技术栈与离线资产清单

| 模块 | 选型 | 预计体积 | 运行设备 |
| :--- | :--- | :--- | :--- |
| **客户端壳与 UI** | C# (`.NET 10`, `net10.0-windows10.0.19041.0`) + 原生 WPF / Win32 | ~15 MB（框架依赖） / ~65 MB（自包含） | CPU |
| **翻译推理引擎** | `llama-server.exe`（**Vulkan 后端**） | ~15–20 MB（含最小 DLL 集） | GPU 优先 / CPU 自动降级 |
| **翻译模型** | `Hy-MT3-1.8B-Q4_K_M.gguf` | ~1.1 GB | 同上 |
| **离线 TTS** | `sherpa-onnx` + **`supertonic-3-tts-int8`**（单模型覆盖中/英/日；通过 `ITtsEngine` 抽象可替换） | ~135 MB | 纯 CPU（不占显存） |
| **离线 OCR** | `RapidOcrNet`（ONNX + SkiaSharp）+ PP-OCR 多语言模型（中/英/日）；可选 `Windows.Media.Ocr` 兜底 | ~25–30 MB | 纯 CPU（不占显存） |
| **音频播放** | `NAudio`（WASAPI 内存流直出，不写临时 WAV） | < 1 MB | CPU |

---

## 3. 系统总体架构与进程隔离

```text
全局热键触发（划词 / 输入弹窗 / 截图OCR）
   │
   ▼
主进程 VeloTrans.App.exe (.NET 10 + WPF/Win32，托盘常驻 <40MB)
   ├── Win32 适配层：全局热键 / 无损取词 / 多屏 PerMonitorV2 截图 / JobObject / NVML+DXGI 探测
   ├── 极简浮窗与设置：单卡片流式展示 / 可视化快捷键录入 / 置顶与失焦隐藏 / 深浅色主题
   ├── 翻译调度核心：语种检测 / HY-MT Prompt 拼装 / GPU-CPU 自动决策 / 空闲回收 / 显存礼让
   ├── 离线 OCR（纯 CPU 懒加载）：RapidOcrNet + 段落合并后处理 / WinRT OCR 兜底
   └── 离线 TTS（纯 CPU 懒加载）：sherpa-onnx Supertonic 3 + 按句流式合成 + WASAPI 播放
   │
   │ (Windows JobObject KILL_ON_JOB_CLOSE + 127.0.0.1 随机空闲端口 SSE)
   ▼
受托管子进程 llama-server.exe (Vulkan 后端)
   └── 模型：Hy-MT3-1.8B-Q4_K_M.gguf
   └── GPU 模式：--n-gpu-layers 99
   └── CPU 模式：-dev none -t <N> -tb <N>
```

**关键隔离原则**：
1. **`llama-server.exe` 绑定 Windows Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）**：主进程无论正常退出还是意外崩溃，系统自动清理子进程，绝不残留僵尸进程霸占显存。
2. **显存完全归零**：GPU 上下文处于独立子进程内，退出子进程即可 100% 归还显存。**纯 CPU 模式必须显式传递 `-dev none`**，彻底跳过 Vulkan/GPU 设备初始化。
3. **三大推理模块均采用懒加载 + 空闲释放**：冷启动只起极轻托盘进程，不加载模型权重。

---

## 4. 核心模块详细设计

### 4.1 翻译引擎调度与 GPU/CPU 动态切换

#### 生命周期状态机
`Stopped` →（收到翻译请求）→ `Starting` → `Warm(GPU | CPU)` →（空闲超时或显存礼让）→ `Stopped`

#### 启动前 GPU / CPU 决策（< 2 ms）
1. **显存与负载探测**：
   - NVIDIA 显卡优先 P/Invoke `nvml.dll` 查询剩余显存与 GPU 利用率；
   - 无 NVML（如 AMD/Intel 核显或独显）时回退 DXGI `IDXGIAdapter3::QueryVideoMemoryInfo` 查询可用显存预算；
   - 探测失败则安全降级为 CPU。
2. **判定规则（阈值可配置）**：
   - `DeviceMode == Auto` 且 `可用显存 >= minFreeVramMb`（默认 `2048 MB`）且 `GPU 利用率 < maxGpuUtilPercent`（默认 `85%`）→ **GPU 模式**（`--n-gpu-layers 99`）。
   - 否则 → **CPU 模式**（`-dev none -t <N> -tb <N>`，`N` 默认取物理核心数 75% 且上限 8）。
3. **容错自愈**：
   - GPU 模式启动超时、异常退出或推理中 OOM 失败 → 自动降级为 CPU 模式重启并重试当前请求。
4. **空闲回收与主动显存礼让**：
   - **空闲回收**：默认 5 分钟（`300s`）无翻译请求自动停止 `llama-server.exe`。
   - **主动显存礼让**：处于 `Warm(GPU)` 且当前无活跃请求时，每 10 秒低频检测一次剩余显存；若外部程序将剩余显存压低至 `< yieldVramThresholdMb`（默认 `1024 MB`），立即主动关闭子进程归还显存。
   - **手动干预**：浮窗角标显示 `GPU` / `CPU` / `待机`，托盘菜单支持切换「自动 / 强制 CPU / 立即释放显存」。

---

### 4.2 Hy-MT3-1.8B-Q4_K_M 翻译管线与参数规范

- **服务端启动基础参数**：
  - `-m <modelPath> -c 4096 -np 1 --no-webui --host 127.0.0.1 --port <random_free_port>`
  - GPU 模式追加：`--n-gpu-layers 99`
  - CPU 模式追加：`-dev none -t <threads> -tb <threads>`
- **`/v1/chat/completions` 请求采样参数（官方/实测参数）**：
  - `stream`: `true`
  - `temperature`: `0.7`
  - `top_p`: `0.6`
  - `top_k`: `20`
  - `min_p`: `0.0`
  - `repeat_penalty`: `1.05`
  - `max_tokens`: 按原文字符数动态估算上限 `Math.Clamp(sourceText.Length * 3, 256, 2048)`，防止小模型偶发复读死循环。
  - **无 System Prompt**，仅发送单条 `role: "user"` 消息走 `/v1/chat/completions` 流式接口，由 `llama-server` 自动套用 `Hy-MT3-1.8B-Q4_K_M.gguf` 内嵌的 Hunyuan 聊天模板（`<｜hy_begin▁of▁sentence｜><｜hy_User｜>...<｜hy_Assistant｜>`）。
- **Prompt 模板**：
  - 涉及中文（中↔英、中↔日）：
    ```text
    将以下文本翻译为{目标语言}，注意只需要输出翻译后的结果，不要额外解释：
    {source_text}
    ```
    其中 `{目标语言}` 使用中文名称（如 `中文`、`英文`、`日文`）。
  - 非中文对（英↔日）：
    ```text
    Translate the following segment into {TargetLanguage}, without additional explanation.
    {source_text}
    ```
    其中 `{TargetLanguage}` 使用英文名称（如 `English`、`Japanese`）。
- **本地语种检测（< 1 ms）**：
  - 含平假名/片假名 → 日语（默认目标：中文）；
  - 含 CJK 汉字且无假名 → 中文（默认目标：英文，弹窗可一键切日语）；
  - 其余文本 → 英文（默认目标：中文）。
- **请求抢占**：新翻译请求到来时通过 `CancellationToken` 立即取消前序未完成的 SSE 流。

---

### 4.3 离线轻量 TTS 模块（中 / 英 / 日统一）

- **引擎实现**：基于 `sherpa-onnx` C# 绑定加载 `supertonic-3-tts-int8`（纯 CPU，`NumThreads = 4`，不占显存），单模型原生覆盖中/英/日三语。
- **接口抽象**：`ITtsEngine` 解耦上层调用，支持未来平滑扩展或替换音色模型。
- **按句流式合成与即时打断**：
  - 按中/英/日句末标点与换行切分短句；
  - 第一句合成完立即送入 `NAudio` `WasapiOut` 内存流播放，后台管线继续合成后续句子；
  - 再次点击朗读、关闭窗口或发起新朗读 → 毫秒级停止 WASAPI 播放并取消未合成队列。
- **内存回收**：懒加载；连续空闲 5 分钟自动释放底层 ONNX 资源。

---

### 4.4 截图 OCR 模块（中 / 英 / 日）

- **多屏 HiDPI 截图选区**：
  - 启用 `PerMonitorV2` DPI 感知；
  - 按 `VirtualScreen` 物理坐标截取全桌面冻结显示，拖拽框选实时显示像素尺寸，松手即裁剪送 OCR，`Esc`/右键取消；
  - 严格释放 GDI `HBITMAP` / `Graphics` 资源，避免句柄泄漏。
- **OCR 识别引擎**：
  - 默认 `RapidOcrNet`（SkiaSharp + ONNX CPU，不依赖 OpenCV 与系统语言包），懒加载 + 5 分钟空闲释放；
  - 可选 `Windows.Media.Ocr` 兜底，可在设置窗切换。
- **段落合并后处理 (`TextLineMerger`)**：
  - 按行高、纵坐标行距、水平对齐及行尾标点合并硬换行（英文合并补空格、中日无缝拼接）；
  - 浮窗提供「合并换行」开关即时切换并重译。

---

### 4.5 桌面交互、无损划词与配置设计

1. **无损划词取词**：
   - 全局热键触发后先轮询 `GetAsyncKeyState` 等待修饰键抬起（上限 400 ms）；
   - 备份当前剪贴板（UnicodeText、Text、Image、FileDropList 等）并记录 `GetClipboardSequenceNumber()`；
   - 使用 x64 对齐正确的 `SendInput`（40 字节 `INPUT` 结构）发送 `Ctrl+C`；
   - 以 10 ms 间隔轮询剪贴板序列号变化（上限 150 ms），变化即读取并立即还原原剪贴板。
2. **极简单卡片浮窗**：
   - 顶栏可拖拽：`源语种(自动) → 目标语种(中/英/日)` + 状态角标（`GPU`/`CPU`/`待机`）+ 图钉置顶 + 设置按钮 + 关闭；
   - 原文区（可编辑，300 ms 防抖重译）+ 朗读 / 复制 / 合并换行按钮；
   - 译文区（流式输出，支持划选复制）+ 朗读 / 复制按钮；
   - 划词/截图在光标旁防越界弹出；独立输入居中/记忆位置并聚焦全选原文；未置顶时失焦或按 `Esc` 隐藏（不销毁）。
   - 跟随 Windows 深/浅色主题。
3. **绿色便携配置 (`config.json`)**：
   - 与主程序同目录，缺失时自动按默认模板生成；
   - 相对路径解析优先程序基目录，开发期兼容向上查找仓库根 `runtime/`。
   - 默认快捷键：`Alt+D`（划词）、`Alt+Space`（输入弹窗）、`Alt+S`（截图 OCR），设置页支持可视化按键录入、实时冲突校验与开机自启（`HKCU\...\Run`）。
