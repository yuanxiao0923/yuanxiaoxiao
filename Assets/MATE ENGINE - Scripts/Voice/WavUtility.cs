using System;
using System.IO;
using UnityEngine;

namespace MateEngine.Voice
{
    /// <summary>把服务端返回的 WAV 字节流转成 Unity AudioClip。</summary>
    public static class WavUtility
    {
        public static AudioClip ToAudioClip(byte[] wavBytes, string name = "wav")
        {
            if (wavBytes == null || wavBytes.Length < 44) return null;

            using (var ms = new MemoryStream(wavBytes))
            using (var br = new BinaryReader(ms))
            {
                string riff = new string(br.ReadChars(4));
                if (riff != "RIFF") return null;
                br.ReadInt32();                       // chunk size
                string wave = new string(br.ReadChars(4));
                if (wave != "WAVE") return null;

                int channels = 1, sampleRate = 44100, bits = 16;
                bool foundFmt = false;

                while (ms.Position < ms.Length)
                {
                    string id = new string(br.ReadChars(4));
                    int size = br.ReadInt32();
                    long next = ms.Position + size;

                    if (id == "fmt ")
                    {
                        br.ReadInt16();               // audio format
                        channels = br.ReadInt16();
                        sampleRate = br.ReadInt32();
                        br.ReadInt32();               // byte rate
                        br.ReadInt16();               // block align
                        bits = br.ReadInt16();
                        foundFmt = true;
                    }
                    else if (id == "data")
                    {
                        if (!foundFmt) return null;
                        byte[] data = br.ReadBytes(size);
                        float[] samples;
                        if (bits == 16) samples = Pcm16ToFloat(data);
                        else if (bits == 32) samples = Pcm32ToFloat(data);
                        else return null;

                        AudioClip clip = AudioClip.Create(name, samples.Length / channels, channels, sampleRate, false);
                        clip.SetData(samples, 0);
                        return clip;
                    }
                    ms.Position = next;
                }
            }
            return null;
        }

        private static float[] Pcm16ToFloat(byte[] data)
        {
            int count = data.Length / 2;
            float[] outArr = new float[count];
            for (int i = 0; i < count; i++)
            {
                short v = BitConverter.ToInt16(data, i * 2);
                outArr[i] = v < 0 ? v / 32768f : v / 32767f;
            }
            return outArr;
        }

        private static float[] Pcm32ToFloat(byte[] data)
        {
            int count = data.Length / 4;
            float[] outArr = new float[count];
            for (int i = 0; i < count; i++)
            {
                int v = BitConverter.ToInt32(data, i * 4);
                outArr[i] = v < 0 ? v / 2147483648f : v / 2147483647f;
            }
            return outArr;
        }
    }
}
