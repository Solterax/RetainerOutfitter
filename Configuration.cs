using Dalamud.Configuration;

namespace RetainerOutfitter;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }

    // Keep the previous property names so older configurations can be imported.
    public Dictionary<ulong, Dictionary<GearSlot, GearChoice>> Presets { get; set; } = new();
    public Dictionary<ulong, Dictionary<GearSlot, GearChoice>> SharedPresets { get; set; } = new();
    public Dictionary<GearSlot, GearChoice>? GearPreset { get; set; }

    internal Dictionary<GearSlot, GearChoice> CreateSharedPreset(ulong characterId,
        ReadOnlySpan<ulong> retainerIds, out bool imported)
    {
        var previous = SharedPresets.GetValueOrDefault(characterId);
        if (previous is not { Count: > 0 })
        {
            foreach (var id in retainerIds)
            {
                if (Presets.TryGetValue(id, out previous) && previous.Count > 0)
                    break;
            }
        }
        if (previous is not { Count: > 0 })
            previous = SharedPresets.Values.FirstOrDefault(preset => preset.Count > 0)
                ?? Presets.Values.FirstOrDefault(preset => preset.Count > 0);

        imported = previous != null;
        GearPreset = previous == null ? new() : new(previous);
        return GearPreset;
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
