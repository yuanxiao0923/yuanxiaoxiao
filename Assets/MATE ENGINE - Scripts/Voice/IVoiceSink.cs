using System;

namespace MateEngine.Companion
{
    /// <summary>
    /// 语音输出边界。上层只依赖此接口，替换实现类即可切换 TTS 后端。
    /// </summary>
    public interface IVoiceSink
    {
        /// <summary>人设对应的音色槽位，例如 lazuli_v1。</summary>
        string VoiceSlot { get; set; }

        /// <summary>把角色回复交给语音层。空实现表示本次不播放。</summary>
        void Speak(string text);

        /// <summary>停止当前播放（用户打断/新一轮回复时调用）。</summary>
        void Stop();
    }

    /// <summary>
    /// 可选能力：语音实现若支持按 App 类别调整韵律，实现此接口。
    /// 不改变音色（只有一个微调模型），只影响语速/情绪强度。
    /// </summary>
    public interface ICategoryVoiceSink
    {
        void SetCategory(string category);
    }

    /// <summary>默认空实现：不播放任何声音，链路其余部分照常工作。</summary>
    public sealed class NullVoiceSink : IVoiceSink
    {
        public string VoiceSlot { get; set; } = "";
        public void Speak(string text) { }
        public void Stop() { }
    }
}
