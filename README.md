# Retainer Outfitter

Retainer Outfitter is a Dalamud API 15 plugin for FINAL FANTASY XIV. It saves one gear preset across characters in the same launcher profile. Apply it to any compatible retainer at a summoning bell.

## Use in game

1. Add the [Solterax plugin feed](https://raw.githubusercontent.com/Solterax/DalamudPlugins/main/pluginmaster.json) under **/xlsettings → Experimental → Custom Plugin Repositories**. Open **/xlplugins**, search for **Retainer Outfitter**, and install it.
2. Open **/retaineroutfitter**, use a summoning bell, and select a retainer.
3. Choose the items by name or ID for any slots you want to fill. Open the retainer's gear window to capture what they are already wearing. You can choose HQ copies where available.
4. Put the wanted items in your character's bags or Armoury Chest. Apply the preset to the selected retainer. Repeat for other retainers.

To outfit several retainers, open a summoning bell and use **Retainer Outfitter** beside the retainer list. Choose a **Class or job** and select **Run batch**. The plugin visits available retainers of that exact class or job in list order, then returns to the retainer list. Each retainer needs its own copies of the gear unless already equipped. Check **Batch results** for the status of each retainer.

By default, the batch collects completed ventures and skips ventures still running. Enable **Recall running ventures in this batch** to recall them. Missing or incompatible gear is reported for the affected retainer and the batch continues. The batch stops at an unexpected game dialog or if the bell closes.

When a completed Venture Report opens at the summoning bell, the plugin presses **Confirm** automatically. If you're applying a preset, it then opens the retainer's gear window. An idle retainer goes straight to the gear window. To cancel an in-progress venture and proceed, enable **Recall this venture to equip gear** before pressing the recall button. Recalling forfeits the venture's rewards and fee.

The shared preset stays selected as you switch characters and retainers. On first use after updating, the plugin copies the current character's saved preset if available, then looks for an older preset on that character's retainers or a saved preset from another character. Empty preset slots leave existing gear in place. The plugin checks item availability, level, and slot compatibility before equipping the first piece. It applies one item at a time and stops if a move cannot be confirmed. Items with the same ID and quality are interchangeable for preset matching.

Gear sources are the character's bags and Armoury Chest. Move pieces from saddlebag, retainer storage, or currently equipped player gear into one of those locations first. For gear that spans multiple slots, clear any blocking equipment in the retainer's gear window before applying the preset.

## Build

Use .NET 10 and a local Dalamud API 15 installation. With `DALAMUD_HOME` set to the directory containing the matching Dalamud assemblies, run `dotnet build -c Release`. The packager writes the install archive to `bin/Release/RetainerOutfitter/latest.zip`.
