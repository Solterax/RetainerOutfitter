using Dalamud.Configuration;

namespace RetainerOutfitter;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }

    // Keep the previous property name so older configurations can be imported.
    public Dictionary<ulong, Dictionary<GearSlot, GearChoice>> Presets { get; set; } = new();
    public Dictionary<ulong, Dictionary<GearSlot, GearChoice>> SharedPresets { get; set; } = new();

    internal Dictionary<GearSlot, GearChoice> CreateSharedPreset(ulong characterId,
        ReadOnlySpan<ulong> retainerIds, out bool imported)
    {
        foreach (var id in retainerIds)
        {
            if (!Presets.TryGetValue(id, out var previous) || previous.Count == 0)
                continue;
            var preset = new Dictionary<GearSlot, GearChoice>(previous);
            SharedPresets.Add(characterId, preset);
            imported = true;
            return preset;
        }
        var empty = new Dictionary<GearSlot, GearChoice>();
        SharedPresets.Add(characterId, empty);
        imported = false;
        return empty;
    }
}

public sealed record GearChoice(uint ItemId, bool HighQuality);

public enum GearSlot : ushort
{
    MainHand = 0,
    OffHand = 1,
    Head = 2,
    Body = 3,
    Hands = 4,
    Legs = 6,
    Feet = 7,
    Ears = 8,
    Neck = 9,
    Wrists = 10,
    RightRing = 11,
    LeftRing = 12,
}
