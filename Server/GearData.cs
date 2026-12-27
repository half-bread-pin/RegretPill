using System.Text.Json.Serialization;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;

namespace RegretPill;

internal sealed class GearData
{
    // An empty list is intentional and must clear the destination slot.
    public required Dictionary<string, List<Item>> Slots { get; init; }
    public required Dictionary<string, MongoId> Binds { get; init; }
    public required List<InsuredItem> Insurance { get; init; }
    public required List<MongoId> Favorites { get; init; }
    public required List<string> Chambers { get; init; }
    public required Dictionary<string, double> Magazines { get; init; }
    // True when the custom root belongs to the Pockets item, false for the equipment root.
    public Dictionary<MongoId, bool>? CustomRootParents { get; init; }

    private readonly List<Item> mail = [];

    // Keymaster keys removed from the profile by the last Plan call, delivered after a successful restore.
    [JsonIgnore]
    public IReadOnlyList<Item> Mail => mail;

    private sealed class Tree
    {
        private readonly BotBaseInventory inventory;
        private readonly ILookup<string?, Item> children;

        public Tree(BotBaseInventory inventory)
        {
            this.inventory = inventory;
            var items = inventory.Items!;
            var ids = items.Select(i => i.Id).ToHashSet();
            if (items.Count != ids.Count || !ids.Contains(inventory.Equipment!.Value))
                throw new InvalidDataException("Invalid equipment root or duplicate IDs");
            children = items.ToLookup(i => i.ParentId, StringComparer.OrdinalIgnoreCase);
        }

        public string Equipment => inventory.Equipment!.Value.ToString();
        public Item? Pocket => children[Equipment].SingleOrDefault(i =>
            string.Equals(i.SlotId, Options.Pockets, StringComparison.OrdinalIgnoreCase));
        private static bool IsSpecial(Item i) => i.SlotId != null && Options.IsSpecial(i.SlotId);

        public IEnumerable<Item> Specials => Pocket is {} pocket ?
            children[pocket.Id.ToString()].Where(IsSpecial) : [];

        public IEnumerable<(Item Root, bool Pocket)> CustomRoots =>
            children[Equipment].Where(i => !string.IsNullOrEmpty(i.SlotId) &&
                !Options.IsKnownSlot(i.SlotId) && !Options.IsExcludedSlot(i.SlotId))
            .Select(i => (i, false))
            .Concat(Specials.Where(i => i.SlotId is {} slot && !Options.IsKnownSlot(slot))
                .Select(i => (i, true)));

        private List<Item> Collect(IEnumerable<Item> roots, bool skipRootSpecials = false)
        {
            List<Item> result = roots.ToList();
            HashSet<MongoId> visited = [];
            for (int index = 0; index < result.Count; index++)
            {
                var item = result[index];
                if (!visited.Add(item.Id)) throw new InvalidDataException("Invalid item tree");
                foreach (var child in children[item.Id.ToString()])
                {
                    // Special slots are children of the pockets item, but independently selectable.
                    if (skipRootSpecials && index == 0 && IsSpecial(child)) continue;
                    result.Add(child);
                }
            }
            return result;
        }

        public List<Item> Branch(string slot)
        {
            if (slot == Options.CustomSlots) return Collect(CustomRoots.Select(r => r.Root));
            if (slot == Options.QuestBag)
                return Collect(children[inventory.QuestRaidItems!.Value.ToString()]);
            var roots = Options.IsSpecial(slot) ? Specials : children[Equipment];
            var root = roots.SingleOrDefault(i =>
                string.Equals(i.SlotId, slot, StringComparison.OrdinalIgnoreCase));
            return root == null ? [] : Collect([root], slot == Options.Pockets);
        }
    }

    private static Insurance CloneInsurance(Insurance source, List<Item> items) => new()
    {
        ScheduledTime = source.ScheduledTime,
        TraderId = source.TraderId,
        MaxStorageTime = source.MaxStorageTime,
        SystemData = source.SystemData,
        MessageType = source.MessageType,
        MessageTemplateId = source.MessageTemplateId,
        Items = items,
        ExtensionData = source.ExtensionData
    };

    public static GearData Capture(PmcData p, HashSet<string> keys)
    {
        var inv = p.Inventory!;
        var tree = new Tree(inv);
        var slots = keys.Where(Options.IsGear).ToDictionary(k => k, tree.Branch);
        var ids = slots.Values.SelectMany(x => x).Select(i => i.Id).ToHashSet();
        var strings = ids.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new GearData
        {
            Slots = slots,
            Binds = (inv.FastPanel ?? []).Where(kv => ids.Contains(kv.Value)).ToDictionary(),
            Insurance = (p.InsuredItems ?? []).Where(x => x.ItemId is {} id && ids.Contains(id)).ToList(),
            Favorites = (inv.FavoriteItems ?? []).Where(ids.Contains).ToList(),
            Chambers = (p.CheckedChambers ?? []).Where(strings.Contains).ToList(),
            Magazines = (p.CheckedMagazines ?? []).Where(kv => strings.Contains(kv.Key)).ToDictionary(),
            CustomRootParents = keys.Contains(Options.CustomSlots)
                ? tree.CustomRoots.ToDictionary(r => r.Root.Id, r => r.Pocket) : null
        };
    }

    public void Plan(SptProfile profile, HashSet<string> keys, Changes changes, Func<MongoId, bool> templateExists,
        Func<MongoId, TemplateItem?>? templateLookup = null)
    {
        var p = profile.CharacterData!.PmcData!;
        var inv = p.Inventory!;
        var tree = new Tree(inv);
        var selected = keys.Where(Options.IsGear).ToArray();
        var removed = selected.SelectMany(tree.Branch).Select(i => i.Id).ToHashSet();
        var kept = inv.Items!.Where(i => !removed.Contains(i.Id)).ToList();
        mail.Clear();
        KeymasterPlan? keymaster = templateLookup == null
            ? null
            : KeymasterCompat.Plan(Slots, selected, inv.Items!, kept, templateLookup);
        if (keymaster != null) mail.AddRange(keymaster.Mail);
        // Adopted Keymaster boxes reuse a current ID, so snapshot custom roots follow their new ID.
        var customRootParents = CustomRootParents;
        if (keymaster is { BoxAliases.Count: > 0 } && customRootParents is { Count: > 0 })
        {
            Dictionary<MongoId, bool> remapped = new(customRootParents.Count);
            foreach (var (oldId, pocketRoot) in customRootParents)
                remapped[keymaster.BoxAliases.TryGetValue(oldId, out var adopted) ? adopted : oldId] = pocketRoot;
            customRootParents = remapped;
        }
        // Restored items join kept below. These are the IDs still used by the items that stay.
        var keptIds = kept.Select(i => i.Id).ToHashSet();
        var used = new HashSet<MongoId>(keptIds);

        // Items moved to the stash or a different, unselected slot stay where they are.
        // Reserve IDs used by pending insurance returns as well.
        foreach (var policy in profile.InsuranceList ?? [])
            foreach (var item in policy.Items ?? []) used.Add(item.Id);
        // Keymaster's restored Case/Vault and snapshot keys keep the IDs adopted from the current profile.
        if (keymaster != null) used.ExceptWith(keymaster.AdoptedIds);
        Dictionary<MongoId, MongoId> map = [];
        foreach (var item in selected.SelectMany(k => Slots[k]))
        {
            if (item.Id.IsEmpty || !templateExists(item.Template))
                throw new InvalidDataException("Missing item template or ID");
            var id = item.Id;
            while (!used.Add(id)) id = new MongoId();
            map.Add(item.Id, id);
        }
        // Snapshot bindings and insurance for the old box ID follow the adopted box ID.
        if (keymaster != null)
        {
            foreach (var (oldId, adoptedId) in keymaster.BoxAliases)
                if (!keptIds.Contains(oldId) && map.TryGetValue(adoptedId, out var restoredBox))
                    map.TryAdd(oldId, restoredBox);
        }

        var restoredIds = map.Keys.ToHashSet();
        var insuranceList = profile.InsuranceList;
        if (insuranceList is { Count: > 0 } && restoredIds.Count > 0)
        {
            var restoredStrings = restoredIds.Select(id => id.ToString())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<Insurance> pending = [];
            bool changed = false;
            foreach (var policy in insuranceList)
            {
                var items = policy.Items;
                if (items is not { Count: > 0 })
                {
                    pending.Add(policy);
                    continue;
                }
                bool IsRemoved(Item item)
                {
                    if (restoredIds.Contains(item.Id)) return true;
                    HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
                    var parent = item.ParentId;
                    while (!string.IsNullOrEmpty(parent) && visited.Add(parent))
                    {
                        if (restoredStrings.Contains(parent)) return true;
                        var parentItem = items.FirstOrDefault(i =>
                            string.Equals(i.Id.ToString(), parent, StringComparison.OrdinalIgnoreCase));
                        parent = parentItem?.ParentId;
                    }
                    return false;
                }
                var remaining = items.Where(item => !IsRemoved(item)).ToList();
                if (remaining.Count == items.Count)
                {
                    pending.Add(policy);
                }
                else
                {
                    changed = true;
                    if (remaining.Count > 0) pending.Add(CloneInsurance(policy, remaining));
                }
            }
            if (changed)
                changes.Set(profile.InsuranceList, pending, v => profile.InsuranceList = v);
        }

        string? pocket = tree.Pocket?.Id.ToString();
        if (keys.Contains(Options.Pockets))
        {
            pocket = Slots[Options.Pockets].Count == 0 ? null : map[Slots[Options.Pockets][0].Id].ToString();
            var preserved = tree.Specials.Where(i => !removed.Contains(i.Id)).Select(i => i.Id).ToHashSet();
            if (preserved.Count > 0 && pocket == null)
                throw new InvalidDataException("Cannot orphan special equipment");
            for (int i = 0; i < kept.Count; i++)
                if (preserved.Contains(kept[i].Id))
                    kept[i] = kept[i] with { ParentId = pocket, ExtensionData = kept[i].ExtensionData };
        }

        foreach (var key in selected.OrderBy(k => Options.IsSpecial(k) || k == Options.CustomSlots))
        {
            var branch = Slots[key];
            if (key == Options.CustomSlots && branch.Count == 0)
            {
                if (customRootParents is { Count: > 0 })
                    throw new InvalidDataException("Broken item tree");
                continue;
            }
            if (branch.Count == 0) continue;
            if (key == Options.CustomSlots)
            {
                HashSet<string> branchIds = branch.Select(i => i.Id.ToString())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> customParents = new(StringComparer.OrdinalIgnoreCase);
                int matchedRoots = 0;
                foreach (var item in branch)
                {
                    var oldId = item.Id;
                    if (customRootParents != null)
                    {
                        if (customRootParents.TryGetValue(oldId, out var pocketRoot))
                        {
                            if (item.ParentId != null && branchIds.Contains(item.ParentId))
                                throw new InvalidDataException("Broken item tree");
                            if (string.IsNullOrEmpty(item.SlotId) || Options.IsKnownSlot(item.SlotId) ||
                                Options.IsExcludedSlot(item.SlotId))
                                throw new InvalidDataException("Invalid custom slot root");
                            string target = pocketRoot
                                ? (pocket ?? throw new InvalidDataException("Missing pockets"))
                                : tree.Equipment;
                            if (!used.Contains(new MongoId(target)))
                                throw new InvalidDataException("Parent not found");
                            item.ParentId = target;
                            matchedRoots++;
                        }
                        else
                        {
                            if (item.ParentId == null || !branchIds.Contains(item.ParentId))
                                throw new InvalidDataException("Broken item tree");
                            if (!customParents.TryGetValue(item.ParentId, out var mapped))
                                throw new InvalidDataException("Broken item tree");
                            item.ParentId = mapped;
                        }
                    }
                    else if (item.ParentId == null || !branchIds.Contains(item.ParentId))
                    {
                        if (string.IsNullOrEmpty(item.SlotId) || Options.IsKnownSlot(item.SlotId) ||
                            Options.IsExcludedSlot(item.SlotId))
                            throw new InvalidDataException("Invalid custom slot root");
                        string target = Options.IsSpecial(item.SlotId)
                            ? (pocket ?? throw new InvalidDataException("Missing pockets"))
                            : tree.Equipment;
                        if (!used.Contains(new MongoId(target)))
                            throw new InvalidDataException("Parent not found");
                        item.ParentId = target;
                    }
                    else
                    {
                        if (!customParents.TryGetValue(item.ParentId, out var mapped))
                            throw new InvalidDataException("Broken item tree");
                        item.ParentId = mapped;
                    }
                    item.Id = map[oldId];
                    customParents.Add(oldId.ToString(), item.Id.ToString());
                    kept.Add(item);
                }
                if (customRootParents != null && matchedRoots != customRootParents.Count)
                    throw new InvalidDataException("Broken item tree");
                continue;
            }
            string parent = key switch
            {
                Options.QuestBag => inv.QuestRaidItems!.Value.ToString(),
                _ when Options.IsSpecial(key) => pocket ?? throw new InvalidDataException("Missing pockets"),
                _ => tree.Equipment
            };
            if (!used.Contains(new MongoId(parent))) throw new InvalidDataException("Parent not found");
            // Capture writes parents before children. Only attach roots to the current profile.
            string? oldParent = branch[0].ParentId;
            Dictionary<string, string> parents = new(StringComparer.OrdinalIgnoreCase);
            foreach (var item in branch)
            {
                var oldId = item.Id;
                if (string.Equals(item.ParentId, oldParent, StringComparison.OrdinalIgnoreCase))
                {
                    if (key != Options.QuestBag &&
                        (parents.Count != 0 || !string.Equals(item.SlotId, key, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Invalid slot root");
                    item.ParentId = parent;
                }
                else
                {
                    if (item.ParentId == null || !parents.TryGetValue(item.ParentId, out var mapped))
                        throw new InvalidDataException("Broken item tree");
                    item.ParentId = mapped;
                }
                item.Id = map[oldId];
                parents.Add(oldId.ToString(), item.Id.ToString());
                kept.Add(item);
            }
        }
        if (templateLookup != null)
            TemplateValidator.Validate(kept, map.Values.ToHashSet(), templateLookup);
        changes.Set(inv.Items, kept, v => inv.Items = v);

        // A restored snapshot item takes its entries in the lists and bindings below from the snapshot, so
        // the existing entries under its old ID are dropped like the ones of the replaced items. An old ID
        // that a kept item still uses (the original moved to the stash, the restore made a copy) keeps its
        // entries: they belong to that item.
        var stale = new HashSet<MongoId>(removed);
        stale.UnionWith(map.Keys.Where(id => !keptIds.Contains(id)));
        if (keymaster != null)
        {
            stale.UnionWith(keymaster.RemovedKeptIds);
            stale.UnionWith(keymaster.MailedIds);
        }
        var staleStrings = stale.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var binds = (inv.FastPanel ?? []).Where(kv => !stale.Contains(kv.Value)).ToDictionary();
        foreach (var (key, id) in Binds)
            if (map.TryGetValue(id, out var replacement)) binds.TryAdd(key, replacement);
        changes.Set(inv.FastPanel, binds, v => inv.FastPanel = v);

        var insured = (p.InsuredItems ?? []).Where(i => i.ItemId == null || !stale.Contains(i.ItemId.Value)).ToList();
        HashSet<MongoId> restoredInsurance = [];
        foreach (var entry in Insurance)
        {
            // A snapshot may list an item twice. Its first record, the insurer included, is the one restored.
            if (entry.ItemId is not {} id || !map.TryGetValue(id, out var replacement) ||
                !restoredInsurance.Add(replacement)) continue;
            entry.ItemId = replacement;
            insured.Add(entry);
        }
        changes.Set(p.InsuredItems, insured, v => p.InsuredItems = v);
        // A favorite marks an item once: the favorites that stay are listed once each.
        var favorites = (inv.FavoriteItems ?? []).Where(id => !stale.Contains(id)).Distinct()
            .Concat(Favorites.Where(map.ContainsKey).Select(id => map[id]).Distinct()).ToList();
        changes.Set(inv.FavoriteItems, favorites, v => inv.FavoriteItems = v);

        var mappedIds = map.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);
        if (p.CheckedChambers != null || Chambers.Count != 0)
        {
            var chambers = (p.CheckedChambers ?? []).Where(x => !staleStrings.Contains(x))
                .Concat(Chambers.Where(mappedIds.ContainsKey).Select(id => mappedIds[id]).Distinct()).ToList();
            changes.Set(p.CheckedChambers, chambers, v => p.CheckedChambers = v!);
        }
        if (p.CheckedMagazines != null || Magazines.Count != 0)
        {
            var mags = (p.CheckedMagazines ?? []).Where(kv => !staleStrings.Contains(kv.Key)).ToDictionary();
            foreach (var (id, count) in Magazines)
                if (mappedIds.TryGetValue(id, out var mapped)) mags[mapped] = count;
            changes.Set(p.CheckedMagazines, mags, v => p.CheckedMagazines = v);
        }
    }
}
