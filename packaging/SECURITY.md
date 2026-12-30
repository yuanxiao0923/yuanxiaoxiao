# 敏感信息处理说明

本压缩包在打包时**主动排除**了作者的密钥、聊天记录、语音样本和个人路径。
下面列出具体排除项，方便你确认"包里没有我的东西"，也方便你复核。

## 一、已排除的文件

| 路径 / 模式 | 内容 | 为什么排除 |
|---|---|---|
| `CompanionServer/.env` | 作者的大模型 API Key、本地鉴权 key | 密钥，绝不能外传 |
| `CompanionServer/data/` | 聊天数据库 `companion.db`、TTS 缓存、录音测试文件 | 个人聊天记录与语音 |
| `CompanionServer/data/qian_saki_32k.wav` 等 | 音色参考/试听音频 | 个人音色资产 |
| `CompanionServer/data/whisper/` | 旧版 whisper 模型缓存 | 已弃用，且体积大 |
| `CompanionServer/logs/`、`*.log` | 运行日志 | 可能含路径、对话片段 |
| `CompanionServer/__pycache__/` | 字节码 | 无用 |
| `ensure.py`、`launch_all.py`、`run_all.py`、`watchdog.py`、`run*.bat`、`start_watchdog.bat` | 作者本机的启动脚本 | 写死了作者的绝对路径，已用新的 `start.bat`/`launcher.py` 替代 |
| `.workbuddy/`、构建日志 `build_*.log` | 开发过程记录 | 含本机路径与内部笔记 |
| `Library/`、`Assets/`、`ProjectSettings/` | Unity 工程源码与缓存 | 运行包不需要；源码请向作者另取 |
| `Builds/Windows/MateEngineX_Data/StreamingAssets/undreamai-*\` | 本地 LLM 运行时 | 分享版聊天走 CompanionServer，不需要它 |
| `Builds/.../MateEngineX_BurstDebugInformation_DoNotShip/` | 调试符号 | 官方标注 "DoNotShip" |
| `AppData\...\avatars.json` 与作者导入的 VRM | 个人模型清单/文件 | 指向作者桌面路径，且涉及版权 |

### 已按作者要求包含的资产

| 路径 | 内容 | 说明 |
|---|---|---|
| `presets/settings.json` | 桌宠画面/音量/待机/口型设置 | 无个人路径，仅偏好 |
| `presets/companion_prefs.reg` | 功能开关（语音、待机语音、状态动作等） | 首次启动自动导入 |
| `TTS/app/` | 完整 GPT-SoVITS 运行环境 | 约 10.6GB |
| `TTS/app/GPT_weights_v2Pro/xxx-e15.ckpt` | GPT 微调权重 | 148MB |
| `TTS/app/SoVITS_weights_v2Pro/xxx_e8_s1064.pth` | SoVITS 微调权重 | 129MB |
| `voice_pack/ref.wav` | 参考音频 | TTS 参考音 |
| `voice_pack/*.wav` | 46 句预渲染台词 | 原音色，免启动 TTS 即可播放 |

> 这些是作者的音色资产，仅授权随本包个人体验，**请勿二次分发或商用**。

## 二、用占位符替代的配置

`CompanionServer/.env.example` 是**模板**，所有密钥都是空值：

```ini
LLM_PROVIDER=mock          # 默认离线，不联网
DEEPSEEK_API_KEY=          # ← 需要你自己填
DASHSCOPE_API_KEY=
...
TTS_FALLBACK=windows       # 默认用 Windows 语音，无需任何密钥
```

## 三、朋友需要自己准备的内容

| 项目 | 必填 | 说明 |
|---|---|---|
| Python 3.10–3.12 | ✅ | 安装时勾选 Add to PATH |
| 大模型 API Key | 可选 | 不填也能玩，只是聊天用离线台词；填了才有 AI 对话与查询 |
| GPT-SoVITS 运行环境 | 可选 | 包内已附微调权重与参考音频；想连动态句子也用原音色时，需要自备 GPT-SoVITS 本体 |
| 麦克风 | 语音功能需要 | 默认跟随系统输入设备 |

## 四、你可以这样复核

```powershell
# 1) 确认没有 .env
Test-Path .\CompanionServer\.env          # 应为 False

# 2) 全包搜索密钥特征（sk- 开头等）
Select-String -Path .\CompanionServer\*.py,.\CompanionServer\*.json -Pattern 'sk-[A-Za-z0-9]{20,}'

# 3) 确认没有作者的绝对路径
Select-String -Path .\CompanionServer\*.py -Pattern 'D:\\|C:\\Users\\'
```

## 五、运行时的数据边界

- 所有服务只监听 `127.0.0.1`，不对局域网开放
- 语音在本地识别（sherpa-onnx），音频不出本机
- 只有"查询类"问题会把文字发给你配置的大模型 API
- 聊天记录保存在本机 `CompanionServer/data/`（首次启动自动创建）
