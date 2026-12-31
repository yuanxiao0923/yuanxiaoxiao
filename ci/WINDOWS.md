# 元宵 Windows x64 发行包

需要 Windows 10 或 11 和 Python 3.12 x64，建议解压到较短的可写路径，例如 D:\Yuanxiao。

1. 双击 install.cmd。安装器从 wheels 目录离线安装有哈希校验的依赖，已有的 CompanionServer\.env 会保留。
2. 在本机编辑 CompanionServer\.env，填写模型服务配置。没有云端密钥时可设置 LLM_PROVIDER=mock 来检查本地流程。
3. 双击 start.cmd 启动对话服务和语音网关，默认监听本机 8766 和 8765。关闭对应的命令窗口即可停止。含 App 目录的桌宠包还会启动 MateEngineX.exe。services 包只提供服务，不含桌宠。
4. 语音识别需要另备 CompanionServer\models 下的 KWS、SenseVoice 和可选的 silero_vad.onnx，具体相对路径见 voice_io.py。唤醒音为可选的 CompanionServer\wake_yx1230.wav，应为单声道 32 kHz 16 位 PCM、时长小于两秒。
5. 如使用 GPT-SoVITS，请单独启动授权的推理服务，并在 .env 中配置 GPT_SOVITS_URL、TTS_REF_AUDIO 和 TTS_PROMPT_TEXT。包内不含个人音色、模型、密钥、应用列表或历史记录。可在本机添加 CompanionServer\personas\lazuli.json。

离线安装仅针对 Python 依赖，联网大模型和外部语音服务仍取决于你的配置。不要把使用后产生的 .env、录音或数据库重新打包分享。
