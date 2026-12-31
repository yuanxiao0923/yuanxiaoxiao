# 元宵桌宠 · 语音服务与 Unity 源码快照

这是元宵桌宠 Windows 版的私有源码快照。当前版本包括统一设置面板、跳过启动图、SenseVoice 识别、GPT-SoVITS 合成、流式分段回复和可关闭的语音弹幕。项目基于 MateEngine，原始版权和许可见 LICENSE.md、NOTICE.txt 和第三方许可文件。

## 项目结构

- Assets 下可直接查看桌宠互动、动作、唤醒反馈、界面和编辑器脚本。
- UnitySupportSources.tar.xz 保存其余 Unity 源码、着色器、场景与配套元数据。请在空目录中解压后按相对路径合并。SHA-256 为 e066ce9577091202e1fdac618362349b8ed0d9bc4000f007d9b71fa3bb829dab。
- CompanionServer 包括本地唤醒、SenseVoice 识别、Silero 人声检测、应用搜索与确认、语音网关和回归测试。
- GPU/rx7800 是 AMD 推理适配脚本和 GPT-SoVITS 配置示例。VoiceServer 和 packaging 保留辅助代码。
- Packages 和 ProjectSettings 保留 Unity 项目配置。

## 恢复与测试

这是源码快照。独立运行需要另行准备授权的角色、美术资源、Unity 插件、外部 GPT-SoVITS 环境和语音权重。Unity 版本见 ProjectSettings/ProjectVersion.txt。

将 CompanionServer/.env.example 复制为本地 .env 后填写自己的配置。按实际位置调整启动脚本中的路径，准备 models 目录，在本机设置唤醒词、TTS_REF_AUDIO 和 TTS_PROMPT_TEXT。用个人录音时请确保授权。人设、对话、密钥、机器录音设备、应用别名及用户数据不随仓库提供。

唤醒回应使用本地文件 `CompanionServer/wake_yx1230.wav`，内容为「我在呢」。仓库不包含私人声音文件。恢复时请在本机放入授权音色合成的单声道 32000 Hz、16 位 PCM WAV，时长小于 2 秒。缺少文件时仍可识别指令，但不会播放唤醒回应，相关音频测试也需要此文件。可在「语音设置 → 朗读与待机 → 语音弹幕」单独关闭文字显示。

在 CompanionServer 中安装 requirements.txt 所列依赖并准备本地模型后运行 `python -m unittest discover -s tests -v`。完整检测需要 Windows 和相应的设备、运行库。
