using System;
using System.Collections.Generic;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// 点击角色不同部位 → 说不同的话。
    ///
    /// 判定链：左键短按（非拖动）→ 未被面板遮挡 → 按 Humanoid 骨骼做部位命中
    ///        → 命中部位交给服务端 /api/touch/line 取该人设的台词 → IVoiceSink 朗读 + 表情。
    ///
    /// 部位与半径来自服务端 /api/voice/map（配置文件 CompanionServer/voice_interactions.json），
    /// 所以调半径、加部位、换台词都不用重新构建 Unity。
    /// 服务不可达时退化为"整体命中"（与旧版行为一致），仍能用本地兜底台词。
    /// </summary>
    public class CompanionTapVoice : MonoBehaviour
    {
        public static CompanionTapVoice Instance { get; private set; }

        /// <summary>是否正处于「长按拖拽」状态。单点是触摸反馈，长按才进入拖拽。</summary>
        public static bool IsLongPressing { get; private set; }

        [Header("点击判定")]
        [Tooltip("角色包围盒向外扩张的像素，宽松一点更容易点中")]
        public float paddingPixels = 26f;
        [Tooltip("短按的最长时长（秒）；超过则进入长按/拖拽，不再触发触摸语音")]
        public float maxPressSeconds = 0.45f;
        [Tooltip("按下到抬起的最大移动像素，超过视为拖动")]
        public float maxDragPixels = 14f;
        [Tooltip("两次点击语音的最小间隔（秒）。CPU TTS 合成约 2-3 秒，太短会叠音")]
        public float cooldownSeconds = 3.5f;
        [Tooltip("点击时是否同时播放表情")]
        public bool playExpression = true;

        [Header("配置刷新")]
        [Tooltip("多久重新拉一次部位配置（秒）。改 voice_interactions.json 后可即时生效")]
        public float mapRefreshSeconds = 300f;

        private readonly string[] fallback = { "嗯？在呢。", "怎么啦？", "别戳啦，我在这儿哦。" };
        private List<CompanionBridge.VoicePart> parts = new List<CompanionBridge.VoicePart>();
        private Animator avatarAnimator;
        private float lastTap = -999f;
        private float nextMapLoad;
        private float nextRootScan;
        private Vector2 downPos;
        private float downTime;
        private bool downOnAvatar;
        private bool mapRequested;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoAttach() => GetOrCreate();

        public static CompanionTapVoice GetOrCreate()
        {
            if (Instance != null) return Instance;
            var existing = FindFirstObjectByType<CompanionTapVoice>();
            if (existing != null) { Instance = existing; return existing; }
            var go = new GameObject("CompanionTapVoice_Auto");
            return go.AddComponent<CompanionTapVoice>();
        }

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            enabled = true;
        }

        private void OnEnable()
        {
            nextMapLoad = 0f; // 启用后立刻拉一次配置
        }

        private bool speakTouches;
        public void SetEnabled(bool on) { speakTouches = on; }

        /// <summary>兼容旧调用点：改用部位表后不再预拉台词列表。</summary>
        public void RefreshLines()
        {
            nextMapLoad = 0f;
        }

        private void Update()
        {
            if (!speakTouches && !MateEngine.Motion.CompanionPerformance.Active) { IsLongPressing = downOnAvatar = false; return; }
            if (Time.unscaledTime >= nextMapLoad) LoadMap();

            if (Input.GetMouseButtonDown(0))
            {
                downPos = Input.mousePosition;
                downTime = Time.unscaledTime;
                downOnAvatar = DetectPart(Input.mousePosition) != null;
                IsLongPressing = false;
            }
            else if (Input.GetMouseButton(0))
            {
                // 按住不放 → 超过阈值进入「拖拽状态」；此时不再触发触摸语音
                if (downOnAvatar && !IsLongPressing && Time.unscaledTime - downTime >= maxPressSeconds)
                {
                    IsLongPressing = true;
                    UnityEngine.Debug.Log("[CompanionTapVoice] 长按：进入拖拽状态");
                }
            }
            else if (Input.GetMouseButtonUp(0))
            {
                bool wasLongPress = IsLongPressing;
                IsLongPressing = false;
                if (!downOnAvatar) return;
                downOnAvatar = false;
                if (wasLongPress)
                {
                    UnityEngine.Debug.Log("[CompanionTapVoice] 拖拽结束");
                    return;
                }
                float held = Time.unscaledTime - downTime;
                float moved = Vector2.Distance(downPos, (Vector2)Input.mousePosition);
                if (held > maxPressSeconds || moved > maxDragPixels) return; // 算拖动，不触发触摸

                string part = DetectPart(Input.mousePosition) ?? "body";
                MateEngine.Motion.CompanionPerformance.Instance?.Tap(part);
                if (speakTouches && Time.unscaledTime-lastTap >= cooldownSeconds) Fire(part);
            }
        }

        private void OnDisable()
        {
            IsLongPressing = false;
            downOnAvatar = false;
        }

        private void LoadMap()
        {
            nextMapLoad = Time.unscaledTime + Mathf.Max(30f, mapRefreshSeconds);
            if (mapRequested) return;
            var bridge = CompanionBridge.Instance;
            if (bridge == null) { nextMapLoad = Time.unscaledTime+1f; return; }
            mapRequested = true;
            bridge.LoadVoiceMap(list =>
            {
                mapRequested = false;
                if (list == null || list.Count == 0)
                {
                    nextMapLoad = Time.unscaledTime+5f;
                    UnityEngine.Debug.LogWarning("[CompanionTapVoice] 部位配置为空，退化为整体命中");
                    return;
                }
                parts = list;
                UnityEngine.Debug.Log("[CompanionTapVoice] 部位配置已加载: " + parts.Count + " 个");
            });
        }

        private void Fire(string part)
        {
            var bridge = CompanionBridge.Instance;
            if (bridge == null) { SpeakLocal(null); return; }
            if (!bridge.CanReact) return;
            int turn = bridge.TurnVersion;
            lastTap = Time.unscaledTime;

            bridge.TouchLine(part, line =>
            {
                if (!speakTouches || !bridge || turn != bridge.TurnVersion || !bridge.CanReact) return;
                if (line == null) { SpeakLocal(part); return; }
                UnityEngine.Debug.Log("[CompanionTapVoice] " + line.partLabel + "(" + line.part + ") -> " + line.text);
                bridge.SpeakReaction(line.text, line.category);
                if (playExpression && CompanionReaction.Instance != null && !string.IsNullOrEmpty(line.expression))
                    CompanionReaction.Instance.ReactExpression(line.expression);
            });
        }

        /// <summary>服务不可达时的本地兜底：仍按部位换表情，台词用固定短句。</summary>
        private void SpeakLocal(string part)
        {
            string line = fallback[UnityEngine.Random.Range(0, fallback.Length)];
            UnityEngine.Debug.Log("[CompanionTapVoice] fallback(" + (part ?? "?") + ") -> " + line);
            var bridge = CompanionBridge.Instance;
            if (bridge != null) bridge.SpeakReaction(line, "tap");
            if (playExpression && CompanionReaction.Instance != null)
                CompanionReaction.Instance.React("chat");
        }

        /// <summary>鼠标点在这个部位上就返回部位 key，否则 null。命中规则见 voice_interactions.json。</summary>
        private string DetectPart(Vector2 mouse)
        {
            if (CompanionPanel.IsPointerOverCard(mouse)) return null;
            EnsureAvatar();
            var cam = Camera.main;
            if (cam == null || avatarAnimator == null) return null;

            if (!AvatarScreenBounds(cam, out Rect box)) return null;
            float pad = paddingPixels;
            if (mouse.x < box.xMin - pad || mouse.x > box.xMax + pad ||
                mouse.y < box.yMin - pad || mouse.y > box.yMax + pad) return null; // 根本没点在角色附近

            float avatarH = Mathf.Max(1f, box.height);
            string best = null;
            float bestScore = float.MaxValue;
            int bestPrio = -1;

            foreach (var part in parts)
            {
                if (part.bones == null || part.bones.Count == 0) continue; // body 等纯兜底部位不参与点命中
                float radiusPx = Mathf.Max(6f, part.radius * avatarH);
                foreach (var boneName in part.bones)
                {
                    if (!Enum.TryParse(boneName, out HumanBodyBones bone)) continue;
                    var t = avatarAnimator.GetBoneTransform(bone);
                    if (t == null) continue;
                    Vector3 sp = cam.WorldToScreenPoint(t.position);
                    if (sp.z <= 0f) continue;
                    float dist = Vector2.Distance(mouse, new Vector2(sp.x, sp.y));
                    if (dist > radiusPx) continue;
                    float score = dist / radiusPx;
                    if (score < bestScore - 0.001f ||
                        (Mathf.Abs(score - bestScore) <= 0.001f && part.priority > bestPrio))
                    {
                        bestScore = score;
                        best = part.key;
                        bestPrio = part.priority;
                    }
                }
            }

            // 落在角色范围内但没命中任何骨骼 → 交给 body 兜底部位
            return best ?? "body";
        }

        private void EnsureAvatar()
        {
            var driver = MateEngine.Motion.AppMotionDirector.Instance;
            if (driver && driver.Target && driver.Target.isActiveAndEnabled) { avatarAnimator = driver.Target; return; }
            if (avatarAnimator != null && avatarAnimator.isActiveAndEnabled && Time.unscaledTime < nextRootScan) return;
            nextRootScan = Time.unscaledTime + 3f;
            avatarAnimator = null;
            var all = FindObjectsByType<Animator>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            foreach (var a in all)
            {
                // Animator 上没挂 Avatar 时 GetBoneTransform 会抛 InvalidOperationException
                if (a == null || !a.isActiveAndEnabled || !a.isInitialized || a.avatar == null || !a.isHuman) continue;
                if (a.GetBoneTransform(HumanBodyBones.Hips) != null) { avatarAnimator = a; break; }
            }
        }

        /// <summary>把角色所有 Renderer 的世界包围盒投影成屏幕矩形，用于归一化半径与粗筛。</summary>
        private bool AvatarScreenBounds(Camera cam, out Rect rect)
        {
            rect = default;
            var root = avatarAnimator != null ? avatarAnimator.transform.root : null;
            if (root == null) return false;

            Bounds b;
            var smr = root.GetComponentsInChildren<SkinnedMeshRenderer>(false);
            if (smr != null && smr.Length > 0)
            {
                b = smr[0].bounds;
                for (int i = 1; i < smr.Length; i++) b.Encapsulate(smr[i].bounds);
            }
            else
            {
                var rs = root.GetComponentsInChildren<Renderer>(false);
                if (rs == null || rs.Length == 0) return false;
                b = rs[0].bounds;
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
            }

            Vector3 c = b.center, e = b.extents;
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
            int valid = 0;
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                    for (int sz = -1; sz <= 1; sz += 2)
                    {
                        Vector3 sp = cam.WorldToScreenPoint(c + new Vector3(e.x * sx, e.y * sy, e.z * sz));
                        if (sp.z <= 0f) continue;
                        minX = Mathf.Min(minX, sp.x); maxX = Mathf.Max(maxX, sp.x);
                        minY = Mathf.Min(minY, sp.y); maxY = Mathf.Max(maxY, sp.y);
                        valid++;
                    }
            if (valid == 0) return false;
            rect = Rect.MinMaxRect(minX, minY, maxX, maxY);
            return true;
        }
    }
}
