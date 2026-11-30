using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace RetainerOutfitter;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string Command = "/retaineroutfitter";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IPlayerState playerState;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly Gear gear;
    private readonly Outfitting outfitting;

    private bool visible;
    private bool allowRecall;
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
        if (!visible)
            return;
        ImGui.SetNextWindowSize(new Vector2(575, 625), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Retainer Outfitter", ref visible, ImGuiWindowFlags.NoCollapse))
            DrawContents();
        ImGui.End();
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
                : "Open a summoning bell and select a retainer to edit or apply its preset.");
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
        ImGui.TextWrapped("This preset is shared by your character's retainers. Empty slots leave their gear as it is.");
        if (gearOpen && gear.Ready && ImGui.Button("Capture currently equipped gear"))
        {
            var captured = new Dictionary<GearSlot, GearChoice>();
            foreach (var slot in Gear.Slots)
            {
                if (gear.Current(slot) is { } current)
                    captured.Add(slot, current);
            }
            config.SharedPresets[characterId] = captured;
            pluginInterface.SavePluginConfig(config);
            preset = captured;
            message = "Saved the currently equipped gear to the shared preset.";
        }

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
            DrawItemPicker(selected, retainer->ClassJob, preset);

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
    }

    private Dictionary<GearSlot, GearChoice> LoadSharedPreset(ulong characterId, ulong selectedRetainerId)
    {
        if (config.SharedPresets.TryGetValue(characterId, out var existing))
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
