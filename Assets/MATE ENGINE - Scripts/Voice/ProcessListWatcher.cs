using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// 应用内授权状态。注意：Windows 桌面程序读取进程列表使用公开的 Process API，
    /// 不存在 OS 级"权限弹窗"；这里的授权是用户在本应用内的明确同意声明。
    /// </summary>
    public enum AppListAuthState
    {
        Unauthorized,   // 未授权：默认状态，不扫描
        Authorized,     // 已授权：正常扫描
        Denied,         // 已拒绝：用户明确拒绝，不扫描
        Unavailable     // 不可用：平台不支持或读取持续失败
    }

    /// <summary>
    /// 读取任务管理器同款进程列表，检测新启动的 App。
    /// 只取进程名，不取窗口标题、不取屏幕内容、不取输入内容。
    /// 默认关闭，所有异常都被吞掉并降级，绝不影响桌宠原有功能。
    /// </summary>
    public class ProcessListWatcher : MonoBehaviour
    {
        public static ProcessListWatcher Instance { get; private set; }

        [Header("应用内授权（非系统权限弹窗）")]
        public AppListAuthState authState = AppListAuthState.Unauthorized;

        [Header("扫描间隔（秒）")]
        public float scanInterval = 1f;
        [Header("同一进程重复提醒冷却（秒）")]
        public float reportCooldown = 60f;
        [Header("启用分类反应")]
        public bool enableReaction = true;

        public event Action<string> OnNewApp;
        public event Action<AppListAuthState> OnAuthStateChanged;

        private const string PrefAuth = "companion.proclist.auth";
        private const string PrefReaction = "companion.proclist.reaction";

        // 纯系统进程与噪声进程，避免开机/后台服务刷屏。
        private static readonly HashSet<string> Ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "system", "idle", "svchost", "lsass", "csrss", "wininit", "services",
            "smss", "conhost", "fontdrvhost", "dwm", "searchindexer", "audiodg",
            "runtimebroker", "applicationframehost", "textinputhost", "lockapp",
            "shellexperiencehost", "startmenuexperiencehost", "spoolsv", "winlogon",
            "taskhostw", "sihclient", "dllhost", "wmiprvse", "securityhealthservice",
            "unity", "unity hub", "companionserver", "python", "pythonw", "py",
            "powershell", "pwsh", "cmd", "bash", "sh", "wsl", "git", "gitbash",
            "node", "npm", "pnpm", "yarn", "dotnet", "ffmpeg", "curl", "wget",
            "tasklist", "grep", "where", "findstr", "robocopy", "conhost",
            "smartscreen", "identity_helper", "useroobebroker", "searchapp", "msmpeng"
        };

        private readonly HashSet<string> baseline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float> lastFired = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        // 首次出现的进程先观察一个扫描周期再播报。命令行工具、安装器、脚本和自动化代理
        // 拉起的一次性子进程往往活不过 1 秒，若立刻播报会误当成"用户打开了新 App"。
        private readonly HashSet<string> pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private float nextScan;
        private int failStreak;
        private bool inited;

        public string LastError { get; private set; } = "";
        public bool IsAuthorized => authState == AppListAuthState.Authorized;

        public static string StatusText(AppListAuthState s)
        {
            switch (s)
            {
                case AppListAuthState.Authorized: return "已授权：正在监测新启动的应用";
                case AppListAuthState.Denied: return "已拒绝：不会读取进程列表";
                case AppListAuthState.Unavailable: return "不可用：当前平台或读取失败";
                default: return "未授权：不会读取进程列表";
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (Instance != null) return;
            var existing = FindObjectOfType<ProcessListWatcher>(true);
            if (existing != null) { Instance = existing; return; }
            new GameObject("ProcessListWatcher").AddComponent<ProcessListWatcher>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;

            enableReaction = PlayerPrefs.GetInt(PrefReaction, 1) == 1;
            int saved = PlayerPrefs.GetInt(PrefAuth, 0);
            authState = saved == 1 ? AppListAuthState.Authorized
                      : saved == 2 ? AppListAuthState.Denied
                      : AppListAuthState.Unauthorized;

            bool win = Application.platform == RuntimePlatform.WindowsPlayer ||
                       Application.platform == RuntimePlatform.WindowsEditor;
            if (!win && authState == AppListAuthState.Authorized)
                SetState(AppListAuthState.Unavailable, "当前平台不支持进程列表读取");
        }

        void Start()
        {
            inited = true;
            if (IsAuthorized) CaptureBaseline();
            UnityEngine.Debug.Log("[ProcessListWatcher] ready state=" + authState);
        }

        void Update()
        {
            if (!inited || !IsAuthorized) return;
            if (Time.realtimeSinceStartup < nextScan) return;
            nextScan = Time.realtimeSinceStartup + Mathf.Max(1f, scanInterval);
            Scan();
        }

        /// <summary>用户主动同意。未授权/已拒绝 -> 已授权；不可用 -> 尝试恢复。</summary>
        public void RequestAuthorization()
        {
            bool win = Application.platform == RuntimePlatform.WindowsPlayer ||
                       Application.platform == RuntimePlatform.WindowsEditor;
            if (!win)
            {
                SetState(AppListAuthState.Unavailable, "当前平台不支持进程列表读取");
                return;
            }
            LastError = "";
            failStreak = 0;
            SetState(AppListAuthState.Authorized, "");
            CaptureBaseline();
        }

        /// <summary>用户明确拒绝。停止扫描并持久化。</summary>
        public void Deny()
        {
            SetState(AppListAuthState.Denied, "");
            baseline.Clear();
        }

        /// <summary>撤销授权，回到未授权状态。</summary>
        public void Revoke()
        {
            SetState(AppListAuthState.Unauthorized, "");
            baseline.Clear();
        }

        /// <summary>不可用时重试恢复。</summary>
        public void Retry()
        {
            LastError = "";
            failStreak = 0;
            bool win = Application.platform == RuntimePlatform.WindowsPlayer ||
                       Application.platform == RuntimePlatform.WindowsEditor;
            if (!win)
            {
                SetState(AppListAuthState.Unavailable, "当前平台不支持进程列表读取");
                return;
            }
            int saved = PlayerPrefs.GetInt(PrefAuth, 0);
            SetState(saved == 2 ? AppListAuthState.Denied : AppListAuthState.Unauthorized, "");
        }

        public void SetReactionEnabled(bool v)
        {
            enableReaction = v;
            PlayerPrefs.SetInt(PrefReaction, v ? 1 : 0);
            PlayerPrefs.Save();
        }

        void SetState(AppListAuthState next, string error)
        {
            LastError = error ?? "";
            if (authState == next) return;
            authState = next;
            int code = next == AppListAuthState.Authorized ? 1 : next == AppListAuthState.Denied ? 2 : 0;
            PlayerPrefs.SetInt(PrefAuth, code);
            PlayerPrefs.Save();
            try { OnAuthStateChanged?.Invoke(next); } catch (Exception e) { UnityEngine.Debug.LogWarning("[ProcessListWatcher] state event: " + e.Message); }
        }

        void CaptureBaseline()
        {
            baseline.Clear();
            pending.Clear();
            try
            {
                ReadNames(baseline);
                failStreak = 0;
                LastError = "";
            }
            catch (Exception e)
            {
                HandleReadFailure(e);
            }
        }

        void Scan()
        {
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                ReadNames(current);
                failStreak = 0;
                LastError = "";
            }
            catch (Exception e)
            {
                HandleReadFailure(e);
                return;
            }

            if (baseline.Count == 0) { baseline.UnionWith(current); return; }

            // 清掉上一轮观察过、本轮已经退出的进程，避免它们残留后又被当成"已确认"。
            if (pending.Count > 0)
            {
                var gone = new List<string>();
                foreach (string n in pending) if (!current.Contains(n)) gone.Add(n);
                foreach (string n in gone) pending.Remove(n);
            }

            var fresh = new List<string>();
            foreach (var name in current)
            {
                if (baseline.Contains(name))
                {
                    // 上一轮就见过，本轮仍在 -> 属于真实停留的应用，确认播报。
                    if (!pending.Remove(name)) continue;
                }
                else if (pending.Add(name))
                {
                    // 第一次出现：只登记，下轮扫描仍在才播报。
                    continue;
                }
                float last = lastFired.ContainsKey(name) ? lastFired[name] : -9999f;
                if (Time.realtimeSinceStartup - last < reportCooldown) continue;
                fresh.Add(name);
            }

            baseline.Clear();
            baseline.UnionWith(current);

            foreach (var name in fresh)
            {
                lastFired[name] = Time.realtimeSinceStartup;
                UnityEngine.Debug.Log("[ProcessListWatcher] new app: " + name);
                try { OnNewApp?.Invoke(name); }
                catch (Exception e) { UnityEngine.Debug.LogWarning("[ProcessListWatcher] app event: " + e.Message); }
            }
        }

        static void ReadNames(HashSet<string> names)
        {
            var processes = Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                {
                    try { AddIfRelevant(names, process.ProcessName); }
                    catch (InvalidOperationException) { } // 枚举后进程已退出
                    catch (System.ComponentModel.Win32Exception) { } // 单个进程不可读
                }
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }

        static void AddIfRelevant(HashSet<string> set, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string name = raw.Trim();
            if (name.Length > 64) name = name.Substring(0, 64);
            foreach (char c in name)
                if (!char.IsLetterOrDigit(c) && c != '.' && c != '_' && c != '-') return;
            if (Ignored.Contains(name)) return;
            set.Add(name);
        }

        void HandleReadFailure(Exception e)
        {
            failStreak++;
            LastError = e.GetType().Name;
            UnityEngine.Debug.LogWarning("[ProcessListWatcher] read failed (" + failStreak + "): " + e.Message);
            if (failStreak >= 3)
            {
                SetState(AppListAuthState.Unavailable, "连续读取失败：" + e.GetType().Name);
                baseline.Clear();
            }
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }
    }
}
