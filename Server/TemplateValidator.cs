using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;

namespace RegretPill;

internal sealed class TemplateConflictException : Exception
{
    public TemplateConflictException(string message) : base(message) { }
}

internal static class TemplateValidator
{
    private const int MaxParentDepth = 32;

    private enum SlotKind { Slots, Chambers, Cartridges }

    private readonly record struct SlotMatch(Slot Slot, SlotKind Kind);

    private sealed class ValidationContext
    {
        public required IReadOnlyList<Item> Items { get; init; }
        public required Dictionary<string, Item> ById { get; init; }
        public required ILookup<string, Item> Children { get; init; }
        public required Func<MongoId, TemplateItem?> TemplateLookup { get; init; }
    }

    public static void Validate(IReadOnlyList<Item> items, IReadOnlySet<MongoId> restoredIds,
        Func<MongoId, TemplateItem?> templateLookup)
    {
        if (restoredIds.Count == 0) return;
        var byId = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var id = item.Id.ToString();
            if (!string.IsNullOrEmpty(id)) byId.TryAdd(id, item);
        }
        var ctx = new ValidationContext
        {
            Items = items,
            ById = byId,
            Children = items.ToLookup(i => i.ParentId ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            TemplateLookup = templateLookup
        };
        foreach (var item in items)
        {
            if (!restoredIds.Contains(item.Id)) continue;
            var itemTemplate = templateLookup(item.Template);
            ValidateScalars(item, itemTemplate);
            ValidateStructure(item, itemTemplate, ctx);
        }
    }

    private static void ValidateScalars(Item item, TemplateItem? template)
    {
        var props = template?.Properties;
        if (props == null || item.Upd == null) return;
        var upd = item.Upd;
        if (upd.StackObjectsCount is { } count && props.StackMaxSize is { } stackMax &&
            stackMax > 0 && count > stackMax)
            throw Conflict(item, $"StackObjectsCount {count} exceeds StackMaxSize {stackMax}");
        if (upd.Key?.NumberOfUsages is { } usages && props.MaximumNumberOfUsage is { } maxUsage &&
            maxUsage > 0 && usages > maxUsage)
            throw Conflict(item, $"Key.NumberOfUsages {usages} exceeds MaximumNumberOfUsage {maxUsage}");
        if (upd.MedKit?.HpResource is { } hp && props.MaxHpResource is { } maxHp &&
            maxHp > 0 && hp > maxHp)
            throw Conflict(item, $"MedKit.HpResource {hp} exceeds MaxHpResource {maxHp}");
        if (upd.FoodDrink?.HpPercent is { } percent && props.MaxResource is { } maxResource &&
            maxResource > 0 && percent > maxResource)
            throw Conflict(item, $"FoodDrink.HpPercent {percent} exceeds MaxResource {maxResource}");
        if (upd.CultistAmulet?.NumberOfUsages is { } amuletUses && props.MaxUsages is { } maxUsages &&
            maxUsages > 0 && amuletUses > maxUsages)
            throw Conflict(item, $"CultistAmulet.NumberOfUsages {amuletUses} exceeds MaxUsages {maxUsages}");
        if (upd.RepairKit?.Resource is { } repairResource && props.MaxRepairResource is { } maxRepairResource &&
            maxRepairResource > 0 && repairResource > maxRepairResource)
            throw Conflict(item,
                $"RepairKit.Resource {repairResource} exceeds MaxRepairResource {maxRepairResource}");
    }

    private static void ValidateStructure(Item item, TemplateItem? itemTemplate, ValidationContext ctx)
    {
        if (string.IsNullOrEmpty(item.ParentId)) return;
        if (!ctx.ById.TryGetValue(item.ParentId, out var parent)) return;
        var parentTemplate = ctx.TemplateLookup(parent.Template);
        if (parentTemplate == null)
            throw Conflict(item, $"parent template {parent.Template} is missing from current templates");
        var parentProps = parentTemplate.Properties;
        if (parentProps == null) return;
        var slotId = item.SlotId;
        if (string.IsNullOrEmpty(slotId))
            throw Conflict(item, $"empty SlotId under parent template {parent.Template}");
        var grid = parentProps.Grids?.FirstOrDefault(g => g != null &&
            string.Equals(g.Name, slotId, StringComparison.OrdinalIgnoreCase));
        if (grid != null)
        {
            ValidateGrid(item, itemTemplate, parent, grid, ctx);
            return;
        }
        if (FindSlotMatch(parentProps, slotId) is { } slot)
        {
            ValidateSlot(item, itemTemplate, parent, slot, ctx);
            return;
        }
        var stackSlot = parentProps.StackSlots?.FirstOrDefault(s => s != null &&
            string.Equals(s.Name, slotId, StringComparison.OrdinalIgnoreCase));
        if (stackSlot != null)
        {
            ValidateStackSlot(item, itemTemplate, parent, stackSlot, ctx);
            return;
        }
        if (HasCoordinates(TryParseLocation(item)) && parentProps.Grids?.Any() == true)
            throw Conflict(item,
                $"slot '{item.SlotId}' has grid coordinates but does not match any grid of parent template {parent.Template}");
        ValidateUnknownSlot(item, parent, parentTemplate, slotId);
    }

    private static SlotMatch? FindSlotMatch(TemplateItemProperties props, string slotId)
    {
        if (MatchSlot(props.Slots, slotId) is { } slot) return new SlotMatch(slot, SlotKind.Slots);
        if (MatchSlot(props.Chambers, slotId) is { } chamber) return new SlotMatch(chamber, SlotKind.Chambers);
        if (MatchSlot(props.Cartridges, slotId) is { } cartridge) return new SlotMatch(cartridge, SlotKind.Cartridges);
        return null;
    }

    private static Slot? MatchSlot(IEnumerable<Slot>? slots, string slotId)
    {
        if (slots == null) return null;
        foreach (var slot in slots)
        {
            if (slot == null) continue;
            if (string.Equals(slot.Name, slotId, StringComparison.OrdinalIgnoreCase)) return slot;
        }
        return null;
    }

    // A slot the parent's current template does not define would hold an item the game cannot show or reach.
    private static void ValidateUnknownSlot(Item item, Item parent, TemplateItem parentTemplate, string slotId)
    {
        if (IsQuestRaidRoot(parent, parentTemplate))
            throw Conflict(item,
                $"slot '{slotId}' does not match any grid of quest stash root template {parent.Template}");
        if (IsEquipmentRoot(parent, parentTemplate))
            throw Conflict(item,
                $"slot '{slotId}' is not defined on equipment root template {parent.Template}");
        if (string.Equals(parent.SlotId, Options.Pockets, StringComparison.OrdinalIgnoreCase))
            throw Conflict(item,
                $"slot '{slotId}' is not defined on pockets template {parent.Template}");
        throw Conflict(item,
            $"slot '{slotId}' does not exist on parent template {parent.Template}");
    }

    private static bool IsQuestRaidRoot(Item parent, TemplateItem? parentTemplate) =>
        parent.Template == ItemTpl.STASH_QUESTRAID || parentTemplate?.Id == ItemTpl.STASH_QUESTRAID;

    private static bool IsEquipmentRoot(Item parent, TemplateItem? parentTemplate) =>
        string.IsNullOrEmpty(parent.ParentId) ||
        parent.Template == ItemTpl.INVENTORY_DEFAULT ||
        parentTemplate?.Id == ItemTpl.INVENTORY_DEFAULT;

    private static void ValidateGrid(Item item, TemplateItem? itemTemplate, Item parent, Grid grid,
        ValidationContext ctx)
    {
        var location = TryParseLocation(item);
        if (location == null || !location.X.HasValue || !location.Y.HasValue)
            throw Conflict(item,
                $"item in grid '{GridName(grid)}' of parent template {parent.Template} requires a complete location");
        long x = location.X.Value;
        long y = location.Y.Value;
        if (x < 0 || y < 0)
            throw Conflict(item,
                $"negative grid coordinates ({x},{y}) in grid '{GridName(grid)}' of parent template {parent.Template}");
        var (width, height) = EffectiveSize(item, itemTemplate, ctx);
        if (location.IsVertical()) (width, height) = (height, width);
        var gridProps = grid.Properties;
        if (gridProps != null)
        {
            if (gridProps.CellsH is { } cellsH && cellsH > 0 && x + width > cellsH)
                throw Conflict(item,
                    $"item size {width}x{height} at ({x},{y}) exceeds grid '{GridName(grid)}' width {cellsH} of parent template {parent.Template}");
            if (gridProps.CellsV is { } cellsV && cellsV > 0 && y + height > cellsV)
                throw Conflict(item,
                    $"item size {width}x{height} at ({x},{y}) exceeds grid '{GridName(grid)}' height {cellsV} of parent template {parent.Template}");
        }
        foreach (var sibling in SiblingsInSlot(item, ctx))
        {
            if (ReferenceEquals(sibling, item) || sibling.Id == item.Id) continue;
            var siblingLocation = TryParseLocation(sibling);
            if (siblingLocation == null || !siblingLocation.X.HasValue || !siblingLocation.Y.HasValue) continue;
            var siblingTemplate = ctx.TemplateLookup(sibling.Template);
            if (siblingTemplate == null) continue;
            long sx = siblingLocation.X.Value;
            long sy = siblingLocation.Y.Value;
            var (sw, sh) = EffectiveSize(sibling, siblingTemplate, ctx);
            if (siblingLocation.IsVertical()) (sw, sh) = (sh, sw);
            if (x < sx + sw && sx < x + width && y < sy + sh && sy < y + height)
                throw Conflict(item,
                    $"overlaps item {sibling.Id} (template {sibling.Template}) in grid '{GridName(grid)}' of parent template {parent.Template}");
        }
        ValidateGridFilters(item, itemTemplate, parent, grid, ctx);
    }

    private static void ValidateGridFilters(Item item, TemplateItem? itemTemplate, Item parent, Grid grid,
        ValidationContext ctx)
    {
        var filters = grid.Properties?.Filters;
        if (filters == null) return;
        var ancestors = Ancestors(item.Template, itemTemplate, ctx.TemplateLookup);
        bool found = false;
        foreach (var filter in filters)
        {
            if (filter == null) continue;
            if (Excluded(filter.ExcludedFilter, ancestors))
                throw Conflict(item,
                    $"excluded by filter of grid '{GridName(grid)}' on parent template {parent.Template} for item template {item.Template}");
        }
        foreach (var filter in filters)
        {
            if (filter == null) continue;
            found = true;
            if (Allowed(filter.Filter, ancestors)) return;
        }
        if (!found) return;
        throw Conflict(item,
            $"filter of grid '{GridName(grid)}' on parent template {parent.Template} does not allow item template {item.Template}");
    }

    private static void ValidateSlot(Item item, TemplateItem? itemTemplate, Item parent, SlotMatch match,
        ValidationContext ctx)
    {
        var slot = match.Slot;
        var count = StackCount(item);
        if (slot.Properties?.MaxStackCount is { } maxStack && maxStack > 0 && count > maxStack)
            throw Conflict(item,
                $"StackObjectsCount {count} exceeds slot '{SlotName(slot)}' MaxStackCount {maxStack} on parent template {parent.Template}");
        ValidateSlotFilters(item, itemTemplate, parent, slot.Properties?.Filters, count,
            $"slot '{SlotName(slot)}'", ctx);
        if (match.Kind == SlotKind.Cartridges)
            ValidateCartridgeGroup(item, parent, slot, count, ctx);
    }

    private static void ValidateSlotFilters(Item item, TemplateItem? itemTemplate, Item parent,
        IEnumerable<SlotFilter>? filters, double count, string owner, ValidationContext ctx)
    {
        if (filters == null) return;
        var ancestors = Ancestors(item.Template, itemTemplate, ctx.TemplateLookup);
        bool found = false;
        bool allowedAny = false;
        foreach (var filter in filters)
        {
            if (filter == null) continue;
            found = true;
            if (!Allowed(filter.Filter, ancestors)) continue;
            allowedAny = true;
            if (filter.MaxStackCount is { } maxStack && maxStack > 0 && count > maxStack)
                throw Conflict(item,
                    $"StackObjectsCount {count} exceeds filter MaxStackCount {maxStack} of {owner} on parent template {parent.Template}");
        }
        if (found && !allowedAny)
            throw Conflict(item,
                $"filter of {owner} on parent template {parent.Template} does not allow item template {item.Template}");
    }

    private static void ValidateCartridgeGroup(Item item, Item parent, Slot slot, double count,
        ValidationContext ctx)
    {
        var children = SiblingsInSlot(item, ctx).ToList();
        double total = 0;
        foreach (var child in children) total += StackCount(child);
        if (slot.MaxCount is { } maxCount && maxCount > 0 && total > maxCount)
            throw Conflict(item,
                $"total StackObjectsCount {total} exceeds cartridge slot '{SlotName(slot)}' MaxCount {maxCount} on parent template {parent.Template}");
        ValidatePositionOrder(item, parent, children, $"cartridge slot '{SlotName(slot)}'");
    }

    private static void ValidateStackSlot(Item item, TemplateItem? itemTemplate, Item parent, StackSlot stackSlot,
        ValidationContext ctx)
    {
        var count = StackCount(item);
        if (stackSlot.MaxCount is { } maxCount && maxCount > 0 && count > maxCount)
            throw Conflict(item,
                $"StackObjectsCount {count} exceeds stack slot '{StackSlotName(stackSlot)}' MaxCount {maxCount} on parent template {parent.Template}");
        var children = SiblingsInSlot(item, ctx).ToList();
        double total = 0;
        foreach (var child in children) total += StackCount(child);
        if (stackSlot.MaxCount is { } slotMax && slotMax > 0 && total > slotMax)
            throw Conflict(item,
                $"total StackObjectsCount {total} exceeds stack slot '{StackSlotName(stackSlot)}' MaxCount {slotMax} on parent template {parent.Template}");
        ValidateSlotFilters(item, itemTemplate, parent, stackSlot.Properties?.Filters, count,
            $"stack slot '{StackSlotName(stackSlot)}'", ctx);
        ValidatePositionOrder(item, parent, children, $"stack slot '{StackSlotName(stackSlot)}'");
    }

    private static void ValidatePositionOrder(Item item, Item parent, IReadOnlyList<Item> children, string owner)
    {
        List<int> positions = new(children.Count);
        foreach (var child in children)
        {
            int position;
            try { position = child.GetCartridgePosition(); }
            catch { position = -1; }
            if (position < 0)
                throw Conflict(item,
                    $"stack position is not a valid number in {owner} on parent template {parent.Template}");
            positions.Add(position);
        }
        if (positions.Distinct().Count() != positions.Count)
            throw Conflict(item,
                $"duplicate stack positions in {owner} on parent template {parent.Template}");
        positions.Sort();
        for (int i = 0; i < positions.Count; i++)
            if (positions[i] != i)
                throw Conflict(item,
                    $"stack positions are not contiguous in {owner} on parent template {parent.Template}");
    }

    private static IEnumerable<Item> SiblingsInSlot(Item item, ValidationContext ctx) =>
        ctx.Children[item.ParentId ?? string.Empty]
            .Where(child => string.Equals(child.SlotId, item.SlotId, StringComparison.OrdinalIgnoreCase));

    private static double StackCount(Item item) => item.Upd?.StackObjectsCount ?? 1;

    private static bool Allowed(IEnumerable<MongoId>? filter, HashSet<MongoId> ancestors)
    {
        if (filter == null) return true;
        bool any = false;
        foreach (var id in filter)
        {
            any = true;
            if (ancestors.Contains(id)) return true;
        }
        return !any;
    }

    private static bool Excluded(IEnumerable<MongoId>? filter, HashSet<MongoId> ancestors)
    {
        if (filter == null) return false;
        foreach (var id in filter)
            if (ancestors.Contains(id)) return true;
        return false;
    }

    private static HashSet<MongoId> Ancestors(MongoId templateId, TemplateItem? template,
        Func<MongoId, TemplateItem?> templateLookup)
    {
        HashSet<MongoId> result = [templateId];
        var current = template;
        for (int depth = 0; depth < MaxParentDepth && current != null; depth++)
        {
            var parentId = current.Parent;
            if (parentId.IsEmpty || result.Contains(parentId)) break;
            result.Add(parentId);
            current = templateLookup(parentId);
        }
        return result;
    }

    private static ItemLocation? TryParseLocation(Item item)
    {
        if (item.Location == null) return null;
        try { return item.GetParsedLocation(); }
        catch { return null; }
    }

    private static bool HasCoordinates(ItemLocation? location) =>
        location != null && (location.X.HasValue || location.Y.HasValue);

    private static (long Width, long Height) EffectiveSize(Item item, TemplateItem? template,
        ValidationContext ctx)
    {
        var props = template?.Properties;
        long width = props?.Width is { } w && w > 0 ? w : 1;
        long height = props?.Height is { } h && h > 0 ? h : 1;
        bool foldable = props?.Foldable ?? false;
        string? foldedSlot = props?.FoldedSlot;
        bool itemFolded = item.Upd?.Foldable?.Folded == true;
        if (foldable && string.IsNullOrEmpty(foldedSlot) && itemFolded)
        {
            width = Math.Max(1, width - Math.Max(0, props?.SizeReduceRight ?? 0));
            // Foldable templates store the folded height reduction in extension data as "SizeReduceDown".
            height = Math.Max(1, height - FoldedHeightReduction(props));
        }
        if (!IsVariableSize(item.Template, ctx.TemplateLookup)) return (width, height);
        long maxUp = 0, maxDown = 0, maxLeft = 0, maxRight = 0;
        long forceUp = 0, forceDown = 0, forceLeft = 0, forceRight = 0;
        Queue<Item> queue = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var child in ctx.Children[item.Id.ToString()])
        {
            if (!IsModSlot(child.SlotId)) continue;
            if (!seen.Add(child.Id.ToString())) continue;
            queue.Enqueue(child);
        }
        while (queue.Count > 0)
        {
            var child = queue.Dequeue();
            foreach (var nested in ctx.Children[child.Id.ToString()])
            {
                if (!IsModSlot(nested.SlotId)) continue;
                if (!seen.Add(nested.Id.ToString())) continue;
                queue.Enqueue(nested);
            }
            var childProps = ctx.TemplateLookup(child.Template)?.Properties;
            if (childProps == null) continue;
            bool childFoldable = childProps.Foldable ?? false;
            bool childFolded = child.Upd?.Foldable?.Folded == true;
            bool skipExtra =
                (foldable && string.Equals(foldedSlot, child.SlotId, StringComparison.Ordinal) &&
                 (itemFolded || childFolded)) ||
                (childFoldable && itemFolded && childFolded);
            if (skipExtra) continue;
            if (childProps.ExtraSizeForceAdd == true)
            {
                forceUp += childProps.ExtraSizeUp;
                forceDown += childProps.ExtraSizeDown;
                forceLeft += childProps.ExtraSizeLeft;
                forceRight += childProps.ExtraSizeRight;
            }
            else
            {
                maxUp = Math.Max(maxUp, childProps.ExtraSizeUp);
                maxDown = Math.Max(maxDown, childProps.ExtraSizeDown);
                maxLeft = Math.Max(maxLeft, childProps.ExtraSizeLeft);
                maxRight = Math.Max(maxRight, childProps.ExtraSizeRight);
            }
        }
        long effectiveWidth = width + maxLeft + maxRight + forceLeft + forceRight;
        long effectiveHeight = height + maxUp + maxDown + forceUp + forceDown;
        return (effectiveWidth, effectiveHeight);
    }

    private static long FoldedHeightReduction(TemplateItemProperties? props)
    {
        try
        {
            if (props?.ExtensionData is not { } data ||
                !data.TryGetValue("SizeReduceDown", out var raw))
                return 0;
            return NonNegativeInteger(raw);
        }
        catch
        {
            return 0;
        }
    }

    private static long NonNegativeInteger(object? raw)
    {
        try
        {
            return raw switch
            {
                null => 0,
                JsonElement element => ReadJsonElement(element),
                JsonNode node => ReadJsonNode(node),
                string text => ReadNumberText(text),
                sbyte value => NonNegative(value),
                byte value => value,
                short value => NonNegative(value),
                ushort value => value,
                int value => NonNegative(value),
                uint value => value,
                long value => NonNegative(value),
                ulong value => value <= long.MaxValue ? (long)value : 0,
                float value => ReadDouble(value),
                double value => ReadDouble(value),
                decimal value => ReadDecimal(value),
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
    }

    private static long ReadJsonElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => element.TryGetInt64(out var value) ? NonNegative(value)
            : element.TryGetDouble(out var floating) ? ReadDouble(floating)
            : 0,
        JsonValueKind.String => ReadNumberText(element.GetString()),
        _ => 0
    };

    private static long ReadJsonNode(JsonNode node)
    {
        if (node is not JsonValue value) return 0;
        if (value.TryGetValue<JsonElement>(out var element)) return ReadJsonElement(element);
        if (value.TryGetValue<long>(out var longValue)) return NonNegative(longValue);
        if (value.TryGetValue<int>(out var intValue)) return NonNegative(intValue);
        if (value.TryGetValue<short>(out var shortValue)) return NonNegative(shortValue);
        if (value.TryGetValue<double>(out var doubleValue)) return ReadDouble(doubleValue);
        if (value.TryGetValue<float>(out var floatValue)) return ReadDouble(floatValue);
        if (value.TryGetValue<decimal>(out var decimalValue)) return ReadDecimal(decimalValue);
        if (value.TryGetValue<string>(out var text)) return ReadNumberText(text);
        return 0;
    }

    private static long ReadNumberText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var trimmed = text.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            return NonNegative(integer);
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var floating))
            return ReadDouble(floating);
        return 0;
    }

    private static long ReadDouble(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return 0;
        return value >= long.MaxValue ? long.MaxValue : (long)Math.Truncate(value);
    }

    private static long ReadDecimal(decimal value)
    {
        if (value <= 0) return 0;
        return value >= long.MaxValue ? long.MaxValue : (long)decimal.Truncate(value);
    }

    private static long NonNegative(long value) => value < 0 ? 0 : value;

    private static bool IsVariableSize(MongoId templateId, Func<MongoId, TemplateItem?> templateLookup)
    {
        HashSet<MongoId> visited = [];
        MongoId currentNode = templateId;
        for (int depth = 0; depth < MaxParentDepth && !currentNode.IsEmpty && visited.Add(currentNode); depth++)
        {
            if (currentNode == BaseClasses.WEAPON ||
                currentNode == BaseClasses.FUNCTIONAL_MOD ||
                currentNode == BaseClasses.MOD)
                return true;
            var template = templateLookup(currentNode);
            if (template == null) return false;
            currentNode = template.Parent;
        }
        return false;
    }

    private static bool IsModSlot(string? slotId) =>
        slotId != null && slotId.StartsWith("mod_", StringComparison.OrdinalIgnoreCase);

    private static string GridName(Grid grid) => grid.Name ?? grid.Id ?? "";

    private static string SlotName(Slot slot) => slot.Name ?? slot.Id.ToString() ?? "";

    private static string StackSlotName(StackSlot stackSlot) => stackSlot.Name ?? stackSlot.Id ?? "";

    private static TemplateConflictException Conflict(Item item, string rule) =>
        new($"Item {item.Id} (template {item.Template}) no longer matches current template rules: {rule}");
}
