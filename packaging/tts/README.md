# 语音模块（原音色 · 完整自带运行环境）

这个目录是桌宠的**完整语音模块**，已经包含运行 GPT-SoVITS 所需的一切，不需要再额外安装：

```
TTS/
├─ app/
│  ├─ runtime/                 自带 Python 3.12.10 + torch 2.7.1 CPU + ffmpeg
│  ├─ GPT_SoVITS/              推理代码 + 预训练模型（bert / hubert / v2Pro）
│  ├─ GPT_weights_v2Pro/       微调 GPT 权重（xxx-e15.ckpt 等）
│  ├─ SoVITS_weights_v2Pro/    微调 SoVITS 权重（xxx_e8_s1064.pth 等）
│  ├─ api_v2.py                推理服务
│  └─ GPT_SoVITS/configs/tts_infer.yaml   已指向微调权重
├─ start_tts.bat               一键启动（自动用自带 runtime）
└─ README.md
```

## 怎么用

### 一键（推荐）

`start.bat` 会**自动启动 TTS**（如果 `TTS/app/runtime/python.exe` 存在），
并在桌宠出现前等它就绪，所以动态对话也是原音色。

首次启动加载模型约 **20–40 秒**（CPU），之后每句 1.5–4 秒，重复句子走缓存。

### 手动

1. 双击 `TTS\start_tts.bat`
2. 等窗口出现 `Uvicorn running on http://127.0.0.1:9880`
3. 保持窗口开着

## 配置

`CompanionServer\.env` 默认已经配好：

```ini
TTS_AUTOSTART=1                 # start.bat 自动拉起 TTS
TTS_FALLBACK=windows            # TTS 没起来时的兜底（系统语音）
GPT_SOVITS_URL=http://127.0.0.1:9880
```

`voice_pack/` 里还有 46 句预渲染台词，命中时毫秒级播放，不经过 TTS。

## 说明

- 自带 runtime 只支持 **CPU 推理**（无 CUDA），与作者本机一致
- 权重与参考音频来自作者的微调，**仅供个人体验，请勿再分发或商用**
- 音色涉及原角色/声优权利，使用前请自行确认合规
- 磁盘占用约 10.6GB
