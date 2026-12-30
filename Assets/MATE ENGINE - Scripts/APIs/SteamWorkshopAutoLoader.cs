using UnityEngine;

/// <summary>
/// 兼容占位：本工程已移除 Steam 创意工坊自动加载。
/// 保留类名、.meta GUID 与 public 成员，避免场景 Missing Script 和跨脚本调用失效。
/// 本地角色库 / 本地 Mod 扫描由各自模块独立完成，不依赖此组件。
/// </summary>
public class SteamWorkshopAutoLoader : MonoBehaviour
{
    public bool hadChangesLastRun { get; private set; }

    public void RefreshWorkshopAvatars() { }

    public void RefreshWorkshopItems() { }
}
