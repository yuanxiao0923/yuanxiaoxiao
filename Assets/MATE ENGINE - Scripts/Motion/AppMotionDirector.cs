using System;
using System.Collections;
using System.Collections.Generic;
using MateEngine.Companion;
using UnityEngine;

namespace MateEngine.Motion
{
    /// <summary>
    /// App 类型驱动的动作导演：根据「用户当前在用什么 App」切换角色的动作状态。
    ///
    /// 规则来源：CompanionServer/app_motions.json（服务端热加载）。
    /// 只写这几个 Animator 参数：isSitting / isTalking / isDancing / IdleIndex，
    /// 其余（拖拽、坐窗、睡觉、跳舞打断）仍由原生脚本负责，这里只读不抢。
    ///
    /// 由 CompanionPerformance 按人形骨架叠加动作和道具。
    /// </summary>
    [DefaultExecutionOrder(250)]
    public class AppMotionDirector : MonoBehaviour
    {
        public static AppMotionDirector Instance { get; private set; }

        [Header("开关")]
        [Tooltip("关闭后不接管动作，回到旧的定时轮播")]
        public new bool enabled = true;
        public float IdleSeconds { get; private set; } = -1f;
        public string Prop => current?.prop;
        public Animator Target => animator;
        private CompanionPerformance performance;
        private float nextScan, lastResponse;
        private bool ownedTalk, ownedSit, ownedDance;
        [Tooltip("启动时关闭旧的空闲轮播与「听到声音就跳舞」")]
        public bool disableLegacyMotion = true;

        [Header("节奏（服务端可覆盖）")]
        public float pollSeconds = 1f;
        private float talkGestureUntil;
        public float releaseAfterSeconds = 20f;
        public float idleGestureSeconds = 45f;
        [Tooltip("前台 App 切换的最小保持时间，避免坐下/站起反复抖动")]
        public float categoryMinHoldSeconds = 2f;
        [Header("空闲换姿势（想完全不动就把上下限调得很大）")]
        public float idleSwitchMinSeconds = 45f;
        public float idleSwitchMaxSeconds = 90f;

        [Header("运行状态（只读）")]
        public string currentCategory = "";
        public string currentLabel = "";
        public bool isPlaceholder;

        /// <summary>只表示「当前被更优先的行为占用」（拖拽/坐窗/说话/菜单）。</summary>
        public bool IsSuspended { get; private set; }

        static readonly int IsSitting = Animator.StringToHash("isSitting");
        static readonly int IsTalking = Animator.StringToHash("isTalking");
        static readonly int IsDancing = Animator.StringToHash("isDancing");
        static readonly int IdleIndex = Animator.StringToHash("IdleIndex");

        private Animator animator;
        private AvatarAnimatorController legacy;
        private CompanionBridge bridge;
        private CompanionBridge.MotionInfo current;
        private float nextPoll;
        private float nextIdleSwitch;
        private float lastGestureAt = -99f;
        private float configRefreshAt;
        private bool configRequested;
        private bool motionRequested;
        private string lastAppliedSignature = "";

        private string pendingCategory = "";
        private int pendingCount;
        private float categoryAppliedAt;
        private int idleClipCount = 10;
        private int lastIdleClip = -1;
        private Coroutine idleBlend;
        private float nextStateWatch;
        private string lastWatchedState = "";
        private int stateSwitchCount;
        private float stateSwitchWindowStart;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (Instance != null) return;
            var existing = FindFirstObjectByType<AppMotionDirector>();
            if (existing != null) { Instance = existing; return; }
            var go = new GameObject("AppMotionDirector");
            go.AddComponent<AppMotionDirector>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            enabled = PlayerPrefs.GetInt("companion.motion.app",1) != 0;
            performance = gameObject.AddComponent<CompanionPerformance>();
        }

        void Start()
        {
            FindAvatar();
            bridge = CompanionBridge.Instance;
            if (enabled) LoadConfig();
            nextPoll = Time.unscaledTime + .5f;
            nextIdleSwitch = Time.unscaledTime + 12f;
        }

        void FindAvatar()
        {
            nextScan = Time.unscaledTime + .8f;
            Animator best = null;
            foreach (var a in FindObjectsByType<Animator>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!a || !a.isActiveAndEnabled || !a.isInitialized || !a.avatar || !a.isHuman || !a.runtimeAnimatorController) continue;
                if (!a.GetBoneTransform(HumanBodyBones.Hips)) continue;
                bool compatible = false;
                foreach (var p in a.parameters) if (p.nameHash == IdleIndex) { compatible = true; break; }
                if (!compatible) continue;
                best = a;
                if (a.GetComponent<AvatarAnimatorController>()) break;
            }
            if (animator == best && best) return;
            if (idleBlend != null) { StopCoroutine(idleBlend); idleBlend = null; }
            if (legacy) legacy.SetLegacyMotion(true);
            animator = best;
            legacy = best ? best.GetComponent<AvatarAnimatorController>() : null;
            ownedTalk = ownedSit = ownedDance = false;
            lastIdleClip = -1;
            performance.Bind(best);
            if (best && enabled && disableLegacyMotion) DisableLegacy();
        }

        void DisableLegacy()
        {
            if (legacy == null) return;
            legacy.SetLegacyMotion(false);
            if (legacy.totalIdleAnimations > 0) idleClipCount = legacy.totalIdleAnimations;
            UnityEngine.Debug.Log("[AppMotion] 已接管动作：旧空闲轮播/自动跳舞已关闭");
        }

        void Update()
        {
            if (!animator || !animator.isActiveAndEnabled || !animator.isInitialized || !animator.avatar)
            {
                if (Time.unscaledTime >= nextScan) FindAvatar();
                return;
            }
            if (!enabled) return;
            if (Time.unscaledTime >= configRefreshAt) LoadConfig();
            if (Time.unscaledTime >= nextPoll) Poll();
            WatchState();
            if (current != null && Time.unscaledTime-lastResponse > Mathf.Max(releaseAfterSeconds, 3*pollSeconds))
            {
                current = null;
                currentCategory = currentLabel = "";
                IdleSeconds = -1;
            }
            IsSuspended = BlockedByNative() || animator.GetBool("isWindowSit") ||
                animator.GetBool("isDragging") || CompanionTapVoice.IsLongPressing;
            // Release only our automatic seat when the user takes over by dragging.
            if (ownedSit && (animator.GetBool("isWindowSit") || animator.GetBool("isDragging")))
                Drive(IsSitting,false,ref ownedSit);
            if (IsSuspended) return;
            bool speaking = CompanionVoiceSink.Instance && CompanionVoiceSink.Instance.IsSpeaking;
            bool sitting = current != null && current.sit;
            Drive(IsSitting,sitting,ref ownedSit);
            // Play the preset once on entry, without looping a silent conversation.
            bool greeting = current != null && current.talk && !current.dance && Time.unscaledTime < talkGestureUntil;
            Drive(IsTalking,(speaking || greeting) && !sitting,ref ownedTalk);
            Drive(IsDancing,current != null && current.dance && !speaking,ref ownedDance);
            if (speaking) { nextIdleSwitch = Time.unscaledTime + 8f; return; }
            if (current == null || string.IsNullOrEmpty(current.category) || current.category == "other") IdleRotate();
        }

        void Drive(int hash, bool want, ref bool owned)
        {
            if (want && !animator.GetBool(hash)) { animator.SetBool(hash,true); owned=true; }
            if (!want && owned) { SetBool(hash,false); owned=false; }
        }

        public bool BlockedByNative()
        {
            if (!animator || !animator.isActiveAndEnabled || !animator.isInitialized) return true;
            if (animator.GetBool("IsSleeping") ||
                animator.GetBool("isBigScreen") || animator.GetBool("isCustomDancing") ||
                animator.GetBool("isWaitingForDancing") || (animator.GetBool("isDancing") && !ownedDance)) return true;
            return TutorialMenu.IsActive || (MenuActions.IsAnyMenuOpen() && !CompanionPanel.IsCardOpen);
        }

        void IdleRotate()
        {
            if (Time.unscaledTime < nextIdleSwitch || (performance && performance.Acting)) return;
            nextIdleSwitch = Time.unscaledTime + UnityEngine.Random.Range(
                Mathf.Max(5f, idleSwitchMinSeconds), Mathf.Max(10f, idleSwitchMaxSeconds));
            StepIdle("空闲轮播");
        }

        /// <summary>待机语音触发时调用：做一个相邻的待机手势（换到隔壁空闲片段）。</summary>
        public void PlayIdleGesture()
        {
            if (!enabled || animator == null || IsSuspended || (performance && performance.Acting) ||
                (current != null && current.category != "other")) return;
            if (Time.unscaledTime - lastGestureAt < 30f) return;   // 不连续做
            lastGestureAt = Time.unscaledTime;
            nextIdleSwitch = Time.unscaledTime + UnityEngine.Random.Range(
                Mathf.Max(5f, idleSwitchMinSeconds), Mathf.Max(10f, idleSwitchMaxSeconds));
            StepIdle("待机手势");
        }

        /// <summary>
        /// 只走「相邻」片段。IdleIndex 是 1D BlendTree 的连续参数，
        /// 从 2 直接插值到 9 会在 1 秒内穿过 3~8 号动作——那正是"毫无节奏乱动"的来源。
        /// 走相邻片段时只会在两个动作之间混合，看起来才是正常换姿势。
        /// </summary>
        void StepIdle(string reason)
        {
            if (animator == null) return;
            int clips = Mathf.Max(2, idleClipCount);
            int from = lastIdleClip >= 0 ? lastIdleClip : Mathf.RoundToInt(animator.GetFloat(IdleIndex));
            from = Mathf.Clamp(from, 0, clips - 1);

            // 两端不要回绕：0 -> 19 的插值会扫过整棵 BlendTree（又一次"乱动"）。
            // 到头就掉头，像正常换姿势一样一格一格走。
            int step;
            if (from <= 0) step = 1;
            else if (from >= clips - 1) step = -1;
            else step = UnityEngine.Random.value < 0.5f ? 1 : -1;


            int target = Mathf.Clamp(from + step, 0, clips - 1);
            if (target == from)
            {
                target = Mathf.Clamp(from - step, 0, clips - 1);
                if (target == from) return;
            }
            lastIdleClip = target;
            BlendIdle(target, Mathf.Clamp(0.5f + 0.25f * Mathf.Abs(target - from), 0.5f, 1.2f));
            UnityEngine.Debug.Log("[AppMotion] " + reason + " idleIndex " + from + "->" + target);
        }

        void BlendIdle(int target, float dur)
        {
            if (idleBlend != null) StopCoroutine(idleBlend);
            idleBlend = StartCoroutine(BlendIdleRoutine(target, dur));
        }

        IEnumerator BlendIdleRoutine(int target, float dur)
        {
            float from = animator.GetFloat(IdleIndex);
            float t = 0f;
            while (t < dur && animator != null)
            {
                t += Time.deltaTime;
                animator.SetFloat(IdleIndex, Mathf.Lerp(from, target, t / dur));
                yield return null;
            }
            if (animator != null) animator.SetFloat(IdleIndex, target);
            idleBlend = null;
        }

        /// <summary>参数只在变化时写，避免每帧覆盖原生脚本刚设的值。</summary>
        void SetBool(int hash, bool value)
        {
            if (animator == null) return;
            if (animator.GetBool(hash) == value) return;
            animator.SetBool(hash, value);
        }

        // ---------------- 服务端 ----------------

        void LoadConfig()
        {
            if (configRequested) return;
            if (bridge == null) bridge = CompanionBridge.Instance;
            if (bridge == null) return;   // 桥还没就绪：下一帧再试
            configRefreshAt = Time.unscaledTime + 60f;
            configRequested = true;
            bridge.LoadMotionConfig(c =>
            {
                configRequested = false;
                if (c == null) return;
                pollSeconds = Mathf.Clamp(c.pollSeconds, 1f, 60f);
                releaseAfterSeconds = Mathf.Max(5f, c.releaseAfterSeconds);
                idleGestureSeconds = Mathf.Max(10f, c.idleGestureSeconds);
                UnityEngine.Debug.Log("[AppMotion] 节奏配置: 轮询 " + pollSeconds + "s, 保持 " + releaseAfterSeconds + "s");
            });
        }

        void Poll()
        {
            nextPoll = Time.unscaledTime + Mathf.Max(1f, pollSeconds);
            if (motionRequested) return;
            if (bridge == null) bridge = CompanionBridge.Instance;
            if (bridge == null) return;
            motionRequested = true;
            bridge.MotionCurrent(info =>
            {
                motionRequested = false;
                if (!enabled || info == null || info.degraded || string.IsNullOrEmpty(info.app))
                { pendingCategory = ""; pendingCount = 0; return; }
                if (info.app.Equals("MateEngineX.exe",StringComparison.OrdinalIgnoreCase)) return;
                ResolveUnlistedApp(info);
                lastResponse = Time.unscaledTime;
                IdleSeconds = info.idleSeconds;         // 服务不可达：保持现状
                ApplyInfo(info);
            });
        }

        // Only fill gaps in motion recognition. Leave voice triggers and custom presets alone.
        static void ResolveUnlistedApp(CompanionBridge.MotionInfo info)
        {
            if (info.category != "other") return;
            string name = info.app.ToLowerInvariant();
            if (name.EndsWith(".exe",StringComparison.Ordinal)) name = name.Substring(0,name.Length-4);
            switch (name)
            {
                case "battle.net": case "wegame": case "tgp": case "epicgameslauncher":
                case "seer": case "agent17": case "leagueclientux": case "riotclientservices":
                case "炉石传说": case "永劫无间": case "赛尔号": case "白银之城":
                    info.category="game"; info.label="游戏"; info.prop="controller"; info.sit=false;
                    break;
                case "workbuddy-app": case "workbuddy": case "trae": case "trae cn":
                case "trae-cn": case "unity": case "unity hub": case "blender": case "figma":
                case "photoshop": case "illustrator": case "pycharm64": case "idea":
                case "chatgpt": case "deepseek": case "qianwen": case "千问":
                case "et": case "wpp": case "outlook": case "soffice.bin": case "wpspdf":
                    info.category="office"; info.label="办公"; info.prop="keyboard"; info.sit=true;
                    break;
            }
        }

        void ApplyInfo(CompanionBridge.MotionInfo info)
        {
            // 前台 App 很容易抖（点一下别的窗口就变），必须连续两次轮询一致才切换，
            // 否则会出现「坐下—站起—坐下」的抽搐，看起来就是毫无节奏地乱动。
            bool firstApply = string.IsNullOrEmpty(currentCategory);
            if (!firstApply && info.category != currentCategory)
            {
                if (info.category != pendingCategory)
                {
                    pendingCategory = info.category;
                    pendingCount = 1;
                    // Confirm a switch promptly while still filtering transient windows.
                    if (pollSeconds <= 1f) nextPoll = Time.unscaledTime + .45f;
                    return;
                }
                pendingCount++;
                if (pendingCount < 2) return;
                if (Time.unscaledTime - categoryAppliedAt < categoryMinHoldSeconds) return;
            }
            else if (info.category == currentCategory)
            {
                pendingCategory = "";
                pendingCount = 0;
            }

            bool changed = info.category != currentCategory;
            if (changed || current == null || current.talk != info.talk)
                talkGestureUntil = info.talk ? Time.unscaledTime + 1.2f : 0f;
            current = info;

            if (changed)
            {
                pendingCount=0; pendingCategory="";
                currentCategory = info.category;
                currentLabel = info.label;
                isPlaceholder = info.placeholder;
                categoryAppliedAt = Time.unscaledTime;
                string suffix = info.placeholder && !string.IsNullOrEmpty(info.note) ? "（占位：" + info.note + "）" : "";
                UnityEngine.Debug.Log("[AppMotion] " + info.category + "｜" + info.label
                    + "｜app=" + info.app + suffix);
                if (!string.IsNullOrEmpty(info.expression) && CompanionReaction.Instance != null)
                    CompanionReaction.Instance.ReactExpression(info.expression);

            }

            // 预设变了就立刻生效，不等下一次轮询
            string sig = info.category + "|" + info.sit + "|" + info.talk + "|" + info.dance;
            if (sig != lastAppliedSignature)
            {
                lastAppliedSignature = sig;
                UnityEngine.Debug.Log("[AppMotion] 应用动作 sit=" + info.sit + " talk=" + info.talk + " dance=" + info.dance);
                if (isActiveAndEnabled) StartCoroutine(LogCurrentState(1.0f));
                nextIdleSwitch = Time.unscaledTime + releaseAfterSeconds;
            }
        }

        /// <summary>
        /// 状态切换监视：只记录不干预。
        /// 如果一分钟内状态来回切十几次，说明是原生逻辑（坐窗/拖拽/睡觉）在打架，
        /// 而不是空闲轮播——日志里能直接看出来。
        /// </summary>
        void WatchState()
        {
            if (animator == null) return;
            if (Time.unscaledTime < nextStateWatch) return;
            nextStateWatch = Time.unscaledTime + 1f;

            string name = CurrentStateName();
            if (name == lastWatchedState) return;
            if (!string.IsNullOrEmpty(lastWatchedState))
            {
                UnityEngine.Debug.Log("[AppMotion] 状态切换 " + lastWatchedState + " -> " + name);
                if (Time.unscaledTime - stateSwitchWindowStart > 60f)
                {
                    stateSwitchWindowStart = Time.unscaledTime;
                    stateSwitchCount = 0;
                }
                if (++stateSwitchCount == 10)
                    UnityEngine.Debug.LogWarning("[AppMotion] 状态切换过于频繁：1 分钟内 " + stateSwitchCount
                        + " 次，可能是坐窗/拖拽逻辑在反复触发");
            }
            lastWatchedState = name;
        }

        string CurrentStateName()
        {
            if (animator == null) return "";
            var st = animator.GetCurrentAnimatorStateInfo(0);
            foreach (var s in KnownStates)
                if (st.IsName(s)) return s;
            return "Other";
        }

        static readonly string[] KnownStates =
        {
            "Idle", "Sitting", "WindowSit", "Dance", "Custom Dance", "Drag",
            "Sleeping", "Talk", "Drink", "Eat", "Intro", "Hide"
        };

        IEnumerator LogCurrentState(float delay)
        {
            yield return new WaitForSeconds(delay);
            if (animator == null) yield break;
            var st = animator.GetCurrentAnimatorStateInfo(0);
            string name = "Unknown";
            foreach (var s in KnownStates)
                if (st.IsName(s)) { name = s; break; }
            UnityEngine.Debug.Log("[AppMotion] 当前动画状态=" + name);
        }

        public void SetEnabled(bool on)
        {
            enabled = on;
            if (legacy && disableLegacyMotion) legacy.SetLegacyMotion(!on);
            if (on) { nextPoll=0; nextIdleSwitch=Time.unscaledTime+12f; }
            else
            {
                if (idleBlend != null) { StopCoroutine(idleBlend); idleBlend=null; }
                if (ownedSit) SetBool(IsSitting,false);
                if (ownedDance) SetBool(IsDancing,false);
                if (ownedTalk) SetBool(IsTalking,false);
                ownedTalk=ownedSit=ownedDance=false;
                current=null; currentCategory=currentLabel=pendingCategory="";
                pendingCount=0; IdleSeconds=-1;
            }
        }
    }
}
