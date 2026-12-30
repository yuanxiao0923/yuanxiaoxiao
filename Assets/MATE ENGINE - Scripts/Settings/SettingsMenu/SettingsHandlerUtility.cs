using UnityEngine;

public static class SettingsHandlerUtility
{
    public static void ReloadAllSettingsHandlers()
    {
        foreach (var handler in GameObject.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (handler == null || !handler.isActiveAndEnabled) continue;
            var type = handler.GetType();
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
            foreach (var name in new[] { "LoadSettings", "ApplySettings" })
            {
                var method = type.GetMethod(name, flags, null, System.Type.EmptyTypes, null);
                if (method != null && !method.ContainsGenericParameters)
                    method.Invoke(handler, null);
            }
        }
    }
}

