// AndroidRumble — make the game's vibration actually reach the device and
// connected Bluetooth/USB controllers.
//
// Vibration is not broken in this port; it was never implemented for Android at
// all, and the reason is three lines deep in the game's own code:
//
//     VibrationManager.GetMixer()      -> DesktopPlatform's GamepadVibrationMixer
//     PlatformVibrationHelper.Update() -> InputManager.ActiveDevice.Vibrate(s, l)
//     InControl.InputDevice.Vibrate(float, float) { }        // empty virtual
//
// The game mixes its haptics correctly every frame and then hands the result to
// an InControl InputDevice. Only the console and native-input devices override
// Vibrate; a UnityInputDevice -- which is what every Android controller and
// handheld built-in pad becomes -- inherits the empty base method, so the
// values are computed and dropped on the floor.
//
// This reads GamepadVibrationMixer.CurrentValues and drives:
//   1. Connected external gamepads (Xbox / DualSense / Switch / USB) via
//      Android 12+ (API 31+) InputDevice.getVibratorManager() dual-motor
//      CombinedVibration.startParallel(), with Unity InputSystem
//      Gamepad.SetMotorSpeeds(large, small) as fallback.
//   2. The device's built-in vibrator (phones & Android handhelds like AYN Thor)
//      when no external gamepad vibrator is driving rumble (or when playing on
//      a handheld with built-in haptics). Devices without a built-in motor
//      (e.g. tablets like Galaxy Tab A9+) still get full controller rumble.
//
// Knobs, live, for tuning without a rebuild (see TrapProbe for the same idiom):
//
//     F=/sdcard/Android/data/com.jakobkhansen.silksong/files/rumble
//     adb shell "echo 'log=1' > $F"        # log what is being played
//     adb shell "echo 'off=1' > $F"        # disable entirely
//     adb shell "echo 'scale=1.5' > $F"    # amplitude multiplier
//     adb shell "echo 'test=1' > $F"       # play a pulse now, to prove the path

#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

public class AndroidRumble : MonoBehaviour
{
    const string FILE = "rumble";
    const string Tag = "[AndroidRumble] ";

    // How often we are willing to talk to the vibrator. Every frame would be a
    // JNI call at 120 Hz for no benefit: the actuator cannot follow that, and
    // each vibrate() call restarts the effect. 60 ms is well under the shortest
    // haptic the game plays and cheap enough to be invisible.
    const float RefreshInterval = 0.06f;

    // Each effect is asked for slightly longer than the refresh interval so that
    // a continuous rumble has no audible gap between refreshes; the next call
    // supersedes it before it ends.
    const long EffectMs = 95;

    // Below this the actuator either does nothing or buzzes unpleasantly, and
    // the game frequently mixes down to a very small residual value.
    const float MinAmplitude = 0.02f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        var go = new GameObject("AndroidRumble");
        DontDestroyOnLoad(go);
        go.AddComponent<AndroidRumble>();
    }

    // Built-in handset/handheld vibrator
    AndroidJavaObject _vibrator;
    AndroidJavaClass _effectClass;
    AndroidJavaObject _attributes;
    bool _hasAmplitude;
    bool _builtInChecked;
    bool _builtInDead;

    // External gamepad vibrators (Android 12+ InputDevice.getVibratorManager)
    sealed class PadVibrator
    {
        public int DeviceId;
        public string Name;
        public AndroidJavaObject Manager;
        public int[] MotorIds;
        public AndroidJavaObject DefaultVibrator;
        public bool HasAmplitude;
    }

    readonly List<PadVibrator> _padVibrators = new List<PadVibrator>();
    AndroidJavaClass _inputDeviceClass;
    AndroidJavaClass _combinedClass;
    bool _padJniInitialized;
    bool _padJniSupported;

    float _nextRefresh;
    float _nextDeviceScan;
    float _playingLarge = -1f;
    float _playingSmall = -1f;
    GamepadVibrationMixer _mixer;

    void OnDestroy()
    {
        try { Stop(); } catch (Exception) { }
        DisposeAll();
    }

    void OnApplicationPause(bool paused)
    {
        if (paused) Stop();
    }

    void DisposeAll()
    {
        for (int i = 0; i < _padVibrators.Count; i++)
        {
            try { _padVibrators[i].DefaultVibrator?.Dispose(); } catch (Exception) { }
            try { _padVibrators[i].Manager?.Dispose(); } catch (Exception) { }
        }
        _padVibrators.Clear();

        if (_vibrator != null) { _vibrator.Dispose(); _vibrator = null; }
        if (_effectClass != null) { _effectClass.Dispose(); _effectClass = null; }
        if (_attributes != null) { _attributes.Dispose(); _attributes = null; }
        if (_inputDeviceClass != null) { _inputDeviceClass.Dispose(); _inputDeviceClass = null; }
        if (_combinedClass != null) { _combinedClass.Dispose(); _combinedClass = null; }
    }

    // ─── built-in vibrator ──────────────────────────────────────────────────

    bool EnsureBuiltInVibrator()
    {
        if (_builtInDead) return false;
        if (_vibrator != null) return true;
        if (_builtInChecked) return false;
        _builtInChecked = true;

        try
        {
            AndroidJavaObject ctx = Context();
            if (ctx == null) { _builtInDead = true; return false; }

            int sdk;
            using (var version = new AndroidJavaClass("android.os.Build$VERSION"))
                sdk = version.GetStatic<int>("SDK_INT");

            if (sdk >= 31)
            {
                using (var mgr = ctx.Call<AndroidJavaObject>("getSystemService", "vibrator_manager"))
                {
                    if (mgr == null) { _builtInDead = true; return false; }
                    _vibrator = mgr.Call<AndroidJavaObject>("getDefaultVibrator");
                }
            }
            else
            {
                _vibrator = ctx.Call<AndroidJavaObject>("getSystemService", "vibrator");
            }
            ctx.Dispose();

            if (_vibrator == null || !_vibrator.Call<bool>("hasVibrator"))
            {
                Debug.Log(Tag + "device reports no built-in vibrator; external controller rumble remains active");
                if (_vibrator != null) { _vibrator.Dispose(); _vibrator = null; }
                _builtInDead = true;
                return false;
            }

            _hasAmplitude = _vibrator.Call<bool>("hasAmplitudeControl");
            if (_effectClass == null) _effectClass = new AndroidJavaClass("android.os.VibrationEffect");
            _attributes = BuildGameAttributes();

            Debug.Log(Tag + "built-in vibrator ready (sdk=" + sdk + " amplitudeControl=" + _hasAmplitude
                      + " gameAttributes=" + (_attributes != null) + ")");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + "built-in vibrator unavailable: " + e.Message);
            _builtInDead = true;
            return false;
        }
    }

    // ─── external Bluetooth/USB gamepad vibrators (API 31+) ─────────────────

    void EnsurePadJni()
    {
        if (_padJniInitialized) return;
        _padJniInitialized = true;
        try
        {
            using (var ver = new AndroidJavaClass("android.os.Build$VERSION"))
            {
                if (ver.GetStatic<int>("SDK_INT") < 31) return;
            }
            _inputDeviceClass = new AndroidJavaClass("android.view.InputDevice");
            if (_effectClass == null) _effectClass = new AndroidJavaClass("android.os.VibrationEffect");
            _combinedClass = new AndroidJavaClass("android.os.CombinedVibration");
            _padJniSupported = true;
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + "external gamepad VibratorManager JNI unavailable: " + e.Message);
            _padJniSupported = false;
        }
    }

    void RefreshPadVibrators()
    {
        EnsurePadJni();
        if (!_padJniSupported) return;

        try
        {
            int[] ids = _inputDeviceClass.CallStatic<int[]>("getDeviceIds");
            if (ids == null) return;

            var alive = new HashSet<int>();
            for (int i = 0; i < ids.Length; i++)
            {
                int id = ids[i];
                using (var dev = _inputDeviceClass.CallStatic<AndroidJavaObject>("getDevice", id))
                {
                    if (dev == null) continue;
                    int sources = dev.Call<int>("getSources");
                    // SOURCE_GAMEPAD = 0x00000401, SOURCE_JOYSTICK = 0x01000010
                    bool isGamepad = ((sources & 0x00000401) == 0x00000401) || ((sources & 0x01000010) == 0x01000010);
                    if (!isGamepad) continue;

                    alive.Add(id);
                    bool exists = false;
                    for (int j = 0; j < _padVibrators.Count; j++)
                    {
                        if (_padVibrators[j].DeviceId == id) { exists = true; break; }
                    }
                    if (exists) continue;

                    var vm = dev.Call<AndroidJavaObject>("getVibratorManager");
                    if (vm == null) continue;
                    int[] motorIds = vm.Call<int[]>("getVibratorIds");
                    if (motorIds == null || motorIds.Length == 0)
                    {
                        vm.Dispose();
                        continue;
                    }

                    var defVib = vm.Call<AndroidJavaObject>("getDefaultVibrator");
                    bool hasAmp = defVib != null && defVib.Call<bool>("hasAmplitudeControl");
                    string devName = dev.Call<string>("getName") ?? ("id=" + id);
                    _padVibrators.Add(new PadVibrator
                    {
                        DeviceId = id,
                        Name = devName,
                        Manager = vm,
                        MotorIds = motorIds,
                        DefaultVibrator = defVib,
                        HasAmplitude = hasAmp
                    });
                    Debug.Log(Tag + "controller rumble ready on '" + devName
                              + "' (motors=" + motorIds.Length + ", amplitude=" + hasAmp + ")");
                }
            }

            for (int i = _padVibrators.Count - 1; i >= 0; i--)
            {
                if (!alive.Contains(_padVibrators[i].DeviceId))
                {
                    try { _padVibrators[i].DefaultVibrator?.Dispose(); } catch (Exception) { }
                    try { _padVibrators[i].Manager?.Dispose(); } catch (Exception) { }
                    _padVibrators.RemoveAt(i);
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + "RefreshPadVibrators failed: " + e.Message);
        }
    }

    static AndroidJavaObject Context()
    {
        try
        {
            using (var thread = new AndroidJavaClass("android.app.ActivityThread"))
            {
                var app = thread.CallStatic<AndroidJavaObject>("currentApplication");
                if (app != null) return app;
            }
        }
        catch (Exception) { }

        try
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                return player.GetStatic<AndroidJavaObject>("currentActivity");
        }
        catch (Exception) { }

        return null;
    }

    // ─── the game's side ────────────────────────────────────────────────────

    GamepadVibrationMixer Mixer()
    {
        if (_mixer != null) return _mixer;
        try { _mixer = VibrationManager.GetMixer() as GamepadVibrationMixer; }
        catch (Exception) { _mixer = null; }
        return _mixer;
    }

    void LateUpdate()
    {
        RefreshFlags();
        if (Flag("off", false)) { Stop(); return; }

        if (Time.unscaledTime >= _nextDeviceScan)
        {
            _nextDeviceScan = Time.unscaledTime + 3.0f;
            RefreshPadVibrators();
        }

        if (Flag("test", false) && !_testedThisFlagSet)
        {
            _testedThisFlagSet = true;
            PlayAll(1f, 1f);
            Debug.Log(Tag + "test pulse");
            return;
        }

        if (Time.unscaledTime < _nextRefresh) return;
        _nextRefresh = Time.unscaledTime + RefreshInterval;

        if (VibrationManager.VibrationSetting == VibrationManager.VibrationSettings.Off)
        {
            Stop();
            return;
        }

        var mixer = Mixer();
        if (mixer == null) { Stop(); return; }

        GamepadVibrationMixer.GamepadVibrationEmission.Values v = mixer.CurrentValues;
        float scale = Num("scale", 1f);
        float large = Mathf.Clamp01(v.Large * scale);
        float small = Mathf.Clamp01(v.Small * scale);

        if (large < MinAmplitude && small < MinAmplitude)
        {
            Stop();
            return;
        }

        PlayAll(large, small);
    }

    bool _testedThisFlagSet;

    void PlayAll(float large, float small)
    {
        bool drovePad = false;
        if (_padVibrators.Count > 0)
        {
            PlayPadRumble(large, small);
            drovePad = true;
        }
        else
        {
            // Fallback to Unity InputSystem motor API when Android InputDevice has no VibratorManager.
            if (_playingLarge < 0f || Mathf.Abs(large - _playingLarge) >= 0.03f || Mathf.Abs(small - _playingSmall) >= 0.03f)
            {
                SetInputSystemMotors(large, small);
            }
        }

        // Drive built-in handset/handheld vibrator when available and not already driving an external pad.
        if (!drovePad && EnsureBuiltInVibrator())
        {
            float peak = Mathf.Max(large, small);
            float prevPeak = Mathf.Max(_playingLarge, _playingSmall);
            if (_playingLarge < 0f || Mathf.Abs(peak - prevPeak) >= 0.05f)
            {
                PlayBuiltIn(peak);
            }
        }

        _playingLarge = large;
        _playingSmall = small;

        if (Flag("log", false))
            Debug.Log(Tag + "large=" + large.ToString("0.00") + " small=" + small.ToString("0.00") + " pads=" + _padVibrators.Count);
    }

    void PlayPadRumble(float large, float small)
    {
        for (int i = 0; i < _padVibrators.Count; i++)
        {
            var pv = _padVibrators[i];
            try
            {
                if (pv.MotorIds.Length >= 2)
                {
                    int ampL = large >= MinAmplitude ? Mathf.Clamp(Mathf.RoundToInt(large * 255f), 1, 255) : 0;
                    int ampS = small >= MinAmplitude ? Mathf.Clamp(Mathf.RoundToInt(small * 255f), 1, 255) : 0;
                    using (var parallel = _combinedClass.CallStatic<AndroidJavaObject>("startParallel"))
                    {
                        bool added = false;
                        if (ampL > 0)
                        {
                            using (var effL = _effectClass.CallStatic<AndroidJavaObject>("createOneShot", EffectMs, pv.HasAmplitude ? ampL : -1))
                            {
                                parallel.Call<AndroidJavaObject>("addVibrator", pv.MotorIds[0], effL)?.Dispose();
                                added = true;
                            }
                        }
                        if (ampS > 0)
                        {
                            using (var effS = _effectClass.CallStatic<AndroidJavaObject>("createOneShot", EffectMs, pv.HasAmplitude ? ampS : -1))
                            {
                                parallel.Call<AndroidJavaObject>("addVibrator", pv.MotorIds[1], effS)?.Dispose();
                                added = true;
                            }
                        }
                        if (added)
                        {
                            using (var combined = parallel.Call<AndroidJavaObject>("combine"))
                                pv.Manager.Call("vibrate", combined);
                        }
                    }
                }
                else if (pv.DefaultVibrator != null)
                {
                    float peak = Mathf.Max(large, small);
                    int amp = Mathf.Clamp(Mathf.RoundToInt(peak * 255f), 1, 255);
                    using (var eff = _effectClass.CallStatic<AndroidJavaObject>("createOneShot", EffectMs, pv.HasAmplitude ? amp : -1))
                        pv.DefaultVibrator.Call("vibrate", eff);
                }
            }
            catch (Exception) { }
        }
    }

    static void SetInputSystemMotors(float large, float small)
    {
        try
        {
            var pads = Gamepad.all;
            for (int i = 0; i < pads.Count; i++)
            {
                var gp = pads[i];
                if (gp != null) gp.SetMotorSpeeds(large, small);
            }
        }
        catch (Exception) { }
    }

    static AndroidJavaObject BuildGameAttributes()
    {
        try
        {
            using (var attrClass = new AndroidJavaClass("android.media.AudioAttributes"))
            using (var builder = new AndroidJavaObject("android.media.AudioAttributes$Builder"))
            {
                int usageGame = attrClass.GetStatic<int>("USAGE_GAME");
                int sonification = attrClass.GetStatic<int>("CONTENT_TYPE_SONIFICATION");
                using (var withUsage = builder.Call<AndroidJavaObject>("setUsage", usageGame))
                using (var withType = withUsage.Call<AndroidJavaObject>("setContentType", sonification))
                    return withType.Call<AndroidJavaObject>("build");
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + "could not build game vibration attributes: " + e.Message);
            return null;
        }
    }

    void PlayBuiltIn(float amplitude)
    {
        try
        {
            int amp = Mathf.Clamp(Mathf.RoundToInt(amplitude * 255f), 1, 255);
            using (var effect = _effectClass.CallStatic<AndroidJavaObject>(
                       "createOneShot", EffectMs, _hasAmplitude ? amp : -1))
            {
                if (_attributes != null) _vibrator.Call("vibrate", effect, _attributes);
                else _vibrator.Call("vibrate", effect);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + "built-in vibrate failed, disabling: " + e.Message);
            _builtInDead = true;
        }
    }

    void Stop()
    {
        if (_playingLarge < 0f && _playingSmall < 0f) return;
        _playingLarge = -1f;
        _playingSmall = -1f;

        SetInputSystemMotors(0f, 0f);

        for (int i = 0; i < _padVibrators.Count; i++)
        {
            try { _padVibrators[i].Manager?.Call("cancel"); } catch (Exception) { }
        }
        try { if (_vibrator != null) _vibrator.Call("cancel"); } catch (Exception) { }
    }

    // ─── knobs ──────────────────────────────────────────────────────────────

    static Dictionary<string, string> _flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    static float _nextFlagRead;

    void RefreshFlags()
    {
        if (Time.unscaledTime < _nextFlagRead) return;
        _nextFlagRead = Time.unscaledTime + 1f;

        var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = Path.Combine(Application.persistentDataPath, FILE);
            if (File.Exists(path))
                foreach (string tok in File.ReadAllText(path)
                             .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = tok.IndexOf('=');
                    if (eq > 0) next[tok.Substring(0, eq)] = tok.Substring(eq + 1);
                }
        }
        catch (Exception) { return; }

        if (next.Count == 0 && _flags.Count == 0) return;
        _flags = next;
        if (!Flag("test", false)) _testedThisFlagSet = false;
    }

    static bool Flag(string key, bool fallback)
    {
        string v;
        if (!_flags.TryGetValue(key, out v)) return fallback;
        return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    static float Num(string key, float fallback)
    {
        string v; float parsed;
        if (!_flags.TryGetValue(key, out v)) return fallback;
        return float.TryParse(v, out parsed) ? parsed : fallback;
    }
}
#endif
