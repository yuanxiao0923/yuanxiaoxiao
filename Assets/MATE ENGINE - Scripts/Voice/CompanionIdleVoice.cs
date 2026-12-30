using System;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// 待机语音：每隔一段可配置的时间，按「用户当前在用什么 App」说一句符合人设的话。
    ///
    /// 时间与节奏来自服务端 /api/idle/config（CompanionServer/voice_interactions.json），
    /// 每 60 秒同步一次，所以改配置/改面板都不用重启桌宠。
    /// 服务端还会再做一层守卫（最短间隔 / 每小时上限 / 静默时段），双保险。
    ///
    /// 默认关闭；只有用户在设置页勾选「待机语音」且「语音朗读」开启时才会出声。
    /// </summary>
    public class CompanionIdleVoice : MonoBehaviour
    {
        public static CompanionIdleVoice Instance { get; private set; }

        private const string PrefEnabled = "companion.idlevoice";

        [Header("本机开关")]
        public bool enabled = false;

        [Header("服务同步")]
        [Tooltip("多久重新读一次节奏配置（秒）；配置改动也能在桌宠运行时生效")]
        public float configRefreshSeconds = 60f;

        [Tooltip("语音总开关，由设置页注入；关闭时待机语音不发声")]
        public bool voiceEnabled = false;

        [Tooltip("用大模型按人设现场生成台词（服务端有预算守卫，失败自动回落到台词池）")]
        public bool useLlm = true;

        private CompanionBridge.IdleTiming timing = new CompanionBridge.IdleTiming();
        private bool timingLoaded;
        private float nextConfigLoad;
        private float nextFireAt;
        private float lastInteractionAt;
        private bool configRequested;
        private Animator avatarAnimator;
        private float nextAnimatorScan;
        private string lastBlockReason;
        private float lastBlockLogAt = -99f;
        private bool firing;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (Instance != null) return;
            var existing = FindFirstObjectByType<CompanionIdleVoice>();
            if (existing != null) { Instance = existing; return; }
            var go = new GameObject("CompanionIdleVoice_Auto");
            go.AddComponent<CompanionIdleVoice>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            enabled = PlayerPrefs.GetInt(PrefEnabled, 0) == 1;
            lastInteractionAt = Time.unscaledTime;
            nextFireAt = Time.unscaledTime + 20f; // 启动后先别急着说话
        }

        void OnEnable()
        {
            nextConfigLoad = 0f;
        }

        public void SetEnabled(bool on)
        {
            enabled = on;
            PlayerPrefs.SetInt(PrefEnabled, on ? 1 : 0);
            PlayerPrefs.Save();
            if (on) nextFireAt = Time.unscaledTime + 3f;   // 真正的「够不够闲」由 requireIdleSeconds 判定
            UnityEngine.Debug.Log("[CompanionIdleVoice] " + (on ? "已开启" : "已关闭"));
        }

        public bool IsEnabled => enabled;
        public CompanionBridge.IdleTiming Timing => timing;

        /// <summary>立刻把用户刚改的间隔写回服务（面板用）。</summary>
        public void ApplyInterval(float seconds, Action<bool> onDone = null)
        {
            var bridge = CompanionBridge.Instance;
            if (bridge == null) { onDone?.Invoke(false); return; }
            bridge.SaveIdleTiming(seconds, (ok, t) =>
            {
                if (ok && t != null) { timing = t; timingLoaded = true; }
                onDone?.Invoke(ok);
            });
        }

        void Update()
        {
            TrackInteraction();

            if (Time.unscaledTime >= nextConfigLoad) LoadTiming();

            if (!enabled || !voiceEnabled || !timing.enabled) return;
            if (Time.unscaledTime < nextFireAt) return;

            string reason = BlockReason();
            if (reason != null)
            {
                if (reason != lastBlockReason) LogBlock(reason);
                nextFireAt = Time.unscaledTime + 5f;
                return;
            }
            if (lastBlockReason != null) { lastBlockReason = null; }
            if (Time.unscaledTime - lastInteractionAt < timing.requireIdleSeconds)
            {
                nextFireAt = Time.unscaledTime + 10f;
                return;
            }
            Fire();
        }

        void LogBlock(string reason)
        {
            lastBlockReason = reason;
            // 只记录阻断原因，不含用户内容；每 10 秒最多一条
            if (Time.unscaledTime - lastBlockLogAt < 10f) return;
            lastBlockLogAt = Time.unscaledTime;
            UnityEngine.Debug.Log("[CompanionIdleVoice] 待机被阻断: " + reason);
        }

        void TrackInteraction()
        {
            if (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.anyKeyDown)
                lastInteractionAt = Time.unscaledTime;
            if (CompanionPanel.IsCardOpen)
                lastInteractionAt = Time.unscaledTime;
        }

        bool Blocked() => BlockReason() != null;

        /// <summary>返回阻断原因（null = 可以说话）。日志里能看到到底被什么挡住，便于排查。</summary>
        string BlockReason()
        {
            var sink = CompanionVoiceSink.Instance;
            if (sink != null && sink.IsSpeaking) return "speaking";
            if (avatarAnimator != null && avatarAnimator.GetBool("isDragging")) return "dragging";
            if (IsSleeping()) return "sleeping";
            try
            {
                if (MenuActions.IsAnyMenuOpen()) return "menu";
                if (MenuActions.IsMovementBlocked()) return "movement";
                if (TutorialMenu.IsActive) return "tutorial";
            }
            catch (Exception) { /* 原生菜单未就绪时不阻断 */ }
            return null;
        }

        bool IsSleeping()
        {
            if (avatarAnimator == null || Time.unscaledTime >= nextAnimatorScan)
            {
                nextAnimatorScan = Time.unscaledTime + 5f;
                avatarAnimator = null;
                var all = FindObjectsByType<Animator>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                foreach (var a in all)
                {
                    if (a == null || a.avatar == null || !a.isHuman) continue;
                    if (a.GetBoneTransform(HumanBodyBones.Hips) != null) { avatarAnimator = a; break; }
                }
            }
            return avatarAnimator != null && avatarAnimator.GetBool("IsSleeping");
        }

        void LoadTiming()
        {
            if (configRequested) return;
            var bridge = CompanionBridge.Instance;
            if (bridge == null) return;   // 服务/桥还没就绪：下一帧再试，不要推迟一整轮
            nextConfigLoad = Time.unscaledTime + Mathf.Max(15f, configRefreshSeconds);
            configRequested = true;
            bridge.LoadIdleTiming(t =>
            {
                configRequested = false;
                if (t == null) return;
                bool first = !timingLoaded;
                timing = t;
                timingLoaded = true;
                // 首次拿到配置后按真实间隔重排，避免沿用启动时的默认 180 秒
                if (first && enabled && voiceEnabled)
                    nextFireAt = Time.unscaledTime + Mathf.Max(3f, t.requireIdleSeconds);
                if (first)
                    UnityEngine.Debug.Log("[CompanionIdleVoice] 节奏配置: 间隔 " + t.intervalSeconds
                        + "s ±" + t.jitterSeconds + "s, 最短间隔 " + t.minGapSeconds
                        + "s, 静默 " + (string.IsNullOrEmpty(t.quietHours) ? "无" : t.quietHours));
            });
        }

        void Fire()
        {
            if (firing) return;   // 上一句还在请求中：不要重复发（否则同一秒会发多次）
            var bridge = CompanionBridge.Instance;
            if (bridge == null) { ScheduleNext(); return; }

            string app = AppStateWatcher.Instance != null ? AppStateWatcher.Instance.CurrentApp : "";
            float idleSeconds = Time.unscaledTime - lastInteractionAt;
            firing = true;

            bridge.IdleLine(app, idleSeconds, useLlm, r =>
            {
                firing = false;
                if (r == null) { ScheduleNext(); return; }
                if (!r.fired)
                {
                    // 被服务端守卫拦下（静默时段/最短间隔/每小时上限）属正常，稍后重试
                    UnityEngine.Debug.Log("[CompanionIdleVoice] 跳过: " + r.reason);
                    nextFireAt = Time.unscaledTime + 20f;
                    return;
                }
                string stateTag = !string.IsNullOrEmpty(r.appState) ? r.appState
                                : (!string.IsNullOrEmpty(r.app) ? r.app : "unknown");
                UnityEngine.Debug.Log("[CompanionIdleVoice] " + stateTag + " -> " + r.text);
                bridge.SpeakReaction(r.text, r.category);
                if (CompanionReaction.Instance != null && !string.IsNullOrEmpty(r.expression))
                    CompanionReaction.Instance.ReactExpression(r.expression);
                // 久未互动：台词 + 一个待机手势，让「说话」和「动作」同时发生
                if (MateEngine.Motion.AppMotionDirector.Instance != null)
                    MateEngine.Motion.AppMotionDirector.Instance.PlayIdleGesture();
                ScheduleNext();
            });
        }

        void ScheduleNext()
        {
            float interval = Mathf.Max(10f, timing.intervalSeconds);
            float jitter = Mathf.Clamp(timing.jitterSeconds, 0f, interval * 0.8f);
            nextFireAt = Time.unscaledTime + interval + UnityEngine.Random.Range(-jitter, jitter);
        }
    }
}
