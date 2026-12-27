using HarmonyLib;
using MegabonkTogether;
using MegabonkTogether.Configuration;
using MegabonkTogether.FreeForAll;
using Rewired;
using System;
using System.Runtime.InteropServices;
using UnityEngine;
using NativeInput = BepInEx.Unity.IL2CPP.UnityEngine.Input;
using NativeKeyCode = BepInEx.Unity.IL2CPP.UnityEngine.KeyCode;

/// <summary>
/// The game frees the cursor on every mouse move while a window is open, and the choice on top locked it again
/// at the end of the frame. The camera only turns while it is locked, and each lock puts the cursor back in the middle.
/// Now one place decides once per frame: locked, or free while FreeMouseKey is held.
/// </summary>
[HarmonyPatch(typeof(WindowManager), nameof(WindowManager.Update))]
internal static class ChoiceMouse
{
    private const float STUCK_TIME = 0.25f; // Of mouse movement without the cursor moving
    private const int MAX_KICKS = 3; // For each time the key is held, a cursor in a corner looks stuck too

    private static (bool shown, bool free, bool unityKey, bool windowsKey, CursorLockMode lockState, bool visible) last;
    private static bool hasFailed;

    private static int overrides; // How often somebody else changed the cursor while a choice was open
    private static float mouseMoved;
    private static float cursorMoved;
    private static float stuckTime;
    private static int kicks;
    private static Point cursor;

    /// <summary>
    /// The original does nothing but free the cursor. Postfixes run even when it is skipped.
    /// </summary>
    [HarmonyPrefix]
    public static bool Prefix()
    {
        try
        {
            return !Tick();
        }
        catch (Exception ex)
        {
            if (!hasFailed) Plugin.Log.LogError($"[Live] Mouse: {ex}");
            hasFailed = true;
            return true;
        }
    }

    /// <summary>
    /// True while a choice is on top and the cursor is handled here
    /// </summary>
    private static bool Tick()
    {
        if (!ChoiceHud.IsShown())
        {
            SetKey(false);
            if (last.shown) Report(false, false, false, false);
            return false;
        }

        var key = ModConfig.FreeMouseKey.Value;
        var unityKey = key != KeyCode.None && NativeInput.GetKeyInt((NativeKeyCode)(int)key);
        var windowsKey = IsDownInWindows(key);
        SetKey(windowsKey);

        var isFree = !ChoiceHud.WantsLockedCursor();
        if (last.shown && (Cursor.lockState != last.lockState || Cursor.visible != last.visible)) overrides++;

        var lockState = isFree ? CursorLockMode.None : CursorLockMode.Locked;
        if (Cursor.lockState != lockState) Cursor.lockState = lockState;
        if (Cursor.visible != isFree) Cursor.visible = isFree;

        if (isFree) WatchCursor(!last.free);
        Report(true, isFree, unityKey, windowsKey);
        return true;
    }

    /// <summary>
    /// ChoiceHud asks only Unity for the key. This is its second source, for the cursor and for the clicks.
    /// </summary>
    private static void SetKey(bool isHeld)
    {
        var key = ModConfig.FreeMouseKey.Value;
        var current = ChoiceHud.SimulatedKey;
        if (key == KeyCode.None || (current != KeyCode.None && current != key)) return; // In use by SelfTest

        var wanted = isHeld ? key : KeyCode.None;
        if (current != wanted) ChoiceHud.SimulatedKey = wanted;
    }

    private static bool IsDownInWindows(KeyCode key)
    {
        var code = key switch
        {
            KeyCode.LeftShift => 0xA0,
            KeyCode.RightShift => 0xA1,
            KeyCode.LeftControl => 0xA2,
            KeyCode.RightControl => 0xA3,
            KeyCode.LeftAlt => 0xA4,
            KeyCode.RightAlt => 0xA5,
            _ => 0
        };

        return code != 0 && Application.isFocused && (GetAsyncKeyState(code) & 0x8000) != 0;
    }

    /// <summary>
    /// The mouse moves but the free cursor does not: Windows, Wine or the compositor still holds it
    /// </summary>
    private static void WatchCursor(bool isNew)
    {
        GetCursorPos(out var position);
        if (isNew)
        {
            cursor = position;
            mouseMoved = cursorMoved = stuckTime = 0f;
            kicks = 0;
            ClipCursor(IntPtr.Zero);
            return;
        }

        var mouse = ReInput.isReady ? ReInput.controllers?.Mouse : null;
        var moved = mouse == null ? 0f : Math.Abs(mouse.GetAxis(0)) + Math.Abs(mouse.GetAxis(1));
        var distance = Math.Abs(position.X - cursor.X) + Math.Abs(position.Y - cursor.Y);
        cursor = position;
        mouseMoved += moved;
        cursorMoved += distance;

        if (distance > 0) stuckTime = 0f;
        else if (moved > 0f) stuckTime += Time.unscaledDeltaTime;
        if (stuckTime < STUCK_TIME || kicks >= MAX_KICKS) return;

        stuckTime = 0f;
        kicks++;
        ClipCursor(IntPtr.Zero);
        Cursor.visible = false; // XWayland lets a held pointer go when the cursor is shown again
        Cursor.visible = true;
        Plugin.Log.LogInfo($"[Live] Mouse: free cursor does not move at {position.X},{position.Y}, kick {kicks}");
    }

    private static void Report(bool isShown, bool isFree, bool unityKey, bool windowsKey)
    {
        var state = (isShown, isFree, unityKey, windowsKey, Cursor.lockState, Cursor.visible);
        if (state.Equals(last)) return;

        var travel = last.free && !isFree ? $", mouse moved {mouseMoved:F1}, cursor moved {cursorMoved:F0} px, kicks {kicks}" : "";
        Plugin.Log.LogInfo($"[Live] Mouse: choice {isShown}, lock {Cursor.lockState}, visible {Cursor.visible}, " +
            $"{ModConfig.FreeMouseKey.Value} unity {unityKey} windows {windowsKey}, changed by others {overrides}{travel}");
        last = state;
        overrides = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool ClipCursor(IntPtr rect);
}
