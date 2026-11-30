using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Utility;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Bounds = FFXIVClientStructs.FFXIV.Common.Math.Bounds;

namespace RetainerOutfitter;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string Command = "/retaineroutfitter";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IPlayerState playerState;
    private readonly IDataManager data;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly Gear gear;
    private readonly Outfitting outfitting;

    private bool visible;
    private bool allowRecall;
    private bool allowBatchRecall;
    private byte selectedBatchJob;
    private ulong batchCharacter;
    private bool highQuality;
    private ulong editingRetainer;
    private GearSlot? editingSlot;
    private string query = "";
    private string message = "";
    private List<(uint Id, string Name, bool CanBeHq)> matches = [];

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commands, IFramework framework,
        IGameGui gui, IClientState client, ICondition condition, IDataManager data, IPluginLog log,
        IPlayerState playerState)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.framework = framework;
        this.playerState = playerState;
        this.data = data;
        this.log = log;
        config = pluginInterface.GetPluginConfig() as Configuration ?? new();
        gear = new Gear(data);
        outfitting = new Outfitting(gui, client, condition, data, gear);

        commands.AddHandler(Command, new CommandInfo((_, _) => visible = true)
        {
            HelpMessage = "Open Retainer Outfitter to save or apply your shared retainer gear preset.",
        });
        pluginInterface.UiBuilder.Draw += Draw;
        pluginInterface.UiBuilder.OpenMainUi += Open;
        pluginInterface.UiBuilder.OpenConfigUi += Open;
        framework.Update += Update;
    }

    private void Open() => visible = true;

    private void Update(IFramework _)
    {
        try
        {
            outfitting.Update();
        }
        catch (Exception exception)
        {
            log.Error(exception, "The retainer action stopped unexpectedly.");
            outfitting.Stop();
            message = "The game action failed. Check the Dalamud log and current retainer gear before retrying.";
        }
    }

    private void Draw()
    {
        var list = outfitting.RetainerListWindow();
        if (!visible)
        {
            if (list != null)
                DrawListButton(list);
            return;
        }
        ImGui.SetNextWindowSize(new Vector2(575, 625), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Retainer Outfitter", ref visible, ImGuiWindowFlags.NoCollapse))
        {
            if (outfitting.BatchRunning)
                DrawStatus();
            else if (list != null && !outfitting.Busy)
                DrawBatchOptions();
            else
                DrawContents();
        }
        ImGui.End();
    }

    private void DrawListButton(AtkUnitBase* list)
    {
        Bounds bounds = default;
        list->GetWindowBounds(&bounds);
        if (bounds.Pos2.X <= bounds.Pos1.X || bounds.Pos2.Y <= bounds.Pos1.Y)
            return;

        var height = ImGui.GetFrameHeight();
        var screen = ImGui.GetMainViewport().Size;
        const string label = "Retainer Outfitter";
        var width = ImGui.CalcTextSize(label).X + 2 * ImGui.GetStyle().FramePadding.X;
        var x = Math.Clamp(bounds.Pos1.X, 0, Math.Max(0, screen.X - width));
        var y = bounds.Pos2.Y + height + 4 <= screen.Y ? bounds.Pos2.Y + 4 : Math.Max(0, bounds.Pos1.Y - height - 4);
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGuiHelpers.SetNextWindowPosRelativeMainViewport(new Vector2(x, y));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.AlwaysAutoResize;
        if (ImGui.Begin("###RetainerOutfitterListButton", flags) && ImGui.Button(label))
            Open();
        ImGui.End();
        ImGui.PopStyleVar();
    }

    private void DrawBatchOptions()
    {
        var characterId = playerState.ContentId;
        var retainers = outfitting.ListRetainers();
        if (characterId == 0 || retainers.Length == 0)
        {
            ImGui.TextWrapped("No available retainers with a class or job in this list yet.");
            DrawStatus();
            return;
        }
        if (batchCharacter != characterId)
        {
            batchCharacter = characterId;
            selectedBatchJob = 0;
            allowBatchRecall = false;
            editingSlot = null;
            message = "";
        }

        var jobs = retainers.GroupBy(retainer => retainer.Job).ToArray();
        if (!jobs.Any(group => group.Key == selectedBatchJob))
            SelectBatchJob(jobs[0].Key);

        if (ImGui.BeginCombo("Class or job", JobName(selectedBatchJob)))
        {
            foreach (var group in jobs)
            {
                if (ImGui.Selectable($"{JobName(group.Key)} ({group.Count()})##{group.Key}", selectedBatchJob == group.Key))
                    SelectBatchJob(group.Key);
            }
            ImGui.EndCombo();
        }

        var targets = retainers.Where(retainer => retainer.Job == selectedBatchJob).ToArray();
        var preset = LoadSharedPreset(characterId, 0);
        ImGui.TextWrapped(string.Join(", ", targets.Select(retainer => retainer.Name)));
        ImGui.Checkbox("Recall running ventures in this batch", ref allowBatchRecall);
        ImGui.TextWrapped(allowBatchRecall ? "Recalling forfeits the rewards and fee for each running venture."
            : "Retainers with ventures still running will be skipped.");
        ImGui.BeginDisabled(preset.Count == 0);
        if (ImGui.Button($"Run batch for {targets.Length} retainer(s)"))
        {
            message = "";
            outfitting.StartBatch(selectedBatchJob, preset, allowBatchRecall);
            allowBatchRecall = false;
        }
        ImGui.EndDisabled();
        DrawStatus();
        ImGui.Separator();
        ImGui.TextUnformatted("Shared gear preset");
        DrawPreset(preset, selectedBatchJob);
    }

    private string JobName(byte job) => data.GetExcelSheet<ClassJob>().TryGetRow(job, out var row)
        ? row.Name.ExtractText() : $"Class or job #{job}";

    private void SelectBatchJob(byte job)
    {
        selectedBatchJob = job;
        allowBatchRecall = false;
        editingSlot = null;
    }

    private void DrawContents()
    {
        var retainer = outfitting.ActiveRetainer();
        var atMenu = retainer != null && outfitting.AtRetainerMenu;
        var gearOpen = retainer != null && outfitting.GearVisible;
        if (!atMenu && !gearOpen)
        {
            ImGui.TextWrapped(outfitting.Busy
                ? "Working with the selected retainer..."
                : "Open a summoning bell to start a batch from the retainer list or select one retainer.");
            DrawStatus();
            return;
        }

        if (retainer == null)
            return;
        var characterId = playerState.ContentId;
        if (characterId == 0)
        {
            ImGui.TextUnformatted("Waiting for character data...");
            DrawStatus();
            return;
        }
        if (editingRetainer != retainer->RetainerId)
        {
            editingRetainer = retainer->RetainerId;
            editingSlot = null;
            allowRecall = false;
            message = "";
        }

        ImGui.TextUnformatted($"{retainer->NameString}  /  Lv. {retainer->Level}");
        if (retainer->ClassJob == 0)
        {
            ImGui.TextWrapped("Assign this retainer a class before setting up a gear preset.");
            DrawStatus();
            return;
        }

        var preset = LoadSharedPreset(characterId, editingRetainer);
        var running = retainer->VentureId != 0 && !outfitting.VentureComplete(retainer);
        ImGui.TextUnformatted(retainer->VentureId == 0 ? "Venture idle" : running ? "Venture in progress" : "Venture complete");
        ImGui.Separator();

        ImGui.BeginDisabled(outfitting.Busy);
        ImGui.TextWrapped("This preset is shared across characters. Empty slots leave the retainer's gear as it is.");
        if (gearOpen && gear.Ready && ImGui.Button("Capture currently equipped gear"))
        {
            var captured = new Dictionary<GearSlot, GearChoice>();
            foreach (var slot in Gear.Slots)
            {
                if (gear.Current(slot) is { } current)
                    captured.Add(slot, current);
            }
            config.GearPreset = captured;
            pluginInterface.SavePluginConfig(config);
            preset = captured;
            message = "Saved the currently equipped gear to the shared preset.";
        }

        DrawPreset(preset, retainer->ClassJob);

        ImGui.Separator();
        if (running)
        {
            ImGui.Checkbox("Recall this venture to equip gear", ref allowRecall);
            if (allowRecall)
                ImGui.TextWrapped("Recalling forfeits the venture's rewards and fee.");
        }
        var action = retainer->VentureId == 0 ? "Equip preset"
            : running ? "Recall venture and equip preset" : "Collect venture and equip preset";
        ImGui.BeginDisabled(preset.Count == 0 || (running && !allowRecall));
        if (ImGui.Button(action))
        {
            message = "";
            outfitting.Start(retainer->RetainerId, preset, running && allowRecall);
            allowRecall = false;
        }
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        DrawStatus();
    }

    private void DrawPreset(Dictionary<GearSlot, GearChoice> preset, byte job)
    {
        if (ImGui.BeginTable("Preset", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, 93);
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Clear", ImGuiTableColumnFlags.WidthFixed, 49);
            foreach (var slot in Gear.Slots)
            {
                var choice = preset.GetValueOrDefault(slot);
                ImGui.PushID((int)slot);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(Gear.SlotName(slot));
                ImGui.TableSetColumnIndex(1);
                var label = choice == null ? "Choose item" : gear.Label(choice);
                if (ImGui.Button($"{label}##choose", new Vector2(-1, 0)))
                {
                    editingSlot = editingSlot == slot ? null : slot;
                    query = "";
                    highQuality = false;
                    matches.Clear();
                }
                ImGui.TableSetColumnIndex(2);
                if (choice != null && ImGui.SmallButton("Clear"))
                {
                    preset.Remove(slot);
                    pluginInterface.SavePluginConfig(config);
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        if (editingSlot is { } selected)
            DrawItemPicker(selected, job, preset);
    }

    private void DrawItemPicker(GearSlot slot, byte job, Dictionary<GearSlot, GearChoice> preset)
    {
        ImGui.Separator();
        ImGui.TextUnformatted($"Choose {Gear.SlotName(slot).ToLowerInvariant()}");
        ImGui.SameLine();
        if (ImGui.SmallButton("Close picker"))
        {
            editingSlot = null;
            return;
        }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint("##itemsearch", "Search by item name or ID", ref query, 100))
        {
            var term = query.Trim();
            matches = term.Length < 2 ? [] : gear.Search(slot, job, term).Take(31).ToList();
        }
        if (query.Trim().Length < 2)
            return;
        if (matches.Count == 0)
        {
            ImGui.TextDisabled("No matching gear for this slot and job.");
            return;
        }
        ImGui.Checkbox("Choose HQ where available", ref highQuality);
        if (ImGui.BeginChild("Item matches", new Vector2(0, 120)))
        {
            foreach (var match in matches.Take(30))
            {
                if (!ImGui.Selectable($"{match.Name} (#{match.Id})##item{match.Id}"))
                    continue;
                preset[slot] = new GearChoice(match.Id, match.CanBeHq && highQuality);
                pluginInterface.SavePluginConfig(config);
                editingSlot = null;
                break;
            }
            if (matches.Count > 30)
                ImGui.TextDisabled("Refine the search to see more specific matches.");
        }
        ImGui.EndChild();
    }

    private void DrawStatus()
    {
        if (outfitting.Busy && ImGui.Button("Stop outfitting"))
            outfitting.Stop();
        var status = message.Length > 0 ? message : outfitting.Status;
        if (status.Length > 0)
            ImGui.TextWrapped(status);
        if (outfitting.BatchResults.Count > 0 && ImGui.CollapsingHeader("Batch results"))
        {
            foreach (var result in outfitting.BatchResults)
                ImGui.TextWrapped(result);
        }
    }

    private Dictionary<GearSlot, GearChoice> LoadSharedPreset(ulong characterId, ulong selectedRetainerId)
    {
        if (config.GearPreset is { } existing)
            return existing;

        var manager = RetainerManager.Instance();
        var count = config.Presets.Count > 0 && manager != null && manager->IsReady
            ? manager->GetRetainerCount() : 0;
        Span<ulong> retainerIds = stackalloc ulong[count + 1];
        retainerIds[0] = selectedRetainerId;
        for (var index = 0; index < count; index++)
        {
            var retainer = manager->GetRetainerBySortedIndex((uint)index);
            retainerIds[index + 1] = retainer != null ? retainer->RetainerId : 0;
        }

        var preset = config.CreateSharedPreset(characterId, retainerIds, out var imported);
        if (imported)
            pluginInterface.SavePluginConfig(config);
        return preset;
    }

    public void Dispose()
    {
        commands.RemoveHandler(Command);
        pluginInterface.UiBuilder.Draw -= Draw;
        pluginInterface.UiBuilder.OpenMainUi -= Open;
        pluginInterface.UiBuilder.OpenConfigUi -= Open;
        framework.Update -= Update;
        outfitting.Stop();
    }
}
