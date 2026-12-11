using System;
using System.Collections.Generic;
using HarmonyLib;
using BepInEx.Logging;
using KingArt.BattleLib;
using KingArt.BattleLib.Control.Actions;
using KingArt.BattleLib.Control.Commands;
using KingArt.BattleLib.Factions;
using Vectrics;
using KingArt.Selection;
using KingArt.GameLib;
using KingArt.GameLib.Control;
using KingArt.CommandStream.Control;
using KingArt.Input.InputModes;
using KingArt.UI.DataBindingItems.InGameHud;
using IdList = Il2CppSystem.Collections.Generic.List<int>;

internal static class SelectionPreview
{
    private static readonly ManualLogSource Log = Logger.CreateLogSource("Paused squad selection");
    private static readonly Queue<(Action send, bool select, int[] recipients)> pending = new();
    private static SelectionManager manager;
    private static Battle owner;
    private static SelectedEntityContextMenuViewModel panel;
    private static int lastPanelId = int.MinValue;
    private static int waitTicks;
    private static bool submitting, refresh;
    private static long submittedAt = -1;

    internal static bool Draining => owner != null && !ActivePause.TacticalPause;

    private static bool installed;
    private static LocalCommandHandler local;
    private static readonly HashSet<IntPtr> existingCommands = new();
    private static int scannedCount, scannedRequestId;

    internal static void BeginPause()
    {
        local = manager?._game?.CommandHandler?.TryCast<LocalCommandHandler>();
        existingCommands.Clear();
        var buffer = local?._commandBuffer;
        var queue = buffer?._commands;
        scannedRequestId = buffer?._nextRequestId ?? 0;
        scannedCount = queue?.Count ?? 0;
        if (scannedCount > 0)
            foreach (var command in queue.ToArray()) existingCommands.Add(command.Pointer);
    }

    internal static void EndPause()
    {
        try { CollectDirectOrders(); }
        finally { local = null; existingCommands.Clear(); scannedCount = 0; }
    }

    // Some input modes construct native commands inline. Read them at input
    // boundaries while time is frozen, before the next selection changes owner.
    internal static void CollectDirectOrders()
    {
        if (!ActivePause.TacticalPause || local == null || manager == null) return;
        var buffer = local._commandBuffer;
        var queue = buffer?._commands;
        if (queue == null || (queue.Count == scannedCount && buffer._nextRequestId == scannedRequestId)) return;
        int count = queue.Count;
        var battle = manager._game._battle;
        for (int i = 0; i < count; i++)
        {
            var command = queue.Peek();
            string label = null;
            if (!existingCommands.Contains(command.Pointer))
            {
                var capture = command.TryCast<CaptureConquerableCommand>();
                if (capture != null) label = $"capture point {capture.ConquerableEntityId}";
                else if (command.TryCast<UseAbilityCommand>() != null) label = "use ability";
                else if (command.TryCast<AttackCommand>() != null) label = "attack";
                else if (command.TryCast<AttackMoveCommand>() != null) label = "attack move";
            }
            if (label != null && Capture(battle))
            {
                var actor = manager._game.BattleView.GetSelectionActor(local.LocalOperatorId);
                var selected = actor.SelectedEntities;
                var ids = new int[selected.Count];
                for (int j = 0; j < ids.Length; j++) ids[j] = selected[j];
                // Reinsert the original command, retaining its request ID, target and modifiers.
                pending.Enqueue((() => buffer._commands.Enqueue(command), false, ids));
                queue.Dequeue();
                Log.LogInfo($"Captured {label} for [{string.Join(",", ids)}].");
            }
            else
            {
                queue.Enqueue(queue.Dequeue());
            }
        }
        scannedCount = queue.Count;
        scannedRequestId = buffer._nextRequestId;
    }


    internal static void TrackManager(Harmony harmony)
    {
        Patch(harmony, typeof(SelectionManager), "OnTimedUpdate", nameof(CaptureManager));
        Patch(harmony, typeof(SelectionManager), "CleanUp", nameof(Cleanup));
        Patch(harmony, typeof(SelectedEntityContextMenuViewModel), "RefreshSelection", nameof(CapturePanel));
    }

    internal static void EnableOrders(Harmony harmony)
    {
        if (installed) return;
        harmony.Patch(AccessTools.Method(typeof(Battle), "RequestSelect"),
            prefix: new HarmonyMethod(typeof(SelectionPreview), nameof(BeforeSelect)),
            postfix: new HarmonyMethod(typeof(SelectionPreview), nameof(AfterSelect)));
        Patch(harmony, typeof(Game), "Move", nameof(GameMove));
        Patch(harmony, typeof(Battle), "RequestMove", nameof(Move));
        Patch(harmony, typeof(Battle), "RequestAttackMove", nameof(AttackMove));
        PatchAttack(harmony, typeof(int), nameof(Attack));
        PatchAttack(harmony, typeof(IdList), nameof(AttackList));
        harmony.Patch(AccessTools.Method(typeof(UnitConquerInputMode), "RightMouseButton"),
            postfix: new HarmonyMethod(typeof(SelectionPreview), nameof(CollectDirectOrders)));
        installed = true;
    }

    private static void Patch(Harmony harmony, Type type, string method, string prefix) =>
        harmony.Patch(AccessTools.Method(type, method),
            prefix: new HarmonyMethod(typeof(SelectionPreview), prefix));

    private static void CaptureManager(SelectionManager __instance) => manager = __instance;
    private static void CapturePanel(SelectedEntityContextMenuViewModel __instance)
    {
        panel = __instance;
        if (!ActivePause.TacticalPause) lastPanelId = int.MinValue;
    }

    private static void PatchAttack(Harmony harmony, Type targets, string prefix) =>
        harmony.Patch(AccessTools.Method(typeof(Battle), "RequestAttack", new[] { targets, typeof(bool) }),
            prefix: new HarmonyMethod(typeof(SelectionPreview), prefix));

    private static void Cleanup()
    {
        local = null;
        existingCommands.Clear();
        scannedCount = 0;
        pending.Clear();
        owner = null;
        manager = null;
        panel = null;
        lastPanelId = int.MinValue;
        waitTicks = 0;
        refresh = false;
        submittedAt = -1;
    }

    private static IdList Copy(IdList ids)
    {
        var copy = new IdList();
        for (int i = 0; i < ids.Count; i++) copy.Add(ids[i]);
        return copy;
    }

    private static void QueueSelection(Battle battle, SelectMode mode, IdList ids, BattleSlotId slot) =>
        pending.Enqueue((() => battle.RequestSelect(mode, ids, slot), true, null));

    private static bool Capture(Battle battle)
    {
        if (submitting || manager == null || (!ActivePause.TacticalPause && owner == null)) return false;
        var game = manager._game;
        if (game == null || game.IsMultiplayerGame || !game.IsBattleRunning) return false;
        if (owner != null) return owner.Pointer == battle.Pointer;
        var actor = game.BattleView.GetSelectionActor(game.LocalPlayerId);
        if (actor == null) return false;
        var slot = game.LocalPlayerBattleSlotId;
        QueueSelection(battle, SelectMode.Clear, new IdList(), slot);
        QueueSelection(battle, SelectMode.AddEntities, Copy(actor.SelectedEntities), slot);
        var main = new IdList();
        if (actor.MainSelection >= 0) main.Add(actor.MainSelection);
        QueueSelection(battle, SelectMode.SetMainSelection, main, slot);
        owner = battle;
        return true;
    }

    private static void BeforeSelect(Battle __instance, out bool __state)
    {
        __state = Capture(__instance);
        if (__state) CollectDirectOrders();
    }

    private static void AfterSelect(SelectMode __0, IdList __1, int __result, bool __state)
    {
        if (!__state) return;
        var game = manager._game;
        var buffer = game.CommandHandler.TryCast<LocalCommandHandler>()?._commandBuffer;
        var queue = buffer?._commands;
        if (queue == null) return;

        // Keep the native request ID and preserve the order of all other buffered commands.
        bool captured = false;
        int count = queue.Count;
        for (int i = 0; i < count; i++)
        {
            var command = queue.Dequeue();
            if (!captured && command.RequestId == __result && command.TryCast<SelectCommand>() != null)
            {
                pending.Enqueue((() => buffer._commands.Enqueue(command), true, null));
                captured = true;
            }
            else queue.Enqueue(command);
        }
        if (!captured || !ActivePause.TacticalPause) return;

        var participants = Battle.BattleParticipantSystem;
        int operatorId = game.CommandHandler.LocalOperatorId;
        switch (__0)
        {
            case SelectMode.AddEntities: participants.AddEntitiesToSelection(operatorId, __1, __result); break;
            case SelectMode.RemoveEntity: participants.RemoveEntitiesFromSelection(operatorId, __1, __result); break;
            case SelectMode.Replace: participants.ReplaceSelection(operatorId, __1, __result); break;
            case SelectMode.Clear: participants.ClearSelection(operatorId, __result); break;
            case SelectMode.SetMainSelection:
                participants.SetMainSelection(operatorId, __1.Count == 0 ? -1 : __1[0], __result);
                break;
        }
        game.BattleView.GetSelectionActor(operatorId).UpdateSelection();
        refresh = true;
    }

    private static void StoreOrder(Action send)
    {
        CollectDirectOrders();
        var current = manager.CurrentlySelectedEntities;
        var ids = new int[current.Count];
        for (int i = 0; i < ids.Length; i++) ids[i] = current[i];
        pending.Enqueue((send, false, ids));
        Log.LogInfo($"Captured order for [{string.Join(",", ids)}] at tick {owner.CurrentTick}.");
    }

    private static bool RecipientsMatch(int[] ids)
    {
        var game = manager._game;
        var actor = game.BattleView.GetSelectionActor(game.CommandHandler.LocalOperatorId);
        if (actor == null) return false;
        var selected = actor._operatorSelection.SelectedEntities;
        if (selected.Count != ids.Length) return false;
        foreach (int id in ids) if (!selected.ContainsKey(id)) return false;
        return true;
    }

    private static bool GameMove(Game __instance, Vector2D __0, Vector2D __1, int __2, bool __3)
    {
        if (__instance._battle == null || !Capture(__instance._battle)) return true;
        StoreOrder(() => __instance.Move(__0, __1, __2, __3));
        return false;
    }

    private static bool Move(Battle __instance, Vector2D __0, Vector2D __1, int __2, bool __3)
    {
        if (!Capture(__instance)) return true;
        StoreOrder(() => __instance.RequestMove(__0, __1, __2, __3));
        return false;
    }

    private static bool AttackMove(Battle __instance, Vector2D __0, bool __1)
    {
        if (!Capture(__instance)) return true;
        StoreOrder(() => __instance.RequestAttackMove(__0, __1));
        return false;
    }

    private static bool Attack(Battle __instance, int __0, bool __1)
    {
        if (!Capture(__instance)) return true;
        StoreOrder(() => __instance.RequestAttack(__0, __1));
        return false;
    }

    private static bool AttackList(Battle __instance, IdList __0, bool __1)
    {
        if (!Capture(__instance)) return true;
        var targets = Copy(__0);
        StoreOrder(() => __instance.RequestAttack(targets, __1));
        return false;
    }

    internal static void RefreshHud()
    {
        if (!refresh || manager == null) return;
        refresh = false;
        manager.UpdateSelectionStates();
        int id = manager.MainSelection;
        if (panel == null) { Log.LogWarning($"Panel not bound for selection {id}."); return; }
        if (lastPanelId == id) return;
        panel.RefreshSelection();
        panel.ProductionModule?.UpdateSelectionContext();
        lastPanelId = id;
        Log.LogInfo($"HUD selection {id}, production visible {panel.ProductionModule?.IsVisible}.");

    }

    internal static void SubmitNextGroup()
    {
        if (owner == null || ActivePause.TacticalPause || submitting) return;
        var tick = owner.CurrentTick;
        if (tick == submittedAt) return;
        if (pending.Count == 0) { owner = null; submittedAt = -1; return; }

        // The executor reads the operator's current selection when it builds a move
        // action. Finish a real battle tick between selection and order batches.
        bool selection = pending.Peek().select;
        submitting = true;
        try
        {
            do
            {
                var next = pending.Peek();
                if (!next.select && !RecipientsMatch(next.recipients))
                {
                    submittedAt = tick;
                    if (++waitTicks == 2 && next.recipients.Length > 0)
                    {
                        var slot = manager._game.LocalPlayerBattleSlotId;
                        var intended = new IdList();
                        foreach (int id in next.recipients) intended.Add(id);
                        owner.RequestSelect(SelectMode.Clear, new IdList(), slot);
                        owner.RequestSelect(SelectMode.AddEntities, intended, slot);
                        Log.LogInfo($"Re-requested selection [{string.Join(",", next.recipients)}].");
                    }
                    if (waitTicks >= 12)
                    {
                        Log.LogWarning($"Skipped order after waiting for recipients [{string.Join(",", next.recipients)}].");
                        pending.Dequeue();
                        waitTicks = 0;
                    }
                    return;
                }
                waitTicks = 0;
                next.send();
                if (!next.select)
                    Log.LogInfo($"Sent order for [{string.Join(",", next.recipients)}] at tick {tick}.");
                pending.Dequeue();
            } while (pending.Count > 0 && pending.Peek().select == selection);
            submittedAt = tick;
            Log.LogInfo($"Submitted {(selection ? "selection" : "orders")} at tick {tick}, {pending.Count} requests remain.");
        }
        finally { submitting = false; }
    }
}

