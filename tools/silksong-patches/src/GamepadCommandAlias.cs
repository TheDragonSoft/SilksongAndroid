// GamepadCommandAlias -- pause and inventory on PlayStation and Xbox pads.
//
// On Android the game falls back to Xbox 360 bindings for every controller
// (InputHandler.SetActiveGamepadType only handles desktop platforms), which
// binds OpenInventory to InControl's Back (100) and Pause to Start (101) —
// while Xbox One/Series layouts also use View (109) / Menu (106) and generic
// pads use Select (102) / Start (101).
//
// NewUnityInputDevice registers the two middle buttons under the controller's
// detected style (e.g. Select/Start on Unknown, View/Menu on XboxOne,
// Share/Options on DualShock4). A binding looks its control up by exact
// InputControlType, finds nothing, and the button is dead — most noticeably
// Xbox View/Back failing to open Inventory because only Select was aliased.
//
// Fix: alias whichever left-command control the device actually populates
// across ALL of Select (102), Back (100), and View (109), and likewise alias
// the right-command control across Start (101), Menu (106), and Options (104).
// Also ensure OpenInventory accepts Select/Back/View and Pause accepts
// Start/Menu so remaps or layout changes cannot leave Inventory dead.

#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Reflection;
using InControl;
using UnityEngine;

public class GamepadCommandAlias : MonoBehaviour
{
    const string Tag = "[GamepadCommandAlias] ";
    const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Instance;

    // protected InputControl[] ControlsByTarget { get; private set; }
    static readonly PropertyInfo ByTargetProperty =
        typeof(InputDevice).GetProperty("ControlsByTarget", Priv);
    static readonly FieldInfo ByTargetField =
        typeof(InputDevice).GetField("<ControlsByTarget>k__BackingField", Priv);

    static readonly InputControlType[] LeftTargets =
        { InputControlType.Select, InputControlType.Back, InputControlType.View };
    static readonly InputControlType[] RightTargets =
        { InputControlType.Start, InputControlType.Menu, InputControlType.Options };

    readonly HashSet<InputDevice> _aliased = new HashSet<InputDevice>();
    bool _hooked;
    float _nextCheck;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        var go = new GameObject("GamepadCommandAlias");
        DontDestroyOnLoad(go);
        go.AddComponent<GamepadCommandAlias>();
    }

    void Update()
    {
        if (!_hooked && InputManager.IsSetup)
        {
            InputManager.OnDeviceAttached += Alias;
            InputManager.OnReset += OnInControlReset;
            foreach (InputDevice device in InputManager.Devices) Alias(device);
            _hooked = true;
        }

        if (Time.unscaledTime >= _nextCheck)
        {
            _nextCheck = Time.unscaledTime + 1.0f;
            if (InputManager.IsSetup)
            {
                foreach (InputDevice device in InputManager.Devices)
                {
                    if (!_aliased.Contains(device)) Alias(device);
                }
            }
            EnsureCommandBindings();
        }
    }

    void OnInControlReset()
    {
        _hooked = false;
        _aliased.Clear();
    }

    void Alias(InputDevice device)
    {
        if (device == null) return;
        try
        {
            InputControl[] byTarget = ControlsByTarget(device);
            if (byTarget == null) return;

            InputDeviceStyle style = device.DeviceStyle;

            InputControl leftCtrl = FindControl(device, byTarget, new[]
            {
                style.LeftCommandControl(),
                InputControlType.Select,
                InputControlType.Back,
                InputControlType.View,
                InputControlType.Share,
                InputControlType.TouchPadButton
            });
            int left = AliasOnto(byTarget, leftCtrl, LeftTargets);

            InputControl rightCtrl = FindControl(device, byTarget, new[]
            {
                style.RightCommandControl(),
                InputControlType.Start,
                InputControlType.Menu,
                InputControlType.Options
            });
            int right = AliasOnto(byTarget, rightCtrl, RightTargets);

            if (left + right > 0)
            {
                Debug.Log(Tag + "'" + device.Name + "' (" + style + "): left="
                          + (leftCtrl != null ? leftCtrl.Target.ToString() : "none")
                          + " -> Select/Back/View, right="
                          + (rightCtrl != null ? rightCtrl.Target.ToString() : "none")
                          + " -> Start/Menu/Options");
            }

            _aliased.Add(device);
        }
        catch (Exception e)
        {
            Debug.LogWarning(Tag + e);
        }
    }

    static InputControl FindControl(InputDevice device, InputControl[] byTarget, InputControlType[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            var c = candidates[i];
            int idx = (int)c;
            if (idx >= 0 && idx < byTarget.Length && device.HasControl(c) && byTarget[idx] != null)
                return byTarget[idx];
        }
        return null;
    }

    static int AliasOnto(InputControl[] byTarget, InputControl source, InputControlType[] targets)
    {
        if (source == null) return 0;
        int mapped = 0;
        for (int i = 0; i < targets.Length; i++)
        {
            int idx = (int)targets[i];
            if (idx >= 0 && idx < byTarget.Length && byTarget[idx] == null)
            {
                byTarget[idx] = source;
                mapped++;
            }
        }
        return mapped;
    }

    static void EnsureCommandBindings()
    {
        try
        {
            var ih = InputHandler.Instance;
            if (ih == null || ih.inputActions == null) return;

            var inv = ih.inputActions.OpenInventory;
            if (inv != null)
            {
                EnsureBinding(inv, InputControlType.Select);
                EnsureBinding(inv, InputControlType.Back);
                EnsureBinding(inv, InputControlType.View);
            }

            var pause = ih.inputActions.Pause;
            if (pause != null)
            {
                EnsureBinding(pause, InputControlType.Start);
                EnsureBinding(pause, InputControlType.Menu);
            }
        }
        catch (Exception) { }
    }

    static void EnsureBinding(PlayerAction action, InputControlType control)
    {
        var src = new DeviceBindingSource(control);
        if (!action.HasBinding(src)) action.AddBinding(src);
    }

    static InputControl[] ControlsByTarget(InputDevice device)
    {
        if (ByTargetProperty != null) return (InputControl[])ByTargetProperty.GetValue(device, null);
        if (ByTargetField != null) return (InputControl[])ByTargetField.GetValue(device);
        Debug.LogWarning(Tag + "InputDevice.ControlsByTarget not found");
        return null;
    }
}
#endif
