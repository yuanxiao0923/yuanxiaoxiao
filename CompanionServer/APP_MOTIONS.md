# App 动作与交互说明

本文对应 `CompanionServer/app_motions.json` 与 Unity 端
`Assets/MATE ENGINE - Scripts/Motion/AppMotionDirector.cs`（动作导演）、
`CompanionTapVoice.cs`（单点 / 长按）。

---

## 一、单点 / 长按 / 拖拽

| 操作 | 判定 | 行为 |
|---|---|---|
| **单点** | 在角色身上按下，`≤0.45s` 且位移 `≤14px` | 触发该部位的触摸语音 + 表情（见 VOICE_INTERACTIONS.md） |
| **长按** | 按住超过 `0.45s` | 进入拖拽状态，日志 `[CompanionTapVoice] 长按：进入拖拽状态`；动作导演暂停接管，不再切动作 |
| **拖动** | 位移超过 `14px` | 视作拖拽，不触发触摸语音 |
| **松开** | 长按后松开 | 日志 `拖拽结束`，导演恢复接管 |

窗口的移动本身由 UniWindowController 的系统级拖动完成（点击角色不透明像素即可拖动），
`AppMotionDirector` 只是不再在按住期间抢动画。

阈值可调：`CompanionTapVoice.maxPressSeconds`（长按阈值）、`maxDragPixels`（拖拽判定）。

---

## 二、清空了哪些旧动作配置

动作导演启动时会关掉 `AvatarAnimatorController` 的两套旧逻辑：

1. **12 秒空闲轮播**（`IdleIndex = (n+1) % 10`，且只用 20 个空闲动作里的前 10 个）
2. **「听到任何 App 出声就跳舞」**（`CheckForSound` 音频会话检测）

保留不动（属于角色物理行为，不是「动作配置」）：
拖拽、坐窗口/任务栏、睡觉、跳舞片段本身、以及 Animator 里全部状态与参数。

> 注意：**没有删除** Animator Controller 里的状态与过渡。删掉它们会让角色失去坐、拖、睡等
> 基础状态，属于不可逆的结构性改动。这里的「清空」指清空自动轮播/自动跳舞这类调度逻辑。

想恢复旧行为：设置页关掉「App 动作」，或在代码里把 `AppMotionDirector.disableLegacyMotion`
置 false。

---

## 三、App 类型 → 动作映射

| App 分组 | 覆盖的进程（包含匹配） | 目标动作 | 当前实现 | 占位原因 |
|---|---|---|---|---|
| `office` 办公 | winword / excel / powerpnt / wps / notion / onenote | 坐椅子敲键盘 | `isSitting=true` → Sitting 状态 | 缺椅子/键盘道具与敲键盘动画 |
| `devtool` 写代码 | code / devenv / obsidian / typora / pycharm / cursor / notepad / vim … | 坐着打字 | `isSitting=true` → Sitting 状态 | 缺键盘道具与打字动画 |
| `media` 唱歌 | potplayer / vlc / cloudmusic / spotify / bilibili … | 拿麦克风唱歌 | `isTalking=true` → Talk 状态 | 缺麦克风道具与唱歌动画 |
| `game` 打游戏 | steam / genshinimpact / cs2 / dota / minecraft … | 手柄游玩 | `isDancing=true` → Dance 状态（用舞蹈片段代替） | 缺手柄道具与打游戏动画 |
| `chat` 聊天 | wechat / qq / discord / telegram … | 说话 | `isTalking=true` → Talk 状态 | 无需占位 |
| `browser` 逛网页 | chrome / msedge / firefox / brave … | 待机 + 吐槽表情 | 空闲轮播 | 无需占位 |
| `other` 空闲 | 其余 | 空闲轮播（12–26 秒换一次，不连播） | 导演自己轮播 `IdleIndex` | 无 |

JSON 结构（`app_motions.json` 的 `presets`）：

```json
"office": {
  "label": "办公",
  "animation": { "sit": true, "talk": false, "dance": false },
  "prop": "chair_keyboard",
  "expression": "Joy",
  "placeholder": true,
  "note": "缺少椅子/键盘与敲键盘动画：先用坐姿待机代替"
}
```

字段：
- `animation.sit / talk / dance`：分别驱动 Animator 的 `isSitting` / `isTalking` / `isDancing`
- `prop`：期望道具 id（见下一节）
- `expression`：切换到这个分组时播放一次的表情（Joy/Fun/Angry/Sorrow）
- `placeholder` + `note`：资源不足时的标注，会打进 Player.log

优先级（导演不抢的情况）：
拖拽 / 坐窗口 / 睡觉 / 长按 / 菜单打开 / 正在说话（TTS）> App 预设 > 空闲轮播。

---

## 四、素材补齐方法（不用改代码）

**道具**：把预制体放到 `Assets/Resources/AppProps/<id>.prefab`，id 对应配置里的 `prop`：

```
Assets/Resources/AppProps/keyboard.prefab       → devtool
Assets/Resources/AppProps/chair_keyboard.prefab → office
Assets/Resources/AppProps/microphone.prefab     → media
Assets/Resources/AppProps/controller.prefab     → game
```

运行时会被实例化并挂到 `RightHand` 骨骼，位置/旋转归零。放入后重新打开桌宠即生效，
日志会从「道具缺失」变成「道具已挂载：xxx」。当前这 4 个都还没有，所以是占位状态。

**动画**：现有 Controller 里没有「打字 / 唱歌」片段。补齐方式二选一：

1. 把动画片段做成 `Sitting` / `Talk` 状态的新子状态（需要在 Unity 编辑器里改 Controller，
   这部分无法在运行时完成）；
2. 或者只把更合适的片段塞进现有状态，动作导演不用改——它只负责切换 `isSitting`/`isTalking`。

在本轮之前，动作导演**只使用现有参数**，不新增 Animator 参数，所以不需要动 Controller。

---

## 五、久未互动：自动待机语音 + 动作

- **语音**：`CompanionIdleVoice` 按 `voice_interactions.json` 的 `idle` 节奏触发。
  - 默认开启大模型生成（`/api/idle/line?generate=1`）：按人设 + 当前 App 场景现生成一句；
  - 服务端预算守卫：最短 90 秒一次、每小时最多 10 句；失败/超预算自动回落到台词池；
  - 面板「AI 生成本人设待机台词」可关闭，改回固定台词池。
- **动作**：每次待机语音触发时，动作导演执行一次「待机手势」
  （换一个空闲片段，日志 `[AppMotion] 待机手势 idleIndex=N`），20 秒内不重复做。
- 判定「没互动」：用户至少 `require_idle_seconds`（默认 60s）没点/没拖；正在说话、拖拽、
  菜单打开、睡觉时不触发。

---

## 六、接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/motion/current` | 当前 App → 动作预设（服务端探测前台进程） |
| GET | `/api/motion/config` | 轮询间隔 / 保持时长 / 手势间隔 |
| POST | `/api/motion/config` | 修改上面三个节奏值 |
| GET | `/api/idle/line?...&generate=1` | 待机台词（LLM 优先生成，失败回落台词池） |

---

## 七、排查

| 现象 | 检查 |
|---|---|
| 动作不随 App 变化 | 设置页「App 动作」是否勾选；`Player.log` 是否有 `[AppMotion] 已接管动作`；`/api/motion/current` 返回的 `category` 是否符合预期 |
| 一直停在 other | 前台进程名没匹配到 `voice_interactions.json` 的 apps 列表；用 `curl /api/motion/current` 看 `app` 字段实际值 |
| 该坐着却在站着 | 看日志 `应用动作 sit=True` 后 1 秒的 `当前动画状态=` 是否为 `Sitting`；若为 `Intro`，说明还在开场动画，等几秒 |
| 长按没反应 | 按住必须在角色身上；看 `[CompanionTapVoice] 长按：进入拖拽状态` |
| 待机一直不说话 | 依次检查：语音朗读、待机语音、`idle.quiet_hours`（23:00-08:00 静默）、`min_gap_seconds` |
| 日志里 `跳过: min_gap` | 服务端守卫在起作用，属正常 |
