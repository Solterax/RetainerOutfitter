using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace RetainerOutfitter;

internal sealed unsafe class Gear(IDataManager data)
{
    internal static readonly GearSlot[] Slots = Enum.GetValues<GearSlot>();
    private static readonly InventoryType[] Bags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];
    private const InventoryType Equipped = InventoryType.RetainerEquippedItems;

    internal readonly record struct Location(InventoryType Container, ushort Index);
    internal readonly record struct Change(GearSlot Slot, Location Source, GearChoice Target, GearChoice? Previous);

    public string Name(uint itemId) => data.GetExcelSheet<Item>().TryGetRow(itemId, out var item)
        ? item.Name.ExtractText()
        : $"Item #{itemId}";

    public string Label(GearChoice choice) => Name(choice.ItemId) + (choice.HighQuality ? " (HQ)" : "");

    public IEnumerable<(uint Id, string Name, bool CanBeHq)> Search(GearSlot slot, byte job, string query)
    {
        bool byId = uint.TryParse(query, out var id);
        foreach (var item in data.GetExcelSheet<Item>())
        {
            if (byId && item.RowId != id)
                continue;
            if (!Fits(item, slot, job))
                continue;
            var name = item.Name.ExtractText();
            if (name.Length > 0 && (byId || name.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
                yield return (item.RowId, name, item.CanBeHq);
        }
    }

    public GearChoice? Current(GearSlot slot) => Read(new Location(Equipped, (ushort)slot));

    public bool Ready
    {
        get
        {
            var container = Container(Equipped);
            return container != null && container->IsLoaded && container->Size > (int)GearSlot.LeftRing;
        }
    }

    public bool TryPlan(Dictionary<GearSlot, GearChoice> preset, byte job, byte level,
        out Queue<Change> plan, out string error)
    {
        plan = new();
        error = "";
        var current = Slots.ToDictionary(slot => slot, Current);
        var final = new Dictionary<GearSlot, GearChoice?>(current);
        foreach (var (slot, choice) in preset)
        {
            if (!TryGetEquippableItem(slot, choice, job, out var item, out error))
                return false;
            if (current[slot] != choice && item.LevelEquip > level)
            {
                error = $"{Label(choice)} requires retainer level {item.LevelEquip}.";
                return false;
            }
            final[slot] = choice;
        }

        var remaining = Slots.Where(slot => current[slot] != final[slot]).ToList();
        var reserved = new HashSet<Location>();
        foreach (var slot in remaining)
        {
            if (CanPlace(slot, final[slot]!, final, out error))
                continue;
            return false;
        }

        while (remaining.Count > 0)
        {
            var index = remaining.FindIndex(slot => CanPlace(slot, final[slot]!, current, out _));
            if (index < 0)
            {
                error = "Existing gear blocks this preset. Move the conflicting gear in the retainer window, then retry.";
                return false;
            }
            var slot = remaining[index];
            remaining.RemoveAt(index);
            var target = final[slot]!;
            if (!FindSource(slot, target, reserved, out var source))
            {
                error = $"Missing {Label(target)} for {SlotName(slot)}. Check your bags and Armoury Chest.";
                return false;
            }
            reserved.Add(source);
            plan.Enqueue(new Change(slot, source, target, current[slot]));
            current[slot] = target;
        }
        return true;
    }

    public string? RecallBlocker(Dictionary<GearSlot, GearChoice> preset, byte job, byte level)
    {
        foreach (var (slot, choice) in preset)
        {
            if (!TryGetEquippableItem(slot, choice, job, out var item, out var error))
                return error;
            if (item.LevelEquip > level)
                return $"{Label(choice)} requires retainer level {item.LevelEquip}.";
        }
        return null;
    }

    private bool TryGetEquippableItem(GearSlot slot, GearChoice choice, byte job, out Item item, out string error)
    {
        if (data.GetExcelSheet<Item>().TryGetRow(choice.ItemId, out item) && Fits(item, slot, job) &&
            (!choice.HighQuality || item.CanBeHq))
        {
            error = "";
            return true;
        }
        error = $"{Label(choice)} cannot be equipped in {SlotName(slot)} by this retainer.";
        return false;
    }

    public bool SlotsUnchanged(Change change) =>
        Ready && Current(change.Slot) == change.Previous && Read(change.Source) == change.Target;

    public bool HasPendingMove(Change change)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return true;
        foreach (ref readonly var operation in inventory->PendingOperations)
        {
            if (!operation.IsEmpty &&
                (TouchesSlot(operation.SourceInventoryType, operation.SourceInventorySlot, change) ||
                 TouchesSlot(operation.DestinationInventoryType, operation.DestinationInventorySlot, change)))
                return true;
        }
        return false;
    }

    private static bool TouchesSlot(InventoryType type, short index, Change change) =>
        (type == change.Source.Container && index == change.Source.Index) ||
        (type == Equipped && index == (short)change.Slot);

    public bool Move(Change change, out int result)
    {
        result = 0;
        if (!SlotsUnchanged(change) || HasPendingMove(change))
            return false;
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return false;
        result = inventory->MoveItemSlot(change.Source.Container, change.Source.Index, Equipped, (ushort)change.Slot, true);
        return true;
    }

    private bool CanPlace(GearSlot slot, GearChoice choice, Dictionary<GearSlot, GearChoice?> layout, out string error)
    {
        var items = data.GetExcelSheet<Item>();
        var item = items.GetRow(choice.ItemId);
        var category = item.EquipSlotCategory.Value;
        foreach (var (otherSlot, other) in layout)
        {
            if (slot == otherSlot || other == null)
                continue;
            if (item.IsUnique && choice.ItemId == other.ItemId)
            {
                error = $"{Label(choice)} is unique and already occupies {SlotName(otherSlot)}.";
                return false;
            }
            if (SlotValue(category, otherSlot) < 0 || (items.TryGetRow(other.ItemId, out var otherItem) &&
                otherItem.EquipSlotCategory.IsValid && SlotValue(otherItem.EquipSlotCategory.Value, slot) < 0))
            {
                error = $"{Label(choice)} conflicts with the item in {SlotName(otherSlot)}.";
                return false;
            }
        }
        error = "";
        return true;
    }

    private static bool FindSource(GearSlot slot, GearChoice choice, HashSet<Location> reserved, out Location result)
    {
        foreach (var type in Bags.Append(Armoury(slot)))
        {
            var container = Container(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (ushort index = 0; index < container->Size; index++)
            {
                var location = new Location(type, index);
                if (!reserved.Contains(location) && Read(location) == choice)
                {
                    result = location;
                    return true;
                }
            }
        }
        result = default;
        return false;
    }

    private static InventoryContainer* Container(InventoryType type)
    {
        var manager = InventoryManager.Instance();
        return manager == null ? null : manager->GetInventoryContainer(type);
    }

    private static GearChoice? Read(Location location)
    {
        var container = Container(location.Container);
        if (container == null || !container->IsLoaded || location.Index >= container->Size)
            return null;
        var item = container->GetInventorySlot(location.Index);
        if (item == null || item->IsSymbolic || item->ItemId == 0 ||
            (item->Flags & InventoryItem.ItemFlags.Collectable) != 0)
            return null;
        return new GearChoice(item->ItemId, (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0);
    }

    private static bool Fits(Item item, GearSlot slot, byte job) =>
        item.EquipSlotCategory.IsValid && SlotValue(item.EquipSlotCategory.Value, slot) > 0 &&
        item.EquipSlotCategory.RowId != 14 && item.ClassJobCategory.IsValid &&
        Allows(item.ClassJobCategory.Value, job);

    // IDs match the ClassJob sheet. This includes base classes and jobs.
    private static bool Allows(ClassJobCategory category, byte job) => job switch
    {
        1 => category.GLA, 2 => category.PGL, 3 => category.MRD, 4 => category.LNC,
        5 => category.ARC, 6 => category.CNJ, 7 => category.THM, 8 => category.CRP,
        9 => category.BSM, 10 => category.ARM, 11 => category.GSM, 12 => category.LTW,
        13 => category.WVR, 14 => category.ALC, 15 => category.CUL, 16 => category.MIN,
        17 => category.BTN, 18 => category.FSH, 19 => category.PLD, 20 => category.MNK,
        21 => category.WAR, 22 => category.DRG, 23 => category.BRD, 24 => category.WHM,
        25 => category.BLM, 26 => category.ACN, 27 => category.SMN, 28 => category.SCH,
        29 => category.ROG, 30 => category.NIN, 31 => category.MCH, 32 => category.DRK,
        33 => category.AST, 34 => category.SAM, 35 => category.RDM, 36 => category.BLU,
        37 => category.GNB, 38 => category.DNC, 39 => category.RPR, 40 => category.SGE,
        41 => category.VPR, 42 => category.PCT, 43 => category.Unknown0,
        _ => false,
    };

    private static sbyte SlotValue(EquipSlotCategory category, GearSlot slot) => slot switch
    {
        GearSlot.MainHand => category.MainHand,
        GearSlot.OffHand => category.OffHand,
        GearSlot.Head => category.Head,
        GearSlot.Body => category.Body,
        GearSlot.Hands => category.Gloves,
        GearSlot.Legs => category.Legs,
        GearSlot.Feet => category.Feet,
        GearSlot.Ears => category.Ears,
        GearSlot.Neck => category.Neck,
        GearSlot.Wrists => category.Wrists,
        GearSlot.RightRing => category.FingerR,
        GearSlot.LeftRing => category.FingerL,
        _ => 0,
    };

    private static InventoryType Armoury(GearSlot slot) => slot switch
    {
        GearSlot.MainHand => InventoryType.ArmoryMainHand,
        GearSlot.OffHand => InventoryType.ArmoryOffHand,
        GearSlot.Head => InventoryType.ArmoryHead,
        GearSlot.Body => InventoryType.ArmoryBody,
        GearSlot.Hands => InventoryType.ArmoryHands,
        GearSlot.Legs => InventoryType.ArmoryLegs,
        GearSlot.Feet => InventoryType.ArmoryFeets,
        GearSlot.Ears => InventoryType.ArmoryEar,
        GearSlot.Neck => InventoryType.ArmoryNeck,
        GearSlot.Wrists => InventoryType.ArmoryWrist,
        _ => InventoryType.ArmoryRings,
    };

    public static string SlotName(GearSlot slot) => slot switch
    {
        GearSlot.MainHand => "Main hand",
        GearSlot.OffHand => "Off hand",
        GearSlot.RightRing => "Right ring",
        GearSlot.LeftRing => "Left ring",
        _ => slot.ToString(),
    };
}
