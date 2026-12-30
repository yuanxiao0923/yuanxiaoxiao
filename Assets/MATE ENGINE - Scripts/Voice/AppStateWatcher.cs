using System;
using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// App 状态触发源：轮询 Windows 前台进程名，产生 enter / dwell 事件。
    /// 只取进程名，不取窗口标题、不取输入内容，符合最小必要原则。
    /// 非 Windows 平台自动停用。
    /// </summary>
    public class AppStateWatcher : MonoBehaviour
    {
        public static AppStateWatcher Instance { get; private set; }

        [Header("开关（默认关闭，需用户主动授权）")]
        public bool enabledWatching = false;
        [Header("轮询间隔（秒）")]
        public float pollInterval = 0.5f;
        [Header("停留多久算 dwell（秒）")]
        public float dwellSeconds = 300f;

        [Tooltip("进程名白名单，留空=全部；对应服务端 COMPANION_ALLOWED_APPS")]
        public string[] watchedApps = { "Code", "chrome", "msedge", "WeChat", "explorer" };

        public event Action<string, string> OnAppEvent; // (appName, kind)

        /// <summary>当前前台进程名（未授权或未启用时为空串）。只读，供待机语音按 App 选台词。</summary>
        public string CurrentApp => enabledWatching ? (lastApp ?? "") : "";
        public bool HasForegroundApp => !string.IsNullOrEmpty(CurrentApp);

        private string lastApp = "";
        private float enteredAt;
        private bool dwellFired;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
#endif

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        void OnEnable() { StartCoroutine(Poll()); }

        IEnumerator Poll()
        {
            while (true)
            {
                yield return new WaitForSeconds(Mathf.Max(0.5f, pollInterval));
                if (!enabledWatching) { lastApp = ""; continue; }
                string app = CurrentProcessName();
                if (string.IsNullOrEmpty(app)) continue;

                if (app != lastApp)
                {
                    lastApp = app;
                    enteredAt = Time.realtimeSinceStartup;
                    dwellFired = false;
                    if (InWhitelist(app)) OnAppEvent?.Invoke(app, "enter");
                }
                else if (!dwellFired && Time.realtimeSinceStartup - enteredAt >= dwellSeconds)
                {
                    dwellFired = true;
                    if (InWhitelist(app)) OnAppEvent?.Invoke(app, "dwell");
                }
            }
        }

        bool InWhitelist(string app)
        {
            if (watchedApps == null || watchedApps.Length == 0) return true;
            foreach (var a in watchedApps)
                if (!string.IsNullOrEmpty(a) && app.IndexOf(a, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        static string CurrentProcessName()
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            try
            {
                IntPtr h = GetForegroundWindow();
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == 0) return "";
                return Process.GetProcessById((int)pid).ProcessName;
            }
            catch { return ""; }
#else
            return "";
#endif
        }
    }
}
