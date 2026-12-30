using System;
using System.Collections.Generic;
using MateEngine.Companion;
using UnityEngine;

namespace MateEngine.VoiceControl
{
    /// <summary>
    /// 语音控制（瘦客户端）。
    ///
    /// 采音、唤醒（KWS）、识别（SenseVoice）、朗读全部在服务端完成（sherpa-onnx），
    /// Unity 只负责：开/关、显示状态、切换麦克风。这样避免了 Unity Microphone API
    /// 在设备、隐私拦截、VAD 上的各种坑。
    /// </summary>
    public class CompanionVoiceControl : MonoBehaviour
    {
        public static CompanionVoiceControl Instance { get; private set; }

        private const string PrefEnabled = "companion.voicecontrol";
        private const string PrefDevice = "companion.micdevice";

        [Header("开关（必须由用户手动打开）")]
        public new bool enabled = false;

        [Header("状态轮询间隔（秒）")]
        public float pollSeconds = 0.8f;

        [Header("指定麦克风（留空=服务端默认）")]
        public string preferredDevice = "";

        public string Status { get; private set; } = "未开启";
        public string LastTranscript { get; private set; } = "";
        public string LastReply { get; private set; } = "";
        public string CurrentDevice { get; private set; } = "";
        public string PreferredDevice => followDefault ? "" : preferredDevice;
        public string ModeLabel => followDefault ? ("跟随系统：" + systemDefault) : ("麦克风：" + preferredDevice);
        public bool IsListening => enabled && lastRunning;

        public event Action<string> OnStatusChanged;
        public event Action<string, string> OnCommandHandled;

        private readonly List<string> deviceNames = new List<string>();
        private float nextPoll;
        private bool requestInFlight;
        private bool lastRunning;
        private string lastState = "";
        private bool pendingStart;
        private bool followDefault = true;
        private string systemDefault = "";

        public string[] Devices => deviceNames.ToArray();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (Instance != null) return;
            var existing = FindFirstObjectByType<CompanionVoiceControl>();
            if (existing != null) { Instance = existing; return; }
            var go = new GameObject("CompanionVoiceControl_Auto");
            go.AddComponent<CompanionVoiceControl>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            enabled = !Application.isBatchMode && PlayerPrefs.GetInt(PrefEnabled, 0) == 1;
            preferredDevice = PlayerPrefs.GetString(PrefDevice, "");
            followDefault = string.IsNullOrEmpty(preferredDevice);
        }

        void Start()
        {
            if (enabled) SetEnabled(true);
            else SetStatus("未开启（需手动勾选）");
        }

        public void SetEnabled(bool on)
        {
            enabled = on;
            PlayerPrefs.SetInt(PrefEnabled, on ? 1 : 0);
            PlayerPrefs.Save();

            if (on)
            {
                pendingStart = true;
                SetStatus("启动中…");
                TryStart();
            }
            else
            {
                pendingStart = false;
                var bridge = CompanionBridge.Instance;
                if (bridge == null) { SetStatus("已关闭"); return; }
                bridge.VoiceIoStop(ok => SetStatus("已关闭"));
            }
        }

        void TryStart()
        {
            var bridge = CompanionBridge.Instance;
            if (bridge == null || string.IsNullOrEmpty(bridge.SessionId))
            {
                // 桥在面板初始化时才创建，这里等一帧再来
                SetStatus("等待本地服务…");
                return;
            }
            pendingStart = false;
            bridge.VoiceIoStart(followDefault ? "" : preferredDevice, (ok, err) =>
                SetStatus(ok ? "正在听…（说「唤醒词 + 命令」）" : "启动失败：" + err));
        }

        /// <summary>面板「测试」：确认监听状态并把当前麦克风显示出来。</summary>
        public void TestMic()
        {
            if (!enabled || !lastRunning) SetEnabled(true);
            SetStatus(lastRunning ? "正在听：说「唤醒词 + 命令」" : "启动中…");
        }

        /// <summary>循环切换麦克风：第一项是「跟随系统默认」，其余是具体设备。</summary>
        public void CycleDevice()
        {
            var options = new List<string> { "" };
            options.AddRange(deviceNames);
            int idx = followDefault ? 0 : Mathf.Max(0, options.IndexOf(preferredDevice));
            idx = (idx + 1) % options.Count;
            string pick = options[idx];
            followDefault = pick == "";
            preferredDevice = pick;
            PlayerPrefs.SetString(PrefDevice, pick);
            PlayerPrefs.Save();

            var bridge = CompanionBridge.Instance;
            if (bridge != null && enabled)
                bridge.VoiceIoStart(pick, (ok, err) =>
                    SetStatus(ok ? (pick == "" ? "跟随系统麦克风" : "麦克风：" + pick) : "切换失败：" + err));
            else
                SetStatus(pick == "" ? "跟随系统麦克风" : "麦克风：" + pick);
        }

        void Update()
        {
            if (pendingStart) TryStart();
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + Mathf.Max(0.3f, pollSeconds);
            if (requestInFlight) return;
            var bridge = CompanionBridge.Instance;
            if (bridge == null) return;
            requestInFlight = true;
            bridge.GetVoiceIoStatus(s =>
            {
                requestInFlight = false;
                if (s == null) return;
                Apply(s);
            });
        }

        void Apply(CompanionBridge.VoiceIoStatus s)
        {
            lastRunning = s.running;
            CurrentDevice = s.device;
            // 关闭时以及异步启动期间，服务端的旧状态不能覆盖本地选择。
            if (enabled && s.running && s.preferred == preferredDevice)
                followDefault = s.followDefault;
            systemDefault = s.systemDefault;
            deviceNames.Clear();
            foreach (var d in s.devices)
                if (d.input > 0 && !deviceNames.Contains(d.name)) deviceNames.Add(d.name);

            string previousState = lastState;
            lastState = s.state;
            if (!string.IsNullOrEmpty(s.lastText) && s.lastText != LastTranscript)
                LastTranscript = s.lastText;
            if (!string.IsNullOrEmpty(s.lastReply) && s.lastReply != LastReply)
            {
                LastReply = s.lastReply;
                if (enabled && s.running && (s.state == "speaking" || previousState == "thinking"))
                    MateEngine.Motion.CompanionPerformance.Instance?.Reply(LastReply, LastTranscript);
                OnCommandHandled?.Invoke(LastTranscript, LastReply);
            }
            SetStatus(MapState(s));
        }

        static string MapState(CompanionBridge.VoiceIoStatus s)
        {
            if (!string.IsNullOrEmpty(s.error)) return "错误：" + s.error;
            switch ((s.state ?? "").ToLowerInvariant())
            {
                case "listening":
                    if (!s.running) return "已关闭";
                    return s.followDefault ? ("正在听…（跟随系统：" + s.device + "）") : ("正在听…（" + s.device + "）");
                case "capturing": return "听到唤醒词，请说指令…";
                case "thinking": return "处理中…";
                case "speaking": return "说话中…";
                case "error": return "错误：" + s.error;
                default: return s.running ? "正在听…" : "未开启";
            }
        }

        void SetStatus(string s)
        {
            if (s == Status) return;
            Status = s;
            OnStatusChanged?.Invoke(s);
        }
    }
}
