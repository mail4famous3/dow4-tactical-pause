using System;


using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;

[BepInPlugin("local.dow4.activepause", "Active Pause Probe", "0.4.4")]
[BepInProcess("DawnOfWar4.exe")]
public sealed class ActivePause : BasePlugin
{
    private static ManualLogSource logger = null!;
    private static readonly Harmony harmony = new("local.dow4.activepause");
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    private static readonly uint GamePid = (uint)Environment.ProcessId;
    private static PropertyInfo scale = null!;
    private static PropertyInfo multiplayer = null!, paused = null!, inMenu = null!;
    private static float? previous;
    private static bool held;
    private static int pauseKey;
    internal static bool ShowIndicator { get; private set; }
    private static long nextErrorLog;

    public override void Load()
    {
        logger = Log;
        string binding = Config.Bind("Controls", "PauseKey", "F8",
            "Single Windows key name, e.g. F8, Space, A, CapsLock, Mouse4 or Mouse5. Restart after editing.").Value.Trim();
        pauseKey = ResolveKey(binding);
        if (pauseKey == 0)
        {
            Log.LogWarning($"Unknown PauseKey '{binding}', using F8.");
            pauseKey = (int)ConsoleKey.F8;
        }
        ShowIndicator = Config.Bind("Display", "ShowIndicator", true,
            "Display a small Tactical Pause label while paused. Restart after editing.").Value;
        AddComponent<ReleaseWatcher>();
        const string hudName = "KingArt.UI.ViewModels.PauseFeatureViewModel";
        var game = Assembly.Load("Assembly-CSharp");
        var hud = game.GetType("Il2Cpp" + hudName) ?? game.GetType(hudName, true)!;
        var time = Assembly.Load("UnityEngine.CoreModule").GetType("UnityEngine.Time", true)!;
        scale = time.GetProperty("timeScale")!;
        multiplayer = FindProperty(hud, "IsMultiplayer");
        paused = FindProperty(hud, "IsPause");
        inMenu = FindProperty(hud, "InInGameMenu");
        harmony.Patch(AccessTools.Method(hud, "OnUpdate"),
            postfix: new HarmonyMethod(typeof(ActivePause), nameof(UpdateHud)));
        harmony.Patch(AccessTools.Method(hud, "Cleanup"),
            prefix: new HarmonyMethod(typeof(ActivePause), nameof(Restore)));
        SelectionPreview.TrackManager(harmony);
        logger.LogInfo($"Active Pause ready. Pause key VK 0x{pauseKey:X2}.");
    }

    internal static int ResolveKey(string name)
    {
        switch (name.ToUpperInvariant())
        {
            case "SPACE": return 0x20;
            case "CAPSLOCK": return 0x14;
            case "MOUSE4": return 0x05;
            case "MOUSE5": return 0x06;
        }
        if (name.Length == 1 && name[0] >= '0' && name[0] <= '9') return name[0];
        return name.Length > 0 && char.IsLetter(name[0]) &&
            Enum.TryParse(name, true, out ConsoleKey key) && Enum.IsDefined(typeof(ConsoleKey), key)
            ? (int)key : 0;
    }

    private static PropertyInfo FindProperty(Type type, string name) =>
        AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);

    private static void UpdateHud(object __instance)
    {
        try
        {
            bool down = GetAsyncKeyState(pauseKey) < 0;
            bool pressed = down && !held;
            held = down;
            if (!pressed) return;
            GetWindowThreadProcessId(GetForegroundWindow(), out uint foreground);
            if (foreground != GamePid) return;

            if (previous.HasValue) { Restore(); return; }
            if ((bool)multiplayer.GetValue(__instance)! || (bool)paused.GetValue(__instance)!
                || (bool)inMenu.GetValue(__instance)!) return;
            float rate = (float)scale.GetValue(null)!;
            if (!(rate > 0f) || SelectionPreview.Draining) return;
            SelectionPreview.EnableOrders(harmony);
            SelectionPreview.BeginPause();
            previous = rate;
            scale.SetValue(null, 0f);
            logger.LogInfo($"Requested tactical pause. Unity time scale reads {scale.GetValue(null)}.");
        }
        catch (Exception ex)
        {
            ReportError(ex);
            Restore();
        }
    }

    internal static void ReportError(Exception ex)
    {
        long now = Environment.TickCount64;
        if (now < nextErrorLog) return;
        nextErrorLog = now + 5000;
        logger.LogError(ex);
    }

    private static void Restore()
    {
        if (previous is not float saved) return;
        try { SelectionPreview.EndPause(); }
        finally
        {
            if ((float)scale.GetValue(null)! == 0f) scale.SetValue(null, saved);
            previous = null;
        }
        
        logger.LogInfo($"Released tactical pause. Unity time scale reads {scale.GetValue(null)}.");
    }

    internal static bool TacticalPause => previous.HasValue;
    internal static void CheckRelease()
    {
        // The HUD may stop updating at zero speed. Keep the release key reachable.
        if (!previous.HasValue) { SelectionPreview.SubmitNextGroup(); return; }
        GetWindowThreadProcessId(GetForegroundWindow(), out uint foreground);
        bool down = GetAsyncKeyState(pauseKey) < 0;
        bool release = foreground == GamePid && down && !held;
        held = down;
        if (release) { Restore(); return; }
        SelectionPreview.CollectDirectOrders();
        SelectionPreview.RefreshHud();
    }

    public override bool Unload()
    {
        Restore();
        harmony.UnpatchSelf();
        return true;
    }
}

public sealed class ReleaseWatcher : UnityEngine.MonoBehaviour
{
    public ReleaseWatcher(IntPtr pointer) : base(pointer) { }
    public void Update()
    {
        try { ActivePause.CheckRelease(); }
        catch (Exception ex) { ActivePause.ReportError(ex); }
    }

    public void OnGUI()
    {
        if (!ActivePause.ShowIndicator || !ActivePause.TacticalPause) return;
        if (UnityEngine.Event.current.type != UnityEngine.EventType.Repaint) return;
        var bounds = new UnityEngine.Rect((UnityEngine.Screen.width - 112f) / 2f, 8f, 112f, 24f);
        UnityEngine.GUI.Box(bounds, "Tactical Pause");
    }
}




