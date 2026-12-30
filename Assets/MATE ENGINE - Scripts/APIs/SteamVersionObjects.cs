using UnityEngine;
using System.Collections.Generic;

/// <summary>
/// 本工程已移除 Steam 版本差异。
/// 保留全部序列化字段名（steamAppId / steamOnlyObjects / notSteamObjects 等），
/// 否则场景里已保存的 UI 引用会丢失。
/// 启动时统一隐藏「Steam 专属入口」与「锁定提示」两组 UI，界面不再出现无效按钮。
/// </summary>
public class SteamVersionObjects : MonoBehaviour
{
    public int steamAppId = 0;
    public int ttlDays = 14;
    public float retrySeconds = 5f;
    public float maxWaitSeconds = 180f;

    public List<GameObject> steamOnlyObjects = new List<GameObject>();
    public List<GameObject> notSteamObjects = new List<GameObject>();

    void Start()
    {
        for (int i = 0; i < steamOnlyObjects.Count; i++)
            if (steamOnlyObjects[i]) steamOnlyObjects[i].SetActive(false);

        for (int i = 0; i < notSteamObjects.Count; i++)
            if (notSteamObjects[i]) notSteamObjects[i].SetActive(false);
    }
}
