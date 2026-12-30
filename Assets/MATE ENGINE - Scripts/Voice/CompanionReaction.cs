using System.Collections;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// App 分类结果的桌宠反馈：表情 + 轻量表情动画。
    /// 只驱动已有 UniversalBlendshapes（VRM 标准表情），不碰角色骨骼/IK/移动，
    /// 因此不会影响桌宠原有行为。找不到角色表情组件时静默跳过。
    /// 语音由 IVoiceSink 预留口负责，本脚本不播放声音。
    /// </summary>
    public class CompanionReaction : MonoBehaviour
    {
        public static CompanionReaction Instance { get; private set; }

        [Header("表情保持时间（秒）")]
        public float holdSeconds = 1.5f;
        [Header("是否播放表情动画")]
        public bool animate = true;

        private UniversalBlendshapes blendshapes;
        private Coroutine routine;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void AutoAttach()
        {
            if (Instance != null) return;
            var existing = FindObjectOfType<CompanionReaction>(true);
            if (existing != null) { Instance = existing; return; }
            var go = new GameObject("CompanionReaction");
            go.AddComponent<CompanionReaction>();
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        /// <summary>根据分类播放一次表情反应。未知分类不驱动表情，避免误导。</summary>
        public void React(string category)
        {
            if (routine != null) { StopCoroutine(routine); routine = null; }
            routine = StartCoroutine(Play(category ?? "unknown"));
        }

        /// <summary>
        /// 按表情名直接驱动（Joy / Angry / Sorrow / Fun），供部位语音按配置选表情。
        /// 名字不认识时静默跳过，不猜。
        /// </summary>
        public void ReactExpression(string expression)
        {
            if (string.IsNullOrEmpty(expression)) return;
            EnsureBlendshapes();
            if (blendshapes == null) return;
            if (routine != null) { StopCoroutine(routine); routine = null; }
            routine = StartCoroutine(PlayExpression(expression));
        }

        IEnumerator PlayExpression(string expression)
        {
            Clear();
            SetExpression(expression, 0.9f);
            yield return new WaitForSeconds(Mathf.Max(0.2f, holdSeconds));
            Clear();
            routine = null;
        }

        IEnumerator Play(string category)
        {
            EnsureBlendshapes();
            if (blendshapes == null) yield break;

            Clear();
            string expr = ExpressionFor(category);
            if (string.IsNullOrEmpty(expr)) { routine = null; yield break; }

            SetExpression(expr, 0.9f);

            if (animate)
            {
                // 轻量"抬头看一眼 + 点头"表情动画，不做骨骼 Transform 位移。
                blendshapes.LookUp = 0.4f;
                yield return new WaitForSeconds(0.22f);
                blendshapes.LookUp = 0f;
                blendshapes.LookDown = 0.3f;
                yield return new WaitForSeconds(0.22f);
                blendshapes.LookDown = 0f;
            }

            yield return new WaitForSeconds(Mathf.Max(0.2f, holdSeconds));
            Clear();
            routine = null;
        }

        void EnsureBlendshapes()
        {
            var driver = MateEngine.Motion.AppMotionDirector.Instance;
            if (driver && driver.Target)
            {
                var face = driver.Target.GetComponentInChildren<UniversalBlendshapes>();
                if (face && face != blendshapes) { Clear(); blendshapes = face; }
            }
            if (blendshapes != null && blendshapes.isActiveAndEnabled) return;
            blendshapes = FindFirstObjectByType<UniversalBlendshapes>();
            if (blendshapes == null)
                Debug.LogWarning("[CompanionReaction] 角色上没有 UniversalBlendshapes，表情反馈跳过");
        }

        static string ExpressionFor(string category)
        {
            switch ((category ?? "").ToLowerInvariant())
            {
                case "game": return "Fun";
                case "devtool": return "Fun";
                case "browser": return "Fun";
                case "chat": return "Joy";
                case "media": return "Joy";
                case "office": return "Joy";
                default: return "";   // other / unknown 不驱动表情
            }
        }

        void SetExpression(string expr, float v)
        {
            if (blendshapes == null) return;
            switch (expr)
            {
                case "Joy": blendshapes.Joy = v; break;
                case "Angry": blendshapes.Angry = v; break;
                case "Sorrow": blendshapes.Sorrow = v; break;
                case "Fun": blendshapes.Fun = v; break;
            }
        }

        void Clear()
        {
            if (blendshapes == null) return;
            blendshapes.Joy = 0f;
            blendshapes.Angry = 0f;
            blendshapes.Sorrow = 0f;
            blendshapes.Fun = 0f;
            blendshapes.LookUp = 0f;
            blendshapes.LookDown = 0f;
        }

        void OnDestroy()
        {
            if (Instance == this)
            {
                if (routine != null) { StopCoroutine(routine); routine = null; }
                Clear();
                Instance = null;
            }
        }
    }
}
