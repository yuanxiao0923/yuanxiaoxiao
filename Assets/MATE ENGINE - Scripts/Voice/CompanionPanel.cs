using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using UnityEngine.EventSystems;

namespace MateEngine.Companion
{
    /// <summary>
    /// 陪伴对话面板。运行时挂进原生主菜单 Canvas，风格与机制与原生一致：
    /// - 深色圆角卡片 + 蓝色圆角按钮 + 底部页签（对话 / 设置 / 密钥）
    /// - 注册进 MenuActions：F1 关闭、打开时阻止桌宠移动
    /// - 入口按钮加进原生底部按钮栏（与「模型 / VRM/ME / 重置」同排）
    /// 不修改场景文件，零 GUID 风险；服务全部走本地 CompanionServer。
    /// </summary>
    public class CompanionPanel : MonoBehaviour
    {
        [Header("本机偏好")]
        public bool enableAppWatching = false;
        public bool enableProactive = false;
        public bool enableVoice = false;
        public bool enableStateSense = false;
        [Tooltip("本地语音网关地址（CompanionServer/run-voice.bat）")]
        public string voiceGatewayUrl = "http://127.0.0.1:8765";
        public int maxBubbles = 60;

        // 原生风格配色（贴近主菜单）
        static readonly Color32 CardBg = new Color32(24, 27, 38, 246);
        static readonly Color32 InnerBg = new Color32(34, 38, 52, 255);
        static readonly Color32 FieldBg = new Color32(48, 53, 70, 255);
        static readonly Color32 BtnBlue = new Color32(78, 102, 158, 255);
        static readonly Color32 BtnActive = new Color32(102, 134, 205, 255);
        // 页签专用：选中/未选中差异拉大，一眼能看出当前页
        static readonly Color32 TabIdle = new Color32(54, 68, 104, 255);
        static readonly Color32 TabActive = new Color32(116, 156, 240, 255);
        static readonly Color32 TextMain = new Color32(236, 239, 247, 255);
        static readonly Color32 TextSub = new Color32(158, 168, 190, 255);

        static readonly string[] QuickIds =
        {
            "deepseek", "dashscope", "ark", "moonshot",
            "zhipu", "minimax", "ollama", "mock"
        };
        static readonly string[] QuickNames =
        {
            "DeepSeek", "通义千问", "豆包", "Kimi",
            "智谱", "MiniMax", "本地模型", "模拟"
        };

        private CompanionBridge bridge;
        private GameObject cardGo;
        private RectTransform cardRoot;
        private readonly GameObject[] pages = new GameObject[5];
        private readonly List<Button> tabButtons = new List<Button>();
        private readonly List<Button> providerButtons = new List<Button>();

        private RectTransform chatContent;
        private ScrollRect scroll;
        private InputField input;
        private Text statusText;
        private Text keyStatus;
        private Text personaLabel;
        private InputField keyInput;
        // 人设编辑页
        private InputField personaNameInput;
        private InputField personaSystemInput;
        private InputField personaStyleInput;   // 性格特征，每行一条
        private InputField personaToneInput;
        private InputField personaBoundsInput;  // 行为约束，每行一条
        private Text personaEditStatus;
        private CompanionBridge.PersonaDetail personaOriginal; // 用于取消修改回滚
        private readonly Dictionary<string, InputField> settingsFields = new Dictionary<string, InputField>();
        private readonly List<RectTransform> bubbles = new List<RectTransform>();
        private Text authStatusText;
        private Button authButton;
        private Text reactionStatusText;
        private Text voiceStatusText;
        private Text stateSenseStatusText;
        private Text idleVoiceStatusText;
        private InputField idleIntervalField;
        private bool enableIdleVoice;
        private float idleIntervalPref = 180f;
        private Text appMotionStatusText;
        private Text idleLlmStatusText;
        private bool enableAppMotion = true;
        private bool enableIdleLlm = true;
        private Text voiceCtlStatusText;
        private Text voiceLastText;
        private InputField wakeField;
        private Text appIndexText;
        private bool enableVoiceControl;
        private string lastVoicePanelText = "";

        private Font font;
        private Sprite roundSprite;
        private List<string> personaIds = new List<string>();
        private int personaIndex = -1;
        private string selectedProvider = "mock";
        private bool inited;
        private bool appWired;

        private const string PrefAppWatch = "companion.appwatch";
        private const string PrefProactive = "companion.proactive";
        private const string PrefVoice = "companion.voice";
        private const string PrefStateSense = "companion.state.enabled";
        private const string PrefCardX = "companion.cardX";
        private const string PrefCardY = "companion.cardY";
        private const string PrefCardScale = "companion.cardScale";

        static RectTransform cardRect;

        /// <summary>点击角色判定用：只有真正落在陪伴卡片内的鼠标点才被排除。
        /// 不能用 EventSystem.IsPointerOverGameObject——桌宠原生有全屏透明拖动层，恒为 true。</summary>
        public static bool IsPointerOverCard(Vector2 screen)
        {
            if (cardRect == null || !cardRect.gameObject.activeInHierarchy) return false;
            var c = cardRect.GetComponentInParent<Canvas>();
            var cam = (c != null && c.renderMode != RenderMode.ScreenSpaceOverlay) ? c.worldCamera : null;
            return RectTransformUtility.RectangleContainsScreenPoint(cardRect, screen, cam);
        }

        public static bool IsCardOpen => cardRect != null && cardRect.gameObject.activeInHierarchy;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (FindFirstObjectByType<CompanionPanel>() != null) return;
            var go = new GameObject("CompanionPanel_Auto");
            go.AddComponent<CompanionPanel>();
        }

        void Awake()
        {
            font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            roundSprite = MakeRoundSprite();
            enableAppWatching = PlayerPrefs.GetInt(PrefAppWatch, 0) == 1;
            enableProactive = PlayerPrefs.GetInt(PrefProactive, 0) == 1;
            enableVoice = PlayerPrefs.GetInt(PrefVoice, 0) == 1;
            enableStateSense = PlayerPrefs.GetInt(PrefStateSense, 0) == 1;
            enableIdleVoice = PlayerPrefs.GetInt("companion.idlevoice", 0) == 1;
            idleIntervalPref = PlayerPrefs.GetFloat("companion.idleinterval", 180f);
            enableAppMotion = PlayerPrefs.GetInt("companion.motion.app", 1) == 1;
            enableIdleLlm = PlayerPrefs.GetInt("companion.idlellm", 1) == 1;
            enableVoiceControl = PlayerPrefs.GetInt("companion.voicecontrol", 0) == 1;
        }

        void Start()
        {
            StartCoroutine(Init());
        }

        IEnumerator Init()
        {
            yield return null; // 等原生菜单初始化完成

            bridge = FindFirstObjectByType<CompanionBridge>();
            if (bridge == null)
                bridge = new GameObject("CompanionBridge").AddComponent<CompanionBridge>();
            bridge.OnReply += OnReply;
            bridge.OnError += OnError;
            bridge.enableProactive = enableProactive;

            var host = FindNativeCanvas();
            Transform parent = host != null ? host.transform : transform;
            if (host == null)
            {
                var c = new GameObject("CompanionCanvas", typeof(RectTransform), typeof(Canvas),
                    typeof(CanvasScaler), typeof(GraphicRaycaster));
                var cv = c.GetComponent<Canvas>();
                cv.renderMode = RenderMode.ScreenSpaceOverlay;
                cv.sortingOrder = 300;
                var sc = c.GetComponent<CanvasScaler>();
                sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                sc.referenceResolution = new Vector2(1536, 1024);
                sc.matchWidthOrHeight = 0.5f;
                parent = c.transform;
            }

            BuildCard(parent);
            // 启动默认隐藏：只有主动点击入口（环形 chat 按钮 / 星星按钮 / 陪伴对话按钮）才打开聊天界面
            cardGo.SetActive(false);
            RegisterNativeMenu();
            AddNativeEntryButton();
            TakeoverChatButton();
            TakeoverStarToggle();
            SelectPage(0);

            LoadPersonas();
            LoadLlmConfig();
            LoadSettings();
            bridge.LoadHistory(RebuildHistory);

            ApplyAppWatch();
            ApplyVoice();
            ApplyIdleVoice();
            ApplyAppMotion();
            ApplyIdleLlm();
            if (CompanionStateDriver.Instance != null) CompanionStateDriver.Instance.SetEnabled(enableStateSense);
            WireProcessList();
            inited = true;
            Debug.Log("[CompanionPanel] init done, cardActiveOnStart=" + cardGo.activeSelf + " (expected False)");
        }

        void Update()
        {
            if (!inited) return;
            // 环形菜单每次 Open 会重建按钮实例，周期性补捉新实例并接管
            if (Time.unscaledTime >= nextChatRescan)
            {
                nextChatRescan = Time.unscaledTime + 1f;
                TakeoverChatButton();
            }
            RefreshVoiceControlText();
            if (appWired || AppStateWatcher.Instance == null) return;
            appWired = true;
            AppStateWatcher.Instance.OnAppEvent += (app, kind) => bridge.ReportAppEvent(app, kind);
        }

        void OnDestroy()
        {
            if (bridge != null)
            {
                bridge.OnReply -= OnReply;
                bridge.OnError -= OnError;
            }
        }

        // ---------------- 原生 Canvas / 菜单机制 ----------------

        Canvas FindNativeCanvas()
        {
            var canvases = FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            foreach (var c in canvases)
            {
                foreach (var t in c.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name == "VRMModel" || t.name == "ResetButton" || t.name == "Models")
                        return c;
                }
            }
            return null;
        }

        void RegisterNativeMenu()
        {
            var ma = FindFirstObjectByType<MenuActions>();
            if (ma == null || cardGo == null) return;
            foreach (var e in ma.menuEntries)
                if (e.menu == cardGo) return;
            ma.menuEntries.Add(new MenuEntry { menu = cardGo, blockMovement = true });
        }

        void AddNativeEntryButton()
        {
            Transform bar = null;
            foreach (var btn in FindObjectsByType<Button>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (btn.name == "ResetButton") { bar = btn.transform.parent; break; }
            }
            if (bar == null) return;
            if (bar.Find("CompanionEntry") != null) return;

            var r = Rect("CompanionEntry", bar, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                Vector2.zero, new Vector2(150, 60), new Vector2(0.5f, 0.5f));
            var img = MakeImage(r, BtnBlue);
            var b = r.gameObject.AddComponent<Button>();
            b.targetGraphic = img;
            var t = Text("Label", r, "陪伴对话", 20, TextAnchor.MiddleCenter);
            Stretch(t.rectTransform);
            t.color = TextMain;
            b.onClick.AddListener(ToggleCard);
        }

        void ToggleCard()
        {
            if (cardGo == null) return;
            bool open = !cardGo.activeSelf;
            cardGo.SetActive(open);
            if (open) bridge.LoadHistory(RebuildHistory);
        }

        // ---------------- 原生入口接管 ----------------

        /// <summary>打开陪伴面板并切到对话页（供环形菜单 chat 按钮调用）。</summary>
        public void OpenChat()
        {
            if (cardGo == null) return;
            cardGo.SetActive(true);
            SelectPage(0);
            if (bridge != null) bridge.LoadHistory(RebuildHistory);
        }

        /// <summary>打开陪伴面板并切到密钥页（供 HeaderToggles 星星按钮调用）。</summary>
        public void OpenKey()
        {
            if (cardGo == null) return;
            cardGo.SetActive(true);
            SelectPage(3); // 密钥页现为第 4 页
            if (bridge != null) LoadLlmConfig();
        }

        private readonly HashSet<Xamin.Button> patchedChatButtons = new HashSet<Xamin.Button>();
        private UnityEvent chatAction;
        private float nextChatRescan;

        /// <summary>
        /// 替换环形菜单里 id=chat 按钮的 action：原来调 UISetOnOff.SetOnOff 打开原生本地聊天，
        /// 现在改为打开陪伴对话。
        /// 注意：RemoveAllListeners 无法移除场景序列化的持久调用，因此直接替换整个 UnityEvent 字段；
        /// 且 CircleSelector 每次 Open() 都会重建按钮实例，故持续扫描补捉新实例。
        /// </summary>
        void TakeoverChatButton()
        {
            if (chatAction == null)
            {
                chatAction = new UnityEvent();
                chatAction.AddListener(OpenChat);
            }
            foreach (var b in FindObjectsByType<Xamin.Button>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (b.id != "chat" || patchedChatButtons.Contains(b)) continue;
                b.action = chatAction; // 整字段替换，持久调用一并清除
                patchedChatButtons.Add(b);
                Debug.Log("[CompanionPanel] 已接管环形菜单 chat 按钮 → 陪伴对话");
            }
        }

        /// <summary>
        /// 把 HeaderToggles 的 BloomFX Toggle（stars 图标，图1/图2 第二个按钮）的
        /// onValueChanged 接到 OpenKey：点它即进入密钥填写页。原为空占位，无副作用。
        /// </summary>
        void TakeoverStarToggle()
        {
            Toggle star = null;
            foreach (var t in FindObjectsByType<Toggle>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (t.name == "BloomFX Toggle") { star = t; break; }
            }
            if (star == null)
            {
                // 退而求其次：找 graphic.sprite.name == "stars" 的 Toggle
                foreach (var t in FindObjectsByType<Toggle>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    var img = t.graphic as Image;
                    if (img != null && img.sprite != null && img.sprite.name == "stars") { star = t; break; }
                    var timg = t.targetGraphic as Image;
                    if (timg != null && timg.sprite != null && timg.sprite.name == "stars") { star = t; break; }
                }
            }
            if (star == null) return;

            // 整字段替换，连场景里可能存在的持久调用一起清掉
            star.onValueChanged = new Toggle.ToggleEvent();
            star.onValueChanged.AddListener(on =>
            {
                if (on) OpenKey();
            });
            Debug.Log("[CompanionPanel] 已接管 HeaderToggles 星星按钮 → 密钥填写页");
        }

        // ---------------- UI 构建 ----------------

        void BuildCard(Transform parent)
        {
            cardGo = new GameObject("CompanionCard", typeof(RectTransform));
            cardGo.transform.SetParent(parent, false);
            cardRoot = cardGo.GetComponent<RectTransform>();
            cardRect = cardRoot;
            // 整体缩放而非改 sizeDelta：内部控件全是绝对坐标，缩尺寸会溢出
            float scale = Mathf.Clamp(PlayerPrefs.GetFloat(PrefCardScale, 0.78f), 0.55f, 1f);
            cardRoot.localScale = Vector3.one * scale;
            // 默认停靠右上，避开屏幕中央的角色；位置由拖动持久化
            float savedX = PlayerPrefs.GetFloat(PrefCardX, 430f);
            float savedY = PlayerPrefs.GetFloat(PrefCardY, 210f);
            SetRect(cardRoot, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                new Vector2(savedX, savedY), new Vector2(680, 640), new Vector2(0.5f, 0.5f));
            var bg = MakeImage(cardRoot, CardBg);
            bg.raycastTarget = true;

            var title = Text("Title", cardRoot, "陪伴对话", 22, TextAnchor.MiddleLeft);
            SetRect(title.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(18, -8), new Vector2(-70, 40), new Vector2(0.5f, 1));
            title.color = TextMain;
            // 标题栏作为拖动把手：拖动面板避开角色，不必缩小内容区
            title.raycastTarget = true;
            var dragger = title.gameObject.AddComponent<CardDragger>();
            dragger.target = cardRoot;

            statusText = Text("Status", cardRoot, "连接本地服务中…", 13, TextAnchor.MiddleLeft);
            SetRect(statusText.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(18, -44), new Vector2(-70, 24), new Vector2(0.5f, 1));
            statusText.color = TextSub;

            var close = MakeButton("Close", cardRoot, "×", new Vector2(1, 1), new Vector2(1, 1),
                new Vector2(-14, -14), new Vector2(36, 36));
            close.onClick.AddListener(() => cardGo.SetActive(false));

            // pages 索引必须与 tabs 标签顺序严格一一对应（SelectPage(i) 显示 pages[i]）
            pages[0] = Page("Conversation", cardRoot);   // 对话
            pages[1] = Page("PersonaEdit", cardRoot);    // 人设
            pages[2] = Page("Settings", cardRoot);       // 设置
            pages[3] = Page("Key", cardRoot);            // 密钥
            pages[4] = Page("VoiceControl", cardRoot);   // 语音控制

            BuildConversationPage(pages[0].transform);
            BuildPersonaPage(pages[1].transform);
            BuildSettingsPage(pages[2].transform);
            BuildKeyPage(pages[3].transform);
            BuildVoicePage(pages[4].transform);

            // 底部页签：5 个按钮以卡片中线对称居中
            string[] tabs = { "对话", "人设", "设置", "密钥", "语音" };
            for (int i = 0; i < tabs.Length; i++)
            {
                var b = MakeButton("Tab_" + tabs[i], cardRoot, tabs[i],
                    new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                    new Vector2((i - 2f) * 128, 34), new Vector2(120, 46));
                b.GetComponent<Image>().color = TabIdle;
                int idx = i;
                b.onClick.AddListener(() => SelectPage(idx));
                tabButtons.Add(b);
            }
        }

        GameObject Page(string name, Transform parent)
        {
            // 页面内容区底边抬到页签栏之上（卡片 y≈66），底部按钮不再被页签遮挡
            var r = Rect(name, parent, new Vector2(0, 0), new Vector2(1, 1),
                Vector2.zero, new Vector2(-24, -148), new Vector2(0.5f, 0.5f));
            r.anchoredPosition = new Vector2(0, -8);
            var img = MakeImage(r, InnerBg);
            img.raycastTarget = false;
            return r.gameObject;
        }

        void BuildConversationPage(Transform page)
        {
            // 人设切换：箭头代替 Dropdown（避免模板撑满面板的问题）
            var prev = MakeButton("PersonaPrev", page, "‹", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(60, -22), new Vector2(34, 30));
            prev.onClick.AddListener(() => CyclePersona(-1));
            personaLabel = Text("PersonaName", page, bridge != null ? bridge.personaId : "lazuli", 15, TextAnchor.MiddleCenter);
            SetRect(personaLabel.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(170, -22), new Vector2(150, 30), new Vector2(0.5f, 0.5f));
            personaLabel.color = TextMain;
            var next = MakeButton("PersonaNext", page, "›", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(280, -22), new Vector2(34, 30));
            next.onClick.AddListener(() => CyclePersona(1));

            var viewport = Rect("Viewport", page, new Vector2(0, 0), new Vector2(1, 1),
                Vector2.zero, new Vector2(-24, -130), new Vector2(0.5f, 0.5f));
            viewport.anchoredPosition = new Vector2(0, -12);
            MakeImage(viewport, FieldBg);
            scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            var mask = viewport.gameObject.AddComponent<Mask>();
            mask.showMaskGraphic = true;

            chatContent = Rect("Content", viewport, new Vector2(0.5f, 1), new Vector2(0.5f, 1),
                Vector2.zero, new Vector2(600, 0), new Vector2(0.5f, 1));
            scroll.content = chatContent;
            scroll.viewport = viewport;
            var layout = chatContent.gameObject.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 8;
            layout.padding = new RectOffset(10, 10, 10, 10);
            layout.childControlHeight = true;
            layout.childControlWidth = true;
            layout.childForceExpandHeight = false;
            layout.childForceExpandWidth = true;
            var fitter = chatContent.gameObject.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            // 水平拉伸锚点必须用 offsetMin/offsetMax 控制左右边距。
            // 旧写法 anchoredPosition.x=-90 在拉伸下把左边界推到父级外 -78px，
            // 输入框会突出面板卡片；这里左侧留 16，右侧留 112 给发送按钮。
            var inputBg = Rect("InputBg", page, new Vector2(0, 0), new Vector2(1, 0),
                Vector2.zero, Vector2.zero, new Vector2(0.5f, 0));
            inputBg.offsetMin = new Vector2(16, 10);
            inputBg.offsetMax = new Vector2(-112, 50);
            MakeImage(inputBg, FieldBg);
            input = inputBg.gameObject.AddComponent<InputField>();
            var it = Text("Text", inputBg, "", 14, TextAnchor.MiddleLeft);
            Stretch(it.rectTransform, new Vector2(-16, -6));
            input.textComponent = it;
            var ph = Text("Placeholder", inputBg, "说点什么…", 14, TextAnchor.MiddleLeft);
            ph.color = TextSub;
            Stretch(ph.rectTransform, new Vector2(-16, -6));
            input.placeholder = ph;
            input.onSubmit.AddListener(OnSubmit);

            // 右侧留 16px，与输入框留 6px 间隙；y=30 高 40 => 10~50，与输入框同高。
            var send = MakeButton("Send", page, "发送", new Vector2(1, 0), new Vector2(1, 0),
                new Vector2(-61, 30), new Vector2(90, 40));
            send.onClick.AddListener(() => OnSubmit(input.text));
        }

        void BuildSettingsPage(Transform page)
        {
            string[] keys = { "idle_minutes", "cooldown_minutes", "quiet_hours", "daily_max_proactive", "allowed_apps" };
            string[] labels = { "空闲分钟", "冷却分钟", "静默时段", "每日上限", "App 白名单" };
            for (int i = 0; i < keys.Length; i++)
            {
                var lab = Text("Lab_" + keys[i], page, labels[i], 13, TextAnchor.MiddleLeft);
                SetRect(lab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                    new Vector2(14, -14 - i * 36), new Vector2(120, 26), new Vector2(0, 0.5f));
                lab.color = TextSub;
                settingsFields[keys[i]] = SettingField(page, "Field_" + keys[i], "", -14 - i * 36);
            }
            Checkbox(page, "App 状态监听（需授权）", enableAppWatching, -196, v =>
            {
                enableAppWatching = v;
                PlayerPrefs.SetInt(PrefAppWatch, v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyAppWatch();
            });
            Checkbox(page, "主动触发", enableProactive, -232, v =>
            {
                enableProactive = v;
                PlayerPrefs.SetInt(PrefProactive, v ? 1 : 0);
                PlayerPrefs.Save();
                bridge.enableProactive = v;
            });

            // 读取应用/进程列表权限（应用内授权，非 Windows 系统权限弹窗）
            var authLabel = Text("AuthLabel", page, "读取应用列表", 13, TextAnchor.MiddleLeft);
            SetRect(authLabel.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(14, -266), new Vector2(120, 26), new Vector2(0, 0.5f));
            authLabel.color = TextSub;

            authButton = MakeButton("AuthButton", page, "授权读取", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(150, -266), new Vector2(120, 32));
            authButton.onClick.AddListener(OnAuthButton);

            authStatusText = Text("AuthStatus", page, "未授权：不会读取进程列表", 13, TextAnchor.MiddleLeft);
            SetRect(authStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(282, -266), new Vector2(360, 32), new Vector2(0, 0.5f));
            authStatusText.color = TextSub;

            var authHint = Text("AuthHint", page,
                "仅读取进程名（任务管理器同款），不读窗口标题、画面或输入内容", 11, TextAnchor.MiddleLeft);
            SetRect(authHint.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(16, -294), new Vector2(620, 22), new Vector2(0, 0.5f));
            authHint.color = TextSub;

            var reactionToggle = Checkbox(page, "应用变化反应（表情 / 文字）",
                ProcessListWatcher.Instance != null && ProcessListWatcher.Instance.enableReaction,
                -322, v =>
                {
                    if (ProcessListWatcher.Instance != null) ProcessListWatcher.Instance.SetReactionEnabled(v);
                    reactionStatusText.text = v ? "反应已开启" : "反应已关闭";
                });
            reactionStatusText = Text("ReactionStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(reactionStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(330, -322), new Vector2(280, 24), new Vector2(0, 0.5f));
            reactionStatusText.color = TextSub;
            RefreshAuthStatus();

            // 语音开关放在 -196/-232 行的右侧空白（x>=330），不占用底部保存按钮区域
            CheckboxAt(page, "语音朗读（TTS）", enableVoice, 330, -196, 200, v =>
            {
                enableVoice = v;
                PlayerPrefs.SetInt(PrefVoice, v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyVoice();
            });
            voiceStatusText = Text("VoiceStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(voiceStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(330, -232), new Vector2(280, 24), new Vector2(0, 0.5f));
            voiceStatusText.color = TextSub;
            var voiceTest = MakeButton("VoiceTest", page, "试听", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(600, -196), new Vector2(90, 30));
            voiceTest.onClick.AddListener(() =>
            {
                if (!enableVoice) { voiceStatusText.text = "请先勾选语音朗读"; return; }
                var s = CompanionVoiceSink.Instance;
                if (s == null) { voiceStatusText.text = "语音未初始化"; return; }
                s.SetCategory(null);
                s.Speak("你好呀，语音已经接好啦。");
                voiceStatusText.text = "正在试听…";
            });

            // 状态感知：根据空闲 / 输入中 / 指定应用运行自动切换动作。
            // 映射规则在 CompanionServer/state_actions.json，设置页只提供本机总开关。
            // 位置放在反应行(-322)下方的独立空白行，避免与授权/提示文字重叠。
            stateSenseStatusText = Text("StateSenseStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(stateSenseStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(300, -350), new Vector2(340, 24), new Vector2(0, 0.5f));
            stateSenseStatusText.color = TextSub;
            stateSenseStatusText.text = enableStateSense ? "已开启：按状态自动反应" : "已关闭";
            CheckboxAt(page, "状态感知（自动反应）", enableStateSense, 14, -350, 240, v =>
            {
                enableStateSense = v;
                PlayerPrefs.SetInt(PrefStateSense, v ? 1 : 0);
                PlayerPrefs.Save();
                if (CompanionStateDriver.Instance != null) CompanionStateDriver.Instance.SetEnabled(v);
                stateSenseStatusText.text = v ? "已开启：按状态自动反应" : "已关闭";
            });

            // 待机语音（按当前 App 选台词）+ 触发间隔（写回服务端 voice_interactions.json）
            // 布局：左侧开关，右侧间隔；刻意避开底部居中的「保存设置」按钮（x≈248..408）
            CheckboxAt(page, "待机语音（按 App）", enableIdleVoice, 14, -384, 160, v =>
            {
                enableIdleVoice = v;
                PlayerPrefs.SetInt("companion.idlevoice", v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyIdleVoice();
            });

            var intervalLab = Text("Lab_IdleInterval", page, "间隔(秒)", 13, TextAnchor.MiddleLeft);
            SetRect(intervalLab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(420, -384), new Vector2(52, 26), new Vector2(0, 0.5f));
            intervalLab.color = TextSub;

            var intervalBg = Rect("Field_IdleInterval", page, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(474, -384), new Vector2(64, 26), new Vector2(0, 0.5f));
            MakeImage(intervalBg, FieldBg);
            idleIntervalField = intervalBg.gameObject.AddComponent<InputField>();
            var intervalText = Text("Text", intervalBg, Mathf.RoundToInt(idleIntervalPref).ToString(), 13, TextAnchor.MiddleCenter);
            Stretch(intervalText.rectTransform, new Vector2(-6, -2));
            idleIntervalField.textComponent = intervalText;
            idleIntervalField.text = Mathf.RoundToInt(idleIntervalPref).ToString();
            idleIntervalField.onEndEdit.AddListener(v =>
            {
                if (!float.TryParse(v, out float sec))
                {
                    idleIntervalField.text = Mathf.RoundToInt(idleIntervalPref).ToString();
                    return;
                }
                sec = Mathf.Clamp(sec, 10f, 7200f);
                idleIntervalPref = sec;
                idleIntervalField.text = Mathf.RoundToInt(sec).ToString();
                PlayerPrefs.SetFloat("companion.idleinterval", sec);
                PlayerPrefs.Save();
                var iv = CompanionIdleVoice.Instance;
                if (iv == null) { if (idleVoiceStatusText != null) idleVoiceStatusText.text = "组件未就绪"; return; }
                iv.ApplyInterval(sec, ok =>
                {
                    if (idleVoiceStatusText != null)
                        idleVoiceStatusText.text = ok ? ("已生效：" + Mathf.RoundToInt(sec) + " 秒") : "保存失败（服务未启动？）";
                });
            });

            idleVoiceStatusText = Text("IdleVoiceStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(idleVoiceStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(548, -384), new Vector2(100, 24), new Vector2(0, 0.5f));
            idleVoiceStatusText.color = TextSub;
            idleVoiceStatusText.text = enableIdleVoice ? "已开启" : "已关闭";

            // App 类型驱动动作：按当前前台 App 自动切换坐姿/说话/跳舞（旧轮播会关闭）
            CheckboxAt(page, "场景联动", enableAppMotion, 14, -418, 106, v =>
            {
                enableAppMotion = v;
                PlayerPrefs.SetInt("companion.motion.app", v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyAppMotion();
            });
            CheckboxAt(page, "互动动作", PlayerPrefs.GetInt("companion.motion.interactive",1)!=0, 156, -418, 108, v =>
            {
                MateEngine.Motion.CompanionPerformance.Instance?.Toggle(v);
                if (appMotionStatusText) appMotionStatusText.text = v ? "互动已开启" : "互动已关闭";
            });
            var preview = MakeButton("PreviewMotion",page,"预览动作",new Vector2(0,1),new Vector2(0,1),
                new Vector2(567,-418),new Vector2(112,29));
            preview.onClick.AddListener(() =>
            {
                var p = MateEngine.Motion.CompanionPerformance.Instance;
                if (appMotionStatusText) appMotionStatusText.text = p ? p.Preview() : "请稍后再试";
            });
            appMotionStatusText = Text("AppMotionStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(appMotionStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(308, -418), new Vector2(184, 24), new Vector2(0, 0.5f));
            appMotionStatusText.color = TextSub;
            appMotionStatusText.text = enableAppMotion ? "随前台应用切换" : "使用原生动作";

            // 待机台词：大模型按人设生成 vs 固定台词池
            Checkbox(page, "AI 生成本人设待机台词", enableIdleLlm, -452, v =>
            {
                enableIdleLlm = v;
                PlayerPrefs.SetInt("companion.idlellm", v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyIdleLlm();
            });
            idleLlmStatusText = Text("IdleLlmStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(idleLlmStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(320, -452), new Vector2(300, 24), new Vector2(0, 0.5f));
            idleLlmStatusText.color = TextSub;
            idleLlmStatusText.text = enableIdleLlm ? "用大模型生成（有预算上限）" : "用台词池";

            var save = MakeButton("SaveSettings", page, "保存设置", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(0, 24), new Vector2(160, 40));
            save.onClick.AddListener(() =>
            {
                var vals = new Dictionary<string, string>();
                foreach (var kv in settingsFields) vals[kv.Key] = kv.Value.text;
                bridge.SaveSettings(vals, ok => statusText.text = ok ? "设置已保存" : "设置保存失败");
            });
        }

        /// <summary>语音控制页：唤醒词 / 位置 / 应用登记。麦克风必须由用户手动开启。</summary>
        void BuildVoicePage(Transform page)
        {
            var hint = Text("VcHint", page,
                "先说唤醒词，再说命令：「元宵 打开记事本」「元宵 量子纠缠是什么」\n应用不用填路径、查询不用填位置：系统应用列表按名字找，问题直接问已接入的大模型。",
                12, TextAnchor.UpperLeft);
            SetRect(hint.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(14, -6), new Vector2(-28, 56), new Vector2(0.5f, 1));
            hint.color = TextSub;

            Checkbox(page, "开启语音控制（会请求麦克风权限）", enableVoiceControl, -72, v =>
            {
                enableVoiceControl = v;
                PlayerPrefs.SetInt("companion.voicecontrol", v ? 1 : 0);
                PlayerPrefs.Save();
                var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
                if (vc != null) vc.SetEnabled(v);
                if (voiceCtlStatusText != null)
                    voiceCtlStatusText.text = vc != null ? vc.Status : "组件未就绪";
            });
            voiceCtlStatusText = Text("VcStatus", page, "", 11, TextAnchor.MiddleLeft);
            SetRect(voiceCtlStatusText.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(350, -72), new Vector2(280, 26), new Vector2(0, 0.5f));
            voiceCtlStatusText.color = TextSub;

            var wakeLab = Text("VcLab_Wake", page, "唤醒词", 13, TextAnchor.MiddleLeft);
            SetRect(wakeLab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(14, -116), new Vector2(80, 26), new Vector2(0, 0.5f));
            wakeLab.color = TextSub;
            wakeField = SettingField(page, "Field_Wake", "", -116);

            // 应用索引状态 + 刷新（装了新软件后点一下）
            appIndexText = Text("VcAppIndex", page, "正在读取系统应用列表…", 11, TextAnchor.MiddleLeft);
            SetRect(appIndexText.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(16, -156), new Vector2(-32, 22), new Vector2(0.5f, 1));
            appIndexText.color = TextSub;

            var refresh = MakeButton("VcAppRefresh", page, "刷新应用列表", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(110, -188), new Vector2(160, 34));
            refresh.onClick.AddListener(() =>
            {
                if (bridge == null) return;
                if (appIndexText != null) appIndexText.text = "正在刷新应用列表…";
                bridge.RefreshAppIndex((ok, count, msg) =>
                {
                    if (appIndexText != null)
                        appIndexText.text = ok ? ("系统应用列表：" + count + " 个（可以按名字直接打开）")
                                               : ("刷新失败：" + msg);
                });
            });

            var micTest = MakeButton("VcMicTest", page, "测试麦克风", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(300, -188), new Vector2(140, 34));
            micTest.onClick.AddListener(() =>
            {
                var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
                if (vc == null) { if (voiceCtlStatusText != null) voiceCtlStatusText.text = "组件未就绪"; return; }
                vc.TestMic();
                if (voiceCtlStatusText != null) voiceCtlStatusText.text = "测试中：说一句话…";
            });

            var micSwitch = MakeButton("VcMicSwitch", page, "切换麦克风", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(460, -188), new Vector2(140, 34));
            micSwitch.onClick.AddListener(() =>
            {
                var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
                if (vc == null) return;
                vc.CycleDevice();
                if (voiceCtlStatusText != null)
                    voiceCtlStatusText.text = vc.ModeLabel + "（共 " + (vc.Devices.Length + 1) + " 个选项）";
            });

            var save = MakeButton("SaveVoice", page, "保存语音设置", new Vector2(0.5f, 1), new Vector2(0.5f, 1),
                new Vector2(0, -246), new Vector2(200, 40));
            save.onClick.AddListener(() =>
            {
                if (bridge == null) return;
                string phrases = wakeField != null ? wakeField.text.Trim() : "";
                if (string.IsNullOrEmpty(phrases))
                {
                    voiceCtlStatusText.text = "唤醒词不能为空";
                    return;
                }
                bridge.SaveVoiceControl(phrases, (ok, msg) =>
                {
                    if (voiceCtlStatusText != null)
                        voiceCtlStatusText.text = ok ? "已保存，立即生效" : ("保存失败：" + msg);
                    if (ok && MateEngine.VoiceControl.CompanionVoiceControl.Instance != null
                        && enableVoiceControl)
                        MateEngine.VoiceControl.CompanionVoiceControl.Instance.SetEnabled(true);
                });
            });

            voiceLastText = Text("VcLast", page, "", 12, TextAnchor.UpperLeft);
            SetRect(voiceLastText.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(16, -300), new Vector2(-32, 140), new Vector2(0.5f, 1));
            voiceLastText.color = TextSub;

            if (bridge != null)
            {
                bridge.LoadVoiceControl(s =>
                {
                    if (s == null) return;
                    if (wakeField != null) wakeField.text = s.wakePhrases;
                    SetAppIndexText(s.appCount);
                });
            }
        }

        void SetAppIndexText(int count)
        {
            if (appIndexText == null) return;
            appIndexText.text = count > 0
                ? ("系统应用列表：" + count + " 个（可以按名字直接打开）")
                : "系统应用列表为空，点右边刷新试试";
        }

        /// <summary>语音控制页的状态刷新（识别到的文本与回复）。</summary>
        void RefreshVoiceControlText()
        {
            if (voiceLastText == null) return;
            var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
            string text = vc == null
                ? "语音组件未就绪"
                : "状态：" + vc.Status
                  + "\n识别：" + (string.IsNullOrEmpty(vc.LastTranscript) ? "—" : vc.LastTranscript)
                  + "\n回复：" + (string.IsNullOrEmpty(vc.LastReply) ? "—" : vc.LastReply);
            if (text == lastVoicePanelText) return;
            lastVoicePanelText = text;
            voiceLastText.text = text;
            if (voiceCtlStatusText != null && vc != null) voiceCtlStatusText.text = vc.Status;
        }

        void BuildKeyPage(Transform page)
        {
            var hint = Text("Hint", page, "选择厂商 → 粘贴密钥 → 保存并测试。密钥只写本机 .env，不上传。", 12, TextAnchor.MiddleLeft);
            SetRect(hint.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(14, -6), new Vector2(-28, 24), new Vector2(0.5f, 1));
            hint.color = TextSub;

            // 厂商快捷按钮：两行四列
            for (int i = 0; i < QuickIds.Length; i++)
            {
                int row = i / 4, col = i % 4;
                var b = MakeButton("Provider_" + QuickIds[i], page, QuickNames[i],
                    new Vector2(0, 1), new Vector2(0, 1),
                    new Vector2(96 + col * 150, -44 - row * 48), new Vector2(140, 40));
                string pid = QuickIds[i];
                b.onClick.AddListener(() => SelectProvider(pid));
                providerButtons.Add(b);
            }

            var keyBg = Rect("KeyBg", page, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(0, -146), new Vector2(-28, 40), new Vector2(0.5f, 1));
            MakeImage(keyBg, FieldBg);
            keyInput = keyBg.gameObject.AddComponent<InputField>();
            keyInput.contentType = InputField.ContentType.Password;
            var kt = Text("Text", keyBg, "", 14, TextAnchor.MiddleLeft);
            Stretch(kt.rectTransform, new Vector2(-16, -6));
            keyInput.textComponent = kt;
            var kph = Text("Placeholder", keyBg, "粘贴 API Key（本地模型 / 模拟无需填）", 13, TextAnchor.MiddleLeft);
            kph.color = TextSub;
            Stretch(kph.rectTransform, new Vector2(-16, -6));
            keyInput.placeholder = kph;

            var saveTest = MakeButton("SaveAndTest", page, "保存并测试", new Vector2(0.5f, 1), new Vector2(0.5f, 1),
                new Vector2(0, -204), new Vector2(220, 44));
            saveTest.onClick.AddListener(SaveAndTest);

            keyStatus = Text("KeyStatus", page, "读取配置中…", 13, TextAnchor.UpperLeft);
            SetRect(keyStatus.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(14, -234), new Vector2(-28, 70), new Vector2(0, 1));
            keyStatus.color = TextSub;
        }

        // ---------------- 人设编辑页 ----------------

        void BuildPersonaPage(Transform page)
        {
            var hint = Text("Hint", page, "修改后立即生效，用于后续对话；留空的必填项会被拒绝。性格/约束每行一条。", 12, TextAnchor.MiddleLeft);
            SetRect(hint.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(14, -4), new Vector2(-28, 26), new Vector2(0.5f, 1));
            hint.color = TextSub;

            personaNameInput = PersonaField(page, "名称", -34, 30, false);
            personaSystemInput = PersonaField(page, "角色背景", -70, 56, true);
            personaStyleInput = PersonaField(page, "性格特征", -132, 56, true);
            personaToneInput = PersonaField(page, "回复语气", -194, 30, false);
            personaBoundsInput = PersonaField(page, "行为约束", -230, 56, true);

            personaEditStatus = Text("PersonaStatus", page, "读取人设中…", 12, TextAnchor.MiddleLeft);
            SetRect(personaEditStatus.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(14, -294), new Vector2(-28, 24), new Vector2(0.5f, 1));
            personaEditStatus.color = TextSub;

            var save = MakeButton("PersonaSave", page, "保存", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(-184, 18), new Vector2(112, 36));
            save.onClick.AddListener(SavePersonaEdit);
            var cancel = MakeButton("PersonaCancel", page, "取消修改", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(-56, 18), new Vector2(112, 36));
            cancel.onClick.AddListener(CancelPersonaEdit);
            var reset = MakeButton("PersonaReset", page, "恢复默认", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(72, 18), new Vector2(112, 36));
            reset.onClick.AddListener(ResetPersonaEdit);
        }

        /// <summary>带左侧标签的输入框，y 为相对顶部的负偏移，h 为高度。</summary>
        InputField PersonaField(Transform page, string label, float y, float h, bool multi)
        {
            var lab = Text("Lab_" + label, page, label, 13, TextAnchor.MiddleLeft);
            SetRect(lab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(4, y), new Vector2(78, h), new Vector2(0, 1));
            lab.color = TextMain;

            var bg = Rect("Field_" + label, page, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(84, y), new Vector2(-96, h), new Vector2(0, 1));
            MakeImage(bg, FieldBg);
            var f = bg.gameObject.AddComponent<InputField>();
            if (multi) f.lineType = InputField.LineType.MultiLineNewline;
            var t = Text("Text", bg, "", multi ? 12 : 13, TextAnchor.UpperLeft);
            Stretch(t.rectTransform, new Vector2(-12, -4));
            f.textComponent = t;
            f.onValueChanged.AddListener(_ =>
            {
                if (personaOriginal == null || writingPersona) return;
                personaDirty = true;
                personaEditStatus.text = "已修改，尚未保存";
            });
            return f;
        }

        /// <summary>切到人设页时加载当前人设（保留原始快照供取消回滚）。</summary>
        int editVersion;
        bool writingPersona, personaDirty;
        void SetPersonaEditable(bool editable)
        {
            personaNameInput.interactable = personaSystemInput.interactable =
                personaToneInput.interactable = personaStyleInput.interactable =
                personaBoundsInput.interactable = editable;
        }
        void LoadPersonaForEdit()
        {
            if (bridge == null || writingPersona) return;
            if (personaDirty && personaOriginal != null && personaOriginal.id == bridge.personaId) return;
            SetPersonaEditable(false);
            int version=++editVersion;
            string id=bridge.personaId;
            personaOriginal=null;
            personaEditStatus.text = "读取人设中…";
            bridge.LoadPersonaDetail(bridge.personaId, d =>
            {
                if (version!=editVersion || id!=bridge.personaId) return;
                if (d == null || d.id != id) { personaEditStatus.text = "读取失败，请确认本地服务已启动"; return; }
                personaOriginal = d;
                bridge.RememberName(id,d.name);
                if (personaLabel) personaLabel.text=d.name;
                ApplyPersonaToFields(d);
                SetPersonaEditable(true);
                personaEditStatus.text = "已加载：" + d.name + "（改完点保存立即生效）";
            });
        }

        void ApplyPersonaToFields(CompanionBridge.PersonaDetail d)
        {
            personaDirty = false;
            personaNameInput.SetTextWithoutNotify(d.name);
            personaSystemInput.SetTextWithoutNotify(d.system);
            personaToneInput.SetTextWithoutNotify(d.tone);
            personaStyleInput.SetTextWithoutNotify(string.Join("\n", d.speaking_style));
            personaBoundsInput.SetTextWithoutNotify(string.Join("\n", d.boundaries));
        }

        void SavePersonaEdit()
        {
            if (bridge == null || writingPersona) return;
            if (personaOriginal==null || personaOriginal.id!=bridge.personaId)
            { personaEditStatus.text="请先加载当前人设，再保存修改"; return; }
            string name = personaNameInput.text.Trim();
            string system = personaSystemInput.text.Trim();
            // 客户端先做必填校验，避免无谓请求
            if (string.IsNullOrEmpty(name)) { personaEditStatus.text = "名称不能为空"; return; }
            if (string.IsNullOrEmpty(system)) { personaEditStatus.text = "角色背景不能为空"; return; }

            // 只同步明确的自我介绍，保留其他背景文字及标点。
            if (name != personaOriginal.name && !string.IsNullOrEmpty(personaOriginal.name))
            {
                foreach (var prefix in new[] { "你是", "我是", "我叫", "你叫", "我的名字是", "你的名字是" })
                {
                    string intro = prefix + personaOriginal.name;
                    if (!system.StartsWith(intro, StringComparison.Ordinal)) continue;
                    if (system.Length > intro.Length && !char.IsWhiteSpace(system[intro.Length]) &&
                        "，,。.!！?？:：、；;".IndexOf(system[intro.Length]) < 0) continue;
                    system = prefix + name + system.Substring(intro.Length);
                    break;
                }
            }
            var d = new CompanionBridge.PersonaDetail
            {
                id = bridge.personaId,
                name = name,
                system = system,
                tone = personaToneInput.text.Trim(),
                speaking_style = SplitLines(personaStyleInput.text),
                boundaries = SplitLines(personaBoundsInput.text),
            };
            writingPersona=true;
            SetPersonaEditable(false);
            personaEditStatus.text = "保存中…";
            bridge.SavePersonaDetail(d, (ok, detail) =>
            {
                if (ok)
                {
                    bridge.LoadPersonaDetail(d.id, saved =>
                    {
                        writingPersona=false; SetPersonaEditable(true);
                        if (saved==null || saved.id!=d.id || saved.name!=d.name ||
                            saved.system!=d.system || saved.tone!=d.tone ||
                            !saved.speaking_style.SequenceEqual(d.speaking_style) ||
                            !saved.boundaries.SequenceEqual(d.boundaries))
                        { personaEditStatus.text="未能核实保存结果，请重试或取消修改后重新加载"; return; }
                        personaOriginal=saved;
                        ApplyPersonaToFields(saved);
                        bridge.RememberName(saved.id,saved.name);
                        personaEditStatus.text="已保存并核对，下一条对话生效";
                        if (personaLabel) personaLabel.text=saved.name;
                    });
                    return;
                }
                writingPersona=false; SetPersonaEditable(true);
                personaEditStatus.text = "保存失败：" + (string.IsNullOrEmpty(detail) ? "请检查输入" : detail);
            });
        }

        void CancelPersonaEdit()
        {
            if (writingPersona) return;
            if (personaOriginal == null) { LoadPersonaForEdit(); return; }
            ApplyPersonaToFields(personaOriginal);
            personaEditStatus.text = "已取消修改，恢复为：" + personaOriginal.name;
        }

        void ResetPersonaEdit()
        {
            if (bridge == null || writingPersona || personaOriginal==null) return;
            writingPersona=true;
            SetPersonaEditable(false);
            personaEditStatus.text = "恢复中…";
            bridge.ResetPersona(bridge.personaId, (ok, detail) =>
            {
                writingPersona=false; SetPersonaEditable(true);
                if (!ok) { personaEditStatus.text = "恢复失败：" + detail; return; }
                personaDirty=false;
                LoadPersonaForEdit();
            });
        }

        static List<string> SplitLines(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (var raw in text.Split('\n', '\r'))
                if (!string.IsNullOrWhiteSpace(raw)) list.Add(raw.Trim());
            return list;
        }

        // ---------------- 数据回调 ----------------

        void SelectPage(int idx)
        {
            for (int i = 0; i < pages.Length; i++)
                if (pages[i] != null) pages[i].SetActive(i == idx);
            for (int i = 0; i < tabButtons.Count; i++)
            {
                var img = tabButtons[i].GetComponent<Image>();
                if (img != null) img.color = i == idx ? TabActive : TabIdle;
            }
            // 切到人设页时刷新当前人设（每次进入都读，保证显示最新）
            if (idx == 1 && inited) LoadPersonaForEdit();
        }

        void SelectProvider(string pid)
        {
            selectedProvider = pid;
            for (int i = 0; i < providerButtons.Count; i++)
            {
                var img = providerButtons[i].GetComponent<Image>();
                if (img != null) img.color = QuickIds[i] == pid ? BtnActive : BtnBlue;
            }
            bool needKey = pid != "ollama" && pid != "mock";
            ((Text)keyInput.placeholder).text = needKey ? "粘贴 API Key（留空保持原密钥）" : "无需密钥";
            int index = Array.IndexOf(QuickIds, pid);
            keyStatus.text = "已选择 " + (index >= 0 ? QuickNames[index] : pid);
        }

        void SaveAndTest()
        {
            string pid = selectedProvider;
            keyStatus.text = "保存配置中…";
            bridge.SaveLlmConfig(pid, keyInput.text, "", "", (ok, msg) =>
            {
                if (!ok) { keyStatus.text = "保存失败：" + msg; return; }
                keyInput.text = ""; // 不在内存里留密钥
                keyStatus.text = "已保存，正在测试连接…";
                bridge.TestLlm((testOk, testMsg) =>
                {
                    keyStatus.text = (testOk ? "连接正常 · " : "测试失败 · ") + testMsg;
                    if (testOk) bridge.LoadLlmConfig(RefreshKeyState);
                });
            });
        }

        void LoadLlmConfig()
        {
            bridge.LoadLlmConfig(cfg =>
            {
                if (cfg == null)
                {
                    keyStatus.text = "暂时无法连接本地服务，请稍后重新打开密钥页。";
                    return;
                }
                string pid = cfg.providers.Any(p => p.id == cfg.provider) ? cfg.provider : "mock";
                selectedProvider = pid;
                SelectProvider(pid);
                RefreshKeyState(cfg);
            });
        }

        void RefreshKeyState(CompanionBridge.LlmConfig cfg)
        {
            if (cfg == null) return;
            bool needKey = cfg.provider != "ollama" && cfg.provider != "mock";
            keyStatus.text = "当前模型：" + cfg.provider
                + (cfg.model != null && cfg.model.Length > 0 ? " / " + cfg.model : "")
                + "\n密钥：" + (needKey ? (cfg.keyConfigured ? "已配置" : "未配置") : "不需要");
        }

        void LoadPersonas()
        {
            bridge.LoadPersonas(ids =>
            {
                personaIds = ids;
                personaIndex = ids.IndexOf(bridge.personaId);
                if (ids.Count==0) { statusText.text="人设列表暂不可用，请打开人设页重试"; return; }
                if (personaLabel != null && personaIndex >= 0) personaLabel.text = bridge.DisplayName(ids[personaIndex]);
                statusText.text = "本地服务已连接 · " + ids.Count + " 个人设";
            });
        }

        void CyclePersona(int delta)
        {
            if (writingPersona) return;
            if (personaIds.Count == 0) { LoadPersonas(); return; }
            if (personaIds.Count == 1 && personaIds[0]==bridge.personaId) { SelectPage(1); return; }
            if (personaDirty)
            {
                SelectPage(1);
                personaEditStatus.text = "请先保存或取消修改，再切换人设";
                return;
            }
            personaIndex = (personaIndex + delta + personaIds.Count) % personaIds.Count;
            string id = personaIds[personaIndex];
            personaLabel.text = bridge.DisplayName(id);
            ++editVersion;
            personaOriginal = null;
            foreach (var b in bubbles) Destroy(b.gameObject);
            bubbles.Clear();
            bridge.SwitchPersona(id, pid =>
            {
                statusText.text = "已切换人设：" + bridge.DisplayName(pid);
                if (CompanionTapVoice.Instance != null) CompanionTapVoice.Instance.RefreshLines();
                bridge.LoadHistory(RebuildHistory);
            });
            if (pages[1].activeSelf) LoadPersonaForEdit();
        }

        void LoadSettings()
        {
            bridge.LoadSettings(d =>
            {
                foreach (var kv in d)
                    if (settingsFields.TryGetValue(kv.Key, out var f)) f.text = kv.Value;
                ApplyAppWatch();
            });
        }

        void ApplyAppWatch()
        {
            if (AppStateWatcher.Instance != null)
            {
                AppStateWatcher.Instance.enabledWatching = enableAppWatching;
                var apps = settingsFields.ContainsKey("allowed_apps") ? settingsFields["allowed_apps"].text : "";
                if (!string.IsNullOrEmpty(apps))
                    AppStateWatcher.Instance.watchedApps = apps.Split(',');
            }
        }

        /// <summary>待机语音开关：本机开关 + 语音总开关，两者都开才会出声。</summary>
        void ApplyIdleVoice()
        {
            var iv = CompanionIdleVoice.Instance;
            if (iv == null) return;
            iv.voiceEnabled = enableVoice;
            iv.SetEnabled(enableIdleVoice);
            if (idleVoiceStatusText != null)
                idleVoiceStatusText.text = !enableIdleVoice ? "已关闭"
                    : (enableVoice ? "已开启" : "需先开启语音朗读");
        }

        /// <summary>App 动作接管开关：关掉就把动作控制权还给旧的定时轮播。</summary>
        void ApplyAppMotion()
        {
            var d = MateEngine.Motion.AppMotionDirector.Instance;
            if (d == null) return;
            d.SetEnabled(enableAppMotion);
            if (appMotionStatusText != null)
                appMotionStatusText.text = enableAppMotion ? "随前台应用切换" : "使用原生动作";
        }

        /// <summary>待机台词来源：大模型生成 / 固定台词池。</summary>
        void ApplyIdleLlm()
        {
            var iv = CompanionIdleVoice.Instance;
            if (iv != null) iv.useLlm = enableIdleLlm;
            if (idleLlmStatusText != null)
                idleLlmStatusText.text = enableIdleLlm ? "用大模型生成（有预算上限）" : "用台词池";
        }

        /// <summary>根据设置页开关注入/移除语音实现，并探测网关在线状态。</summary>
        void ApplyVoice()
        {
            if (bridge == null) return;
            bridge.speakReply = enableVoice;
            // 待机语音跟随语音总开关：关掉朗读就不该再出声
            if (CompanionIdleVoice.Instance != null) CompanionIdleVoice.Instance.voiceEnabled = enableVoice;
            if (idleVoiceStatusText != null)
                idleVoiceStatusText.text = !enableIdleVoice ? "已关闭"
                    : (enableVoice ? "已开启" : "需先开启语音朗读");
            // 点击角色的语音反馈与聊天朗读共用同一个总开关：默认关闭，不影响原功能
            CompanionTapVoice.GetOrCreate().SetEnabled(enableVoice);
            if (!enableVoice)
            {
                bridge.SetVoiceSink(null); // 回退 NullVoiceSink，静音但不影响其余链路
                if (CompanionVoiceSink.Instance != null) CompanionVoiceSink.Instance.Stop();
                if (voiceStatusText != null) voiceStatusText.text = "语音关闭（聊天/点击均不播放）";
                return;
            }
            var sink = CompanionVoiceSink.GetOrCreate(voiceGatewayUrl);
            bridge.SetVoiceSink(sink);
            if (voiceStatusText != null) voiceStatusText.text = "正在检测语音服务…";
            sink.ProbeHealth((ok, body) =>
            {
                if (voiceStatusText == null) return;
                voiceStatusText.text = ok
                    ? "语音在线 · 聊天/点击/App 反应可朗读"
                    : "语音服务离线：请运行 run-voice.bat 与 run-tts.bat";
            });
        }

        // ---------------- 应用列表权限与分类反应 ----------------

        void WireProcessList()
        {
            var w = ProcessListWatcher.Instance;
            if (w == null) { RefreshAuthStatus(); return; }
            w.OnAuthStateChanged += _ => RefreshAuthStatus();
            w.OnNewApp += OnNewAppDetected;
            RefreshAuthStatus();
        }

        void RefreshAuthStatus()
        {
            var w = ProcessListWatcher.Instance;
            if (w == null)
            {
                if (authStatusText != null) { authStatusText.text = "不可用：组件未加载"; authStatusText.color = TextSub; }
                return;
            }
            var s = w.authState;
            authStatusText.text = ProcessListWatcher.StatusText(s);
            authStatusText.color = s == AppListAuthState.Authorized
                ? new Color32(126, 204, 150, 255)
                : (s == AppListAuthState.Unauthorized ? TextSub : new Color32(220, 132, 132, 255));
            if (authButton != null)
            {
                var t = authButton.GetComponentInChildren<Text>();
                if (t != null)
                    t.text = s == AppListAuthState.Authorized ? "拒绝读取"
                           : s == AppListAuthState.Denied ? "重新授权"
                           : s == AppListAuthState.Unavailable ? "重试检测" : "授权读取";
            }
            if (reactionStatusText != null)
                reactionStatusText.text = w.enableReaction ? "反应已开启" : "反应已关闭";
        }

        void OnAuthButton()
        {
            var w = ProcessListWatcher.Instance;
            if (w == null) return;
            try
            {
                if (w.IsAuthorized) w.Deny();
                else if (w.authState == AppListAuthState.Unavailable) w.Retry();
                else w.RequestAuthorization();
                RefreshAuthStatus();
                statusText.text = ProcessListWatcher.StatusText(w.authState);
            }
            catch (Exception e)
            {
                statusText.text = "权限操作失败：" + e.GetType().Name;
                Debug.LogWarning("[CompanionPanel] auth: " + e.Message);
            }
        }

        void OnNewAppDetected(string appName)
        {
            if (string.IsNullOrEmpty(appName) || bridge == null) return;
            var w = ProcessListWatcher.Instance;
            if (w == null || !w.enableReaction) return;

            UnityEngine.Debug.Log("[CompanionPanel] classify request: " + appName);
            bridge.ClassifyApp(appName, r =>
            {
                if (r == null) return;
                UnityEngine.Debug.Log("[CompanionPanel] classified " + r.appName + " -> " + r.category + " (" + r.source + ")");
                if (r.category == "unknown")
                {
                    statusText.text = "未知应用类型：" + r.appName;
                    return;
                }
                string line = string.IsNullOrEmpty(r.reaction)
                    ? DefaultReaction(r.category, r.label) : r.reaction;
                AddBubble(line, false, "app_event", true);
                if (CompanionReaction.Instance != null) CompanionReaction.Instance.React(r.category);
                bridge.SpeakReaction(line, r.category);
                statusText.text = "新应用：" + r.appName + " · " + r.label + (r.cached ? "（缓存）" : "");
            });
        }

        static string DefaultReaction(string category, string label)
        {
            switch ((category ?? "").ToLowerInvariant())
            {
                case "game": return "哦，你又开始玩游戏啦。";
                case "devtool": return "开工了？我陪着你。";
                case "browser": return "又在摸鱼？哼。";
                case "chat": return "有人在找你呀，我先安静待着。";
                case "media": return "放松一下也挺好的。";
                case "office": return "认真工作呢，我不打扰。";
                default: return "你打开了一个新东西呢。";
            }
        }

        void OnSubmit(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!bridge.TrySubmitText(text)) return;
            AddBubble(text, true, "user");
            if (input != null) input.text = "";
        }

        void OnReply(string reply) => AddBubble(reply, false, "assistant");

        void OnError(string msg)
        {
            statusText.text = "错误：" + msg;
            Debug.LogWarning("[CompanionPanel] " + msg);
        }

        void RebuildHistory(List<CompanionBridge.ChatLine> lines)
        {
            foreach (var b in bubbles) Destroy(b.gameObject);
            bubbles.Clear();
            foreach (var l in lines.TakeLast(maxBubbles))
                AddBubble(l.content, l.role == "user", l.source);
            StartCoroutine(ScrollBottom());
        }

        void AddBubble(string text, bool isUser, string source, bool animate = false)
        {
            var r = Rect("Bubble", chatContent, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero, new Vector2(0.5f, 0.5f));
            var bg = MakeImage(r, isUser ? new Color32(58, 92, 78, 255) : new Color32(52, 60, 96, 255));
            bg.raycastTarget = false;
            var t = Text("Text", r, text, 14, TextAnchor.UpperLeft);
            Stretch(t.rectTransform, new Vector2(-20, -8));
            // 气泡高度由 LayoutElement 决定，bestFit 反而会把字号压到最小值，关掉。
            t.resizeTextForBestFit = false;
            // 关键修复：VerticalLayoutGroup 只读取「子元素自身」的 ILayoutElement，
            // 不会递归到 Bubble 的子级 Text。原来 Bubble 自身没有任何 ILayoutElement，
            // preferredHeight = 0 → 每个气泡被分配 0 高度 → 整块对话区空白（连自己发的都看不见）。
            // 显式给 LayoutElement 一个按文本估算的高度，气泡才有可见尺寸。
            // 同时不要在 Bubble 上挂 ContentSizeFitter：它会和父级 LayoutGroup 抢 sizeDelta。
            var le = r.gameObject.AddComponent<LayoutElement>();
            le.minHeight = 38f;
            le.preferredHeight = EstimateBubbleHeight(text);
            bubbles.Add(r);
            while (bubbles.Count > maxBubbles)
            {
                var old = bubbles[0];
                bubbles.RemoveAt(0);
                Destroy(old.gameObject);
            }
            StartCoroutine(ScrollBottom());
            if (animate) StartCoroutine(BubblePop(r));
        }

        /// <summary>按中英文字符宽度估算气泡高度，不依赖 Unity 布局系统的隐式 preferred 计算。</summary>
        static float EstimateBubbleHeight(string s)
        {
            if (string.IsNullOrEmpty(s)) return 40f;
            const float cjkW = 14f, asciiW = 8f, lineW = 540f, lineH = 20f;
            float w = 0f;
            int lines = 1;
            foreach (char c in s)
            {
                if (c == '\n') { lines++; w = 0f; continue; }
                float cw = c > 0x2E80 ? cjkW : asciiW;
                if (w + cw > lineW) { lines++; w = cw; }
                else w += cw;
            }
            return Mathf.Max(40f, lines * lineH + 18f);
        }

        /// <summary>气泡弹入动画：只改 UI localScale，不碰角色或场景对象。</summary>
        IEnumerator BubblePop(RectTransform r)
        {
            if (r == null) yield break;
            float t = 0f;
            r.localScale = new Vector3(0.6f, 0.6f, 1f);
            while (t < 0.28f && r != null)
            {
                t += Time.unscaledDeltaTime;
                float k = Mathf.Clamp01(t / 0.28f);
                float s = Mathf.Lerp(0.6f, 1f, k) * (1f + 0.08f * Mathf.Sin(k * Mathf.PI));
                r.localScale = new Vector3(s, s, 1f);
                yield return null;
            }
            if (r != null) r.localScale = Vector3.one;
        }

        IEnumerator ScrollBottom()
        {
            yield return null;
            Canvas.ForceUpdateCanvases();
            if (scroll != null) scroll.verticalNormalizedPosition = 0f;
        }

        // ---------------- UI 辅助 ----------------

        static Sprite MakeRoundSprite()
        {
            const int size = 64, radius = 14;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int dx = x < radius ? radius - x : (x >= size - radius ? x - (size - radius - 1) : 0);
                    int dy = y < radius ? radius - y : (y >= size - radius ? y - (size - radius - 1) : 0);
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    byte a = d <= radius ? (byte)255 : (byte)Mathf.Clamp((radius + 0.5f - d) * 255, 0, 255);
                    px[y * size + x] = new Color32(255, 255, 255, a);
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.filterMode = FilterMode.Bilinear;
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
                100f, 0, SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius));
        }

        RectTransform Rect(string name, Transform parent, Vector2 aMin, Vector2 aMax, Vector2 pos, Vector2 size, Vector2 pivot)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var r = go.GetComponent<RectTransform>();
            r.anchorMin = aMin; r.anchorMax = aMax; r.pivot = pivot;
            r.anchoredPosition = pos; r.sizeDelta = size;
            return r;
        }

        void SetRect(RectTransform r, Vector2 aMin, Vector2 aMax, Vector2 pos, Vector2 size, Vector2 pivot)
        {
            r.anchorMin = aMin; r.anchorMax = aMax; r.pivot = pivot;
            r.anchoredPosition = pos; r.sizeDelta = size;
        }

        void Stretch(RectTransform r, Vector2 inset = default)
        {
            r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one;
            r.pivot = new Vector2(0.5f, 0.5f);
            r.anchoredPosition = Vector2.zero;
            r.sizeDelta = inset;
        }

        Image MakeImage(RectTransform r, Color color)
        {
            var img = r.gameObject.AddComponent<Image>();
            img.color = color;
            return img;
        }

        Text Text(string name, Transform parent, string content, int size, TextAnchor align)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            var t = go.GetComponent<Text>();
            t.font = font;
            t.fontSize = size;
            t.alignment = align;
            t.text = content;
            t.color = TextMain;
            t.supportRichText = false;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            return t;
        }

        Button MakeButton(string name, Transform parent, string label, Vector2 aMin, Vector2 aMax, Vector2 pos, Vector2 size)
        {
            var r = Rect(name, parent, aMin, aMax, pos, size, new Vector2(0.5f, 0.5f));
            var img = MakeImage(r, BtnBlue);
            img.sprite = roundSprite;
            img.type = Image.Type.Sliced;
            var b = r.gameObject.AddComponent<Button>();
            b.targetGraphic = img;
            var t = Text("Label", r, label, 16, TextAnchor.MiddleCenter);
            Stretch(t.rectTransform);
            t.color = TextMain;
            return b;
        }

        InputField SettingField(Transform parent, string name, string hint, float y)
        {
            var bg = Rect(name, parent, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(160, y), new Vector2(-190, 28), new Vector2(0, 1));
            MakeImage(bg, FieldBg);
            var f = bg.gameObject.AddComponent<InputField>();
            var t = Text("Text", bg, "", 13, TextAnchor.MiddleLeft);
            Stretch(t.rectTransform, new Vector2(-12, -4));
            f.textComponent = t;
            return f;
        }

        /// <summary>与 Checkbox 同款，但可指定左侧 x，用于复用设置页右侧空白区。</summary>
        Toggle CheckboxAt(Transform parent, string label, bool value, float x, float y, float labelWidth, Action<bool> onChange)
        {
            var box = Rect("CbV_" + label, parent, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(x, y), new Vector2(22, 22), new Vector2(0.5f, 0.5f));
            var img = MakeImage(box, value ? BtnActive : FieldBg);
            var toggle = box.gameObject.AddComponent<Toggle>();
            var check = Text("Check", box, value ? "✓" : "", 14, TextAnchor.MiddleCenter);
            Stretch(check.rectTransform);
            toggle.graphic = check;
            toggle.isOn = value;
            toggle.onValueChanged.AddListener(v =>
            {
                check.text = v ? "✓" : "";
                img.color = v ? BtnActive : FieldBg;
                onChange(v);
            });
            var lab = Text("Lab", parent, label, 13, TextAnchor.MiddleLeft);
            SetRect(lab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(x + 24, y), new Vector2(labelWidth, 26), new Vector2(0, 0.5f));
            lab.color = TextMain;
            return toggle;
        }

        /// <summary>标题栏拖动把手：把面板挪到不挡角色的位置，位置持久化。</summary>
        class CardDragger : MonoBehaviour, IBeginDragHandler, IDragHandler
        {
            public RectTransform target;
            private Vector2 grabOffset;

            public void OnBeginDrag(PointerEventData e)
            {
                var c = target.GetComponentInParent<Canvas>();
                var cam = (c != null && c.renderMode != RenderMode.ScreenSpaceOverlay) ? c.worldCamera : null;
                if (RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        target.parent as RectTransform, e.position, cam, out Vector2 local))
                    grabOffset = target.anchoredPosition - local;
                else
                    grabOffset = Vector2.zero;
            }

            public void OnDrag(PointerEventData e)
            {
                var c = target.GetComponentInParent<Canvas>();
                var cam = (c != null && c.renderMode != RenderMode.ScreenSpaceOverlay) ? c.worldCamera : null;
                if (RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        target.parent as RectTransform, e.position, cam, out Vector2 local))
                {
                    target.anchoredPosition = local + grabOffset;
                    PlayerPrefs.SetFloat("companion.cardX", target.anchoredPosition.x);
                    PlayerPrefs.SetFloat("companion.cardY", target.anchoredPosition.y);
                    PlayerPrefs.Save();
                }
            }
        }

        Toggle Checkbox(Transform parent, string label, bool value, float y, Action<bool> onChange)
        {
            var box = Rect("Cb_" + label, parent, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(28, y), new Vector2(22, 22), new Vector2(0.5f, 0.5f));
            var img = MakeImage(box, value ? BtnActive : FieldBg);
            var toggle = box.gameObject.AddComponent<Toggle>();
            var check = Text("Check", box, value ? "✓" : "", 14, TextAnchor.MiddleCenter);
            Stretch(check.rectTransform);
            toggle.graphic = check;
            toggle.isOn = value;
            toggle.onValueChanged.AddListener(v =>
            {
                check.text = v ? "✓" : "";
                img.color = v ? BtnActive : FieldBg;
                onChange(v);
            });
            var lab = Text("Lab", parent, label, 13, TextAnchor.MiddleLeft);
            SetRect(lab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(52, y), new Vector2(260, 26), new Vector2(0, 0.5f));
            lab.color = TextMain;
            return toggle;
        }
    }
}
