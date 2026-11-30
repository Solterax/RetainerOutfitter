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
    private enum Step { Idle, Start, VentureReport, RecallPrompt, OpenGear, LoadGear, Equip, Verify }

    private Step step;
    private ulong retainerId;
    private ushort ventureId;
    private bool allowRecall;
    private bool expectCompleted;
    private Dictionary<GearSlot, GearChoice> preset = new();
    private Queue<Gear.Change> plan = new();
    private Gear.Change pending;
    private int total;
    private int equipped;
    private long entered;
    private long nextUpdate;
    private (nint Address, ushort AddonId, ulong RetainerId) confirmedReport;

    public string Status { get; private set; } = "";
    public bool Busy => step != Step.Idle;
    public bool GearVisible => ActiveRetainer() != null && ReadyAddon("RetainerCharacter") != null;

    public RetainerManager.Retainer* ActiveRetainer()
    {
        if (!client.IsLoggedIn || !condition[ConditionFlag.OccupiedSummoningBell])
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

    public void Start(ulong id, Dictionary<GearSlot, GearChoice> choices, bool recall)
    {
        if (Busy || choices.Count == 0)
            return;
        retainerId = id;
        allowRecall = recall;
        preset = new(choices);
        plan.Clear();
        total = equipped = 0;
        Advance(Step.Start, "Checking the selected retainer...");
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

        var retainer = ActiveRetainer();
        if (retainer == null || retainer->RetainerId != retainerId)
        {
            Finish("The selected retainer changed or the summoning bell closed.");
            return;
        }

        if (Stopwatch.GetElapsedTime(entered) > TimeSpan.FromSeconds(step == Step.Verify ? 5 : 12))
        {
            Finish(step switch
            {
                Step.Verify => $"The game did not confirm {gear.Label(pending.Target)} in {Gear.SlotName(pending.Slot)}. Check the retainer gear before retrying.",
                Step.RecallPrompt => "The game did not show the expected recall confirmation.",
                Step.VentureReport => "The venture report could not be confirmed. Check the game window before retrying.",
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
                if (!GearVisible || !gear.Ready)
                    Finish("The gear window closed before the move could be confirmed.");
                else if (gear.Current(pending.Slot) == pending.Target)
                {
                    equipped++;
                    Advance(Step.Equip, $"Equipped {equipped} of {total} pieces.");
                }
                break;
        }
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
            Finish("The venture is still running. Allow recall or wait for it to finish.");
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
            Finish(error);
            return;
        }
        total = plan.Count;
        if (total == 0)
            Finish("The retainer is already wearing this preset.");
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
        if (!plan.TryDequeue(out pending))
        {
            Finish(preset.All(entry => gear.Current(entry.Key) == entry.Value)
                ? $"Preset equipped. {equipped} piece(s) changed."
                : "Gear changed during outfitting. Review the retainer's gear before retrying.");
            return;
        }
        if (!gear.Move(pending))
        {
            Finish("Inventory or retainer gear changed. Review the current gear and reapply the preset.");
            return;
        }
        Advance(Step.Verify, $"Equipping {gear.Label(pending.Target)}...");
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
        step = Step.Idle;
        plan.Clear();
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
