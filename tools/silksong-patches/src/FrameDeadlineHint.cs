// FrameDeadlineHint -- report each frame's work to Android's performance
// hints, so the CPU runs fast enough for frames to make the compositor's
// pickup (issue #17).
//
// The deciding half is in the game shell (tools/depot-to-apk/shell/
// FrameDeadline.java): it knows the system's per-frame deadline and owns the
// hint session. All it is missing is how long each frame actually took, and
// only the engine knows that, so this hands it over once per frame.
//
// "Work" is the previous frame's main-thread time (Unity's CPU Main Thread
// Frame Time, which leaves out the wait for the frame cap) plus its GPU time,
// plus RenderTailNs for the render thread finishing after the main thread
// does. On the Thor at 60 fps that adds up to within a millisecond of the
// measured time from a frame starting to it being done.
//
// One cached JNI call per frame and no allocation. Off with Direct present,
// since that is the mode that needs the deadline.

#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;

public class FrameDeadlineHint : MonoBehaviour
{
    const string Tag = "[FrameDeadline] ";
    const long RenderTailNs = 1_500_000;

    /// True once real CPU+GPU work durations are actively flowing to Android ADPF,
    /// so PerformanceTuner skips its coarser unscaledDeltaTime fallback bridge.
    public static bool IsReportingAdpf { get; private set; }

    ProfilerRecorder _main, _gpu;
    IntPtr _class, _report;
    readonly jvalue[] _args = new jvalue[1];
    bool _directPresent;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        bool directPresent = SilksongPatches.Settings.GetBool("direct_present", false);
        bool perfBoost = SilksongPatches.Settings.GetBool("perf_boost", true);
        if (!directPresent && !perfBoost) return;
        var go = new GameObject("FrameDeadlineHint");
        DontDestroyOnLoad(go);
        var comp = go.AddComponent<FrameDeadlineHint>();
        comp._directPresent = directPresent;
    }

    void Start()
    {
        try
        {
            _main = Recorder("CPU Main Thread Frame Time");
            _gpu = Recorder("GPU Frame Time");
            if (!_main.Valid)
            {
                Debug.LogWarning(Tag + "no main-thread frame time in this player; not reporting");
                enabled = false;
                return;
            }
            string className = _directPresent ? "dev.silksong.shell.FrameDeadline" : "dev.silksong.shell.GameActivity";
            string methodName = _directPresent ? "report" : "reportAdpfWorkDuration";
            using (var cls = new AndroidJavaClass(className))
                _class = AndroidJNI.NewGlobalRef(cls.GetRawClass());
            _report = AndroidJNI.GetStaticMethodID(_class, methodName, "(J)V");
            if (_report == IntPtr.Zero) throw new MissingMethodException(className + "." + methodName);
            IsReportingAdpf = true;
            Debug.Log(Tag + "reporting frame work via " + methodName + " (gpu " + (_gpu.Valid ? "included" : "unavailable") + ")");
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + "off: " + e.Message);
            enabled = false;
        }
    }

    // Unity's built-in counters are listed by name, not by a fixed category,
    // so look the handle up the same way ProfilerTopMarkers does.
    static ProfilerRecorder Recorder(string name)
    {
        var handles = new List<ProfilerRecorderHandle>();
        ProfilerRecorderHandle.GetAvailable(handles);
        foreach (var h in handles)
        {
            try
            {
                if (ProfilerRecorderHandle.GetDescription(h).Name != name) continue;
                var rec = new ProfilerRecorder(h, 1);
                rec.Start();
                return rec;
            }
            catch (Exception) { }
        }
        return default(ProfilerRecorder);
    }

    void LateUpdate()
    {
        long main = _main.LastValue;
        if (main <= 0) return;
        long gpu = _gpu.Valid ? Math.Max(0, _gpu.LastValue) : 0;
        _args[0].j = main + gpu + RenderTailNs;
        AndroidJNI.CallStaticVoidMethod(_class, _report, _args);
    }

    void OnDestroy()
    {
        _main.Dispose();
        _gpu.Dispose();
        if (_class != IntPtr.Zero) AndroidJNI.DeleteGlobalRef(_class);
    }
}
#endif
