# 状态感知与一键启动说明

## 一键启动（桌面入口）

双击桌面 `启动MateEngine语音服务.bat`：
- 无窗口启动 `launch_all.py`，由它幂等拉起：8766 陪伴服务、9880 GPT-SoVITS、8765 语音网关、watchdog 保活、MateEngineX.exe 桌宠
- 重复双击不会起第二份；TTS 模型首次加载约 30–60 秒
- 日志：`CompanionServer/logs/launch_all.log`、`ensure.log`

手动停止：任务管理器结束 `pythonw.exe`（watchdog）与三个服务进程、桌宠进程。

## 状态感知

### 状态从哪来
服务端 `state_engine.py` 用 Windows 公开 API 读取**前台进程名**和**距上次输入的时间**。
不读窗口标题、不读屏幕、不读键盘内容、不读剪贴板。非 Windows 自动降级。

支持的状态（可在配置里增删）：
- `idle` — 无输入超过阈值秒
- `typing` — 前台是编辑器/办公软件
- `browsing` — 浏览器
- `gaming` — 游戏
- `chatting` — 聊天软件
- 未匹配 → 走 `default_state`

### 状态 → 动作映射配置
文件：`CompanionServer/state_actions.json`（UTF-8，改完立即热生效，无需重启）

结构：
```json
{
  "enabled": false,
  "idle_seconds": 180,
  "cooldown_seconds": 90,
  "states": {
    "typing": {
      "match": {"kind": "app", "apps": ["Code", "vscode"]},
      "actions": [
        {"type": "voice", "category": "devtool", "lines": ["写什么呢？"]},
        {"type": "expression", "expression": "Fun"}
      ]
    }
  },
  "default_state": "idle",
  "fallback": {"enabled": true, "lines": ["嗯，我在。"], "category": "idle"}
}
```

动作类型：
- `voice` — 用 GPT-SoVITS 音色朗读 `lines` 中随机一句，`category` 控制韵律
- `expression` — 驱动 VRM 表情（Joy/Fun/Angry/Sorrow，经 `CompanionReaction`）
- `bubble` — 仅记录到日志（UI 气泡暂未接入自动弹出，避免遮挡角色）

也可通过 API 热改：`POST /api/state/config`（JSON 同结构）、`GET /api/state/config`。

### 默认值与异常回退
- `enabled` 默认 `false`（隐私优先，需用户在设置页勾选"状态感知"）
- 同状态 `cooldown_seconds` 内不重复触发（默认 90 秒），避免刷屏
- 配置损坏 / 状态无动作 / 检测失败 → `state=fallback`，用 `fallback.lines` 兜底
- 服务不可达 → Unity 端静默计数，不做任何动作，不影响桌宠原有功能
- 语音总开关关闭时，状态感知不发声（复用 `companion.voice`）

### 验证方式
```bash
# 1. 服务端状态检测
curl http://127.0.0.1:8766/api/state

# 2. 指定状态上报（确定性测试，不依赖真实前台窗口）
curl -X POST http://127.0.0.1:8766/api/state/report \
  -H "Content-Type: application/json" \
  -d '{"app":"Code.exe","idle_seconds":5,"enabled":true}'

# 3. 异常回退
curl -X POST http://127.0.0.1:8766/api/state/report \
  -H "Content-Type: application/json" \
  -d '{"app":"","idle_seconds":999999999,"enabled":true}'
# 期望 state=fallback, degraded=true

# 4. 配置热更新
curl -X POST http://127.0.0.1:8766/api/state/config \
  -H "Content-Type: application/json" \
  -d '{"enabled":true,"idle_seconds":60}'

# 5. Unity 端
# 设置页勾选「状态感知（自动反应）」+「语音朗读（TTS）」
# 打开 VSCode/浏览器 → Player.log 出现 [CompanionStateDriver] state -> typing / browsing
```

## 涉及文件
| 文件 | 作用 |
|---|---|
| `CompanionServer/state_engine.py` | 状态检测 + 映射引擎（新增） |
| `CompanionServer/state_actions.json` | 可编辑的映射配置（新增） |
| `CompanionServer/main.py` | 新增 `/api/state`、`/api/state/config`、`/api/state/report` |
| `CompanionServer/launch_all.py` | 一键启动入口（新增） |
| 桌面 `启动MateEngine语音服务.bat` | 改为调用 launch_all.py |
| `Assets/.../Voice/CompanionStateDriver.cs` | Unity 状态轮询与动作执行（新增） |
| `Assets/.../Voice/CompanionPanel.cs` | 设置页新增状态感知开关 |
