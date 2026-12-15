// ShaderWarmup — eliminates the 0.5-1 s per-shader-on-first-use
// hitches that show up the first time a scene draws something with
// a new shader. On Adreno's Vulkan driver every shader pipeline
// gets compiled lazily on first draw: when a scene transition
// loads a new bundle with previously-unused shaders, the first
// frame that touches them blocks while the driver builds the
// pipeline state object (PSO), and the player sees a stutter
// (sometimes a long enough one for the framerate counter to dip
// into the teens).
//
// `Shader.WarmupAllShaders()` walks every Shader Unity currently
// has loaded and forces the driver to build PSOs for them up
// front. Doing it ONCE after each scene load front-loads the cost
// into the load transition — where a brief pause is already
// expected — and trades for smooth gameplay afterwards.
//
// We don't try to be clever about deduplication: subsequent
// WarmupAllShaders calls on already-compiled shaders are cheap
// (the Adreno driver checks its PSO cache and returns instantly).
// The expensive work only happens when a shader is genuinely new.
//
// Defers one frame via a coroutine so the warmup runs AFTER scene
// rendering has actually wired up — calling it inside the
// sceneLoaded callback can race with addressables that finish
// loading mid-frame and miss some shaders.

#if UNITY_ANDROID && !UNITY_EDITOR
using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;

public class ShaderWarmup : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        // The frame rate is ResolutionConfigurator's business; it runs earlier
        // (BeforeSceneLoad) and owns display settings generally.
        var go = new GameObject("__ShaderWarmup__");
        DontDestroyOnLoad(go);
        go.AddComponent<ShaderWarmup>();
        Debug.Log("[ShaderWarmup] registered");
    }

    static readonly System.Collections.Generic.HashSet<string> _warmedScenes =
        new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
    static bool _combatVariantsWarmed;

    void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;
    void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;

    void OnSceneLoaded(Scene s, LoadSceneMode m)
    {
        if (SilksongPatches.Settings.GetBool("perf_log", false))
            Debug.Log($"[BENCH] scene_loaded={s.name} t_ms={(long)(Time.realtimeSinceStartup * 1000f)}");
        if (!_warmedScenes.Add(s.name)) return;
        StartCoroutine(WarmAfterFrame(s.name));
    }

    static IEnumerator WarmAfterFrame(string sceneName)
    {
        // Defer one frame so the scene's active renderers have
        // initialised and any "Activate on load = true"
        // addressable bundles have hit the engine.
        yield return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Shader.WarmupAllShaders();
        if (!_combatVariantsWarmed &&
            sceneName != null &&
            sceneName.IndexOf("Menu", System.StringComparison.OrdinalIgnoreCase) < 0)
        {
            _combatVariantsWarmed = true;
            WarmCombatVariants();
        }
        var ms = sw.ElapsedMilliseconds;
        bool bench = SilksongPatches.Settings.GetBool("perf_log", false);
        // Only log when it took something noticeable (or when perf_log
        // benchmark logging is active) — quiet by default so the on-screen
        // log panel + logcat aren't spammed with "0ms" lines after the first
        // warmup pre-builds everything.
        if (bench)
            Debug.Log($"[BENCH] shader_warmup={sceneName} ms={ms}");
        if (ms > 20)
            Debug.Log($"[ShaderWarmup] {sceneName}: WarmupAllShaders {ms}ms");
    }

    // Pre-compile Silksong's common combat keyword combinations (hit flashes, poison,
    // black-threaded enemies, ambient tinting) once on the first gameplay scene so
    // first-hit combat never stalls Adreno's Vulkan PSO compiler.
    static void WarmCombatVariants()
    {
        try
        {
            string[] shaderNames = {
                "Sprites/Lit",
                "Sprites/Cherry-Default",
                "Hollow Knight/Grass-Diffuse-Batchable",
            };
            string[][] keywordSets = {
                System.Array.Empty<string>(),
                new[] { "AMBIENT_LERP" },
                new[] { "COLOR_FLASH" },
                new[] { "AMBIENT_LERP", "COLOR_FLASH" },
                new[] { "BLACK_THREADED" },
                new[] { "POISON" },
            };

            var svc = new ShaderVariantCollection();
            int added = 0;
            for (int i = 0; i < shaderNames.Length; i++)
            {
                var sh = Shader.Find(shaderNames[i]);
                if (sh == null) continue;
                for (int k = 0; k < keywordSets.Length; k++)
                {
                    try
                    {
                        var v = new ShaderVariantCollection.ShaderVariant(
                            sh, UnityEngine.Rendering.PassType.Normal, keywordSets[k]);
                        if (svc.Add(v)) added++;
                    }
                    catch { }
                }
            }
            if (added > 0) svc.WarmUp();
            Object.Destroy(svc);
        }
        catch { }
    }
}
#endif
