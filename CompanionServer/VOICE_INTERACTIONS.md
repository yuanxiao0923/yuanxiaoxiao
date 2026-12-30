# 部位语音 / 待机语音 配置说明

本文对应 `CompanionServer/voice_interactions.json`，以及 Unity 端的
`CompanionTapVoice.cs`（点击部位）与 `CompanionIdleVoice.cs`（待机）。

设计前提：**台词、部位半径、App 分组、触发节奏全部在服务端配置里**。
改配置不需要重新构建桌宠，也不需要重启服务（按文件 mtime 热加载）。

---

## 一、三条链路

```
① 点击部位
   Unity 用 Humanoid 骨骼做屏幕命中（head / chest / leftHand …）
     → GET /api/touch/line?part=head
     → 返回 {text, category, expression}
     → IVoiceSink 朗读 + CompanionReaction 表情

② 待机说话
   Unity 计时（间隔可配）→ GET /api/idle/line（带前台进程名）
     → 服务端按 apps 规则归类（devtool / browser / game …）
     → 返回该人设在该场景下的一句台词
     → 朗读 + 表情

③ 配置来源（优先级从高到低）
   人设文件 personas/<id>.json 的 touch_lines / idle_app_lines
     > voice_interactions.json 的 lines
     > 人设 tap_lines / idle_lines
     > 代码内置兜底
```

---

## 二、部位表（默认值，13 个）

`radius` 是**占角色屏幕高度的比例**：`0.15` 表示角色高度 15% 的圆。
`priority` 只在两个部位得分几乎相同时用来决出胜负（越大越优先）。

| key | 名称 | 骨骼 | radius | priority | 表情 | 韵律 |
|---|---|---|---|---|---|---|
| leftHand | 左手 | LeftHand | 0.08 | 100 | Joy | tap |
| rightHand | 右手 | RightHand | 0.08 | 100 | Joy | tap |
| head | 头顶 | Head | 0.15 | 95 | Joy | chat |
| neck | 脖子 | Neck | 0.10 | 90 | Sorrow | tap |
| leftArm | 左手臂 | LeftLowerArm / LeftUpperArm | 0.09 | 80 | Joy | tap |
| rightArm | 右手臂 | RightLowerArm / RightUpperArm | 0.09 | 80 | Joy | tap |
| feet | 脚 | LeftFoot / RightFoot | 0.09 | 75 | Fun | tap |
| leftLeg | 左腿 | LeftLowerLeg / LeftUpperLeg | 0.10 | 70 | Angry | tap |
| rightLeg | 右腿 | RightLowerLeg / RightUpperLeg | 0.10 | 70 | Angry | tap |
| chest | 胸口 | UpperChest / Chest | 0.16 | 60 | Joy | chat |
| belly | 肚子 | Spine | 0.16 | 55 | Fun | game |
| hip | 腰 | Hips | 0.16 | 50 | Angry | tap |
| body | 身体（兜底） | 无（用整体包围盒） | — | 1 | Joy | tap |

命中规则：

1. 鼠标必须落在角色包围盒（外扩 26px）内，否则不算点到角色；
2. 对每个部位投影骨骼点到屏幕，距离小于 `radius × 角色屏幕高度` 才算命中；
3. 多个部位都命中时，取「距离 / 半径」最小的那个（手、头这类小部位更容易赢）；
4. 在角色范围内但没碰到任何骨骼 → 退回 `body`；
5. 部位被删掉时自动退回 `body`，不会报错。

**调参技巧**：老点不中就把对应 `radius` 调大（如 0.08 → 0.12）；
误判太多就调小；想让某部位优先，把 `priority` 调高。

`body` 的 `bones` 留空，它只作为兜底，不参与点命中。

---

## 三、App 分组表（默认 8 组）

匹配方式：进程名（小写）**包含** `match` 里任意一项，取最长匹配项。
进程名由服务端 `GetForegroundWindow` 读取，**只读进程名，不读窗口标题/内容**。

| key | 名称 | 匹配（包含即命中） | 韵律 |
|---|---|---|---|
| devtool | 写代码 | code / devenv / obsidian / typora / sublime / pycharm / goland / clion / rider / cursor / vim / emacs | devtool |
| browser | 逛网页 | chrome / msedge / firefox / brave / opera | browser |
| game | 打游戏 | steam / genshinimpact / yuanshen / cs2 / dota / league of legends / minecraft / eldenring / valorant / 原神 | game |
| chat | 聊天 | wechat / qq / telegram / discord / dingtalk / feishu / lark / slack | chat |
| office | 办公 | winword / excel / powerpnt / wps / notion / onenote | office |
| media | 看视频听歌 | potplayer / vlc / cloudmusic / spotify / mpc-hc / bilibili | media |
| other | 其他（兜底） | 空 match | other |

新增一个分组：在 `apps` 里加一段，填 `label / match / category / expression / lines` 即可。
`other` 请保留，它是未匹配时的兜底。

---

## 四、人设覆盖（同一个人设不同台词）

`personas/<id>.json` 里加两个可选字段（编辑器不会覆盖它们）：

```json
{
  "touch_lines": {
    "head": ["唔……头顶被摸得暖暖的。", "摸头可以，但别弄乱我的头发呀。"],
    "hip":  ["这里、不、可、以。"],
    "body": ["哼，总算想起我啦？"]
  },
  "idle_app_lines": {
    "devtool": ["这段代码写了好久了吧，喝口水呀。"],
    "browser": ["又在网上逛……看到什么好玩的啦？"]
  }
}
```

规则：

- 只写你想改的 key，没写的沿用 `voice_interactions.json` 的默认台词；
- 部位 key 与 `parts` 一一对应；App key 与 `apps` 一一对应；
- 换人设（面板「人设」页切换）后立即生效，**不用重启桌宠**；
- 台词越短越好（建议 ≤ 22 字），否则 TTS 合成慢、字幕长。

---

## 五、待机节奏（间隔可自由配置）

`voice_interactions.json` 的 `idle` 段：

| 字段 | 含义 | 默认 | 允许范围 |
|---|---|---|---|
| enabled | 服务端总开关 | true | true/false |
| interval_seconds | 基础间隔 | 180 | 10–7200 |
| jitter_seconds | 随机抖动（±） | 45 | 0–1800 |
| min_gap_seconds | 两句之间最短间隔 | 45 | 5–3600 |
| require_idle_seconds | 用户至少多久没碰桌宠 | 60 | 0–3600 |
| quiet_hours | 静默时段（支持跨零点） | 23:00-08:00 | `HH:MM-HH:MM` |
| max_per_hour | 每小时上限 | 6 | 0–60 |

实际间隔 = `interval_seconds ± jitter_seconds`（随机），且受 `min_gap_seconds`、
`max_per_hour`、`quiet_hours`、`require_idle_seconds` 四道守卫约束。

三种改法（任选其一，都立即生效）：

1. **面板**：设置页 →「待机语音（按 App）」勾选 → 右侧「间隔(秒)」改完回车；
2. **接口**：`POST /api/idle/config`，body 例 `{"interval_seconds":120}`；
3. **文件**：直接编辑 `voice_interactions.json` 的 `idle` 段保存。

生效范围：Unity 端每 60 秒同步一次节奏配置；服务端守卫实时生效。

---

## 六、接口清单

| 方法 | 路径 | 作用 |
|---|---|---|
| GET | `/api/voice/map` | 部位几何（骨骼/半径/优先级）+ App 分组 + 节奏配置 |
| GET | `/api/touch/line?persona_id=&part=` | 某部位的台词 + 表情 |
| GET | `/api/idle/line?persona_id=&app=&idle_seconds=` | 待机台词；`app` 留空则服务端自探测 |
| GET | `/api/idle/config` | 读取待机节奏 |
| POST | `/api/idle/config` | 修改待机节奏（只接受 idle 段字段） |
| GET | `/api/voice/stats` | 诊断：上次待机间隔、近一小时条数（不含用户内容） |

返回示例：

```json
{"persona_id":"lazuli","part":"head","part_label":"头顶",
 "text":"摸头可以，但别弄乱我的头发呀。","category":"chat",
 "expression":"Joy","app":"","source":"persona"}
```

`source` 说明这句从哪来：`persona`（人设覆盖）/ `config`（配置文件默认）/
`persona:tap_lines`、`persona:idle_lines`（旧字段兜底）。

---

## 七、排查

| 现象 | 检查 |
|---|---|
| 点部位没反应 | 设置页「语音朗读」是否勾选；`Player.log` 有没有 `[CompanionTapVoice] 部位配置已加载: 13 个`；点位是否落在角色包围盒内 |
| 部位总是 body | `radius` 太小或骨骼名写错（必须是 Unity HumanBodyBones 名）；看日志里实际命中的 key |
| 待机不说话 | ①设置页「待机语音」勾选 ②「语音朗读」勾选 ③`voice_interactions.json` 的 `idle.enabled=true` ④是否在 `quiet_hours` ⑤`min_gap_seconds` 是否太大 |
| 待机被阻断 | `Player.log` 出现 `[CompanionIdleVoice] 待机被阻断: speaking/dragging/menu/sleeping`，按原因处理 |
| 服务吞掉了 | `CompanionServer/logs/companion.log` 出现 `idle line app=... state=...` 说明服务端选句成功；没有则查 Unity 是否发出请求 |
| 有文字没声音 | 8765 语音网关与 9880 GPT-SoVITS 是否在跑；`curl 127.0.0.1:8765/health` 看 `upstream` |

日志关键字：

```
[CompanionTapVoice] 部位配置已加载: 13 个
[CompanionTapVoice] 头顶(head) -> 摸头可以，但别弄乱我的头发呀。
[CompanionIdleVoice] 节奏配置: 间隔 180s ±45s, 最短间隔 45s, 静默 23:00-08:00
[CompanionIdleVoice] browser -> 又在网上逛……看到什么好玩的啦？
[CompanionIdleVoice] 跳过: quiet_hours
```
