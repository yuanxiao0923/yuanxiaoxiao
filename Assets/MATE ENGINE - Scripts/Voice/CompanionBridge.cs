using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace MateEngine.Companion
{
    /// <summary>
    /// 陪伴互动总控：只与本地 CompanionServer 通信，不直连任何外部 API。
    /// 负责：会话、打字对话、主动触发轮询、App 事件上报、回复呈现、语音出口。
    /// </summary>
    public class CompanionBridge : MonoBehaviour
    {
        public static CompanionBridge Instance { get; private set; }

        [Header("本地服务")]
        public string baseUrl = "http://127.0.0.1:8766";
        [Tooltip("本地服务访问口令，对应服务端 COMPANION_API_KEY；不是大模型密钥")]
        public string apiKey = "";

        [Header("角色")]
        public string personaId = "lazuli";

        [Header("主动触发")]
        public bool enableProactive = false;
        [Range(5f, 600f)] public float proactivePollSeconds = 30f;

        [Header("语音")]
        public string voiceSlot = "lazuli_v1";
        public bool speakReply = false; // 由设置页的「语音朗读」开关控制

        /// <summary>收到角色回复时触发，UI 气泡订阅此事件。</summary>
        public event Action<string> OnReply;
        public event Action<string> OnError;

        private IVoiceSink voiceSink;
        private string sessionId = "";
        private bool busy;
        private bool voiceTurn;
        public int TurnVersion { get; private set; }
        public bool CanReact => !busy && !CompanionVoiceSink.VoiceTurnActive() &&
            !(CompanionVoiceSink.Instance && CompanionVoiceSink.Instance.IsBusy);
        private bool appWired;

        public string SessionId => sessionId;

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            CaptionsEnabled = PlayerPrefs.GetInt(CaptionKey,1)!=0;
            voiceSink = new NullVoiceSink();
            voiceSink.VoiceSlot = voiceSlot;
        }

        void Start()
        {
            StartCoroutine(CreateSession());
            StartCoroutine(ProactiveLoop());
        }

        /// <summary>注入真实语音实现；不注入即保持静音。</summary>
        public void SetVoiceSink(IVoiceSink sink)
        {
            voiceSink = sink ?? new NullVoiceSink();
            voiceSink.VoiceSlot = voiceSlot;
        }

        // ---------------- 会话 ----------------

        private int sessionGeneration;
        IEnumerator CreateSession() { yield return CreateSession(null); }

        IEnumerator CreateSession(Action onDone)
        {
            int generation = ++sessionGeneration;
            int retry = 0;
            while (generation == sessionGeneration)
            {
                string sessionPath = "/api/session?persona_id=" + UnityWebRequest.EscapeURL(personaId);
                if (LocalEndpoint(sessionPath, out var local))
                {
                    string id = "";
                    yield return LocalJson(local, "{}", 5000, (ok, json, err) =>
                    {
                        if (ok) id = ReadJsonString(json, "session_id");
                    });
                    if (generation != sessionGeneration) yield break;
                    if (!string.IsNullOrEmpty(id))
                    {
                        sessionId = id;
                        onDone?.Invoke();
                        yield break;
                    }
                }
                else using (var req = UnityWebRequest.PostWwwForm(
                           Url("/api/session?persona_id=" + UnityWebRequest.EscapeURL(personaId)), ""))
                {
                    ApplyAuth(req);
                    req.timeout = 5;
                    yield return req.SendWebRequest();
                    if (generation != sessionGeneration) yield break;
                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        sessionId = ReadJsonString(req.downloadHandler.text, "session_id");
                        if (!string.IsNullOrEmpty(sessionId))
                        {
                            onDone?.Invoke();
                            yield break;
                        }
                    }
                    if (req.responseCode >= 400 && req.responseCode < 500)
                    {
                        OnError?.Invoke("创建会话失败：" + req.error);
                        yield break;
                    }
                }
                if (retry == 0) OnError?.Invoke("等待本地对话服务启动，正在重连…");
                retry = Math.Min(retry + 1, 5);
                yield return new WaitForSecondsRealtime(retry);
            }
        }

        IEnumerator ProactiveLoop()
        {
            while (true)
            {
                yield return new WaitForSeconds(Mathf.Max(5f, proactivePollSeconds));
                if (!enableProactive || string.IsNullOrEmpty(sessionId) || busy) continue;

                int generation = sessionGeneration;
                var body = new Dictionary<string, object>
                {
                    { "session_id", sessionId },
                    { "persona_id", personaId },
                    { "reason", "idle" }
                };
                yield return PostJson("/api/proactive", body, (ok, json, err) =>
                {
                    if (generation != sessionGeneration) return;
                    if (!ok) { OnError?.Invoke("proactive: " + err); return; }
                    if (!ReadJsonBool(json, "fired")) return; // gate 未通过，服务端未消耗额度
                    Deliver(ReadJsonString(json, "reply"));
                });
            }
        }

        /// <summary>用户打字提交。UI 输入框调用此方法即可。</summary>
        public void SubmitText(string text)
        {
            TrySubmitText(text);
        }

        public bool TrySubmitText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (busy || string.IsNullOrEmpty(sessionId))
            {
                OnError?.Invoke(busy ? "上一条还在回复，请稍后再发送。"
                                    : "会话尚未连接，请稍后再发送。");
                return false;
            }
            StartCoroutine(Chat(text, null));
            return true;
        }

        /// <summary>切换人设。会为新人设新建会话，回调返回新人设 id。</summary>
        public void SwitchPersona(string newId, Action<string> onDone)
        {
            if (string.IsNullOrWhiteSpace(newId)) { onDone?.Invoke(personaId); return; }
            TurnVersion++;
            busy = false;
            voiceSink?.Stop();
            personaId = newId.Trim();
            sessionId = "";
            if (voiceSink != null) voiceSink.VoiceSlot = voiceSlot;
            if (Instance != null) Instance.personaId = personaId;
            StartCoroutine(CreateSession(() => onDone?.Invoke(personaId)));
        }

        // ---------------- 读取 ----------------

        /// <summary>读取当前会话的历史消息。</summary>
        public void LoadHistory(Action<List<ChatLine>> onLoaded)
        {
            var lines = new List<ChatLine>();
            if (string.IsNullOrEmpty(sessionId)) { onLoaded?.Invoke(lines); return; }
            int generation = sessionGeneration;
            string path = "/api/history?session_id=" + UnityWebRequest.EscapeURL(sessionId) + "&limit=100";
            StartCoroutine(GetJson(path, (ok, json, err) =>
            {
                if (generation != sessionGeneration) return;
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] history failed: " + err);
                    onLoaded?.Invoke(lines);
                    return;
                }
                var root = MiniJson.AsDict(MiniJson.Parse(json));
                foreach (var item in MiniJson.AsList(root != null && root.ContainsKey("messages") ? root["messages"] : null)
                                   ?? new List<object>())
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string content = MiniJson.Str(d, "content");
                    if (string.IsNullOrEmpty(content)) continue;
                    lines.Add(new ChatLine
                    {
                        role = MiniJson.Str(d, "role"),
                        content = content,
                        source = MiniJson.Str(d, "source")
                    });
                }
                onLoaded?.Invoke(lines);
            }));
        }

        readonly Dictionary<string,string> names = new Dictionary<string,string>();
        public string DisplayName(string id) => names.TryGetValue(id,out var name) ? name : id;
        public void RememberName(string id,string name) { if (!string.IsNullOrWhiteSpace(name)) names[id]=name; }
        public void LoadPersonas(Action<List<string>> onLoaded)
        {
            var ids = new List<string>();
            StartCoroutine(GetJson("/api/personas", (ok, json, err) =>
            {
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] personas failed: " + err);
                    onLoaded?.Invoke(ids);
                    return;
                }
                var root = MiniJson.AsDict(MiniJson.Parse(json));
                foreach (var item in MiniJson.AsList(root != null && root.ContainsKey("personas") ? root["personas"] : null)
                                   ?? new List<object>())
                {
                    var d = item as Dictionary<string, object>;
                    string id = d != null ? MiniJson.Str(d, "id") : null;
                    if (!string.IsNullOrEmpty(id)) { ids.Add(id); RememberName(id,MiniJson.Str(d,"name")); }
                }
                onLoaded?.Invoke(ids);
            }));
        }

        /// <summary>运行时设置（空闲/冷却/静默时段/白名单）。值统一转成字符串给输入框。</summary>
        public void LoadSettings(Action<Dictionary<string, string>> onLoaded)
        {
            var map = new Dictionary<string, string>();
            StartCoroutine(GetJson("/api/settings", (ok, json, err) =>
            {
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] settings failed: " + err);
                    onLoaded?.Invoke(map);
                    return;
                }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                if (d != null)
                {
                    foreach (var kv in d)
                        map[kv.Key] = FormatSettingValue(kv.Value);
                }
                onLoaded?.Invoke(map);
            }));
        }

        public void SaveSettings(Dictionary<string, string> values, Action<bool> onDone = null)
        {
            var body = new Dictionary<string, object>();
            foreach (var kv in values)
            {
                string key = kv.Key;
                string raw = kv.Value ?? "";
                if (key == "allowed_apps")
                {
                    var list = new List<string>();
                    foreach (var part in raw.Split(','))
                        if (!string.IsNullOrWhiteSpace(part)) list.Add(part.Trim());
                    body[key] = list;
                }
                else if (key == "quiet_hours")
                {
                    body[key] = raw.Trim();
                }
                else if (float.TryParse(raw, out float num))
                {
                    body[key] = num;
                }
                else
                {
                    body[key] = raw.Trim();
                }
            }
            StartCoroutine(PostJson("/api/settings", body, (ok, json, err) =>
            {
                if (!ok) OnError?.Invoke("settings: " + err);
                onDone?.Invoke(ok);
            }));
        }

        /// <summary>读取大模型配置（只含非敏感元数据，密钥永不回传）。</summary>
        public void LoadLlmConfig(Action<LlmConfig> onLoaded)
        {
            StartCoroutine(GetJson("/api/llm", (ok, json, err) =>
            {
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] llm config failed: " + err);
                    onLoaded?.Invoke(null);
                    return;
                }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                var cfg = new LlmConfig
                {
                    provider = MiniJson.Str(d, "provider", "mock"),
                    model = MiniJson.Str(d, "model"),
                    baseUrl = MiniJson.Str(d, "base_url"),
                    keyConfigured = MiniJson.Bool(d, "key_configured")
                };
                if (d != null && d.ContainsKey("providers"))
                {
                    foreach (var item in MiniJson.AsList(d["providers"]) ?? new List<object>())
                    {
                        var p = item as Dictionary<string, object>;
                        if (p == null) continue;
                        cfg.providers.Add(new ProviderInfo
                        {
                            id = MiniJson.Str(p, "id"),
                            name = MiniJson.Str(p, "name"),
                            defaultModel = MiniJson.Str(p, "default_model"),
                            keyConfigured = MiniJson.Bool(p, "key_configured")
                        });
                    }
                }
                onLoaded?.Invoke(cfg);
            }));
        }

        /// <summary>保存模型配置。apiKey 留空表示保持服务端已存的密钥不变。</summary>
        public void SaveLlmConfig(string provider, string apiKey, string model, string baseUrl, Action<bool, string> onDone)
        {
            var body = new Dictionary<string, object>
            {
                { "provider", provider ?? "" },
                { "api_key", apiKey ?? "" },
                { "model", model ?? "" },
                { "base_url", baseUrl ?? "" }
            };
            StartCoroutine(PostJson("/api/llm", body, (ok, json, err) =>
            {
                if (!ok)
                {
                    onDone?.Invoke(false, "保存失败：" + err);
                    return;
                }
                onDone?.Invoke(true, "已保存");
            }));
        }

        /// <summary>连通性自检（脱敏结果）。</summary>
        public void TestLlm(Action<bool, string> onDone)
        {
            var body = new Dictionary<string, object>();
            StartCoroutine(PostJson("/api/llm/test", body, (ok, json, err) =>
            {
                if (!ok) { onDone?.Invoke(false, "请求失败：" + err); return; }
                bool fine = ReadJsonBool(json, "ok");
                string msg = ReadJsonString(json, "message") ?? "";
                onDone?.Invoke(fine, msg);
            }));
        }

        // ---------------- 事件与语音 ----------------

        /// <summary>App 状态事件上报（由 AppStateWatcher 订阅）。</summary>
        public void ReportAppEvent(string appName, string kind)
        {
            if (string.IsNullOrEmpty(sessionId) || busy) return;
            int generation = sessionGeneration;
            var ctx = new Dictionary<string, object> { { "app_name", appName }, { "kind", kind } };
            var body = new Dictionary<string, object>
            {
                { "session_id", sessionId },
                { "persona_id", personaId },
                { "reason", "app_event" },
                { "app_ctx", ctx }
            };
            StartCoroutine(PostJson("/api/proactive", body, (ok, json, err) =>
            {
                if (generation != sessionGeneration) return;
                if (!ok) { OnError?.Invoke("app_event: " + err); return; }
                if (ReadJsonBool(json, "fired")) Deliver(ReadJsonString(json, "reply"));
            }));
        }

        /// <summary>分类反应的语音出口。category 只影响韵律（语速/情绪强度），不换音色。</summary>
        public void SpeakReaction(string text, string category = null)
        {
            if (!speakReply || voiceSink == null || string.IsNullOrEmpty(text) || !CanReact) return;
            try
            {
                voiceSink.Stop();
                var aware = voiceSink as ICategoryVoiceSink;
                if (aware != null) aware.SetCategory(category);
                voiceSink.Speak(text);
            }
            catch (Exception e) { Debug.LogWarning("[CompanionBridge] voice sink: " + e.Message); }
        }

        /// <summary>把新进程名交给本地服务分类，返回类型与符合人设的反应短句。</summary>
        public void ClassifyApp(string appName, Action<AppClassification> onDone)
        {
            if (string.IsNullOrWhiteSpace(appName)) { onDone?.Invoke(null); return; }
            int generation = sessionGeneration;
            var body = new Dictionary<string, object>
            {
                { "app_name", appName },
                { "persona_id", personaId }
            };
            StartCoroutine(PostJson("/api/app/classify", body, (ok, json, err) =>
            {
                if (generation != sessionGeneration) { onDone?.Invoke(null); return; }
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] classify failed: " + err);
                    onDone?.Invoke(new AppClassification
                    {
                        appName = appName, category = "unknown", label = "未知", source = "error"
                    });
                    return;
                }
                onDone?.Invoke(ParseClassification(json, appName));
            }));
        }

        /// <summary>兼容旧调用：拉取当前人设的点击台词。部位语音已改用 /api/touch/line。</summary>
        public void LoadTapLines(Action<List<string>> onLoaded)
        {
            int generation = sessionGeneration;
            StartCoroutine(GetJson("/api/tap/lines?persona_id=" + UnityWebRequest.EscapeURL(personaId),
                (ok, json, err) =>
                {
                    if (generation != sessionGeneration) return;
                    if (!ok)
                    {
                        Debug.LogWarning("[CompanionBridge] tap lines failed: " + err);
                        onLoaded?.Invoke(new List<string>());
                        return;
                    }
                    onLoaded?.Invoke(ParsePlainStringArray(json, "lines"));
                }));
        }

        // ---------------- 人设详情 ----------------

        /// <summary>读取当前人设可编辑字段。</summary>
        public void LoadPersonaDetail(string personaId, Action<PersonaDetail> onLoaded)
        {
            StartCoroutine(GetJson("/api/persona/detail?persona_id=" + UnityWebRequest.EscapeURL(personaId),
                (ok, json, err) =>
                {
                    if (!ok)
                    {
                        OnError?.Invoke("persona detail: " + err);
                        onLoaded?.Invoke(null);
                        return;
                    }
                    var d = MiniJson.AsDict(MiniJson.Parse(json));
                    onLoaded?.Invoke(new PersonaDetail
                    {
                        id = MiniJson.Str(d, "id", personaId),
                        name = MiniJson.Str(d, "name"),
                        system = MiniJson.Str(d, "system"),
                        tone = MiniJson.Str(d, "tone"),
                        speaking_style = MiniJson.StrList(d, "speaking_style"),
                        boundaries = MiniJson.StrList(d, "boundaries")
                    });
                }));
        }

        /// <summary>保存人设编辑。失败时第二个参数是服务端的可读原因。</summary>
        public void SavePersonaDetail(PersonaDetail d, Action<bool, string> onDone)
        {
            if (d == null) { onDone?.Invoke(false, "数据为空"); return; }
            var body = new Dictionary<string, object>
            {
                { "persona_id", string.IsNullOrEmpty(d.id) ? personaId : d.id },
                { "name", d.name },
                { "system", d.system },
                { "tone", d.tone },
                { "speaking_style", d.speaking_style },
                { "boundaries", d.boundaries }
            };
            StartCoroutine(PostJson("/api/persona/save", body, (ok, json, err) =>
            {
                if (!ok)
                {
                    string reason = ReadJsonString(json, "detail") ?? err;
                    onDone?.Invoke(false, string.IsNullOrEmpty(reason) ? "请检查输入" : reason);
                    return;
                }
                onDone?.Invoke(true, "");
            }));
        }

        /// <summary>恢复出厂人设。失败时第二个参数是可读原因。</summary>
        public void ResetPersona(string personaId, Action<bool, string> onDone)
        {
            var body = new Dictionary<string, object>
            {
                { "persona_id", string.IsNullOrEmpty(personaId) ? this.personaId : personaId }
            };
            StartCoroutine(PostJson("/api/persona/reset", body, (ok, json, err) =>
            {
                if (!ok) { onDone?.Invoke(false, err); return; }
                onDone?.Invoke(true, "");
            }));
        }

        // ---------------- 部位语音 / 待机语音（voice_interactions.json） ----------------

        /// <summary>拉取部位几何与 App 分组配置（/api/voice/map）。失败返回空表，由调用方用内置兜底。</summary>
        public void LoadVoiceMap(Action<List<VoicePart>> onLoaded)
        {
            StartCoroutine(GetJson("/api/voice/map", (ok, json, err) =>
            {
                var parts = new List<VoicePart>();
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] voice map failed: " + err);
                    onLoaded?.Invoke(parts);
                    return;
                }
                var root = MiniJson.AsDict(MiniJson.Parse(json));
                foreach (var item in MiniJson.AsList(root != null && root.ContainsKey("parts") ? root["parts"] : null)
                                   ?? new List<object>())
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    var p = new VoicePart
                    {
                        key = MiniJson.Str(d, "key"),
                        label = MiniJson.Str(d, "label"),
                        bones = MiniJson.StrList(d, "bones"),
                        radius = (float)MiniJson.Num(d, "radius", 0.1),
                        priority = MiniJson.Int(d, "priority")
                    };
                    if (!string.IsNullOrEmpty(p.key)) parts.Add(p);
                }
                onLoaded?.Invoke(parts);
            }));
        }

        /// <summary>点击某个部位要播的台词。part 由 Unity 端按骨骼命中算出（head/chest/leftHand…）。</summary>
        public void TouchLine(string part, Action<VoiceLine> onDone)
        {
            int generation = sessionGeneration;
            string url = "/api/touch/line?persona_id=" + UnityWebRequest.EscapeURL(personaId)
                       + "&part=" + UnityWebRequest.EscapeURL(part ?? "body");
            StartCoroutine(GetJson(url, (ok, json, err) =>
            {
                if (generation != sessionGeneration) { onDone?.Invoke(null); return; }
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] touch line failed: " + err);
                    onDone?.Invoke(null);
                    return;
                }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                var line = new VoiceLine
                {
                    text = MiniJson.Str(d, "text"),
                    part = MiniJson.Str(d, "part", part ?? "body"),
                    partLabel = MiniJson.Str(d, "part_label"),
                    category = MiniJson.Str(d, "category", "tap"),
                    expression = MiniJson.Str(d, "expression"),
                    source = MiniJson.Str(d, "source")
                };
                onDone?.Invoke(string.IsNullOrEmpty(line.text) ? null : line);
            }));
        }

        /// <summary>
        /// 待机语音。app 为空时由服务端自行探测前台进程名（只读进程名）。
        /// generate=true 时服务端优先用大模型按人设生成（有预算守卫），失败回落到台词池。
        /// fired=false 表示节奏守卫拦下（静默时段/最短间隔/每小时上限），属正常结果。
        /// </summary>
        public void IdleLine(string app, float idleSeconds, bool generate, Action<IdleLineResult> onDone)
        {
            int generation = sessionGeneration;
            string url = "/api/idle/line?persona_id=" + UnityWebRequest.EscapeURL(personaId);
            if (!string.IsNullOrEmpty(app)) url += "&app=" + UnityWebRequest.EscapeURL(app);
            if (idleSeconds >= 0f)
                url += "&idle_seconds=" + idleSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            if (generate) url += "&generate=1";
            StartCoroutine(GetJson(url, (ok, json, err) =>
            {
                if (generation != sessionGeneration) { onDone?.Invoke(null); return; }
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] idle line failed: " + err);
                    onDone?.Invoke(null);
                    return;
                }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                onDone?.Invoke(new IdleLineResult
                {
                    fired = MiniJson.Bool(d, "fired"),
                    reason = MiniJson.Str(d, "reason"),
                    text = MiniJson.Str(d, "text"),
                    app = MiniJson.Str(d, "app"),
                    appState = MiniJson.Str(d, "app_state"),
                    appLabel = MiniJson.Str(d, "app_label"),
                    category = MiniJson.Str(d, "category", "idle"),
                    expression = MiniJson.Str(d, "expression"),
                    source = MiniJson.Str(d, "source")
                });
            }));
        }

        /// <summary>读取待机语音节奏配置（间隔/抖动/静默时段）。</summary>
        public void LoadIdleTiming(Action<IdleTiming> onDone)
        {
            StartCoroutine(GetJson("/api/idle/config", (ok, json, err) =>
            {
                if (!ok) { onDone?.Invoke(null); return; }
                onDone?.Invoke(ParseIdleTiming(json));
            }));
        }

        /// <summary>保存待机间隔（其余节奏项保持文件里的值）。</summary>
        public void SaveIdleTiming(float intervalSeconds, Action<bool, IdleTiming> onDone)
        {
            var body = new Dictionary<string, object> { { "interval_seconds", intervalSeconds } };
            StartCoroutine(PostJson("/api/idle/config", body, (ok, json, err) =>
            {
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] save idle timing failed: " + err);
                    onDone?.Invoke(false, null);
                    return;
                }
                onDone?.Invoke(true, ParseIdleTiming(json));
            }));
        }

        // ---------------- 语音控制（唤醒词 / 打开应用 / 查询） ----------------

        /// <summary>读取语音控制配置（唤醒词 / 位置 / 应用登记）。</summary>
        public void LoadVoiceControl(Action<VoiceControlSettings> onDone)
        {
            StartCoroutine(GetJson("/api/voice/control/settings", (ok, json, err) =>
            {
                if (!ok) { onDone?.Invoke(null); return; }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                var wake = d != null && d.ContainsKey("wake") ? MiniJson.AsDict(d["wake"]) : null;
                var apps = d != null && d.ContainsKey("apps") ? MiniJson.AsDict(d["apps"]) : null;
                var s = new VoiceControlSettings
                {
                    wakePhrases = string.Join(",", MiniJson.StrList(wake, "phrases")),
                    appCount = MiniJson.Int(apps, "count")
                };
                onDone?.Invoke(s);
            }));
        }

        static string FormatApps(List<object> items)
        {
            if (items == null || items.Count == 0) return "";
            var parts = new List<string>();
            foreach (var item in items)
            {
                var app = item as Dictionary<string, object>;
                if (app == null) continue;
                string name = MiniJson.Str(app, "name");
                string path = MiniJson.Str(app, "path");
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(path)) parts.Add(name + "=" + path);
            }
            return string.Join(";", parts);
        }

        /// <summary>保存语音控制配置（现在只需要唤醒词）。失败时返回服务端的可读原因。</summary>
        public void SaveVoiceControl(string phrases, Action<bool, string> onDone)
        {
            var body = new Dictionary<string, object> { { "phrases", phrases ?? "" } };
            StartCoroutine(PostJson("/api/voice/control/settings", body, (ok, json, err) =>
            {
                if (!ok)
                {
                    string reason = ReadJsonString(json, "detail") ?? err;
                    onDone?.Invoke(false, string.IsNullOrEmpty(reason) ? "保存失败" : reason);
                    return;
                }
                onDone?.Invoke(true, "");
            }));
        }

        /// <summary>强制刷新系统应用索引（装了新软件后用）。回调 (ok, 数量, 错误信息)。</summary>
        public void RefreshAppIndex(Action<bool, int, string> onDone)
        {
            StartCoroutine(PostJson("/api/voice/control/apps/refresh", new Dictionary<string, object>(),
                (ok, json, err) =>
                {
                    if (!ok)
                    {
                        onDone?.Invoke(false, 0, err);
                        return;
                    }
                    var d = MiniJson.AsDict(MiniJson.Parse(json));
                    onDone?.Invoke(true, MiniJson.Int(d, "count"), "");
                }));
        }

        /// <summary>
        /// 一段语音 -> 文字 -> 指令。回调参数：(识别文本, 指令结果)。
        /// 识别服务不可用时识别文本为 null、结果为 null，由调用方提示原因。
        /// </summary>
        public void SttCommand(byte[] wav, Action<string, VoiceCommandResult> onDone)
        {
            StartCoroutine(SttCommandRoutine(wav, onDone));
        }

        IEnumerator SttCommandRoutine(byte[] wav, Action<string, VoiceCommandResult> onDone)
        {
            var form = new WWWForm();
            form.AddBinaryData("file", wav, "voice.wav", "audio/wav");
            string text = null;
            using (var req = UnityWebRequest.Post(Url("/api/voice/control/stt"), form))
            {
                ApplyAuth(req);
                req.timeout = 40;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning("[CompanionBridge] stt failed: " + req.error);
                    onDone?.Invoke(null, null);
                    yield break;
                }
                text = ReadJsonString(req.downloadHandler.text, "text");
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                onDone?.Invoke(text, new VoiceCommandResult { ok = false, reason = "empty_text", intent = "none" });
                yield break;
            }

            VoiceCommandResult result = null;
            yield return PostJson("/api/voice/control/command", new Dictionary<string, object> { { "text", text } },
                (ok, json, err) =>
                {
                    if (!ok)
                    {
                        result = new VoiceCommandResult { ok = false, reason = "command_failed", intent = "none" };
                        return;
                    }
                    var d = MiniJson.AsDict(MiniJson.Parse(json));
                    result = new VoiceCommandResult
                    {
                        ok = MiniJson.Bool(d, "ok"),
                        intent = MiniJson.Str(d, "intent", "none"),
                        spoken = MiniJson.Str(d, "spoken"),
                        detail = MiniJson.Str(d, "detail"),
                        reason = MiniJson.Str(d, "reason"),
                        wake = MiniJson.Str(d, "wake"),
                        text = MiniJson.Str(d, "text", text)
                    };
                });
            onDone?.Invoke(text, result);
        }

        // ---------------- 服务端语音 IO（sherpa-onnx KWS + SenseVoice） ----------------

        public void VoiceIoStart(string device, Action<bool, string> onDone)
        {
            // 始终带上 device：空字符串表示「跟随系统默认设备」
            var body = new Dictionary<string, object> { { "device", device ?? "" } };
            using (var client = System.Diagnostics.Process.GetCurrentProcess())
                body["client_pid"] = client.Id;
            StartCoroutine(PostJson("/api/voice/io/start", body, (ok, json, err) =>
                onDone?.Invoke(ok, ok ? "" : err)));
        }

        public void VoiceIoStop(Action<bool> onDone)
        {
            StartCoroutine(PostJson("/api/voice/io/stop", new Dictionary<string, object>(),
                (ok, json, err) => onDone?.Invoke(ok)));
        }

        public void GetVoiceIoStatus(Action<VoiceIoStatus> onDone)
        {
            StartCoroutine(GetJson("/api/voice/io/status", (ok, json, err) =>
            {
                if (!ok) { onDone?.Invoke(null); return; }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                var s = new VoiceIoStatus
                {
                    running = MiniJson.Bool(d, "running"),
                    state = MiniJson.Str(d, "state"),
                    device = MiniJson.Str(d, "device"),
                    lastWake = MiniJson.Str(d, "last_wake"),
                    lastText = MiniJson.Str(d, "last_text"),
                    lastReply = MiniJson.Str(d, "last_reply"),
                    error = MiniJson.Str(d, "error"),
                    kwsReady = MiniJson.Bool(d, "kws_ready"),
                    asrReady = MiniJson.Bool(d, "asr_ready"),
                    followDefault = MiniJson.Bool(d, "follow_default", true),
                    systemDefault = MiniJson.Str(d, "system_default"),
                    preferred = MiniJson.Str(d, "preferred")
                };
                foreach (var item in MiniJson.AsList(d != null && d.ContainsKey("devices") ? d["devices"] : null)
                                   ?? new List<object>())
                {
                    var dev = item as Dictionary<string, object>;
                    if (dev == null) continue;
                    s.devices.Add(new VoiceIoDevice
                    {
                        index = MiniJson.Int(dev, "index"),
                        name = MiniJson.Str(dev, "name"),
                        input = MiniJson.Int(dev, "input")
                    });
                }
                onDone?.Invoke(s);
            }));
        }

        // ---------------- App 动作（app_motions.json） ----------------

        /// <summary>当前 App 对应的动作预设（坐姿/说话/跳舞/道具 + 占位标记）。</summary>
        public void MotionCurrent(Action<MotionInfo> onDone)
        {
            StartCoroutine(GetJson("/api/motion/current", (ok, json, err) =>
            {
                if (!ok)
                {
                    Debug.LogWarning("[CompanionBridge] motion current failed: " + err);
                    onDone?.Invoke(null);
                    return;
                }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                onDone?.Invoke(new MotionInfo
                {
                    category = MiniJson.Str(d, "category", "other"),
                    label = MiniJson.Str(d, "label"),
                    sit = MiniJson.Bool(d, "sit"),
                    talk = MiniJson.Bool(d, "talk"),
                    dance = MiniJson.Bool(d, "dance"),
                    prop = MiniJson.Str(d, "prop"),
                    expression = MiniJson.Str(d, "expression"),
                    idleSeconds = (float)MiniJson.Num(d, "idle_seconds", -1),
                    placeholder = MiniJson.Bool(d, "placeholder"),
                    note = MiniJson.Str(d, "note"),
                    app = MiniJson.Str(d, "app"),
                    degraded = MiniJson.Bool(d, "degraded")
                });
            }));
        }

        /// <summary>动作节奏配置（轮询间隔 / 切走 App 后保持多久 / 待机手势间隔）。</summary>
        public void LoadMotionConfig(Action<MotionConfig> onDone)
        {
            StartCoroutine(GetJson("/api/motion/config", (ok, json, err) =>
            {
                if (!ok) { onDone?.Invoke(null); return; }
                var d = MiniJson.AsDict(MiniJson.Parse(json));
                onDone?.Invoke(new MotionConfig
                {
                    pollSeconds = (float)MiniJson.Num(d, "poll_seconds", 3),
                    releaseAfterSeconds = (float)MiniJson.Num(d, "release_after_seconds", 20),
                    idleGestureSeconds = (float)MiniJson.Num(d, "idle_gesture_seconds", 45)
                });
            }));
        }

        static IdleTiming ParseIdleTiming(string json)
        {
            var d = MiniJson.AsDict(MiniJson.Parse(json));
            return new IdleTiming
            {
                enabled = MiniJson.Bool(d, "enabled"),
                intervalSeconds = (float)MiniJson.Num(d, "interval_seconds", 180),
                jitterSeconds = (float)MiniJson.Num(d, "jitter_seconds", 45),
                minGapSeconds = (float)MiniJson.Num(d, "min_gap_seconds", 45),
                requireIdleSeconds = (float)MiniJson.Num(d, "require_idle_seconds", 60),
                quietHours = MiniJson.Str(d, "quiet_hours", ""),
                maxPerHour = MiniJson.Int(d, "max_per_hour", 6)
            };
        }

        // ---------------- 内部 ----------------

        static string FormatSettingValue(object v)
        {
            if (v == null) return "";
            if (v is List<object> list)
            {
                var parts = new List<string>();
                foreach (var item in list)
                {
                    var s = item as string ?? Convert.ToString(item, System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(s)) parts.Add(s);
                }
                return string.Join(",", parts);
            }
            if (v is bool b) return b ? "true" : "false";
            if (v is double dbl) return Math.Abs(dbl % 1) < 0.0001 ? ((long)dbl).ToString() : dbl.ToString("0.##");
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }

        static AppClassification ParseClassification(string json, string fallbackName)
        {
            var d = MiniJson.AsDict(MiniJson.Parse(json));
            var r = new AppClassification
            {
                appName = MiniJson.Str(d, "app_name", fallbackName),
                category = MiniJson.Str(d, "category", "unknown"),
                label = MiniJson.Str(d, "label", "未知"),
                reaction = MiniJson.Str(d, "reaction"),
                source = MiniJson.Str(d, "source"),
                cached = MiniJson.Bool(d, "cached"),
                confidence = (float)MiniJson.Num(d, "confidence")
            };
            if (string.IsNullOrEmpty(r.appName)) r.appName = fallbackName;
            if (string.IsNullOrEmpty(r.category)) r.category = "unknown";
            if (string.IsNullOrEmpty(r.label)) r.label = "未知";
            return r;
        }

        IEnumerator Chat(string text, Dictionary<string, object> appCtx)
        {
            int generation = sessionGeneration;
            TurnVersion++;
            if (speakReply) voiceSink?.Stop();
            busy = true;
            var body = new Dictionary<string, object>
            {
                { "session_id", sessionId },
                { "persona_id", personaId },
                { "text", text }
            };
            if (appCtx != null) body["app_ctx"] = appCtx;
            yield return PostJson("/api/chat", body, (ok, json, err) =>
            {
                if (generation != sessionGeneration) return;
                if (!ok) { OnError?.Invoke("chat: " + err); return; }
                Deliver(ReadJsonString(json, "reply"), text);
            });
            if (generation == sessionGeneration) busy = false;
        }

        void Deliver(string reply, string userText = "")
        {
            if (string.IsNullOrEmpty(reply)) return;
            MateEngine.Motion.CompanionPerformance.Instance?.Reply(reply, userText);
            OnReply?.Invoke(reply);                 // UI 气泡
            if (speakReply && (!string.IsNullOrEmpty(userText) || CanReact) && !CompanionVoiceSink.VoiceTurnActive())
            {
                voiceSink.Stop();
                var aware = voiceSink as ICategoryVoiceSink;
                if (aware != null) aware.SetCategory(null); // 聊天回复用默认韵律
                voiceSink.Speak(reply);
            }
        }

        void WireAppWatcher()
        {
            if (appWired || AppStateWatcher.Instance == null) return;
            appWired = true;
            AppStateWatcher.Instance.OnAppEvent += ReportAppEvent;
        }

        void Update()
        {
            bool active=CompanionVoiceSink.VoiceTurnActive();
            if (active && !voiceTurn)
            {
                TurnVersion++;
                wakeAt = Time.unscaledTime;
                captionUntil = 0;
                remoteSeq = -1;
                nextCaptionPoll = 0;
                var performance = MateEngine.Motion.CompanionPerformance.Instance;
                if (performance) performance.AcknowledgeWake();

                if (CompanionVoiceSink.Instance && CompanionVoiceSink.Instance.IsBusy)
                    CompanionVoiceSink.Instance.Stop();
            }
            if (!active && voiceTurn && remoteCaption) FinishCaption();
            voiceTurn=active;
            if (active && CaptionsEnabled && !checkingCaption && Time.unscaledTime >= nextCaptionPoll)
            {
                nextCaptionPoll = Time.unscaledTime + .10f;
                int version = TurnVersion;
                checkingCaption = true;
                StartCoroutine(GetJson("/api/voice/io/caption", (ok,json,error) =>
                {
                    checkingCaption = false;
                    if (!ok || !voiceTurn || version!=TurnVersion || !CaptionsEnabled) return;
                    var data = MiniJson.AsDict(MiniJson.Parse(json));
                    if (data==null) return;
                    int seq = MiniJson.Int(data,"seq");
                    if(seq==remoteSeq)return;
                    remoteSeq = seq;
                    string line = MiniJson.Str(data,"text");
                    if(!string.IsNullOrWhiteSpace(line))
                        ShowCaption(line, MiniJson.Int(data,"ms") / 1000f, true);
                    else if(remoteCaption)FinishCaption();
                }, 2));
            }
            if (!appWired && AppStateWatcher.Instance != null) WireAppWatcher();
        }

        const string CaptionKey = "companion.speechCaptions";
        public bool CaptionsEnabled { get; private set; }
        bool checkingCaption, remoteCaption;
        float captionUntil, captionAt, pageTime, nextCaptionPoll;
        int remoteSeq = -1;
        readonly List<string> captionPages = new List<string>();

        public void SetCaptions(bool on)
        {
            CaptionsEnabled = on;
            PlayerPrefs.SetInt(CaptionKey, on ? 1 : 0);
            PlayerPrefs.Save();
            if (!on)
            {
                captionUntil = 0;
                wakeAt = float.NegativeInfinity;
                remoteSeq = -1;
            }
        }

        public void FinishCaption()
        {
            remoteCaption = false;
            captionUntil = Mathf.Min(captionUntil, Time.unscaledTime+.55f);
        }

        public void ShowCaption(string line, float seconds, bool remote=false)
        {
            if (!CaptionsEnabled || string.IsNullOrWhiteSpace(line)) return;
            wakeAt = float.NegativeInfinity;
            captionAt = Time.unscaledTime;
            remoteCaption = remote;
            captionPages.Clear();
            string text = line.Trim().Replace('<','＜').Replace('>','＞').Replace('\n',' ').Replace('\r',' ');
            for (int start=0; start<text.Length;)
            {
                int end=Mathf.Min(text.Length,start+28);
                if (end<text.Length)
                {
                    for(int i=end-1;i>=start+15;i--)
                        if("，。！？、；,.!? ".IndexOf(text[i])>=0){end=i+1;break;}
                    if(char.IsHighSurrogate(text[end-1]))end--;
                }
                string pageText=text.Substring(start,end-start);
                if(pageText.Length>15)
                {
                    int middle=pageText.Length/2, split=middle;
                    for(int j=Mathf.Max(1,pageText.Length-15);j<=15;j++)
                        if("，。！？、；,.!? ".IndexOf(pageText[j-1])>=0 &&
                           Mathf.Abs(j-middle)<=3) { split=j;break; }
                    if(char.IsHighSurrogate(pageText[split-1]))split++;
                    pageText=pageText.Insert(split,"\n");
                }
                captionPages.Add(pageText);
                start=end;
            }
            float duration = seconds>0 ? seconds : Mathf.Max(1.5f,text.Length*.205f);
            pageTime = Mathf.Max(.8f,duration/captionPages.Count);
            captionUntil = captionAt+(remote ? 120f : duration+.55f);
        }

        const float WakeSeconds = 1.65f;
        float wakeAt = float.NegativeInfinity;
        Texture2D wakePill;
        GUIStyle wakeLabel;
        Font wakeFont;

        void OnDestroy()
        {
            if (wakePill) Destroy(wakePill);
            if (wakeFont) Destroy(wakeFont);
        }

        void PrepareWakeCue()
        {
            const int w = 304, h = 104;
            wakePill = new Texture2D(w, h, TextureFormat.RGBA32, false);
            wakePill.wrapMode = TextureWrapMode.Clamp;
            var fill = new Color(.075f, .105f, .19f, .97f);
            var edge = new Color(.40f, .81f, .91f, .95f);
            var pixels = new Color32[w*h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float dx = Mathf.Max(0, Mathf.Abs(x+.5f-w*.5f)-(w-h)*.5f);
                float dy = y+.5f-h*.5f;
                float inset = h*.5f-Mathf.Sqrt(dx*dx+dy*dy);
                var color = Color.Lerp(edge, fill, Mathf.Clamp01(inset-2f));
                color.a *= Mathf.Clamp01(inset);
                pixels[y*w+x] = color;
            }
            wakePill.SetPixels32(pixels);
            wakePill.Apply(false, true);
            wakeFont = Font.CreateDynamicFontFromOSFont(new[] {"Microsoft YaHei UI", "Microsoft YaHei", "SimHei"}, 22);
            wakeLabel = new GUIStyle(GUI.skin.label) {
                font = wakeFont ? wakeFont : Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"),
                alignment = TextAnchor.MiddleCenter, padding = new RectOffset(), wordWrap = true
            };
            wakeLabel.normal.textColor = Color.white;
        }

        Vector2 WakePosition(float scale)
        {
            var director = MateEngine.Motion.AppMotionDirector.Instance;
            var model = director ? director.Target : null;
            var cam = Camera.main;
            if (cam && model && model.isInitialized && model.isHuman)
            {
                var head = model.GetBoneTransform(HumanBodyBones.Head);
                var hips = model.GetBoneTransform(HumanBodyBones.Hips);
                if (head)
                {
                    var p = cam.WorldToScreenPoint(head.position);
                    if (p.z > 0)
                    {
                        float size = hips ? Vector2.Distance(p, cam.WorldToScreenPoint(hips.position)) : 250*scale;
                        float side = p.x > Screen.width*.5f ? -1 : 1;
                        float dx = 90*scale + Mathf.Clamp(size*.39f, 42*scale, 205*scale);
                        return new Vector2(p.x + side*dx, Screen.height-p.y-40*scale);
                    }
                }
            }
            return new Vector2(Screen.width*.5f, Screen.height*.22f);
        }

        void DrawCaption()
        {
            if (!wakePill) PrepareWakeCue();
            float elapsed = Time.unscaledTime-captionAt;
            int page = Mathf.Min(captionPages.Count-1, (int)(elapsed/pageTime));
            string line = captionPages[page];
            float scale = Mathf.Clamp(Screen.height/1080f,.95f,2f);
            float width = Mathf.Min(Screen.width-12, Mathf.Clamp(56+line.Length*21,160,374)*scale);
            float height = (line.Length>15 ? 90 : 58)*scale;
            var pos = WakePosition(scale);
            pos.x += (pos.x<Screen.width*.5f?-1:1)*(width*.5f-76*scale);
            float x = Mathf.Clamp(pos.x-width*.5f,6,Mathf.Max(6,Screen.width-width-6));
            float y = Mathf.Clamp(pos.y-height*.5f,6,Mathf.Max(6,Screen.height-height-6));
            var color=GUI.color;
            int depth=GUI.depth;
            GUI.depth=-1000;
            GUI.color=new Color(1,1,1,Mathf.SmoothStep(0,1,(captionUntil-Time.unscaledTime)/.24f));
            GUI.DrawTexture(new Rect(x,y,width,height),wakePill);
            wakeLabel.fontSize=Mathf.RoundToInt(20*scale);
            GUI.Label(new Rect(x+23*scale,y,width-46*scale,height),line,wakeLabel);
            GUI.depth=depth;
            GUI.color=color;
        }

        void OnGUI()
        {
            if(!CaptionsEnabled || Event.current.type!=EventType.Repaint)return;
            if (Time.unscaledTime < captionUntil && captionPages.Count>0)
            {
                DrawCaption();
                return;
            }
            float elapsed = Time.unscaledTime-wakeAt;
            if (elapsed < 0 || elapsed >= WakeSeconds || Event.current.type != EventType.Repaint) return;
            if (!wakePill) PrepareWakeCue();
            float scale = Mathf.Clamp(Screen.height/1080f, .95f, 2f);
            float fade = Mathf.SmoothStep(0, 1, (WakeSeconds-elapsed)/.25f);
            float lift = Mathf.SmoothStep(0, 1, elapsed/.16f);
            Vector2 pos = WakePosition(scale);
            float x = Mathf.Round(Mathf.Clamp(pos.x-76*scale, 6, Mathf.Max(6, Screen.width-152*scale-6)));
            float y = Mathf.Round(Mathf.Clamp(pos.y-(16+10*lift)*scale, 6, Mathf.Max(6, Screen.height-52*scale-6)));
            var oldColor = GUI.color;
            int oldDepth = GUI.depth;
            GUI.depth = -1000;
            GUI.color = new Color(1, 1, 1, fade);
            GUI.DrawTexture(new Rect(x, y, 152*scale, 52*scale), wakePill);
            wakeLabel.fontSize = Mathf.RoundToInt(21*scale);
            GUI.Label(new Rect(x+51*scale, y, 82*scale, 52*scale), "我在呢", wakeLabel);
            GUI.color = new Color(.42f, .96f, .88f, fade);
            for (int i=0; i<5; i++)
            {
                float height = 6 + (3-Mathf.Abs(2-i))*(4+2.8f*Mathf.Sin(elapsed*12-i*1.3f));
                GUI.DrawTexture(new Rect(x+(20+i*6)*scale, y+(26-height*.5f)*scale, 3*scale, height*scale), Texture2D.whiteTexture);
            }
            GUI.color = oldColor;
            GUI.depth = oldDepth;
        }

        string Url(string path) => baseUrl.TrimEnd('/') + path;

        void ApplyAuth(UnityWebRequest req)
        {
            if (!string.IsNullOrEmpty(apiKey)) req.SetRequestHeader("X-API-Key", apiKey);
        }

        bool LocalEndpoint(string path, out Uri uri) =>
            Uri.TryCreate(Url(path), UriKind.Absolute, out uri) &&
            uri.Scheme == "http" && uri.Host == "127.0.0.1";

        IEnumerator LocalJson(Uri uri, string body, int timeout, Action<bool,string,string> cb)
        {
                string key = apiKey;
                string error = null;
                var task = System.Threading.Tasks.Task.Run(() =>
                {
                    var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(uri);
                    request.Proxy = null;
                    request.AllowAutoRedirect = false;
                    request.Timeout = request.ReadWriteTimeout = timeout;
                    if (!string.IsNullOrEmpty(key)) request.Headers["X-API-Key"] = key;
                    try
                    {
                        if (body != null)
                        {
                            var bytes=Encoding.UTF8.GetBytes(body);
                            request.Method="POST";
                            request.ContentType="application/json; charset=utf-8";
                            request.ContentLength=bytes.Length;
                            using (var stream=request.GetRequestStream()) stream.Write(bytes,0,bytes.Length);
                        }
                        using (var response = (System.Net.HttpWebResponse)request.GetResponse())
                        using (var reader = new System.IO.StreamReader(response.GetResponseStream(), Encoding.UTF8))
                        {
                            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                                throw new InvalidOperationException(response.StatusCode.ToString());
                            return reader.ReadToEnd();
                        }
                    }
                    catch (System.Net.WebException e) when (e.Response != null)
                    {
                        error=e.Message;
                        using (var response=e.Response)
                        using (var reader=new System.IO.StreamReader(response.GetResponseStream(),Encoding.UTF8))
                            return reader.ReadToEnd();
                    }
                });
                while (!task.IsCompleted) yield return null;
                if (task.IsFaulted) cb?.Invoke(false, "", task.Exception.GetBaseException().Message);
                else cb?.Invoke(error == null, task.Result, error ?? "");
        }

        internal IEnumerator GetJson(string path, Action<bool, string, string> cb, int timeoutSeconds = 10)
        {
            if (LocalEndpoint(path,out var uri))
            {
                yield return LocalJson(uri,null,path.StartsWith("/api/motion/",StringComparison.Ordinal)?2500:timeoutSeconds*1000,cb);
                yield break;
            }
            using (var req = UnityWebRequest.Get(Url(path)))
            {
                ApplyAuth(req);
                req.timeout = timeoutSeconds;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                    cb?.Invoke(false, "", req.error);
                else
                    cb?.Invoke(true, req.downloadHandler.text, "");
            }
        }

        IEnumerator PostJson(string path, Dictionary<string, object> body, Action<bool, string, string> cb)
        {
            string json = JsonBody(body);
            if (LocalEndpoint(path,out var uri))
            {
                yield return LocalJson(uri,json,40000,cb);
                yield break;
            }
            var req = new UnityWebRequest(Url(path), "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
                downloadHandler = new DownloadHandlerBuffer()
            };
            req.SetRequestHeader("Content-Type", "application/json");
            ApplyAuth(req);
            req.timeout = 40;
            using (req)
            {
                yield return req.SendWebRequest();
                // 失败时也把响应体带回去：FastAPI 的 400 详情在 detail 字段，前端要显示可读原因
                if (req.result != UnityWebRequest.Result.Success)
                    cb?.Invoke(false, req.downloadHandler != null ? req.downloadHandler.text : "", req.error);
                else
                    cb?.Invoke(true, req.downloadHandler.text, "");
            }
        }

        /// <summary>极简 JSON 序列化，仅支持 string/dict/bool/number/数组，避免引入依赖。</summary>
        static string JsonBody(Dictionary<string, object> d)
        {
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var kv in d)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key).Append("\":");
                AppendValue(sb, kv.Value);
            }
            return sb.Append('}').ToString();
        }

        static void AppendValue(StringBuilder sb, object v)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is string s) { AppendString(sb, s); return; }
            if (v is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (v is Dictionary<string, object> dict) { sb.Append(JsonBody(dict)); return; }
            // 数组 / List<string> / string[]：输出合法 JSON 数组，元素递归处理。
            // 人设保存的 speaking_style / boundaries 就是 List<string>，缺了这段会生成裸文本导致 422。
            if (v is System.Collections.IEnumerable en)
            {
                sb.Append('[');
                bool first = true;
                foreach (var item in en)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    AppendValue(sb, item);
                }
                sb.Append(']');
                return;
            }
            if (v is byte || v is sbyte || v is short || v is ushort || v is int || v is uint
                || v is long || v is ulong || v is float || v is double || v is decimal)
            {
                sb.Append(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture));
                return;
            }
            // 兜底：未知类型一律当字符串输出，绝不能裸追加，否则 JSON 非法（FastAPI 422）。
            AppendString(sb, Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "");
        }

        static void AppendString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        static string ReadJsonString(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            string pat = "\"" + key + "\":";
            int i = json.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return null;
            i += pat.Length;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '"') return null;
            i++;
            int start = i;
            while (i < json.Length && json[i] != '"')
            {
                if (json[i] == '\\') i++;
                i++;
            }
            if (i > json.Length) return null;
            return Unescape(json.Substring(start, i - start));
        }

        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
                char n = s[++i];
                switch (n)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    default: sb.Append(n); break;
                }
            }
            return sb.ToString();
        }

        static bool ReadJsonBool(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return false;
            string pat = "\"" + key + "\":";
            int i = json.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return false;
            i += pat.Length;
            return json.Substring(i).TrimStart().StartsWith("true", StringComparison.Ordinal);
        }

        /// <summary>解析纯字符串数组，如 ["短句","不说教"]。支持中文与转义引号。</summary>
        static List<string> ParsePlainStringArray(string json, string key)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(json)) return list;
            string pat = "\"" + key + "\":[";
            int a = json.IndexOf(pat, StringComparison.Ordinal);
            if (a < 0) return list;
            int i = a + pat.Length;
            while (i < json.Length && json[i] != ']')
            {
                while (i < json.Length && (char.IsWhiteSpace(json[i]) || json[i] == ',')) i++;
                if (i >= json.Length || json[i] == ']') break;
                if (json[i] == '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    while (i < json.Length && json[i] != '"')
                    {
                        if (json[i] == '\\' && i + 1 < json.Length) { sb.Append(json[i + 1]); i += 2; }
                        else { sb.Append(json[i]); i++; }
                    }
                    i++; // 跳过结束引号
                    if (sb.Length > 0) list.Add(sb.ToString());
                }
                else
                {
                    while (i < json.Length && json[i] != ',' && json[i] != ']') i++;
                }
            }
            return list;
        }

        // ---------------- 数据结构 ----------------

        [Serializable]
        public class ChatLine
        {
            public string role;
            public string content;
            public string source;
        }

        /// <summary>新启动 App 的分类结果（来自本地服务的 LLM 分类）。</summary>
        [Serializable]
        public class AppClassification
        {
            public string appName = "";
            public string category = "unknown";
            public string label = "未知";
            public string reaction = "";
            public float confidence;
            public string source = "";
            public bool cached;
        }

        /// <summary>部位命中几何（来自 /api/voice/map）。radius 是占角色屏幕高度的比例。</summary>
        [Serializable]
        public class VoicePart
        {
            public string key = "";
            public string label = "";
            public List<string> bones = new List<string>();
            public float radius = 0.1f;
            public int priority;
        }

        /// <summary>点击部位时的台词与表情。</summary>
        [Serializable]
        public class VoiceLine
        {
            public string text = "";
            public string part = "";
            public string partLabel = "";
            public string category = "tap";
            public string expression = "";
            public string source = "";
        }

        /// <summary>待机语音结果。fired=false 表示被节奏守卫拦下（并非错误）。</summary>
        [Serializable]
        public class IdleLineResult
        {
            public bool fired;
            public string reason = "";
            public string text = "";
            public string app = "";
            public string appState = "";
            public string appLabel = "";
            public string category = "idle";
            public string expression = "";
            public string source = "";
        }

        /// <summary>待机语音节奏（与服务端 /api/idle/config 对应）。</summary>
        [Serializable]
        public class IdleTiming
        {
            public bool enabled = true;
            public float intervalSeconds = 180f;
            public float jitterSeconds = 45f;
            public float minGapSeconds = 45f;
            public float requireIdleSeconds = 60f;
            public string quietHours = "";
            public int maxPerHour = 6;
        }

        /// <summary>语音控制配置（唤醒词用逗号分隔；appCount 是系统应用索引数量）。</summary>
        [Serializable]
        public class VoiceControlSettings
        {
            public string wakePhrases = "";
            public int appCount;
        }

        /// <summary>一条语音指令的执行结果。</summary>
        [Serializable]
        public class VoiceCommandResult
        {
            public bool ok;
            public string intent = "none";   // open_app | query | none
            public string spoken = "";
            public string detail = "";
            public string reason = "";
            public string wake = "";
            public string text = "";
        }

        [Serializable]
        public class VoiceIoDevice
        {
            public int index;
            public string name = "";
            public int input;
        }

        [Serializable]
        public class VoiceIoStatus
        {
            public bool running;
            public string state = "idle";
            public string device = "";
            public string lastWake = "";
            public string lastText = "";
            public string lastReply = "";
            public string error = "";
            public bool kwsReady;
            public bool asrReady;
            public bool followDefault = true;
            public string systemDefault = "";
            public string preferred = "";
            public List<VoiceIoDevice> devices = new List<VoiceIoDevice>();
        }

        /// <summary>当前 App 对应的动作预设（来自 /api/motion/current）。</summary>
        [Serializable]
        public class MotionInfo
        {
            public string category = "other";
            public string label = "";
            public bool sit;
            public bool talk;
            public bool dance;
            public string prop = "";
            public string expression = "";
            public float idleSeconds = -1f;
            public bool placeholder;
            public string note = "";
            public string app = "";
            public bool degraded;
        }

        /// <summary>动作节奏（与服务端 /api/motion/config 对应）。</summary>
        [Serializable]
        public class MotionConfig
        {
            public float pollSeconds = 3f;
            public float releaseAfterSeconds = 20f;
            public float idleGestureSeconds = 45f;
        }

        [Serializable]
        public class ProviderInfo
        {
            public string id = "";
            public string name = "";
            public string defaultModel = "";
            public bool keyConfigured;
        }

        [Serializable]
        public class LlmConfig
        {
            public string provider = "mock";
            public string model = "";
            public string baseUrl = "";
            public bool keyConfigured;
            public List<ProviderInfo> providers = new List<ProviderInfo>();
        }

        /// <summary>人设可编辑字段（与服务端 persona.editable_view 对应）。</summary>
        [Serializable]
        public class PersonaDetail
        {
            public string id = "";
            public string name = "";
            public string system = "";
            public string tone = "";
            public List<string> speaking_style = new List<string>();
            public List<string> boundaries = new List<string>();
        }
    }
}

