# MateEngine 桌宠 · 分享版

一个会说话、会动、会看你在干什么的 Windows 桌面宠物。

- 角色常驻桌面，可拖动、点击互动、跟随当前应用做动作
- **语音唤醒**：说「小元宵 + 指令」即可打开程序或提问（本地离线唤醒 + 本地识别）
- 接自己的大模型 API 聊天；没有 API 也能用离线台词
- 全部数据保存在本机，不上传

> 这是**运行包**（不是 Unity 源码），解压即用；需要自己准备 Python 和一份大模型 API Key。

---

## 1. 环境要求

| 项 | 要求 |
|---|---|
| 系统 | Windows 10 / 11 64 位 |
| Python | 3.10 – 3.12（安装时勾选 **Add Python to PATH**） |
| 麦克风 | 任意可用麦克风（默认跟随 Windows 默认输入设备） |
| 磁盘 | 约 1.2 GB（含语音模型） |
| 网络 | 仅安装依赖和调用大模型时需要 |

---

## 2. 安装（只需一次）

1. 安装 Python 3.10–3.12（<https://www.python.org/downloads/>）
2. 双击 **install.bat**
   - 会创建 `.venv` 并安装依赖（约 200MB）
   - 若网络慢，按提示改用国内镜像：
     ```
     .venv\Scripts\python.exe -m pip install -r requirements.txt -i https://pypi.tuna.tsinghua.edu.cn/simple
     ```
3. 编辑 **`CompanionServer\.env`**，至少填一项：
   ```ini
   LLM_PROVIDER=deepseek
   DEEPSEEK_API_KEY=你的密钥
   ```
   - 不填也能启动，只是聊天走离线台词、不调用大模型
   - 其他厂商（dashscope / zhipu / moonshot / ark / ollama …）见 `.env.example`

---

## 3. 启动 / 停止

| 操作 | 方式 |
|---|---|
| 启动 | 双击 **start.bat**（会同时启动语音网关、CompanionServer、桌宠） |
| 停止 | 双击 **stop.bat** |
| 查看状态 | `.venv\Scripts\python.exe launcher.py status` |

启动后桌宠会出现在桌面。**第一次启动会加载语音模型，约 3–5 秒。**

---

## 4. 怎么玩

### 面板
点击桌宠 → 打开设置面板（语音相关在「语音」页）。

### 语音（重点）
1. 面板 →「语音」页 → 勾选 **开启语音控制**（必须手动开，程序不会自己偷开麦克风）
2. 唤醒词默认 **「小元宵」**，可在输入框改成你喜欢的词并保存
3. 对着麦克风说：
   - 「小元宵，打开记事本」
   - 「小元宵，明天上海天气怎么样」
   - 「小元宵，帮我查一下黑洞是什么」
4. 状态栏会显示：正在听 → 听到唤醒词 → 处理中 → 说话中

> 麦克风默认**跟随 Windows 默认输入设备**；插拔耳机、在系统设置里切换都会自动跟随。
> 面板「切换麦克风」的第一项是「跟随系统」，后面才是具体设备。

### 其他互动
- 点击角色不同部位 → 不同台词
- 长时间不互动 → 待机台词 / 待机动作（时间可在面板调）
- 打开不同 App（VS Code、浏览器、游戏…）→ 切换对应动作与台词

---

## 5. 语音合成（TTS）

**完整自带，开箱即用**：分享包内包含 GPT-SoVITS 运行环境 + 微调权重 + 参考音频，
`start.bat` 会自动拉起 TTS，动态对话也能用原音色。

- `voice_pack/` 里 46 句固定台词已预渲染，命中时毫秒级播放
- 首次启动 TTS 加载模型约 20–40 秒（CPU），之后每句 1.5–4 秒，重复句子走缓存
- 如果 TTS 启动失败，会自动退回 Windows 系统语音（`TTS_FALLBACK=windows`）
- 不想自动启动 TTS：`.env` 里设 `TTS_AUTOSTART=0`，需要时手动运行 `TTS\start_tts.bat`

> 分享包含作者的微调权重与参考音频，**仅供个人体验，请勿再分发**。

---

## 6. 目录结构

```
MateEngine-Share/
├─ App/                    桌宠本体（Unity 构建）
├─ CompanionServer/        本地服务（语音、聊天、动作、程序搜索）
│  ├─ models/              离线语音模型（唤醒 + 识别）
│  ├─ personas/            人设
│  ├─ .env.example         配置模板（复制为 .env 后填写）
│  └─ *.json               台词 / 动作 / 语音交互配置
├─ voice_pack/             原音色预渲染台词（46 句）+ 参考音频
├─ TTS/                    语音模块（自带 GPT-SoVITS 运行环境与微调权重）
├─ presets/                与作者本机一致的界面/功能设置（首次启动自动套用）
├─ docs/                   详细文档
├─ install.bat   start.bat   stop.bat
├─ launcher.py              启动器
└─ requirements.txt
```

详细说明见 `docs/`：
- `VOICE_CONTROL.md` 语音指令与唤醒词
- `APP_MOTIONS.md` 应用动作映射
- `VOICE_INTERACTIONS.md` 点击/待机语音
- `STATE_AWARENESS.md` 状态感知

---

## 7. 常见问题

| 现象 | 处理 |
|---|---|
| 双击 start.bat 闪退 | 用命令行运行 `start.bat` 看报错；多半是 Python 未装或依赖没装好 |
| 面板显示「等待本地服务」 | 服务没起来，运行 `launcher.py status`；看 `logs\companion.log` |
| 没有声音 | `.env` 里 `TTS_FALLBACK=windows`；系统音量；`logs\gateway.log` |
| 语音不唤醒 | 面板语音页确认已开启；状态显示「正在听（跟随系统：xxx）」；对麦克风说「小元宵」 |
| 唤醒太灵敏/太迟钝 | 唤醒词改成 3 个字以上；或调 `CompanionServer/voice_io.py` 的 `keywords_threshold` |
| 说完还在等 | 改 `CompanionServer/voice_io.json` 的 `silence_ms`（默认 1000，越大越耐心） |
| 打开错程序 | 说完整名称；低置信度时她会先问「你是说 X 吗」，回答「确认」 |

日志都在 `logs\` 目录。

---

## 8. 和作者本机的一致性

首次运行 `start.bat` 会套用 `presets/`：

- `companion_prefs.reg`：语音控制、待机语音、状态动作、主动搭话、App 监听等开关全部打开（与作者一致）
- `settings.json`：画面/音量/待机动作/口型混合等设置，以及跳过新手引导

以下内容**故意不复制**，属于个人数据或机器相关：

| 不复制 | 原因 |
|---|---|
| 作者的 API Key | 安全；请填你自己的（`.env` 里 `DEEPSEEK_API_KEY=`） |
| 聊天记录 / 记忆数据库 | 个人隐私 |
| 作者导入的 VRM 模型（`avatars.json` 指向桌面文件） | 个人模型文件，且可能涉及版权 |
| 屏幕分辨率 / 窗口位置 / 麦克风设备 | 每台机器不同；麦克风默认跟随系统 |
| TTS 缓存 | 与对话内容相关，首次会重新生成 |

## 9. 隐私与声明

- 不包含任何作者的个人密钥、聊天记录、语音样本
- 所有服务只监听 `127.0.0.1`
- 内置的桌宠模型、DLC 资源版权归 MateEngine / 原作者所有，**仅供个人体验，请勿再分发或商用**
- 使用第三方大模型 API 时，请遵守对应厂商条款
