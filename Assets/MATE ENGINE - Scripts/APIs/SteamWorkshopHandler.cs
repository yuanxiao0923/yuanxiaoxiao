using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 兼容占位：本工程已移除 Steam 创意工坊。
/// 保留类名、.meta GUID 与 public 方法签名，避免场景 Missing Script 和跨脚本调用失效。
/// 所有上传 / 订阅操作为空实现；本地 Mod 与角色库功能不受影响。
/// </summary>
public class SteamWorkshopHandler : MonoBehaviour
{
    public static SteamWorkshopHandler Instance { get; private set; }

    void Awake()
    {
        Instance = this;
    }

    public void UploadToWorkshop(AvatarLibraryMenu.AvatarEntry entry, Slider progressBar = null)
    {
        Debug.Log("[MateEngine] 创意工坊上传已停用（本构建不含 Steam 集成）");
    }

    public void BeginUploadMod(string filePath, Slider progressBar = null) { }

    public void UploadMod(string filePath, string displayName, string author, bool isNSFW,
        string thumbnailPath, ulong existingWorkshopId, Slider progressBar = null) { }

    public void UnsubscribeAndDelete(ulong fileId) { }
}
