using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// 状态感知驱动器：轮询本地 CompanionServer 的 /api/state，
    /// 根据服务端返回的 state -> actions 执行表情 / 语音 / 气泡动作。
    ///
    /// 设计约束：
    /// - 只与本地服务通信，不直连外部 API；状态检测在服务端完成。
    /// - 默认关闭（服务端 config.enabled=false），用户在设置页主动开启。
    /// - 所有异常静默降级，绝不影响桌宠原有行为。
    /// - 状态切换有冷却（服务端控制），不会刷屏。
    /// </summary>
    public class CompanionStateDriver : MonoBehaviour
    {
        public static CompanionStateDriver Instance { get; private set; }

        [Header("轮询间隔（秒，实际以服务端建议值为下限）")]
        public float pollInterval = 8f;
        [Header("是否随启动自动轮询（总开关仍在服务端）")]
        public bool autoPoll = true;

        private const string PrefEnabled = "companion.state.enabled";
        private bool localEnabled = false;
        private bool polling;
        private string lastState = "";
        private float nextPoll;
        private int failStreak;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (Instance != null) return;
            if (FindObjectOfType<CompanionStateDriver>(true) != null) return;
            new GameObject("CompanionStateDriver").AddComponent<CompanionStateDriver>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            localEnabled = PlayerPrefs.GetInt(PrefEnabled, 0) == 1;
        }

        public void SetEnabled(bool on)
        {
            localEnabled = on;
            PlayerPrefs.SetInt(PrefEnabled, on ? 1 : 0);
            PlayerPrefs.Save();
            if (!on) lastState = "";
        }

        public bool IsEnabled => localEnabled;

        void Update()
        {
            if (!autoPoll || !localEnabled) return;
            if (polling || Time.realtimeSinceStartup < nextPoll) return;
            nextPoll = Time.realtimeSinceStartup + Mathf.Max(3f, pollInterval);
            StartCoroutine(Poll());
        }

        IEnumerator Poll()
        {
            polling = true;
            try
            {
                var bridge = CompanionBridge.Instance;
                if (bridge == null) yield break;

                string persona = bridge.personaId;
                string path = "/api/state?persona_id=" + UnityEngine.Networking.UnityWebRequest.EscapeURL(persona);
                yield return bridge.GetJson(path, (ok, json, error) =>
                {
                    if (!localEnabled || !autoPoll || !bridge || persona != bridge.personaId) return;
                    if (!ok) { Failed(error); return; }
                    try
                    {
                        var data = MiniJson.AsDict(MiniJson.Parse(json));
                        if (data == null || !data.ContainsKey("state") || !data.ContainsKey("emit"))
                        { Failed("invalid state response"); return; }
                        if (failStreak > 0 || !connected)
                            Debug.Log("[CompanionStateDriver] state endpoint connected");
                        connected = true;
                        failStreak = 0;
                        Execute(data, bridge);
                    }
                    catch (Exception e) { Failed(e.GetType().Name); }
                }, 6);
            }
            finally
            {
                // 成功、失败、异常三条路径都必须复位。原来只在正常路径复位，
                // 一旦抛异常 polling 会永久为 true，状态感知整个会话就死了。
                polling = false;
            }
        }

        bool connected;
        void Failed(string error)
        {
            failStreak++;
            if (failStreak == 1 || failStreak % 10 == 0)
                Debug.LogWarning("[CompanionStateDriver] poll failed (" + failStreak + "): " + error);
        }

        void Execute(Dictionary<string,object> data, CompanionBridge bridge)
        {
            string state = MiniJson.Str(data,"state");
            if (!MiniJson.Bool(data,"enabled") || !MiniJson.Bool(data,"emit") || string.IsNullOrEmpty(state))
            { lastState = state; return; }
            if (state != lastState) Debug.Log("[CompanionStateDriver] state -> " + state);
            lastState = state;
            if (!data.TryGetValue("actions",out var raw)) return;
            var actions = MiniJson.AsList(raw);
            if (actions == null) return;
            foreach (var action in actions)
            {
                var obj = MiniJson.AsDict(action);
                if (obj != null) ApplyAction(obj, bridge);
            }
        }

        void ApplyAction(Dictionary<string,object> obj, CompanionBridge bridge)
        {
            try
            {
                string type = MiniJson.Str(obj, "type") ?? "";
                switch (type)
                {
                    case "voice":
                        string text = MiniJson.Str(obj, "text");
                        string cat = MiniJson.Str(obj, "category", "idle");
                        if (!string.IsNullOrEmpty(text))
                            bridge.SpeakReaction(text, cat);
                        break;
                    case "expression":
                        string expr = MiniJson.Str(obj, "expression");
                        if (!string.IsNullOrEmpty(expr) && CompanionReaction.Instance != null)
                            CompanionReaction.Instance.React(NormalizeExpr(expr));
                        break;
                    case "bubble":
                        string bubble = MiniJson.Str(obj, "text");
                        if (!string.IsNullOrEmpty(bubble))
                            Debug.Log("[CompanionStateDriver] bubble -> " + bubble);
                        break;
                    default:
                        break; // 未知动作类型：忽略，向前兼容
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[CompanionStateDriver] action failed: " + e.Message);
            }
        }

        /// <summary>把表情名映射到 CompanionReaction 支持的分类（它按分类选 BlendShape）。</summary>
        static string NormalizeExpr(string expr)
        {
            switch ((expr ?? "").ToLowerInvariant())
            {
                case "joy": return "chat";
                case "fun": return "game";
                case "angry": return "browser";
                case "sorrow": return "other";
                default: return "unknown";
            }
        }
    }
}
