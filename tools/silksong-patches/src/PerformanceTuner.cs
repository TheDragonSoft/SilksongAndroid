// PerformanceTuner — lossless 90 FPS GPU optimizer, stutter-free World Scale /
// Dynamic Resolution, idempotent Visual Presets, and native In-Game Options →
// Video → Advanced menu integration for Silksong on Android.
//
// Key architectural guarantees:
// 1. ZERO compounding visual presets: original baseline values for persistent
//    DontDestroyOnLoad GameCameras components (ColorCurvesManager,
//    ColorCorrectionCurves, BrightnessEffect, BloomOptimized, CameraShakeManager)
//    are snapshotted once on first sight, so room transitions never multiply
//    contrast/saturation repeatedly and switching back to Classic restores exact
//    vanilla visuals.
// 2. ZERO black-flash / RT-churn stutters:
//    - ScaledDarknessCameraProxy sizes its quarter-res (480x300) RenderTexture
//      from Screen.width x Screen.height ONCE per session (never reallocating
//      when CameraRenderScaled changes world scale).
//    - Dynamic World Scale preserves its learned step across gameplay room
//      transitions (never bouncing 0.85 -> 0.75 -> 0.65 -> 0.58 on every door!)
//      and pauses adaptation when Time.timeScale == 0.
// 3. Live In-Game Options → Video → Advanced menu: clones native Silksong
//    MenuOptionHorizontal rows so World Scale, Visual Preset, Depth Blur,
//    Bloom & Glow, Film Grain, and Perf Overlay all switch LIVE in-game with
//    zero restart and persist via PlayerPrefs.

#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;
using UnityEngine.UI;

public class PerformanceTuner : MonoBehaviour
{
    static PerformanceTuner _instance;

    // Active settings (mutable live from the in-game Options → Video → Advanced menu).
    static bool _perfBoost;
    static string _shaderQuality;    // "mobile" (ShaderQualities.Low), "high"
    static string _worldScaleMode;   // "dynamic", "60", "65", "75", "85", "100"
    static string _blurQuality;      // "full", "reduced", "off"
    static string _bloomQuality;     // "full", "fast", "off"
    static string _filmGrain;        // "default", "clean", "ultra_clean"
    static int _particleDensity;     // 100, 75, 50, 25
    static string _visualMode;       // "classic", "vibrant", "boss_clarity", "noir", "golden"
    static bool _crispTextures;
    static bool _perfLog;
    static int _targetFpsSetting;

    // PlayerPrefs keys for live in-game overrides.
    const string PP_TIMESTAMP = "SSA_in_game_utc_ticks";
    const string PP_WORLD_SCALE = "SSA_world_scale";
    const string PP_VISUAL_MODE = "SSA_visual_mode";
    const string PP_BLUR_QUALITY = "SSA_blur_quality";
    const string PP_BLOOM_QUALITY = "SSA_bloom_quality";
    const string PP_FILM_GRAIN = "SSA_film_grain";
    const string PP_PERF_OVERLAY = "SSA_perf_overlay";

    // Baseline snapshots keyed by "<InstanceID>:<Field>" so persistent
    // DontDestroyOnLoad components NEVER compound across room transitions!
    static readonly Dictionary<string, float> _origFloats = new Dictionary<string, float>();
    static readonly Dictionary<string, Color> _origColors = new Dictionary<string, Color>();
    static readonly Dictionary<string, int> _origInts = new Dictionary<string, int>();
    static readonly Dictionary<string, bool> _origBools = new Dictionary<string, bool>();

    // Cached reflection handles (resolved once).
    static bool _typesResolved;
    static AndroidJavaClass _gameActivityClass;
    static bool _adpfBridgeFailed;
    int _adpfFrameCounter;
    float _adpfPeakDt;

    // Smooth 3-step Dynamic World Scale (wide steps + strong hysteresis ->
    // zero oscillation and zero room-transition black flashes!).
    static readonly float[] DynamicScaleSteps = { 1.00f, 0.75f, 0.60f };
    int _dynStepIdx = 1; // start gameplay at 75%; adapts smoothly to 60% if GPU-bound
    bool _dynInitializedGameplay;
    float _dynEmaMs = 12.0f;
    float _dynLastChangeTime;
    int _dynSampleCount;
    int _lastAppliedWorldW = -1;
    int _lastAppliedWorldH = -1;

    static Type _tGameManager;
    static Type _tCameraRenderScaled;
    static Type _tDarknessCameraEffect;
    static Type _tLightBlurredBackground;
    static Type _tGrabPassBatcher;
    static Type _tBloomOptimized;
    static Type _tBlurManager;
    static Type _tBlurPlane;
    static Type _tCameraBlurPlane;
    static Type _tFastNoise;
    static Type _tDebandEffect;
    static Type _tVignetteCA;
    static Type _tColorCurvesManager;
    static Type _tColorCorrectionCurves;
    static Type _tBrightnessEffect;
    static Type _tCameraShakeManager;
    static Type _tUIManager;

    public static string WorldScaleMode => _worldScaleMode;
    public static string VisualMode => _visualMode;
    public static string BlurQuality => _blurQuality;
    public static string BloomQuality => _bloomQuality;
    public static string FilmGrain => _filmGrain;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Bootstrap()
    {
        try
        {
            _perfBoost = SilksongPatches.Settings.GetBool("perf_boost", true);
            _shaderQuality = (SilksongPatches.Settings.GetString("shader_quality", _perfBoost ? "mobile" : "high") ?? "mobile").ToLowerInvariant();
            _worldScaleMode = (SilksongPatches.Settings.GetString("world_scale", "dynamic") ?? "dynamic").ToLowerInvariant();
            _blurQuality = (SilksongPatches.Settings.GetString("blur_quality", _perfBoost ? "reduced" : "full") ?? "reduced").ToLowerInvariant();
            _bloomQuality = (SilksongPatches.Settings.GetString("bloom_quality", "fast") ?? "fast").ToLowerInvariant();
            _filmGrain = (SilksongPatches.Settings.GetString("film_grain", "clean") ?? "clean").ToLowerInvariant();
            _particleDensity = Mathf.Clamp(SilksongPatches.Settings.GetInt("particle_density", 100), 10, 100);
            _visualMode = (SilksongPatches.Settings.GetString("visual_mode", "classic") ?? "classic").ToLowerInvariant();
            _crispTextures = SilksongPatches.Settings.GetBool("crisp_textures", false);
            _perfLog = SilksongPatches.Settings.GetBool("perf_log", false);
            _targetFpsSetting = SilksongPatches.Settings.GetInt("target_fps", 0);

            // If the player edited settings inside the in-game Options menu MORE
            // RECENTLY than the launcher wrote game-settings.txt, honor those live choices!
            ApplyNewerInGameOverrides();

            ApplyEngineWideSettings();

            var go = new GameObject("__PerformanceTuner__");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<PerformanceTuner>();
            go.AddComponent<InGamePerfMenu>();

            string cfg = $"boost={_perfBoost} shader={_shaderQuality} world_scale={_worldScaleMode} "
                       + $"blur={_blurQuality} bloom={_bloomQuality} grain={_filmGrain} "
                       + $"particles={_particleDensity}% mode={_visualMode} crisp={_crispTextures}";
            Debug.Log("[PerformanceTuner] active: " + cfg);
            if (_perfLog)
                Debug.Log("[BENCH] perf_tuner=" + cfg);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[PerformanceTuner] bootstrap failed: " + ex.Message);
        }
    }

    static void ApplyNewerInGameOverrides()
    {
        try
        {
            string tickStr = PlayerPrefs.GetString(PP_TIMESTAMP, "");
            if (string.IsNullOrEmpty(tickStr) || !long.TryParse(tickStr, out long inGameTicks))
                return;

            long fileTicks = 0;
            try
            {
                string p = Path.Combine(Application.persistentDataPath, "game-settings.txt");
                if (File.Exists(p))
                    fileTicks = File.GetLastWriteTimeUtc(p).Ticks;
            }
            catch { }

            // Only apply saved in-game overrides if they are newer than game-settings.txt.
            if (inGameTicks <= fileTicks) return;

            string ws = PlayerPrefs.GetString(PP_WORLD_SCALE, "");
            string vm = PlayerPrefs.GetString(PP_VISUAL_MODE, "");
            string bl = PlayerPrefs.GetString(PP_BLUR_QUALITY, "");
            string bm = PlayerPrefs.GetString(PP_BLOOM_QUALITY, "");
            string fg = PlayerPrefs.GetString(PP_FILM_GRAIN, "");
            string po = PlayerPrefs.GetString(PP_PERF_OVERLAY, "");

            if (!string.IsNullOrEmpty(ws)) _worldScaleMode = ws;
            if (!string.IsNullOrEmpty(vm)) _visualMode = vm;
            if (!string.IsNullOrEmpty(bl)) _blurQuality = bl;
            if (!string.IsNullOrEmpty(bm)) _bloomQuality = bm;
            if (!string.IsNullOrEmpty(fg)) _filmGrain = fg;
            if (!string.IsNullOrEmpty(po)) PerfOverlay.SetLiveMode(po);
            Debug.Log("[PerformanceTuner] loaded newer in-game settings from PlayerPrefs");
        }
        catch { }
    }

    /// <summary>
    /// Called live by InGamePerfMenu whenever the player changes an option inside
    /// Silksong's Options → Video → Advanced screen. Applies immediately with zero restart.
    /// </summary>
    public static void SetLiveOption(string key, string value)
    {
        if (string.IsNullOrEmpty(key) || value == null) return;
        value = value.ToLowerInvariant();

        switch (key)
        {
            case "world_scale":
                _worldScaleMode = value;
                PlayerPrefs.SetString(PP_WORLD_SCALE, value);
                if (_instance != null)
                {
                    _instance._dynInitializedGameplay = false;
                    _instance._lastAppliedWorldW = -1;
                    _instance._lastAppliedWorldH = -1;
                    _instance.TuneWorldScale(SceneManager.GetActiveScene().name, true);
                }
                break;

            case "visual_mode":
                _visualMode = value;
                PlayerPrefs.SetString(PP_VISUAL_MODE, value);
                // Boss Clarity also suggests clean blur/bloom if user picks it, while
                // individual Blur/Bloom rows remain independently controllable.
                if (_instance != null)
                {
                    ResolveTypesOnce();
                    TuneVisualMode();
                }
                break;

            case "blur_quality":
                _blurQuality = value;
                PlayerPrefs.SetString(PP_BLUR_QUALITY, value);
                if (_instance != null)
                {
                    ResolveTypesOnce();
                    TuneBlur();
                }
                break;

            case "bloom_quality":
                _bloomQuality = value;
                PlayerPrefs.SetString(PP_BLOOM_QUALITY, value);
                if (_instance != null)
                {
                    ResolveTypesOnce();
                    TuneBloom();
                    TuneVisualMode();
                }
                break;

            case "film_grain":
                _filmGrain = value;
                PlayerPrefs.SetString(PP_FILM_GRAIN, value);
                if (_instance != null)
                {
                    ResolveTypesOnce();
                    TuneGameSettings();
                    TuneFilmGrainAndPostFx();
                }
                break;

            case "perf_overlay":
                PlayerPrefs.SetString(PP_PERF_OVERLAY, value);
                PerfOverlay.SetLiveMode(value);
                break;
        }

        PlayerPrefs.SetString(PP_TIMESTAMP, DateTime.UtcNow.Ticks.ToString());
        PlayerPrefs.Save();
        WriteInGameOverridesFile();
        Debug.Log($"[PerformanceTuner] live option {key} -> {value}");
    }

    static void WriteInGameOverridesFile()
    {
        try
        {
            string dir = Application.persistentDataPath;
            string tmp = Path.Combine(dir, "in-game-overrides.txt.part");
            string dst = Path.Combine(dir, "in-game-overrides.txt");
            string po = PerfOverlay.GetLiveMode();
            string content =
                $"world_scale={_worldScaleMode}\n" +
                $"visual_mode={_visualMode}\n" +
                $"blur_quality={_blurQuality}\n" +
                $"bloom_quality={_bloomQuality}\n" +
                $"film_grain={_filmGrain}\n" +
                $"perf_overlay={(po != "off").ToString().ToLowerInvariant()}\n" +
                $"perf_overlay_mode={(po == "minimal" ? "minimal" : "detailed")}\n";
            File.WriteAllText(tmp, content);
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(tmp, dst);
        }
        catch { }
    }

    static void ApplyEngineWideSettings()
    {
        if (_perfBoost)
        {
            QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
            QualitySettings.shadows = ShadowQuality.Disable;
            QualitySettings.softParticles = false;
            QualitySettings.realtimeReflectionProbes = false;
            QualitySettings.billboardsFaceCameraPosition = false;
            QualitySettings.skinWeights = SkinWeights.TwoBones;
            QualitySettings.antiAliasing = 0;

            try
            {
                if (GarbageCollector.isIncremental)
                {
                    GarbageCollector.incrementalTimeSliceNanoseconds = 1_500_000UL;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PerformanceTuner] incremental GC slice tune skipped: " + ex.Message);
            }
        }

        if (_shaderQuality == "mobile")
        {
            try { PlayerPrefs.SetInt("ShaderQuality", 0); } catch { }
        }

        if (_crispTextures)
        {
            QualitySettings.globalTextureMipmapLimit = 0;
        }
    }

    void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
    }

    void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
    }

    void Update()
    {
        float dt = Time.unscaledDeltaTime;

        // 1) ADPF PerformanceHintManager heartbeat (~6 Hz).
        if (_perfBoost && !_adpfBridgeFailed)
        {
            if (dt > _adpfPeakDt) _adpfPeakDt = dt;
            _adpfFrameCounter++;
            if (_adpfFrameCounter >= 15)
            {
                long nanos = (long)(Mathf.Clamp(_adpfPeakDt, 0.002f, 0.050f) * 1_000_000_000f);
                _adpfFrameCounter = 0;
                _adpfPeakDt = 0f;
                try
                {
                    if (_gameActivityClass == null)
                        _gameActivityClass = new AndroidJavaClass("dev.silksong.shell.GameActivity");
                    _gameActivityClass.CallStatic("reportAdpfWorkDuration", nanos);
                }
                catch
                {
                    _adpfBridgeFailed = true;
                }
            }
        }

        // 2) Stutter-free Dynamic World Resolution controller.
        // Never adapt while paused (Time.timeScale == 0) or during loading hitches,
        // so pausing/unpausing never triggers RenderTexture reallocation!
        if (_worldScaleMode == "dynamic" && _typesResolved && _tCameraRenderScaled != null && Time.timeScale > 0.01f)
        {
            float ms = dt * 1000f;
            if (ms > 1f && ms < 80f)
            {
                _dynEmaMs = _dynEmaMs * 0.92f + ms * 0.08f;
                _dynSampleCount++;
                if (_dynSampleCount >= 30)
                {
                    _dynSampleCount = 0;
                    UpdateDynamicWorldScale();
                }
            }
        }
    }

    void UpdateDynamicWorldScale()
    {
        string scene = SceneManager.GetActiveScene().name ?? "";
        if (scene.IndexOf("Pre_Menu", StringComparison.OrdinalIgnoreCase) >= 0) return;

        float now = Time.unscaledTime;
        float targetFps = GetEffectiveTargetFps();
        float budgetMs = 1000f / targetFps;

        // Wide hysteresis band (125% down / 70% up) with 1.5s down cooldown and
        // 6.0s up cooldown eliminates oscillation and RT-reallocation stutters.
        float highThresh = budgetMs * 1.25f;
        float lowThresh = budgetMs * 0.70f;

        if (_dynEmaMs > highThresh && _dynStepIdx < DynamicScaleSteps.Length - 1 && (now - _dynLastChangeTime) >= 1.5f)
        {
            _dynStepIdx++;
            _dynLastChangeTime = now;
            ApplyWorldScaleFraction(DynamicScaleSteps[_dynStepIdx], "dynamic_down");
        }
        else if (_dynEmaMs < lowThresh && _dynStepIdx > 0 && (now - _dynLastChangeTime) >= 6.0f)
        {
            _dynStepIdx--;
            _dynLastChangeTime = now;
            ApplyWorldScaleFraction(DynamicScaleSteps[_dynStepIdx], "dynamic_up");
        }
    }

    static float GetEffectiveTargetFps()
    {
        if (_targetFpsSetting > 0) return _targetFpsSetting;
        if (Application.targetFrameRate > 0) return Application.targetFrameRate;
        int rr = Mathf.RoundToInt((float)Screen.currentResolution.refreshRateRatio.value);
        return rr >= 30 ? rr : 60f;
    }

    void OnSceneUnloaded(Scene s)
    {
        if (_perfBoost)
        {
            try
            {
                if (GarbageCollector.isIncremental)
                    GarbageCollector.CollectIncremental(2_000_000UL);
            }
            catch { }
        }
    }

    void OnSceneLoaded(Scene s, LoadSceneMode mode)
    {
        StartCoroutine(ApplySceneTuningNextFrame(s.name));
    }

    IEnumerator ApplySceneTuningNextFrame(string sceneName)
    {
        yield return null;
        try
        {
            ResolveTypesOnce();
            int touched = 0;
            touched += TuneGameSettings();
            touched += TuneWorldScale(sceneName, false);
            touched += TuneDarknessCamera();
            touched += TuneBlur();
            touched += TuneGrabPassBatcher();
            touched += TuneBloom();
            touched += TuneFilmGrainAndPostFx();
            touched += TuneParticles();
            touched += TuneVisualMode();
            if (_crispTextures) touched += TuneTextureSharpness();

            if (_perfLog)
            {
                Debug.Log($"[BENCH] perf_tuner_scene={sceneName} touched={touched}");
                LogActiveCameras(sceneName);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[PerformanceTuner] scene tune error (" + sceneName + "): " + ex.Message);
        }
    }

    static void ResolveTypesOnce()
    {
        if (_typesResolved) return;
        _typesResolved = true;
        _tGameManager = FindType("GameManager");
        _tCameraRenderScaled = FindType("CameraRenderScaled");
        _tDarknessCameraEffect = FindType("DarknessCameraEffect");
        _tLightBlurredBackground = FindType("LightBlurredBackground");
        _tGrabPassBatcher = FindType("GrabPassBatcher");
        _tBloomOptimized = FindType("BloomOptimized");
        _tBlurManager = FindType("BlurManager");
        _tBlurPlane = FindType("BlurPlane");
        _tCameraBlurPlane = FindType("CameraBlurPlane");
        _tFastNoise = FindType("UnityStandardAssets.ImageEffects.FastNoise");
        _tDebandEffect = FindType("DebandEffect");
        _tVignetteCA = FindType("UnityStandardAssets.ImageEffects.VignetteAndChromaticAberration");
        _tColorCurvesManager = FindType("ColorCurvesManager");
        _tColorCorrectionCurves = FindType("UnityStandardAssets.ImageEffects.ColorCorrectionCurves");
        _tBrightnessEffect = FindType("BrightnessEffect");
        _tCameraShakeManager = FindType("CameraShakeManager");
        _tUIManager = FindType("UIManager");
    }

    internal static Type FindType(string fullName)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            var t = assemblies[i].GetType(fullName, false);
            if (t != null) return t;
        }
        return null;
    }

    internal static UnityEngine.Object[] FindSceneObjects(Type t)
    {
        if (t == null) return Array.Empty<UnityEngine.Object>();
        return UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None);
    }

    // -------------------------------------------------------------------------
    // 1. Silksong GameSettings (ShaderQualities.Low = mobile path, no GrabPass)
    // -------------------------------------------------------------------------
    static int TuneGameSettings()
    {
        if (_tGameManager == null) return 0;
        object gm = null;
        // Only use UnsafeInstance (never instance, which logs an error before GameManager exists!).
        var pUnsafe = _tGameManager.GetProperty("UnsafeInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (pUnsafe != null) gm = pUnsafe.GetValue(null);
        if (gm == null) return 0;

        var fGs = _tGameManager.GetField("gameSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        object gs = fGs != null ? fGs.GetValue(gm) : null;
        if (gs == null) return 0;

        int n = 0;
        if (_shaderQuality == "mobile")
        {
            TrySetIntOrEnum(gs, "shaderQuality", 0);
            n++;
        }
        else if (_shaderQuality == "high")
        {
            TrySetIntOrEnum(gs, "shaderQuality", 1);
            n++;
        }

        if (_filmGrain == "ultra_clean")
        {
            TrySetIntOrEnum(gs, "dithering", 0);
            TrySetBool(gs, "cameraNoise", false);
            n++;
        }
        else if (_filmGrain == "clean")
        {
            TrySetBool(gs, "cameraNoise", false);
            n++;
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // 2. World-Only Resolution Scaling via Team Cherry's CameraRenderScaled
    //    (Keeps HUD, masks, silk spool, map, dialogue, and menus at 100% native!)
    // -------------------------------------------------------------------------
    int TuneWorldScale(string sceneName, bool forceApply)
    {
        if (_tCameraRenderScaled == null) return 0;

        float frac = 1.0f;
        switch (_worldScaleMode)
        {
            case "85": frac = 0.85f; break;
            case "75": frac = 0.75f; break;
            case "65": frac = 0.65f; break;
            case "60": frac = 0.60f; break;
            case "dynamic":
                bool isMenu = sceneName != null && (sceneName.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0);
                if (isMenu)
                {
                    frac = 1.00f;
                }
                else
                {
                    // CRITICAL FIX: Keep the learned _dynStepIdx across room transitions!
                    // Resetting back to 85% on every doorway caused 3-4 RenderTexture
                    // reallocations (black flashes) every time the player entered a new room.
                    if (!_dynInitializedGameplay)
                    {
                        _dynInitializedGameplay = true;
                        _dynStepIdx = 1; // start smoothly at 75% on first gameplay room
                        _dynLastChangeTime = Time.unscaledTime;
                    }
                    _dynSampleCount = 0;
                    frac = DynamicScaleSteps[_dynStepIdx];
                }
                break;
            default:
                frac = 1.0f;
                break;
        }

        return ApplyWorldScaleFraction(frac, forceApply ? "live_menu" : ("scene_" + sceneName));
    }

    int ApplyWorldScaleFraction(float frac, string reason)
    {
        if (_tCameraRenderScaled == null) return 0;
        var resField = _tCameraRenderScaled.GetField("Resolution", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (resField == null) return 0;

        int w = 0, h = 0;
        if (frac < 0.99f)
        {
            w = Mathf.Max(640, (Mathf.RoundToInt(Screen.width * frac) / 8) * 8);
            h = Mathf.Max(360, (Mathf.RoundToInt(Screen.height * frac) / 8) * 8);
        }

        // Skip redundant writes so CameraRenderScaled never touches its RenderTexture unnecessarily.
        if (w == _lastAppliedWorldW && h == _lastAppliedWorldH && reason != "live_menu")
            return 0;

        _lastAppliedWorldW = w;
        _lastAppliedWorldH = h;

        Type tScreenRes = resField.FieldType;
        object boxed = Activator.CreateInstance(tScreenRes);
        var fW = tScreenRes.GetField("Width", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fH = tScreenRes.GetField("Height", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fW != null && fH != null)
        {
            fW.SetValue(boxed, w);
            fH.SetValue(boxed, h);
            resField.SetValue(null, boxed);
        }

        var crsObjs = FindSceneObjects(_tCameraRenderScaled);
        int activeApply = 0;
        var fApplyTo = _tCameraRenderScaled.GetField("applyTo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        for (int i = 0; i < crsObjs.Length; i++)
        {
            var mb = crsObjs[i] as MonoBehaviour;
            if (mb == null) continue;
            if (w > 0 && h > 0)
            {
                if (!mb.enabled) mb.enabled = true;
                var applyObj = fApplyTo != null ? fApplyTo.GetValue(mb) as MonoBehaviour : null;
                if (applyObj != null)
                {
                    if (!applyObj.enabled) applyObj.enabled = true;
                    var applyCamField = applyObj.GetType().GetField("camera", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var applyCam = applyCamField != null ? applyCamField.GetValue(applyObj) as Camera : applyObj.GetComponent<Camera>();
                    if (applyCam != null && applyCam.isActiveAndEnabled) activeApply++;
                }
            }
        }

        if (_perfLog)
        {
            Debug.Log($"[BENCH] world_scale reason={reason} frac={frac:F2} target={w}x{h} screen={Screen.width}x{Screen.height} crs={crsObjs.Length} apply_active={activeApply}");
        }
        return 1;
    }

    // -------------------------------------------------------------------------
    // 3. Quarter-Resolution DarknessCameraEffect Proxy (Fixed 480x300 per Screen)
    // -------------------------------------------------------------------------
    static int TuneDarknessCamera()
    {
        if (!_perfBoost || _tDarknessCameraEffect == null) return 0;
        var objs = FindSceneObjects(_tDarknessCameraEffect);
        if (objs.Length == 0) return 0;

        var fMainCam = _tDarknessCameraEffect.GetField("mainCamera", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fCam = _tDarknessCameraEffect.GetField("camera", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fCamTex = _tDarknessCameraEffect.GetField("camTex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fCutout = _tDarknessCameraEffect.GetField("_darknessCutoutProp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        var fVp = _tDarknessCameraEffect.GetField("_darknessCameraVpProp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        var fPreview = _tDarknessCameraEffect.GetField("_previewLerpProp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

        if (fMainCam == null || fCutout == null || fVp == null || fPreview == null) return 0;

        int cutoutProp = (int)fCutout.GetValue(null);
        int vpProp = (int)fVp.GetValue(null);
        int previewProp = (int)fPreview.GetValue(null);

        int n = 0;
        for (int i = 0; i < objs.Length; i++)
        {
            var mb = objs[i] as MonoBehaviour;
            if (mb == null) continue;
            var mainCam = fMainCam.GetValue(mb) as Camera;
            var darkCam = (fCam != null ? fCam.GetValue(mb) as Camera : null) ?? mb.GetComponent<Camera>();
            if (mainCam == null || darkCam == null) continue;

            var proxy = mb.gameObject.GetComponent<ScaledDarknessCameraProxy>();
            if (proxy == null)
                proxy = mb.gameObject.AddComponent<ScaledDarknessCameraProxy>();
            proxy.Configure(mainCam, darkCam, cutoutProp, vpProp, previewProp, 4);

            if (mb.enabled) mb.enabled = false;
            if (fCamTex != null)
            {
                var oldTex = fCamTex.GetValue(mb) as RenderTexture;
                if (oldTex != null)
                {
                    if (darkCam.targetTexture == oldTex) darkCam.targetTexture = null;
                    UnityEngine.Object.Destroy(oldTex);
                    fCamTex.SetValue(mb, null);
                }
            }
            proxy.EnsureTextureNow();
            n++;
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // 4. Smart Blur Pipeline (Idempotent & Live-Reversible!)
    // -------------------------------------------------------------------------
    static int TuneBlur()
    {
        int n = 0;
        bool disableAll = (_blurQuality == "off");
        bool reduced = (_blurQuality == "reduced");

        if (_tLightBlurredBackground != null)
        {
            var objs = FindSceneObjects(_tLightBlurredBackground);
            var mAspect = _tLightBlurredBackground.GetMethod("OnCameraAspectChanged", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                int origH = GetOrSaveInt(mb, "renderTextureHeight", 540);
                int origPasses = GetOrSaveInt(mb, "passGroupCount", 2);

                if (disableAll)
                {
                    if (mb.enabled) { mb.enabled = false; n++; }
                }
                else
                {
                    int wantH = reduced ? Mathf.Min(origH > 0 ? origH : 240, 240) : (origH > 0 ? origH : 540);
                    int wantPasses = reduced ? 1 : Mathf.Max(1, origPasses);
                    TrySetProperty(mb, "PassGroupCount", wantPasses);
                    TrySetIntOrEnum(mb, "passGroupCount", wantPasses);

                    var fH = _tLightBlurredBackground.GetField("renderTextureHeight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    int curH = (fH != null && fH.FieldType == typeof(int)) ? (int)fH.GetValue(mb) : 0;
                    if (!mb.enabled) mb.enabled = true;
                    if (curH != wantH)
                    {
                        TrySetProperty(mb, "RenderTextureHeight", wantH);
                        TrySetIntOrEnum(mb, "renderTextureHeight", wantH);
                        if (mAspect != null && Screen.height > 0)
                        {
                            float aspect = (float)Screen.width / Screen.height;
                            try { mAspect.Invoke(mb, new object[] { aspect }); } catch { }
                        }
                    }
                    n++;
                }
            }
        }

        if (_tCameraBlurPlane != null)
        {
            var objs = FindSceneObjects(_tCameraBlurPlane);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                bool origEn = GetOrSaveBool(mb, "__enabled", mb.enabled);
                float origSp = GetOrSaveFloatPropOrField(mb, "Spacing");
                if (disableAll)
                {
                    mb.enabled = false;
                }
                else
                {
                    mb.enabled = origEn;
                    if (!float.IsNaN(origSp))
                        TrySetFloatPropOrField(mb, "Spacing", reduced ? origSp * 0.5f : origSp);
                }
                n++;
            }
        }

        if (_tBlurPlane != null)
        {
            var setVis = _tBlurPlane.GetMethod("SetPlaneVisibility", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var objs = FindSceneObjects(_tBlurPlane);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                var mr = mb.GetComponent<MeshRenderer>();
                bool origVis = GetOrSaveBool(mb, "__mr_enabled", mr != null && mr.enabled);
                if (disableAll)
                {
                    if (setVis != null) try { setVis.Invoke(mb, new object[] { false }); } catch { }
                    if (mr != null) mr.enabled = false;
                }
                else
                {
                    if (setVis != null) try { setVis.Invoke(mb, new object[] { origVis }); } catch { }
                    if (mr != null) mr.enabled = origVis;
                }
                n++;
            }
        }

        if (_tBlurManager != null)
        {
            var objs = FindSceneObjects(_tBlurManager);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                bool origEn = GetOrSaveBool(mb, "__enabled", mb.enabled);
                int origBase = GetOrSaveInt(mb, "baseHeight", 540);
                if (disableAll)
                {
                    mb.enabled = false;
                }
                else
                {
                    mb.enabled = origEn;
                    int wantBase = reduced ? Mathf.Min(origBase > 0 ? origBase : 240, 240) : origBase;
                    TrySetIntOrEnum(mb, "baseHeight", wantBase);
                }
                n++;
            }
        }
        return n;
    }

    static int TuneGrabPassBatcher()
    {
        if (!_perfBoost || _blurQuality == "full" || _tGrabPassBatcher == null) return 0;
        var fBatches = _tGrabPassBatcher.GetField("_activeBatches", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (fBatches == null) return 0;
        var dict = fBatches.GetValue(null) as IDictionary;
        if (dict == null || dict.Count == 0) return 0;

        int n = 0;
        foreach (DictionaryEntry entry in dict)
        {
            object batch = entry.Value;
            if (batch == null) continue;
            var fGo = batch.GetType().GetField("BatchRenderer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var go = fGo != null ? fGo.GetValue(batch) as GameObject : null;
            if (go != null && go.activeSelf)
            {
                go.SetActive(false);
                n++;
            }
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // 5. Bloom & Glow (Idempotent & Live-Reversible!)
    // -------------------------------------------------------------------------
    static int TuneBloom()
    {
        if (_tBloomOptimized == null) return 0;
        int n = 0;
        var objs = FindSceneObjects(_tBloomOptimized);
        for (int i = 0; i < objs.Length; i++)
        {
            var mb = objs[i] as MonoBehaviour;
            if (mb == null) continue;
            bool origEn = GetOrSaveBool(mb, "__enabled", mb.enabled);
            int origRes = GetOrSaveInt(mb, "resolution", 1);
            int origIter = GetOrSaveInt(mb, "blurIterations", 2);

            if (_bloomQuality == "off")
            {
                mb.enabled = false;
            }
            else if (_bloomQuality == "fast")
            {
                mb.enabled = origEn;
                TrySetIntOrEnum(mb, "resolution", 0);
                TrySetIntOrEnum(mb, "blurIterations", 1);
                TrySetProperty(mb, "BlurIterations", 1);
            }
            else // "full"
            {
                mb.enabled = origEn;
                TrySetIntOrEnum(mb, "resolution", origRes);
                TrySetIntOrEnum(mb, "blurIterations", origIter);
                TrySetProperty(mb, "BlurIterations", origIter);
            }
            n++;
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // 6. Film Grain & Post-FX (Idempotent & Live-Reversible!)
    // -------------------------------------------------------------------------
    static int TuneFilmGrainAndPostFx()
    {
        int n = 0;
        bool clean = (_filmGrain == "clean" || _filmGrain == "ultra_clean");
        bool ultra = (_filmGrain == "ultra_clean");

        if (_tFastNoise != null)
        {
            var objs = FindSceneObjects(_tFastNoise);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                bool origEn = GetOrSaveBool(mb, "__enabled", mb.enabled);
                mb.enabled = clean ? false : origEn;
                n++;
            }
        }

        if (_tDebandEffect != null)
        {
            var objs = FindSceneObjects(_tDebandEffect);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                bool origEn = GetOrSaveBool(mb, "__enabled", mb.enabled);
                mb.enabled = ultra ? false : origEn;
                n++;
            }
        }

        if (_tVignetteCA != null)
        {
            var objs = FindSceneObjects(_tVignetteCA);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                float origCa = GetOrSaveFloat(mb, "chromaticAberration", 0f);
                float origBl = GetOrSaveFloat(mb, "blur", 0f);
                TrySetFloat(mb, "chromaticAberration", ultra ? 0f : origCa);
                TrySetFloat(mb, "blur", ultra ? 0f : origBl);
                n++;
            }
        }
        return n;
    }

    static int TuneParticles()
    {
        if (_particleDensity >= 100) return 0;
        int n = 0;
        float factor = _particleDensity / 100f;
        var systems = UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        for (int i = 0; i < systems.Length; i++)
        {
            var ps = systems[i];
            if (ps == null) continue;
            var main = ps.main;
            int origMax = GetOrSaveInt(ps, "__maxParticles", main.maxParticles);
            int scaledMax = Mathf.Max(2, Mathf.RoundToInt(origMax * factor));
            if (scaledMax != main.maxParticles)
            {
                main.maxParticles = scaledMax;
                n++;
            }
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // 7. Visual Presets — 100% IDEMPOTENT (Computes from Original Snapshot!)
    //    Fixes the dark/oversaturated compounding bug across room transitions!
    // -------------------------------------------------------------------------
    static int TuneVisualMode()
    {
        int n = 0;

        float satMult = 1.0f;
        float satOverride = -1f;
        float brightAdd = 0f;
        float contrastMult = 1.0f;
        float bloomBoost = 1.0f;
        bool warmGold = false;
        float shakeMult = 1.0f;

        switch (_visualMode)
        {
            case "vibrant":
                // Clean, bright saturation lift — never crushes darks!
                satMult = 1.15f;
                brightAdd = 0.02f;
                contrastMult = 1.00f;
                break;
            case "boss_clarity":
                satMult = 1.05f;
                brightAdd = 0.04f;
                contrastMult = 1.00f;
                shakeMult = 0.45f;
                break;
            case "noir":
                satOverride = 0.14f;
                brightAdd = 0.03f;
                contrastMult = 1.06f;
                bloomBoost = 1.12f;
                break;
            case "golden":
                satMult = 1.12f;
                brightAdd = 0.02f;
                contrastMult = 1.00f;
                bloomBoost = 1.12f;
                warmGold = true;
                break;
            default: // "classic" — restores exact original vanilla values!
                break;
        }

        if (_tColorCurvesManager != null)
        {
            var objs = FindSceneObjects(_tColorCurvesManager);
            var updateScript = _tColorCurvesManager.GetMethod("UpdateScript", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                float oSatA = GetOrSaveFloat(mb, "SaturationA", 1f);
                float oSatB = GetOrSaveFloat(mb, "SaturationB", 1f);
                Color oAmbA = GetOrSaveColor(mb, "AmbientColorA", Color.white);
                Color oAmbB = GetOrSaveColor(mb, "AmbientColorB", Color.white);
                Color oHeroA = GetOrSaveColor(mb, "HeroLightColorA", Color.white);
                Color oHeroB = GetOrSaveColor(mb, "HeroLightColorB", Color.white);

                TrySetFloat(mb, "SaturationA", satOverride >= 0f ? satOverride : oSatA * satMult);
                TrySetFloat(mb, "SaturationB", satOverride >= 0f ? satOverride : oSatB * satMult);

                Color goldAmb = warmGold ? new Color(1.06f, 0.98f, 0.86f, 1f) : Color.white;
                Color goldHero = warmGold ? new Color(1.08f, 0.98f, 0.84f, 1f) : Color.white;
                TrySetColor(mb, "AmbientColorA", Tint(oAmbA, goldAmb));
                TrySetColor(mb, "AmbientColorB", Tint(oAmbB, goldAmb));
                TrySetColor(mb, "HeroLightColorA", Tint(oHeroA, goldHero));
                TrySetColor(mb, "HeroLightColorB", Tint(oHeroB, goldHero));

                if (updateScript != null) try { updateScript.Invoke(mb, null); } catch { }
                n++;
            }
        }

        if (_tColorCorrectionCurves != null)
        {
            var objs = FindSceneObjects(_tColorCorrectionCurves);
            var updateParams = _tColorCorrectionCurves.GetMethod("UpdateParameters", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                float oSat = GetOrSaveFloat(mb, "saturation", 1f);
                TrySetFloat(mb, "saturation", satOverride >= 0f ? satOverride : oSat * satMult);
                if (updateParams != null) try { updateParams.Invoke(mb, null); } catch { }
                n++;
            }
        }

        if (_tBrightnessEffect != null)
        {
            var objs = FindSceneObjects(_tBrightnessEffect);
            var updateProps = _tBrightnessEffect.GetMethod("UpdateProperties", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                float oBri = GetOrSaveFloat(mb, "_Brightness", 1f);
                float oCon = GetOrSaveFloat(mb, "_Contrast", 1f);
                TrySetFloat(mb, "_Brightness", oBri + brightAdd);
                TrySetFloat(mb, "_Contrast", oCon * contrastMult);
                if (updateProps != null) try { updateProps.Invoke(mb, null); } catch { }
                n++;
            }
        }

        if (_tBloomOptimized != null)
        {
            var objs = FindSceneObjects(_tBloomOptimized);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                float oInt = GetOrSaveFloat(mb, "intensity", 0.5f);
                TrySetFloat(mb, "intensity", oInt * bloomBoost);
                n++;
            }
        }

        if (_tCameraShakeManager != null)
        {
            var objs = FindSceneObjects(_tCameraShakeManager);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                float oShake = GetOrSaveFloat(mb, "shakeMultiplier", 1f);
                TrySetFloat(mb, "shakeMultiplier", oShake * shakeMult);
                n++;
            }
        }

        return n;
    }

    static Color Tint(Color baseC, Color mult)
    {
        return new Color(
            Mathf.Clamp01(baseC.r * mult.r),
            Mathf.Clamp01(baseC.g * mult.g),
            Mathf.Clamp01(baseC.b * mult.b),
            baseC.a);
    }

    static int TuneTextureSharpness()
    {
        int n = 0;
        var texs = Resources.FindObjectsOfTypeAll<Texture2D>();
        for (int i = 0; i < texs.Length; i++)
        {
            var t = texs[i];
            if (t == null || t.mipmapCount <= 1) continue;
            if (t.mipMapBias > -0.45f)
            {
                t.mipMapBias = -0.5f;
                n++;
            }
        }
        return n;
    }

    static void LogActiveCameras(string sceneName)
    {
        var cams = Camera.allCameras;
        for (int i = 0; i < cams.Length; i++)
        {
            var c = cams[i];
            if (c == null) continue;
            string rt = c.targetTexture != null
                ? $"{c.targetTexture.name}({c.targetTexture.width}x{c.targetTexture.height})"
                : "screen";
            Debug.Log($"[BENCH] cam scene={sceneName} name={c.name} depth={c.depth:F1} px={c.pixelWidth}x{c.pixelHeight} rt={rt} mask=0x{c.cullingMask:X}");
        }
    }

    // -------------------------------------------------------------------------
    // Snapshot helpers (record original unmodified value once per InstanceID!)
    // -------------------------------------------------------------------------
    static string Key(UnityEngine.Object o, string name) => o.GetInstanceID().ToString() + ":" + name;

    static float GetOrSaveFloat(UnityEngine.Object o, string field, float fallback)
    {
        string k = Key(o, field);
        if (_origFloats.TryGetValue(k, out float v)) return v;
        var f = o.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        float cur = (f != null && f.FieldType == typeof(float)) ? (float)f.GetValue(o) : fallback;
        _origFloats[k] = cur;
        return cur;
    }

    static float GetOrSaveFloatPropOrField(UnityEngine.Object o, string name)
    {
        string k = Key(o, name);
        if (_origFloats.TryGetValue(k, out float v)) return v;
        var f = o.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(float)) { float cur = (float)f.GetValue(o); _origFloats[k] = cur; return cur; }
        var p = o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (p != null && p.PropertyType == typeof(float) && p.CanRead) { float cur = (float)p.GetValue(o); _origFloats[k] = cur; return cur; }
        return float.NaN;
    }

    static Color GetOrSaveColor(UnityEngine.Object o, string field, Color fallback)
    {
        string k = Key(o, field);
        if (_origColors.TryGetValue(k, out Color v)) return v;
        var f = o.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        Color cur = (f != null && f.FieldType == typeof(Color)) ? (Color)f.GetValue(o) : fallback;
        _origColors[k] = cur;
        return cur;
    }

    static int GetOrSaveInt(UnityEngine.Object o, string field, int fallback)
    {
        string k = Key(o, field);
        if (_origInts.TryGetValue(k, out int v)) return v;
        int cur = fallback;
        if (!field.StartsWith("__"))
        {
            var f = o.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null)
            {
                if (f.FieldType == typeof(int)) cur = (int)f.GetValue(o);
                else if (f.FieldType.IsEnum) cur = Convert.ToInt32(f.GetValue(o));
            }
        }
        _origInts[k] = cur;
        return cur;
    }

    static bool GetOrSaveBool(UnityEngine.Object o, string name, bool currentVal)
    {
        string k = Key(o, name);
        if (_origBools.TryGetValue(k, out bool v)) return v;
        _origBools[k] = currentVal;
        return currentVal;
    }

    static void TrySetBool(object target, string field, bool val)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(bool)) f.SetValue(target, val);
    }

    static void TrySetFloat(object target, string field, float val)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(float)) f.SetValue(target, val);
    }

    static void TrySetFloatPropOrField(object target, string name, float val)
    {
        var f = target.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(float)) { f.SetValue(target, val); return; }
        var p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (p != null && p.PropertyType == typeof(float) && p.CanWrite) p.SetValue(target, val);
    }

    static void TrySetColor(object target, string field, Color val)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(Color)) f.SetValue(target, val);
    }

    static void TrySetIntOrEnum(object target, string field, int val)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f == null) return;
        if (f.FieldType == typeof(int)) f.SetValue(target, val);
        else if (f.FieldType.IsEnum) f.SetValue(target, Enum.ToObject(f.FieldType, val));
    }

    static void TrySetProperty(object target, string prop, int val)
    {
        var p = target.GetType().GetProperty(prop, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (p != null && p.CanWrite && p.PropertyType == typeof(int)) p.SetValue(target, val);
    }
}

/// <summary>
/// Drop-in quarter-resolution replacement for Silksong's DarknessCameraEffect.
/// Sized ONCE from Screen.width / 4 x Screen.height / 4 (e.g. 480x300) so it
/// NEVER destroys or reallocates its RenderTexture when CameraRenderScaled
/// adjusts world scale — eliminating black-screen flashes completely!
/// </summary>
public class ScaledDarknessCameraProxy : MonoBehaviour
{
    Camera _mainCamera;
    Camera _camera;
    RenderTexture _camTex;
    int _cutoutProp;
    int _vpProp;
    int _previewProp;
    int _divisor = 4;

    public void Configure(Camera mainCam, Camera darkCam, int cutoutProp, int vpProp, int previewProp, int divisor)
    {
        _mainCamera = mainCam;
        _camera = darkCam;
        _cutoutProp = cutoutProp;
        _vpProp = vpProp;
        _previewProp = previewProp;
        _divisor = Mathf.Max(2, divisor);
    }

    public void EnsureTextureNow()
    {
        if (_mainCamera == null || _camera == null) return;
        _camera.transparencySortMode = _mainCamera.transparencySortMode;
        _camera.fieldOfView = _mainCamera.fieldOfView;
        _camera.rect = new Rect(0f, 0f, 1f, 1f);

        // Size from Screen dimensions (fixed per orientation), NOT mainCamera.pixelWidth,
        // so World Scale changes NEVER destroy/recreate the darkness mask mid-gameplay!
        int tw = Mathf.Max(256, (Screen.width / _divisor / 4) * 4);
        int th = Mathf.Max(160, (Screen.height / _divisor / 4) * 4);

        if (_camTex == null || _camTex.width != tw || _camTex.height != th)
        {
            if (_camTex != null)
            {
                if (_camera.targetTexture == _camTex) _camera.targetTexture = null;
                Destroy(_camTex);
            }
            _camTex = new RenderTexture(tw, th, 0);
            _camTex.filterMode = FilterMode.Bilinear;
            _camTex.hideFlags = HideFlags.DontSave;
            _camTex.name = "DarknessCameraEffect_Quarter_" + GetInstanceID();
            _camera.targetTexture = _camTex;
            Shader.SetGlobalTexture(_cutoutProp, _camTex);
        }
        else if (_camera.targetTexture != _camTex)
        {
            _camera.targetTexture = _camTex;
            Shader.SetGlobalTexture(_cutoutProp, _camTex);
        }
    }

    void OnPreRender()
    {
        if (_mainCamera == null || _camera == null) return;
        EnsureTextureNow();
        Matrix4x4 vp = GL.GetGPUProjectionMatrix(_camera.projectionMatrix, true) * _camera.worldToCameraMatrix;
        Shader.SetGlobalMatrix(_vpProp, vp);
        Shader.SetGlobalFloat(_previewProp, 1f);
    }

    void OnPostRender()
    {
        if (_previewProp != 0)
            Shader.SetGlobalFloat(_previewProp, 0f);
    }

    void OnDestroy()
    {
        if (_camTex != null)
        {
            if (_camera != null && _camera.targetTexture == _camTex)
                _camera.targetTexture = null;
            Destroy(_camTex);
            _camTex = null;
        }
    }
}

/// <summary>
/// Injects native Silksong MenuOptionHorizontal rows into the game's built-in
/// Options → Video → Advanced screen (both Main Menu and Pause Menu) so players
/// can tune World Scale, Visual Preset, Depth Blur, Bloom, Film Grain, and Perf
/// Overlay LIVE in-game with zero restart, matching native font, cursors, touch,
/// gamepad navigation, and sounds.
/// </summary>
public class InGamePerfMenu : MonoBehaviour
{
    const float CHECK_INTERVAL = 0.5f;
    float _nextCheck;
    int _injectedScreenId;

    static Type _tUIManager;
    static Type _tMenuOptionHorizontal;
    static Type _tMenuSetting;
    static Type _tMenuButtonList;
    static Type _tAutoLocalize;

    struct RowSpec
    {
        public string Key;
        public string Title;
        public string[] Values;
        public string[] Labels;
        public Func<string> Getter;
    }

    void Update()
    {
        if (Time.unscaledTime < _nextCheck) return;
        _nextCheck = Time.unscaledTime + CHECK_INTERVAL;

        try
        {
            if (_tUIManager == null)
            {
                _tUIManager = PerformanceTuner.FindType("UIManager");
                _tMenuOptionHorizontal = PerformanceTuner.FindType("UnityEngine.UI.MenuOptionHorizontal") ?? PerformanceTuner.FindType("MenuOptionHorizontal");
                _tMenuSetting = PerformanceTuner.FindType("UnityEngine.UI.MenuSetting") ?? PerformanceTuner.FindType("MenuSetting");
                _tMenuButtonList = PerformanceTuner.FindType("MenuButtonList");
                _tAutoLocalize = PerformanceTuner.FindType("AutoLocalizeTextUI");
            }
            if (_tUIManager == null || _tMenuOptionHorizontal == null) return;

            var uis = PerformanceTuner.FindSceneObjects(_tUIManager);
            if (uis.Length == 0) return;
            var ui = uis[0] as MonoBehaviour;
            if (ui == null) return;

            var fAdv = _tUIManager.GetField("advancedVideoMenuScreen", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var advScreen = fAdv != null ? fAdv.GetValue(ui) as MonoBehaviour : null;
            if (advScreen == null) return;

            int id = advScreen.GetInstanceID();
            if (id == _injectedScreenId) return;

            // Find an existing MenuOptionHorizontal row inside advancedVideoMenuScreen to clone!
            var existingOpts = advScreen.GetComponentsInChildren(_tMenuOptionHorizontal, true);
            if (existingOpts == null || existingOpts.Length == 0) return;

            var templateOpt = existingOpts[0] as MonoBehaviour;
            if (templateOpt == null) return;
            Transform rowParent = templateOpt.transform.parent;
            if (rowParent == null) return;

            // Locate insertion sibling index right after the last existing MenuOptionHorizontal.
            int insertIdx = 0;
            for (int i = 0; i < existingOpts.Length; i++)
            {
                var c = existingOpts[i] as Component;
                if (c != null && c.transform.parent == rowParent)
                    insertIdx = Mathf.Max(insertIdx, c.transform.GetSiblingIndex() + 1);
            }

            var specs = new RowSpec[]
            {
                new RowSpec {
                    Key = "world_scale", Title = "WORLD SCALE",
                    Values = new[] { "dynamic", "60", "65", "75", "85", "100" },
                    Labels = new[] { "DYNAMIC 90", "60% SMOOTH", "65%", "75%", "85%", "100% NATIVE" },
                    Getter = () => PerformanceTuner.WorldScaleMode,
                },
                new RowSpec {
                    Key = "visual_mode", Title = "VISUAL PRESET",
                    Values = new[] { "classic", "vibrant", "boss_clarity", "noir", "golden" },
                    Labels = new[] { "CLASSIC", "VIBRANT", "BOSS CLARITY", "SILK & INK", "GOLDEN" },
                    Getter = () => PerformanceTuner.VisualMode,
                },
                new RowSpec {
                    Key = "blur_quality", Title = "DEPTH BLUR",
                    Values = new[] { "reduced", "full", "off" },
                    Labels = new[] { "REDUCED 240P", "FULL", "OFF" },
                    Getter = () => PerformanceTuner.BlurQuality,
                },
                new RowSpec {
                    Key = "bloom_quality", Title = "BLOOM & GLOW",
                    Values = new[] { "fast", "full", "off" },
                    Labels = new[] { "FAST", "FULL", "OFF" },
                    Getter = () => PerformanceTuner.BloomQuality,
                },
                new RowSpec {
                    Key = "film_grain", Title = "FILM GRAIN",
                    Values = new[] { "clean", "default", "ultra_clean" },
                    Labels = new[] { "CLEAN", "DEFAULT", "ULTRA CLEAN" },
                    Getter = () => PerformanceTuner.FilmGrain,
                },
                new RowSpec {
                    Key = "perf_overlay", Title = "FPS OVERLAY",
                    Values = new[] { "off", "minimal", "detailed" },
                    Labels = new[] { "OFF", "MINIMAL", "DETAILED" },
                    Getter = () => PerfOverlay.GetLiveMode(),
                },
            };

            var addedSelectables = new List<Selectable>();
            for (int i = 0; i < specs.Length; i++)
            {
                var spec = specs[i];
                var clone = Instantiate(templateOpt.gameObject, rowParent, false);
                clone.name = "AndroidPerf_" + spec.Key;
                clone.transform.SetSiblingIndex(insertIdx + i);

                // Strip Silksong's MenuSetting so our row doesn't overwrite Shaders/Particles!
                if (_tMenuSetting != null)
                {
                    var ms = clone.GetComponent(_tMenuSetting);
                    if (ms != null) DestroyImmediate(ms);
                }

                // Strip AutoLocalizeTextUI from cloned labels so our clean title text stays put.
                if (_tAutoLocalize != null)
                {
                    var locs = clone.GetComponentsInChildren(_tAutoLocalize, true);
                    for (int l = 0; l < locs.Length; l++) DestroyImmediate(locs[l]);
                }

                var opt = clone.GetComponent(_tMenuOptionHorizontal) as MonoBehaviour;
                if (opt == null) continue;

                // Identify optionText vs label Text.
                var fOptText = _tMenuOptionHorizontal.GetField("optionText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Text optText = fOptText != null ? fOptText.GetValue(opt) as Text : null;
                var allTexts = clone.GetComponentsInChildren<Text>(true);
                for (int t = 0; t < allTexts.Length; t++)
                {
                    if (allTexts[t] != null && allTexts[t] != optText)
                    {
                        allTexts[t].text = spec.Title;
                        break;
                    }
                }

                // Configure MenuOptionHorizontal fields.
                SetField(opt, "menuSetting", null);
                SetField(opt, "localizeText", false);
                SetField(opt, "applySettingOn", 0); // immediate on Left/Right scroll or click
                SetField(opt, "optionList", spec.Labels);

                int curIdx = Math.Max(0, Array.IndexOf(spec.Values, (spec.Getter() ?? "").ToLowerInvariant()));
                SetField(opt, "selectedOptionIndex", curIdx);
                var mSetOpt = _tMenuOptionHorizontal.GetMethod("SetOptionTo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (mSetOpt != null) try { mSetOpt.Invoke(opt, new object[] { curIdx }); } catch { }
                if (optText != null && curIdx >= 0 && curIdx < spec.Labels.Length)
                    optText.text = spec.Labels[curIdx];

                // Attach live watcher component.
                var watcher = clone.AddComponent<LivePerfOptionWatcher>();
                watcher.Init(opt, _tMenuOptionHorizontal, spec.Key, spec.Values, spec.Labels, spec.Getter, optText);

                var sel = clone.GetComponent<Selectable>();
                if (sel != null) addedSelectables.Add(sel);
            }

            // Tighten vertical spacing slightly if a VerticalLayoutGroup manages this panel
            // so all 10 rows + Back/Reset fit comfortably with zero overflow.
            var vlg = rowParent.GetComponent<VerticalLayoutGroup>();
            bool hasVlg = (vlg != null);
            if (hasVlg)
            {
                if (vlg.spacing > 4f) vlg.spacing = 4f;
                var rt = rowParent as RectTransform;
                if (rt != null) LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
            }
            else
            {
                // Fallback if rows are manually positioned: place cleanly in a vertical stack.
                var templateRt = templateOpt.GetComponent<RectTransform>();
                if (templateRt != null)
                {
                    float rowH = Mathf.Max(42f, templateRt.rect.height * 0.78f);
                    float startY = templateRt.anchoredPosition.y;
                    if (existingOpts.Length >= 2)
                    {
                        var r0 = (existingOpts[0] as Component)?.GetComponent<RectTransform>();
                        var r1 = (existingOpts[1] as Component)?.GetComponent<RectTransform>();
                        if (r0 != null && r1 != null)
                            rowH = Mathf.Clamp(Mathf.Abs(r0.anchoredPosition.y - r1.anchoredPosition.y) * 0.62f, 38f, 64f);
                    }
                    // Reflow all sibling option rows compactly.
                    int rowIdx = 0;
                    for (int c = 0; c < rowParent.childCount; c++)
                    {
                        var ch = rowParent.GetChild(c) as RectTransform;
                        if (ch == null || ch.GetComponent(_tMenuOptionHorizontal) == null) continue;
                        ch.anchoredPosition = new Vector2(ch.anchoredPosition.x, startY - rowIdx * rowH);
                        rowIdx++;
                    }
                }
            }

            // Wire added Selectables into MenuButtonList so gamepad/keyboard Up/Down navigation
            // seamlessly visits all our new rows!
            if (_tMenuButtonList != null && addedSelectables.Count > 0)
            {
                var mbl = advScreen.GetComponentInChildren(_tMenuButtonList, true);
                if (mbl != null) RegisterWithMenuButtonList(mbl, addedSelectables);
            }

            _injectedScreenId = id;
            Debug.Log($"[InGamePerfMenu] injected {addedSelectables.Count} live rows into advancedVideoMenuScreen (hasVlg={hasVlg} parent={rowParent.name})");
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[InGamePerfMenu] injection error: " + ex.Message);
        }
    }

    static void RegisterWithMenuButtonList(Component mbl, List<Selectable> added)
    {
        var fEntries = _tMenuButtonList.GetField("entries", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fEntries == null) return;
        Array oldArr = fEntries.GetValue(mbl) as Array;
        if (oldArr == null) return;

        Type entryType = oldArr.GetType().GetElementType();
        if (entryType == null) return;
        var fSel = entryType.GetField("selectable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var fForce = entryType.GetField("forceEnable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fSel == null) return;

        // Insert right after the last MenuOptionHorizontal entry (before Back / Reset Defaults).
        int insertAt = oldArr.Length;
        for (int i = oldArr.Length - 1; i >= 0; i--)
        {
            object e = oldArr.GetValue(i);
            var s = e != null ? fSel.GetValue(e) as Selectable : null;
            if (s != null && s.GetComponent(_tMenuOptionHorizontal) != null)
            {
                insertAt = i + 1;
                break;
            }
        }

        Array newArr = Array.CreateInstance(entryType, oldArr.Length + added.Count);
        for (int i = 0; i < insertAt; i++) newArr.SetValue(oldArr.GetValue(i), i);
        for (int j = 0; j < added.Count; j++)
        {
            object ne = Activator.CreateInstance(entryType);
            fSel.SetValue(ne, added[j]);
            if (fForce != null && fForce.FieldType == typeof(bool)) fForce.SetValue(ne, true);
            newArr.SetValue(ne, insertAt + j);
        }
        for (int i = insertAt; i < oldArr.Length; i++) newArr.SetValue(oldArr.GetValue(i), i + added.Count);

        fEntries.SetValue(mbl, newArr);
        var mSetup = _tMenuButtonList.GetMethod("SetupActive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (mSetup != null) try { mSetup.Invoke(mbl, null); } catch { }
    }

    static void SetField(object target, string name, object val)
    {
        var f = target.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f == null) return;
        if (val != null && f.FieldType.IsEnum && val is int iv)
            f.SetValue(target, Enum.ToObject(f.FieldType, iv));
        else
            f.SetValue(target, val);
    }
}

/// <summary>
/// Attached to each injected in-game menu row. Watches MenuOptionHorizontal.selectedOptionIndex
/// ONLY while the Advanced Video menu is actively open (zero gameplay CPU cost) and triggers
/// PerformanceTuner.SetLiveOption immediately when the player scrolls Left/Right or taps.
/// </summary>
public class LivePerfOptionWatcher : MonoBehaviour
{
    MonoBehaviour _opt;
    FieldInfo _fIdx;
    MethodInfo _mSetOpt;
    string _key;
    string[] _values;
    string[] _labels;
    Func<string> _getter;
    Text _optText;
    int _lastIdx = -1;

    public void Init(MonoBehaviour opt, Type optType, string key, string[] values, string[] labels, Func<string> getter, Text optText)
    {
        _opt = opt;
        _fIdx = optType.GetField("selectedOptionIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _mSetOpt = optType.GetMethod("SetOptionTo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _key = key;
        _values = values;
        _labels = labels;
        _getter = getter;
        _optText = optText;
        SyncFromLiveState();
    }

    void OnEnable()
    {
        SyncFromLiveState();
    }

    void SyncFromLiveState()
    {
        if (_opt == null || _fIdx == null || _getter == null) return;
        string cur = (_getter() ?? "").ToLowerInvariant();
        int idx = Array.IndexOf(_values, cur);
        if (idx < 0) idx = 0;
        _lastIdx = idx;
        _fIdx.SetValue(_opt, idx);
        if (_mSetOpt != null) try { _mSetOpt.Invoke(_opt, new object[] { idx }); } catch { }
        if (_optText != null && idx < _labels.Length) _optText.text = _labels[idx];
    }

    void LateUpdate()
    {
        if (_opt == null || _fIdx == null) return;
        int cur = (int)_fIdx.GetValue(_opt);
        if (cur == _lastIdx) return;
        if (cur < 0 || cur >= _values.Length) return;

        _lastIdx = cur;
        if (_optText != null && cur < _labels.Length) _optText.text = _labels[cur];
        PerformanceTuner.SetLiveOption(_key, _values[cur]);
    }
}
#endif
