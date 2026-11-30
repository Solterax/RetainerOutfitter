using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using AddonRow = Lumina.Excel.Sheets.Addon;

namespace RetainerOutfitter;

internal sealed unsafe class Outfitting(IGameGui gui, IClientState client, ICondition condition,
    IDataManager data, Gear gear)
{
    private enum Step
    {
        Idle, SelectRetainer, WaitRetainer, Start, VentureReport, RecallPrompt, OpenGear, LoadGear, Equip, Verify,
        LeaveRetainer, WaitList,
    }

    internal readonly record struct RetainerTarget(ulong Id, string Name, byte Job, int Row);

    private sealed class Batch(RetainerTarget[] targets, byte job)
    {
        public Queue<RetainerTarget> Pending { get; } = new(targets);
        public byte Job { get; } = job;
        public RetainerTarget Current { get; set; }
        public bool GearCloseSent { get; set; }
        public int Completed { get; set; }
        public int Skipped { get; set; }
    }

    private Step step;
    private ulong retainerId;
    private ushort ventureId;
    private bool allowRecall;
    private bool expectCompleted;
    private Dictionary<GearSlot, GearChoice> preset = new();
    private Queue<Gear.Change> plan = new();
    private Gear.Change pending;
    private bool retriedMove;
    private int moveResult;
    private int total;
    private int equipped;
    private long entered;
    private long nextUpdate;
    private (nint Address, ushort AddonId, ulong RetainerId) confirmedReport;
    private Batch? batch;
    private readonly List<string> batchResults = [];

    public string Status { get; private set; } = "";
    public bool Busy => step != Step.Idle;
    public bool BatchRunning => batch != null;
    public IReadOnlyList<string> BatchResults => batchResults;
    public bool GearVisible => ActiveRetainer() != null && ReadyAddon("RetainerCharacter") != null;

    private bool AtBell => client.IsLoggedIn && condition[ConditionFlag.OccupiedSummoningBell];

    public RetainerManager.Retainer* ActiveRetainer()
    {
        if (!AtBell)
            return null;

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return null;

        return manager->GetActiveRetainer();
    }

    public bool AtRetainerMenu => FindMenuEntry(GearLabel).Index >= 0;
    public bool VentureComplete(RetainerManager.Retainer* retainer) =>
        retainer->VentureId != 0 && (FindMenuEntry(CompletedLabel).Index >= 0 ||
            (retainer->VentureComplete != 0 && retainer->VentureComplete <= Framework.GetServerTime()));

    public AtkUnitBase* RetainerListWindow()
    {
        if (!AtBell)
            return null;
        var list = ReadyAddon("RetainerList");
        return list != null && list->NumBlockingAddons == 0 && ReadyAddon("Talk") == null &&
            ReadyAddon("SelectYesno") == null && ReadyAddon("RetainerTaskResult") == null &&
            ReadyAddon("RetainerCharacter") == null && !AtRetainerMenu ? list : null;
    }

    public RetainerTarget[] ListRetainers()
    {
        var list = RetainerListWindow();
        var manager = RetainerManager.Instance();
        if (list == null || list->AtkValues == null || manager == null || !manager->IsReady)
            return [];

        var characters = new Dictionary<string, (ulong Id, byte Job)>(StringComparer.Ordinal);
        var count = manager->GetRetainerCount();
        for (uint index = 0; index < count; index++)
        {
            var retainer = manager->GetRetainerBySortedIndex(index);
            if (retainer != null && retainer->RetainerId != 0 && retainer->ClassJob != 0)
                characters.TryAdd(retainer->NameString, (retainer->RetainerId, retainer->ClassJob));
        }

        const int firstRow = 3;
        const int valuesPerRow = 10;
        const int availableOffset = 8;
        var targets = new List<RetainerTarget>(characters.Count);
        for (var index = 0; index < 10; index++)
        {
            var offset = firstRow + index * valuesPerRow;
            if (offset + availableOffset >= list->AtkValuesCount)
                break;
            var name = list->AtkValues[offset];
            var available = list->AtkValues[offset + availableOffset];
            if (name.Type is not (AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString) ||
                name.String.Value == null || available.Type != AtkValueType.Bool || !available.Bool)
                continue;
            var text = MemoryHelper.ReadSeStringNullTerminated((nint)name.String.Value).TextValue;
            if (characters.TryGetValue(text, out var retainer))
                targets.Add(new(retainer.Id, text, retainer.Job, index));
        }
        return targets.ToArray();
    }

    public void Start(ulong id, Dictionary<GearSlot, GearChoice> choices, bool recall)
    {
        if (Busy || choices.Count == 0)
            return;
        batchResults.Clear();
        retainerId = id;
        allowRecall = recall;
        preset = new(choices);
        ResetGearProgress();
        Advance(Step.Start, "Checking the selected retainer...");
    }

    public void StartBatch(byte job, Dictionary<GearSlot, GearChoice> choices, bool recall)
    {
        if (Busy || choices.Count == 0 || job == 0)
            return;
        var targets = ListRetainers().Where(retainer => retainer.Job == job).ToArray();
        if (targets.Length == 0)
            return;

        batchResults.Clear();
        batch = new(targets, job);
        allowRecall = recall;
        preset = new(choices);
        ResetGearProgress();
        Advance(Step.SelectRetainer, $"Starting batch for {targets.Length} retainer(s)...");
    }

    private void ResetGearProgress()
    {
        plan.Clear();
        total = equipped = 0;
    }

    public void Stop() => Finish("Stopped.");

    public void Update()
    {
        var report = (AddonRetainerTaskResult*)ReadyAddon("RetainerTaskResult");
        if (report == null)
            confirmedReport = default;

        if (!Busy)
        {
            if (IsCompletedReport(report) && ReadyAddon("SelectYesno") == null)
            {
                var active = ActiveRetainer();
                if (active != null)
                    TryConfirmCompletedReport(report, active->RetainerId);
            }
            return;
        }

        if (Stopwatch.GetTimestamp() < nextUpdate)
            return;

        if (!AtBell)
        {
            Finish("The summoning bell closed.");
            return;
        }

        if (step != Step.Verify && Stopwatch.GetElapsedTime(entered) > TimeSpan.FromSeconds(12))
        {
            Finish(step switch
            {
                Step.RecallPrompt => "The game did not show the expected recall confirmation.",
                Step.VentureReport => "The venture report could not be confirmed. Check the game window before retrying.",
                Step.SelectRetainer or Step.WaitList => "The retainer list did not become available.",
                Step.WaitRetainer => "The selected retainer's menu did not open.",
                Step.LeaveRetainer => "The retainer's gear window or menu did not close.",
                Step.OpenGear => "The venture status or retainer menu did not update. Check the game window before retrying.",
                Step.LoadGear => "The retainer gear did not load.",
                _ => "The retainer operation timed out.",
            });
            return;
        }

        if (step != Step.RecallPrompt && ReadyAddon("SelectYesno") != null)
        {
            Finish("The game opened a confirmation dialog. Check it before retrying.");
            return;
        }

        if (batch != null && step is (Step.SelectRetainer or Step.WaitRetainer or Step.LeaveRetainer or Step.WaitList))
        {
            UpdateBatchNavigation(batch);
            return;
        }

        var retainer = ActiveRetainer();
        if (retainer == null || retainer->RetainerId != retainerId || (batch != null && retainer->ClassJob != batch.Job))
        {
            Finish("The selected retainer or its class changed.");
            return;
        }

        switch (step)
        {
            case Step.Start:
                Begin(retainer, report);
                break;
            case Step.VentureReport:
                ConfirmReport(retainer, report);
                break;
            case Step.RecallPrompt:
                ConfirmRecall(retainer);
                break;
            case Step.OpenGear:
                if (retainer->VentureId == 0 && Select(FindMenuEntry(GearLabel)))
                    Advance(Step.LoadGear, "Opening retainer gear...");
                break;
            case Step.LoadGear:
                if (GearVisible && gear.Ready)
                    BuildPlan(retainer);
                break;
            case Step.Equip:
                EquipNext(retainer);
                break;
            case Step.Verify:
                VerifyMove(retainer);
                break;
        }
    }

    private void UpdateBatchNavigation(Batch run)
    {
        switch (step)
        {
            case Step.SelectRetainer:
                SelectNextRetainer(run);
                break;
            case Step.WaitRetainer:
                var active = ActiveRetainer();
                if (active != null && active->RetainerId == retainerId && active->ClassJob == run.Job)
                {
                    if (AtRetainerMenu)
                        Advance(Step.Start, $"Checking {run.Current.Name}...");
                    else
                        AdvanceRetainerTalk();
                }
                else if (AtRetainerMenu)
                    Finish("A different retainer opened while the batch was selecting a retainer.");
                break;
            case Step.LeaveRetainer:
                LeaveBatchRetainer(run);
                break;
            case Step.WaitList:
                if (RetainerListWindow() != null)
                    Advance(Step.SelectRetainer, "Back at the retainer list.");
                else
                    AdvanceRetainerTalk();
                break;
        }
    }

    private void SelectNextRetainer(Batch run)
    {
        var list = RetainerListWindow();
        if (list == null)
            return;
        if (!run.Pending.TryPeek(out var target))
        {
            Finish("Batch finished.");
            return;
        }

        var available = ListRetainers();
        var current = Array.Find(available, retainer => retainer.Id == target.Id && retainer.Job == run.Job);
        if (current.Id == 0 && available.Length == 0)
            return;

        run.Pending.Dequeue();
        if (current.Id == 0)
        {
            run.Skipped++;
            batchResults.Add($"{target.Name} · No longer available for this class or job.");
            Advance(Step.SelectRetainer, "Checking the next retainer...");
            return;
        }

        run.Current = current;
        retainerId = current.Id;
        // RetainerList callback 2 selects a row by its current display index.
        var arguments = stackalloc AtkValue[4];
        arguments[0] = new() { Type = AtkValueType.Int, Int = 2 };
        arguments[1] = new() { Type = AtkValueType.UInt, UInt = (uint)current.Row };
        arguments[2] = default;
        arguments[3] = default;
        list->FireCallback(4, arguments, true);
        Advance(Step.WaitRetainer, $"Opening {current.Name}...");
    }

    private void LeaveBatchRetainer(Batch run)
    {
        if (RetainerListWindow() != null)
        {
            Advance(Step.SelectRetainer, "Back at the retainer list.");
            return;
        }
        var active = ActiveRetainer();
        if (active == null || active->RetainerId != retainerId)
        {
            Finish("The selected retainer changed before returning to the list.");
            return;
        }
        var gearWindow = ReadyAddon("RetainerCharacter");
        if (gearWindow != null)
        {
            if (!run.GearCloseSent)
            {
                run.GearCloseSent = true;
                gearWindow->Close(true);
            }
            return;
        }
        if (AtRetainerMenu && Select(FindMenuEntry(text => text == Label(2383))))
            Advance(Step.WaitList, "Returning to the retainer list...");
    }

    private void AdvanceRetainerTalk()
    {
        var talk = ReadyAddon("Talk");
        var stage = AtkStage.Instance();
        if (talk == null || stage == null)
            return;

        var evt = new AtkEvent { Listener = (AtkEventListener*)talk, Target = &stage->AtkEventTarget };
        evt.State.StateFlags = AtkEventStateFlags.Pooled | AtkEventStateFlags.Unk3;
        var eventData = new AtkEventData();
        talk->ReceiveEvent(AtkEventType.MouseDown, 0, &evt, &eventData);
        talk->ReceiveEvent(AtkEventType.MouseClick, 0, &evt, &eventData);
        talk->ReceiveEvent(AtkEventType.MouseUp, 0, &evt, &eventData);
        nextUpdate = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 3;
    }

    private void Begin(RetainerManager.Retainer* retainer, AddonRetainerTaskResult* reportWindow)
    {
        ventureId = retainer->VentureId;
        if (IsCompletedReport(reportWindow))
        {
            expectCompleted = true;
            ConfirmReport(retainer, reportWindow);
            if (step == Step.Start)
                Advance(Step.VentureReport, "Waiting for the venture report's Confirm button...");
            return;
        }
        if (GearVisible && retainer->VentureId == 0)
        {
            Advance(Step.LoadGear, "Checking the current gear...");
            return;
        }
        if (!AtRetainerMenu)
        {
            Finish("Open this retainer's main menu at a summoning bell.");
            return;
        }
        if (ventureId == 0)
        {
            Advance(Step.OpenGear, "Opening retainer gear...");
            return;
        }
        expectCompleted = VentureComplete(retainer);
        if (!expectCompleted && !allowRecall)
        {
            FinishRetainer("The venture is still running. Allow recall or wait for it to finish.", false);
            return;
        }
        if (batch != null && !expectCompleted && gear.RecallBlocker(preset, retainer->ClassJob, retainer->Level) is { } reason)
        {
            FinishRetainer(reason, false);
            return;
        }

        var report = FindMenuEntry(CompletedLabel);
        if (report.Index < 0)
            report = FindMenuEntry(RunningLabel);
        if (Select(report))
            Advance(Step.VentureReport, "Opening the venture report...");
        else
            Finish("The venture report is unavailable. Reopen the retainer menu and try again.");
    }

    private void ConfirmReport(RetainerManager.Retainer* retainer, AddonRetainerTaskResult* result)
    {
        if (result == null)
            return;

        if (IsCompletedReport(result) && (retainer->VentureId == ventureId || retainer->VentureId == 0))
        {
            if (TryConfirmCompletedReport(result, retainer->RetainerId))
                Advance(Step.OpenGear, "Collecting venture rewards...");
            return;
        }

        if (retainer->VentureId != ventureId)
        {
            Finish("The venture changed before confirmation.");
            return;
        }

        var recall = result->ReassignButton;
        if (!ButtonHasLabel(recall, 2365))
            return;

        if (expectCompleted || !allowRecall || VentureComplete(retainer))
        {
            Finish("The report still offers recall. Wait for the completed report and try again.");
            return;
        }
        if (Click(recall, &result->AtkUnitBase))
            Advance(Step.RecallPrompt, "Checking the recall confirmation...");
    }

    // A completed report can use the same internal mode as a running report, and the venture ID can
    // already be cleared. The game labels the right button Confirm for completed reports and Return otherwise.
    private bool IsCompletedReport(AddonRetainerTaskResult* report) =>
        report != null && ButtonHasLabel(report->ConfirmButton, 2367);

    private bool ButtonHasLabel(AtkComponentButton* button, uint row) =>
        button != null && button->ButtonTextNode != null &&
        button->ButtonTextNode->NodeText.StringPtr.Value != null &&
        Text(&button->ButtonTextNode->NodeText) == Label(row);

    private bool TryConfirmCompletedReport(AddonRetainerTaskResult* report, ulong id)
    {
        var key = ((nint)report, report->Id, id);
        if (confirmedReport == key)
            return true;

        var button = report->ConfirmButton;
        if (button == null || button->OwnerNode == null || !button->IsEnabled ||
            !button->OwnerNode->AtkResNode.IsVisible())
            return false;

        var listener = (AtkEventListener*)report;
        for (var evt = button->OwnerNode->AtkResNode.AtkEventManager.Event; evt != null; evt = evt->NextEvent)
        {
            // Select the report's button-click handler even if the node registers other events.
            if (evt->Listener != listener || evt->State.EventType != AtkEventType.ButtonClick)
                continue;

            var click = *evt;
            confirmedReport = key;
            listener->ReceiveEvent(AtkEventType.ButtonClick, (int)click.Param, &click);
            return true;
        }

        return false;
    }

    private void ConfirmRecall(RetainerManager.Retainer* retainer)
    {
        var dialog = (AddonSelectYesno*)ReadyAddon("SelectYesno");
        if (dialog == null)
            return;
        if (retainer->VentureId != ventureId || VentureComplete(retainer))
        {
            Finish("The venture changed while opening the recall confirmation.");
            return;
        }
        if (dialog->PromptText == null || !MatchesRecall(Text(&dialog->PromptText->NodeText)))
        {
            Finish("The game opened a different confirmation dialog.");
            return;
        }
        if (Click(dialog->YesButton, &dialog->AtkUnitBase))
            Advance(Step.OpenGear, "Recalling the retainer...");
    }

    private void BuildPlan(RetainerManager.Retainer* retainer)
    {
        if (retainer->VentureId != 0)
        {
            Finish("The retainer still has an active venture.");
            return;
        }
        if (!gear.TryPlan(preset, retainer->ClassJob, retainer->Level, out plan, out var error))
        {
            FinishRetainer(error, false);
            return;
        }
        total = plan.Count;
        if (total == 0)
            FinishRetainer("The retainer is already wearing this preset.", true);
        else
            Advance(Step.Equip, $"Equipping {total} pieces...");
    }

    private void EquipNext(RetainerManager.Retainer* retainer)
    {
        if (!GearVisible || retainer->VentureId != 0)
        {
            Finish("The gear window closed or the retainer's venture changed.");
            return;
        }
        if (!plan.TryPeek(out pending))
        {
            if (preset.All(entry => gear.Current(entry.Key) == entry.Value))
                FinishRetainer($"Preset equipped. {equipped} piece(s) changed.", true);
            else
                Finish("Gear changed during outfitting. Review the retainer's gear before retrying.");
            return;
        }
        if (gear.HasPendingMove(pending))
            return;
        if (!gear.Move(pending, out moveResult))
        {
            Finish("Inventory or retainer gear changed. Review the current gear and reapply the preset.");
            return;
        }
        plan.Dequeue();
        retriedMove = false;
        Advance(Step.Verify, $"Equipping {gear.Label(pending.Target)}...");
    }

    private void VerifyMove(RetainerManager.Retainer* retainer)
    {
        if (!GearVisible || !gear.Ready || retainer->VentureId != 0)
        {
            Finish("The gear window closed or the venture changed before the move could be confirmed.");
            return;
        }
        if (gear.Current(pending.Slot) == pending.Target)
        {
            equipped++;
            Advance(Step.Equip, $"Equipped {equipped} of {total} pieces.");
            return;
        }
        if (Stopwatch.GetElapsedTime(entered) < TimeSpan.FromSeconds(5))
            return;

        var safeToRetry = gear.SlotsUnchanged(pending) && !gear.HasPendingMove(pending);
        if (!retriedMove && safeToRetry && gear.Move(pending, out moveResult))
        {
            retriedMove = true;
            Advance(Step.Verify, $"Retrying {gear.Label(pending.Target)}...");
            return;
        }

        var status = $"The game did not confirm {gear.Label(pending.Target)} in {Gear.SlotName(pending.Slot)}.";
        if (moveResult != 0)
            status += $" Move result: {moveResult}.";
        if (safeToRetry && equipped == 0)
            FinishRetainer(status, false);
        else
            Finish($"{status} Check the retainer gear before retrying.");
    }

    private void Advance(Step next, string status)
    {
        step = next;
        Status = status;
        entered = Stopwatch.GetTimestamp();
        // Give the client time to process an action and update its addons.
        nextUpdate = entered + Stopwatch.Frequency / 3;
    }

    private void Finish(string status)
    {
        Status = equipped > 0 && !status.StartsWith("Preset equipped.", StringComparison.Ordinal)
            ? $"{status} {equipped} piece(s) confirmed before stopping."
            : status;
        if (batch is { } run)
            Status = $"{Status} {run.Completed} completed, {run.Skipped} skipped.";
        batch = null;
        step = Step.Idle;
        plan.Clear();
    }

    private void FinishRetainer(string status, bool success)
    {
        if (batch is not { } run)
        {
            Finish(status);
            return;
        }

        batchResults.Add($"{run.Current.Name} · {status}");
        if (success)
            run.Completed++;
        else
            run.Skipped++;
        run.GearCloseSent = false;
        ResetGearProgress();
        Advance(Step.LeaveRetainer, $"Returning to the list from {run.Current.Name}...");
    }

    private AtkUnitBase* ReadyAddon(string name)
    {
        var addon = gui.GetAddonByName<AtkUnitBase>(name);
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private (nint Addon, int Index) FindMenuEntry(Func<string, bool> matches)
    {
        var addon = (AddonSelectString*)ReadyAddon("SelectString");
        if (addon == null)
            return (0, -1);
        ref var popup = ref addon->PopupMenu.PopupMenu;
        for (var i = 0; popup.EntryNames != null && i < popup.EntryCount && i < 32; i++)
        {
            var ptr = popup.EntryNames[i].Value;
            if (ptr != null && matches(MemoryHelper.ReadSeStringNullTerminated((nint)ptr).TextValue.Trim()))
                return ((nint)addon, i);
        }
        return (0, -1);
    }

    private static bool Select((nint Addon, int Index) option)
    {
        if (option.Addon == 0 || option.Index < 0)
            return false;
        var addon = (AtkUnitBase*)option.Addon;
        var list = addon->GetComponentListById(3);
        if (list == null || option.Index >= list->GetItemCount() || list->GetItemDisabledState(option.Index))
            return false;
        var index = new AtkValue { Type = AtkValueType.Int, Int = option.Index };
        addon->FireCallback(1, &index, true);
        return true;
    }

    private static bool Click(AtkComponentButton* button, AtkUnitBase* addon)
    {
        if (button == null || !button->IsEnabled || button->OwnerNode == null ||
            !button->OwnerNode->AtkResNode.IsVisible())
            return false;
        var evt = button->OwnerNode->AtkResNode.AtkEventManager.Event;
        if (evt == null)
            return false;
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
        return true;
    }

    private bool GearLabel(string value) => value == Label(2388) || value == Label(2389);
    private bool CompletedLabel(string value) => value == Label(2385);

    private bool RunningLabel(string value)
    {
        var template = Label(2384);
        var separator = template.IndexOfAny(['(', '[']);
        return value == Label(2403) ||
            (separator > 0 && value.StartsWith(template[..(separator + 1)], StringComparison.Ordinal) &&
             !CompletedLabel(value));
    }

    private string Label(uint row) => data.GetExcelSheet<AddonRow>().GetRow(row).Text.ExtractText().Trim();

    private bool MatchesRecall(string prompt)
    {
        // The game inserts the venture name into the localized prompt in some languages.
        var parts = new List<string>();
        foreach (var payload in data.GetExcelSheet<AddonRow>().GetRow(2371).Text)
        {
            if (payload.Type == Lumina.Text.ReadOnly.ReadOnlySePayloadType.Text)
                parts.Add(System.Text.Encoding.UTF8.GetString(payload.Body.Span));
        }
        return parts.Count switch
        {
            1 => prompt == parts[0].Trim(),
            > 1 => prompt.StartsWith(parts[0].TrimStart(), StringComparison.Ordinal) &&
                   prompt.EndsWith(parts[^1].TrimEnd(), StringComparison.Ordinal),
            _ => false,
        };
    }

    private static string Text(FFXIVClientStructs.FFXIV.Client.System.String.Utf8String* text) =>
        MemoryHelper.ReadSeStringNullTerminated((nint)text->StringPtr.Value).TextValue.Trim();
}
