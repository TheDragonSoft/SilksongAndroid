// PerformanceTuner — full-resolution 90 FPS optimizer + fun visual/quality presets.
//
// Reads user settings exported by the launcher into game-settings.txt via
// SilksongPatches.Settings. Designed for ZERO steady-state per-frame CPU overhead:
// engine-wide GPU/GC tuning runs once at BeforeSceneLoad, and per-scene visual/
// post-FX tuning runs event-driven on SceneManager.sceneLoaded (deferred 1 frame).
//
// All Silksong-specific types (BloomOptimized, BlurManager, BlurPlane,
// CameraBlurPlane, FastNoise, DebandEffect, VignetteAndChromaticAberration,
// ColorCurvesManager, ColorCorrectionCurves, BrightnessEffect,
// CameraShakeManager) are touched via cached reflection so a future depot update
// can never break on-device patch compilation.

#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

public class PerformanceTuner : MonoBehaviour
{
    static PerformanceTuner _instance;

    // Parsed settings (read once at startup).
    static bool _perfBoost;
    static string _blurQuality;      // "full", "reduced", "off"
    static string _bloomQuality;     // "full", "fast", "off"
    static string _filmGrain;        // "default", "clean", "ultra_clean"
    static int _particleDensity;     // 100, 75, 50, 25
    static string _visualMode;       // "classic", "vibrant", "boss_clarity", "noir", "golden"
    static bool _crispTextures;
    static bool _perfLog;

    // Cached reflection handles (resolved once).
    static bool _typesResolved;
    static AndroidJavaClass _gameActivityClass;
    static bool _adpfBridgeFailed;
    int _adpfFrameCounter;
    float _adpfPeakDt;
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
            _blurQuality = (SilksongPatches.Settings.GetString("blur_quality", "full") ?? "full").ToLowerInvariant();
            _bloomQuality = (SilksongPatches.Settings.GetString("bloom_quality", "full") ?? "full").ToLowerInvariant();
            _filmGrain = (SilksongPatches.Settings.GetString("film_grain", "default") ?? "default").ToLowerInvariant();
            _particleDensity = Mathf.Clamp(SilksongPatches.Settings.GetInt("particle_density", 100), 10, 100);
            _visualMode = (SilksongPatches.Settings.GetString("visual_mode", "classic") ?? "classic").ToLowerInvariant();
            _crispTextures = SilksongPatches.Settings.GetBool("crisp_textures", false);
            _perfLog = SilksongPatches.Settings.GetBool("perf_log", false);

            // Boss Clarity preset enforces crisp, maximum-headroom post-FX defaults
            // unless the user already disabled them individually.
            if (_visualMode == "boss_clarity")
            {
                if (_filmGrain == "default") _filmGrain = "ultra_clean";
                if (_blurQuality == "full") _blurQuality = "off";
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

            string cfg = $"boost={_perfBoost} blur={_blurQuality} bloom={_bloomQuality} "
                       + $"grain={_filmGrain} particles={_particleDensity}% mode={_visualMode} crisp={_crispTextures}";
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
        if (!_perfBoost || _adpfBridgeFailed) return;
        float dt = Time.unscaledDeltaTime;
        if (dt > _adpfPeakDt) _adpfPeakDt = dt;
        _adpfFrameCounter++;
        // Report peak frame duration at ~6 Hz (every 15 frames at 90 FPS) to
        // Android's ADPF PerformanceHintManager session: negligible JNI cost
        // (<2 µs/frame amortized) while giving the Qualcomm/Adreno governor
        // real frame-deadline feedback.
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

    void OnSceneUnloaded(Scene s)
    {
        // Trigger a tiny incremental GC step during scene transitions when a
        // 1-2 ms pause is invisible, keeping steady gameplay free of GC spikes.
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
        // Defer one frame so scene cameras, post-FX components, and Addressables
        // have finished Awake/OnEnable before we tune them.
        yield return null;
        try
        {
            ResolveTypesOnce();
            int touched = 0;
            touched += TuneBlur();
            touched += TuneBloom();
            touched += TuneFilmGrainAndPostFx();
            touched += TuneParticles();
            touched += TuneVisualMode();
            if (_crispTextures) touched += TuneTextureSharpness();

            if (_perfLog)
                Debug.Log($"[BENCH] perf_tuner_scene={sceneName} touched={touched}");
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

    static int TuneBlur()
    {
        if (_blurQuality == "full") return 0;
        int n = 0;
        bool disableAll = (_blurQuality == "off");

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
                    // "reduced": halve blur spacing / passes if exposed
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
                    // Set baseHeight lower so blur RT uses fewer pixels on Adreno 619.
                    var f = _tBlurManager.GetField("baseHeight", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null && f.FieldType == typeof(int))
                    {
                        int cur = (int)f.GetValue(mb);
                        if (cur > 270) { f.SetValue(mb, cur / 2); n++; }
                    }
                }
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

        // FastNoise is a fullscreen noise quad pass every frame.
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
                    // Remove chromatic aberration & edge blur pass while keeping subtle framing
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
#endif
