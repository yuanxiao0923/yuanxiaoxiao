using UnityEngine;

/// <summary>
/// 本工程已移除 Steam DRM 校验。
/// 保留静态 API 签名供既有脚本调用，所有校验恒为通过（独占配饰 / DLC 全部解锁）。
/// 保留文件名与 .meta GUID，避免场景引用失效；继承 MonoBehaviour 以便场景组件可正常实例化。
/// </summary>
public class SteamDRM : MonoBehaviour
{
    public static bool Initialized => true;
    public static bool IsEntitled => true;

    public static void Initialize(int appId, int ttlDays = 14) { }
    public static bool TryInitLive(int appId, int ttlDays = 14) => true;
    public static bool HasDLC(int dlcId) => true;
    public static void Invalidate() { }
}
