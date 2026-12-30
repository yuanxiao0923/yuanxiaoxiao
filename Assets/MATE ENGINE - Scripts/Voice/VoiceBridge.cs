using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UniVRM10;

namespace MateEngine.Voice
{
    /// <summary>
    /// 语音链路总控：录音回调 -> STT -> 注入聊天 -> TTS -> 口型播放。
    /// 挂到场景任意 GameObject，并把字段拖拽绑定好。
    /// </summary>
    public class VoiceBridge : MonoBehaviour
    {
        public static VoiceBridge Instance { get; private set; }

        [Header("依赖")]
        public VoiceClient client;
        public MicRecorder recorder;
        public LLMUnitySamples.ChatBot chatBot;

        [Header("TTS 设置")]
        public string speakerId = "";
        public bool autoSpeakChatReply = true;

        [Header("口型设置")]
        public bool driveLipSync = true;
        [Range(0f, 1f)] public float mouthOpenScale = 1f;

        private AudioSource ttsSource;
        private UniversalBlendshapes blendshapes;
        private Coroutine lipRoutine;
        private string lastBotReply;

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        void Start()
        {
            ttsSource = gameObject.AddComponent<AudioSource>();
            ttsSource.playOnAwake = false;
            if (recorder != null) recorder.bridge = this;
        }

        // ---- 来自 MicRecorder ----
        public void OnRecordingStarted()
        {
            StopSpeaking();
        }

        public void OnWakeWordDetected(string word)
        {
            Debug.Log($"[VoiceBridge] 唤醒词命中: {word}，开始录音");
        }

        public void OnAudioCaptured(byte[] wav)
        {
            if (client == null) { Debug.LogError("[VoiceBridge] VoiceClient 未绑定"); return; }
            StartCoroutine(client.STT(wav, text =>
            {
                if (string.IsNullOrEmpty(text))
                {
                    Debug.LogWarning("[VoiceBridge] STT 返回空文本");
                    return;
                }
                Debug.Log($"[VoiceBridge] 识别: {text}");
                SubmitToChat(text);
            }));
        }

        /// <summary>把识别出的文字注入 ChatBot 并提交。
        /// inputBubble 是 LLMUnity Samples 里的 InputBubble 类（非公开），
        /// 因此全部通过反射调用它的 SetText / onInputFieldSubmit。
        /// </summary>
        public void SubmitToChat(string text)
        {
            if (chatBot == null) { Debug.LogError("[VoiceBridge] ChatBot 未绑定"); return; }

            object inputBubble = GetPrivateField<object>(chatBot, "inputBubble");
            if (inputBubble != null)
            {
                var setText = inputBubble.GetType().GetMethod("SetText",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                setText?.Invoke(inputBubble, new object[] { text });
            }

            // 直接触发 ChatBot 的提交处理（私有方法 onInputFieldSubmit）
            var method = typeof(LLMUnitySamples.ChatBot).GetMethod(
                "onInputFieldSubmit",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic);
            if (method != null) method.Invoke(chatBot, new object[] { text });
            else Debug.LogError("[VoiceBridge] 找不到 ChatBot.onInputFieldSubmit，版本可能不匹配");
        }

        /// <summary>ChatBot 回复完成后调用：把回复文字送去 TTS 并播放。</summary>
        public void Speak(string replyText)
        {
            if (!autoSpeakChatReply || string.IsNullOrEmpty(replyText)) return;
            lastBotReply = replyText;
            StartCoroutine(client.TTS(replyText, speakerId, wav =>
            {
                if (wav == null || wav.Length == 0) return;
                StartCoroutine(PlayWav(wav));
            }));
        }

        private IEnumerator PlayWav(byte[] wav)
        {
            AudioClip clip = WavUtility.ToAudioClip(wav, "tts_reply");
            if (clip == null) yield break;
            ttsSource.clip = clip;
            ttsSource.Play();

            if (driveLipSync)
            {
                EnsureBlendshapes();
                if (blendshapes != null)
                {
                    if (lipRoutine != null) StopCoroutine(lipRoutine);
                    lipRoutine = StartCoroutine(LipSyncRoutine(clip.length));
                }
            }

            yield return new WaitWhile(() => ttsSource.isPlaying);
            if (driveLipSync && lipRoutine != null) { StopCoroutine(lipRoutine); lipRoutine = null; }
            if (blendshapes != null) ResetMouth();
            Destroy(clip);
        }

        private void EnsureBlendshapes()
        {
            if (blendshapes != null) return;
            // 从当前加载的角色上找 UniversalBlendshapes
            blendshapes = FindObjectOfType<UniversalBlendshapes>(true);
            if (blendshapes == null)
                Debug.LogWarning("[VoiceBridge] 角色上没有 UniversalBlendshapes，口型不可用");
        }

        private IEnumerator LipSyncRoutine(float duration)
        {
            float t = 0f;
            while (t < duration)
            {
                t += Time.deltaTime;
                // 用伪随机 + 包络模拟开合，后续可接真实音素分析
                float envelope = Mathf.Sin(Mathf.PI * Mathf.Clamp01(t / duration));
                float open = UnityEngine.Random.Range(0.25f, 1f) * envelope * mouthOpenScale;
                blendshapes.A = open;
                blendshapes.I = open * 0.35f;
                blendshapes.U = open * 0.2f;
                yield return new WaitForSeconds(0.06f);
            }
            ResetMouth();
        }

        private void ResetMouth()
        {
            if (blendshapes == null) return;
            blendshapes.A = 0f;
            blendshapes.I = 0f;
            blendshapes.U = 0f;
        }

        public void StopSpeaking()
        {
            if (ttsSource != null && ttsSource.isPlaying) ttsSource.Stop();
            if (lipRoutine != null) { StopCoroutine(lipRoutine); lipRoutine = null; }
            ResetMouth();
        }

        private static T GetPrivateField<T>(object target, string field) where T : class
        {
            var f = target.GetType().GetField(field,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public);
            return f != null ? f.GetValue(target) as T : null;
        }

        void OnDestroy() { StopSpeaking(); }
    }
}
