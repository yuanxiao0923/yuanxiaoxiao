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
    /// <summary>共享的对话与设置面板，使用独立 Canvas，支持从原生菜单切换。</summary>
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

        static readonly Color32 CardBg = new Color32(19, 24, 37, 255);
        static readonly Color32 InnerBg = new Color32(29, 36, 53, 255);
        static readonly Color32 FieldBg = new Color32(18, 24, 38, 255);
        static readonly Color32 BtnBlue = new Color32(49, 61, 86, 255);
        static readonly Color32 BtnActive = new Color32(59, 102, 157, 255);
        static readonly Color32 TabIdle = CardBg;
        static readonly Color32 TabActive = new Color32(38, 67, 78, 255);
        static readonly Color32 Accent = new Color32(130, 227, 204, 255);
        static readonly Color32 TextMain = new Color32(242, 246, 255, 255);
        static readonly Color32 TextSub = new Color32(177, 192, 215, 255);
        static readonly Vector2 TL = new Vector2(0,1);
        static readonly Vector2 Middle = new Vector2(.5f,.5f);
        Text heading;
        static readonly string[] titles = { "对话", "角色人设", "互动设置", "模型连接", "语音设置" };

        static readonly string[] QuickIds =
        {
            "deepseek", "dashscope", "ark", "moonshot",
            "zhipu", "minimax", "ollama"
        };
        static readonly string[] QuickNames =
        {
            "DeepSeek", "通义千问", "豆包", "Kimi",
            "智谱", "MiniMax", "本地模型"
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
        private Text voiceStatusText;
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
        string previousMicStatus;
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

            Transform parent;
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
            // 启动默认隐藏。
            cardGo.SetActive(false);
            RegisterNativeMenu();
            AddNativeEntryButton();
            TakeoverChatButton();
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

        void RegisterNativeMenu()
        {
            var ma = FindFirstObjectByType<MenuActions>();
            if (ma == null || cardGo == null) return;
            foreach (var e in ma.menuEntries)
                if (e.menu == cardGo) return;
            ma.menuEntries.Add(new MenuEntry { menu = cardGo, blockMovement = true });
        }

        GameObject nativeSettings;
        void AddNativeEntryButton()
        {
            var canvas=FindObjectsByType<Canvas>(FindObjectsInactive.Include,FindObjectsSortMode.None)
                .FirstOrDefault(c=>c.name=="SettingsMenuCanvas");
            if(!canvas)return;
            var outer=canvas.transform.Find("OuterMenu");
            if(!outer || outer.Find("CompanionEntry"))return;
            nativeSettings=canvas.gameObject;
            var header=outer.Find("HeaderToggles");
            var body=canvas.transform.Find("Main Menu/Viewport/Content");
            var menu=body?.Find("MenuPanel/Main Menu");
            var layout=body?.GetComponent<VerticalLayoutGroup>();
            void Style(Image target,Color color)
            {
                if(!target)return;
                target.material=null;
                target.sprite=roundSprite;
                target.type=Image.Type.Sliced;
                target.color=color;
            }
            Style(outer.GetComponent<Image>(),CardBg);
            outer.Find("Particles")?.gameObject.SetActive(false);
            header?.Find("Discord")?.gameObject.SetActive(false);
            header?.Find("BloomFX Toggle")?.gameObject.SetActive(false);
            foreach(string name in new[]{"Trail Toggle","Resize Window"})
            {
                var icon=header?.Find(name);
                if(icon)icon.localPosition-=new Vector3(60,0,0);
            }
            void Open(int index)
            {
                nativeSettings.SetActive(false);
                PlaceCard();
                cardGo.SetActive(true);
                SelectPage(index);
            }
            ActionButton(outer,"CompanionEntry","互动设置",250,32,114,52,()=>Open(2));
            ActionButton(outer,"VoiceEntry","语音设置",374,32,114,52,()=>Open(4));
            ActionButton(cardRoot,"Desktop","桌宠设置",14,520,144,44,()=>{
                cardGo.SetActive(false);
                nativeSettings.SetActive(true);
            });
            if(!menu || !layout)return;
            var bg=menu.Find("Category Background");
            var obsolete=new[]{menu.Find("= AI"),menu.Find("= DEBUG"),bg?.Find("Image (10)"),bg?.Find("Image (11)")};
            if(obsolete.Any(t=>!t))return;
            foreach(Transform tile in bg)
            {
                var img=tile.GetComponent<Image>();
                Style(img,InnerBg);
            }
            var info=header?.Find("Model Info");
            var oldTitle=menu.Find("TitleText");
            if(oldTitle)oldTitle.gameObject.SetActive(false);
            var title=Label(menu,"桌宠设置",0,0,300,52,28,TextMain);
            title.fontStyle=FontStyle.Bold;
            if(oldTitle){title.rectTransform.pivot=Middle;title.transform.localPosition=oldTitle.localPosition+new Vector3(-50,0,0);}
            ActionButton(outer,"PersonaEntry","人设",498,32,86,52,()=>Open(1));
            if(info)info.gameObject.SetActive(false);
            // Remove the obsolete AI and developer sections together with their backgrounds.
            foreach(var section in obsolete)
            {
                section.gameObject.SetActive(false);
                Destroy(section.gameObject);
            }
            layout.padding=new RectOffset(layout.padding.left,layout.padding.right,layout.padding.top,
                                          Mathf.Max(0,layout.padding.bottom-1044));
        }

        // ---------------- 原生入口接管 ----------------

        /// <summary>打开陪伴面板并切到对话页（供环形菜单 chat 按钮调用）。</summary>
        public void OpenChat()
        {
            if (cardGo == null) return;
            PlaceCard();
            cardGo.SetActive(true);
            SelectPage(0);
            if (bridge != null) bridge.LoadHistory(RebuildHistory);
        }

        /// <summary>打开陪伴面板并切到密钥页（供 HeaderToggles 星星按钮调用）。</summary>
        public void OpenKey()
        {
            if (cardGo == null) return;
            PlaceCard();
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

        void BuildCard(Transform parent)
        {
            cardGo = new GameObject("CompanionCard", typeof(RectTransform));
            cardGo.transform.SetParent(parent, false);
            cardRoot = cardGo.GetComponent<RectTransform>();
            cardRect = cardRoot;
            // 整体缩放而非改 sizeDelta：内部控件全是绝对坐标，缩尺寸会溢出
            float scale = Mathf.Clamp(PlayerPrefs.GetFloat(PrefCardScale, 0.92f), 0.55f, 1f);
            cardRoot.localScale = Vector3.one * scale;
            // 默认停靠右上，避开屏幕中央的角色；位置由拖动持久化
            float savedX = PlayerPrefs.GetFloat(PrefCardX, 0f);
            float savedY = PlayerPrefs.GetFloat(PrefCardY, 0f);
            SetRect(cardRoot, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                new Vector2(savedX, savedY), new Vector2(844, 584), new Vector2(0.5f, 0.5f));
            var bg = MakeImage(cardRoot, CardBg);
            bg.raycastTarget = true;

            PlaceCard();
            var mark = Tile(cardRoot,"Mark",22,22,40,40,Accent);
            Tile(mark,"Pad",10,18,20,14,CardBg);
            Tile(mark,"Left",6,12,7,9,CardBg);
            Tile(mark,"Middle",16,7,8,9,CardBg);
            Tile(mark,"Right",27,12,7,9,CardBg);
            Label(cardRoot,"元宵",73,20,80,42,24,TextMain).fontStyle=FontStyle.Bold;
            heading = Label(cardRoot,"",192,15,200,48,24,TextMain);
            heading.fontStyle=FontStyle.Bold;
            statusText = Label(cardRoot, "连接本地服务中…",396,15,368,48,14,TextSub,TextAnchor.MiddleRight);
            var handle = Tile(cardRoot,"Drag",0,0,778,76,Color.clear);
            handle.GetComponent<Image>().raycastTarget=true;
            handle.gameObject.AddComponent<CardDragger>().target=cardRoot;
            ActionButton(cardRoot,"Close","×",784,19,40,40,()=>cardGo.SetActive(false));
            Label(cardRoot,"陪伴",28,90,110,28,14,TextSub);
            Label(cardRoot,"偏好设置",28,252,110,28,14,TextSub);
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

            for (int i=0;i<titles.Length;i++)
            {
                int idx=i;
                var b=ActionButton(cardRoot,"Tab_"+i,titles[i],14,124+i*56+(i>=2?50:0),144,48,()=>SelectPage(idx));
                var label=b.GetComponentInChildren<Text>();
                label.fontSize=18;
                tabButtons.Add(b);
            }
        }

        void PlaceCard()
        {
            var host=cardRoot.parent as RectTransform;
            if(!host || host.rect.width<1 || host.rect.height<1) return;
            float requested=Mathf.Clamp(PlayerPrefs.GetFloat(PrefCardScale,.92f),.55f,1f);
            float scale=Mathf.Min(requested, (host.rect.width-12)/844f, (host.rect.height-12)/584f);
            cardRoot.localScale=Vector3.one*scale;
            cardRoot.anchoredPosition=Constrain(cardRoot,cardRoot.anchoredPosition);
        }

        static Vector2 Constrain(RectTransform target,Vector2 pos)
        {
            var parent=target.parent as RectTransform;
            var bounds=(parent.rect.size-target.rect.size*target.localScale.x)*.5f;
            return new Vector2(Mathf.Clamp(pos.x,-bounds.x,bounds.x),Mathf.Clamp(pos.y,-bounds.y,bounds.y));
        }

        GameObject Page(string name, Transform parent)
        {
            return Tile(parent,name,172,76,656,492,InnerBg).gameObject;
        }

        RectTransform Tile(Transform parent,string name,float x,float y,float w,float h,Color color)
        {
            var r=Rect(name,parent,TL,TL,new Vector2(x,-y),new Vector2(w,h),TL);
            MakeImage(r,color).raycastTarget=false;
            return r;
        }

        Text Label(Transform parent,string value,float x,float y,float w,float h,int size,Color color,
                   TextAnchor anchor=TextAnchor.MiddleLeft)
        {
            var t=Text("Label",parent,value,size,anchor);
            SetRect(t.rectTransform,TL,TL,new Vector2(x,-y),new Vector2(w,h),TL);
            t.color=color;
            t.verticalOverflow=VerticalWrapMode.Truncate;
            return t;
        }

        Button ActionButton(Transform parent,string name,string label,float x,float y,float w,float h,UnityAction click)
        {
            var b=MakeButton(name,parent,label,TL,TL,new Vector2(x+w/2,-y-h/2),new Vector2(w,h));
            if(click!=null)b.onClick.AddListener(click);
            return b;
        }

        void Switch(Transform page,string title,bool value,float x,float y,float width,Action<bool> changed)
        {
            var row=Tile(page,title,x,y,width,44,FieldBg);
            row.GetComponent<Image>().raycastTarget=true;
            Label(row,title,14,0,width-78,44,16,TextMain);
            var track=Tile(row,"Track",width-58,10,44,24,BtnBlue);
            var dot=Tile(track,"Thumb",3,3,18,18,TextMain);
            void Paint(bool on)
            {
                track.GetComponent<Image>().color=on?Accent:BtnBlue;
                dot.GetComponent<Image>().color=on?CardBg:TextMain;
                dot.anchoredPosition=new Vector2(on?23:3,-3);
            }
            Paint(value);
            var toggle=row.gameObject.AddComponent<Toggle>();
            toggle.targetGraphic=row.GetComponent<Image>();
            toggle.isOn=value;
            toggle.onValueChanged.AddListener(v=>{Paint(v);changed(v);});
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
            Label(page,"动作与反馈",22,10,240,38,18,Accent);
            appMotionStatusText=Label(page,"",264,10,240,38,14,TextSub,TextAnchor.MiddleRight);
            var preview=ActionButton(page,"PreviewMotion","预览动作",518,12,116,34,null);
            preview.onClick.AddListener(() =>
            {
                var p = MateEngine.Motion.CompanionPerformance.Instance;
                if (appMotionStatusText) appMotionStatusText.text = p ? p.Preview() : "请稍后再试";
            });
            Switch(page,"跟随应用切换动作",enableAppMotion,22,58,300,v =>
            {
                enableAppMotion = v;
                PlayerPrefs.SetInt("companion.motion.app", v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyAppMotion();
            });
            Switch(page,"点击互动动作",PlayerPrefs.GetInt("companion.motion.interactive",1)!=0,334,58,300,v =>
            {
                MateEngine.Motion.CompanionPerformance.Instance?.Toggle(v);
                if (appMotionStatusText) appMotionStatusText.text = v ? "互动已开启" : "互动已关闭";
            });
            Switch(page,"根据状态自动反应",enableStateSense,22,112,300,v =>
            {
                enableStateSense = v;
                PlayerPrefs.SetInt(PrefStateSense, v ? 1 : 0);
                PlayerPrefs.Save();
                if (CompanionStateDriver.Instance != null) CompanionStateDriver.Instance.SetEnabled(v);
            });
            Switch(page,"应用变化时显示表情和文字",ProcessListWatcher.Instance!=null && ProcessListWatcher.Instance.enableReaction,334,112,300,
                v=>ProcessListWatcher.Instance?.SetReactionEnabled(v));
            Label(page,"应用访问",22,168,160,38,18,Accent);
            authStatusText=Label(page,"",166,168,330,38,15,TextSub,TextAnchor.MiddleRight);
            authButton=ActionButton(page,"AuthButton","授权读取",518,170,116,34,OnAuthButton);
            Label(page,"仅用于识别进程名称，不读取窗口内容或键盘输入。",22,208,612,28,15,TextSub);
            RefreshAuthStatus();
            Switch(page,"监听指定应用",enableAppWatching,22,246,300,v =>
            {
                enableAppWatching = v;
                PlayerPrefs.SetInt(PrefAppWatch, v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyAppWatch();
            });
            Switch(page,"空闲时主动聊天",enableProactive,334,246,300,v =>
            {
                enableProactive = v;
                PlayerPrefs.SetInt(PrefProactive, v ? 1 : 0);
                PlayerPrefs.Save();
                bridge.enableProactive = v;
            });
            Label(page,"主动聊天规则",22,301,260,38,18,Accent);
            var rules=Tile(page,"Rules",0,344,656,132,InnerBg);
            string[] keys={"idle_minutes","cooldown_minutes","daily_max_proactive","quiet_hours","allowed_apps"};
            string[] captions={"空闲分钟","冷却分钟","每日上限","静默时段","应用名单"};
            int[] left={22,226,430,22,334};
            int[] top={0,0,0,54,54};
            for(int i=0;i<keys.Length;i++)
            {
                Label(rules,captions[i],left[i],top[i],82,40,15,TextSub);
                var field=SettingField(rules,"Field_"+keys[i],"",0);
                SetRect(field.GetComponent<RectTransform>(),TL,TL,new Vector2(left[i]+80,-top[i]),new Vector2(i<3?110:220,40),TL);
                if(i<3)field.contentType=InputField.ContentType.IntegerNumber;
                settingsFields[keys[i]]=field;
            }
            Label(page,"应用名用英文逗号分隔，留空使用默认名单",22,444,440,32,14,TextSub);
            var save=ActionButton(page,"SaveSettings","保存规则",502,442,132,38,null);
            save.onClick.AddListener(() =>
            {
                var vals = new Dictionary<string, string>();
                foreach (var kv in settingsFields) vals[kv.Key] = kv.Value.text;
                bridge.SaveSettings(vals, ok =>
                {
                    if(ok) ApplyAppWatch();
                    statusText.text=ok?"规则已保存":"保存失败，请检查输入";
                });
            });
        }

        /// <summary>语音控制页：唤醒词 / 位置 / 应用登记。麦克风必须由用户手动开启。</summary>
        void BuildVoicePage(Transform page)
        {
            var micPage=Tile(page,"Mic",0,64,656,424,InnerBg);
            var outputPage=Tile(page,"Playback",0,64,656,424,InnerBg);
            var listen=ActionButton(page,"MicTab","麦克风与唤醒",22,16,300,42,null);
            var playback=ActionButton(page,"PlaybackTab","朗读与待机",334,16,300,42,null);
            void ShowMic(bool show)
            {
                micPage.gameObject.SetActive(show);
                outputPage.gameObject.SetActive(!show);
                if(!show && enableVoice) CheckSpeech();
                listen.GetComponent<Image>().color=show?TabActive:FieldBg;
                playback.GetComponent<Image>().color=show?FieldBg:TabActive;
                listen.GetComponentInChildren<Text>().color=show?Accent:TextSub;
                playback.GetComponentInChildren<Text>().color=show?TextSub:Accent;
            }
            listen.onClick.AddListener(()=>ShowMic(true));
            playback.onClick.AddListener(()=>ShowMic(false));
            page=outputPage;
            Switch(page,"聊天与点击朗读",enableVoice,22,22,262,v =>
            {
                enableVoice = v;
                PlayerPrefs.SetInt(PrefVoice, v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyVoice();
            });
            voiceStatusText=Label(page,"",22,70,612,40,15,TextSub);
            var voiceTest=ActionButton(page,"VoiceTest","试听音色",502,22,132,44,null);
            voiceTest.onClick.AddListener(() =>
            {
                if (!enableVoice) { voiceStatusText.text = "请先开启聊天与点击朗读"; return; }
                var s = CompanionVoiceSink.Instance;
                if (s == null) { voiceStatusText.text = "语音未初始化"; return; }
                s.SetCategory(null);
                s.Speak("你好呀，语音已经接好啦。");
                voiceStatusText.text = "正在试听…";
            });

            Switch(page,"语音弹幕",bridge.CaptionsEnabled,296,22,194,bridge.SetCaptions);
            Label(page,"待机语音",22,130,340,40,18,Accent);
            Switch(page,"待机时说话",enableIdleVoice,22,184,300,v =>
            {
                enableIdleVoice = v;
                PlayerPrefs.SetInt("companion.idlevoice", v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyIdleVoice();
            });
            Switch(page,"按人设生成待机台词",enableIdleLlm,334,184,300,v =>
            {
                enableIdleLlm = v;
                PlayerPrefs.SetInt("companion.idlellm", v ? 1 : 0);
                PlayerPrefs.Save();
                ApplyIdleLlm();
            });
            Label(page,"间隔（秒）",22,244,100,40,16,TextSub);
            var intervalBg=Tile(page,"Field_IdleInterval",128,244,122,40,FieldBg);
            intervalBg.GetComponent<Image>().raycastTarget=true;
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

            idleVoiceStatusText=Label(page,"",264,244,364,40,15,TextSub);
            idleLlmStatusText=Label(page,"",334,290,300,40,15,TextSub);
            Label(page,"关闭弹幕只隐藏唤醒和说话时的文字，声音照常播放。",22,342,612,32,15,TextSub);
            Label(page,"开启朗读后，待机语音才会播放。间隔可设为 10 至 7200 秒。",22,374,612,32,15,TextSub);
            page=micPage;
            ShowMic(true);
            Switch(page,"麦克风语音控制",enableVoiceControl,22,20,285,v =>
            {
                enableVoiceControl = v;
                PlayerPrefs.SetInt("companion.voicecontrol", v ? 1 : 0);
                PlayerPrefs.Save();
                var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
                if (vc != null) vc.SetEnabled(v);
                if (voiceCtlStatusText != null)
                    voiceCtlStatusText.text = vc != null ? vc.Status : "组件未就绪";
            });
            voiceCtlStatusText=Label(page,"",320,18,314,48,15,TextSub,TextAnchor.MiddleRight);
            Label(page,"唤醒词",22,82,90,40,16,TextSub);
            wakeField=SettingField(page,"Field_Wake","",-82);
            SetRect(wakeField.GetComponent<RectTransform>(),TL,TL,new Vector2(112,-82),new Vector2(374,40),TL);
            Label(page,"先说上方的唤醒词，再说「打开赛尔号」或直接提问。",22,128,612,36,15,TextSub);
            appIndexText=Label(page,"正在读取应用列表…",22,224,612,42,15,TextSub);
            var refresh = MakeButton("VcAppRefresh", page, "刷新应用列表", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(534, -194), new Vector2(198, 42));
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
                new Vector2(121, -194), new Vector2(198, 42));
            micTest.onClick.AddListener(() =>
            {
                var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
                if (vc == null) { if (voiceCtlStatusText != null) voiceCtlStatusText.text = "组件未就绪"; return; }
                if(!enableVoiceControl){ voiceCtlStatusText.text="请先开启麦克风语音控制";return; }
                vc.TestMic();
                if (voiceCtlStatusText != null) voiceCtlStatusText.text = "测试中：说一句话…";
            });

            var micSwitch = MakeButton("VcMicSwitch", page, "切换麦克风", new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(328, -194), new Vector2(198, 42));
            micSwitch.onClick.AddListener(() =>
            {
                var vc = MateEngine.VoiceControl.CompanionVoiceControl.Instance;
                if (vc == null) return;
                vc.CycleDevice();
                if (voiceCtlStatusText != null)
                    voiceCtlStatusText.text = vc.ModeLabel + "（共 " + (vc.Devices.Length + 1) + " 个选项）";
            });

            var save = MakeButton("SaveVoice", page, "保存唤醒词", new Vector2(0.5f, 1), new Vector2(0.5f, 1),
                new Vector2(240, -102), new Vector2(132, 40));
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

            var recent=Tile(page,"Recent",22,272,612,132,FieldBg);
            voiceLastText=Label(recent,"",14,10,584,112,15,TextSub,TextAnchor.UpperLeft);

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
                : "识别：" + (string.IsNullOrEmpty(vc.LastTranscript) ? "—" : vc.LastTranscript)
                  + "\n回复：" + (string.IsNullOrEmpty(vc.LastReply) ? "—" : vc.LastReply);
            if(vc!=null && vc.Status!=previousMicStatus)
            {
                previousMicStatus=vc.Status;
                voiceCtlStatusText.text=vc.Status;
            }
            if (text == lastVoicePanelText) return;
            lastVoicePanelText = text;
            voiceLastText.text = text;

        }

        void BuildKeyPage(Transform page)
        {
            var hint = Text("Hint", page, "选择服务后填写密钥。密钥保存在本机，连接时会发送给所选服务。", 12, TextAnchor.MiddleLeft);
            SetRect(hint.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(0, -58), new Vector2(-44, 38), new Vector2(0.5f, 1));
            hint.color = TextSub;

            Label(page,"对话服务",22,16,612,38,18,Accent);
            Label(page,"API 密钥",22,222,612,36,18,Accent);
            for (int i = 0; i < QuickIds.Length; i++)
            {
                int row = i / 4, col = i % 4;
                var b = MakeButton("Provider_" + QuickIds[i], page, QuickNames[i],
                    new Vector2(0, 1), new Vector2(0, 1),
                    new Vector2(row==0?94+col*156:120+col*208,-126-row*54),new Vector2(row==0?140:192,40));
                string pid = QuickIds[i];
                b.onClick.AddListener(() => SelectProvider(pid));
                providerButtons.Add(b);
            }

            var keyBg = Rect("KeyBg", page, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(0, -264), new Vector2(-44, 46), new Vector2(0.5f, 1));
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
                new Vector2(222, -446), new Vector2(168, 44));
            saveTest.onClick.AddListener(SaveAndTest);

            keyStatus = Text("KeyStatus", page, "读取配置中…", 13, TextAnchor.UpperLeft);
            SetRect(keyStatus.rectTransform, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(22, -330), new Vector2(-44, 84), new Vector2(0, 1));
            keyStatus.color = TextSub;
        }

        // ---------------- 人设编辑页 ----------------

        void BuildPersonaPage(Transform page)
        {
            Label(page,"保存后用于后续对话。性格特征和行为约束每行填写一条。",22,6,612,38,15,TextSub);
            personaNameInput = PersonaField(page, "名称", -50, 36, false);
            personaSystemInput = PersonaField(page, "角色背景", -96, 72, true);
            personaStyleInput = PersonaField(page, "性格特征", -178, 72, true);
            personaToneInput = PersonaField(page, "回复语气", -260, 36, false);
            personaBoundsInput = PersonaField(page, "行为约束", -306, 72, true);

            personaEditStatus = Text("PersonaStatus", page, "读取人设中…", 12, TextAnchor.MiddleLeft);
            SetRect(personaEditStatus.rectTransform,TL,TL,new Vector2(22,-386),new Vector2(612,42),TL);
            personaEditStatus.verticalOverflow=VerticalWrapMode.Truncate;
            personaEditStatus.color = TextSub;

            var save = MakeButton("PersonaSave", page, "保存", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(250, 38), new Vector2(112, 36));
            save.onClick.AddListener(SavePersonaEdit);
            var cancel = MakeButton("PersonaCancel", page, "取消修改", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(126, 38), new Vector2(112, 36));
            cancel.onClick.AddListener(CancelPersonaEdit);
            var reset = MakeButton("PersonaReset", page, "恢复默认", new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                new Vector2(-250, 38), new Vector2(112, 36));
            reset.onClick.AddListener(ResetPersonaEdit);
        }

        /// <summary>带左侧标签的输入框，y 为相对顶部的负偏移，h 为高度。</summary>
        InputField PersonaField(Transform page, string label, float y, float h, bool multi)
        {
            var lab = Text("Lab_" + label, page, label, 13, TextAnchor.MiddleLeft);
            SetRect(lab.rectTransform, new Vector2(0, 1), new Vector2(0, 1),
                new Vector2(22, y), new Vector2(88, h), new Vector2(0, 1));
            lab.color = TextMain;

            var bg = Rect("Field_" + label, page, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(112, y), new Vector2(-134, h), new Vector2(0, 1));
            MakeImage(bg, FieldBg);
            var f = bg.gameObject.AddComponent<InputField>();
            if (multi) f.lineType = InputField.LineType.MultiLineNewline;
            var t = Text("Text", bg, "", 15, multi ? TextAnchor.UpperLeft : TextAnchor.MiddleLeft);
            Stretch(t.rectTransform, new Vector2(-20, -10));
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
            heading.text=titles[idx];
            for (int i = 0; i < pages.Length; i++)
                if (pages[i] != null) pages[i].SetActive(i == idx);
            for (int i = 0; i < tabButtons.Count; i++)
            {
                var img = tabButtons[i].GetComponent<Image>();
                if (img != null) img.color = i == idx ? TabActive : TabIdle;
                tabButtons[i].GetComponentInChildren<Text>().color=i==idx?Accent:TextSub;
            }
            // 切到人设页时刷新当前人设（每次进入都读，保证显示最新）
            if(idx==4 && enableVoice) CheckSpeech();
            if (idx == 1 && inited) LoadPersonaForEdit();
        }

        void SelectProvider(string pid)
        {
            if(selectedProvider!=pid) keyInput.text="";
            selectedProvider = pid;
            keyInput.interactable=pid!="mock" && pid!="ollama";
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
            bridge.SaveLlmConfig(pid, pid=="mock" || pid=="ollama" ? "" : keyInput.text, "", "", (ok, msg) =>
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
                foreach(var arrow in new[]{"PersonaPrev","PersonaNext"})
                    pages[0].transform.Find(arrow).gameObject.SetActive(ids.Count>1);
                personaLabel.rectTransform.anchoredPosition=new Vector2(ids.Count>1?170:96,-24);
                personaIndex = ids.IndexOf(bridge.personaId);
                if (ids.Count==0) { statusText.text="人设列表暂不可用，请打开人设页重试"; return; }
                if (personaLabel != null && personaIndex >= 0) personaLabel.text = bridge.DisplayName(ids[personaIndex]);
                statusText.text = "本地服务已连接";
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

        string[] defaultApps;
        void ApplyAppWatch()
        {
            if (AppStateWatcher.Instance != null)
            {
                AppStateWatcher.Instance.enabledWatching = enableAppWatching;
                var apps = settingsFields.ContainsKey("allowed_apps") ? settingsFields["allowed_apps"].text : "";
                var watcher=AppStateWatcher.Instance;
                if(defaultApps==null)defaultApps=watcher.watchedApps;
                var list=apps.Split(',').Select(a=>a.Trim()).Where(a=>a.Length>0).ToArray();
                watcher.watchedApps=list.Length>0?list:defaultApps;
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
            CheckSpeech();
        }

        void CheckSpeech()
        {
            var sink=CompanionVoiceSink.Instance;
            if(!sink)return;
            if (voiceStatusText != null) voiceStatusText.text = "正在检测语音服务…";
            sink.ProbeHealth((ok, body) =>
            {
                if (voiceStatusText == null || !enableVoice) return;
                Debug.Log("[SpeechCheck] online="+ok);
                voiceStatusText.text = ok
                    ? "语音在线，可朗读聊天和互动内容"
                    : "语音服务离线，请检查本地语音服务";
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
                    t.text = s == AppListAuthState.Authorized ? "撤销授权"
                           : s == AppListAuthState.Denied ? "重新授权"
                           : s == AppListAuthState.Unavailable ? "重试检测" : "授权读取";
            }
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
            img.sprite=roundSprite;
            img.type=Image.Type.Sliced;
            return img;
        }

        Text Text(string name, Transform parent, string content, int size, TextAnchor align)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            var t = go.GetComponent<Text>();
            t.font = font;
            t.fontSize = Mathf.Max(15,size);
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
            if(name=="SaveVoice" || name=="SaveSettings" || name=="PersonaSave" || name=="SaveAndTest" || name=="Send")
            {
                img.color=Accent;
                t.color=CardBg;
                t.fontStyle=FontStyle.Bold;
            }
            return b;
        }

        InputField SettingField(Transform parent, string name, string hint, float y)
        {
            var bg = Rect(name, parent, new Vector2(0, 1), new Vector2(1, 1),
                new Vector2(160, y), new Vector2(-190, 28), new Vector2(0, 1));
            MakeImage(bg, FieldBg);
            var f = bg.gameObject.AddComponent<InputField>();
            var t = Text("Text", bg, "", 13, TextAnchor.MiddleLeft);
            Stretch(t.rectTransform, new Vector2(-20, -10));
            f.textComponent = t;
            return f;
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
                    target.anchoredPosition = Constrain(target,local + grabOffset);
                    PlayerPrefs.SetFloat("companion.cardX", target.anchoredPosition.x);
                    PlayerPrefs.SetFloat("companion.cardY", target.anchoredPosition.y);
                    PlayerPrefs.Save();
                }
            }
        }

    }
}
