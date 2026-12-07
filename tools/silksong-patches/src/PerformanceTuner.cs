// PerformanceTuner — lossless 90 FPS GPU optimizer, World Scale / Dynamic Resolution,
// and visual presets for Silksong on Android.
//
// Reads user settings exported by the launcher into game-settings.txt via
// SilksongPatches.Settings. Designed for minimal steady-state CPU overhead:
// engine-wide GPU/GC tuning runs once at BeforeSceneLoad, per-scene GPU pass
// tuning runs event-driven on SceneManager.sceneLoaded (deferred 1 frame), and
// Update() performs only a lightweight ADPF heartbeat + optional dynamic world
// resolution check.
//
// All Silksong-specific types (GameManager, GameSettings, CameraRenderScaled,
// CameraRenderScaledApply, DarknessCameraEffect, LightBlurredBackground,
// BlurManager, BlurPlane, CameraBlurPlane, GrabPassBatcher, BloomOptimized,
// FastNoise, DebandEffect, VignetteAndChromaticAberration, ColorCurvesManager,
// ColorCorrectionCurves, BrightnessEffect, CameraShakeManager) are touched via
// cached reflection so future depot updates never break on-device compilation.

#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

public class PerformanceTuner : MonoBehaviour
{
    static PerformanceTuner _instance;

    // Parsed settings (read once at startup).
    static bool _perfBoost;
    static string _shaderQuality;    // "mobile" (ShaderQualities.Low), "high"
    static string _worldScaleMode;   // "100", "85", "75", "65", "dynamic"
    static string _blurQuality;      // "full", "reduced", "off"
    static string _bloomQuality;     // "full", "fast", "off"
    static string _filmGrain;        // "default", "clean", "ultra_clean"
    static int _particleDensity;     // 100, 75, 50, 25
    static string _visualMode;       // "classic", "vibrant", "boss_clarity", "noir", "golden"
    static bool _crispTextures;
    static bool _perfLog;
    static int _targetFpsSetting;

    // Cached reflection handles (resolved once).
    static bool _typesResolved;
    static AndroidJavaClass _gameActivityClass;
    static bool _adpfBridgeFailed;
    int _adpfFrameCounter;
    float _adpfPeakDt;

    // Dynamic World Resolution state (drives Team Cherry's CameraRenderScaled while
    // keeping HUD, masks, silk spool, map, and text at 100% native panel resolution).
    static readonly float[] DynamicScaleSteps = { 1.00f, 0.85f, 0.75f, 0.65f, 0.58f };
    int _dynStepIdx;
    float _dynEmaMs = 11.1f;
    float _dynLastChangeTime;
    int _dynSampleCount;
    int _lastAppliedWorldW;
    int _lastAppliedWorldH;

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

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Bootstrap()
    {
        try
        {
            _perfBoost = SilksongPatches.Settings.GetBool("perf_boost", true);
            _shaderQuality = (SilksongPatches.Settings.GetString("shader_quality", _perfBoost ? "mobile" : "high") ?? "mobile").ToLowerInvariant();
            _worldScaleMode = (SilksongPatches.Settings.GetString("world_scale", "100") ?? "100").ToLowerInvariant();
            _blurQuality = (SilksongPatches.Settings.GetString("blur_quality", _perfBoost ? "reduced" : "full") ?? "reduced").ToLowerInvariant();
            _bloomQuality = (SilksongPatches.Settings.GetString("bloom_quality", "full") ?? "full").ToLowerInvariant();
            _filmGrain = (SilksongPatches.Settings.GetString("film_grain", "default") ?? "default").ToLowerInvariant();
            _particleDensity = Mathf.Clamp(SilksongPatches.Settings.GetInt("particle_density", 100), 10, 100);
            _visualMode = (SilksongPatches.Settings.GetString("visual_mode", "classic") ?? "classic").ToLowerInvariant();
            _crispTextures = SilksongPatches.Settings.GetBool("crisp_textures", false);
            _perfLog = SilksongPatches.Settings.GetBool("perf_log", false);
            _targetFpsSetting = SilksongPatches.Settings.GetInt("target_fps", 0);

            // Boss Clarity preset enforces crisp, maximum-headroom post-FX defaults
            // unless the user already customized them individually.
            if (_visualMode == "boss_clarity")
            {
                if (_filmGrain == "default") _filmGrain = "ultra_clean";
                if (_blurQuality == "full" || _blurQuality == "reduced") _blurQuality = "off";
                if (_bloomQuality == "full") _bloomQuality = "fast";
            }
            else if (_visualMode == "vibrant")
            {
                if (_filmGrain == "default") _filmGrain = "clean";
            }

            ApplyEngineWideSettings();

            var go = new GameObject("__PerformanceTuner__");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<PerformanceTuner>();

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

    static void ApplyEngineWideSettings()
    {
        if (_perfBoost)
        {
            // Silksong is a 2D hand-drawn game: disable 3D pipeline features
            // that waste Adreno GPU bandwidth / shader permutations for zero
            // visual benefit.
            QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
            QualitySettings.shadows = ShadowQuality.Disable;
            QualitySettings.softParticles = false;
            QualitySettings.realtimeReflectionProbes = false;
            QualitySettings.billboardsFaceCameraPosition = false;
            QualitySettings.skinWeights = SkinWeights.TwoBones;
            QualitySettings.antiAliasing = 0;

            // Keep Unity's Boehm incremental GC slices tight (1.5 ms instead of
            // default 3.0 ms) so GC work never blows an 11.11 ms 90 Hz frame budget.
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
            // Ensure saved PlayerPrefs match Low (0) before GameSettings loads.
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

        // 2) Dynamic World Resolution controller (keeps HUD at 100% native resolution).
        if (_worldScaleMode == "dynamic" && _typesResolved && _tCameraRenderScaled != null)
        {
            // Ignore loading-screen hitches (> 100 ms) so transitions don't force unnecessary drops.
            float ms = dt * 1000f;
            if (ms > 1f && ms < 100f)
            {
                _dynEmaMs = _dynEmaMs * 0.90f + ms * 0.10f;
                _dynSampleCount++;
                if (_dynSampleCount >= 20)
                {
                    _dynSampleCount = 0;
                    UpdateDynamicWorldScale();
                }
            }
        }
    }

    void UpdateDynamicWorldScale()
    {
        float now = Time.unscaledTime;
        float targetFps = GetEffectiveTargetFps();
        float budgetMs = 1000f / targetFps;
        // Drop resolution quickly when exceeding 112% of frame budget;
        // step back up gently only when comfortably under 80% for 2.0s.
        float highThresh = budgetMs * 1.12f;
        float lowThresh = budgetMs * 0.80f;

        if (_dynEmaMs > highThresh && _dynStepIdx < DynamicScaleSteps.Length - 1 && (now - _dynLastChangeTime) >= 0.6f)
        {
            _dynStepIdx++;
            _dynLastChangeTime = now;
            ApplyWorldScaleFraction(DynamicScaleSteps[_dynStepIdx], "dynamic_down");
        }
        else if (_dynEmaMs < lowThresh && _dynStepIdx > 0 && (now - _dynLastChangeTime) >= 2.0f)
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
        // Defer one frame so scene cameras, GameCameras, DarknessCameraEffect,
        // and post-FX components finish Awake/OnEnable before we tune them.
        yield return null;
        try
        {
            ResolveTypesOnce();
            int touched = 0;
            touched += TuneGameSettings();
            touched += TuneWorldScale(sceneName);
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
    }

    static Type FindType(string fullName)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            var t = assemblies[i].GetType(fullName, false);
            if (t != null) return t;
        }
        return null;
    }

    static UnityEngine.Object[] FindSceneObjects(Type t)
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
        var pUnsafe = _tGameManager.GetProperty("UnsafeInstance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (pUnsafe != null) gm = pUnsafe.GetValue(null);
        if (gm == null)
        {
            var pInst = _tGameManager.GetProperty("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (pInst != null) gm = pInst.GetValue(null);
        }
        if (gm == null) return 0;

        var fGs = _tGameManager.GetField("gameSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        object gs = fGs != null ? fGs.GetValue(gm) : null;
        if (gs == null) return 0;

        int n = 0;
        if (_shaderQuality == "mobile")
        {
            // ShaderQualities.Low (0): eliminates desktop per-plane GrabPass and
            // switches BlurManager onto single-pass LightBlurredBackground.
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
    int TuneWorldScale(string sceneName)
    {
        if (_tCameraRenderScaled == null) return 0;

        float frac = 1.0f;
        switch (_worldScaleMode)
        {
            case "85": frac = 0.85f; break;
            case "75": frac = 0.75f; break;
            case "65": frac = 0.65f; break;
            case "dynamic":
                // Start menus at 100%; reset dynamic timer on scene change and
                // keep current scale (or start at 85% in gameplay so first frame is smooth).
                bool isMenu = sceneName != null && (sceneName.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0);
                _dynStepIdx = isMenu ? 0 : Math.Min(_dynStepIdx, 1);
                _dynLastChangeTime = Time.unscaledTime;
                _dynSampleCount = 0;
                frac = DynamicScaleSteps[_dynStepIdx];
                break;
            default:
                frac = 1.0f;
                break;
        }

        return ApplyWorldScaleFraction(frac, "scene_" + sceneName);
    }

    int ApplyWorldScaleFraction(float frac, string reason)
    {
        if (_tCameraRenderScaled == null) return 0;
        var resField = _tCameraRenderScaled.GetField("Resolution", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (resField == null) return 0;

        int w = 0, h = 0;
        if (frac < 0.99f)
        {
            // Align to multiples of 8 pixels for Adreno tile alignment.
            w = Mathf.Max(640, (Mathf.RoundToInt(Screen.width * frac) / 8) * 8);
            h = Mathf.Max(360, (Mathf.RoundToInt(Screen.height * frac) / 8) * 8);
        }

        if (w == _lastAppliedWorldW && h == _lastAppliedWorldH && reason.StartsWith("dynamic_"))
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

        // Verify CameraRenderScaled instances and make sure applyTo is active when scaling.
        var crsObjs = FindSceneObjects(_tCameraRenderScaled);
        int activeApply = 0;
        bool forceFullV2 = false;
        var fForceV2 = _tCameraRenderScaled.GetField("forceFullResolutionV2", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (fForceV2 != null && fForceV2.FieldType == typeof(bool))
            forceFullV2 = (bool)fForceV2.GetValue(null);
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
            Debug.Log($"[BENCH] world_scale reason={reason} frac={frac:F2} target={w}x{h} screen={Screen.width}x{Screen.height} crs={crsObjs.Length} apply_active={activeApply} forceFullV2={forceFullV2}");
        }
        return 1;
    }

    // -------------------------------------------------------------------------
    // 3. Quarter-Resolution DarknessCameraEffect Proxy
    //    DarknessCameraEffect renders a soft ambient light cutout mask at FULL
    //    mainCamera.pixelWidth x pixelHeight (1920x1200!) every single frame.
    //    Replacing it with a 1/4-scale bilinear RenderTexture (480x300) looks
    //    nearly identical while slashing secondary-camera GPU fillrate by 16x!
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

            // Attach or update our quarter-res proxy on the same camera GameObject.
            var proxy = mb.gameObject.GetComponent<ScaledDarknessCameraProxy>();
            if (proxy == null)
                proxy = mb.gameObject.AddComponent<ScaledDarknessCameraProxy>();
            proxy.Configure(mainCam, darkCam, cutoutProp, vpProp, previewProp, 4);

            // Disable original DarknessCameraEffect and release its full-res camTex
            // so EnsureSetup() never recreates a 1920x1200 RenderTexture.
            if (mb.enabled)
            {
                mb.enabled = false;
            }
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
    // 4. Smart Blur Pipeline (LightBlurredBackground + BlurManager + BlurPlane)
    // -------------------------------------------------------------------------
    static int TuneBlur()
    {
        if (_blurQuality == "full") return 0;
        int n = 0;
        bool disableAll = (_blurQuality == "off");

        if (_tLightBlurredBackground != null)
        {
            var objs = FindSceneObjects(_tLightBlurredBackground);
            var mAspect = _tLightBlurredBackground.GetMethod("OnCameraAspectChanged", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                if (disableAll)
                {
                    if (mb.enabled)
                    {
                        // OnDisable cleanly destroys backgroundCamera + renderTexture + lightBlur!
                        mb.enabled = false;
                        n++;
                    }
                }
                else
                {
                    // "reduced": keep authentic depth-of-field blur, but cap to
                    // 1 pass group and 240p renderTextureHeight (~6-9x less fillrate,
                    // virtually indistinguishable once Gaussian-blurred!).
                    TrySetProperty(mb, "PassGroupCount", 1);
                    TrySetIntOrEnum(mb, "passGroupCount", 1);

                    var fH = _tLightBlurredBackground.GetField("renderTextureHeight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    int curH = (fH != null && fH.FieldType == typeof(int)) ? (int)fH.GetValue(mb) : 0;
                    if (curH == 0 || curH > 240)
                    {
                        TrySetProperty(mb, "RenderTextureHeight", 240);
                        TrySetIntOrEnum(mb, "renderTextureHeight", 240);
                        if (mb.enabled && mAspect != null && Screen.height > 0)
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
                if (disableAll)
                {
                    mb.enabled = false;
                    n++;
                }
                else
                {
                    TryScaleFloat(mb, "Spacing", 0.5f);
                    n++;
                }
            }
        }

        if (disableAll && _tBlurPlane != null)
        {
            var setVis = _tBlurPlane.GetMethod("SetPlaneVisibility", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var objs = FindSceneObjects(_tBlurPlane);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                if (setVis != null)
                {
                    try { setVis.Invoke(mb, new object[] { false }); } catch { }
                }
                var mr = mb.GetComponent<MeshRenderer>();
                if (mr != null) mr.enabled = false;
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
                if (disableAll)
                {
                    mb.enabled = false;
                    n++;
                }
                else
                {
                    // Keep BlurManager enabled so it updates shader keywords for
                    // ShaderQualities.Low -> LightBlurredBackground, with lower baseHeight.
                    var f = _tBlurManager.GetField("baseHeight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null && f.FieldType == typeof(int))
                    {
                        int cur = (int)f.GetValue(mb);
                        if (cur > 240) { f.SetValue(mb, 240); n++; }
                    }
                }
            }
        }
        return n;
    }

    // -------------------------------------------------------------------------
    // 5. GrabPassBatcher guard (desktop GrabPass kills mobile tile-based GPUs!)
    // -------------------------------------------------------------------------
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

    static int TuneBloom()
    {
        if (_bloomQuality == "full" || _tBloomOptimized == null) return 0;
        int n = 0;
        var objs = FindSceneObjects(_tBloomOptimized);
        for (int i = 0; i < objs.Length; i++)
        {
            var mb = objs[i] as MonoBehaviour;
            if (mb == null) continue;
            if (_bloomQuality == "off")
            {
                mb.enabled = false;
                n++;
            }
            else if (_bloomQuality == "fast")
            {
                // Low resolution enum value (0 = Low, 1 = High) + 1 blur iteration
                // keeps Silksong's glow aesthetic while cutting 50%+ of bloom GPU fillrate.
                TrySetIntOrEnum(mb, "resolution", 0);
                TrySetIntOrEnum(mb, "blurIterations", 1);
                TrySetProperty(mb, "BlurIterations", 1);
                n++;
            }
        }
        return n;
    }

    static int TuneFilmGrainAndPostFx()
    {
        if (_filmGrain == "default") return 0;
        int n = 0;
        bool ultra = (_filmGrain == "ultra_clean");

        if (_tFastNoise != null)
        {
            var objs = FindSceneObjects(_tFastNoise);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb != null && mb.enabled) { mb.enabled = false; n++; }
            }
        }

        if (ultra)
        {
            if (_tDebandEffect != null)
            {
                var objs = FindSceneObjects(_tDebandEffect);
                for (int i = 0; i < objs.Length; i++)
                {
                    var mb = objs[i] as MonoBehaviour;
                    if (mb != null && mb.enabled) { mb.enabled = false; n++; }
                }
            }
            if (_tVignetteCA != null)
            {
                var objs = FindSceneObjects(_tVignetteCA);
                for (int i = 0; i < objs.Length; i++)
                {
                    var mb = objs[i] as MonoBehaviour;
                    if (mb == null) continue;
                    TrySetFloat(mb, "chromaticAberration", 0f);
                    TrySetFloat(mb, "blur", 0f);
                    n++;
                }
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
            int scaledMax = Mathf.Max(2, Mathf.RoundToInt(main.maxParticles * factor));
            if (scaledMax != main.maxParticles)
            {
                main.maxParticles = scaledMax;
                n++;
            }
        }
        return n;
    }

    static int TuneVisualMode()
    {
        if (_visualMode == "classic") return 0;
        int n = 0;

        float satMult = 1.0f;
        float satOverride = -1f;
        float brightAdd = 0f;
        float contrastMult = 1.0f;
        float bloomBoost = 1.0f;
        bool warmGold = false;
        bool reduceShake = false;

        switch (_visualMode)
        {
            case "vibrant":
                satMult = 1.24f;
                contrastMult = 1.06f;
                break;
            case "boss_clarity":
                satMult = 1.08f;
                brightAdd = 0.04f;
                contrastMult = 1.05f;
                reduceShake = true;
                break;
            case "noir":
                satOverride = 0.10f;
                contrastMult = 1.18f;
                bloomBoost = 1.15f;
                break;
            case "golden":
                satMult = 1.15f;
                brightAdd = 0.02f;
                bloomBoost = 1.20f;
                warmGold = true;
                break;
            default:
                return 0;
        }

        if (_tColorCurvesManager != null)
        {
            var objs = FindSceneObjects(_tColorCurvesManager);
            var updateScript = _tColorCurvesManager.GetMethod("UpdateScript", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                if (satOverride >= 0f)
                {
                    TrySetFloat(mb, "SaturationA", satOverride);
                    TrySetFloat(mb, "SaturationB", satOverride);
                }
                else if (Mathf.Abs(satMult - 1f) > 0.001f)
                {
                    TryScaleFloat(mb, "SaturationA", satMult);
                    TryScaleFloat(mb, "SaturationB", satMult);
                }
                if (warmGold)
                {
                    TryTintColor(mb, "AmbientColorA", new Color(1.08f, 0.96f, 0.80f, 1f));
                    TryTintColor(mb, "AmbientColorB", new Color(1.08f, 0.96f, 0.80f, 1f));
                    TryTintColor(mb, "HeroLightColorA", new Color(1.10f, 0.96f, 0.78f, 1f));
                    TryTintColor(mb, "HeroLightColorB", new Color(1.10f, 0.96f, 0.78f, 1f));
                }
                if (updateScript != null)
                {
                    try { updateScript.Invoke(mb, null); } catch { }
                }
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
                if (satOverride >= 0f) TrySetFloat(mb, "saturation", satOverride);
                else if (Mathf.Abs(satMult - 1f) > 0.001f) TryScaleFloat(mb, "saturation", satMult);
                if (updateParams != null)
                {
                    try { updateParams.Invoke(mb, null); } catch { }
                }
                n++;
            }
        }

        if ((Mathf.Abs(brightAdd) > 0.001f || Mathf.Abs(contrastMult - 1f) > 0.001f) && _tBrightnessEffect != null)
        {
            var objs = FindSceneObjects(_tBrightnessEffect);
            var updateProps = _tBrightnessEffect.GetMethod("UpdateProperties", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                if (Mathf.Abs(brightAdd) > 0.001f) TryAddFloat(mb, "_Brightness", brightAdd);
                if (Mathf.Abs(contrastMult - 1f) > 0.001f) TryScaleFloat(mb, "_Contrast", contrastMult);
                if (updateProps != null)
                {
                    try { updateProps.Invoke(mb, null); } catch { }
                }
                n++;
            }
        }

        if (Mathf.Abs(bloomBoost - 1f) > 0.001f && _bloomQuality != "off" && _tBloomOptimized != null)
        {
            var objs = FindSceneObjects(_tBloomOptimized);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null || !mb.enabled) continue;
                TryScaleFloat(mb, "intensity", bloomBoost);
                n++;
            }
        }

        if (reduceShake && _tCameraShakeManager != null)
        {
            var objs = FindSceneObjects(_tCameraShakeManager);
            for (int i = 0; i < objs.Length; i++)
            {
                var mb = objs[i] as MonoBehaviour;
                if (mb == null) continue;
                TryScaleFloat(mb, "shakeMultiplier", 0.45f);
                n++;
            }
        }

        return n;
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

    static void TryScaleFloat(object target, string field, float mult)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(float))
        {
            float cur = (float)f.GetValue(target);
            f.SetValue(target, cur * mult);
            return;
        }
        var p = target.GetType().GetProperty(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (p != null && p.PropertyType == typeof(float) && p.CanRead && p.CanWrite)
        {
            float cur = (float)p.GetValue(target);
            p.SetValue(target, cur * mult);
        }
    }

    static void TryAddFloat(object target, string field, float delta)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(float))
        {
            float cur = (float)f.GetValue(target);
            f.SetValue(target, cur + delta);
        }
    }

    static void TryTintColor(object target, string field, Color mult)
    {
        var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null && f.FieldType == typeof(Color))
        {
            Color c = (Color)f.GetValue(target);
            f.SetValue(target, new Color(
                Mathf.Clamp01(c.r * mult.r),
                Mathf.Clamp01(c.g * mult.g),
                Mathf.Clamp01(c.b * mult.b),
                c.a));
        }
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
/// Renders the soft ambient darkness cutout mask at 1/4 width x 1/4 height
/// (e.g. 480x300 instead of 1920x1200 -> 16x fewer pixels) with bilinear
/// filtering while publishing the exact same global shader properties.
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

        int tw = Mathf.Max(256, (_mainCamera.pixelWidth / _divisor / 4) * 4);
        int th = Mathf.Max(160, (_mainCamera.pixelHeight / _divisor / 4) * 4);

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
#endif
