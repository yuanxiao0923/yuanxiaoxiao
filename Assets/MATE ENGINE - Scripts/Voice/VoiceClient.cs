using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

namespace MateEngine.Voice
{
    /// <summary>
    /// 与本地 Python 语音服务通信的薄封装。
    /// 默认地址 http://127.0.0.1:8765，可在 Inspector 改。
    /// </summary>
    public class VoiceClient : MonoBehaviour
    {
        public static VoiceClient Instance { get; private set; }

        [Header("服务地址")]
        public string baseUrl = "http://127.0.0.1:8765";
        [Header("可选鉴权")]
        public string apiKey = "";

        public bool Verbose = false;

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
        }

        string Url(string path) => baseUrl.TrimEnd('/') + path;

        /// <summary>检查服务是否在线。</summary>
        public IEnumerator Health(Action<bool, string> callback)
        {
            // Use the same direct loopback connection as speech synthesis.
            if (Uri.TryCreate(Url("/health"), UriKind.Absolute, out var endpoint) &&
                endpoint.Scheme == "http" && endpoint.Host == "127.0.0.1")
            {
                string key = apiKey;
                var task = System.Threading.Tasks.Task.Run(() =>
                {
                    var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(endpoint);
                    request.Proxy = null;
                    request.AllowAutoRedirect = false;
                    request.Timeout = request.ReadWriteTimeout = 5000;
                    if (!string.IsNullOrEmpty(key)) request.Headers["X-API-Key"] = key;
                    using (var response = (System.Net.HttpWebResponse)request.GetResponse())
                    using (var reader = new System.IO.StreamReader(response.GetResponseStream()))
                    {
                        if (response.StatusCode != System.Net.HttpStatusCode.OK)
                            throw new InvalidOperationException(response.StatusCode.ToString());
                        return reader.ReadToEnd();
                    }
                });
                while (!task.IsCompleted) yield return null;
                if (task.IsFaulted) callback?.Invoke(false, task.Exception.GetBaseException().Message);
                else callback?.Invoke(true, task.Result);
                yield break;
            }
            using (var req = UnityWebRequest.Get(Url("/health")))
            {
                ApplyAuth(req);
                req.timeout = 5;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    callback?.Invoke(false, req.error);
                    yield break;
                }
                callback?.Invoke(true, req.downloadHandler.text);
            }
        }

        /// <summary>语音转文字。audioWav 为 16bit PCM WAV 字节流。</summary>
        public IEnumerator STT(byte[] audioWav, Action<string> callback)
        {
            var form = new WWWForm();
            form.AddBinaryData("file", audioWav, "voice.wav", "audio/wav");
            using (var req = UnityWebRequest.Post(Url("/stt"), form))
            {
                ApplyAuth(req);
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    LogErr("STT", req.error);
                    callback?.Invoke(null);
                    yield break;
                }
                string json = req.downloadHandler.text;
                string text = ReadJsonString(json, "text");
                callback?.Invoke(text);
            }
        }

        /// <summary>文字转语音，返回 WAV 字节流。</summary>
        public IEnumerator TTS(string text, string speaker, Action<byte[]> callback)
        {
            var form = new WWWForm();
            form.AddField("text", text);
            if (!string.IsNullOrEmpty(speaker)) form.AddField("speaker", speaker);
            if (Uri.TryCreate(Url("/tts"), UriKind.Absolute, out var endpoint) &&
                endpoint.Scheme == "http" && endpoint.Host == "127.0.0.1")
            {
                var payload = form.data;
                string mime = form.headers["Content-Type"];
                string key = apiKey;
                var task = System.Threading.Tasks.Task.Run(() =>
                {
                    var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(endpoint);
                    request.Proxy = null;
                    request.AllowAutoRedirect = false;
                    request.Timeout = request.ReadWriteTimeout = 60000;
                    request.Method = "POST";
                    request.ContentType = mime;
                    request.ContentLength = payload.Length;
                    if (!string.IsNullOrEmpty(key)) request.Headers["X-API-Key"] = key;
                    try
                    {
                        using (var output = request.GetRequestStream()) output.Write(payload, 0, payload.Length);
                        using (var response = (System.Net.HttpWebResponse)request.GetResponse())
                        using (var input = response.GetResponseStream())
                        using (var buffer = new System.IO.MemoryStream())
                        {
                            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                                throw new InvalidOperationException(response.StatusCode.ToString());
                            input.CopyTo(buffer);
                            return buffer.ToArray();
                        }
                    }
                    catch (System.Net.WebException e) { e.Response?.Close(); throw; }
                });
                while (!task.IsCompleted) yield return null;
                if (task.IsFaulted)
                {
                    LogErr("TTS", task.Exception.GetBaseException().Message);
                    callback?.Invoke(null);
                    yield break;
                }
                if (Verbose) Debug.Log("[VoiceClient:TTS] Received " + task.Result.Length + " bytes");
                callback?.Invoke(task.Result);
                yield break;
            }
            using (var req = UnityWebRequest.Post(Url("/tts"), form))
            {
                ApplyAuth(req);
                req.timeout = 60;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    LogErr("TTS", req.error + " | " + req.downloadHandler.text);
                    callback?.Invoke(null);
                    yield break;
                }
                callback?.Invoke(req.downloadHandler.data);
            }
        }

        /// <summary>唤醒词检测，返回 (是否唤醒, 命中词, 识别文本)。</summary>
        public IEnumerator Wake(byte[] audioWav, Action<bool, string, string> callback)
        {
            var form = new WWWForm();
            form.AddBinaryData("file", audioWav, "wake.wav", "audio/wav");
            using (var req = UnityWebRequest.Post(Url("/wake"), form))
            {
                ApplyAuth(req);
                req.timeout = 30;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    LogErr("WAKE", req.error);
                    callback?.Invoke(false, null, null);
                    yield break;
                }
                string json = req.downloadHandler.text;
                bool hit = ReadJsonBool(json, "wake");
                callback?.Invoke(hit, ReadJsonString(json, "word"), ReadJsonString(json, "text"));
            }
        }

        void ApplyAuth(UnityWebRequest req)
        {
            if (!string.IsNullOrEmpty(apiKey)) req.SetRequestHeader("X-API-Key", apiKey);
        }

        void LogErr(string tag, string msg)
        {
            if (Verbose) Debug.LogError($"[VoiceClient:{tag}] {msg}");
        }

        // 轻量 JSON 解析，避免依赖 JsonUtility 的字段包装问题
        static string ReadJsonString(string json, string key)
        {
            string pat = "\"" + key + "\":";
            int i = json.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return null;
            i += pat.Length;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '"') return null;
            i++;
            int start = i;
            while (i < json.Length && json[i] != '"')
            {
                if (json[i] == '\\') i++;
                i++;
            }
            return json.Substring(start, i - start);
        }

        static bool ReadJsonBool(string json, string key)
        {
            string pat = "\"" + key + "\":";
            int i = json.IndexOf(pat, StringComparison.Ordinal);
            if (i < 0) return false;
            i += pat.Length;
            string rest = json.Substring(i).TrimStart();
            return rest.StartsWith("true", StringComparison.Ordinal);
        }
    }
}
