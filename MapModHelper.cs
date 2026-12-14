using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.Elements.InventoryElements;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Nodes;
using RectangleF = ExileCore2.Shared.RectangleF;

namespace MapModHelper;

public sealed class MapModHelper : BaseSettingsPlugin<MapModHelperSettings>
{
    private const string PluginVersion = "v0.1";
    private const int MaxHoverPanelLines = 18;

    // The child window border flag: Border in ImGui.NET 1.90, Borders in Hexa.NET.ImGui, the same bit in both.
    private const ImGuiChildFlags ChildBorder = (ImGuiChildFlags)1;

    private sealed record TextSegment(string Text, Color Color);
    private sealed record PanelLine(IReadOnlyList<TextSegment> Segments);

    private readonly Dictionary<long, ScoredVisibleMap> _visibleMaps = new();
    private readonly Dictionary<long, string> _suppressedEntityCells = new();
    private readonly Dictionary<long, List<MapTooltipPropertyInfo>> _tooltipPropertyCache = new();
    private readonly Dictionary<string, string> _affixGroupSearch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _newlyAddedAffixGroupsToOpen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _newlyAddedBorderRulesToOpen = new(StringComparer.Ordinal);
    private MapStatData? _mapStatData;
    private MapItemReader? _itemReader;
    private MapScorer? _scorer;
    private MapItemSnapshot? _lastHoveredMap;
    private long _lastScanMs;
    private long _lastPerformanceLogMs;
    private long _lastSampleLogMs;
    private long _lastMatchedLogMs;
    private long _lastDiagnosticLogMs;
    private int _lastContextHash;
    private int _suppressedDiagnosticCount;
    private string _lastPerformanceSummary = string.Empty;
    private string _lastDiagnosticSummary = string.Empty;
    private int _lastVisibleItems;
    private int _lastKnownMaps;
    private int _lastMatchedMaps;

    public override bool Initialise()
    {
        Settings.EnsureDefaults();
        _mapStatData = MapStatData.LoadDefault(out var loadMessage);
        MapAffixCatalog.Load(_mapStatData?.Affixes);
        DebugWindow.LogMsg("[MapModHelper] " + loadMessage, 5);
        _itemReader = new MapItemReader(GameController, _mapStatData);
        _itemReader.DiagnosticLogger = LogDiagnostic;
        _scorer = new MapScorer();
        return base.Initialise();
    }

    public override void Tick()
    {
        try
        {
            if (!Settings.Enable.Value)
            {
                ClearRuntimeState();
                return;
            }

            if (!AnySupportedWindowVisible())
            {
                ClearRuntimeState();
                return;
            }

            var now = Environment.TickCount64;
            var contextHash = _itemReader?.GetVisibleContextHash() ?? 0;
            if (contextHash != _lastContextHash)
            {
                _lastContextHash = contextHash;
                ClearVisibleScanState();
            }

            if (now - _lastScanMs < Math.Max(100, Settings.ScanIntervalMs.Value))
                return;

            _lastScanMs = now;
            ScanVisibleMaps();
        }
        catch (Exception ex)
        {
            LogDiagnostic("Tick", ex);
            ClearVisibleScanState();
        }
    }

    public override void Render()
    {
        try
        {
            RenderOverlay();
        }
        catch (Exception ex)
        {
            LogDiagnostic("Render", ex);
            ClearVisibleScanState();
        }
    }

    private void RenderOverlay()
    {
        if (!Settings.Enable.Value || !Settings.OverlayEnabled.Value)
            return;
        if (!AnySupportedWindowVisible())
            return;

        var hoveredItem = ReadHoveredMap(out var tooltipRect);
        MaybeCacheHoveredProperties(hoveredItem);
        MaybeAddHoveredMapMatch(hoveredItem);
        var hoveredScore = TryGetHoveredMapScore(hoveredItem);
        if (_visibleMaps.Count == 0 && hoveredScore?.HasAnyRuleMatch != true)
            return;

        IDisposable? textScaleScope = null;
        try
        {
            textScaleScope = Graphics.SetTextScale(Settings.BadgeScale.Value);

            var staleKeys = new List<long>();
            foreach (var pair in _visibleMaps)
            {
                var scored = pair.Value;
                if (!IsUsableRect(scored.Item.Rect) || !scored.Score.HasMatch)
                    continue;
                if (!IsLiveVisibleSnapshot(scored.Item))
                {
                    staleKeys.Add(pair.Key);
                    continue;
                }

                if (Settings.HideWhenTooltipOverItem.Value && ShouldHideOverlay(scored.Item, hoveredItem, tooltipRect))
                    continue;

                if (scored.Score.HasBorderHighlight)
                    DrawBorderHighlight(scored.Item.Rect, scored.Score.BorderColor, GetBorderThickness());
                DrawBadges(scored.Item.Rect, scored.Score);
            }

            foreach (var key in staleKeys)
                _visibleMaps.Remove(key);
        }
        finally
        {
            textScaleScope?.Dispose();
        }

        if (Settings.ShowHoverRuleBreakdown.Value && hoveredItem != null && hoveredScore?.HasAnyRuleMatch == true)
            DrawHoverRuleBreakdownPanel(hoveredItem, hoveredScore, tooltipRect);
    }

    public override void DrawSettings()
    {
        Settings.EnsureDefaults();
        if (!ImGui.CollapsingHeader("Map Mod Helper###map_mod_helper_general", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();
        ImGui.TextDisabled($"Map Mod Helper {PluginVersion}");
        ImGui.TextDisabled("Supports controller and keyboard/mouse stash and inventory UI.");
        ImGui.TextDisabled($"Last scan: visible items {_lastVisibleItems}, maps {_lastKnownMaps}, matched maps {_lastMatchedMaps}");
        if (!string.IsNullOrWhiteSpace(_lastPerformanceSummary))
            ImGui.TextDisabled(_lastPerformanceSummary);
        if (!string.IsNullOrWhiteSpace(_lastDiagnosticSummary))
            ImGui.TextDisabled(_lastDiagnosticSummary);

        SectionSpacing(4f);
        Checkbox("Enable", Settings.Enable, "Master switch for the plugin.");
        Checkbox("Enable overlay", Settings.OverlayEnabled, "Draw MapModHelper highlights and badges. Scanning still stops when stash and inventory are closed.");
        Checkbox("Highlight selected map stats", Settings.HighlightImportantAffixes, "Draw top-right badges for the selected map stats below when a waystone has them. Border rules can still use their own selected map stat conditions even when these visible badges are off.");
        ImGui.Indent();
        DrawGeneratedStatSetting("Monster Effectiveness (E)", Settings.HighlightMonsterEffectiveness, Settings.MonsterEffectivenessColor);
        DrawGeneratedStatSetting("Item Rarity (R)", Settings.HighlightItemRarity, Settings.ItemRarityColor);
        DrawGeneratedStatSetting("Pack Size (P)", Settings.HighlightMonsterPackSize, Settings.MonsterPackSizeColor);
        DrawGeneratedStatSetting("Monster Rarity (MR)", Settings.HighlightMonsterRarity, Settings.MonsterRarityColor);
        DrawGeneratedStatSetting("Waystone Drop Chance (W)", Settings.HighlightWaystoneDropChance, Settings.WaystoneDropChanceColor);
        ImGui.Unindent();
        SectionSpacing(4f);
        Checkbox("Show affix-count badge", Settings.ShowAffixCountBadge, "Draw the top-left badge when the waystone has at least the configured target affix count. Set the target to 0, 1, or 2 to identify white and magic maps.");
        ImGui.Indent();
        DrawColorEdit("Badge color##AffixCount", Settings.AffixCountBadgeColor.Value, value => Settings.AffixCountBadgeColor.Value = value);
        ImGui.Unindent();
        SectionSpacing(4f);
        Checkbox("Hide overlay when item tooltip covers item", Settings.HideWhenTooltipOverItem, "Hide a badge or border when the game tooltip overlaps that item so the tooltip remains readable.");
        Checkbox("Show hover rule breakdown", Settings.ShowHoverRuleBreakdown, "While hovering or controller-focusing a waystone, draw a compact panel listing which map stats, affix groups, and border-rule conditions matched.");

        SectionSpacing(6f);
        ImGui.Separator();
        SectionSpacing(4f);
        SliderInt("Scan interval ms", Settings.ScanIntervalMs, "How often visible stash and inventory items are rescanned while one of those windows is open. Higher values reduce work; lower values update sooner.");
        SliderInt("Target affix count", Settings.TargetAffixCount, "Minimum explicit affix count needed for the affix-count badge and for border rules that require target affix count.");
        SliderFloat("Badge scale", Settings.BadgeScale, "Size multiplier for overlay badge text and badge boxes.");
        SectionSpacing(3f);
        ImGui.TextDisabled("Top-left: affix count. Top-right: selected map stats: E, R, P, MR, W.");
        SectionSpacing(6f);
        ImGui.Separator();
        SectionSpacing(6f);
        DrawAffixGroupSettings();
        SectionSpacing(6f);
        DrawBorderRuleSettings();
        SectionSpacing(6f);
        DrawDebugSettings();
        ImGui.Unindent();
    }

    private static void DrawGeneratedStatSetting(string label, ToggleNode enabled, ColorNode color)
    {
        Checkbox(label, enabled, "Show this map stat as a top-right badge when it appears on a waystone. The short code in parentheses is the badge label.");
        ImGui.Indent();
        DrawColorEdit("Badge color##" + label, color.Value, value => color.Value = value);
        ImGui.Unindent();
    }

    private void DrawAffixGroupSettings()
    {
        if (!ImGui.CollapsingHeader($"Affix Groups ({Settings.AffixGroups.Count})###map_affix_groups", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();
        Checkbox("Enable affix group matching", Settings.EnableAffixGroups, "Evaluate the custom affix groups below against each waystone.");
        Checkbox("Show affix group badges", Settings.ShowAffixGroupBadges, "Draw left-side text-count badges for matching groups. Border rules can still use group matches while these visible badges are off.");
        SectionSpacing(4f);

        if (ImGui.Button("Add Group"))
        {
            var group = new MapAffixRuleGroup
            {
                Name = GetNextAffixGroupName(),
                Color = DefaultGroupColor(Settings.AffixGroups.Count)
            };
            Settings.AffixGroups.Add(group);
            _newlyAddedAffixGroupsToOpen.Add(group.Id);
        }

        SectionSpacing(4f);
        ImGui.TextDisabled("Groups match selected affix families. Matching groups draw colored text badges.");

        if (Settings.AffixGroups.Count == 0)
            ImGui.TextDisabled("No groups yet. Add Group creates a custom affix badge rule.");
        else
            SectionSpacing(3f);

        for (var i = 0; i < Settings.AffixGroups.Count; i++)
        {
            DrawAffixGroupEditor(i);
            SectionSpacing(3f);
        }

        ImGui.Unindent();
    }

    private void DrawBorderRuleSettings()
    {
        if (!ImGui.CollapsingHeader($"Border Rules ({Settings.BorderRules.Count})###map_border_rules", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.Indent();
        Checkbox("Enable border rules", Settings.EnableBorderRules, "Draw a border around maps that match custom border rules. The first matching rule controls the outline color.");
        SliderInt("Border thickness", Settings.BorderThickness, "Pixel thickness for map border outlines.");
        SectionSpacing(4f);
        if (ImGui.Button("Add Border Rule"))
        {
            var rule = new MapBorderRule
            {
                Name = GetNextBorderRuleName(),
                Color = DefaultGroupColor(Settings.AffixGroups.Count + Settings.BorderRules.Count)
            };
            Settings.BorderRules.Add(rule);
            _newlyAddedBorderRulesToOpen.Add(rule.Id);
        }

        SectionSpacing(4f);
        ImGui.TextDisabled("First matching border rule controls the outline color. Rules can combine target affix count, generated stats, and affix groups.");

        if (Settings.BorderRules.Count == 0)
            ImGui.TextDisabled("No border rules. Add Border Rule creates a custom outline rule.");
        else
            SectionSpacing(3f);

        for (var i = 0; i < Settings.BorderRules.Count; i++)
        {
            DrawBorderRuleEditor(i);
            SectionSpacing(3f);
        }

        ImGui.Unindent();
    }

    private void DrawDebugSettings()
    {
        if (!ImGui.CollapsingHeader("Debug / Logging###map_debug_logging"))
            return;

        ImGui.Indent();
        Checkbox("Log matched maps", Settings.LogMatchedMaps);
        Checkbox("Log scanned map samples", Settings.LogScannedMapSamples);
        Checkbox("Log performance", Settings.LogPerformance);
        Checkbox("Log scan/read exceptions", Settings.LogScanExceptions, "Use this while stress testing mass map slams. If a waystone changes while the plugin is reading it, the plugin logs a throttled diagnostic and skips that frame.");

        SectionSpacing(4f);
        ImGui.Separator();
        SectionSpacing(3f);
        if (ImGui.Button("Dump last hovered map stats"))
            DumpLastHoveredMapDebug();
        ImGui.SameLine();
        if (ImGui.Button("Dump raw components"))
            DumpLastHoveredMapRawComponents();
        ImGui.Unindent();
    }

    private void DrawAffixGroupEditor(int index)
    {
        var group = Settings.AffixGroups[index];
        group.EnsureDefaults();

        ImGui.PushID(group.Id);
        var selectedCount = group.SelectedAffixIds?.Count ?? 0;
        var header = $"{group.Name}  [{selectedCount} selected]";
        if (_newlyAddedAffixGroupsToOpen.Remove(group.Id))
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);

        if (ImGui.TreeNodeEx($"{header}###map_affix_group_editor", ImGuiTreeNodeFlags.None))
        {
            var enabled = group.Enabled;
            if (ImGui.Checkbox("Enabled", ref enabled))
                group.Enabled = enabled;

            ImGui.SameLine();
            if (ImGui.SmallButton("Move Up") && index > 0)
            {
                (Settings.AffixGroups[index - 1], Settings.AffixGroups[index]) = (Settings.AffixGroups[index], Settings.AffixGroups[index - 1]);
                ImGui.TreePop();
                ImGui.PopID();
                return;
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Move Down") && index < Settings.AffixGroups.Count - 1)
            {
                (Settings.AffixGroups[index + 1], Settings.AffixGroups[index]) = (Settings.AffixGroups[index], Settings.AffixGroups[index + 1]);
                ImGui.TreePop();
                ImGui.PopID();
                return;
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Delete"))
            {
                Settings.AffixGroups.RemoveAt(index);
                ImGui.TreePop();
                ImGui.PopID();
                return;
            }

            SectionSpacing(3f);
            var name = group.Name ?? string.Empty;
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputText("Name", ref name, 96))
                group.Name = name;

            var minimum = group.MinimumMatchedAffixes;
            ImGui.SetNextItemWidth(90);
            if (ImGui.InputInt("Minimum matched affixes", ref minimum, 1, 1))
                group.MinimumMatchedAffixes = Math.Clamp(minimum, 1, 8);
            HelpMarker("How many selected affix families from this group must be present before the group badge or group-based border condition matches.");

            DrawColorEdit("Group color", group.Color, color => group.Color = color);
            SectionSpacing(4f);

            var searchKey = group.Id;
            if (!_affixGroupSearch.TryGetValue(searchKey, out var search))
                search = string.Empty;

            ImGui.SetNextItemWidth(320);
            if (ImGui.InputText("Search affixes", ref search, 128))
                _affixGroupSearch[searchKey] = search;

            ImGui.SameLine();
            if (ImGui.SmallButton("Clear All"))
                (group.SelectedAffixIds ??= []).Clear();

            SectionSpacing(3f);
            DrawAffixSelectionList(group, search);
            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private static void DrawAffixSelectionList(MapAffixRuleGroup group, string search)
    {
        var affixes = MapAffixCatalog.All
            .Where(affix => string.IsNullOrWhiteSpace(search)
                            || affix.ShortLabel.Contains(search, StringComparison.OrdinalIgnoreCase)
                            || affix.Label.Contains(search, StringComparison.OrdinalIgnoreCase)
                            || affix.Category.Contains(search, StringComparison.OrdinalIgnoreCase)
                            || affix.Id.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var selected = group.SelectedAffixIds ??= [];
        var childHeight = Math.Clamp(affixes.Count * 24 + 28, 150, 430);
        if (ImGui.BeginChild("##map_affix_list", new Vector2(0, childHeight), ChildBorder))
        {
            foreach (var affix in affixes)
            {
                var isSelected = selected.Contains(affix.Id, StringComparer.OrdinalIgnoreCase);
                if (ImGui.Checkbox($"{affix.ShortLabel}##{affix.Id}", ref isSelected))
                {
                    if (isSelected)
                    {
                        if (!selected.Contains(affix.Id, StringComparer.OrdinalIgnoreCase))
                            selected.Add(affix.Id);
                    }
                    else
                    {
                        selected.RemoveAll(x => string.Equals(x, affix.Id, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }

            if (affixes.Count == 0)
                ImGui.TextDisabled("No affixes match the search.");
        }

        ImGui.EndChild();
    }

    private void DrawBorderRuleEditor(int index)
    {
        var rule = Settings.BorderRules[index];
        rule.EnsureDefaults();

        ImGui.PushID(rule.Id);
        var selectedCount = CountBorderRuleSelections(rule);
        var header = $"{rule.Name}  [{selectedCount} selected]";
        if (_newlyAddedBorderRulesToOpen.Remove(rule.Id))
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);

        if (ImGui.TreeNodeEx($"{header}###map_border_rule_editor", ImGuiTreeNodeFlags.None))
        {
            var enabled = rule.Enabled;
            if (ImGui.Checkbox("Enabled", ref enabled))
                rule.Enabled = enabled;

            ImGui.SameLine();
            if (ImGui.SmallButton("Move Up") && index > 0)
            {
                (Settings.BorderRules[index - 1], Settings.BorderRules[index]) = (Settings.BorderRules[index], Settings.BorderRules[index - 1]);
                ImGui.TreePop();
                ImGui.PopID();
                return;
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Move Down") && index < Settings.BorderRules.Count - 1)
            {
                (Settings.BorderRules[index + 1], Settings.BorderRules[index]) = (Settings.BorderRules[index], Settings.BorderRules[index + 1]);
                ImGui.TreePop();
                ImGui.PopID();
                return;
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Delete"))
            {
                Settings.BorderRules.RemoveAt(index);
                ImGui.TreePop();
                ImGui.PopID();
                return;
            }

            SectionSpacing(3f);
            var name = rule.Name ?? string.Empty;
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputText("Name", ref name, 96))
                rule.Name = name;

            var minimum = rule.MinimumMatches;
            ImGui.SetNextItemWidth(90);
            if (ImGui.InputInt("Minimum matched conditions", ref minimum, 1, 1))
                rule.MinimumMatches = Math.Clamp(minimum, 1, 16);
            HelpMarker("How many selected conditions in this border rule must match before the border is drawn. Conditions can be target affix count, selected map stats, or selected affix groups.");

            DrawColorEdit("Border color", rule.Color, color => rule.Color = color);
            SectionSpacing(4f);

            var requireTargetAffixCount = rule.RequireTargetAffixCount;
            if (ImGui.Checkbox($"Target affix count ({Settings.TargetAffixCount.Value}+)", ref requireTargetAffixCount))
                rule.RequireTargetAffixCount = requireTargetAffixCount;
            HelpMarker("Counts as one border condition when the waystone has at least the configured target affix count.");

            SectionSpacing(4f);
            ImGui.TextDisabled("Map stats");
            HelpMarker("These are the top map stats computed from bundled waystone data. A selected stat matches when this waystone has a nonzero value for that stat.");
            ImGui.Indent();
            foreach (var definition in MapStatData.GeneratedStatDefinitions)
                DrawStringSelectionCheckbox($"{definition.BadgeLabel} - {definition.DisplayName}", rule.SelectedGeneratedStatIds, definition.StatId);
            ImGui.Unindent();

            SectionSpacing(4f);
            ImGui.TextDisabled("Affix groups");
            HelpMarker("A selected affix group matches this border rule when that group reaches its own minimum matched affix count.");
            ImGui.Indent();
            if (Settings.AffixGroups.Count == 0)
            {
                ImGui.TextDisabled("No affix groups yet.");
            }
            else
            {
                foreach (var group in Settings.AffixGroups)
                    DrawStringSelectionCheckbox(group.Name, rule.SelectedAffixGroupIds, group.Id);
            }
            ImGui.Unindent();

            ImGui.TreePop();
        }

        ImGui.PopID();
    }

    private static void DrawStringSelectionCheckbox(string label, List<string> selected, string value)
    {
        var isSelected = selected.Contains(value, StringComparer.OrdinalIgnoreCase);
        if (!ImGui.Checkbox($"{label}##{value}", ref isSelected))
            return;

        if (isSelected)
        {
            if (!selected.Contains(value, StringComparer.OrdinalIgnoreCase))
                selected.Add(value);
        }
        else
        {
            selected.RemoveAll(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static int CountBorderRuleSelections(MapBorderRule rule)
        => (rule.RequireTargetAffixCount ? 1 : 0)
           + (rule.SelectedGeneratedStatIds?.Count ?? 0)
           + (rule.SelectedAffixGroupIds?.Count ?? 0);

    private void ScanVisibleMaps()
    {
        if (_itemReader == null || _scorer == null)
            return;

        var stopwatch = Settings.LogPerformance.Value ? Stopwatch.StartNew() : null;
        var current = new Dictionary<long, ScoredVisibleMap>();
        var candidates = new List<ScoredMapCandidate>();
        var items = _itemReader.ReadAllVisibleItems();
        var knownMaps = 0;
        var sampleLogLines = new List<string>();
        var matchedLogLines = new List<string>();

        foreach (var item in items)
        {
            if (item.Entity == null || !IsUsableRect(item.Rect) || !IsLiveVisibleSnapshot(item))
                continue;

            knownMaps++;
            var key = GetEntityKey(item);
            ApplyCachedTooltipProperties(key, item);
            var score = _scorer.Score(item, Settings);
            if (!score.HasMatch)
            {
                if (Settings.LogScannedMapSamples.Value && sampleLogLines.Count < 12)
                    sampleLogLines.Add(DescribeMapSample(item, "no match"));
                continue;
            }

            var cellKey = GetCellKey(item.Rect);
            if (IsSuppressedAtCell(key, cellKey))
                continue;

            candidates.Add(new ScoredMapCandidate(key, cellKey, new ScoredVisibleMap(item, score)));

            if (Settings.LogMatchedMaps.Value && matchedLogLines.Count < 20)
                matchedLogLines.Add($"{item.DisplayName}: affixes={score.ExplicitAffixCount}, {FormatImportantStats(score)}");
        }

        foreach (var group in candidates.GroupBy(x => x.CellKey, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group
                .OrderByDescending(x => MapPriority(x.Scored.Score))
                .ThenByDescending(x => Area(x.Scored.Item.Rect))
                .ThenByDescending(x => x.Key)
                .ToList();

            var chosen = ordered[0];
            current[chosen.Key] = chosen.Scored;

            foreach (var duplicate in ordered.Skip(1))
                _suppressedEntityCells[duplicate.Key] = duplicate.CellKey;
        }

        if (_suppressedEntityCells.Count > 2000)
            _suppressedEntityCells.Clear();

        _visibleMaps.Clear();
        foreach (var pair in current)
            _visibleMaps[pair.Key] = pair.Value;

        _lastVisibleItems = items.Count;
        _lastKnownMaps = knownMaps;
        _lastMatchedMaps = current.Count;
        MaybeLogMatchedMaps(matchedLogLines, current.Count);
        MaybeLogMapSamples(sampleLogLines);
        FinishPerformanceSample(stopwatch, items.Count, _visibleMaps.Count);
    }

    private MapItemSnapshot? ReadHoveredMap(out RectangleF? tooltipRect)
    {
        tooltipRect = null;
        try
        {
            var hovered = _itemReader?.ReadHoveredItem();
            if (hovered == null)
                return null;

            if (TryGetTooltipRect(hovered, out var hoverTooltip))
                tooltipRect = hoverTooltip;

            _lastHoveredMap = hovered;
            return hovered;
        }
        catch
        {
            return null;
        }
    }

    private void MaybeCacheHoveredProperties(MapItemSnapshot? hoveredItem)
    {
        if (hoveredItem == null)
            return;

        var key = GetEntityKey(hoveredItem);
        if (hoveredItem.TooltipProperties.Count > 0)
        {
            _tooltipPropertyCache[key] = hoveredItem.TooltipProperties.ToList();
            if (_tooltipPropertyCache.Count > 1000)
                _tooltipPropertyCache.Clear();
            return;
        }

        ApplyCachedTooltipProperties(key, hoveredItem);
    }

    private void MaybeAddHoveredMapMatch(MapItemSnapshot? hoveredItem)
    {
        if (hoveredItem == null || _scorer == null || !IsUsableRect(hoveredItem.Rect) || !IsLiveVisibleSnapshot(hoveredItem))
            return;

        var key = GetEntityKey(hoveredItem);
        ApplyCachedTooltipProperties(key, hoveredItem);
        var score = _scorer.Score(hoveredItem, Settings);
        if (score.HasMatch)
            _visibleMaps[key] = new ScoredVisibleMap(hoveredItem, score);
    }

    private MapScore? TryGetHoveredMapScore(MapItemSnapshot? hoveredItem)
    {
        if (hoveredItem == null || _scorer == null)
            return null;

        var key = GetEntityKey(hoveredItem);
        if (_visibleMaps.TryGetValue(key, out var scored) && IsSameItemSnapshot(scored.Item, hoveredItem))
            return scored.Score;

        ApplyCachedTooltipProperties(key, hoveredItem);
        var score = _scorer.Score(hoveredItem, Settings);
        return score.HasAnyRuleMatch ? score : null;
    }

    private void ApplyCachedTooltipProperties(long key, MapItemSnapshot item)
    {
        if (item.TooltipProperties.Count > 0)
            return;

        if (_tooltipPropertyCache.TryGetValue(key, out var properties))
            item.TooltipProperties = properties.ToList();
    }

    private void DumpLastHoveredMapDebug()
    {
        var item = _lastHoveredMap;
        if (item == null)
        {
            DebugWindow.LogMsg("[MapModHelper debug] No cached hovered map. Hover a waystone once, then click this button.", 8);
            return;
        }

        var key = GetEntityKey(item);
        ApplyCachedTooltipProperties(key, item);
        var score = _scorer?.Score(item, Settings) ?? MapScore.None;

        var builder = new StringBuilder();
        builder.AppendLine($"[MapModHelper debug] {item.DisplayName} source={item.Source} key={key}");
        builder.AppendLine($"base='{item.BaseName}' class='{item.ClassName}' path='{item.Path}' rect={item.Rect}");
        builder.AppendLine($"score affixes={score.ExplicitAffixCount} target={score.HasTargetAffixCount} important={score.ImportantAffixCount} {FormatImportantStats(score)}");
        builder.AppendLine($"game data source='{_mapStatData?.SourcePath ?? "not loaded"}' trackedMods={_mapStatData?.LoadedModCount ?? 0}");
        builder.AppendLine("generated properties from mod stats:");
        if (item.GeneratedProperties.Count == 0)
            builder.AppendLine("  none");
        else
            foreach (var property in item.GeneratedProperties)
                builder.AppendLine($"  {property.Name} = {property.Value} ({property.StatId})");

        builder.AppendLine("tooltip properties:");
        if (item.TooltipProperties.Count == 0)
            builder.AppendLine("  none");
        else
            foreach (var property in item.TooltipProperties)
                builder.AppendLine($"  {property.Name} = {property.Value:0.##} :: {property.TextNoTags}");

        builder.AppendLine("mod lines:");
        foreach (var line in item.ModLines.Take(30))
            builder.AppendLine("  " + line);
        if (item.ModLines.Count > 30)
            builder.AppendLine($"  ... {item.ModLines.Count - 30} more");

        builder.AppendLine("all mods:");
        foreach (var mod in item.AllMods.Take(20))
            builder.AppendLine($"  name='{mod.Name}' display='{mod.DisplayName}' raw='{mod.RawName}' values=[{string.Join(",", mod.Values)}] translation='{mod.Translation}'");
        if (item.AllMods.Count > 20)
            builder.AppendLine($"  ... {item.AllMods.Count - 20} more");

        foreach (var chunk in ChunkLog(builder.ToString(), 900))
            DebugWindow.LogMsg(chunk, 8);
    }

    private void DumpLastHoveredMapRawComponents()
    {
        var item = _lastHoveredMap;
        if (item?.Entity == null)
        {
            DebugWindow.LogMsg("[MapModHelper raw] No cached hovered map. Hover a waystone once, then click this button.", 8);
            return;
        }

        try
        {
            var dump = BuildRawEntityDump(item);
            var debugDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins", "Source", "MapModHelper", "debug");
            Directory.CreateDirectory(debugDirectory);

            var fileName = $"map-raw-components-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            var filePath = Path.Combine(debugDirectory, fileName);
            File.WriteAllText(filePath, dump);

            DebugWindow.LogMsg("[MapModHelper raw] Wrote raw component dump: " + filePath, 10);
            var interesting = ExtractInterestingRawLines(dump).Take(20).ToList();
            if (interesting.Count > 0)
                DebugWindow.LogMsg("[MapModHelper raw interesting] " + string.Join(" || ", interesting), 10);
        }
        catch (Exception ex)
        {
            DebugWindow.LogMsg("[MapModHelper raw] Failed to write raw component dump: " + ex.Message, 10);
        }
    }

    private static string BuildRawEntityDump(MapItemSnapshot item)
    {
        var builder = new StringBuilder(128 * 1024);
        var entity = item.Entity!;

        builder.AppendLine("MapModHelper raw component dump");
        builder.AppendLine($"Created: {DateTime.Now:O}");
        builder.AppendLine($"Display: {item.DisplayName}");
        builder.AppendLine($"Base: {item.BaseName}");
        builder.AppendLine($"Class: {item.ClassName}");
        builder.AppendLine($"Path: {item.Path}");
        builder.AppendLine($"Entity address: {SafeGetAddress(entity)}");
        builder.AppendLine($"Rect: {item.Rect}");
        builder.AppendLine();

        builder.AppendLine("Generated properties from game data currently known:");
        if (item.GeneratedProperties.Count == 0)
            builder.AppendLine("  none");
        else
            foreach (var property in item.GeneratedProperties)
                builder.AppendLine($"  {property.Name} = {property.Value} ({property.StatId})");
        builder.AppendLine();

        builder.AppendLine("Parsed tooltip properties currently known:");
        if (item.TooltipProperties.Count == 0)
            builder.AppendLine("  none");
        else
            foreach (var property in item.TooltipProperties)
                builder.AppendLine($"  {property.Name} = {property.Value:0.##} :: {property.TextNoTags}");
        builder.AppendLine();

        builder.AppendLine("Entity scalar properties:");
        AppendObjectMembers(builder, entity, 1, 1, new HashSet<object>(ReferenceEqualityComparer.Instance));
        builder.AppendLine();

        var components = ReadEntityComponents(entity).ToList();
        builder.AppendLine($"Components found: {components.Count}");
        foreach (var (type, component) in components.OrderBy(x => x.Type.FullName, StringComparer.OrdinalIgnoreCase))
        {
            builder.AppendLine();
            builder.AppendLine("============================================================");
            builder.AppendLine("Component: " + type.FullName);
            AppendObjectMembers(builder, component, 1, 5, new HashSet<object>(ReferenceEqualityComparer.Instance));
        }

        return builder.ToString();
    }

    private static IEnumerable<(Type Type, object Component)> ReadEntityComponents(Entity entity)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in GetKnownComponentTypes())
        {
            if (!seen.Add(type.FullName ?? type.Name))
                continue;

            var component = TryReadComponent(entity, type);
            if (component != null)
                yield return (type, component);
        }
    }

    private static IEnumerable<Type> GetKnownComponentTypes()
    {
        var assemblies = new[] { typeof(Mods).Assembly, typeof(Entity).Assembly }
            .Where(assembly => assembly != null)
            .Distinct();

        foreach (var assembly in assemblies)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(type => type != null).Cast<Type>().ToArray();
            }
            catch
            {
                continue;
            }

            foreach (var type in types)
            {
                if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
                    continue;
                if (type.Namespace?.Contains(".Components", StringComparison.OrdinalIgnoreCase) != true)
                    continue;

                yield return type;
            }
        }
    }

    private static object? TryReadComponent(Entity entity, Type componentType)
    {
        foreach (var method in typeof(Entity).GetMethods(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!method.IsGenericMethodDefinition || method.Name != "GetComponent" || method.GetParameters().Length != 0)
                continue;

            try
            {
                return method.MakeGenericMethod(componentType).Invoke(entity, null);
            }
            catch { }
        }

        foreach (var method in typeof(Entity).GetMethods(BindingFlags.Instance | BindingFlags.Public))
        {
            var parameters = method.GetParameters();
            if (!method.IsGenericMethodDefinition || method.Name != "TryGetComponent" || parameters.Length != 1 || !parameters[0].ParameterType.IsByRef)
                continue;

            try
            {
                var args = new object?[] { null };
                var success = method.MakeGenericMethod(componentType).Invoke(entity, args) as bool?;
                if (success == true)
                    return args[0];
            }
            catch { }
        }

        return null;
    }

    private static void AppendObjectMembers(StringBuilder builder, object? value, int depth, int maxDepth, HashSet<object> seen)
    {
        if (value == null)
        {
            AppendIndented(builder, depth, "null");
            return;
        }

        if (IsSimpleValue(value))
        {
            AppendIndented(builder, depth, FormatSimpleValue(value));
            return;
        }

        if (!seen.Add(value))
        {
            AppendIndented(builder, depth, "<cycle>");
            return;
        }

        if (depth > maxDepth)
        {
            AppendIndented(builder, depth, "<max depth>");
            return;
        }

        var type = value.GetType();
        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(property => !IsNoisyMember(property.Name))
            .GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
            .Take(160);

        foreach (var property in properties)
        {
            if (property.GetIndexParameters().Length != 0)
                continue;

            object? propertyValue;
            try
            {
                propertyValue = property.GetValue(value);
            }
            catch (Exception ex)
            {
                AppendIndented(builder, depth, $"{MemberVisibility(property)} property {property.Name}: <error {ex.GetType().Name}>");
                continue;
            }

            AppendNamedValue(builder, $"{MemberVisibility(property)} property {property.Name}", propertyValue, depth, maxDepth, seen);
        }

        var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => !IsNoisyMember(field.Name))
            .GroupBy(field => field.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(field => field.Name, StringComparer.OrdinalIgnoreCase)
            .Take(160);

        foreach (var field in fields)
        {
            object? fieldValue;
            try
            {
                fieldValue = field.GetValue(value);
            }
            catch (Exception ex)
            {
                AppendIndented(builder, depth, $"{MemberVisibility(field)} field {field.Name}: <error {ex.GetType().Name}>");
                continue;
            }

            AppendNamedValue(builder, $"{MemberVisibility(field)} field {field.Name}", fieldValue, depth, maxDepth, seen);
        }
    }

    private static void AppendNamedValue(StringBuilder builder, string name, object? value, int depth, int maxDepth, HashSet<object> seen)
    {
        if (value == null || IsSimpleValue(value))
        {
            AppendIndented(builder, depth, $"{name}: {FormatSimpleValue(value)}");
            return;
        }

        if (value is IEnumerable enumerable and not string)
        {
            AppendIndented(builder, depth, $"{name}: {value.GetType().Name}");
            var count = 0;
            foreach (var entry in enumerable)
            {
                if (count >= 20)
                {
                    AppendIndented(builder, depth + 1, "... truncated");
                    break;
                }

                if (entry == null || IsSimpleValue(entry))
                    AppendIndented(builder, depth + 1, $"[{count}] {FormatSimpleValue(entry)}");
                else if (TryFormatDictionaryEntry(entry, out var formatted))
                    AppendIndented(builder, depth + 1, $"[{count}] {formatted}");
                else
                {
                    AppendIndented(builder, depth + 1, $"[{count}] {entry.GetType().Name}");
                    AppendObjectMembers(builder, entry, depth + 2, maxDepth, seen);
                }

                count++;
            }

            if (count == 0)
                AppendIndented(builder, depth + 1, "<empty>");
            return;
        }

        AppendIndented(builder, depth, $"{name}: {value.GetType().Name}");
        AppendObjectMembers(builder, value, depth + 1, maxDepth, seen);
    }

    private static bool TryFormatDictionaryEntry(object entry, out string formatted)
    {
        formatted = string.Empty;
        var type = entry.GetType();
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(KeyValuePair<,>))
            return false;

        try
        {
            var key = type.GetProperty("Key")?.GetValue(entry);
            var value = type.GetProperty("Value")?.GetValue(entry);
            formatted = $"Key={FormatSimpleValue(key)} Value={FormatSimpleValue(value)}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsNoisyMember(string name)
        => name is "M" or "<M>k__BackingField" or "Owner" or "<Owner>k__BackingField" or "Process";

    private static string MemberVisibility(PropertyInfo property)
    {
        var accessor = property.GetMethod ?? property.SetMethod;
        return accessor?.IsPublic == true ? "public" : "nonpublic";
    }

    private static string MemberVisibility(FieldInfo field)
        => field.IsPublic ? "public" : "nonpublic";

    private static IEnumerable<string> ExtractInterestingRawLines(string dump)
    {
        string[] needles =
        [
            "rarity",
            "effectiveness",
            "pack",
            "waystone",
            "map",
            "monster",
            "quantity"
        ];

        foreach (var line in dump.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            if (needles.Any(needle => trimmed.Contains(needle, StringComparison.OrdinalIgnoreCase)))
                yield return trimmed.Length > 180 ? trimmed[..180] + "..." : trimmed;
        }
    }

    private static void AppendIndented(StringBuilder builder, int depth, string line)
        => builder.Append(' ', depth * 2).AppendLine(line);

    private static bool IsSimpleValue(object value)
    {
        var type = value.GetType();
        return type.IsPrimitive
               || type.IsEnum
               || value is string
               || value is decimal
               || value is DateTime
               || value is Guid
               || value is IntPtr
               || value is UIntPtr;
    }

    private static string FormatSimpleValue(object? value)
    {
        if (value == null)
            return "null";

        var text = value.ToString() ?? string.Empty;
        text = text.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length > 240 ? text[..240] + "..." : text;
    }

    private static long SafeGetAddress(object value)
    {
        try
        {
            var property = value.GetType().GetProperty("Address", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var raw = property?.GetValue(value);
            if (raw is long longValue)
                return longValue;
            if (raw is int intValue)
                return intValue;
            if (raw != null && long.TryParse(raw.ToString(), out var parsed))
                return parsed;
        }
        catch { }

        return 0;
    }

    private void DrawHoverRuleBreakdownPanel(MapItemSnapshot item, MapScore score, RectangleF? tooltipRect)
    {
        var lines = BuildHoverRuleBreakdownLines(item, score);
        if (lines.Count == 0)
            return;

        var lineHeight = ImGui.GetTextLineHeight();
        var width = Math.Clamp(lines.Max(MeasureLineWidth) + 16f, 250f, 560f);
        var height = lines.Count * lineHeight + 12f;
        var box = PickHoverPanelRect(item.Rect, tooltipRect, width, height);

        Graphics.DrawBox(box, Color.FromArgb(225, 0, 0, 0));
        Graphics.DrawFrame(box, Color.FromArgb(180, 180, 180, 180), 1);

        for (var i = 0; i < lines.Count; i++)
            DrawPanelLine(lines[i], new Vector2(box.X + 8f, box.Y + 6f + i * lineHeight));
    }

    private List<PanelLine> BuildHoverRuleBreakdownLines(MapItemSnapshot item, MapScore score)
    {
        var lines = new List<PanelLine>();
        AddPanelLine(lines, Line(Segment("MAP MOD HELPER", Color.Gold), Segment(" rule matches", MutedTextColor())));
        AddPanelLine(lines, Line(Segment(item.DisplayName, Color.White)));

        if (score.HasTargetAffixCount)
            AddPanelLine(lines, Line(Segment("Affixes: ", MutedTextColor()), Segment($"{score.ExplicitAffixCount}/{Settings.TargetAffixCount.Value}", Settings.AffixCountBadgeColor.Value)));

        if (score.ImportantStats.Count > 0)
        {
            AddPanelLine(lines, Line(Segment("Map stats", HeaderTextColor())));
            foreach (var stat in score.ImportantStats)
            {
                var color = GetGeneratedStatColor(stat.StatId);
                AddPanelLine(lines, Line(Segment($"  {stat.BadgeLabel}{stat.Value} {stat.Name}", color)));
            }
        }

        var groupMatches = score.TrackedAffixGroupMatches.Count > 0
            ? score.TrackedAffixGroupMatches
            : score.AffixGroupMatches;
        if (groupMatches.Count > 0)
        {
            AddPanelLine(lines, Line(Segment("Affix groups", HeaderTextColor())));
            foreach (var group in groupMatches)
            {
                AddPanelLine(lines, Line(Segment($"  {group.Name} {group.BadgeLabel}", group.Color)));
                foreach (var affixLabel in group.MatchedAffixLabels.Take(4))
                    AddPanelLine(lines, Line(Segment($"    + {affixLabel}", group.Color)));
                if (group.MatchedAffixLabels.Count > 4)
                    AddPanelLine(lines, Line(Segment($"    + {group.MatchedAffixLabels.Count - 4} more", group.Color)));
            }
        }

        if (score.BorderRuleMatches.Count > 0)
        {
            AddPanelLine(lines, Line(Segment("Border rules", HeaderTextColor())));
            foreach (var rule in score.BorderRuleMatches)
            {
                AddPanelLine(lines, Line(Segment($"  {rule.Name} {rule.MatchedConditions}/{rule.SelectedConditions}", rule.Color)));
                foreach (var condition in rule.MatchedConditionLabels.Take(5))
                    AddPanelLine(lines, Line(Segment($"    + {condition.Label}", condition.Color)));
                if (rule.MatchedConditionLabels.Count > 5)
                    AddPanelLine(lines, Line(Segment($"    + {rule.MatchedConditionLabels.Count - 5} more", rule.Color)));
            }
        }

        return lines;
    }

    private static void AddPanelLine(List<PanelLine> lines, PanelLine line)
    {
        if (lines.Count < MaxHoverPanelLines)
        {
            lines.Add(line);
            return;
        }

        var more = Line(Segment("... more matches", MutedTextColor()));
        if (lines.Count > 0 && lines[^1].Segments.Count == 1 && lines[^1].Segments[0].Text == "... more matches")
            return;

        lines[^1] = more;
    }

    private void DrawPanelLine(PanelLine line, Vector2 position)
    {
        var x = position.X;
        foreach (var segment in line.Segments)
        {
            if (string.IsNullOrEmpty(segment.Text))
                continue;

            Graphics.DrawText(segment.Text, new Vector2(x, position.Y), segment.Color);
            x += ImGui.CalcTextSize(segment.Text).X;
        }
    }

    private static float MeasureLineWidth(PanelLine line)
        => line.Segments.Sum(segment => ImGui.CalcTextSize(segment.Text).X);

    private RectangleF PickHoverPanelRect(RectangleF itemRect, RectangleF? tooltipRect, float width, float height)
    {
        var display = ImGui.GetIO().DisplaySize;
        var anchor = tooltipRect ?? itemRect;
        const float pad = 10f;

        if (tooltipRect.HasValue)
        {
            var aboveTooltip = ClampToDisplay(new RectangleF(tooltipRect.Value.X, tooltipRect.Value.Y - height - pad, width, height));
            if (!Intersects(aboveTooltip, tooltipRect.Value))
                return aboveTooltip;

            var belowTooltip = ClampToDisplay(new RectangleF(tooltipRect.Value.X, tooltipRect.Value.Bottom + pad, width, height));
            if (!Intersects(belowTooltip, tooltipRect.Value))
                return belowTooltip;
        }

        var candidates = new[]
        {
            new RectangleF(anchor.X, anchor.Y - height - pad, width, height),
            new RectangleF(anchor.X, anchor.Bottom + pad, width, height),
            new RectangleF(anchor.Right + pad, anchor.Y, width, height),
            new RectangleF(anchor.X - width - pad, anchor.Y, width, height),
            new RectangleF(8f, 8f, width, height),
            new RectangleF(display.X - width - 8f, 8f, width, height),
            new RectangleF(8f, display.Y - height - 8f, width, height),
            new RectangleF(display.X - width - 8f, display.Y - height - 8f, width, height)
        };

        foreach (var raw in candidates)
        {
            var candidate = ClampToDisplay(raw);
            if (tooltipRect.HasValue && Intersects(candidate, tooltipRect.Value))
                continue;
            if (Intersects(candidate, itemRect))
                continue;
            return candidate;
        }

        foreach (var raw in candidates)
        {
            var candidate = ClampToDisplay(raw);
            if (!tooltipRect.HasValue || !Intersects(candidate, tooltipRect.Value))
                return candidate;
        }

        return ClampToDisplay(candidates[4]);
    }

    private static RectangleF ClampToDisplay(RectangleF rect)
    {
        var display = ImGui.GetIO().DisplaySize;
        var x = Math.Clamp(rect.X, 0f, Math.Max(0f, display.X - rect.Width));
        var y = Math.Clamp(rect.Y, 0f, Math.Max(0f, display.Y - rect.Height));
        return new RectangleF(x, y, rect.Width, rect.Height);
    }

    private static PanelLine Line(params TextSegment[] segments)
        => new(segments);

    private static TextSegment Segment(string text, Color color)
        => new(text, color);

    private static Color HeaderTextColor()
        => Color.FromArgb(230, 210, 220, 225);

    private static Color MutedTextColor()
        => Color.FromArgb(220, 170, 180, 190);

    private void DrawBadges(RectangleF rect, MapScore score)
    {
        var lineHeight = Math.Max(14f, 14f * Settings.BadgeScale.Value);
        var leftY = rect.Top + 2f;
        var occupied = new List<RectangleF>();

        if (score.HasAffixCountBadge)
        {
            occupied.Add(DrawBadge(new Vector2(rect.Left + 2f, rect.Top + 2f), score.ExplicitAffixCount.ToString(), Settings.AffixCountBadgeColor.Value, Settings.AffixCountBadgeColor.Value));
            leftY += lineHeight + 2f;
        }

        if (Settings.ShowAffixGroupBadges.Value)
            DrawTextGroupBadges(rect, score.AffixGroupMatches, occupied, ref leftY, lineHeight);

        var y = rect.Top + 2f;
        foreach (var stat in score.ImportantStats)
        {
            var label = $"{stat.BadgeLabel}{stat.Value}";
            var size = GetBadgeSize(label);
            var position = FindRightBadgePosition(rect, size, y, occupied);
            var color = GetGeneratedStatColor(stat.StatId);
            var badge = DrawBadge(position, label, color, color);
            occupied.Add(badge);
            y = Math.Max(y + lineHeight + 2f, badge.Bottom + 2f);
        }
    }

    private void DrawTextGroupBadges(RectangleF itemRect, IReadOnlyList<MapAffixGroupMatch> matches, List<RectangleF> occupied, ref float leftY, float lineHeight)
    {
        foreach (var groupMatch in matches)
        {
            var label = groupMatch.BadgeLabel;
            var size = GetBadgeSize(label);
            var position = FindLeftBadgePosition(itemRect, size, leftY, occupied);
            occupied.Add(DrawBadge(position, label, groupMatch.Color, groupMatch.Color));
            leftY = Math.Max(leftY + lineHeight + 2f, position.Y + size.Y + 2f);
        }
    }

    private Vector2 FindLeftBadgePosition(RectangleF itemRect, Vector2 size, float y, IReadOnlyList<RectangleF> occupied)
    {
        var position = new Vector2(itemRect.Left + 2f, y);
        var attempts = 0;
        while (attempts++ < 16)
        {
            var candidate = new RectangleF(position.X, position.Y, size.X, size.Y);
            if (!occupied.Any(rect => Intersects(candidate, rect)))
                return position;

            position.Y += size.Y + 2f;
        }

        return position;
    }

    private Vector2 FindRightBadgePosition(RectangleF itemRect, Vector2 size, float y, IReadOnlyList<RectangleF> occupied)
    {
        var position = new Vector2(itemRect.Right - size.X - 2f, y);
        var attempts = 0;
        while (attempts++ < 16)
        {
            var candidate = new RectangleF(position.X, position.Y, size.X, size.Y);
            if (!occupied.Any(rect => Intersects(candidate, rect)))
                return position;

            position.Y += size.Y + 2f;
        }

        return position;
    }

    private RectangleF DrawBadge(Vector2 position, string label, Color frameColor, Color textColor)
    {
        var size = GetBadgeSize(label);
        var width = size.X;
        var height = size.Y;
        var badge = new RectangleF(position.X, position.Y, width, height);

        Graphics.DrawBox(badge, Settings.BadgeBackgroundColor.Value);
        Graphics.DrawFrame(badge, frameColor, 1);
        Graphics.DrawText(label, new Vector2(position.X + 4f, position.Y + 1f), textColor);
        return badge;
    }

    private Vector2 GetBadgeSize(string label)
    {
        var textSize = ImGui.CalcTextSize(label) * Settings.BadgeScale.Value;
        return new Vector2(Math.Max(18f, textSize.X + 8f), Math.Max(15f, textSize.Y + 3f));
    }

    private void DrawBorderHighlight(RectangleF rect, Color color, int thickness)
    {
        var scale = thickness - 1;
        var innerX = (int)rect.X + 1 + (int)(0.5 * scale);
        var innerY = (int)rect.Y + 1 + (int)(0.5 * scale);
        var innerWidth = (int)rect.Width - 1 - scale;
        var innerHeight = (int)rect.Height - 1 - scale;
        var scaledFrame = new RectangleF(innerX, innerY, innerWidth, innerHeight);
        Graphics.DrawFrame(scaledFrame, color, thickness);
    }

    private Color GetGeneratedStatColor(string statId)
    {
        if (string.Equals(statId, MapStatData.MonsterEffectivenessStat, StringComparison.OrdinalIgnoreCase))
            return Settings.MonsterEffectivenessColor.Value;
        if (string.Equals(statId, MapStatData.ItemRarityStat, StringComparison.OrdinalIgnoreCase))
            return Settings.ItemRarityColor.Value;
        if (string.Equals(statId, MapStatData.PackSizeStat, StringComparison.OrdinalIgnoreCase))
            return Settings.MonsterPackSizeColor.Value;
        if (string.Equals(statId, MapStatData.MonsterRarityStat, StringComparison.OrdinalIgnoreCase))
            return Settings.MonsterRarityColor.Value;
        if (string.Equals(statId, MapStatData.WaystoneDropChanceStat, StringComparison.OrdinalIgnoreCase))
            return Settings.WaystoneDropChanceColor.Value;

        return Settings.BadgeTextColor.Value;
    }

    private int GetBorderThickness()
        => Math.Max(1, Settings.BorderThickness.Value);

    private static float MapPriority(MapScore score)
    {
        return score.BorderRuleMatches.Count * 200f
               + score.ImportantAffixCount * 100f
               + score.AffixGroupMatches.Count * 50f
               + (score.HasAffixCountBadge ? 10f : 0f);
    }

    private static string FormatImportantStats(MapScore score)
    {
        var parts = new List<string>();
        if (score.ImportantStats.Count > 0)
            parts.Add("stats=" + string.Join(", ", score.ImportantStats.Select(stat => $"{stat.BadgeLabel}={stat.Value}")));

        if (score.AffixGroupMatches.Count > 0)
            parts.Add("groups=" + string.Join(", ", score.AffixGroupMatches.Select(match => $"{match.Name}:{match.BadgeLabel}")));

        if (score.BorderRuleMatches.Count > 0)
            parts.Add("borders=" + string.Join(", ", score.BorderRuleMatches.Select(match => $"{match.Name}:{match.MatchedConditions}/{match.SelectedConditions}")));

        return parts.Count == 0 ? "stats=none groups=none" : string.Join("; ", parts);
    }

    private string GetNextAffixGroupName()
    {
        var used = Settings.AffixGroups
            .Select(group => group.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < 1000; i++)
        {
            var name = $"Group {i}";
            if (!used.Contains(name))
                return name;
        }

        return "New Group";
    }

    private string GetNextBorderRuleName()
    {
        var used = Settings.BorderRules
            .Select(rule => rule.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < 1000; i++)
        {
            var name = $"Border Rule {i}";
            if (!used.Contains(name))
                return name;
        }

        return "New Border Rule";
    }

    private static Color DefaultGroupColor(int index)
    {
        Color[] colors =
        [
            Color.DeepSkyBlue,
            Color.LimeGreen,
            Color.Gold,
            Color.OrangeRed,
            Color.MediumOrchid,
            Color.White,
            Color.HotPink,
            Color.Teal
        ];

        return colors[Math.Abs(index) % colors.Length];
    }

    private void MaybeLogMatchedMaps(IReadOnlyList<string> lines, int total)
    {
        if (!Settings.LogMatchedMaps.Value || lines.Count == 0)
            return;

        var now = Environment.TickCount64;
        if (now - _lastMatchedLogMs < 3000)
            return;

        _lastMatchedLogMs = now;
        var suffix = total > lines.Count ? $" ... {total - lines.Count} more" : string.Empty;
        DebugWindow.LogMsg("[MapModHelper matches] " + string.Join(" || ", lines) + suffix, 5);
    }

    private void MaybeLogMapSamples(IReadOnlyList<string> lines)
    {
        if (!Settings.LogScannedMapSamples.Value || lines.Count == 0)
            return;

        var now = Environment.TickCount64;
        if (now - _lastSampleLogMs < 3000)
            return;

        _lastSampleLogMs = now;
        DebugWindow.LogMsg("[MapModHelper samples] " + string.Join(" || ", lines), 5);
    }

    private void FinishPerformanceSample(Stopwatch? stopwatch, int visibleItems, int matchedMaps)
    {
        if (stopwatch == null)
            return;

        stopwatch.Stop();
        _lastPerformanceSummary = $"Last scan {stopwatch.Elapsed.TotalMilliseconds:F2} ms, visible items {visibleItems}, matched maps {matchedMaps}.";

        var now = Environment.TickCount64;
        if (now - _lastPerformanceLogMs < 2000)
            return;

        _lastPerformanceLogMs = now;
        DebugWindow.LogMsg("[MapModHelper perf] " + _lastPerformanceSummary, 3);
    }

    private void LogDiagnostic(string context, Exception ex)
    {
        if (!Settings.LogScanExceptions.Value)
            return;

        var now = Environment.TickCount64;
        if (now - _lastDiagnosticLogMs < 1000)
        {
            _suppressedDiagnosticCount++;
            return;
        }

        var suppressed = _suppressedDiagnosticCount > 0 ? $" suppressed={_suppressedDiagnosticCount}" : string.Empty;
        _suppressedDiagnosticCount = 0;
        _lastDiagnosticLogMs = now;
        _lastDiagnosticSummary = $"Last diagnostic: {context}: {ex.GetType().Name}: {ex.Message}";
        DebugWindow.LogMsg($"[MapModHelper diagnostic] {context}: {ex.GetType().Name}: {ex.Message}{suppressed}", 8);
    }

    private static string DescribeMapSample(MapItemSnapshot item, string status)
    {
        var mods = item.ModLines.Count == 0 ? "mods=none" : "mods=" + string.Join(" | ", item.ModLines.Take(8));
        var generated = item.GeneratedProperties.Count == 0
            ? "generated=none"
            : "generated=" + string.Join(" | ", item.GeneratedProperties.Select(property => $"{property.Name}:{property.Value}"));
        return $"{status}: display='{item.DisplayName}' base='{item.BaseName}' class='{item.ClassName}' path='{item.Path}' affixes={item.ExplicitAffixCount} {generated} {mods}";
    }

    private void ClearRuntimeState()
    {
        ClearVisibleScanState();
        _suppressedEntityCells.Clear();
        _tooltipPropertyCache.Clear();
        _lastHoveredMap = null;
        _lastContextHash = 0;
        _lastVisibleItems = 0;
        _lastKnownMaps = 0;
        _lastMatchedMaps = 0;
        _lastDiagnosticSummary = string.Empty;
    }

    private void ClearVisibleScanState()
    {
        _visibleMaps.Clear();
        _tooltipPropertyCache.Clear();
        _itemReader?.ClearCache();
        _lastScanMs = 0;
    }

    private bool AnySupportedWindowVisible()
    {
        var ui = GameController.IngameState.IngameUi;
        return (ui.InventoryPanel?.IsVisible ?? false)
               || (ui.StashElement?.IsVisible ?? false)
               || (ui.GuildStashElement?.IsVisible ?? false);
    }

    private bool IsSuppressedAtCell(long key, string cellKey)
    {
        if (!_suppressedEntityCells.TryGetValue(key, out var suppressedCell))
            return false;

        if (string.Equals(suppressedCell, cellKey, StringComparison.OrdinalIgnoreCase))
            return true;

        _suppressedEntityCells.Remove(key);
        return false;
    }

    private static bool IsUsableRect(RectangleF rect)
    {
        return rect.Width > 4 && rect.Height > 4 && rect.Left >= -10000 && rect.Top >= -10000;
    }

    private static bool IsLiveVisibleSnapshot(MapItemSnapshot item)
    {
        if (item.Element == null || item.Entity == null)
            return false;
        if (SafeFlag(item.Element, "IsVisible") == false)
            return false;

        try
        {
            var liveItem = item.Element.AsObject<NormalInventoryItem>();
            if (liveItem?.Item?.IsValid != true || liveItem.Item.Address == 0)
                return false;

            if (item.Entity.Address != 0 && liveItem.Item.Address != item.Entity.Address)
                return false;

            var liveRect = liveItem.GetClientRectCache;
            if (!IsUsableRect(liveRect))
                return false;

            var overlap = IntersectionArea(liveRect, item.Rect) / MathF.Max(1f, MathF.Min(Area(liveRect), Area(item.Rect)));
            return overlap >= 0.80f;
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldHideOverlay(MapItemSnapshot item, MapItemSnapshot? hoveredItem, RectangleF? tooltipRect)
    {
        if (hoveredItem != null && IsSameItemSnapshot(item, hoveredItem))
            return true;

        return tooltipRect.HasValue && Intersects(item.Rect, tooltipRect.Value);
    }

    private bool TryGetTooltipRect(MapItemSnapshot item, out RectangleF rect)
    {
        rect = default;
        var tooltip = TryGetElementProperty(item.Element, "Tooltip") ?? TryGetElementProperty(item.Element, "ToolTip");
        if (tooltip == null)
        {
            try
            {
                tooltip = GameController.IngameState.UIHoverElement.Tooltip;
            }
            catch
            {
                tooltip = null;
            }
        }

        if (tooltip == null)
            return false;

        try
        {
            if (SafeVisible(tooltip) == false)
                return false;

            rect = tooltip.GetClientRectCache;
            return rect.Width > 20f && rect.Height > 20f;
        }
        catch
        {
            return false;
        }
    }

    private static Element? TryGetElementProperty(object? obj, string propertyName)
    {
        if (obj == null)
            return null;

        try
        {
            var prop = obj.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (prop == null || prop.GetIndexParameters().Length != 0)
                return null;

            return prop.GetValue(obj) as Element;
        }
        catch
        {
            return null;
        }
    }

    private static bool SafeVisible(object? element)
        => SafeFlag(element, "IsVisible") == true;

    private static bool? SafeFlag(object? obj, string propertyName)
    {
        if (obj == null)
            return null;

        try
        {
            var prop = obj.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (prop?.PropertyType == typeof(bool))
                return (bool?)prop.GetValue(obj);
        }
        catch { }

        return null;
    }

    private static bool IsSameItemSnapshot(MapItemSnapshot first, MapItemSnapshot second)
    {
        if (first.Entity?.Address != 0 && first.Entity?.Address == second.Entity?.Address)
            return true;

        if (first.Element?.Address != 0 && first.Element?.Address == second.Element?.Address)
            return true;

        var intersection = IntersectionArea(first.Rect, second.Rect);
        if (intersection <= 0f)
            return false;

        var overlap = intersection / MathF.Max(1f, MathF.Min(Area(first.Rect), Area(second.Rect)));
        return overlap >= 0.70f;
    }

    private static bool Intersects(RectangleF a, RectangleF b)
        => a.X < b.Right && a.Right > b.X && a.Y < b.Bottom && a.Bottom > b.Y;

    private static float IntersectionArea(RectangleF a, RectangleF b)
    {
        var left = MathF.Max(a.X, b.X);
        var top = MathF.Max(a.Y, b.Y);
        var right = MathF.Min(a.Right, b.Right);
        var bottom = MathF.Min(a.Bottom, b.Bottom);
        if (right <= left || bottom <= top)
            return 0f;

        return (right - left) * (bottom - top);
    }

    private static float Area(RectangleF rect)
        => MathF.Max(0f, rect.Width) * MathF.Max(0f, rect.Height);

    private static string GetCellKey(RectangleF rect)
    {
        var x = Quantize(rect.X);
        var y = Quantize(rect.Y);
        var width = Quantize(rect.Width);
        var height = Quantize(rect.Height);
        return $"{x}:{y}:{width}:{height}";
    }

    private static int Quantize(float value)
        => (int)MathF.Round(value / 4f) * 4;

    private static IEnumerable<string> ChunkLog(string text, int maxLength)
    {
        for (var index = 0; index < text.Length; index += maxLength)
            yield return text.Substring(index, Math.Min(maxLength, text.Length - index));
    }

    private static long GetEntityKey(MapItemSnapshot item)
    {
        try
        {
            if (item.Entity?.Address != 0)
                return item.Entity!.Address;
        }
        catch { }

        try
        {
            if (item.Element?.Address != 0)
                return item.Element!.Address;
        }
        catch { }

        return item.GetHashCode();
    }

    private static void Checkbox(string label, ToggleNode node, string? helpText = null)
    {
        var value = node.Value;
        if (ImGui.Checkbox(label, ref value))
            node.Value = value;

        HelpMarker(helpText);
    }

    private static void SliderInt(string label, RangeNode<int> node, string? helpText = null)
    {
        var value = node.Value;
        if (ImGui.SliderInt(label, ref value, node.Min, node.Max))
            node.Value = value;

        HelpMarker(helpText);
    }

    private static void SliderFloat(string label, RangeNode<float> node, string? helpText = null)
    {
        var value = node.Value;
        if (ImGui.SliderFloat(label, ref value, node.Min, node.Max))
            node.Value = value;

        HelpMarker(helpText);
    }

    private static void HelpMarker(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    private static void SectionSpacing(float height = 6f)
    {
        ImGui.Dummy(new Vector2(0f, height));
    }

    private static bool DrawColorEdit(string label, Color color, Action<Color> setColor)
    {
        var vec = new Vector4(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
        if (!ImGui.ColorEdit4(label, ref vec))
            return false;

        var a = Math.Clamp((int)(vec.W * 255f), 0, 255);
        var r = Math.Clamp((int)(vec.X * 255f), 0, 255);
        var g = Math.Clamp((int)(vec.Y * 255f), 0, 255);
        var b = Math.Clamp((int)(vec.Z * 255f), 0, 255);
        setColor(Color.FromArgb(a, r, g, b));
        return true;
    }

}

internal sealed record ScoredVisibleMap(MapItemSnapshot Item, MapScore Score);

internal sealed record ScoredMapCandidate(long Key, string CellKey, ScoredVisibleMap Scored);
