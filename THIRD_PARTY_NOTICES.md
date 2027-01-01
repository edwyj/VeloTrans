# Third-Party Notices

VeloTrans 本身以 [MIT License](LICENSE) 开源。项目依赖的第三方库、推理运行时与离线模型各自遵循其上游许可证（本仓库不直接提交大模型权重与预编译二进制）。

## 运行时与离线模型

| 组件 | 上游地址 | 许可证 | 用途 |
| :--- | :--- | :--- | :--- |
| **Hy-MT3-1.8B-GGUF** | https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF | Tencent Hunyuan Community License | 本地多语种翻译模型（Q4_K_M） |
| **llama.cpp**（Vulkan x64） | https://github.com/ggml-org/llama.cpp | MIT License | `llama-server.exe` 本地推理子进程后端 |
| **speech.cpp**（Vulkan x64） | https://github.com/nyosegawa/speech.cpp | MIT License | `speech.exe` 主离线 TTS 流式推理子进程后端 |
| **Qwen3-TTS-12Hz-0.6B-CustomVoice** | https://huggingface.co/Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice （GGUF：https://huggingface.co/sakasegawa/Qwen3-TTS-12Hz-0.6B-CustomVoice-GGUF ） | Apache-2.0 | 默认主离线多语种 TTS（中/英/日，24 kHz 流式，9 音色） |
| **Kokoro-82M v1.1-zh** | https://huggingface.co/hexgrad/Kokoro-82M-v1.1-zh | Apache-2.0 | 可选旧版回退 TTS（中/英，24 kHz，FP32，103 音色） |
| **Supertonic 3** | https://github.com/k2-fsa/sherpa-onnx | Apache-2.0 | 可选旧版回退 TTS（日文，44.1 kHz，int8） |
| **PP-OCRv6 / RapidOCR** | https://github.com/RapidAI/RapidOCR | Apache-2.0 | 离线多语种文字识别模型（中/英/日） |
| **Microsoft Visual C++ Redistributable (x64)** | https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files | Microsoft Visual Studio License Terms | 应用本地 `vcruntime140*.dll` / `msvcp140*.dll` 运行时，确保纯净 Windows 无需单独安装运行库 |

## 主要 .NET NuGet 依赖

| 包名 | 许可证 | 用途 |
| :--- | :--- | :--- |
| **org.k2fsa.sherpa.onnx** | Apache-2.0 | 离线 TTS 推理 C# 绑定 |
| **RapidOcrNet** | Apache-2.0 | 离线 OCR 推理（ONNX Runtime，无 OpenCV） |
| **NAudio** | MIT License | WASAPI 共享模式低延迟音频流播放 |
| **SkiaSharp** | MIT License | 离线 OCR 图像解码与缩放 |
| **xUnit** | Apache-2.0 | 单元测试与集成测试框架 |

## 内置补充词典

- `src/VeloTrans.Engine.Tts/Assets/lexicon-tech-en.txt`：VeloTrans 维护的英文技术词与缩写补充音素表（Misaki IPA）。
- `src/VeloTrans.Engine.Tts/Assets/lexicon-syllables-en.txt`：VeloTrans 生成的 `qq` 前缀英文音节兜底音素表（Misaki IPA），用于未知专有名词读音猜测。
