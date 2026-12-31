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

唤醒回应使用本地文件 `CompanionServer/wake_yx1230.wav`，内容为「我在呢」。仓库不包含私人声音文件。恢复时请在本机放入授权音色合成的单声道 32000 Hz、16 位 PCM WAV，时长小于 2 秒。缺少文件时仍可识别指令，但不会播放唤醒回应，自动测试使用临时生成的音频。可在「语音设置 → 朗读与待机 → 语音弹幕」单独关闭文字显示。

使用 Python 3.12，在 CompanionServer 中安装 requirements.txt 所列依赖后运行 `python -m unittest discover -s tests -v`。完整检测需要 Windows 和相应的设备、运行库。


## 自动测试与打包

在 [Actions](https://github.com/yuanxiao0923/yuanxiaoxiao/actions/workflows/ci-cd.yml) 查看运行结果。合并请求执行 Windows 语法检查、依赖检查和模拟设备回归测试。推送到 main、推送 v 开头的标签，或手动执行 Run workflow 时，测试通过后自动打包。下载页面底部的 Yuanxiao 构件，保留期为 14 天。只有推送版本标签（如 v1.0.0）才会创建 Release 草稿。正式发布需要仓库维护者审核。已有同名 Release 时不会覆盖。

- source.zip 包含当前提交的源码，保留 UnitySupportSources.tar.xz。
- windows-x64-services.zip 包含本地对话服务、语音网关、离线 Python 依赖和启动脚本。需要 Python 3.12 x64。安装说明见 [WINDOWS.md](ci/WINDOWS.md)。
- SHA256SUMS.txt 记录每个 ZIP 的 SHA-256。构件上传前会重新解压服务包，验证离线安装和两个健康检查接口。

### 可选的 Windows 桌宠包

仓库缺少完整 Unity 资源，不在公共执行器编译角色。若有可公开分发的 Windows x64 客户端，可把已审核的 Unity 输出目录内容压成 UnityPlayer.zip，根目录必须有 MateEngineX.exe、MateEngineX_Data、UnityPlayer.dll 和 MonoBleedingEdge。在本仓库名为 unity-player 的 Release 中提供该文件，并设置 Actions 仓库变量 UNITY_PLAYER_SHA256 为 ZIP 的完整 SHA-256。配置后 CD 将额外生成 windows-x64-desktop.zip。校验失败会终止打包。更换 C# 脚本、场景或项目设置后需重新构建客户端并更新哈希。切勿上传未授权角色、音色、密钥或本机数据。

### Windows 本地复现

在干净的仓库根目录运行下面的命令。打包使用 HEAD 中的文件，不包含未提交的改动。仅在已有完整客户端时添加 --player 参数。依赖锁定了 Windows x64 和 CPython 3.12 的 wheel 哈希，更新依赖时需一起更新锁文件。

~~~powershell
py -3.12 -m pip download --only-binary=:all: --require-hashes -r ci/windows-py312.lock -d wheels
py -3.12 ci/pack.py --wheels wheels
py -3.12 ci/smoke.py dist
~~~

本地需要完整语音回归时，在 CompanionServer/models 准备 KWS、SenseVoice 和 Silero 文件并设置 YX_REAL_MODELS=1。默认测试以替身验证设备和关键词切换逻辑，未提供 Silero 时跳过其噪声测试。
