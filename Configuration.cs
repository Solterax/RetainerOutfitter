using Dalamud.Configuration;

namespace RetainerOutfitter;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }

    // Retainer IDs are character-specific and survive renames.
    public Dictionary<ulong, Dictionary<GearSlot, GearChoice>> Presets { get; set; } = new();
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
