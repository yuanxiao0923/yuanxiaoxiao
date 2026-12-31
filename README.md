# 元宵桌宠 · Yuanxiao

[![Windows CI 和自动打包](https://github.com/yuanxiao0923/yuanxiaoxiao/actions/workflows/ci-cd.yml/badge.svg?branch=main)](https://github.com/yuanxiao0923/yuanxiaoxiao/actions/workflows/ci-cd.yml)

基于 MateEngine 的 Windows 桌面伙伴。元宵可以响应唤醒词，显示语音弹幕，根据人设与上下文对话，也能在确认后打开本机应用。客户端由 Unity 驱动，语音识别使用 SenseVoice，语音合成通过本地网关连接 GPT-SoVITS。

**下载前请确认用途。** 想试用对话和语音服务，可以下载 Windows 服务包。想在桌面显示角色，需要另外准备 Unity 客户端和有使用授权的角色。当前公开仓库不附带私人音色、角色模型或预编译客户端。

## 语音模型与角色资源

[元宵私有资源仓库 · yuanxiaoxiao-assets](https://github.com/yuanxiao0923/yuanxiaoxiao-assets) 用于单独管理语音识别模型、GPT-SoVITS 推理模型、微调权重和角色资源。仅已获授权的账号可访问，未获授权时 GitHub 可能显示 404。获取资源后请遵守各自的授权条款。公开工作流不会读取这个仓库，也不会将其中的文件打入发行包。

## 从哪里开始

| 目标 | 入口 |
| --- | --- |
| 运行本地服务 | [最近的自动构建](https://github.com/yuanxiao0923/yuanxiaoxiao/actions/workflows/ci-cd.yml) · [安装说明](ci/WINDOWS.md) |
| 修改角色互动、动作和设置 | [交互脚本](Assets/MATE%20ENGINE%20-%20Scripts) · [动画](Assets/MATE%20ENGINE%20-%20Animations) · [场景](Assets/MATE%20ENGINE%20-%20Scenes) |
| 修改语音与应用控制 | [CompanionServer](CompanionServer) · [语音控制](CompanionServer/VOICE_CONTROL.md) · [应用动作](CompanionServer/APP_MOTIONS.md) |
| 查看工程依赖 | [Unity 依赖清单](ci/unity-dependencies.txt) · [语音模型清单](ci/voice-models.txt) · [GPU 适配](GPU/rx7800) |

## 运行 Windows 服务

1. 打开上方自动构建页面，选择一次通过版本标签触发且成功完成打包的运行，在 Artifacts 下下载 Yuanxiao 文件。普通 main 提交只运行测试，没有下载包。解压外层包，再解压文件名以 `windows-x64-services.zip` 结尾的服务包。
2. 安装 Python 3.12 x64，在解压目录双击 `install.cmd`。脚本使用随包提供的离线依赖，首次安装会生成 `CompanionServer/.env`。
3. 编辑本机的 `.env`。先用 `LLM_PROVIDER=mock` 检查流程，或按[配置示例](CompanionServer/.env.example)填写自己的服务商和密钥。
4. 双击 `start.cmd`，访问[对话服务健康检查](http://127.0.0.1:8766/health)和[语音网关健康检查](http://127.0.0.1:8765/health)。这两个接口可用后，还需要配置以下模型才能完成语音对话。

### 配置唤醒、识别与合成

- 识别使用 sherpa-onnx 的 Zipformer 中文关键词模型、SenseVoice int8 模型及可选的 Silero VAD。按[文件清单](ci/voice-models.txt)将文件放到 `CompanionServer/models` 下。清单里的路径相对于 models 目录。
- 使用自己的 GPT-SoVITS 推理环境，在本机启动 API 服务。对话服务目录的 `.env` 可配置 `GPT_SOVITS_URL`（默认 `http://127.0.0.1:9880`）、`TTS_REF_AUDIO` 和对应的参考文本 `TTS_PROMPT_TEXT`。修改后重启服务。
- 唤醒时播放的「我在呢」使用 `CompanionServer/wake_yx1230.wav`，请准备有授权的单声道 32 kHz、16 位 PCM WAV，时长小于两秒。缺少该文件时仍可识别指令。在「语音设置 → 朗读与待机 → 语音弹幕」可单独切换弹幕显示。

## 构建 Unity 桌宠

工程使用 [Unity 6000.2.6f2](ProjectSettings/ProjectVersion.txt) 和 Windows x64 构建支持。脚本、场景、动画、UI、着色器、Packages 与 ProjectSettings 已按 Unity 目录结构存放，无需再解压旧的源码归档。

先准备自己有权使用的外部资源。依赖清单以 [Mate-Engine 对照版本](https://github.com/shinyflvre/Mate-Engine/tree/73166684665d247241215421039722940f141693) 中与开发环境内容一致的文件为准。使用原始字节，避免自动换行转换。以下示例在仓库根目录执行，需要 Python 3.12。将示例路径换成本机目录，Unity 来源目录下应直接包含 Assets。

~~~powershell
py -3.12 ci/restore.py unity --source "D:\Licensed\Mate-Engine" --check
py -3.12 ci/restore.py unity --source "D:\Licensed\Mate-Engine"
py -3.12 ci/restore.py unity --check
~~~

恢复工具先校验所有列出的依赖，发现缺失或不同版本时会停止，不会覆盖已有文件。工具只读取本机指定目录，不会下载第三方插件或替你取得授权。清单校验不涵盖个人角色、专用编辑器扩展、语音权重和可选的原生推理库。

1. 用 Unity Hub 打开仓库根目录，等待 Package Manager 安装依赖。按需补齐有授权的插件和角色，检查 Console 中的缺失引用。
2. 打开 `Assets/MATE ENGINE - Scenes/Mate Engine Main.unity`，检查角色引用、动作控制器和本地服务连接。
3. 运行菜单 `MateEngine → Build Windows (One Click)`。成功后从 `Builds/Windows/MateEngineX.exe` 启动。构建逻辑见 [OneClickWindowsBuild.cs](Assets/Editor/OneClickWindowsBuild.cs)。

### 开发环境语音测试

若已有对应识别模型，可从本机导入。下面的模型导入命令要求清单中的 7 个文件全部匹配。仅运行模拟测试时可以跳过第一行。

~~~powershell
py -3.12 ci/restore.py voice --source "D:\Licensed\models"
py -3.12 -m venv .venv
.\.venv\Scripts\python.exe -m pip install --require-hashes -r ci/windows-py312.lock
Set-Location CompanionServer
..\.venv\Scripts\python.exe -B -m unittest discover -s tests -v
~~~


## 自动测试与打包

在 [Actions](https://github.com/yuanxiao0923/yuanxiaoxiao/actions/workflows/ci-cd.yml) 查看运行结果。合并请求、推送到 main 和手动运行只执行 CI，包括 Windows 语法检查、依赖检查和语音回归测试。

**只有向 GitHub 推送以 v 开头的标签才会触发 CD。** 例如维护者在待发布的提交上运行以下命令。

~~~powershell
git tag v1.0.0
git push origin refs/tags/v1.0.0
~~~

标签构建通过测试后才会打包，校验成功后上传 Artifacts（保留 14 天）并生成 GitHub Release 草稿。手动选择标签运行也不会触发 CD。正式发布由维护者审核，已有同名 Release 不会被覆盖。

- source.zip 包含当前提交的源码，可直接浏览 Unity 文件，不包含本地导入的外部依赖。
- windows-x64-services.zip 包含本地对话服务、语音网关、离线 Python 依赖和启动脚本。需要 Python 3.12 x64。安装说明见 [WINDOWS.md](ci/WINDOWS.md)。
- SHA256SUMS.txt 记录每个 ZIP 的 SHA-256。构件上传前会重新解压服务包，验证离线安装和两个健康检查接口。

### 可选的 Windows 桌宠包

公共构建仅测试服务和打包文件，不会编译 Unity 工程。若有可公开分发的 Windows x64 客户端，可把已审核的 Unity 输出目录内容压成 UnityPlayer.zip，根目录必须有 MateEngineX.exe、MateEngineX_Data、UnityPlayer.dll 和 MonoBleedingEdge。在本仓库名为 unity-player 的 Release 中提供该文件，并设置 Actions 仓库变量 UNITY_PLAYER_SHA256 为 ZIP 的完整 SHA-256。配置后 CD 将额外生成 windows-x64-desktop.zip。校验失败会终止打包。更换 C# 脚本、场景或项目设置后需重新构建客户端并更新哈希。切勿上传未授权角色、音色、密钥或本机数据。

### Windows 本地复现

在干净的仓库根目录运行下面的命令。打包使用 HEAD 中的文件，不包含未提交的改动。仅在已有完整客户端时添加 --player 参数。依赖锁定了 Windows x64 和 CPython 3.12 的 wheel 哈希，更新依赖时需一起更新锁文件。

~~~powershell
py -3.12 -m pip download --only-binary=:all: --require-hashes -r ci/windows-py312.lock -d wheels
py -3.12 ci/pack.py --wheels wheels
py -3.12 ci/smoke.py dist
~~~

本地需要完整语音回归时，在 CompanionServer/models 准备 KWS、SenseVoice 和 Silero 文件并设置 YX_REAL_MODELS=1。默认测试以替身验证设备和关键词切换逻辑，未提供 Silero 时跳过其噪声测试。

## 许可与隐私

本项目基于 [Mate-Engine](https://github.com/shinyflvre/Mate-Engine)。原始版权归 Johnson Jason 及贡献者所有。请阅读 [LICENSE.md](LICENSE.md)、[NOTICE.txt](NOTICE.txt) 和[第三方许可](Thirt%20Party%20Licenses)，遵守原项目非商业使用与分发要求。请勿重新分发原项目的受限默认角色。

提交或分享前请核对文件清单。保留本地配置、密钥、人设、聊天记录、参考录音、训练权重和受限插件在本机，不要将导入过外部依赖的工作目录直接压缩公开。
