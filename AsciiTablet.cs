// =====================================================================================
//  AsciiTablet.cs  -  Unity 6 (6000.x) HDRP  -  procedural ASCII tablet + realm + quiz
// -------------------------------------------------------------------------------------
//  v4.0 — GPU GLYPH ATLAS (4096+ glyphs) + FREEZE FIX + NO MORE HITCHING
//
//  SETUP: put AsciiTabletGlyph.shader in  Assets/Resources/
//
//  WHAT CHANGED
//    * Glyph capacity: ~108 -> 4096 by default (up to 8192). Glyphs are generated once
//      at startup by a Burst job (strokes, rings, blocks, bars, hatches, dots ...),
//      de-duplicated by a 3x4 shape descriptor, and baked into a GPU font atlas.
//    * Every ASCII cell now picks the glyph whose SHAPE best matches the image under
//      it (brute-force search on the GPU, with hysteresis so it doesn't flicker).
//    * Whole ASCII conversion runs on the GPU (2 blits). No readback, no CPU jobs,
//      no NativeArray temp allocations -> the ALLOC_TEMP_TLS warning is gone and the
//      periodic freezes are gone.
//    * Main camera stops rendering the world while the fullscreen realm is up (it was
//      rendering the whole HDRP frame underneath a black overlay).
//    * Player freeze no longer disables the CharacterController (that caused
//      "CharacterController.Move called on inactive controller"). Instead the player's
//      own gameplay scripts are disabled and restored afterwards.
//    * Bug fix: CheckSpots passed null so a solved spot was never marked solved.
//
//  USAGE
//    H  pull out / stow tablet     E  open realm (tablet out) / leave realm
//    WASD drift  SPACE rise  CTRL sink  Mouse look   In questions: click or 1-4
//
//  CUSTOM PLAYER CONTROLLERS (optional extra safety)
//        if (AsciiTablet.Instance != null && AsciiTablet.Instance.IsFocused) return;
// =====================================================================================

using System.Collections;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Rendering;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

[DisallowMultipleComponent]
public class AsciiTablet : MonoBehaviour
{
    public const bool AUTO_BOOTSTRAP = true;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics()
    {
        s_triggers.Clear();
        s_instance = null;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (!AUTO_BOOTSTRAP) return;
        if (s_instance != null) return;
        var mgr = new GameObject("ASCII Tablet System").AddComponent<AsciiTablet>();
        // Sahnede senin koyduğun soru noktası varsa otomatik rastgele noktaları kapat.
        if (s_triggers.Count > 0) mgr.autoSpawnSpots = false;
    }

    public enum AsciiColorMode { GreenPhosphor, Amber, White, SourceColor }
    public enum RoleMode { Auto, Manager, Trigger }
    public enum DissolveMode { Shrink, Sink, Slide, ShaderProperty, Instant }

    [System.Serializable]
    public class QuestionData
    {
        [Tooltip("Question text. Leave empty to auto-generate a math question.")]
        public string text;
        [Tooltip("Answer options (2-6). Leave empty to auto-generate.")]
        public string[] options;
        [Tooltip("0-based index of the correct answer.")]
        public int correctIndex;
    }

    [System.Serializable]
    public class UiText
    {
        public string hudTitle = "GERÇEKLİK BAĞLANTISI // AKTİF";
        public string hudStatus = "KONUM {0:0.0} {1:0.0} {2:0.0}   FPS {3:0}   GLİF {4}";
        public string hudNodes = "   DÜĞÜM {0}   EN YAKIN {1:0}m";
        public string hudKeys = "WASD süzül   BOŞLUK yüksel   CTRL alçal   FARE bak   E çık";
        public string challengeTitle = "DÜĞÜM SINAVI // DEVAM ETMEK İÇİN ÇÖZ";
        public string timeLabel = "SÜRE";
        public string triesLabel = "KALAN HAK";
        public string hint = "tıkla veya 1-{0} tuşuna bas";
        public string accessGranted = "ERİŞİM ONAYLANDI";
        public string accessDenied = "ERİŞİM REDDEDİLDİ";
        public string linkRestored = "BAĞLANTI YENİLENDİ";
        public string failureTitle = "TABLET ARIZASI";
        public string rebooting = "YENİDEN BAŞLATILIYOR... {0:0.0} sn";
        public string reasonTime = "SÜRE DOLDU";
        public string reasonWrong = "YANLIŞ CEVAP";
        public string mathNext = "Sıradaki sayı?";
    }

    [Header("Rol (Auto ise otomatik algılanır)")]
    public RoleMode roleMode = RoleMode.Auto;

    [Header("Tablet ölçüleri (metre)")]
    public Vector3 bodySize = new Vector3(0.30f, 0.19f, 0.014f);
    public float bezel = 0.013f;
    [Range(0, 31)] public int tabletLayer = 31;

    [Header("Tablet animasyonu")]
    [Range(0f, 8f)] public float tabletAnimSpeed = 2.4f;

    [Header("ASCII kalitesi")]
    public bool autoResolution = true;
    [Tooltip("Max columns. 400 = pixel-perfect up to ~4000 px wide.")]
    [Range(64, 1200)] public int maxColumns = 1000;
    [Range(48, 1200)] public int columns = 224;
    public AsciiColorMode colorMode = AsciiColorMode.GreenPhosphor;
    [Range(0.5f, 3f)] public float contrast = 1.12f;
    [Range(-0.5f, 0.5f)] public float brightness = 0.07f;
    public bool invert = false;
    [Range(0.5f, 20f)] public float screenGain = 1.15f;

    [Header("GPU glif atlası")]
    [Tooltip("Number of distinct glyphs in the GPU font atlas. 4096 default. Search cost scales linearly.")]
    [Range(256, 8192)] public int glyphCount = 2048;
    public int glyphSeed = 1337;
    [Tooltip("Optional: assign the shader directly. Otherwise loaded from Resources/AsciiTabletGlyph.")]
    public Shader glyphShader;
    [Tooltip("A cell only changes glyph if the new one is this much better (kills flicker).")]
    [Range(0f, 0.5f)] public float glyphHysteresis = 0.12f;
    [Tooltip("If the previous glyph's error is below this, skip the search entirely (big GPU saving).")]
    [Range(0f, 0.1f)] public float holdError = 0.015f;
    [Tooltip("How strongly overall brightness is matched vs. shape.")]
    [Range(0f, 3f)] public float brightnessMatch = 1f;
    [Range(0f, 0.9f)] public float temporalSmoothing = 0.38f;
    [Range(0f, 0.08f)] public float shimmerAmount = 0.02f;

    [Header("Yenileme")]
    public float heldRefreshRate = 30f;
    public float focusedRefreshRate = 0f;
    [Tooltip("Off by default: uncapping vsync made frame pacing worse.")]
    public bool uncapFramerateInRealm = false;
    [Tooltip("Stop rendering the world with the main camera while the fullscreen realm is up.")]
    public bool hideWorldWhileFullscreen = true;

    [Header("Başlangıç")]
    [Tooltip("Kapalıysa oyun tablet cebinde başlar; H ile çıkarılır.")]
    public bool startVisible = false;

    [Header("Elde tutma pozu (ana kameraya göre)")]
    public Vector3 heldLocalPosition = new Vector3(0.19f, -0.16f, 0.50f);
    public Vector3 heldLocalEuler = new Vector3(20f, 12f, 0f);
    public float swayAmount = 0.004f;
    public Vector3 stowLocalOffset = new Vector3(0.02f, -0.32f, -0.10f);
    public float stowPitchDelta = 35f;

    [Header("Tablete yakınlaşma geçişi")]
    public float focusDistance = 0.45f;
    public float focusFov = 26f;
    public float transitionDuration = 0.6f;
    public float fullscreenFadeTime = 0.35f;

    [Header("Gerçeklik hissi")]
    public float realmFov = 70f;
    public float realmFarClip = 500f;
    public float realmMoveSpeed = 2.2f;
    public float realmMoveSmoothing = 0.55f;
    public float realmLookSmoothing = 0.14f;
    public float lookDegPerPixel = 0.045f;
    public bool showHud = true;

    [Header("Gerçeklik çarpışması")]
    [Range(0.1f, 1f)] public float bodyRadius = 0.32f;
    [Range(0.02f, 0.15f)] public float collisionSubstep = 0.05f;

    [Header("Gerçeklikte oyuncuyu dondur")]
    [Tooltip("Disables the real player's gameplay scripts + makes its Rigidbody kinematic while the realm is open.")]
    public bool freezePlayerDuringRealm = true;
    [Tooltip("Optional explicit player root. If null, auto-detects from the main camera's parent CC/RB.")]
    public Transform playerRootOverride;

    [Header("Soru noktaları")]
    public bool spotsEnabled = true;
    [Tooltip("Kapat: otomatik düğüm oluşmaz. Sadece kendi QuestionSpot / tetikleyici objelerin çalışır.")]
    public bool autoSpawnSpots = true;
    [Range(0, 12)] public int autoSpotCount = 4;
    public float spotRadius = 2.2f;
    [Range(0, 31)] public int markerLayer = 30;
    public float questionTimeLimit = 20f;
    [Range(1, 3)] public int attemptsPerQuestion = 2;
    public float brokenDuration = 12f;
    public QuestionData[] customQuestions;

    [Header("Tetikleyici modu (collider'lı herhangi bir objeye ekle)")]
    [Tooltip("Boşsa genel soru havuzundan rastgele soru sorulur.")]
    public QuestionData[] triggerQuestions;
    [Tooltip("0 = genel süre kullanılır.")]
    public float triggerTimeLimit = 0f;
    [Tooltip("0 = genel hak sayısı kullanılır.")]
    [Range(0, 6)] public int triggerAttempts = 0;
    [Tooltip("Kapalıysa yanlış cevapta tablet bozulmaz, sadece reddedilir.")]
    public bool failBreaksTablet = true;
    public float retryCooldown = 3f;
    public bool hideRenderersInTriggerMode = true;
    public bool makeColliderTrigger = true;

    [Header("Çözülünce (tetikleyici)")]
    [Tooltip("Çözülünce yok olacak mesh/duvar/kapı vb.")]
    public Transform[] dissolveTargets;
    public DissolveMode dissolveMode = DissolveMode.Shrink;
    public float dissolveDelay = 0.3f;
    public float dissolveDuration = 1.5f;
    [Tooltip("ShaderProperty modu: kendi shader'ındaki 0..1 float özelliğin adı.")]
    public string dissolveShaderProperty = "_Dissolve";
    [Tooltip("Slide modu: dünya uzayında kayma miktarı.")]
    public Vector3 slideOffset = new Vector3(0f, -3f, 0f);
    public bool disableCollidersFirst = true;
    public bool deactivateWhenDone = true;
    public bool destroyWhenDone = false;
    public UnityEvent onSolved;
    public UnityEvent onFailed;

    [Header("Arayüz / Metinler")]
    public Color uiAccent = new Color(0.3f, 1f, 0.45f);
    public UiText ui = new UiText();

    [Header("Soru havuzu")]
    public bool useBuiltInQuestions = true;
    [Range(0f, 1f)] public float mathQuestionChance = 0.35f;

    [Header("Demo")]
    public bool spawnDemoWorldIfEmpty = true;

    // ---------------------------------------------------------------------------------
    static AsciiTablet s_instance;
    static readonly List<AsciiTablet> s_triggers = new List<AsciiTablet>();
    static readonly Collider[] s_overlapBuffer = new Collider[64];
    public static AsciiTablet Instance => s_instance;

    public event System.Action<bool> FocusChanged;
    public bool IsFocused => state != State.Held;
    public bool IsBroken => broken;
    public bool IsTriggerMode { get; private set; }
    public bool TriggerConsumed { get; private set; }
    public Texture AsciiTexture => asciiTex;
    public Vector3 RealmPosition => realmPos;

    public void ToggleFocus()
    {
        if (questionActive) return;
        if (state == State.Held)
        {
            if (broken) return;
            if (!tabletTargetVisible || tabletVisT < 0.99f) return;
            if (!tabletRoot.gameObject.activeSelf) return;
            BeginFocus();
        }
        else if (state == State.Focused && !closing && overlayAlpha >= 0.99f) BeginClose();
    }

    public void SetVisible(bool visible)
    {
        if (state != State.Held) return;
        tabletTargetVisible = visible;
    }

    public void ResetTrigger() { TriggerConsumed = false; }

    // ---------------------------------------------------------------------------------
    //  State
    // ---------------------------------------------------------------------------------
    const int CellW = 4, CellH = 8;    // hücre piksel boyutu (CellH = 2*CellW olmalı)
    const int Sub = 4;
    const int DescN = 12;          // 3 x 4 shape descriptor
    const int AtlasCols = 64;
    const int BrokenW = 256, BrokenH = 144;

    enum State { Held, ToFocus, Focused, ToHeld }
    State state = State.Held;
    bool failed;

    Camera mainCam;
    int mainCamOriginalMask, mainCamBaseMask;
    bool mainCamHidden;
    Camera realmCam;
    int rows;
    bool pixelPerfect;

    // GPU pipeline
    RenderTexture sampleRT;            // realm camera target
    RenderTexture asciiTex;            // final ASCII image
    readonly RenderTexture[] cellRT = new RenderTexture[2];
    int cellCur;
    Texture2D atlasTex, descTex;
    int glyphTotal, atlasRows;
    Material asciiMat;
    bool firstAsciiFrame = true;
    float shimmerPhase;

    static readonly int ID_Scene = Shader.PropertyToID("_Scene");
    static readonly int ID_Desc = Shader.PropertyToID("_Desc");
    static readonly int ID_Prev = Shader.PropertyToID("_Prev");
    static readonly int ID_Cell = Shader.PropertyToID("_Cell");
    static readonly int ID_Atlas = Shader.PropertyToID("_Atlas");
    static readonly int ID_P0 = Shader.PropertyToID("_P0");
    static readonly int ID_P1 = Shader.PropertyToID("_P1");
    static readonly int ID_P2 = Shader.PropertyToID("_P2");
    static readonly int ID_R0 = Shader.PropertyToID("_R0");
    static readonly int ID_R1 = Shader.PropertyToID("_R1");
    static readonly int ID_R2 = Shader.PropertyToID("_R2");

    Transform tabletRoot;
    Mesh bodyMesh, screenMesh;
    Material bodyMat, screenMat;

    float tabletVisT = 1f;
    bool tabletTargetVisible = true;

    bool renderedLastFrame;
    float nextTick;

    bool realmInitialized;
    Vector3 realmPos, realmVel, safePos;
    float realmYaw, realmPitch, targetYaw, targetPitch;
    CharacterController realmBody;
    float nextSafeTime;

    float transT;
    Vector3 playerPos, focusCamPos, focusTabletPos;
    Quaternion playerRot, focusCamRot, focusTabletRot;
    float playerFov;

    float overlayAlpha;
    bool closing;
    float fpsSmoothed = 60f;

    bool cursorApplied, cursorLocked, savedVisible;
    CursorLockMode savedLock;
    bool fpsOverridden;
    int prevVSync, prevTargetFps;

    // Player freeze state
    readonly List<Behaviour> frozenBehaviours = new List<Behaviour>();
    Rigidbody playerRB;
    bool playerRBWasKinematic;
    bool playerFrozen;

    class Spot
    {
        public Vector3 pos; public float radius;
        public Transform marker; public bool auto;
        public bool solved, inside;
        public float phase;
    }
    readonly List<Spot> spots = new List<Spot>();
    Mesh ringMesh, beamMesh;
    Material markerMat;
    Spot activeSpot;

    List<QuestionData> bank;
    readonly List<int> bag = new List<int>();
    bool questionActive;
    string qText;
    string[] qOpts;
    bool[] qDisabled;
    int qCorrect, attemptsLeft;
    float qEnd, qDuration, wrongShakeEnd;
    string toast;
    float toastEnd;

    bool broken;
    string brokenReason = "";
    float brokenStart, brokenEnd, nextBrokenTex;
    Texture2D brokenTex;
    byte[] crackMask;
    uint noiseState = 2463534242u;

    GUIStyle hudStyle, qStyle, btnStyle, centerStyle, leftStyle, rightStyle;
    Texture2D texPanel, texGreen, texGreenDim, texBtn, texBtnHover, texBtnOff;

    AudioSource sfxSource;
    AudioClip[] sfxClips;

    AsciiTablet activeTrigger;

    // =================================================================================
    //  Lifecycle
    // =================================================================================
    void Awake()
    {
        var col = GetComponent<Collider>();
        IsTriggerMode = roleMode == RoleMode.Trigger ||
                        (roleMode == RoleMode.Auto && col != null);

        if (IsTriggerMode)
        {
            SetupTriggerMode();
            return;
        }

        if (s_instance != null && s_instance != this) { Destroy(gameObject); return; }
        s_instance = this;
        InitManager();
    }

    void SetupTriggerMode()
    {
        var col = GetComponent<Collider>();
        if (col == null)
        {
            Debug.LogWarning("[AsciiTablet] Trigger mode requires a Collider on the same GameObject.", this);
            enabled = false;
            return;
        }
        if (makeColliderTrigger) col.isTrigger = true;
        if (hideRenderersInTriggerMode)
            foreach (var r in GetComponentsInChildren<Renderer>()) r.enabled = false;
        if (!s_triggers.Contains(this)) s_triggers.Add(this);
    }

    void InitManager()
    {
        if (spawnDemoWorldIfEmpty &&
            FindObjectsByType<Renderer>(FindObjectsSortMode.None).Length == 0)
            SpawnDemoWorld();

        AcquireMainCamera();
        mainCamOriginalMask = mainCam.cullingMask;
        mainCamBaseMask = mainCamOriginalMask & ~(1 << markerLayer);

        ComputeGrid();

        if (!LoadShader()) { failed = true; return; }
        BuildGlyphAtlas();
        BuildRenderTargets();
        BuildRealmCamera();
        BuildRealmBody();
        BuildTablet();
        BuildBrokenTexture();
        BuildQuestionBank();
        BuildAudio();

        mainCam.cullingMask = mainCamBaseMask;
        playerFov = mainCam.fieldOfView;
        // oyun başında tablet elde olmasın (H ile çıkarılır)
        tabletTargetVisible = startVisible;
        tabletVisT = startVisible ? 1f : 0f;
        ApplyHeldPose(0f);

        CollectSceneTriggers();
    }

    bool LoadShader()
    {
        var sh = glyphShader;
        if (sh == null) sh = Resources.Load<Shader>("AsciiTabletGlyph");
        if (sh == null) sh = Shader.Find("Hidden/AsciiTablet/Glyph");
        if (sh == null || !sh.isSupported)
        {
            Debug.LogError("[AsciiTablet] Glyph shader missing/unsupported. Put AsciiTabletGlyph.shader in Assets/Resources/.", this);
            return false;
        }
        asciiMat = new Material(sh) { name = "AsciiGlyph_Mat", hideFlags = HideFlags.HideAndDontSave };
        return true;
    }

    void CollectSceneTriggers()
    {
        var all = FindObjectsByType<AsciiTablet>(FindObjectsSortMode.None);
        foreach (var t in all)
        {
            if (t == this) continue;
            if (t.IsTriggerMode && !s_triggers.Contains(t)) s_triggers.Add(t);
        }
    }

    void Update()
    {
        if (IsTriggerMode || failed) return;

        float now = Time.unscaledTime;
        fpsSmoothed = Mathf.Lerp(fpsSmoothed, 1f / Mathf.Max(0.0001f, Time.unscaledDeltaTime), 0.05f);

        if (broken)
        {
            if (now >= brokenEnd) RepairTablet();
            else if (now >= nextBrokenTex) { UpdateBrokenTex(); nextBrokenTex = now + 0.06f; }
        }

        PulseMarkers(now);

        if (questionActive)
        {
            if (now >= qEnd) { FailQuestion(ui.reasonTime); return; }
            int n = Inp.Num();
            if (n >= 0 && n < qOpts.Length && !qDisabled[n]) SubmitAnswer(n);
            return;
        }

        if (Inp.H() && state == State.Held && !broken)
        {
            tabletTargetVisible = !tabletTargetVisible;
            PlaySfx(tabletTargetVisible ? 5 : 6);
        }
        else if (Inp.E()) ToggleFocus();
        else if (Inp.Esc() && state == State.Focused && !closing && overlayAlpha >= 0.99f) BeginClose();
    }

    void LateUpdate()
    {
        if (IsTriggerMode || failed || mainCam == null) return;

        switch (state)
        {
            case State.Held:
                SetMainCamHidden(false);
                playerFov = mainCam.fieldOfView;
                UpdateTabletAnimation(Time.unscaledDeltaTime);
                if (tabletRoot.gameObject.activeSelf) ApplyHeldPose(Time.time);
                RestoreCursor();
                break;
            case State.ToFocus:
            case State.ToHeld:
                SetMainCamHidden(false);
                StepTransition();
                break;
            case State.Focused:
                StepFullscreen();
                SetMainCamHidden(hideWorldWhileFullscreen && !closing && overlayAlpha >= 0.999f);
                bool control = !closing && overlayAlpha >= 0.999f && !broken && !questionActive;
                if (control)
                {
                    ApplyCursor(true);
                    UpdateRealm(Time.unscaledDeltaTime);
                    CheckSpots();
                    CheckTriggers();
                }
                else if (closing || broken || questionActive) ApplyCursor(false);
                break;
        }

        RealmRenderLoop();
    }

    void SetMainCamHidden(bool hidden)
    {
        if (mainCamHidden == hidden || mainCam == null) return;
        mainCamHidden = hidden;
        mainCam.cullingMask = hidden ? 0 : mainCamBaseMask;
    }

    void OnDestroy()
    {
        if (IsTriggerMode)
        {
            s_triggers.Remove(this);
            return;
        }

        UnfreezePlayer();
        if (s_instance == this) s_instance = null;
        RestoreCursor();
        OverrideFps(false);
        if (mainCam != null) mainCam.cullingMask = mainCamOriginalMask;
        ReleaseRT(ref sampleRT);
        ReleaseRT(ref asciiTex);
        ReleaseRT(ref cellRT[0]);
        ReleaseRT(ref cellRT[1]);
        if (atlasTex != null) Destroy(atlasTex);
        if (descTex != null) Destroy(descTex);
        if (asciiMat != null) Destroy(asciiMat);
        if (brokenTex != null) Destroy(brokenTex);
        if (bodyMesh != null) Destroy(bodyMesh);
        if (screenMesh != null) Destroy(screenMesh);
        if (ringMesh != null) Destroy(ringMesh);
        if (beamMesh != null) Destroy(beamMesh);
        if (bodyMat != null) Destroy(bodyMat);
        if (screenMat != null) Destroy(screenMat);
        if (markerMat != null) Destroy(markerMat);
        foreach (var t in new[] { texPanel, texGreen, texGreenDim, texBtn, texBtnHover, texBtnOff })
            if (t != null) Destroy(t);
        foreach (var s in spots)
            if (s.auto && s.marker != null) Destroy(s.marker.gameObject);
        if (realmCam != null) Destroy(realmCam.gameObject);
        if (realmBody != null) Destroy(realmBody.gameObject);
        if (tabletRoot != null) Destroy(tabletRoot.gameObject);
        if (sfxSource != null) Destroy(sfxSource.gameObject);
        if (sfxClips != null) foreach (var c in sfxClips) if (c != null) Destroy(c);
    }

    static void ReleaseRT(ref RenderTexture rt)
    {
        if (rt == null) return;
        rt.Release();
        Destroy(rt);
        rt = null;
    }

    void OnDrawGizmos()
    {
        if (!IsTriggerMode) return;
        var col = GetComponent<Collider>();
        if (col == null) return;
        Gizmos.color = TriggerConsumed
            ? new Color(0.5f, 0.5f, 0.5f, 0.5f)
            : new Color(1f, 0.45f, 0.15f, 0.7f);
        var b = col.bounds;
        Gizmos.DrawWireCube(b.center, b.size);
        Gizmos.color = new Color(1f, 0.45f, 0.15f, 0.25f);
        Gizmos.DrawWireSphere(b.center, Mathf.Max(b.extents.x, b.extents.y, b.extents.z) * 0.5f);
    }

    // =================================================================================
    //  1. Camera, grid, render targets
    // =================================================================================
    void AcquireMainCamera()
    {
        mainCam = Camera.main;
        if (mainCam == null) mainCam = FindFirstObjectByType<Camera>();
        if (mainCam != null) return;

        var go = new GameObject("Main Camera") { tag = "MainCamera" };
        go.transform.position = new Vector3(0f, 1.6f, -6f);
        mainCam = go.AddComponent<Camera>();
        mainCam.nearClipPlane = 0.1f;
        mainCam.farClipPlane = 500f;
        go.AddComponent<AudioListener>();
        go.AddComponent<DemoFlyCam>().Init(this);
    }

    void ComputeGrid()
    {
        float aspect = Mathf.Max(0.5f, Screen.width / (float)Mathf.Max(1, Screen.height));
        pixelPerfect = false;
        if (autoResolution)
        {
            int colsFull = Screen.width / CellW;
            int rowsFull = Screen.height / CellH;
            if (colsFull >= 48 && colsFull <= maxColumns && rowsFull >= 12)
            {
                columns = colsFull; rows = rowsFull; pixelPerfect = true;
                return;
            }
            columns = Mathf.Clamp(colsFull, 48, maxColumns);
        }
        rows = Mathf.Clamp(Mathf.RoundToInt(columns * CellW / (aspect * CellH)), 12, 700);
    }

    float TextureAspect => (columns * CellW) / (float)(rows * CellH);

    void BuildRenderTargets()
    {
        sampleRT = new RenderTexture(columns * Sub, rows * Sub, 24, RenderTextureFormat.ARGB32)
        {
            name = "ASCII_SampleRT",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            useMipMap = false,
            autoGenerateMips = false,
            antiAliasing = 1
        };
        sampleRT.Create();

        asciiTex = new RenderTexture(columns * CellW, rows * CellH, 0, RenderTextureFormat.ARGB32)
        {
            name = "ASCII_OutputRT",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            useMipMap = false,
            autoGenerateMips = false,
            antiAliasing = 1,
            anisoLevel = 4
        };
        asciiTex.Create();

        for (int i = 0; i < 2; i++)
        {
            cellRT[i] = new RenderTexture(columns, rows, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = "ASCII_CellRT" + i,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                antiAliasing = 1
            };
            cellRT[i].Create();
        }
        cellCur = 0;
        firstAsciiFrame = true;

        // initial fill so the tablet never shows garbage
        var prev = RenderTexture.active;
        RenderTexture.active = asciiTex;
        GL.Clear(false, true, new Color(0.02f, 0.05f, 0.03f, 1f));
        RenderTexture.active = prev;
    }

    // =================================================================================
    //  2. Procedural glyph generation (Burst) -> GPU font atlas + descriptor texture
    // =================================================================================
    static class GlyphGen
    {
        public const float Sc = 10f / CellW;   // glyph-space size of one output pixel
        public struct Stroke { public int kind; public float a, b, c, d, w; } // 0 seg, 1 ring, 2 rect

        public struct Rng
        {
            uint s;
            public Rng(uint seed)
            {
                s = unchecked(seed * 747796405u + 2891336453u);
                if (s == 0) s = 0x9E3779B9u;
                s ^= s << 13; s ^= s >> 17; s ^= s << 5;
            }
            uint Next() { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return s; }
            public float F() { return (Next() & 0xFFFFFFu) / 16777216f; }
            public float R(float a, float b) { return a + (b - a) * F(); }
            public int I(int a, int b) { return a + (int)(F() * (b - a)); }
        }

        static Stroke Seg(float x0, float y0, float x1, float y1, float w)
        { return new Stroke { kind = 0, a = x0, b = y0, c = x1, d = y1, w = w }; }
        static Stroke Ring(float cx, float cy, float rx, float ry, float w)
        { return new Stroke { kind = 1, a = cx, b = cy, c = rx, d = ry, w = w }; }
        static Stroke Block(float x0, float y0, float x1, float y1)
        { return new Stroke { kind = 2, a = x0, b = y0, c = x1, d = y1, w = 0f }; }

        static float SegDist(float px, float py, float ax, float ay, float bx, float by)
        {
            float dx = bx - ax, dy = by - ay;
            float l2 = dx * dx + dy * dy;
            float t = l2 > 0f ? Mathf.Clamp01(((px - ax) * dx + (py - ay) * dy) / l2) : 0f;
            float cx = ax + t * dx - px, cy = ay + t * dy - py;
            return Mathf.Sqrt(cx * cx + cy * cy);
        }

        static float RingDist(float px, float py, float cx, float cy, float rx, float ry)
        {
            float nx = (px - cx) / rx, ny = (py - cy) / ry;
            float r = Mathf.Sqrt(nx * nx + ny * ny);
            if (r < 1e-4f) return Mathf.Min(rx, ry);
            float gx = nx / (rx * r), gy = ny / (ry * r);
            return Mathf.Abs(r - 1f) / Mathf.Max(1e-4f, Mathf.Sqrt(gx * gx + gy * gy));
        }

        public static float Coverage(ref FixedList512Bytes<Stroke> st, float px, float py)
        {
            float best = 0f;
            for (int i = 0; i < st.Length; i++)
            {
                Stroke s = st[i];
                float c;
                if (s.kind == 2)
                {
                    float d = Mathf.Min(Mathf.Min(px - s.a, s.c - px), Mathf.Min(py - s.b, s.d - py));
                    c = Mathf.Clamp01(d / Sc + 0.5f);
                }
                else
                {
                    float d = s.kind == 0 ? SegDist(px, py, s.a, s.b, s.c, s.d) : RingDist(px, py, s.a, s.b, s.c, s.d);
                    c = Mathf.Clamp01((s.w * 0.5f - d) / Sc + 0.5f);
                }
                best = Mathf.Max(best, c);
            }
            return best;
        }

        public static void Build(int g, int seed, ref FixedList512Bytes<Stroke> st)
        {
            switch (g)
            {
                case 0: return;                                       // blank
                case 1: st.Add(Block(0, 0, 10, 20)); return;          // full block
                case 2: st.Add(Block(0, 10, 10, 20)); return;         // upper half
                case 3: st.Add(Block(0, 0, 10, 10)); return;          // lower half
                case 4: st.Add(Block(0, 0, 5, 20)); return;           // left half
                case 5: st.Add(Block(5, 0, 10, 20)); return;          // right half
                case 6: st.Add(Seg(5, 10, 5, 10, 2.2f)); return;      // dot
                case 7: st.Add(Seg(0, 2, 10, 2, 1.5f)); return;       // underscore
            }

            uint gu = (uint)g;
            var r = new Rng(unchecked(gu * 2654435761u) ^ (uint)seed);
            int fam = (g - 8) % 12;

            switch (fam)
            {
                case 0: // partial block
                {
                    float x0 = r.F() < 0.45f ? 0f : r.R(0f, 6f);
                    float x1 = r.F() < 0.45f ? 10f : r.R(x0 + 1.5f, 10f);
                    float y0 = r.F() < 0.45f ? 0f : r.R(0f, 13f);
                    float y1 = r.F() < 0.45f ? 20f : r.R(y0 + 2f, 20f);
                    st.Add(Block(x0, y0, x1, y1));
                    break;
                }
                case 1: // single stroke
                {
                    float x0 = r.R(0.5f, 9.5f), y0 = r.R(1f, 19f);
                    float x1 = r.F() < 0.3f ? x0 : r.R(0.5f, 9.5f);
                    float y1 = r.R(1f, 19f);
                    if (r.F() < 0.2f) { y0 = 0f; y1 = 20f; }
                    st.Add(Seg(x0, y0, x1, y1, r.R(0.9f, 3.4f)));
                    break;
                }
                case 2:
                case 3: // polylines (letter-like)
                {
                    int n = fam == 2 ? 3 : r.I(4, 7);
                    float w = r.R(0.9f, 2.6f);
                    float x = r.R(1f, 9f), y = r.R(1f, 19f);
                    for (int i = 1; i < n; i++)
                    {
                        float nx = Mathf.Clamp(x + r.R(-6f, 6f), 0.5f, 9.5f);
                        float ny = Mathf.Clamp(y + r.R(-10f, 10f), 1f, 19f);
                        st.Add(Seg(x, y, nx, ny, w));
                        x = nx; y = ny;
                    }
                    break;
                }
                case 4: // ring
                    st.Add(Ring(r.R(3.5f, 6.5f), r.R(7f, 13f), r.R(1f, 4.8f), r.R(1.5f, 9f), r.R(0.8f, 2.6f)));
                    break;
                case 5: // ring + stroke
                    st.Add(Ring(r.R(3.5f, 6.5f), r.R(7f, 13f), r.R(1f, 4.5f), r.R(1.5f, 8f), r.R(0.8f, 2.2f)));
                    st.Add(Seg(r.R(0.5f, 9.5f), r.R(1f, 19f), r.R(0.5f, 9.5f), r.R(1f, 19f), r.R(0.9f, 2.4f)));
                    break;
                case 6: // dots
                {
                    int n = r.I(1, 7);
                    for (int i = 0; i < n; i++)
                    {
                        float x = r.R(1f, 9f), y = r.R(1.5f, 18.5f);
                        st.Add(Seg(x, y, x, y, r.R(1f, 3.2f)));
                    }
                    break;
                }
                case 7: // parallel bars
                {
                    bool horiz = r.F() < 0.5f;
                    int n = r.I(2, 6);
                    float w = r.R(0.8f, 2.4f);
                    if (horiz)
                    {
                        float a0 = r.R(0f, 4f), a1 = r.R(6f, 10f);
                        float y0 = r.R(1f, 8f), y1 = r.R(12f, 19f);
                        for (int i = 0; i < n; i++)
                        {
                            float y = Mathf.Lerp(y0, y1, i / (float)(n - 1));
                            st.Add(Seg(a0, y, a1, y, w));
                        }
                    }
                    else
                    {
                        float a0 = r.R(0f, 6f), a1 = r.R(14f, 20f);
                        float x0 = r.R(1f, 4f), x1 = r.R(6f, 9f);
                        for (int i = 0; i < n; i++)
                        {
                            float x = Mathf.Lerp(x0, x1, i / (float)(n - 1));
                            st.Add(Seg(x, a0, x, a1, w));
                        }
                    }
                    break;
                }
                case 8: // block + stroke overlay
                {
                    float x0 = r.R(0f, 5f), y0 = r.R(0f, 10f);
                    st.Add(Block(x0, y0, r.R(x0 + 2f, 10f), r.R(y0 + 3f, 20f)));
                    st.Add(Seg(r.R(0.5f, 9.5f), r.R(1f, 19f), r.R(0.5f, 9.5f), r.R(1f, 19f), r.R(0.9f, 2.2f)));
                    break;
                }
                case 9: // diagonal hatch
                {
                    int n = r.I(2, 5);
                    float dx = r.R(-4f, 4f), w = r.R(0.8f, 1.9f);
                    for (int i = 0; i < n; i++)
                    {
                        float x = Mathf.Lerp(1f, 9f, i / (float)(n - 1));
                        st.Add(Seg(x - dx, 2f, x + dx, 18f, w));
                    }
                    break;
                }
                case 10: // grid
                {
                    int nh = r.I(1, 4), nv = r.I(1, 3);
                    float w = r.R(0.8f, 1.9f);
                    for (int i = 0; i < nh; i++)
                    {
                        float y = Mathf.Lerp(3f, 17f, nh == 1 ? 0.5f : i / (float)(nh - 1));
                        st.Add(Seg(0f, y, 10f, y, w));
                    }
                    for (int i = 0; i < nv; i++)
                    {
                        float x = Mathf.Lerp(2f, 8f, nv == 1 ? 0.5f : i / (float)(nv - 1));
                        st.Add(Seg(x, 0f, x, 20f, w));
                    }
                    break;
                }
                default: // concentric rings
                {
                    float cx = r.R(4f, 6f), cy = r.R(8f, 12f);
                    float rx = r.R(2.5f, 4.8f), ry = r.R(4f, 9f);
                    st.Add(Ring(cx, cy, rx, ry, r.R(0.9f, 2.2f)));
                    st.Add(Ring(cx, cy, rx * r.R(0.3f, 0.65f), ry * r.R(0.3f, 0.65f), r.R(0.9f, 2f)));
                    break;
                }
            }
        }
    }

    [BurstCompile]
    struct GlyphGenJob : IJobParallelFor
    {
        public int seed;
        [NativeDisableParallelForRestriction] public NativeArray<byte> cov;
        [NativeDisableParallelForRestriction] public NativeArray<float> desc;

        public void Execute(int g)
        {
            var st = new FixedList512Bytes<GlyphGen.Stroke>();
            GlyphGen.Build(g, seed, ref st);

            var sum = new FixedList64Bytes<float>();
            var cnt = new FixedList64Bytes<int>();
            for (int k = 0; k < DescN; k++) { sum.Add(0f); cnt.Add(0); }

            int bi = g * CellW * CellH;
            for (int py = 0; py < CellH; py++)
            for (int px = 0; px < CellW; px++)
            {
                float c = GlyphGen.Coverage(ref st, (px + 0.5f) * GlyphGen.Sc, (py + 0.5f) * GlyphGen.Sc);
                cov[bi + py * CellW + px] = (byte)(c * 255f + 0.5f);
                int k = (py * 4 / CellH) * 3 + (px * 3) / CellW;
                sum[k] += c;
                cnt[k] += 1;
            }
            for (int k = 0; k < DescN; k++) desc[g * DescN + k] = sum[k] / Mathf.Max(1, cnt[k]);
        }
    }

    [BurstCompile]
    struct GlyphSelectJob : IJob
    {
        [ReadOnly] public NativeArray<float> desc;
        public int candidates, target;
        public float eps2;
        public NativeArray<int> picked;
        public NativeArray<int> count;

        public void Execute()
        {
            int n = 0;
            for (int c = 0; c < candidates && n < target; c++)
            {
                bool dup = false;
                int co = c * DescN;
                for (int s = 0; s < n; s++)
                {
                    int so = picked[s] * DescN;
                    float d = 0f;
                    for (int k = 0; k < DescN; k++) { float x = desc[co + k] - desc[so + k]; d += x * x; }
                    if (d < eps2) { dup = true; break; }
                }
                if (!dup) picked[n++] = c;
            }
            count[0] = n;
        }
    }

    void BuildGlyphAtlas()
    {
        int target = Mathf.Clamp(glyphCount, 64, 8192);
        int cand = target * 2;
        int cell = CellW * CellH;

        var cov = new NativeArray<byte>(cand * cell, Allocator.TempJob);
        var desc = new NativeArray<float>(cand * DescN, Allocator.TempJob);
        var picked = new NativeArray<int>(cand, Allocator.TempJob);
        var cnt = new NativeArray<int>(1, Allocator.TempJob);

        try
        {
            var gen = new GlyphGenJob { seed = glyphSeed, cov = cov, desc = desc };
            JobHandle h = gen.Schedule(cand, 16);
            var sel = new GlyphSelectJob
            {
                desc = desc, candidates = cand, target = target, eps2 = 0.0012f,
                picked = picked, count = cnt
            };
            h = sel.Schedule(h);
            h.Complete();

            glyphTotal = Mathf.Max(8, cnt[0]);
            atlasRows = (glyphTotal + AtlasCols - 1) / AtlasCols;
            int aw = AtlasCols * CellW, ah = atlasRows * CellH;

            atlasTex = new Texture2D(aw, ah, TextureFormat.R8, false, true)
            {
                name = "ASCII_GlyphAtlas", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            var araw = atlasTex.GetRawTextureData<byte>();
            for (int i = 0; i < glyphTotal; i++)
            {
                int src = picked[i];
                int gx = i % AtlasCols, gy = i / AtlasCols;
                for (int py = 0; py < CellH; py++)
                {
                    int dstRow = (gy * CellH + py) * aw + gx * CellW;
                    int srcRow = src * cell + py * CellW;
                    for (int px = 0; px < CellW; px++) araw[dstRow + px] = cov[srcRow + px];
                }
            }
            atlasTex.Apply(false, true);

            descTex = new Texture2D(glyphTotal, 3, TextureFormat.RGBAFloat, false, true)
            {
                name = "ASCII_GlyphDesc", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            var draw = descTex.GetRawTextureData<float>();
            for (int i = 0; i < glyphTotal; i++)
            {
                int src = picked[i];
                for (int k = 0; k < DescN; k++)
                    draw[((k / 4) * glyphTotal + i) * 4 + (k % 4)] = desc[src * DescN + k];
            }
            descTex.Apply(false, true);
        }
        finally
        {
            if (cov.IsCreated) cov.Dispose();
            if (desc.IsCreated) desc.Dispose();
            if (picked.IsCreated) picked.Dispose();
            if (cnt.IsCreated) cnt.Dispose();
        }
    }

    // =================================================================================
    //  3. Realm camera + collision body
    // =================================================================================
    void BuildRealmCamera()
    {
        var go = new GameObject("Realm Camera");
        go.transform.SetParent(transform, false);
        realmCam = go.AddComponent<Camera>();
        realmCam.targetTexture = sampleRT;
        realmCam.enabled = false;
        realmCam.cullingMask = ~(1 << tabletLayer);
        realmCam.allowMSAA = false;
        realmCam.allowHDR = false;
        realmCam.nearClipPlane = 0.05f;
        realmCam.farClipPlane = realmFarClip;
        realmCam.clearFlags = CameraClearFlags.Skybox;
        realmCam.backgroundColor = Color.black;
        realmCam.aspect = TextureAspect;
        realmCam.depth = -100;
    }

    void BuildRealmBody()
    {
        var go = new GameObject("Realm Body");
        go.transform.SetParent(transform, false);
        realmBody = go.AddComponent<CharacterController>();
        realmBody.radius = bodyRadius;
        realmBody.height = bodyRadius * 2.4f;
        realmBody.center = Vector3.zero;
        realmBody.stepOffset = 0f;
        realmBody.slopeLimit = 89f;
        realmBody.skinWidth = Mathf.Min(0.06f, bodyRadius * 0.2f);
        realmBody.minMoveDistance = 0f;
        realmBody.enabled = false;
    }

    void EnableRealmBody()
    {
        realmBody.enabled = false;
        realmBody.transform.position = realmPos;
        realmBody.enabled = true;

        Transform root = null;
        var pcc = mainCam.GetComponentInParent<CharacterController>();
        var prb = mainCam.GetComponentInParent<Rigidbody>();
        if (pcc != null) root = pcc.transform; else if (prb != null) root = prb.transform;
        var ignore = new List<Collider>(mainCam.GetComponentsInParent<Collider>());
        if (root != null) ignore.AddRange(root.GetComponentsInChildren<Collider>());
        foreach (var c in ignore) if (c != null && c != realmBody) Physics.IgnoreCollision(realmBody, c, true);
    }

    void DisableRealmBody() { realmBody.enabled = false; }

    void TeleportRealm(Vector3 p)
    {
        realmPos = p;
        realmVel = Vector3.zero;
        if (realmBody.enabled)
        {
            realmBody.enabled = false;
            realmBody.transform.position = p;
            realmBody.enabled = true;
        }
    }

    void InitRealmFromPlayer()
    {
        realmPos = safePos = playerPos;
        Vector3 e = playerRot.eulerAngles;
        realmYaw = targetYaw = e.y;
        realmPitch = targetPitch = e.x > 180f ? e.x - 360f : e.x;
        realmVel = Vector3.zero;
        realmInitialized = true;

        if (spotsEnabled)
        {
            foreach (var t in FindObjectsByType<Transform>(FindObjectsSortMode.None))
                if (t.name.StartsWith("QuestionSpot"))
                    spots.Add(new Spot { pos = t.position, radius = spotRadius, marker = t, auto = false });
            if (autoSpawnSpots && spots.Count == 0) SpawnAutoSpots(autoSpotCount);
        }
    }

    void PoseRealmCamera()
    {
        Transform t = realmCam.transform;
        if (!realmInitialized)
        {
            t.SetPositionAndRotation(mainCam.transform.position, mainCam.transform.rotation);
            realmCam.fieldOfView = mainCam.fieldOfView;
        }
        else
        {
            t.SetPositionAndRotation(realmPos, Quaternion.Euler(realmPitch, realmYaw, 0f));
            realmCam.fieldOfView = realmFov;
        }
        realmCam.farClipPlane = realmFarClip;
    }

    void UpdateRealm(float dt)
    {
        Vector2 look = Inp.LookDelta() * lookDegPerPixel;
        targetYaw += look.x;
        targetPitch = Mathf.Clamp(targetPitch - look.y, -80f, 80f);
        float lk = 1f - Mathf.Exp(-dt / Mathf.Max(0.001f, realmLookSmoothing));
        realmYaw += (targetYaw - realmYaw) * lk;
        realmPitch += (targetPitch - realmPitch) * lk;

        Vector3 input = Inp.Move3();
        Quaternion yawRot = Quaternion.Euler(0f, realmYaw, 0f);
        Vector3 wish = yawRot * new Vector3(input.x, 0f, input.z) + Vector3.up * input.y;
        if (wish.sqrMagnitude > 1f) wish.Normalize();
        float mk = 1f - Mathf.Exp(-dt / Mathf.Max(0.001f, realmMoveSmoothing));
        realmVel = Vector3.Lerp(realmVel, wish * realmMoveSpeed, mk);

        if (realmBody.enabled)
        {
            float totalDist = realmVel.magnitude * dt;
            int steps = Mathf.Clamp(Mathf.CeilToInt(totalDist / collisionSubstep), 1, 8);
            float subDt = dt / steps;
            Vector3 v = realmVel;

            for (int i = 0; i < steps; i++)
            {
                Vector3 prev = realmBody.transform.position;
                Vector3 desired = v * subDt;
                realmBody.Move(desired);
                Vector3 actual = realmBody.transform.position - prev;

                if ((actual - desired).sqrMagnitude > 0.00001f)
                {
                    Vector3 actualVel = actual / Mathf.Max(0.0001f, subDt);
                    v = Vector3.Lerp(v, actualVel, 0.6f);
                    if ((realmBody.collisionFlags & CollisionFlags.Sides) != 0)
                    {
                        v.x *= 0.6f; v.z *= 0.6f;
                    }
                }
            }
            realmPos = realmBody.transform.position;
            realmVel = v;
        }
        else realmPos += realmVel * dt;
    }

    // =================================================================================
    //  4. Render loop (all GPU)
    // =================================================================================
    void RealmRenderLoop()
    {
        if (renderedLastFrame)
        {
            renderedLastFrame = false;
            RunAsciiPasses();
        }

        bool visible = tabletRoot.gameObject.activeSelf;
        float rate = state == State.Held ? heldRefreshRate : focusedRefreshRate;
        bool due = visible && !broken && (rate <= 0f || Time.unscaledTime >= nextTick);

        realmCam.enabled = due;
        if (due)
        {
            PoseRealmCamera();
            renderedLastFrame = true;
            if (rate > 0f) nextTick = Time.unscaledTime + 1f / rate;
        }
    }

    void RunAsciiPasses()
    {
        if (asciiMat == null || sampleRT == null || asciiTex == null || atlasTex == null || descTex == null) return;
        if (!sampleRT.IsCreated() || !asciiTex.IsCreated()) return;

        bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
        shimmerPhase += Time.unscaledDeltaTime * 2.2f;
        float shimmer = 1f + Mathf.Sin(shimmerPhase) * shimmerAmount;

        RenderTexture prevCell = cellRT[cellCur];
        RenderTexture nextCell = cellRT[cellCur ^ 1];

        asciiMat.SetTexture(ID_Scene, sampleRT);
        asciiMat.SetTexture(ID_Desc, descTex);
        asciiMat.SetTexture(ID_Prev, prevCell);
        asciiMat.SetVector(ID_P0, new Vector4(columns, rows, glyphTotal, glyphHysteresis));
        asciiMat.SetVector(ID_P1, new Vector4(contrast, brightness, invert ? 1f : 0f, temporalSmoothing));
        asciiMat.SetVector(ID_P2, new Vector4(holdError, brightnessMatch, firstAsciiFrame ? 1f : 0f, linear ? 1f : 0f));

        var prevActive = RenderTexture.active;
        Graphics.Blit(Texture2D.blackTexture, nextCell, asciiMat, 0);
        cellCur ^= 1;

        asciiMat.SetTexture(ID_Cell, nextCell);
        asciiMat.SetTexture(ID_Atlas, atlasTex);
        asciiMat.SetVector(ID_R0, new Vector4(columns, rows, AtlasCols, atlasRows));
        asciiMat.SetVector(ID_R1, new Vector4((int)colorMode, shimmer, linear ? 1f : 0f, 0f));
        asciiMat.SetVector(ID_R2, new Vector4(atlasTex.width, atlasTex.height, CellW, CellH));
        Graphics.Blit(Texture2D.blackTexture, asciiTex, asciiMat, 1);
        RenderTexture.active = prevActive;

        firstAsciiFrame = false;
    }

    // =================================================================================
    //  5. Tablet mesh + materials
    // =================================================================================
    static readonly int UnlitColorMapId = Shader.PropertyToID("_UnlitColorMap");

    void BuildTablet()
    {
        float sw = bodySize.x - 2f * bezel;
        float sh = sw / TextureAspect;
        Vector3 size = new Vector3(bodySize.x, sh + 2f * bezel, bodySize.z);

        tabletRoot = new GameObject("ASCII Tablet").transform;
        tabletRoot.gameObject.layer = tabletLayer;
        tabletRoot.SetParent(mainCam.transform, false);

        bodyMesh = BuildBoxMesh(size);
        bodyMat = MakeLitMaterial(new Color(0.06f, 0.06f, 0.07f), 0.85f, 0.55f);
        var body = new GameObject("Body");
        body.layer = tabletLayer;
        body.transform.SetParent(tabletRoot, false);
        body.AddComponent<MeshFilter>().sharedMesh = bodyMesh;
        var br = body.AddComponent<MeshRenderer>();
        br.sharedMaterial = bodyMat;
        br.shadowCastingMode = ShadowCastingMode.Off;

        screenMesh = BuildQuadMesh(sw, sh);
        screenMat = MakeUnlitMaterial(Color.white * screenGain, asciiTex);
        var screen = new GameObject("Screen");
        screen.layer = tabletLayer;
        screen.transform.SetParent(tabletRoot, false);
        screen.transform.localPosition = new Vector3(0f, 0f, -size.z * 0.5f - 0.0004f);
        screen.AddComponent<MeshFilter>().sharedMesh = screenMesh;
        var sr = screen.AddComponent<MeshRenderer>();
        sr.sharedMaterial = screenMat;
        sr.shadowCastingMode = ShadowCastingMode.Off;
        sr.receiveShadows = false;

        // sibernetik vücudun elleri tableti iki yandan tutar (bkz. EsyaModelleri.TabletTutuslari)
        EsyaModelleri.TabletTutuslari(tabletRoot, size);
    }

    // vücut varken tablet kolun erişebileceği yerde, iki elin arasında tutulur
    Vector3 HeldPos => SibernetikVucut.ElleriVar ? EsyaModelleri.TabletPoz : heldLocalPosition;
    Vector3 HeldEuler => SibernetikVucut.ElleriVar ? EsyaModelleri.TabletAci : heldLocalEuler;

    void SetScreenTexture(Texture t)
    {
        if (screenMat == null) return;
        screenMat.SetTexture(UnlitColorMapId, t);
    }

    static Mesh BuildBoxMesh(Vector3 size)
    {
        float hx = size.x * 0.5f, hy = size.y * 0.5f, hz = size.z * 0.5f;
        var v = new Vector3[24]; var n = new Vector3[24]; var uv = new Vector2[24]; var t = new int[36];
        int f = 0;
        void Face(Vector3 bl, Vector3 tl, Vector3 tr, Vector3 br, Vector3 normal)
        {
            int i = f * 4, k = f * 6;
            v[i] = bl; v[i + 1] = tl; v[i + 2] = tr; v[i + 3] = br;
            uv[i] = new Vector2(0, 0); uv[i + 1] = new Vector2(0, 1);
            uv[i + 2] = new Vector2(1, 1); uv[i + 3] = new Vector2(1, 0);
            n[i] = n[i + 1] = n[i + 2] = n[i + 3] = normal;
            t[k] = i; t[k + 1] = i + 1; t[k + 2] = i + 2;
            t[k + 3] = i; t[k + 4] = i + 2; t[k + 5] = i + 3;
            f++;
        }
        Face(new Vector3(-hx, -hy, -hz), new Vector3(-hx, hy, -hz), new Vector3(hx, hy, -hz), new Vector3(hx, -hy, -hz), Vector3.back);
        Face(new Vector3(hx, -hy, hz), new Vector3(hx, hy, hz), new Vector3(-hx, hy, hz), new Vector3(-hx, -hy, hz), Vector3.forward);
        Face(new Vector3(-hx, -hy, hz), new Vector3(-hx, hy, hz), new Vector3(-hx, hy, -hz), new Vector3(-hx, -hy, -hz), Vector3.left);
        Face(new Vector3(hx, -hy, -hz), new Vector3(hx, hy, -hz), new Vector3(hx, hy, hz), new Vector3(hx, -hy, hz), Vector3.right);
        Face(new Vector3(-hx, hy, -hz), new Vector3(-hx, hy, hz), new Vector3(hx, hy, hz), new Vector3(hx, hy, -hz), Vector3.up);
        Face(new Vector3(hx, -hy, -hz), new Vector3(hx, -hy, hz), new Vector3(-hx, -hy, hz), new Vector3(-hx, -hy, -hz), Vector3.down);
        var m = new Mesh { name = "Tablet_Body" };
        m.vertices = v; m.normals = n; m.uv = uv; m.triangles = t;
        m.RecalculateBounds();
        return m;
    }

    static Mesh BuildQuadMesh(float w, float h)
    {
        float hx = w * 0.5f, hy = h * 0.5f;
        var m = new Mesh { name = "Tablet_Screen" };
        m.vertices = new[] { new Vector3(-hx, -hy, 0), new Vector3(-hx, hy, 0), new Vector3(hx, hy, 0), new Vector3(hx, -hy, 0) };
        m.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) };
        m.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back };
        m.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        m.RecalculateBounds();
        return m;
    }

    Material MakeLitMaterial(Color color, float metallic, float smoothness)
    {
        var m = new Material(Shader.Find("HDRP/Lit")) { name = "Tablet_Body_Mat" };
        m.SetColor("_BaseColor", color);
        m.SetFloat("_Metallic", metallic);
        m.SetFloat("_Smoothness", smoothness);
        return m;
    }

    Material MakeUnlitMaterial(Color color, Texture tex)
    {
        var m = new Material(Shader.Find("HDRP/Unlit")) { name = "Unlit_Mat" };
        if (tex != null) m.SetTexture(UnlitColorMapId, tex);
        m.SetColor("_UnlitColor", color);
        return m;
    }

    // =================================================================================
    //  6. Player freeze  (scripts off + RB kinematic; CharacterController stays ENABLED
    //     so nothing ever calls Move() on an inactive controller)
    // =================================================================================
    static bool IsEngineBehaviour(System.Type t)
    {
        string ns = t.Namespace;
        if (string.IsNullOrEmpty(ns)) return false;
        return ns.StartsWith("Unity") || ns.StartsWith("Cinemachine") || ns.StartsWith("TMPro") || ns.StartsWith("Kinemation");
    }

    void FreezePlayer()
    {
        if (!freezePlayerDuringRealm || playerFrozen) return;

        Transform root = playerRootOverride;
        if (root == null)
        {
            var cc = mainCam.GetComponentInParent<CharacterController>();
            if (cc != null) root = cc.transform;
        }
        if (root == null)
        {
            var rb = mainCam.GetComponentInParent<Rigidbody>();
            if (rb != null) root = rb.transform;
        }
        if (root == null) return;

        frozenBehaviours.Clear();
        foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(false))
        {
            if (mb == null || mb == this || !mb.enabled) continue;
            if (mb is AsciiTablet) continue;
            if (IsEngineBehaviour(mb.GetType())) continue;
            mb.enabled = false;
            frozenBehaviours.Add(mb);
        }

        playerRB = root.GetComponent<Rigidbody>();
        if (playerRB != null)
        {
            playerRBWasKinematic = playerRB.isKinematic;
            playerRB.isKinematic = true;
        }
        playerFrozen = true;
    }

    void UnfreezePlayer()
    {
        if (!playerFrozen) return;
        foreach (var b in frozenBehaviours) if (b != null) b.enabled = true;
        frozenBehaviours.Clear();
        if (playerRB != null) playerRB.isKinematic = playerRBWasKinematic;
        playerRB = null;
        playerFrozen = false;
    }

    // =================================================================================
    //  7. Tablet animation, pose, transition
    // =================================================================================
    void UpdateTabletAnimation(float dt)
    {
        if (state != State.Held) return;
        if (!tabletRoot.gameObject.activeSelf && !tabletTargetVisible && tabletVisT <= 0.0001f) return;

        float target = tabletTargetVisible ? 1f : 0f;

        if (tabletTargetVisible && !tabletRoot.gameObject.activeSelf)
            tabletRoot.gameObject.SetActive(true);

        if (Mathf.Abs(tabletVisT - target) > 0.0001f)
            tabletVisT = Mathf.MoveTowards(tabletVisT, target, dt * Mathf.Max(0.01f, tabletAnimSpeed));

        if (tabletVisT <= 0.0001f && !tabletTargetVisible && tabletRoot.gameObject.activeSelf)
            tabletRoot.gameObject.SetActive(false);
    }

    void ApplyHeldPose(float time)
    {
        Vector3 sway = new Vector3(Mathf.Sin(time * 1.3f), Mathf.Sin(time * 1.7f + 1f), 0f) * swayAmount;

        float e = Ease(Mathf.Clamp01(tabletVisT));
        float hidden = 1f - e;
        Vector3 he = HeldEuler;
        Vector3 pos = HeldPos + sway + stowLocalOffset * hidden;
        Quaternion rot = Quaternion.Euler(
            he.x + stowPitchDelta * hidden,
            he.y,
            he.z
        );

        tabletRoot.localPosition = pos;
        tabletRoot.localRotation = rot;
        // eller tableti tutar; çıkarıp kaldırırken eller de onunla gelir/gider
        if (tabletVisT > 0.001f) EsyaTutus.Tut(tabletRoot, 1f, EsyaTutus.OncelikTablet);
    }

    void BeginFocus()
    {
        var ct = mainCam.transform;
        playerPos = ct.position; playerRot = ct.rotation; playerFov = mainCam.fieldOfView;

        if (!realmInitialized) InitRealmFromPlayer();
        FreezePlayer();
        EnableRealmBody();

        tabletRoot.SetParent(null, true);
        focusTabletPos = tabletRoot.position;
        focusTabletRot = tabletRoot.rotation;
        focusCamRot = focusTabletRot;
        focusCamPos = focusTabletPos - focusTabletRot * Vector3.forward * focusDistance;

        overlayAlpha = 0f;
        closing = false;
        transT = 0f;
        state = State.ToFocus;
        OverrideFps(true);
        FocusChanged?.Invoke(true);
    }

    void StepFullscreen()
    {
        float target = closing ? 0f : 1f;
        overlayAlpha = Mathf.MoveTowards(overlayAlpha, target,
                                         Time.unscaledDeltaTime / Mathf.Max(0.01f, fullscreenFadeTime));
        asciiTex.filterMode = (pixelPerfect && overlayAlpha > 0.5f) ? FilterMode.Point : FilterMode.Bilinear;

        if (closing && overlayAlpha <= 0f)
        {
            closing = false;
            transT = 0f;
            state = State.ToHeld;
        }
    }

    void BeginClose() { closing = true; realmVel = Vector3.zero; }

    void StepTransition()
    {
        transT = Mathf.Clamp01(transT + Time.unscaledDeltaTime / Mathf.Max(0.01f, transitionDuration));
        float s = Ease(transT);
        var ct = mainCam.transform;

        if (state == State.ToFocus)
        {
            ct.SetPositionAndRotation(Vector3.Lerp(playerPos, focusCamPos, s),
                                      Quaternion.Slerp(playerRot, focusCamRot, s));
            mainCam.fieldOfView = Mathf.Lerp(playerFov, focusFov, s);
            if (transT >= 1f) state = State.Focused;
        }
        else
        {
            ct.SetPositionAndRotation(Vector3.Lerp(focusCamPos, playerPos, s),
                                      Quaternion.Slerp(focusCamRot, playerRot, s));
            mainCam.fieldOfView = Mathf.Lerp(focusFov, playerFov, s);

            Vector3 heldPos = ct.TransformPoint(HeldPos);
            Quaternion heldRot = ct.rotation * Quaternion.Euler(HeldEuler);
            tabletRoot.SetPositionAndRotation(Vector3.Lerp(focusTabletPos, heldPos, s),
                                              Quaternion.Slerp(focusTabletRot, heldRot, s));

            if (transT >= 1f)
            {
                mainCam.fieldOfView = playerFov;
                tabletRoot.SetParent(ct, false);
                tabletVisT = 1f;
                tabletTargetVisible = true;
                ApplyHeldPose(Time.time);
                asciiTex.filterMode = FilterMode.Bilinear;
                DisableRealmBody();
                UnfreezePlayer();
                state = State.Held;
                OverrideFps(false);
                FocusChanged?.Invoke(false);
            }
        }
    }

    static float Ease(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

    void ApplyCursor(bool locked)
    {
        if (cursorApplied && cursorLocked == locked) return;
        if (!cursorApplied) { savedLock = Cursor.lockState; savedVisible = Cursor.visible; cursorApplied = true; }
        cursorLocked = locked;
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }

    void RestoreCursor()
    {
        if (!cursorApplied) return;
        Cursor.lockState = savedLock;
        Cursor.visible = savedVisible;
        cursorApplied = false;
        cursorLocked = false;
    }

    void OverrideFps(bool on)
    {
        if (!uncapFramerateInRealm) return;
        if (on && !fpsOverridden)
        {
            prevVSync = QualitySettings.vSyncCount;
            prevTargetFps = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            fpsOverridden = true;
        }
        else if (!on && fpsOverridden)
        {
            QualitySettings.vSyncCount = prevVSync;
            Application.targetFrameRate = prevTargetFps;
            fpsOverridden = false;
        }
    }

    // =================================================================================
    //  8. Spots
    // =================================================================================
    void SpawnAutoSpots(int count)
    {
        if (!spotsEnabled || count <= 0) return;
        if (ringMesh == null) { ringMesh = BuildAnnulus(spotRadius * 0.82f, spotRadius, 48); beamMesh = BuildTube(0.22f, 8f, 20); }
        if (markerMat == null) markerMat = MakeUnlitMaterial(new Color(1f, 0.92f, 0.45f) * 3f, null);

        int made = 0, attempts = 0;
        while (made < count && attempts < 600)
        {
            attempts++;
            float ang = Random.value * Mathf.PI * 2f;
            float dist = Random.Range(8f, 24f);
            Vector3 p = realmPos + new Vector3(Mathf.Cos(ang), 0f, Mathf.Sin(ang)) * dist;

            if ((p - realmPos).sqrMagnitude < spotRadius * spotRadius * 6f) continue;
            if (Physics.CheckSphere(p, spotRadius * 0.5f)) continue;
            if (Physics.Linecast(realmPos, p)) continue;
            bool tooClose = false;
            foreach (var s in spots) if (!s.solved && (s.pos - p).sqrMagnitude < 49f) { tooClose = true; break; }
            if (tooClose) continue;

            spots.Add(new Spot { pos = p, radius = spotRadius, auto = true, marker = BuildMarker(p), phase = Random.value * 6.28f });
            made++;
        }
    }

    Transform BuildMarker(Vector3 pos)
    {
        var root = new GameObject("Realm Node").transform;
        root.position = pos;
        root.gameObject.layer = markerLayer;

        float floorY = -1.6f;
        if (Physics.Raycast(pos, Vector3.down, out RaycastHit hit, 30f)) floorY = hit.point.y - pos.y + 0.03f;

        void Part(string name, Mesh mesh)
        {
            var g = new GameObject(name);
            g.layer = markerLayer;
            g.transform.SetParent(root, false);
            g.transform.localPosition = new Vector3(0f, floorY, 0f);
            g.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = g.AddComponent<MeshRenderer>();
            r.sharedMaterial = markerMat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
        }
        Part("Ring", ringMesh);
        Part("Beam", beamMesh);
        return root;
    }

    static Mesh BuildAnnulus(float r0, float r1, int seg)
    {
        var v = new Vector3[(seg + 1) * 2];
        var tris = new List<int>();
        for (int i = 0; i <= seg; i++)
        {
            float a = i / (float)seg * Mathf.PI * 2f;
            float c = Mathf.Cos(a), s = Mathf.Sin(a);
            v[i * 2] = new Vector3(c * r0, 0f, s * r0);
            v[i * 2 + 1] = new Vector3(c * r1, 0f, s * r1);
        }
        for (int i = 0; i < seg; i++)
        {
            int a = i * 2, b = i * 2 + 1, c = i * 2 + 2, d = i * 2 + 3;
            tris.AddRange(new[] { a, b, d, a, d, c });
            tris.AddRange(new[] { a, d, b, a, c, d });
        }
        var m = new Mesh { name = "Node_Ring", vertices = v, triangles = tris.ToArray() };
        m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }

    static Mesh BuildTube(float radius, float height, int seg)
    {
        var v = new Vector3[(seg + 1) * 2];
        var tris = new List<int>();
        for (int i = 0; i <= seg; i++)
        {
            float a = i / (float)seg * Mathf.PI * 2f;
            float c = Mathf.Cos(a) * radius, s = Mathf.Sin(a) * radius;
            v[i * 2] = new Vector3(c, 0f, s);
            v[i * 2 + 1] = new Vector3(c, height, s);
        }
        for (int i = 0; i < seg; i++)
        {
            int b0 = i * 2, t0 = i * 2 + 1, b1 = i * 2 + 2, t1 = i * 2 + 3;
            tris.AddRange(new[] { b0, t0, t1, b0, t1, b1 });
            tris.AddRange(new[] { b0, t1, t0, b0, b1, t1 });
        }
        var m = new Mesh { name = "Node_Beam", vertices = v, triangles = tris.ToArray() };
        m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }

    void PulseMarkers(float now)
    {
        foreach (var s in spots)
        {
            if (!s.auto || s.solved || s.marker == null) continue;
            float k = 1f + 0.08f * Mathf.Sin(now * 2.2f + s.phase);
            s.marker.localScale = new Vector3(k, 1f, k);
            var ring = s.marker.Find("Ring");
            if (ring != null) ring.localRotation = Quaternion.Euler(0f, now * 22f, 0f);
        }
    }

    void CheckSpots()
    {
        if (!spotsEnabled) return;
        bool anyInside = false;
        foreach (var s in spots)
        {
            if (s.solved) continue;
            bool inside = (realmPos - s.pos).sqrMagnitude <= s.radius * s.radius;
            if (inside) anyInside = true;
            if (inside && !s.inside) { s.inside = true; StartQuestion(s, null); return; }   // FIX: pass the spot
            if (!inside) s.inside = false;
        }
        if (!anyInside && Time.unscaledTime >= nextSafeTime)
        {
            safePos = realmPos;
            nextSafeTime = Time.unscaledTime + 0.25f;
        }
    }

    // =================================================================================
    //  9. Triggers
    // =================================================================================
    void CheckTriggers()
    {
        if (s_triggers.Count == 0) return;
        float r = bodyRadius + 0.05f;
        int n = Physics.OverlapSphereNonAlloc(realmPos, r, s_overlapBuffer, ~0, QueryTriggerInteraction.Collide);
        if (n == 0) return;

        for (int i = 0; i < n; i++)
        {
            var col = s_overlapBuffer[i];
            if (col == null) continue;
            var trig = col.GetComponentInParent<AsciiTablet>();
            if (trig == null || trig == this) continue;
            if (!trig.IsTriggerMode || trig.TriggerConsumed) continue;
            if (Time.unscaledTime < trig.nextAllowedTime) continue;
            StartQuestion(null, trig);
            return;
        }
    }

    float nextAllowedTime;

    void ConsumeTrigger(AsciiTablet trig)
    {
        if (trig == null) return;
        trig.TriggerConsumed = true;
        trig.onSolved?.Invoke();
        if (trig.dissolveTargets != null && trig.dissolveTargets.Length > 0 && trig.isActiveAndEnabled)
            trig.StartCoroutine(trig.DissolveRoutine());
    }

    IEnumerator DissolveRoutine()
    {
        var list = new List<Transform>();
        foreach (var t in dissolveTargets) if (t != null) list.Add(t);
        int n = list.Count;
        if (n == 0) yield break;

        if (dissolveDelay > 0f) yield return new WaitForSecondsRealtime(dissolveDelay);

        var p0 = new Vector3[n]; var s0 = new Vector3[n]; var hh = new float[n]; var rs = new Renderer[n][];
        for (int i = 0; i < n; i++)
        {
            if (disableCollidersFirst) foreach (var c in list[i].GetComponentsInChildren<Collider>()) c.enabled = false;
            p0[i] = list[i].position; s0[i] = list[i].localScale;
            rs[i] = list[i].GetComponentsInChildren<Renderer>();
            Bounds b = rs[i].Length > 0 ? rs[i][0].bounds : new Bounds(p0[i], Vector3.one);
            foreach (var r in rs[i]) b.Encapsulate(r.bounds);
            hh[i] = Mathf.Max(0.1f, b.size.y);
        }

        var mpb = new MaterialPropertyBlock();
        float dur = Mathf.Max(0.01f, dissolveDuration);
        if (dissolveMode != DissolveMode.Instant)
        {
            for (float e = 0f; e < dur; e += Time.unscaledDeltaTime)
            {
                float k = Mathf.SmoothStep(0f, 1f, e / dur);
                ApplyDissolve(list, p0, s0, hh, rs, k, mpb);
                yield return null;
            }
        }
        ApplyDissolve(list, p0, s0, hh, rs, 1f, mpb);

        foreach (var t in list)
        {
            if (t == null) continue;
            if (destroyWhenDone) Destroy(t.gameObject);
            else if (deactivateWhenDone) t.gameObject.SetActive(false);
        }
    }

    void ApplyDissolve(List<Transform> ts, Vector3[] p0, Vector3[] s0, float[] hh, Renderer[][] rs, float k, MaterialPropertyBlock mpb)
    {
        for (int i = 0; i < ts.Count; i++)
        {
            var t = ts[i]; if (t == null) continue;
            switch (dissolveMode)
            {
                case DissolveMode.Shrink: t.localScale = Vector3.Lerp(s0[i], Vector3.zero, k); break;
                case DissolveMode.Sink: t.position = p0[i] + Vector3.down * hh[i] * k; break;
                case DissolveMode.Slide: t.position = p0[i] + slideOffset * k; break;
                case DissolveMode.ShaderProperty:
                    foreach (var r in rs[i])
                    {
                        if (r == null) continue;
                        r.GetPropertyBlock(mpb);
                        mpb.SetFloat(dissolveShaderProperty, k);
                        r.SetPropertyBlock(mpb);
                    }
                    break;
                default: t.localScale = Vector3.zero; break;
            }
        }
    }

    int UnsolvedCount() { int n = 0; foreach (var s in spots) if (!s.solved) n++; return n; }

    float NearestSpotDistance()
    {
        float best = -1f;
        foreach (var s in spots)
        {
            if (s.solved) continue;
            float d = Vector3.Distance(realmPos, s.pos);
            if (best < 0f || d < best) best = d;
        }
        return best;
    }

    // =================================================================================
    //  10. Questions
    // =================================================================================
    static QuestionData Q(string text, int correct, params string[] options)
        => new QuestionData { text = text, options = options, correctIndex = correct };

    void BuildQuestionBank()
    {
        bank = new List<QuestionData>();
        if (useBuiltInQuestions) bank.AddRange(new[]
        {
            Q("Altıgenin kaç kenarı vardır?", 1, "5", "6", "7", "8"),
            Q("Altının kimyasal sembolü nedir?", 0, "Au", "Ag", "Fe", "Gd"),
            Q("Kızıl Gezegen olarak bilinen gezegen hangisidir?", 2, "Venüs", "Jüpiter", "Mars", "Merkür"),
            Q("İkilik tabandaki 1011 sayısı onluk tabanda kaçtır?", 3, "9", "10", "12", "11"),
            Q("İlk giren ilk çıkar (FIFO) çalışan veri yapısı hangisidir?", 0, "Kuyruk (Queue)", "Yığın (Stack)", "Ağaç", "Heap"),
            Q("144'ün karekökü kaçtır?", 2, "11", "14", "12", "13"),
            Q("Ağzım yok ama konuşurum, kulağım yok ama duyarım. Neyim?", 1, "Gölge", "Yankı", "Rüzgâr", "Hayalet"),
            Q("Tuşları var ama kilit açamaz. Nedir?", 3, "Harita", "Saat", "Kapı", "Piyano"),
            Q("Bir bayt kaç bit eder?", 2, "4", "6", "8", "16"),
            Q("Bitkiler fotosentez için hangi gazı alır?", 1, "Oksijen", "Karbondioksit", "Azot", "Hidrojen"),
            Q("7'den sonra gelen ilk asal sayı hangisidir?", 2, "9", "10", "11", "13"),
            Q("Unity'de her karede bir kez çalışan fonksiyon hangisidir?", 0, "Update", "Awake", "Start", "OnDestroy"),
            Q("2'nin 10. kuvveti kaçtır?", 3, "512", "1000", "2048", "1024"),
            Q("Dünya'nın en büyük okyanusu hangisidir?", 1, "Atlas", "Pasifik", "Hint", "Arktik"),
            Q("CPU kısaltması neyi ifade eder?", 0, "Merkezi İşlem Birimi", "Çekirdek Güç Birimi", "Merkezi Program Aracı", "Bilgisayar Ana Birimi"),
            Q("ASCII, \"American Standard Code for ...\" ifadesinin kısaltmasıdır. Boşluğu doldurun.", 2, "Information Exchange", "Internet Interface", "Information Interchange", "Integrated Interaction"),
            Q("Türkiye'nin başkenti neresidir?", 1, "İstanbul", "Ankara", "İzmir", "Bursa"),
            Q("Bir üçgenin iç açıları toplamı kaç derecedir?", 0, "180", "90", "270", "360"),
            Q("Sıradaki harf hangisi? O, Ş, M, N, M, H, T, A, ...", 0, "E", "K", "A", "O"),
            Q("1 kg pamuk mu, 1 kg demir mi daha ağırdır?", 2, "Demir", "Pamuk", "İkisi de aynı", "Yerçekimine bağlı"),
        });

        if (customQuestions != null)
            foreach (var c in customQuestions)
                if (c != null && c.options != null && c.options.Length >= 2 && !string.IsNullOrEmpty(c.text))
                    bank.Add(c);
    }

    QuestionData NextQuestion()
    {
        if (bank.Count == 0 || Random.value < mathQuestionChance) return MakeMathQuestion();
        if (bag.Count == 0)
        {
            for (int i = 0; i < bank.Count; i++) bag.Add(i);
            for (int i = bag.Count - 1; i > 0; i--) { int j = Random.Range(0, i + 1); (bag[i], bag[j]) = (bag[j], bag[i]); }
        }
        int idx = bag[bag.Count - 1];
        bag.RemoveAt(bag.Count - 1);
        return bank[idx];
    }

    QuestionData MakeMathQuestion()
    {
        int type = Random.Range(0, 3);
        string text; int ans; int spread;
        if (type == 0)
        {
            int a = Random.Range(6, 16), b = Random.Range(3, 10), c = Random.Range(2, 30);
            text = a + " x " + b + " + " + c + " = ?"; ans = a * b + c; spread = 10;
        }
        else if (type == 1)
        {
            int s = Random.Range(2, 15), st = Random.Range(3, 9);
            text = ui.mathNext + "   " + s + ", " + (s + st) + ", " + (s + 2 * st) + ", " + (s + 3 * st) + ", ...";
            ans = s + 4 * st; spread = st;
        }
        else
        {
            int s = Random.Range(1, 4), r = Random.Range(2, 4);
            text = ui.mathNext + "   " + s + ", " + s * r + ", " + s * r * r + ", " + s * r * r * r + ", ...";
            ans = s * r * r * r * r; spread = Mathf.Max(2, ans / 5);
        }

        var wrong = new List<int>();
        int guard = 0;
        while (wrong.Count < 3 && guard++ < 50)
        {
            int w = ans + Random.Range(1, 4) * spread / 2 * (Random.value < 0.5f ? -1 : 1) + Random.Range(-1, 2);
            if (w > 0 && w != ans && !wrong.Contains(w)) wrong.Add(w);
        }
        for (int i = 0; wrong.Count < 3; i++) if (!wrong.Contains(ans + i + 1)) wrong.Add(ans + i + 1);

        var opts = new[] { ans.ToString(), wrong[0].ToString(), wrong[1].ToString(), wrong[2].ToString() };
        return new QuestionData { text = text, options = opts, correctIndex = 0 };
    }

    QuestionData PickTriggerQuestion(AsciiTablet trig)
    {
        if (trig != null && trig.triggerQuestions != null && trig.triggerQuestions.Length > 0)
        {
            var tq = trig.triggerQuestions[Random.Range(0, trig.triggerQuestions.Length)];
            if (tq != null && tq.options != null && tq.options.Length >= 2 && !string.IsNullOrEmpty(tq.text))
                return tq;
        }
        return NextQuestion();
    }

    void StartQuestion(Spot spot, AsciiTablet trig)
    {
        activeSpot = spot;
        activeTrigger = trig;

        QuestionData q = (trig != null) ? PickTriggerQuestion(trig) : NextQuestion();
        int n = Mathf.Min(q.options.Length, 6);

        var perm = new int[n];
        for (int i = 0; i < n; i++) perm[i] = i;
        for (int i = n - 1; i > 0; i--) { int j = Random.Range(0, i + 1); (perm[i], perm[j]) = (perm[j], perm[i]); }

        qText = q.text;
        qOpts = new string[n];
        qDisabled = new bool[n];
        qCorrect = 0;
        for (int i = 0; i < n; i++)
        {
            qOpts[i] = q.options[perm[i]];
            if (perm[i] == q.correctIndex) qCorrect = i;
        }

        attemptsLeft = Mathf.Min((trig != null && trig.triggerAttempts > 0) ? trig.triggerAttempts : attemptsPerQuestion, n - 1);
        qDuration = Mathf.Max(3f, (trig != null && trig.triggerTimeLimit > 0f) ? trig.triggerTimeLimit : questionTimeLimit);
        qEnd = Time.unscaledTime + qDuration;
        questionActive = true;
        realmVel = Vector3.zero;
        ApplyCursor(false);
        PlaySfx(0);
    }

    void SubmitAnswer(int i)
    {
        if (!questionActive || i < 0 || i >= qOpts.Length || qDisabled[i]) return;

        if (i == qCorrect)
        {
            questionActive = false;
            if (activeSpot != null)
            {
                activeSpot.solved = true;
                if (activeSpot.auto && activeSpot.marker != null) activeSpot.marker.gameObject.SetActive(false);
                if (activeSpot.auto) SpawnAutoSpots(1);
            }
            if (activeTrigger != null) ConsumeTrigger(activeTrigger);
            activeTrigger = null;
            ShowToast(ui.accessGranted);
            PlaySfx(1);
            return;
        }

        qDisabled[i] = true;
        attemptsLeft--;
        wrongShakeEnd = Time.unscaledTime + 0.5f;
        PlaySfx(2);
        if (attemptsLeft <= 0) FailQuestion(ui.reasonWrong);
    }

    void FailQuestion(string reason)
    {
        questionActive = false;
        var trig = activeTrigger;
        activeTrigger = null;
        if (trig != null)
        {
            trig.nextAllowedTime = Time.unscaledTime + trig.retryCooldown;
            trig.onFailed?.Invoke();
            if (!trig.failBreaksTablet) { ShowToast(ui.accessDenied); PlaySfx(2); return; }
        }
        BreakTablet(reason);
    }

    void ShowToast(string t) { toast = t; toastEnd = Time.unscaledTime + 2.2f; }

    // =================================================================================
    //  11. Broken tablet
    // =================================================================================
    void BuildBrokenTexture()
    {
        brokenTex = new Texture2D(BrokenW, BrokenH, TextureFormat.RGBA32, false, false)
        {
            name = "ASCII_BrokenTex", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
        };
        crackMask = new byte[BrokenW * BrokenH];
        var px = brokenTex.GetRawTextureData<Color32>();
        for (int i = 0; i < px.Length; i++) px[i] = new Color32(0, 0, 0, 255);
        brokenTex.Apply(false);
    }

    uint NextRand()
    {
        noiseState ^= noiseState << 13; noiseState ^= noiseState >> 17; noiseState ^= noiseState << 5;
        return noiseState;
    }

    void BreakTablet(string reason)
    {
        broken = true;
        brokenReason = reason;
        brokenStart = Time.unscaledTime;
        brokenEnd = brokenStart + Mathf.Max(1f, brokenDuration);
        realmVel = Vector3.zero;
        GenerateCracks();
        UpdateBrokenTex();
        nextBrokenTex = Time.unscaledTime + 0.06f;
        SetScreenTexture(brokenTex);
        PlaySfx(3);
    }

    void RepairTablet()
    {
        broken = false;
        SetScreenTexture(asciiTex);
        TeleportRealm(safePos);
        foreach (var s in spots) s.inside = false;
        nextTick = 0f;
        firstAsciiFrame = true;
        ShowToast(ui.linkRestored);
        PlaySfx(4);
    }

    void Plot(int x, int y, byte v)
    {
        if (x < 0 || y < 0 || x >= BrokenW || y >= BrokenH) return;
        int i = y * BrokenW + x;
        if (crackMask[i] < v) crackMask[i] = v;
    }

    void CrackLine(float x0, float y0, float x1, float y1)
    {
        int n = (int)Mathf.Max(Mathf.Abs(x1 - x0), Mathf.Abs(y1 - y0)) + 1;
        for (int i = 0; i <= n; i++)
        {
            float t = i / (float)n;
            int x = (int)Mathf.Lerp(x0, x1, t), y = (int)Mathf.Lerp(y0, y1, t);
            Plot(x, y, 255); Plot(x + 1, y, 130); Plot(x, y + 1, 130);
        }
    }

    void GenerateCracks()
    {
        System.Array.Clear(crackMask, 0, crackMask.Length);
        int impacts = Random.Range(2, 4);
        for (int imp = 0; imp < impacts; imp++)
        {
            float cx = Random.Range(BrokenW * 0.2f, BrokenW * 0.8f);
            float cy = Random.Range(BrokenH * 0.2f, BrokenH * 0.8f);
            int branches = Random.Range(6, 10);
            for (int b = 0; b < branches; b++)
            {
                float ang = b / (float)branches * Mathf.PI * 2f + Random.Range(-0.3f, 0.3f);
                float x = cx, y = cy;
                int segs = Random.Range(8, 18);
                for (int s = 0; s < segs; s++)
                {
                    ang += Random.Range(-0.4f, 0.4f);
                    float step = Random.Range(4f, 12f);
                    float nx = x + Mathf.Cos(ang) * step, ny = y + Mathf.Sin(ang) * step;
                    CrackLine(x, y, nx, ny);
                    if (Random.value < 0.3f)
                    {
                        float a2 = ang + Random.Range(0.6f, 1.2f) * (Random.value < 0.5f ? -1f : 1f);
                        float bx = nx, by = ny;
                        int kk = Random.Range(3, 7);
                        for (int k = 0; k < kk; k++)
                        {
                            a2 += Random.Range(-0.4f, 0.4f);
                            float st = Random.Range(3f, 8f);
                            CrackLine(bx, by, bx + Mathf.Cos(a2) * st, by + Mathf.Sin(a2) * st);
                            bx += Mathf.Cos(a2) * st; by += Mathf.Sin(a2) * st;
                        }
                    }
                    x = nx; y = ny;
                }
            }
        }
    }

    void UpdateBrokenTex()
    {
        var px = brokenTex.GetRawTextureData<Color32>();
        int bar = (int)((Time.unscaledTime * 60f) % BrokenH);
        for (int y = 0; y < BrokenH; y++)
        for (int x = 0; x < BrokenW; x++)
        {
            int i = y * BrokenW + x;
            byte v = (byte)((NextRand() & 0xFF) * 0.35f);
            if ((y & 3) == 0) v = (byte)(v * 0.5f);
            if (Mathf.Abs(y - bar) < 2) v = (byte)Mathf.Min(255, v + 70);
            Color32 c = new Color32(v, v, (byte)Mathf.Min(255, v + 10), 255);
            byte m = crackMask[i];
            if (m > 0) c = m > 200 ? new Color32(235, 255, 255, 255) : new Color32(90, 200, 200, 255);
            px[i] = c;
        }
        brokenTex.Apply(false);
    }

    // =================================================================================
    //  12. Audio
    // =================================================================================
    void BuildAudio()
    {
        var go = new GameObject("ASCII Sfx");
        go.transform.SetParent(transform, false);
        sfxSource = go.AddComponent<AudioSource>();
        sfxSource.playOnAwake = false;
        sfxSource.spatialBlend = 0f;
        sfxSource.volume = 0.5f;

        sfxClips = new AudioClip[7];
        sfxClips[0] = MakeTone("q_appear", 880f, 660f, 0.14f, 0.35f);
        sfxClips[1] = MakeTone("q_correct", 660f, 1320f, 0.28f, 0.5f);
        sfxClips[2] = MakeTone("q_wrong", 240f, 120f, 0.32f, 0.5f);
        sfxClips[3] = MakeTone("q_break", 110f, 40f, 0.9f, 0.7f);
        sfxClips[4] = MakeTone("q_repair", 440f, 880f, 0.42f, 0.5f);
        sfxClips[5] = MakeTone("pull_out", 380f, 700f, 0.16f, 0.30f);
        sfxClips[6] = MakeTone("put_away", 700f, 380f, 0.16f, 0.30f);
    }

    static AudioClip MakeTone(string name, float f0, float f1, float dur, float vol)
    {
        const int sr = 44100;
        int n = Mathf.Max(1, (int)(sr * dur));
        var data = new float[n];
        float phase = 0f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)n;
            float f = Mathf.Lerp(f0, f1, t);
            phase += 2f * Mathf.PI * f / sr;
            float env = t < 0.06f ? t / 0.06f : Mathf.Exp(-(t - 0.06f) * 5.5f);
            data[i] = Mathf.Sin(phase) * env * vol;
        }
        var c = AudioClip.Create(name, n, 1, sr, false);
        c.SetData(data, 0);
        return c;
    }

    void PlaySfx(int idx)
    {
        if (sfxSource == null || sfxClips == null || idx < 0 || idx >= sfxClips.Length) return;
        if (sfxClips[idx] != null) sfxSource.PlayOneShot(sfxClips[idx]);
    }

    // =================================================================================
    //  13. IMGUI
    // =================================================================================
    static float Hash01(int n)
    {
        float s = Mathf.Sin(n * 12.9898f) * 43758.5453f;
        return s - Mathf.Floor(s);
    }

    static Texture2D MakeTex(Color c)
    {
        var t = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
        t.SetPixel(0, 0, c);
        t.Apply();
        return t;
    }

    void EnsureStyles()
    {
        if (hudStyle != null) return;
        texPanel = MakeTex(new Color(0.02f, 0.06f, 0.03f, 1f));
        texGreen = MakeTex(new Color(0.3f, 1f, 0.45f, 1f));
        texGreenDim = MakeTex(new Color(0.12f, 0.5f, 0.22f, 1f));
        texBtn = MakeTex(new Color(0.04f, 0.14f, 0.07f, 1f));
        texBtnHover = MakeTex(new Color(0.08f, 0.30f, 0.14f, 1f));
        texBtnOff = MakeTex(new Color(0.10f, 0.05f, 0.05f, 1f));

        hudStyle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold };
        hudStyle.normal.textColor = new Color(0.45f, 1f, 0.6f);

        qStyle = new GUIStyle(hudStyle) { wordWrap = true, alignment = TextAnchor.UpperLeft };
        qStyle.normal.textColor = new Color(0.85f, 1f, 0.9f);

        centerStyle = new GUIStyle(hudStyle) { alignment = TextAnchor.MiddleCenter, wordWrap = true };
        leftStyle = new GUIStyle(hudStyle) { alignment = TextAnchor.MiddleLeft };
        rightStyle = new GUIStyle(hudStyle) { alignment = TextAnchor.MiddleRight };

        btnStyle = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold };
        btnStyle.padding = new RectOffset(18, 8, 4, 4);
        btnStyle.border = new RectOffset(0, 0, 0, 0);
        btnStyle.normal.background = texBtn;   btnStyle.normal.textColor = new Color(0.6f, 1f, 0.7f);
        btnStyle.hover.background = texBtnHover; btnStyle.hover.textColor = Color.white;
        btnStyle.active.background = texBtnHover; btnStyle.active.textColor = Color.white;
        btnStyle.focused.background = texBtn;  btnStyle.focused.textColor = new Color(0.6f, 1f, 0.7f);
        btnStyle.onNormal.background = texBtn; btnStyle.onHover.background = texBtnHover;
    }

    void OnGUI()
    {
        if (failed || overlayAlpha <= 0.002f || asciiTex == null) return;
        EnsureStyles();
        bool repaint = Event.current.type == EventType.Repaint;

        if (repaint) DrawFullscreenAscii();

        if (overlayAlpha > 0.99f)
        {
            if (repaint && showHud && !broken && !questionActive) DrawHud();
            if (repaint && broken) DrawBrokenText();
            if (questionActive) DrawQuestion();
            if (repaint && Time.unscaledTime < toastEnd) DrawToast();
        }
    }

    void DrawFullscreenAscii()
    {
        var screen = new Rect(0, 0, Screen.width, Screen.height);
        Rect dst = pixelPerfect
            ? new Rect((Screen.width - asciiTex.width) * 0.5f, (Screen.height - asciiTex.height) * 0.5f, asciiTex.width, asciiTex.height)
            : screen;

        Color old = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, overlayAlpha);
        GUI.DrawTexture(screen, Texture2D.blackTexture);

        if (!broken)
        {
            GUI.DrawTexture(dst, asciiTex, ScaleMode.StretchToFill, true);
        }
        else
        {
            GUI.color = new Color(0.55f, 0.75f, 0.6f, overlayAlpha);
            const int slices = 22;
            int seed = (int)(Time.unscaledTime * 14f);
            float vh = 1f / slices;
            for (int i = 0; i < slices; i++)
            {
                float shift = Hash01(seed * 31 + i) > 0.72f ? (Hash01(seed * 17 + i) - 0.5f) * 0.20f : 0f;
                var r = new Rect(dst.x, dst.y + i * dst.height / slices, dst.width, dst.height / slices + 1f);
                GUI.DrawTextureWithTexCoords(r, asciiTex, new Rect(shift, 1f - (i + 1) * vh, 1f, vh));
            }
            GUI.color = new Color(1f, 1f, 1f, 0.8f * overlayAlpha);
            GUI.DrawTexture(screen, brokenTex, ScaleMode.StretchToFill, true);

            float pulse = 0.12f + 0.09f * Mathf.Sin(Time.unscaledTime * 9f);
            GUI.color = new Color(1f, 0.12f, 0.08f, pulse * overlayAlpha);
            GUI.DrawTexture(screen, Texture2D.whiteTexture);
        }
        GUI.color = old;
    }

    static Color A(Color c, float a) { c.a = a; return c; }

    static void Fill(Rect r, Color c)
    {
        var o = GUI.color; GUI.color = c; GUI.DrawTexture(r, Texture2D.whiteTexture); GUI.color = o;
    }

    static void Frame(Rect r, float t, Color c)
    {
        Fill(new Rect(r.x, r.y, r.width, t), c); Fill(new Rect(r.x, r.yMax - t, r.width, t), c);
        Fill(new Rect(r.x, r.y, t, r.height), c); Fill(new Rect(r.xMax - t, r.y, t, r.height), c);
    }

    static void Txt(Rect r, string t, GUIStyle st, Color c)
    {
        var o = st.normal.textColor; st.normal.textColor = c; GUI.Label(r, t, st); st.normal.textColor = o;
    }

    void DrawHud()
    {
        float fs = Mathf.Max(12f, Screen.height / 70f);
        hudStyle.fontSize = (int)fs; leftStyle.fontSize = (int)fs; centerStyle.fontSize = (int)fs;
        Color acc = uiAccent;
        Vector3 p = realmPos;

        var box = new Rect(16, 14, fs * 40f, fs * 3.9f);
        Fill(box, new Color(0f, 0f, 0f, 0.55f));
        Fill(new Rect(box.x, box.y, 3f, box.height), acc);
        Txt(new Rect(box.x + fs * 0.9f, box.y + fs * 0.3f, box.width, fs * 1.6f), ui.hudTitle, leftStyle, acc);
        string nodes = "";
        if (spotsEnabled && spots.Count > 0)
            nodes = string.Format(ui.hudNodes, UnsolvedCount(), Mathf.Max(0f, NearestSpotDistance()));
        Txt(new Rect(box.x + fs * 0.9f, box.y + fs * 1.9f, box.width, fs * 1.6f),
            string.Format(ui.hudStatus, p.x, p.y, p.z, fpsSmoothed, glyphTotal) + nodes, leftStyle, A(acc, 0.8f));

        var bar = new Rect(0, Screen.height - fs * 2.4f, Screen.width, fs * 2.4f);
        Fill(bar, new Color(0f, 0f, 0f, 0.55f));
        Fill(new Rect(0, bar.y, Screen.width, 2f), A(acc, 0.7f));
        Txt(bar, ui.hudKeys, centerStyle, A(acc, 0.9f));

        float cx = Screen.width * 0.5f, cy = Screen.height * 0.5f;
        Fill(new Rect(cx - 1f, cy - 7f, 2f, 14f), A(acc, 0.6f));
        Fill(new Rect(cx - 7f, cy - 1f, 14f, 2f), A(acc, 0.6f));
    }

    void DrawBrokenText()
    {
        float now = Time.unscaledTime;
        float remain = Mathf.Max(0f, brokenEnd - now);
        float fs = Mathf.Max(18f, Screen.height / 16f);
        Color red = new Color(1f, 0.35f, 0.3f);

        centerStyle.fontSize = (int)fs;
        Txt(new Rect(0, Screen.height * 0.30f, Screen.width, fs * 1.4f), "!! " + ui.failureTitle + " !!", centerStyle, red);
        centerStyle.fontSize = (int)(fs * 0.45f);
        Txt(new Rect(0, Screen.height * 0.30f + fs * 1.5f, Screen.width, fs), brokenReason, centerStyle, new Color(1f, 0.85f, 0.8f));
        Txt(new Rect(0, Screen.height * 0.30f + fs * 2.3f, Screen.width, fs), string.Format(ui.rebooting, remain), centerStyle, new Color(1f, 0.85f, 0.8f));

        float bw = Screen.width * 0.42f, bh = Mathf.Max(8f, fs * 0.2f);
        float bx = (Screen.width - bw) * 0.5f, by = Screen.height * 0.30f + fs * 3.4f;
        float pr = Mathf.Clamp01(1f - remain / Mathf.Max(0.01f, brokenEnd - brokenStart));
        Fill(new Rect(bx, by, bw, bh), new Color(1f, 1f, 1f, 0.35f));
        Fill(new Rect(bx, by, bw * pr, bh), new Color(1f, 0.45f, 0.35f, 1f));
    }

    void DrawToast()
    {
        float fs = Mathf.Max(16f, Screen.height / 34f);
        float w = Mathf.Min(Screen.width * 0.6f, fs * 24f), h = fs * 2.2f;
        var r = new Rect((Screen.width - w) * 0.5f, Screen.height * 0.08f, w, h);
        Fill(r, new Color(0f, 0f, 0f, 0.65f));
        Fill(new Rect(r.x, r.yMax - 3f, r.width, 3f), uiAccent);
        centerStyle.fontSize = (int)fs;
        Txt(r, toast, centerStyle, uiAccent);
    }

    void DrawQuestion()
    {
        float now = Time.unscaledTime;
        int n = qOpts.Length;
        float fs = Mathf.Clamp(Screen.height / 38f, 15f, 32f);
        float w = Mathf.Min(Screen.width * 0.7f, fs * 40f);
        float pad = fs * 1.2f, headH = fs * 2.4f, qH = fs * 4f, btnH = fs * 2.3f, gap = fs * 0.55f, footH = fs * 2.6f;
        float h = headH + pad + qH + (btnH + gap) * n + footH;

        Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0f, 0f, 0f, 0.55f));

        float shake = Mathf.Max(0f, wrongShakeEnd - now) * 2f;
        float x = (Screen.width - w) * 0.5f + Mathf.Sin(now * 70f) * shake * 16f;
        float y = (Screen.height - h) * 0.5f;
        var panel = new Rect(x, y, w, h);

        float remain = Mathf.Max(0f, qEnd - now);
        float frac = Mathf.Clamp01(remain / Mathf.Max(0.01f, qDuration));
        Color acc = frac < 0.3f
            ? Color.Lerp(new Color(1f, 0.2f, 0.15f), new Color(1f, 0.6f, 0.2f), 0.5f + 0.5f * Mathf.Sin(now * 12f))
            : uiAccent;

        Fill(panel, new Color(0.015f, 0.04f, 0.03f, 0.98f));
        Fill(new Rect(x, y, w, headH), A(acc, 0.14f));
        Fill(new Rect(x, y + headH - 2f, w, 2f), acc);
        Frame(panel, 2f, acc);

        leftStyle.fontSize = (int)(fs * 0.8f); rightStyle.fontSize = (int)(fs * 0.8f);
        Txt(new Rect(x + pad, y, w * 0.7f, headH), ui.challengeTitle, leftStyle, acc);
        Txt(new Rect(x + w * 0.6f, y, w * 0.4f - pad, headH), string.Format("{0} {1:0.0} sn", ui.timeLabel, remain), rightStyle, acc);

        qStyle.fontSize = (int)(fs * 1.05f);
        GUI.Label(new Rect(x + pad, y + headH + pad * 0.6f, w - 2f * pad, qH), qText, qStyle);

        float cy = y + headH + pad + qH;
        btnStyle.fontSize = (int)(fs * 0.95f);
        leftStyle.fontSize = (int)(fs * 0.95f);
        centerStyle.fontSize = (int)(fs * 0.95f);
        for (int i = 0; i < n; i++)
        {
            var r = new Rect(x + pad, cy, w - 2f * pad, btnH);
            bool off = qDisabled[i];
            bool hover = !off && r.Contains(Event.current.mousePosition);
            Fill(r, off ? new Color(0.25f, 0.05f, 0.05f, 0.6f) : hover ? A(acc, 0.28f) : new Color(1f, 1f, 1f, 0.05f));
            var badge = new Rect(r.x, r.y, btnH, btnH);
            Fill(badge, off ? new Color(0.4f, 0.08f, 0.08f, 0.9f) : A(acc, hover ? 0.9f : 0.35f));
            Frame(r, 1f, off ? new Color(0.5f, 0.1f, 0.1f, 0.6f) : A(acc, hover ? 0.9f : 0.25f));
            Txt(badge, (i + 1).ToString(), centerStyle, off ? new Color(0.7f, 0.5f, 0.5f) : (hover ? Color.black : Color.white));
            Txt(new Rect(r.x + btnH + fs * 0.8f, r.y, r.width - btnH - fs, btnH), qOpts[i], leftStyle,
                off ? new Color(0.5f, 0.4f, 0.4f) : new Color(0.9f, 1f, 0.93f));
            if (!off && GUI.Button(r, GUIContent.none, GUIStyle.none))
            {
                SubmitAnswer(i);
                if (!questionActive) return;
            }
            cy += btnH + gap;
        }

        var bar = new Rect(x + pad, cy + fs * 0.2f, w - 2f * pad, fs * 0.4f);
        Fill(bar, new Color(1f, 1f, 1f, 0.15f));
        Fill(new Rect(bar.x, bar.y, bar.width * frac, bar.height), acc);

        leftStyle.fontSize = (int)(fs * 0.72f); rightStyle.fontSize = (int)(fs * 0.72f);
        Txt(new Rect(x + pad, bar.yMax + fs * 0.1f, w * 0.5f, fs * 1.4f), ui.triesLabel + ": " + attemptsLeft, leftStyle, A(acc, 0.9f));
        Txt(new Rect(x + w * 0.4f, bar.yMax + fs * 0.1f, w * 0.6f - pad, fs * 1.4f), string.Format(ui.hint, n), rightStyle, A(acc, 0.7f));
    }

    // =================================================================================
    //  14. Input
    // =================================================================================
    static class Inp
    {
        public static bool H()
        {
#if ENABLE_INPUT_SYSTEM
            return Keyboard.current != null && Keyboard.current.hKey.wasPressedThisFrame;
#else
            return Input.GetKeyDown(KeyCode.H);
#endif
        }
        public static bool E()
        {
#if ENABLE_INPUT_SYSTEM
            return Keyboard.current != null && Keyboard.current.eKey.wasPressedThisFrame;
#else
            return Input.GetKeyDown(KeyCode.E);
#endif
        }
        public static bool Esc()
        {
#if ENABLE_INPUT_SYSTEM
            return Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame;
#else
            return Input.GetKeyDown(KeyCode.Escape);
#endif
        }
        public static int Num()
        {
#if ENABLE_INPUT_SYSTEM
            var k = Keyboard.current;
            if (k == null) return -1;
            if (k.digit1Key.wasPressedThisFrame || k.numpad1Key.wasPressedThisFrame) return 0;
            if (k.digit2Key.wasPressedThisFrame || k.numpad2Key.wasPressedThisFrame) return 1;
            if (k.digit3Key.wasPressedThisFrame || k.numpad3Key.wasPressedThisFrame) return 2;
            if (k.digit4Key.wasPressedThisFrame || k.numpad4Key.wasPressedThisFrame) return 3;
            if (k.digit5Key.wasPressedThisFrame || k.numpad5Key.wasPressedThisFrame) return 4;
            if (k.digit6Key.wasPressedThisFrame || k.numpad6Key.wasPressedThisFrame) return 5;
#else
            for (int i = 0; i < 6; i++)
                if (Input.GetKeyDown(KeyCode.Alpha1 + i) || Input.GetKeyDown(KeyCode.Keypad1 + i)) return i;
#endif
            return -1;
        }
        public static Vector3 Move3()
        {
            Vector3 d = Vector3.zero;
#if ENABLE_INPUT_SYSTEM
            var k = Keyboard.current;
            if (k == null) return d;
            if (k.wKey.isPressed) d.z += 1;
            if (k.sKey.isPressed) d.z -= 1;
            if (k.dKey.isPressed) d.x += 1;
            if (k.aKey.isPressed) d.x -= 1;
            if (k.spaceKey.isPressed) d.y += 1;
            if (k.leftCtrlKey.isPressed || k.cKey.isPressed) d.y -= 1;
#else
            if (Input.GetKey(KeyCode.W)) d.z += 1;
            if (Input.GetKey(KeyCode.S)) d.z -= 1;
            if (Input.GetKey(KeyCode.D)) d.x += 1;
            if (Input.GetKey(KeyCode.A)) d.x -= 1;
            if (Input.GetKey(KeyCode.Space)) d.y += 1;
            if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.C)) d.y -= 1;
#endif
            return d;
        }
        public static bool LookHeld()
        {
#if ENABLE_INPUT_SYSTEM
            return Mouse.current != null && Mouse.current.rightButton.isPressed;
#else
            return Input.GetMouseButton(1);
#endif
        }
        public static Vector2 LookDelta()
        {
#if ENABLE_INPUT_SYSTEM
            return Mouse.current != null ? Mouse.current.delta.ReadValue() : Vector2.zero;
#else
            return new Vector2(Input.GetAxisRaw("Mouse X"), Input.GetAxisRaw("Mouse Y")) * 10f;
#endif
        }
    }

    // =================================================================================
    //  15. Demo world
    // =================================================================================
    void SpawnDemoWorld()
    {
        var sun = new GameObject("Demo Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
        sun.intensity = 100000f;

        var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.name = "Demo Floor";
        floor.transform.position = new Vector3(0, -0.05f, 0);
        floor.transform.localScale = new Vector3(60, 0.1f, 60);
        floor.GetComponent<Renderer>().sharedMaterial = HdrpMat.Lit(new Color(0.35f, 0.35f, 0.38f));

        void Wall(Vector3 pos, Vector3 scale)
        {
            var w = GameObject.CreatePrimitive(PrimitiveType.Cube);
            w.name = "Demo Wall";
            w.transform.position = pos;
            w.transform.localScale = scale;
            w.GetComponent<Renderer>().sharedMaterial = HdrpMat.Lit(new Color(0.55f, 0.5f, 0.45f));
        }
        Wall(new Vector3(0, 2f, 18f), new Vector3(30f, 4f, 0.6f));
        Wall(new Vector3(-15f, 2f, 6f), new Vector3(0.6f, 4f, 24f));
        Wall(new Vector3(15f, 2f, 6f), new Vector3(0.6f, 4f, 24f));

        PrimitiveType[] types = { PrimitiveType.Cube, PrimitiveType.Sphere, PrimitiveType.Capsule, PrimitiveType.Cylinder };
        for (int i = 0; i < 16; i++)
        {
            float a = i / 16f * Mathf.PI * 2f;
            float r = 5f + (i % 3) * 2.5f;
            var p = GameObject.CreatePrimitive(types[i % types.Length]);
            p.name = "Demo Prop " + i;
            p.transform.position = new Vector3(Mathf.Cos(a) * r, 1f, Mathf.Sin(a) * r);
            p.transform.localScale = Vector3.one * (1f + (i % 4) * 0.4f);
            p.GetComponent<Renderer>().sharedMaterial = HdrpMat.Lit(Color.HSVToRGB(i / 16f, 0.65f, 0.95f));
            if (i % 4 == 0) p.AddComponent<Spinner>();
        }
    }

    sealed class Spinner : MonoBehaviour
    {
        void Update() => transform.Rotate(0f, 40f * Time.deltaTime, 20f * Time.deltaTime);
    }

    sealed class DemoFlyCam : MonoBehaviour
    {
        AsciiTablet tablet;
        float yaw, pitch;

        public void Init(AsciiTablet t)
        {
            tablet = t;
            t.FocusChanged += OnFocusChanged;
            var e = transform.eulerAngles; yaw = e.y; pitch = e.x;
        }

        void OnFocusChanged(bool focused)
        {
            enabled = !focused;
            if (!focused) { var e = transform.eulerAngles; yaw = e.y; pitch = e.x > 180 ? e.x - 360 : e.x; }
        }

        void OnDestroy() { if (tablet != null) tablet.FocusChanged -= OnFocusChanged; }

        void Update()
        {
            if (Inp.LookHeld())
            {
                var d = Inp.LookDelta() * 0.1f;
                yaw += d.x; pitch = Mathf.Clamp(pitch - d.y, -85f, 85f);
            }
            transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
            var m = Inp.Move3();
            transform.position += transform.TransformDirection(new Vector3(m.x, 0f, m.z)) * (4f * Time.deltaTime);
        }
    }
}