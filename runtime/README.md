# VeloTrans 本地离线运行时资产目录

本目录存放体积较大的预编译推理引擎与离线模型（已通过 `.gitignore` 排除，不纳入 Git 版本控制）：

```text
runtime/
├── llama/
│   ├── llama-server.exe            # llama.cpp Vulkan 后端服务端
│   └── *.dll                       # ggml-vulkan.dll、ggml-cpu-*.dll、llama.dll 等运行库
└── models/
    ├── llm/
    │   └── Hy-MT3-1.8B-Q4_K_M.gguf # 腾讯混元 Hy-MT3 1.8B 翻译模型（Q4_K_M）
    ├── tts/
    │   ├── kokoro-multi-lang-v1_1/ # 默认中/英离线 TTS（FP32，24 kHz，103 音色）
    │   └── supertonic-3-tts-int8/  # 日文离线 TTS（int8，44.1 kHz）
    └── ocr/
        ├── PP-OCRv6_det_small.onnx
        ├── PP-OCRv6_rec_small.onnx
        ├── ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx
        └── ppocrv6_dict.txt
```

## 一键下载

在仓库根目录执行：

```powershell
# 全部下载（LLM + llama-server + TTS + OCR）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1

# 按模块下载
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only llm
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only tts
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only ocr

# 使用 ModelScope 镜像下载 Hy-MT3 LLM 模型
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/fetch-runtime.ps1 -Only llm -Mirror modelscope
```

相关开源许可与出处详见根目录 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md)。
