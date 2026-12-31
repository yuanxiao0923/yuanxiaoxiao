using System;
using System.Collections;
using MateEngine.Voice;
using UniVRM10;
using UnityEngine;

namespace MateEngine.Companion
{
    /// <summary>
    /// 陪伴面板的语音输出实现：自包含，运行时自动创建，无需在场景/prefab 里挂载。
    /// 只访问本机 8765 网关（由 voice_gateway.py 转发到 GPT-SoVITS 9880）。
    /// 不直连任何外部 API，不采集任何音频（STT/唤醒词未实现）。
    /// </summary>
    public sealed class CompanionVoiceSink : MonoBehaviour, IVoiceSink, ICategoryVoiceSink
    {
        public static CompanionVoiceSink Instance { get; private set; }

        [Header("语音网关")]
        public string gatewayUrl = "http://127.0.0.1:8765";

        [Header("口型")]
        public bool driveLipSync = true;
        [Range(0f, 1f)] public float mouthOpenScale = 1f;

        public string VoiceSlot { get; set; } = "";

        /// <summary>当前是否正在出声。待机语音/部位语音用它避免叠音与自激。</summary>
        public bool IsSpeaking => _source != null && _source.isPlaying;
        public bool IsBusy => synthesizing || IsSpeaking;
        private bool synthesizing;
        private AudioClip ownedClip;

        #if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling=true)]
        static extern IntPtr OpenEventW(uint access, bool inherit, string name);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
        #endif
        public static bool VoiceTurnActive()
        {
            #if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            // Open only for this check. The server owns the lifetime, even if it exits.
            var h=OpenEventW(0x00100000,false,@"Local\MateEngine.Companion.VoiceTurn");
            if(h==IntPtr.Zero) return false;
            CloseHandle(h);
            return true;
            #else
            return false;
            #endif
        }

        private string _category = "";
        private VoiceClient _client;
        private AudioSource _source;
        private UniversalBlendshapes _blendshapes;
        private Coroutine _ttsRoutine;
        private Coroutine _playRoutine;
        private Coroutine _lipRoutine;
        private int _generation;

        /// <summary>懒创建单例；可重复调用，不会重复建对象。</summary>
        public static CompanionVoiceSink GetOrCreate(string url = null)
        {
            if (Instance != null)
            {
                if (!string.IsNullOrEmpty(url)) Instance.gatewayUrl = url;
                return Instance;
            }
            var existing = FindFirstObjectByType<CompanionVoiceSink>();
            if (existing != null) Instance = existing;
            else
            {
                var go = new GameObject("CompanionVoice_Auto");
                DontDestroyOnLoad(go);
                Instance = go.AddComponent<CompanionVoiceSink>();
            }
            if (!string.IsNullOrEmpty(url)) Instance.gatewayUrl = url;
            return Instance;
        }

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;

            _client = GetComponent<VoiceClient>();
            if (_client == null) _client = gameObject.AddComponent<VoiceClient>();
            _client.baseUrl = gatewayUrl;
            _client.apiKey = "";
            _client.Verbose = true;

            _source = GetComponent<AudioSource>();
            if (_source == null) _source = gameObject.AddComponent<AudioSource>();
            _source.playOnAwake = false;
        }

        /// <summary>App 类别只影响韵律，不是换音色。</summary>
        public void SetCategory(string category) { _category = category ?? ""; }

        public void Speak(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || _client == null || VoiceTurnActive()) return;
            Stop();
            int gen = ++_generation;
            string speaker = VoiceSlot;
            if (!string.IsNullOrEmpty(_category)) speaker += "|" + _category;
            synthesizing = true;
            _ttsRoutine = StartCoroutine(_client.TTS(text, speaker, wav =>
            {
                if (gen != _generation) return; // 已被更新的回复打断，丢弃旧结果
                synthesizing = false;
                if (VoiceTurnActive()) return;
                if (wav == null || wav.Length == 0)
                {
                    Debug.LogWarning("[CompanionVoice] TTS 无返回：请确认 run-voice.bat (8765) 与 run-tts.bat (9880) 已启动");
                    return;
                }
                _playRoutine = StartCoroutine(PlayWav(wav, text));
            }));
        }

        IEnumerator PlayWav(byte[] wav, string text)
        {
            AudioClip clip = WavUtility.ToAudioClip(wav, "companion_tts");
            if (clip == null) { Debug.LogWarning("[CompanionVoice] WAV 解析失败"); yield break; }
            ownedClip = clip;
            _source.clip = clip;
            _source.Play();
            CompanionBridge.Instance?.ShowCaption(text,clip.length);

            if (driveLipSync)
            {
                EnsureBlendshapes();
                if (_blendshapes != null)
                {
                    if (_lipRoutine != null) StopCoroutine(_lipRoutine);
                    _lipRoutine = StartCoroutine(LipSync(clip.length));
                }
            }

            yield return new WaitWhile(() => _source != null && _source.isPlaying);
            if (_lipRoutine != null) { StopCoroutine(_lipRoutine); _lipRoutine = null; }
            ResetMouth();
            _source.clip = null;
            ownedClip = null;
            Destroy(clip);
        }

        private void EnsureBlendshapes()
        {
            if (_blendshapes != null) return;
            var all = FindObjectsByType<UniversalBlendshapes>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all != null && all.Length > 0) _blendshapes = all[0];
        }

        private IEnumerator LipSync(float duration)
        {
            float t = 0f;
            while (t < duration)
            {
                t += Time.deltaTime;
                float envelope = Mathf.Sin(Mathf.PI * Mathf.Clamp01(t / duration));
                float open = UnityEngine.Random.Range(0.25f, 1f) * envelope * mouthOpenScale;
                if (_blendshapes != null)
                {
                    _blendshapes.A = open;
                    _blendshapes.I = open * 0.35f;
                    _blendshapes.U = open * 0.2f;
                }
                yield return new WaitForSeconds(0.06f);
            }
            ResetMouth();
        }

        private void ResetMouth()
        {
            if (_blendshapes == null) return;
            _blendshapes.A = 0f;
            _blendshapes.I = 0f;
            _blendshapes.U = 0f;
        }

        public void Stop()
        {
            synthesizing = false;
            _generation++; // 让所有在途 TTS 回调失效
            if (_ttsRoutine != null) { StopCoroutine(_ttsRoutine); _ttsRoutine = null; }
            if (_playRoutine != null) { StopCoroutine(_playRoutine); _playRoutine = null; }
            if (_lipRoutine != null) { StopCoroutine(_lipRoutine); _lipRoutine = null; }
            if (_source != null && _source.isPlaying) _source.Stop();
            if (ownedClip != null)
            {
                CompanionBridge.Instance?.FinishCaption();
                if (_source != null) _source.clip = null;
                Destroy(ownedClip);
                ownedClip = null;
            }
            ResetMouth();
        }

        /// <summary>设置页用来显示网关是否在线。</summary>
        public void ProbeHealth(Action<bool, string> callback)
        {
            if (_client == null) { callback?.Invoke(false, "not initialized"); return; }
            StartCoroutine(_client.Health(callback));
        }

        void OnDestroy() { Stop(); }
    }
}
