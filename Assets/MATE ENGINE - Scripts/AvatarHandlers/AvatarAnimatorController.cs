using UnityEngine;
using NAudio.CoreAudioApi;
using System.Collections.Generic;
using System.Diagnostics;
using System.Collections;

public class AvatarAnimatorController : MonoBehaviour
{
    [Header("State Values")]
    public Animator animator;
    public float SOUND_THRESHOLD = 0.02f;
    public List<string> allowedApps = new();
    public int totalIdleAnimations = 10;
    public float IDLE_SWITCH_TIME = 12f, IDLE_TRANSITION_TIME = 3f;
    public int DANCE_CLIP_COUNT = 5;

    [Header("Dancing")]
    public bool enableDancing = true;           
    public bool enableDanceSwitch = true;
    public float DANCE_SWITCH_TIME = 15f;
    public float DANCE_TRANSITION_TIME = 2f;       

    public bool BlockDraggingOverride = false;

    private static readonly int danceIndexParam = Animator.StringToHash("DanceIndex");
    private static readonly int isIdleParam = Animator.StringToHash("isIdle");
    private static readonly int isDraggingParam = Animator.StringToHash("isDragging");
    private static readonly int isDancingParam = Animator.StringToHash("isDancing");
    private static readonly int idleIndexParam = Animator.StringToHash("IdleIndex");

    private MMDevice defaultDevice;
    private MMDeviceEnumerator enumerator;
    private Coroutine soundCheckCoroutine, idleTransitionCoroutine, danceTransitionCoroutine;
    private float lastSoundCheckTime, idleTimer, danceTimer;
    private int idleState, danceState;
    private float dragLockTimer;
    private bool mouseHeld;
    private Vector2 pressPos;
    private float pressTime;
    private bool pressActive;
    private Vector2 lastWindowPos;
    private bool hasWindowPos;
    public bool isDragging, isDancing, isIdle;

    [Header("Character Mode")]
    public bool enableHusbandoMode = false;

    [Header("旧动作系统（由 AppMotionDirector 接管时关闭）")]
    [Tooltip("关闭后不再做 12 秒空闲轮播与「听到声音就跳舞」，改由 App 类型驱动动作")]
    public bool legacyMotionEnabled = true;

    [Header("触摸 / 拖拽分离")]
    [Tooltip("按住多久才算拖拽（秒）。短按只做触摸反馈，不播被拽起来的动画")]
    public float dragHoldSeconds = 0.45f;
    [Tooltip("鼠标移动超过多少像素才算拖拽")]
    public float dragMovePixels = 6f;
    [Tooltip("窗口位移超过多少像素算真实拖拽（窗口跟手时鼠标坐标不变，只能看窗口）")]
    public float windowMoveThreshold = 3f;
    private static readonly int isMaleParam = Animator.StringToHash("isMale");
    private static readonly int isFemaleParam = Animator.StringToHash("isFemale");


    void OnEnable()
    {
        animator ??= GetComponent<Animator>();
        Application.runInBackground = true;
        enumerator = new MMDeviceEnumerator();
        defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        animator.SetFloat(isFemaleParam, enableHusbandoMode ? 0f : 1f);
        animator.SetFloat(isMaleParam, enableHusbandoMode ? 1f : 0f);

        soundCheckCoroutine = StartCoroutine(CheckSoundContinuously());
    }

    void OnDisable() => CleanupAudioResources();
    void OnDestroy() => CleanupAudioResources();
    void OnApplicationQuit() => CleanupAudioResources();

    IEnumerator CheckSoundContinuously()
    {
        var wait = new WaitForSeconds(2f);
        while (true) { CheckForSound(); yield return wait; }
    }

    void CheckForSound()
    {
        if (!legacyMotionEnabled)
        {
            // 动作已改由 App 类型驱动：不再「听到声音就跳舞」
            if (isDancing) SetDancing(false);
            return;
        }
        if (MenuActions.IsMovementBlocked() || !enableDancing)
        {
            if (isDancing) SetDancing(false);
            return;
        }
        if (defaultDevice == null) return;
        if (!isDragging)
        {
            bool valid = IsValidAppPlaying();
            if (valid && !isDancing) StartDancing();
            else if (!valid && isDancing) SetDancing(false);
        }
    }

    void StartDancing()
    {
        isDancing = true;
        danceTimer = 0f;
        danceState = Random.Range(0, DANCE_CLIP_COUNT);
        animator.SetBool(isDancingParam, true);
        animator.SetFloat(danceIndexParam, danceState);
    }
    void SetDancing(bool value)
    {
        isDancing = value;
        animator.SetBool(isDancingParam, value);
        if (!value && danceTransitionCoroutine != null)
        {
            StopCoroutine(danceTransitionCoroutine);
            danceTransitionCoroutine = null;
        }
    }

    // 只取系统播放电平，不录制音频。
    public float PlaybackPeak()
    {
        try { return defaultDevice == null ? 0f : defaultDevice.AudioMeterInformation.MasterPeakValue; }
        catch (System.Exception) { return 0f; }
    }

    bool IsValidAppPlaying()
    {
        if (Time.time - lastSoundCheckTime < 2f) return isDancing;
        lastSoundCheckTime = Time.time;
        try
        {
            defaultDevice?.Dispose();
            defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = defaultDevice.AudioSessionManager.Sessions;
            for (int i = 0, count = sessions.Count; i < count; i++)
            {
                var s = sessions[i];
                if (s.AudioMeterInformation.MasterPeakValue > SOUND_THRESHOLD)
                {
                    int pid = (int)s.GetProcessID;
                    if (pid == 0) continue;
                    try
                    {
                        string pname = Process.GetProcessById(pid)?.ProcessName;
                        if (string.IsNullOrEmpty(pname)) continue;
                        for (int j = 0; j < allowedApps.Count; j++)
                            if (pname.StartsWith(allowedApps[j], System.StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch { continue; }
                }
            }
        }
        catch { defaultDevice?.Dispose(); defaultDevice = null; }
        return false;
    }

    void Update()
    {
        animator.SetFloat(isFemaleParam, enableHusbandoMode ? 0f : 1f);
        animator.SetFloat(isMaleParam, enableHusbandoMode ? 1f : 0f);

        if (BlockDraggingOverride || MenuActions.IsMovementBlocked() || TutorialMenu.IsActive)
        {
            if (isDragging) SetDragging(false);
            if (isDancing) SetDancing(false);
            return;
        }
        if (Input.GetMouseButtonDown(0))
        {
            // 只记录按下，不立刻切拖拽动画：短按是触摸反馈，按住/拖动才算拖拽
            pressPos = Input.mousePosition;
            pressTime = Time.unscaledTime;
            pressActive = true;
            mouseHeld = true;
        }
        if (pressActive && mouseHeld && !isDragging)
        {
            float moved = Vector2.Distance(pressPos, (Vector2)Input.mousePosition);
            bool windowMoved = WindowMovedWhileHeld();
            if (moved > dragMovePixels || windowMoved || Time.unscaledTime - pressTime >= dragHoldSeconds)
            {
                SetDragging(true);
                dragLockTimer = 0.30f;
                SetDancing(false);
            }
        }
        if (Input.GetMouseButtonUp(0))
        {
            mouseHeld = false;
            pressActive = false;
        }
        if (dragLockTimer > 0f)
        {
            dragLockTimer -= Time.deltaTime;
            animator.SetBool(isDraggingParam, true);
        }
        else if (!mouseHeld && isDragging) SetDragging(false);

        if (legacyMotionEnabled)
        {
            idleTimer += Time.deltaTime;
            if (idleTimer > IDLE_SWITCH_TIME)
            {
                idleTimer = 0f;
                int next = (idleState + 1) % totalIdleAnimations;
                if (next == 0) animator.SetFloat(idleIndexParam, 0);
                else
                {
                    if (idleTransitionCoroutine != null) StopCoroutine(idleTransitionCoroutine);
                    idleTransitionCoroutine = StartCoroutine(SmoothIdleTransition(next));
                }
                idleState = next;
            }
        }
        UpdateIdleStatus();

        if (isDancing && enableDanceSwitch)
        {
            danceTimer += Time.deltaTime;
            if (danceTimer > DANCE_SWITCH_TIME)
            {
                danceTimer = 0f;
                int nextDance = (danceState + 1) % DANCE_CLIP_COUNT;
                if (nextDance == 0) animator.SetFloat(danceIndexParam, 0);
                else
                {
                    if (danceTransitionCoroutine != null) StopCoroutine(danceTransitionCoroutine);
                    danceTransitionCoroutine = StartCoroutine(SmoothDanceTransition(nextDance));
                }
                danceState = nextDance;
            }
        }
    }
    void SetDragging(bool value)
    {
        isDragging = value;
        animator.SetBool(isDraggingParam, value);
    }

    void UpdateIdleStatus()
    {
        bool inIdle = animator.GetCurrentAnimatorStateInfo(0).IsName("Idle");
        if (isIdle != inIdle)
        {
            isIdle = inIdle;
            animator.SetBool(isIdleParam, isIdle);
        }
    }

    IEnumerator SmoothIdleTransition(int newIdle)
    {
        float elapsed = 0f, start = animator.GetFloat(idleIndexParam);
        while (elapsed < IDLE_TRANSITION_TIME)
        {
            elapsed += Time.deltaTime;
            animator.SetFloat(idleIndexParam, Mathf.Lerp(start, newIdle, elapsed / IDLE_TRANSITION_TIME));
            yield return null;
        }
        animator.SetFloat(idleIndexParam, newIdle);
    }

    IEnumerator SmoothDanceTransition(int newDance)
    {
        float elapsed = 0f, start = animator.GetFloat(danceIndexParam);
        while (elapsed < DANCE_TRANSITION_TIME)
        {
            elapsed += Time.deltaTime;
            animator.SetFloat(danceIndexParam, Mathf.Lerp(start, newDance, elapsed / DANCE_TRANSITION_TIME));
            yield return null;
        }
        animator.SetFloat(danceIndexParam, newDance);
    }

    /// <summary>
    /// 按住期间窗口是否真的被拖动了。真实拖拽时窗口跟着光标走，
    /// Unity 里的 Input.mousePosition 几乎不变，所以必须看窗口坐标。
    /// </summary>
    private bool WindowMovedWhileHeld()
    {
        try
        {
            var uw = Kirurobo.UniWindowController.current;
            if (uw == null) return false;
            Vector2 pos = uw.windowPosition;
            if (!hasWindowPos) { lastWindowPos = pos; hasWindowPos = true; return false; }
            bool moved = Vector2.Distance(pos, lastWindowPos) > windowMoveThreshold;
            lastWindowPos = pos;
            return moved;
        }
        catch (System.Exception) { return false; }
    }

    public bool IsInIdleState() => isIdle;

    /// <summary>开关旧动作系统。AppMotionDirector 启动时会关掉它，由 App 类型接管。</summary>
    public void SetLegacyMotion(bool on)
    {
        legacyMotionEnabled = on;
        if (!on)
        {
            SetDancing(false);
            if (idleTransitionCoroutine != null) { StopCoroutine(idleTransitionCoroutine); idleTransitionCoroutine = null; }
        }
    }

    void CleanupAudioResources()
    {
        if (soundCheckCoroutine != null) { StopCoroutine(soundCheckCoroutine); soundCheckCoroutine = null; }
        if (idleTransitionCoroutine != null) { StopCoroutine(idleTransitionCoroutine); idleTransitionCoroutine = null; }
        if (danceTransitionCoroutine != null) { StopCoroutine(danceTransitionCoroutine); danceTransitionCoroutine = null; }
        defaultDevice?.Dispose(); defaultDevice = null;
        enumerator?.Dispose(); enumerator = null;
    }
}
