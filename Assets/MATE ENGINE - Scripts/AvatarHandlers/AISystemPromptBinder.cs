using UnityEngine;

// Keep the serialized type until older Unity scenes no longer reference it.
// Persona loading and editing are owned by CompanionPanel and CompanionServer.
public class AISystemPromptBinder : MonoBehaviour
{
    // Match the original serialized scene without reading or writing any persona.
    [HideInInspector] public UnityEngine.UI.InputField input;
    [HideInInspector] public LLMUnity.LLMCharacter target;
    [HideInInspector] public bool liveSave;
    void Awake() => Destroy(this);
}
