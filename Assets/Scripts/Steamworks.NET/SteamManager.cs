using UnityEngine;

/// <summary>
/// 兼容占位：本工程已移除 Steam 集成。
/// 保留类名与 .meta GUID，避免场景 / prefab 出现 Missing Script。
/// Initialized 恒为 false，所有依赖 Steam 初始化的分支会自动跳过。
/// </summary>
public class SteamManager : MonoBehaviour
{
    public static bool Initialized => false;
}
