using System;
using System.Collections;
using System.IO;
using UnityEngine;

namespace MateEngine.Voice
{
    /// <summary>
    /// 麦克风录音 + WAV 编码。支持按键录音和唤醒词连续监听两种模式。
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public class MicRecorder : MonoBehaviour
    {
        [Header("录音设置")]
        public int sampleRate = 16000;
        public int maxSeconds = 10;
        public KeyCode pushToTalkKey = KeyCode.V;

        [Header("模式")]
        public bool wakeWordMode = false;
        [Range(0.05f, 0.5f)] public float wakeCheckInterval = 0.3f;

        [Header("回调目标")]
        public VoiceBridge bridge;

        private string device;
        private bool recording;
        private float recStart;
        private AudioClip clip;

        void Start()
        {
            if (Microphone.devices.Length == 0)
            {
                Debug.LogWarning("[MicRecorder] 未检测到麦克风设备");
                return;
            }
            device = Microphone.devices[0];
            if (wakeWordMode) StartCoroutine(WakeLoop());
        }

        void Update()
        {
            if (wakeWordMode) return;
            if (Input.GetKeyDown(pushToTalkKey)) StartRecording();
            if (Input.GetKeyUp(pushToTalkKey) && recording) StopRecordingAndTranscribe();
            if (recording && Time.time - recStart >= maxSeconds) StopRecordingAndTranscribe();
        }

        public void StartRecording()
        {
            if (recording || string.IsNullOrEmpty(device)) return;
            clip = Microphone.Start(device, false, maxSeconds, sampleRate);
            recStart = Time.time;
            recording = true;
            if (bridge != null) bridge.OnRecordingStarted();
        }

        public void StopRecordingAndTranscribe()
        {
            if (!recording) return;
            recording = false;
            int pos = Microphone.GetPosition(device);
            Microphone.End(device);
            if (pos <= 0 || clip == null) { clip = null; return; }

            float[] samples = new float[pos * clip.channels];
            clip.GetData(samples, 0);
            byte[] wav = EncodeWav(samples, sampleRate, clip.channels);
            clip = null;

            if (bridge != null) bridge.OnAudioCaptured(wav);
        }

        IEnumerator WakeLoop()
        {
            yield return new WaitForSeconds(0.5f);
            while (true)
            {
                // 短片段连续采样，检测唤醒词
                var tmp = Microphone.Start(device, false, 2, sampleRate);
                yield return new WaitForSeconds((float)wakeCheckInterval);
                int pos = Microphone.GetPosition(device);
                Microphone.End(device);

                if (pos > 0 && tmp != null)
                {
                    float[] samples = new float[pos * tmp.channels];
                    tmp.GetData(samples, 0);
                    byte[] wav = EncodeWav(samples, sampleRate, tmp.channels);
                    if (VoiceClient.Instance != null)
                    {
                        yield return VoiceClient.Instance.Wake(wav, (hit, word, text) =>
                        {
                            if (hit && bridge != null)
                            {
                                Debug.Log($"[MicRecorder] 唤醒: {word}");
                                bridge.OnWakeWordDetected(word);
                                StartRecording();
                            }
                        });
                    }
                }
                Destroy(tmp);
                yield return new WaitForSeconds(0.1f);
            }
        }

        /// <summary>float 采样转 16bit PCM WAV 字节流。</summary>
        public static byte[] EncodeWav(float[] samples, int rate, int channels)
        {
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                int dataLen = samples.Length * 2;
                bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataLen);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
                bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16);
                bw.Write((short)1);            // PCM
                bw.Write((short)channels);
                bw.Write(rate);
                bw.Write(rate * channels * 2); // byte rate
                bw.Write((short)(channels * 2));
                bw.Write((short)16);
                bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
                bw.Write(dataLen);
                foreach (float s in samples)
                {
                    float c = Mathf.Clamp(s, -1f, 1f);
                    bw.Write((short)(c < 0 ? c * 32768 : c * 32767));
                }
                bw.Flush();
                return ms.ToArray();
            }
        }
    }
}
