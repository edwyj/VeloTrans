# VeloTrans 本地离线运行时资产目录

本目录存放体积较大的二进制引擎与离线模型（不纳入 Git 版本控制）：

```text
runtime/
├── llama/
│   ├── llama-server.exe        # llama.cpp Vulkan 后端服务端
│   └── *.dll                   # ggml-vulkan.dll, ggml-cpu-*.dll, llama.dll 等最小运行集
└── models/
    ├── llm/
    │   └── Hy-MT3-1.8B-Q4_K_M.gguf
    ├── tts/
    │   └── supertonic-3-tts-int8/
    └── ocr/
        └── (PP-OCRv5/v6 onnx + keys)
```

可通过 `scripts/fetch-runtime.ps1` 自动补全下载开源 TTS / OCR 运行时模型。
