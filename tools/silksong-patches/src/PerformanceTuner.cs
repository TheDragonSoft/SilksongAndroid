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
    static string _graphicsPreset;   // "balanced", "performance", "quality", "original", "custom"
    static string _shaderQuality;    // "mobile" (ShaderQualities.Low), "high"
    static string _graphicsTier;     // "auto", "very_low", "low", "medium", "high"
    static string _worldScaleMode;   // "dynamic", "60", "65", "75", "85", "100"
    static string _blurQuality;      // "fast_bg", "reduced", "full", "off"
    static string _bloomQuality;     // "full", "fast", "off"
    static string _filmGrain;        // "default", "clean", "ultra_clean"
    static int _particleDensity;     // 100, 75, 50, 25
    static string _visualMode;       // "classic", "vibrant", "boss_clarity", "noir", "golden"
    static bool _crispTextures;
    static bool _perfLog;
    static int _targetFpsSetting;

    public static event Action LiveOptionsChanged;

    // Baseline snapshots keyed by "<Id>:<Field>" so persistent DontDestroyOnLoad
    // components never compound across room transitions.
    static readonly Dictionary<string, object> _orig = new Dictionary<string, object>();
    static readonly Dictionary<string, object> _lastWritten = new Dictionary<string, object>();
    static bool _visualPresetApplied;
    static bool _particlesScaled;
    static bool _inEffectsCallback;
    static Shader _batchableGrassShader;
    static bool _batchableGrassLookedUp;

    internal const BindingFlags BF_INST = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    internal const BindingFlags BF_STAT = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    // Cached reflection handles (resolved once).
    static bool _typesResolved;
    static AndroidJavaClass _gameActivityClass;
    static bool _adpfBridgeFailed;
    int _adpfFrameCounter;
    float _adpfPeakDt;
    bool _wasGameplay;
    bool _isMenuScene = true;

    // Smooth 5-step Dynamic World Scale: starts crisp at 90% (1728x1080 on Tab A9+)
    // and quickly scales up to 100% native when headroom exists, or gently steps
    // down on heavy scenes while keeping HUD/menus 100% native resolution.
    static readonly float[] DynamicScaleSteps = { 1.00f, 0.90f, 0.80f, 0.72f, 0.65f };
    int _dynStepIdx = 1; // start gameplay at 90%; steps up to 100% or down smoothly
    bool _dynInitializedGameplay;
    float _dynEmaMs = 11.0f;
    float _dynLastChangeTime;
    int _dynSampleCount;
    int _lastAppliedWorldW = -1;
    int _lastAppliedWorldH = -1;

    static Type _tPlatform;
    static Type _tPerfGate;
    static Type _tGameManager;
    static Type _tCameraRenderScaled;
    static Type _tDarknessCameraEffect;
    static Type _tLightBlurredBackground;
    static Type _tLightBlur;
    static Type _tGrabPassBatcher;
    static Type _tBloomOptimized;
    static Type _tBlurManager;
    static Type _tBlurPlane;
    static Type _tCameraBlurPlane;
    static Type _tFastNoise;
    static Type _tNewCameraNoise;
    static Type _tUberPostprocess;
    static Type _tGameCameraTextureDisplay;
    static Type _tPlanarRealtimeReflection;
    static Type _tDebandEffect;
    static Type _tVignetteCA;
    static Type _tColorCurvesManager;
    static Type _tColorCorrectionCurves;
    static Type _tBrightnessEffect;
    static Type _tCameraShakeManager;

    public static string GraphicsPreset => _graphicsPreset;
    public static string WorldScaleMode => _worldScaleMode;
    public static string GraphicsTier => _graphicsTier;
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
            _graphicsPreset = (SilksongPatches.Settings.GetString("graphics_preset", "balanced") ?? "balanced").ToLowerInvariant();
            _shaderQuality = (SilksongPatches.Settings.GetString("shader_quality", _perfBoost ? "mobile" : "high") ?? "mobile").ToLowerInvariant();
            _graphicsTier = (SilksongPatches.Settings.GetString("graphics_tier", "auto") ?? "auto").ToLowerInvariant();
            _worldScaleMode = (SilksongPatches.Settings.GetString("world_scale", "dynamic") ?? "dynamic").ToLowerInvariant();
            _blurQuality = (SilksongPatches.Settings.GetString("blur_quality", _perfBoost ? "fast_bg" : "full") ?? "fast_bg").ToLowerInvariant();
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

            string cfg = $"boost={_perfBoost} tier={_graphicsTier} shader={_shaderQuality} world_scale={_worldScaleMode} "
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
            string dir = Application.persistentDataPath;
            string ov = Path.Combine(dir, "in-game-overrides.txt");
            if (!File.Exists(ov)) return;
            string gs = Path.Combine(dir, "game-settings.txt");
            if (File.Exists(gs) && File.GetLastWriteTimeUtc(ov) <= File.GetLastWriteTimeUtc(gs)) return;

            bool? po = null;
            string pm = null;
            foreach (var raw in File.ReadAllLines(ov))
            {
                int idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                string k = raw.Substring(0, idx).Trim();
                string v = raw.Substring(idx + 1).Trim().ToLowerInvariant();
                switch (k)
                {
                    case "graphics_preset": _graphicsPreset = v; break;
                    case "world_scale": _worldScaleMode = v; break;
                    case "graphics_tier": _graphicsTier = v; break;
                    case "shader_quality": _shaderQuality = v; break;
                    case "visual_mode": _visualMode = v; break;
                    case "blur_quality": _blurQuality = v; break;
                    case "bloom_quality": _bloomQuality = v; break;
                    case "film_grain": _filmGrain = v; break;
                    case "particle_density":
                        if (int.TryParse(v, out int pd)) _particleDensity = Mathf.Clamp(pd, 10, 100);
                        break;
                    case "perf_overlay": po = (v == "true"); break;
                    case "perf_overlay_mode": pm = v; break;
                }
            }
            if (po.HasValue)
                PerfOverlay.SetLiveMode(!po.Value ? "off" : (pm == "minimal" ? "minimal" : "detailed"));
            Debug.Log("[PerformanceTuner] loaded newer in-game overrides from file");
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
        ResolveTypesOnce();

        switch (key)
        {
            case "graphics_preset":
                ApplyLiveGraphicsPreset(value);
                break;

            case "world_scale":
                _worldScaleMode = value;
                _graphicsPreset = "custom";
                if (_instance != null)
                {
                    _instance._dynInitializedGameplay = false;
                    _instance._lastAppliedWorldW = -1;
                    _instance._lastAppliedWorldH = -1;
                    _instance.TuneWorldScale(SceneManager.GetActiveScene().name, true);
                }
                break;

            case "graphics_tier":
                _graphicsTier = value;
                _graphicsPreset = "custom";
                if (_instance != null)
                {
                    TunePlatformGraphicsTier(true);
                    TuneGameSettings();
                    TuneBloom();
                    TuneFilmGrainAndPostFx();
                    TuneVisualMode();
                    TuneUberPostprocess();
                    TunePlanarReflections();
                }
                break;

            case "visual_mode":
                _visualMode = value;
                if (_instance != null) { TuneVisualMode(); TuneUberPostprocess(); }
                break;

            case "blur_quality":
                _blurQuality = value;
                _graphicsPreset = "custom";
                if (_instance != null) TuneBlur();
                break;

            case "bloom_quality":
                _bloomQuality = value;
                _graphicsPreset = "custom";
                if (_instance != null) { TuneBloom(); TuneVisualMode(); TuneUberPostprocess(); }
                break;

            case "film_grain":
                _filmGrain = value;
                _graphicsPreset = "custom";
                if (_instance != null) { TuneGameSettings(); TuneFilmGrainAndPostFx(); TuneUberPostprocess(); }
                break;

            case "perf_overlay":
                PerfOverlay.SetLiveMode(value);
                break;
        }

        WriteInGameOverridesFile();
        try { LiveOptionsChanged?.Invoke(); } catch { }
        Debug.Log($"[PerformanceTuner] live option {key} -> {value}");
    }

    static void ApplyLiveGraphicsPreset(string preset)
    {
        _graphicsPreset = preset;
        switch (preset)
        {
            case "performance":
                _perfBoost = true;
                _worldScaleMode = "dynamic";
                _graphicsTier = "very_low";
                _shaderQuality = "mobile";
                _blurQuality = "fast_bg";
                _bloomQuality = "off";
                _filmGrain = "ultra_clean";
                _particleDensity = 50;
                break;

            case "balanced":
                _perfBoost = true;
                _worldScaleMode = "dynamic";
                _graphicsTier = "auto";
                _shaderQuality = "mobile";
                _blurQuality = "fast_bg";
                _bloomQuality = "fast";
                _filmGrain = "clean";
                _particleDensity = 100;
                break;

            case "quality":
                _perfBoost = true;
                _worldScaleMode = "100";
                _graphicsTier = "medium";
                _shaderQuality = "mobile";
                _blurQuality = "reduced";
                _bloomQuality = "fast";
                _filmGrain = "clean";
                _particleDensity = 100;
                break;

            case "original":
                _perfBoost = false;
                _worldScaleMode = "100";
                _graphicsTier = "high";
                _shaderQuality = "high";
                _blurQuality = "full";
                _bloomQuality = "full";
                _filmGrain = "default";
                _particleDensity = 100;
                break;

            default:
                return;
        }

        if (_instance != null)
        {
            _instance._dynInitializedGameplay = false;
            _instance._lastAppliedWorldW = -1;
            _instance._lastAppliedWorldH = -1;
            TunePlatformGraphicsTier(true);
            TuneGameSettings();
            _instance.TuneWorldScale(SceneManager.GetActiveScene().name, true);
            TuneCameraFlags();
            TuneBlur();
            TuneBloom();
            TuneFilmGrainAndPostFx();
            TuneParticles();
            TuneVisualMode();
            TuneUberPostprocess();
            TunePlanarReflections();
        }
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
                $"graphics_preset={_graphicsPreset}\n" +
                $"world_scale={_worldScaleMode}\n" +
                $"graphics_tier={_graphicsTier}\n" +
                $"shader_quality={_shaderQuality}\n" +
                $"visual_mode={_visualMode}\n" +
                $"blur_quality={_blurQuality}\n" +
                $"bloom_quality={_bloomQuality}\n" +
                $"film_grain={_filmGrain}\n" +
                $"particle_density={_particleDensity}\n" +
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
            QualitySettings.asyncUploadTimeSlice = Math.Max(QualitySettings.asyncUploadTimeSlice, 4);
            QualitySettings.asyncUploadBufferSize = Math.Max(QualitySettings.asyncUploadBufferSize, 16);

            // Eliminate expensive managed stack-trace captures on Debug.Log / Debug.LogWarning.
            try
            {
                Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
                Application.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
            }
            catch { }

            try
            {
                if (GarbageCollector.isIncremental)
                {
                    // 0.6 ms micro-slice keeps Boehm GC well inside the 11.1 ms 90 Hz frame budget.
                    GarbageCollector.incrementalTimeSliceNanoseconds = 600_000UL;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PerformanceTuner] incremental GC slice tune skipped: " + ex.Message);
            }
        }

        int tier = ResolveEffectiveTierInt();
        Shader.globalMaximumLOD = TierToShaderLod(tier);

        if (_shaderQuality == "mobile")
        {
            try { PlayerPrefs.SetInt("ShaderQuality", 0); } catch { }
        }

        if (_crispTextures)
        {
            QualitySettings.globalTextureMipmapLimit = 0;
        }
    }

    static int ResolveEffectiveTierInt()
    {
        switch (_graphicsTier)
        {
            case "very_low": return 0; // VeryLow (LOD 700)
            case "low":      return 1; // Low / Switch handheld (LOD 800)
            case "medium":   return 2; // Medium (LOD 900)
            case "high":     return 3; // High / Desktop (LOD 1000)
            default:         return _perfBoost ? 1 : 3; // Auto -> Switch Low when 90 FPS boost is on
        }
    }

    static int TierToShaderLod(int tier)
    {
        switch (tier)
        {
            case 0:  return 700;
            case 1:  return 800;
            case 2:  return 900;
            default: return 1000;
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

        // 0) Pause-transition incremental GC drain: spend 5 ms cleaning the heap when
        //    the player pauses so active gameplay keeps its 0.5 ms micro-slice clean.
        bool inGameplay = !_isMenuScene && Time.timeScale > 0.01f;
        if (_perfBoost)
        {
            if (_wasGameplay && !inGameplay)
            {
                try
                {
                    if (GarbageCollector.isIncremental)
                        GarbageCollector.CollectIncremental(5_000_000UL);
                }
                catch { }
            }
            _wasGameplay = inGameplay;
        }

        // 1) ADPF PerformanceHintManager fallback heartbeat (~6 Hz) ONLY when
        //    FrameDeadlineHint is not already feeding real CPU+GPU frame durations.
        if (_perfBoost && !_adpfBridgeFailed && !FrameDeadlineHint.IsReportingAdpf)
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
                _dynEmaMs = _dynEmaMs * 0.90f + ms * 0.10f;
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
        if (_isMenuScene) return;

        float now = Time.unscaledTime;
        float targetFps = GetEffectiveTargetFps();
        float budgetMs = 1000f / targetFps;

        // Tighter step-down (112%) to prevent dips below 90 FPS and faster step-up
        // (78%, 3.5s cooldown) so rooms with headroom quickly reach crisp 100% native!
        float highThresh = budgetMs * 1.12f;
        float lowThresh = budgetMs * 0.78f;

        if (_dynEmaMs > highThresh && _dynStepIdx < DynamicScaleSteps.Length - 1 && (now - _dynLastChangeTime) >= 1.5f)
        {
            _dynStepIdx++;
            _dynLastChangeTime = now;
            ApplyWorldScaleFraction(DynamicScaleSteps[_dynStepIdx], "dynamic_down");
        }
        else if (_dynEmaMs < lowThresh && _dynStepIdx > 0 && (now - _dynLastChangeTime) >= 3.5f)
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
                    GarbageCollector.CollectIncremental(5_000_000UL);
            }
            catch { }
        }
    }

    void OnSceneLoaded(Scene s, LoadSceneMode mode)
    {
        _isMenuScene = s.name != null && s.name.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0;
        StartCoroutine(ApplySceneTuningNextFrame(s.name));
    }

    IEnumerator ApplySceneTuningNextFrame(string sceneName)
    {
        yield return null;
        try
        {
            ResolveTypesOnce();
            WirePerfGateOnce();
            int touched = 0;
            touched += TunePlatformGraphicsTier(false);
            touched += TuneGameSettings();
            touched += TuneWorldScale(sceneName, false);
            touched += TuneCameraFlags();
            touched += TuneDarknessCamera();
            touched += TuneBlur();
            touched += TuneGrabPassBatcher();
            touched += TuneBloom();
            touched += TuneFilmGrainAndPostFx();
            touched += TuneParticles();
            touched += TuneVisualMode();
            touched += TuneUberPostprocess();
            touched += TunePlanarReflections();
            touched += TuneGrassMaterials();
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
        _tPlatform = FindType("Platform");
        _tPerfGate = FindType("SilksongPerfGate");
        _tGameManager = FindType("GameManager");
        _tCameraRenderScaled = FindType("CameraRenderScaled");
        _tDarknessCameraEffect = FindType("DarknessCameraEffect");
        _tLightBlurredBackground = FindType("LightBlurredBackground");
        _tLightBlur = FindType("LightBlur");
        _tGrabPassBatcher = FindType("GrabPassBatcher");
        _tBloomOptimized = FindType("BloomOptimized");
        _tBlurManager = FindType("BlurManager");
        _tBlurPlane = FindType("BlurPlane");
        _tCameraBlurPlane = FindType("CameraBlurPlane");
        _tFastNoise = FindType("UnityStandardAssets.ImageEffects.FastNoise");
        _tNewCameraNoise = FindType("NewCameraNoise");
        _tUberPostprocess = FindType("UberPostprocess");
        _tGameCameraTextureDisplay = FindType("GameCameraTextureDisplay");
        _tPlanarRealtimeReflection = FindType("PlanarRealtimeReflection");
        _tDebandEffect = FindType("DebandEffect");
        _tVignetteCA = FindType("UnityStandardAssets.ImageEffects.VignetteAndChromaticAberration");
        _tColorCurvesManager = FindType("ColorCurvesManager");
        _tColorCorrectionCurves = FindType("UnityStandardAssets.ImageEffects.ColorCorrectionCurves");
        _tBrightnessEffect = FindType("BrightnessEffect");
        _tCameraShakeManager = FindType("CameraShakeManager");
    }

    static bool _perfGateWired;
    static void WirePerfGateOnce()
    {
        if (_perfGateWired || _tPerfGate == null) return;
        _perfGateWired = true;
        try
        {
            var fCb = _tPerfGate.GetField("OnEffectsApplied", BF_STAT);
            if (fCb != null && fCb.FieldType == typeof(Action))
                fCb.SetValue(null, (Action)OnGameEffectsApplied);
            UpdatePerfGateBlurDiv();
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[PerformanceTuner] PerfGate wire skipped: " + ex.Message);
        }
    }

    static void UpdatePerfGateBlurDiv()
    {
        if (_tPerfGate == null) return;
        try
        {
            var fDiv = _tPerfGate.GetField("BlurDownsampleDiv", BF_STAT);
            if (fDiv != null && fDiv.FieldType == typeof(int))
            {
                int div = (_blurQuality == "fast_bg" || _blurQuality == "reduced") ? 4 : 1;
                fDiv.SetValue(null, div);
            }
        }
        catch { }
    }

    static void OnGameEffectsApplied()
    {
        if (_inEffectsCallback) return;
        _inEffectsCallback = true;
        try
        {
            TuneBloom();
            TuneFilmGrainAndPostFx();
            TuneVisualMode();
            TuneUberPostprocess();
            TuneCameraFlags();
        }
        catch { }
        finally
        {
            _inEffectsCallback = false;
        }
    }

    // -------------------------------------------------------------------------
    // 0. Team Cherry's Built-In Switch/Handheld Platform.GraphicsTiers
    // -------------------------------------------------------------------------
    static int TunePlatformGraphicsTier(bool force)
    {
        int wantTier = ResolveEffectiveTierInt();
        Shader.globalMaximumLOD = TierToShaderLod(wantTier);

        if (_tPlatform == null) return 0;
        try
        {
            var pCur = _tPlatform.GetProperty("Current", BF_STAT);
            object platform = pCur != null ? pCur.GetValue(null) : null;
            if (platform == null) return 0;

            var pTier = _tPlatform.GetProperty("GraphicsTier", BF_INST);
            int curTier = pTier != null ? Convert.ToInt32(pTier.GetValue(platform)) : -1;
            if (!force && curTier == wantTier) return 0;

            var mChange = _tPlatform.GetMethod("ChangeGraphicsTier", BF_INST);
            if (mChange != null)
            {
                var parms = mChange.GetParameters();
                if (parms.Length == 2)
                {
                    object enumVal = Enum.ToObject(parms[0].ParameterType, wantTier);
                    mChange.Invoke(platform, new object[] { enumVal, true });
                    Debug.Log($"[PerformanceTuner] Platform.GraphicsTier {curTier} -> {wantTier} (ShaderLOD={Shader.globalMaximumLOD})");
                    return 1;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[PerformanceTuner] ChangeGraphicsTier skipped: " + ex.Message);
        }
        return 0;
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
        // Only use UnsafeInstance (never instance, which logs an error before GameManager exists!).
        var pUnsafe = _tGameManager.GetProperty("UnsafeInstance", BF_STAT);
        object gm = pUnsafe != null ? pUnsafe.GetValue(null) : null;
        var fGs = gm != null ? _tGameManager.GetField("gameSettings", BF_INST) : null;
        object gs = fGs != null ? fGs.GetValue(gm) : null;
        if (gs == null) return 0;

        int n = 0;
        if (_shaderQuality == "mobile" || _shaderQuality == "high")
        {
            SetField(gs, "shaderQuality", _shaderQuality == "mobile" ? 0 : 1);
            n++;
        }

        int origDith = GetOrig(gs, "dithering", ReadField(gs, "dithering", 1));
        bool origNoise = GetOrig(gs, "cameraNoise", ReadField(gs, "cameraNoise", true));
        SetField(gs, "dithering", _filmGrain == "ultra_clean" ? 0 : origDith);
        SetField(gs, "cameraNoise", _filmGrain == "default" ? origNoise : false);

        // Engage Silksong's native ReduceParticleEffects system when particle density is
        // reduced or on Switch Low / VeryLow graphics tier.
        int origParticleLvl = GetOrig(gs, "particleEffectsLevel", ReadField(gs, "particleEffectsLevel", 1));
        int wantParticleLvl = (_particleDensity < 100 || ResolveEffectiveTierInt() <= 1) ? 0 : origParticleLvl;
        int curParticleLvl = ReadField(gs, "particleEffectsLevel", origParticleLvl);
        if (curParticleLvl != wantParticleLvl)
        {
            SetField(gs, "particleEffectsLevel", wantParticleLvl);
            var mRefresh = _tGameManager.GetMethod("RefreshParticleSystems", BF_INST);
            if (mRefresh != null) try { mRefresh.Invoke(gm, null); } catch { }
            n++;
        }
        return n + 1;
    }

    // Strip hidden MSAA / HDR / native dynamic-res flags across all cameras (e.g. HudCamera MSAA).
    static int TuneCameraFlags()
    {
        if (!_perfBoost) return 0;
        int n = 0;
        foreach (var c in UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (c == null) continue;
            if (c.allowMSAA) { c.allowMSAA = false; n++; }
            if (c.allowHDR) { c.allowHDR = false; n++; }
            if (c.allowDynamicResolution) { c.allowDynamicResolution = false; n++; }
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
        var resField = _tCameraRenderScaled.GetField("Resolution", BF_STAT);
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
        var fW = tScreenRes.GetField("Width", BF_INST);
        var fH = tScreenRes.GetField("Height", BF_INST);
        if (fW != null && fH != null)
        {
            fW.SetValue(boxed, w);
            fH.SetValue(boxed, h);
            resField.SetValue(null, boxed);
        }

        var crsObjs = FindSceneObjects(_tCameraRenderScaled);
        int activeApply = 0;
        var fApplyTo = _tCameraRenderScaled.GetField("applyTo", BF_INST);
        for (int i = 0; i < crsObjs.Length; i++)
        {
            var mb = crsObjs[i] as MonoBehaviour;
            if (mb == null) continue;
            var applyObj = fApplyTo != null ? fApplyTo.GetValue(mb) as MonoBehaviour : null;
            if (w > 0 && h > 0)
            {
                GetOrig(mb, "__enabled", mb.enabled);
                if (!mb.enabled) SetEnabled(mb, true);
                if (applyObj != null)
                {
                    GetOrig(applyObj, "__enabled", applyObj.enabled);
                    if (!applyObj.enabled) SetEnabled(applyObj, true);
                    var applyCamField = applyObj.GetType().GetField("camera", BF_INST);
                    var applyCam = applyCamField != null ? applyCamField.GetValue(applyObj) as Camera : applyObj.GetComponent<Camera>();
                    if (applyCam != null && applyCam.isActiveAndEnabled) activeApply++;
                }
            }
            else
            {
                if (_orig.TryGetValue(Key(mb, "__enabled"), out var om) && om is bool ob) SetEnabled(mb, ob);
                if (applyObj != null && _orig.TryGetValue(Key(applyObj, "__enabled"), out var oa) && oa is bool oab) SetEnabled(applyObj, oab);
            }
        }

        if (_perfLog)
            Debug.Log($"[BENCH] world_scale reason={reason} frac={frac:F2} target={w}x{h} screen={Screen.width}x{Screen.height} crs={crsObjs.Length} apply_active={activeApply}");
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

        var fMainCam = _tDarknessCameraEffect.GetField("mainCamera", BF_INST);
        var fCam = _tDarknessCameraEffect.GetField("camera", BF_INST);
        var fCamTex = _tDarknessCameraEffect.GetField("camTex", BF_INST);
        var fCutout = _tDarknessCameraEffect.GetField("_darknessCutoutProp", BF_STAT);
        var fVp = _tDarknessCameraEffect.GetField("_darknessCameraVpProp", BF_STAT);
        var fPreview = _tDarknessCameraEffect.GetField("_previewLerpProp", BF_STAT);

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
    //    CRITICAL: "fast_bg" keeps LightBlurredBackground ENABLED at 180p while
    //    disabling its LightBlur post-effect (0 blur passes, 45x fewer parallax
    //    pixels, hardware bilinear depth blur, and main camera farClipPlane stays
    //    clipped so distant parallax is NEVER redrawn at full native resolution!).
    // -------------------------------------------------------------------------
    static int TuneBlur()
    {
        int n = 0;
        bool disableAll = (_blurQuality == "off");
        bool fastBg = (_blurQuality == "fast_bg");
        bool reduced = (_blurQuality == "reduced");
        UpdatePerfGateBlurDiv();

        if (_tLightBlurredBackground != null)
        {
            var mAspect = _tLightBlurredBackground.GetMethod("OnCameraAspectChanged", BF_INST);
            var fLightBlur = _tLightBlurredBackground.GetField("lightBlur", BF_INST);
            var fBgCam = _tLightBlurredBackground.GetField("backgroundCamera", BF_INST);
            foreach (MonoBehaviour mb in FindSceneObjects(_tLightBlurredBackground))
            {
                if (mb == null) continue;
                int curH = ReadField(mb, "renderTextureHeight", 540);
                int origH = GetOrig(mb, "renderTextureHeight", curH);
                int origPasses = GetOrig(mb, "passGroupCount", ReadField(mb, "passGroupCount", 2));
                if (disableAll) { if (mb.enabled) { SetEnabled(mb, false); n++; } continue; }

                int wantH = fastBg ? 180
                    : (reduced ? Mathf.Min(origH > 0 ? origH : 240, 240) : (origH > 0 ? origH : 540));
                int wantPasses = (fastBg || reduced) ? 1 : Mathf.Max(1, origPasses);
                SetProp(mb, "PassGroupCount", wantPasses);
                SetField(mb, "passGroupCount", wantPasses);
                if (!mb.enabled) SetEnabled(mb, true);
                if (curH != wantH)
                {
                    SetProp(mb, "RenderTextureHeight", wantH);
                    SetField(mb, "renderTextureHeight", wantH);
                    if (mAspect != null && Screen.height > 0)
                        try { mAspect.Invoke(mb, new object[] { (float)Screen.width / Screen.height }); } catch { }
                }

                // Disable LightBlur in fast_bg mode for zero-pass bilinear low-res background!
                Behaviour lb = fLightBlur != null ? fLightBlur.GetValue(mb) as Behaviour : null;
                if (lb == null && fBgCam != null && _tLightBlur != null)
                {
                    var bgCam = fBgCam.GetValue(mb) as Camera;
                    if (bgCam != null) lb = bgCam.GetComponent(_tLightBlur) as Behaviour;
                }
                if (lb != null)
                {
                    bool wantLb = !fastBg;
                    if (lb.enabled != wantLb) lb.enabled = wantLb;
                }
                n++;
            }
        }

        if (_tCameraBlurPlane != null)
        {
            foreach (MonoBehaviour mb in FindSceneObjects(_tCameraBlurPlane))
            {
                if (mb == null) continue;
                bool origEn = GetOrig(mb, "__enabled", mb.enabled);
                float origSp = GetOrig(mb, "Spacing", ReadFloatPropOrField(mb, "Spacing"));
                SetEnabled(mb, !disableAll && origEn);
                if (!disableAll && !float.IsNaN(origSp))
                {
                    float v = (fastBg || reduced) ? origSp * 0.5f : origSp;
                    SetField(mb, "Spacing", v);
                    SetProp(mb, "Spacing", v);
                    _lastWritten[Key(mb, "Spacing")] = v;
                }
                n++;
            }
        }

        if (_tBlurPlane != null)
        {
            var setVis = _tBlurPlane.GetMethod("SetPlaneVisibility", BF_INST);
            foreach (MonoBehaviour mb in FindSceneObjects(_tBlurPlane))
            {
                if (mb == null) continue;
                var mr = mb.GetComponent<MeshRenderer>();
                bool origVis = GetOrig(mb, "__mr_enabled", mr != null && mr.enabled);
                bool vis = !disableAll && origVis;
                if (setVis != null) try { setVis.Invoke(mb, new object[] { vis }); } catch { }
                if (mr != null) mr.enabled = vis;
                _lastWritten[Key(mb, "__mr_enabled")] = vis;
                n++;
            }
        }

        if (_tBlurManager != null)
        {
            foreach (MonoBehaviour mb in FindSceneObjects(_tBlurManager))
            {
                if (mb == null) continue;
                bool origEn = GetOrig(mb, "__enabled", mb.enabled);
                int origBase = GetOrig(mb, "baseHeight", ReadField(mb, "baseHeight", 540));
                SetEnabled(mb, !disableAll && origEn);
                if (!disableAll)
                {
                    int wantBase = fastBg ? 180 : (reduced ? Mathf.Min(origBase > 0 ? origBase : 240, 240) : origBase);
                    SetField(mb, "baseHeight", wantBase);
                }
                n++;
            }
        }
        return n;
    }

    static int TuneGrabPassBatcher()
    {
        if (!_perfBoost || _blurQuality == "full" || _tGrabPassBatcher == null) return 0;
        var fBatches = _tGrabPassBatcher.GetField("_activeBatches", BF_STAT);
        var dict = fBatches != null ? fBatches.GetValue(null) as IDictionary : null;
        if (dict == null || dict.Count == 0) return 0;

        int n = 0;
        foreach (DictionaryEntry entry in dict)
        {
            object batch = entry.Value;
            if (batch == null) continue;
            var fGo = batch.GetType().GetField("BatchRenderer", BF_INST);
            var go = fGo != null ? fGo.GetValue(batch) as GameObject : null;
            if (go != null && go.activeSelf) { go.SetActive(false); n++; }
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
        foreach (MonoBehaviour mb in FindSceneObjects(_tBloomOptimized))
        {
            if (mb == null) continue;
            bool origEn = GetOrig(mb, "__enabled", mb.enabled);
            int origRes = GetOrig(mb, "resolution", ReadField(mb, "resolution", 1));
            int origIter = GetOrig(mb, "blurIterations", ReadField(mb, "blurIterations", 2));
            SetEnabled(mb, _bloomQuality != "off" && origEn);
            if (_bloomQuality != "off")
            {
                int iter = _bloomQuality == "fast" ? 1 : origIter;
                SetField(mb, "resolution", _bloomQuality == "fast" ? 0 : origRes);
                SetField(mb, "blurIterations", iter);
                SetProp(mb, "BlurIterations", iter);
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
        bool clean = (_filmGrain == "clean" || _filmGrain == "ultra_clean"), ultra = (_filmGrain == "ultra_clean");

        if (_tFastNoise != null)
            foreach (MonoBehaviour mb in FindSceneObjects(_tFastNoise))
                if (mb != null) { SetEnabled(mb, !clean && GetOrig(mb, "__enabled", mb.enabled)); n++; }

        if (_tNewCameraNoise != null)
            foreach (MonoBehaviour mb in FindSceneObjects(_tNewCameraNoise))
                if (mb != null) { SetEnabled(mb, !clean && GetOrig(mb, "__enabled", mb.enabled)); n++; }

        if (clean || ultra)
            Shader.DisableKeyword("DITHERING_NOISE");

        if (_tDebandEffect != null)
            foreach (MonoBehaviour mb in FindSceneObjects(_tDebandEffect))
                if (mb != null) { SetEnabled(mb, !ultra && GetOrig(mb, "__enabled", mb.enabled)); n++; }

        if (_tVignetteCA != null)
            foreach (MonoBehaviour mb in FindSceneObjects(_tVignetteCA))
            {
                if (mb == null) continue;
                float origCa = GetOrig(mb, "chromaticAberration", ReadField(mb, "chromaticAberration", 0f));
                float origBl = GetOrig(mb, "blur", ReadField(mb, "blur", 0f));
                SetField(mb, "chromaticAberration", ultra ? 0f : origCa);
                SetField(mb, "blur", ultra ? 0f : origBl);
                n++;
            }
        return n;
    }

    // Bypass UberPostprocess full-screen Blit + per-frame GetComponents when none of
    // its modules (NewCameraNoise, non-neutral BrightnessEffect, GameCameraTextureDisplay)
    // are active; re-enables automatically if user switches to a visual preset or enables grain.
    static int TuneUberPostprocess()
    {
        if (!_perfBoost || _tUberPostprocess == null) return 0;

        bool needUber = false;
        if (_tGameCameraTextureDisplay != null)
        {
            var fInst = _tGameCameraTextureDisplay.GetField("Instance", BF_STAT);
            if (fInst != null && fInst.GetValue(null) as UnityEngine.Object != null)
                needUber = true;
        }
        if (!needUber && _tNewCameraNoise != null)
        {
            foreach (MonoBehaviour mb in FindSceneObjects(_tNewCameraNoise))
                if (mb != null && mb.enabled) { needUber = true; break; }
        }
        if (!needUber && _tBrightnessEffect != null)
        {
            foreach (MonoBehaviour mb in FindSceneObjects(_tBrightnessEffect))
            {
                if (mb == null || !mb.enabled) continue;
                float bri = ReadField(mb, "_Brightness", 1f);
                float con = ReadField(mb, "_Contrast", 1f);
                if (Mathf.Abs(bri - 1f) > 0.005f || Mathf.Abs(con - 1f) > 0.005f)
                { needUber = true; break; }
            }
        }

        int n = 0;
        foreach (MonoBehaviour mb in FindSceneObjects(_tUberPostprocess))
        {
            if (mb == null) continue;
            bool origEn = GetOrig(mb, "__enabled", mb.enabled);
            bool want = needUber && origEn;
            if (mb.enabled != want) { SetEnabled(mb, want); n++; }
        }
        return n;
    }

    // Lower PlanarRealtimeReflection resolution (cuts secondary scene-render fillrate 4x-16x),
    // or disable entirely on VeryLow tier.
    static int TunePlanarReflections()
    {
        if (!_perfBoost || _tPlanarRealtimeReflection == null) return 0;
        int tier = ResolveEffectiveTierInt();
        int n = 0;
        foreach (MonoBehaviour mb in FindSceneObjects(_tPlanarRealtimeReflection))
        {
            if (mb == null) continue;
            bool origEn = GetOrig(mb, "__enabled", mb.enabled);
            int origRes = GetOrig(mb, "m_TextureResolution", ReadField(mb, "m_TextureResolution", 512));
            if (tier == 0)
            {
                if (mb.enabled) { SetEnabled(mb, false); n++; }
            }
            else
            {
                if (mb.enabled != origEn) SetEnabled(mb, origEn);
                int wantRes = tier <= 1 ? Mathf.Min(origRes, 256) : origRes;
                if (ReadField(mb, "m_TextureResolution", origRes) != wantRes)
                {
                    SetField(mb, "m_TextureResolution", wantRes);
                    n++;
                }
            }
        }
        return n;
    }

    // Swap unbatched "Hollow Knight/Grass-Diffuse" (DisableBatching=true) onto Team Cherry's
    // own "Hollow Knight/Grass-Diffuse-Batchable" shader already shipped in shaders_assets_all.
    static int TuneGrassMaterials()
    {
        if (!_perfBoost) return 0;
        if (!_batchableGrassLookedUp)
        {
            _batchableGrassLookedUp = true;
            _batchableGrassShader = Shader.Find("Hollow Knight/Grass-Diffuse-Batchable");
        }
        if (_batchableGrassShader == null) return 0;

        int n = 0;
        foreach (var sr in UnityEngine.Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (sr == null) continue;
            var mat = sr.sharedMaterial;
            if (mat != null && mat.shader != null && mat.shader.name == "Hollow Knight/Grass-Diffuse")
            {
                mat.shader = _batchableGrassShader;
                n++;
            }
        }
        return n;
    }

    static int TuneParticles()
    {
        if (_particleDensity >= 100 && !_particlesScaled) return 0;
        int n = 0;
        float factor = _particleDensity / 100f;
        foreach (var ps in UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (ps == null) continue;
            var main = ps.main;
            int origMax = GetOrig(ps, "__maxParticles", main.maxParticles);
            int scaledMax = _particleDensity >= 100 ? origMax : Mathf.Max(2, Mathf.RoundToInt(origMax * factor));
            if (scaledMax != main.maxParticles)
            {
                main.maxParticles = scaledMax;
                _lastWritten[Key(ps, "__maxParticles")] = scaledMax;
                n++;
            }
            var em = ps.emission;
            float origRate = GetOrig(ps, "__rateMult", em.rateOverTimeMultiplier);
            float scaledRate = _particleDensity >= 100 ? origRate : origRate * factor;
            if (Mathf.Abs(scaledRate - em.rateOverTimeMultiplier) > 0.01f)
            {
                em.rateOverTimeMultiplier = scaledRate;
                _lastWritten[Key(ps, "__rateMult")] = scaledRate;
                n++;
            }
        }
        _particlesScaled = (_particleDensity < 100);
        return n;
    }

    // -------------------------------------------------------------------------
    // 7. Visual Presets — 100% IDEMPOTENT (Tracks room/user changes via _lastWritten!)
    // -------------------------------------------------------------------------
    static int TuneVisualMode()
    {
        if (_visualMode == "classic" && !_visualPresetApplied) return 0;
        int n = 0;
        float satMult = 1f, satOverride = -1f, brightAdd = 0f, contrastMult = 1f, bloomBoost = 1f, shakeMult = 1f;
        bool warmGold = false;

        switch (_visualMode)
        {
            case "vibrant":      satMult = 1.15f; brightAdd = 0.02f; break;
            case "boss_clarity": satMult = 1.05f; brightAdd = 0.04f; shakeMult = 0.45f; break;
            case "noir":         satOverride = 0.14f; brightAdd = 0.03f; contrastMult = 1.06f; bloomBoost = 1.12f; break;
            case "golden":       satMult = 1.12f; brightAdd = 0.02f; bloomBoost = 1.12f; warmGold = true; break;
        }

        if (_tColorCurvesManager != null)
        {
            var updateScript = _tColorCurvesManager.GetMethod("UpdateScript", BF_INST);
            Color goldAmb = warmGold ? new Color(1.06f, 0.98f, 0.86f, 1f) : Color.white;
            Color goldHero = warmGold ? new Color(1.08f, 0.98f, 0.84f, 1f) : Color.white;
            foreach (MonoBehaviour mb in FindSceneObjects(_tColorCurvesManager))
            {
                if (mb == null) continue;
                float oSatA = GetOrig(mb, "SaturationA", ReadField(mb, "SaturationA", 1f));
                float oSatB = GetOrig(mb, "SaturationB", ReadField(mb, "SaturationB", 1f));
                Color oAmbA = GetOrig(mb, "AmbientColorA", ReadField(mb, "AmbientColorA", Color.white));
                Color oAmbB = GetOrig(mb, "AmbientColorB", ReadField(mb, "AmbientColorB", Color.white));
                Color oHeroA = GetOrig(mb, "HeroLightColorA", ReadField(mb, "HeroLightColorA", Color.white));
                Color oHeroB = GetOrig(mb, "HeroLightColorB", ReadField(mb, "HeroLightColorB", Color.white));

                SetField(mb, "SaturationA", satOverride >= 0f ? satOverride : oSatA * satMult);
                SetField(mb, "SaturationB", satOverride >= 0f ? satOverride : oSatB * satMult);
                SetField(mb, "AmbientColorA", Tint(oAmbA, goldAmb));
                SetField(mb, "AmbientColorB", Tint(oAmbB, goldAmb));
                SetField(mb, "HeroLightColorA", Tint(oHeroA, goldHero));
                SetField(mb, "HeroLightColorB", Tint(oHeroB, goldHero));
                if (updateScript != null) try { updateScript.Invoke(mb, null); } catch { }
                n++;
            }
        }

        if (_tColorCorrectionCurves != null)
        {
            var updateParams = _tColorCorrectionCurves.GetMethod("UpdateParameters", BF_INST);
            foreach (MonoBehaviour mb in FindSceneObjects(_tColorCorrectionCurves))
            {
                if (mb == null) continue;
                float oSat = GetOrig(mb, "saturation", ReadField(mb, "saturation", 1f));
                SetField(mb, "saturation", satOverride >= 0f ? satOverride : oSat * satMult);
                if (updateParams != null) try { updateParams.Invoke(mb, null); } catch { }
                n++;
            }
        }

        if (_tBrightnessEffect != null)
        {
            var updateProps = _tBrightnessEffect.GetMethod("UpdateProperties", BF_INST);
            foreach (MonoBehaviour mb in FindSceneObjects(_tBrightnessEffect))
            {
                if (mb == null) continue;
                float oBri = GetOrig(mb, "_Brightness", ReadField(mb, "_Brightness", 1f));
                float oCon = GetOrig(mb, "_Contrast", ReadField(mb, "_Contrast", 1f));
                SetField(mb, "_Brightness", oBri + brightAdd);
                SetField(mb, "_Contrast", oCon * contrastMult);
                if (updateProps != null) try { updateProps.Invoke(mb, null); } catch { }
                n++;
            }
        }

        if (_tBloomOptimized != null)
            foreach (MonoBehaviour mb in FindSceneObjects(_tBloomOptimized))
                if (mb != null) { SetField(mb, "intensity", GetOrig(mb, "intensity", ReadField(mb, "intensity", 0.5f)) * bloomBoost); n++; }

        if (_tCameraShakeManager != null)
            foreach (MonoBehaviour mb in FindSceneObjects(_tCameraShakeManager))
                if (mb != null) { SetField(mb, "shakeMultiplier", GetOrig(mb, "shakeMultiplier", ReadField(mb, "shakeMultiplier", 1f)) * shakeMult); n++; }

        _visualPresetApplied = (_visualMode != "classic");
        return n;
    }

    static Color Tint(Color b, Color m) =>
        new Color(Mathf.Clamp01(b.r * m.r), Mathf.Clamp01(b.g * m.g), Mathf.Clamp01(b.b * m.b), b.a);

    static int TuneTextureSharpness()
    {
        int n = 0;
        foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
            if (t != null && t.mipmapCount > 1 && t.mipMapBias > -0.45f) { t.mipMapBias = -0.5f; n++; }
        return n;
    }

    static void LogActiveCameras(string sceneName)
    {
        foreach (var c in Camera.allCameras)
        {
            if (c == null) continue;
            string rt = c.targetTexture != null ? $"{c.targetTexture.name}({c.targetTexture.width}x{c.targetTexture.height})" : "screen";
            Debug.Log($"[BENCH] cam scene={sceneName} name={c.name} depth={c.depth:F1} px={c.pixelWidth}x{c.pixelHeight} rt={rt} mask=0x{c.cullingMask:X}");
        }
    }

    // -------------------------------------------------------------------------
    // Snapshot & reflection helpers
    // -------------------------------------------------------------------------
    static string Key(object o, string name) => (o is UnityEngine.Object uo ? uo.GetInstanceID() : o.GetHashCode()) + ":" + name;

    static bool ApproxEqual(object a, object b)
    {
        if (a is float fa && b is float fb) return Mathf.Abs(fa - fb) < 0.001f;
        if (a is Color ca && b is Color cb)
            return Mathf.Abs(ca.r - cb.r) < 0.002f && Mathf.Abs(ca.g - cb.g) < 0.002f &&
                   Mathf.Abs(ca.b - cb.b) < 0.002f && Mathf.Abs(ca.a - cb.a) < 0.002f;
        return Equals(a, b);
    }

    static T GetOrig<T>(object o, string field, T cur)
    {
        string k = Key(o, field);
        if (!_lastWritten.TryGetValue(k, out var lw) || !ApproxEqual(cur, lw))
            _orig[k] = cur;
        return _orig.TryGetValue(k, out var v) && v is T tv ? tv : cur;
    }

    static T ReadField<T>(object o, string name, T fallback)
    {
        var f = o.GetType().GetField(name, BF_INST);
        if (f == null) return fallback;
        object v = f.GetValue(o);
        if (v is T tv) return tv;
        if (typeof(T) == typeof(int) && f.FieldType.IsEnum) return (T)(object)Convert.ToInt32(v);
        return fallback;
    }

    static float ReadFloatPropOrField(object o, string name)
    {
        var f = o.GetType().GetField(name, BF_INST);
        if (f != null && f.FieldType == typeof(float)) return (float)f.GetValue(o);
        var p = o.GetType().GetProperty(name, BF_INST);
        return p != null && p.PropertyType == typeof(float) && p.CanRead ? (float)p.GetValue(o) : float.NaN;
    }

    static void SetEnabled(Behaviour b, bool val) { b.enabled = val; _lastWritten[Key(b, "__enabled")] = val; }

    internal static void SetField(object target, string name, object val)
    {
        var f = target.GetType().GetField(name, BF_INST);
        if (f == null) return;
        if (val != null && f.FieldType.IsEnum && val is int iv) f.SetValue(target, Enum.ToObject(f.FieldType, iv));
        else f.SetValue(target, val);
        _lastWritten[Key(target, name)] = val;
    }

    static void SetProp(object target, string name, object val)
    {
        var p = target.GetType().GetProperty(name, BF_INST);
        if (p != null && p.CanWrite && (val == null || p.PropertyType.IsInstanceOfType(val))) p.SetValue(target, val);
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
        _camera.orthographic = _mainCamera.orthographic;
        _camera.orthographicSize = _mainCamera.orthographicSize;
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
    MonoBehaviour _injectedScreen;

    static Type _tUIManager;
    static Type _tMenuOptionHorizontal;
    static Type _tMenuSetting;
    static Type _tMenuButtonList;
    static Type _tAutoLocalize;

    struct RowSpec
    {
        public string Key, Title;
        public string[] Values, Labels;
        public Func<string> Getter;
    }

    void Update()
    {
        if (_injectedScreen != null) return;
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
            if (uis.Length == 0 || !(uis[0] is MonoBehaviour ui)) return;

            var fAdv = _tUIManager.GetField("advancedVideoMenuScreen", PerformanceTuner.BF_INST);
            var advScreen = fAdv != null ? fAdv.GetValue(ui) as MonoBehaviour : null;
            if (advScreen == null) return;

            var existingOpts = advScreen.GetComponentsInChildren(_tMenuOptionHorizontal, true);
            if (existingOpts == null || existingOpts.Length == 0) return;

            MonoBehaviour templateOpt = existingOpts[0] as MonoBehaviour;
            for (int i = 0; i < existingOpts.Length; i++)
                if (existingOpts[i] is MonoBehaviour mb && mb.GetType() == _tMenuOptionHorizontal)
                { templateOpt = mb; break; }
            if (templateOpt == null) return;

            // Climb to the row wrapper whose parent holds all sibling option rows (e.g. ParticleSetting inside Content).
            Transform rowTemplate = templateOpt.transform;
            while (rowTemplate.parent != null && rowTemplate.parent != advScreen.transform)
            {
                Transform p = rowTemplate.parent;
                int siblingOpts = 0;
                for (int c = 0; c < p.childCount; c++)
                    if (p.GetChild(c).GetComponentInChildren(_tMenuOptionHorizontal, true) != null)
                        siblingOpts++;
                if (siblingOpts >= 2 || p.GetComponent<VerticalLayoutGroup>() != null)
                    break;
                rowTemplate = p;
            }
            Transform rowParent = rowTemplate.parent;
            if (rowParent == null) return;

            int insertIdx = 0;
            for (int c = 0; c < rowParent.childCount; c++)
                if (rowParent.GetChild(c).GetComponentInChildren(_tMenuOptionHorizontal, true) != null)
                    insertIdx = c + 1;

            var specs = new RowSpec[]
            {
                new RowSpec {
                    Key = "graphics_preset", Title = "GRAPHICS",
                    Values = new[] { "balanced", "performance", "quality", "original", "custom" },
                    Labels = new[] { "BALANCED (90 FPS)", "PERFORMANCE (MAX)", "QUALITY (SHARP)", "ORIGINAL (PC)", "CUSTOM" },
                    Getter = () => PerformanceTuner.GraphicsPreset,
                },
                new RowSpec {
                    Key = "world_scale", Title = "RESOLUTION",
                    Values = new[] { "dynamic", "65", "75", "85", "100" },
                    Labels = new[] { "AUTO 90 FPS", "65% FAST", "75%", "85% SHARP", "100% NATIVE" },
                    Getter = () => PerformanceTuner.WorldScaleMode == "60" ? "65" : PerformanceTuner.WorldScaleMode,
                },
                new RowSpec {
                    Key = "visual_mode", Title = "COLOR THEME",
                    Values = new[] { "classic", "vibrant", "boss_clarity", "noir", "golden" },
                    Labels = new[] { "CLASSIC", "VIBRANT", "BOSS CLARITY", "SILK & INK", "GOLDEN" },
                    Getter = () => PerformanceTuner.VisualMode,
                },
                new RowSpec {
                    Key = "perf_overlay", Title = "FPS COUNTER",
                    Values = new[] { "off", "minimal", "detailed" },
                    Labels = new[] { "OFF", "FPS ONLY", "DETAILED" },
                    Getter = () => PerfOverlay.GetLiveMode(),
                },
            };

            var fOptText = _tMenuOptionHorizontal.GetField("optionText", PerformanceTuner.BF_INST);
            var mSetOpt = _tMenuOptionHorizontal.GetMethod("SetOptionTo", PerformanceTuner.BF_INST);
            var addedSelectables = new List<Selectable>();

            for (int i = 0; i < specs.Length; i++)
            {
                var spec = specs[i];
                var clone = Instantiate(rowTemplate.gameObject, rowParent, false);
                clone.name = "AndroidPerf_" + spec.Key;
                clone.transform.SetSiblingIndex(insertIdx + i);

                if (_tMenuSetting != null)
                    foreach (var ms in clone.GetComponentsInChildren(_tMenuSetting, true))
                        DestroyImmediate(ms);
                if (_tAutoLocalize != null)
                    foreach (var loc in clone.GetComponentsInChildren(_tAutoLocalize, true))
                        DestroyImmediate(loc);

                var opt = clone.GetComponentInChildren(_tMenuOptionHorizontal, true) as MonoBehaviour;
                if (opt == null) continue;

                Text optText = fOptText != null ? fOptText.GetValue(opt) as Text : null;
                Text labelText = null;
                var allTexts = clone.GetComponentsInChildren<Text>(true);
                foreach (var txt in allTexts)
                {
                    if (txt == null || txt == optText) continue;
                    if (labelText == null) labelText = txt;
                    if (txt.name.IndexOf("Label", StringComparison.OrdinalIgnoreCase) >= 0) { labelText = txt; break; }
                }
                if (labelText != null) labelText.text = spec.Title;
                foreach (var txt in allTexts)
                {
                    if (txt == null || txt == optText || txt == labelText) continue;
                    txt.text = "";
                    txt.gameObject.SetActive(false);
                }

                PerformanceTuner.SetField(opt, "menuSetting", null);
                PerformanceTuner.SetField(opt, "descriptionText", null);
                PerformanceTuner.SetField(opt, "localizeText", false);
                PerformanceTuner.SetField(opt, "applySettingOn", 0);
                PerformanceTuner.SetField(opt, "optionList", spec.Labels);

                int curIdx = Math.Max(0, Array.IndexOf(spec.Values, (spec.Getter() ?? "").ToLowerInvariant()));
                PerformanceTuner.SetField(opt, "selectedOptionIndex", curIdx);
                if (mSetOpt != null) try { mSetOpt.Invoke(opt, new object[] { curIdx }); } catch { }
                if (optText != null && curIdx >= 0 && curIdx < spec.Labels.Length) optText.text = spec.Labels[curIdx];

                opt.gameObject.AddComponent<LivePerfOptionWatcher>()
                   .Init(opt, _tMenuOptionHorizontal, spec.Key, spec.Values, spec.Labels, spec.Getter, optText);

                var sel = opt.GetComponent<Selectable>();
                if (sel != null) addedSelectables.Add(sel);
            }

            var optRows = new List<RectTransform>();
            for (int c = 0; c < rowParent.childCount; c++)
                if (rowParent.GetChild(c) is RectTransform ch && ch.GetComponentInChildren(_tMenuOptionHorizontal, true) != null)
                    optRows.Add(ch);

            var vlg = rowParent.GetComponent<VerticalLayoutGroup>();
            bool hasVlg = (vlg != null);
            var rowScale = new Vector3(0.88f, 0.88f, 1f);
            if (hasVlg)
            {
                vlg.spacing = 4f;
                vlg.childForceExpandHeight = false;
                foreach (var ch in optRows)
                {
                    ch.localScale = rowScale;
                    var le = ch.GetComponent<LayoutElement>() ?? ch.gameObject.AddComponent<LayoutElement>();
                    le.preferredHeight = 46f;
                }
                if (rowParent is RectTransform rt) LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
            }
            else if (optRows.Count > 0)
            {
                float startY = optRows[0].anchoredPosition.y;
                float bottomY = float.MinValue;
                for (int c = 0; c < rowParent.childCount; c++)
                {
                    var ch = rowParent.GetChild(c) as RectTransform;
                    if (ch == null || ch.GetComponentInChildren(_tMenuOptionHorizontal, true) != null) continue;
                    if (ch.GetComponentInChildren<Selectable>(true) == null) continue;
                    if (ch.anchoredPosition.y < startY - 10f && ch.anchoredPosition.y > bottomY)
                        bottomY = ch.anchoredPosition.y;
                }
                float span = bottomY > float.MinValue ? (startY - bottomY) : 520f;
                float step = Mathf.Clamp(span / optRows.Count, 38f, 52f);
                for (int r = 0; r < optRows.Count; r++)
                {
                    optRows[r].localScale = rowScale;
                    optRows[r].anchoredPosition = new Vector2(optRows[r].anchoredPosition.x, startY - r * step);
                }
            }

            if (_tMenuButtonList != null && addedSelectables.Count > 0)
            {
                var mbl = advScreen.GetComponentInChildren(_tMenuButtonList, true);
                if (mbl != null) RegisterWithMenuButtonList(mbl, addedSelectables);
            }

            _injectedScreen = advScreen;
            Debug.Log($"[InGamePerfMenu] injected {addedSelectables.Count} live rows into advancedVideoMenuScreen (hasVlg={hasVlg} parent={rowParent.name})");
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[InGamePerfMenu] injection error: " + ex.Message);
        }
    }

    static void RegisterWithMenuButtonList(Component mbl, List<Selectable> added)
    {
        var fEntries = _tMenuButtonList.GetField("entries", PerformanceTuner.BF_INST);
        Array oldArr = fEntries != null ? fEntries.GetValue(mbl) as Array : null;
        if (oldArr == null) return;

        Type entryType = oldArr.GetType().GetElementType();
        var fSel = entryType != null ? entryType.GetField("selectable", PerformanceTuner.BF_INST) : null;
        var fForce = entryType != null ? entryType.GetField("forceEnable", PerformanceTuner.BF_INST) : null;
        if (fSel == null) return;

        int insertAt = oldArr.Length;
        for (int i = oldArr.Length - 1; i >= 0; i--)
        {
            object e = oldArr.GetValue(i);
            var s = e != null ? fSel.GetValue(e) as Selectable : null;
            if (s != null && s.GetComponent(_tMenuOptionHorizontal) != null) { insertAt = i + 1; break; }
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
        var mSetup = _tMenuButtonList.GetMethod("SetupActive", PerformanceTuner.BF_INST);
        if (mSetup != null) try { mSetup.Invoke(mbl, null); } catch { }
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
        _fIdx = optType.GetField("selectedOptionIndex", PerformanceTuner.BF_INST);
        _mSetOpt = optType.GetMethod("SetOptionTo", PerformanceTuner.BF_INST);
        _key = key;
        _values = values;
        _labels = labels;
        _getter = getter;
        _optText = optText;
        SyncFromLiveState();
    }

    void OnEnable()
    {
        PerformanceTuner.LiveOptionsChanged += SyncFromLiveState;
        SyncFromLiveState();
    }

    void OnDisable()
    {
        PerformanceTuner.LiveOptionsChanged -= SyncFromLiveState;
    }

    void OnDestroy()
    {
        PerformanceTuner.LiveOptionsChanged -= SyncFromLiveState;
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
