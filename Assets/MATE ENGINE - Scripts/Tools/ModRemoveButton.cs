using UnityEngine;
using UnityEngine.UI;
using System.IO;
using System.Collections;
using System.Linq;

public class ModRemoveButton : MonoBehaviour
{
    public Button button;
    public string filePath;
    public ulong workshopId;

    void Awake()
    {
        if (button == null) button = GetComponent<Button>();
        if (button != null) button.onClick.AddListener(OnClick);
    }

    void OnClick()
    {
        ulong id = workshopId;
        if (id == 0UL) id = ResolveWorkshopIdForPath(filePath);
        if (id != 0UL)
        {
            var h = SteamWorkshopHandler.Instance;
            if (h != null) h.UnsubscribeAndDelete(id);
        }

        if (!string.IsNullOrEmpty(filePath))
        {
            try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
        }

        var modHandler = FindFirstObjectByType<MEModHandler>();
        if (modHandler != null) modHandler.SendMessage("LoadAllModsInFolder", SendMessageOptions.DontRequireReceiver);
        var dance = FindFirstObjectByType<CustomDancePlayer.AvatarDanceHandler>();
        if (dance != null) dance.RescanMods();
    }

    ulong ResolveWorkshopIdForPath(string localPath)
    {
        // 创意工坊已移除：本地 Mod 不再有远端条目 ID
        return 0UL;
    }
}
