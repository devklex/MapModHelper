# MapModHelper

ExileCore2 plugin for highlighting Path of Exile 2 waystones in stash and inventory. It supports both controller and keyboard/mouse UI layouts.

## Features

- Highlights waystones with a configurable affix count from 0-8, defaulting to 8 affixes.
- Uses a bundled, self-contained `data/waystone_data.json` file for waystone affixes and generated stat mappings.
- Optional badges for generated map stats:
  - `E` Monster Effectiveness
  - `R` Item Rarity
  - `P` Pack Size
  - `MR` Monster Rarity
  - `W` Waystone Drop Chance
- Custom affix groups with selectable waystone affixes and per-group colored text badges.
- Custom border rules that can match the target affix count, generated map stats, affix groups, or combinations of those conditions.
- Hover debug dumps for inspecting map components and parsed stats.

## Overlay Layout

- Top-left badge: explicit affix count, shown when the waystone meets the configured affix-count target and colored by the affix-count badge setting.
- Top-right badges: selected generated map stats such as `E28` or `R42`, colored by each generated stat setting.
- Left-side badges: custom affix-group matches, colored by the group color.
- Border color and thickness: driven by the first matching border rule.

This keeps fixed categories in fixed places so multiple active rules do not overwrite each other.

## Setup

Place this folder under `Plugins/Source/MapModHelper` in an ExileCore2 install and let ExileCore2 build source plugins on launch.

The bundled `data/waystone_data.json` file is included with the plugin. When game patches add or change waystone information, new plugin builds will include an updated data file.

## Compatibility

- Builds on ExileCore2's .NET 10 builds (261201 and later, which use Hexa.NET.ImGui) and on the older .NET 8 builds (ImGui.NET). The project file picks the right one from the ExileCore2 folder, so there is nothing to set.
- The waystone data matches Path of Exile 2 1.0 (game data of 14 December 2026). "Damage as Extra Fire" waystones count toward Monster Effectiveness (`E`), as they do in game.
