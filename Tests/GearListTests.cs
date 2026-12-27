using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Utils;
using Insurance = SPTarkov.Server.Core.Models.Eft.Profile.Insurance;

namespace RegretPill.Tests;

// The insured items, the favorites, the checked chambers, the quick slots and the checked magazines
// that refer to restored equipment.
internal static class GearListTests
{
    public static async Task Run(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        await LostItemRestoredUnderItsId(json, standard, check);
        await LostItemWithPendingInsurance(json, standard, check);
        await OriginalMovedAndCopyRestored(json, standard, check);
        await SnapshotHoldsTheItemTwice(json, standard, check);
        await LossAndRestoreRepeated(json, standard, check);
        await UnrelatedEntriesUntouched(json, standard, check);
        await ReplacedItemEntriesDropped(json, standard, check);
        await LostItemWithPendingInsuranceKeepsQuickSlotAndMagazine(json, standard, check);
        await OriginalMovedKeepsQuickSlotAndMagazine(json, standard, check);
        await ReplacedItemQuickSlotAndMagazineDropped(json, standard, check);
    }

    // A backpack with an item in it that is insured, favorited and has its chamber checked.
    private sealed record Rig(ModdedFixture F, Item Item, MongoId Trader);

    private static Rig Backpack(JsonUtil json, JsonNode standard)
    {
        var f = ModdedFixture.Create(json, standard);
        var item = f.Add(f.Slot("Backpack"), "main", f.NewTemplate());
        var trader = new MongoId();
        f.Pmc.InsuredItems = [new InsuredItem { ItemId = item.Id, TId = trader }];
        f.Pmc.Inventory!.FavoriteItems = [item.Id];
        f.Pmc.CheckedChambers = [item.Id.ToString()];
        return new Rig(f, item, trader);
    }

    // The item the restore put into the backpack in place of the rig's item.
    private static Item Restored(Rig r)
    {
        var bag = r.F.Slot("Backpack");
        return r.F.Items.Single(i => i.ParentId == bag.Id.ToString() && i.SlotId == "main" &&
                                     i.Template == r.Item.Template);
    }

    private static int Insured(ModdedFixture f, MongoId id) =>
        f.Pmc.InsuredItems?.Count(i => i.ItemId == id) ?? 0;

    private static int Favorites(ModdedFixture f, MongoId id) =>
        f.Pmc.Inventory!.FavoriteItems?.Count(x => x == id) ?? 0;

    private static int Chambers(ModdedFixture f, MongoId id)
    {
        var text = id.ToString();
        return f.Pmc.CheckedChambers?.Count(x =>
            string.Equals(x, text, StringComparison.OrdinalIgnoreCase)) ?? 0;
    }

    private static bool InsuredBy(ModdedFixture f, MongoId id, MongoId trader) =>
        f.Pmc.InsuredItems?.Any(i => i.ItemId == id && i.TId == trader) == true;

    private static bool OneEntryEach(ModdedFixture f, MongoId id, MongoId trader) =>
        Insured(f, id) == 1 && InsuredBy(f, id, trader) && Favorites(f, id) == 1 && Chambers(f, id) == 1;

    // Whether the profile's checked-magazine records hold the item, and with what count.
    private static bool Magazine(ModdedFixture f, MongoId id, double count) =>
        f.Pmc.CheckedMagazines?.TryGetValue(id.ToString(), out var stored) == true && stored == count;

    private static Item Copy(Item item) => item with { ExtensionData = item.ExtensionData };

    private static async Task LostItemRestoredUnderItsId(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        var saved = r.F.Capture();
        // Lost in the raid. Its entries in the three lists outlive the item.
        r.F.Items.Remove(r.Item);
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        check(restored.Id == r.Item.Id && r.F.UniqueIds(),
            "an item lost in the raid is restored under its own ID");
        check(OneEntryEach(r.F, restored.Id, r.Trader) && r.F.Pmc.InsuredItems!.Count == 1 &&
              r.F.Pmc.Inventory!.FavoriteItems!.Count() == 1 && r.F.Pmc.CheckedChambers!.Count == 1,
            "the lists hold the snapshot's one entry for an item restored after being lost");
    }

    private static async Task LostItemWithPendingInsurance(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        var saved = r.F.Capture();
        // Lost in the raid and about to be sent back by the insurer, which keeps its ID taken.
        r.F.Items.Remove(r.Item);
        var pending = new Insurance { Items = [Copy(r.Item)] };
        var unrelated = new Insurance { Items = [new Item { Id = new MongoId(), Template = r.F.NewTemplate() }] };
        r.F.Profile.InsuranceList = [pending, unrelated];
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        var packages = r.F.Profile.InsuranceList ?? [];
        check(restored.Id != r.Item.Id && packages.Count == 1 && ReferenceEquals(packages[0], unrelated) &&
              pending.Items!.Count == 1 && r.F.UniqueIds(),
            "the pending insurance package of a restored item is cancelled and the item is restored under a new ID");
        check(OneEntryEach(r.F, restored.Id, r.Trader) && Insured(r.F, r.Item.Id) == 0 &&
              Favorites(r.F, r.Item.Id) == 0 && Chambers(r.F, r.Item.Id) == 0,
            "the lists hold one entry under the new ID and none under the ID the cancelled package held");
    }

    private static async Task OriginalMovedAndCopyRestored(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var moved = f.Add(bag, "main", f.NewTemplate());
        var lost = f.Add(bag, "main", f.NewTemplate());
        var movedTrader = new MongoId();
        var lostTrader = new MongoId();
        f.Pmc.InsuredItems =
        [
            new InsuredItem { ItemId = moved.Id, TId = movedTrader },
            new InsuredItem { ItemId = lost.Id, TId = lostTrader }
        ];
        f.Pmc.Inventory!.FavoriteItems = [moved.Id, lost.Id];
        f.Pmc.CheckedChambers = [moved.Id.ToString(), lost.Id.ToString()];
        var saved = f.Capture();
        var original = f.Pmc.InsuredItems[0];
        // Before the raid the player puts one item into the stash, and the raid costs the other one.
        // The entries of both stay in the lists.
        moved.ParentId = f.StashId;
        moved.SlotId = "hideout";
        f.Items.Remove(lost);
        await f.Plan(f.Load(saved), ["Backpack"]);
        var restoredBag = f.Slot("Backpack");
        var copy = f.Items.Single(i => i.ParentId == restoredBag.Id.ToString() && i.Template == moved.Template);
        var restoredLost = f.Items.Single(i =>
            i.ParentId == restoredBag.Id.ToString() && i.Template == lost.Template);
        check(copy.Id != moved.Id && restoredLost.Id == lost.Id && f.Items.Contains(moved) && f.UniqueIds(),
            "the restored copy of an item that still exists gets a new ID while a lost item keeps its own");
        var insured = f.Pmc.InsuredItems!;
        check(insured.Count(i => i.ItemId == moved.Id) == 1 &&
              ReferenceEquals(insured.FirstOrDefault(i => i.ItemId == moved.Id), original) &&
              insured.Count(i => i.ItemId == copy.Id) == 1 && InsuredBy(f, copy.Id, movedTrader) &&
              Favorites(f, moved.Id) == 1 && Favorites(f, copy.Id) == 1 &&
              Chambers(f, moved.Id) == 1 && Chambers(f, copy.Id) == 1,
            "the item that still exists keeps its own entries and the restored copy gets one entry per list of its own");
        check(OneEntryEach(f, restoredLost.Id, lostTrader) && !InsuredBy(f, restoredLost.Id, movedTrader) &&
              insured.Count == 3 &&
              f.Pmc.Inventory!.FavoriteItems!.SequenceEqual([moved.Id, copy.Id, restoredLost.Id]) &&
              f.Pmc.CheckedChambers!.SequenceEqual(
                  [moved.Id.ToString(), copy.Id.ToString(), restoredLost.Id.ToString()]),
            "the lost item restored next to a kept original ends up with one entry per list, each list naming the three items once");
    }

    private static async Task SnapshotHoldsTheItemTwice(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        // The lists hold the item twice, as a restore of an earlier version left them.
        var r = Backpack(json, standard);
        var secondTrader = new MongoId();
        r.F.Pmc.InsuredItems!.Add(new InsuredItem { ItemId = r.Item.Id, TId = secondTrader });
        r.F.Pmc.Inventory!.FavoriteItems = r.F.Pmc.Inventory!.FavoriteItems!.Append(r.Item.Id).ToList();
        r.F.Pmc.CheckedChambers!.Add(r.Item.Id.ToString());
        var saved = r.F.Capture();
        r.F.Items.Remove(r.Item);
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        check(restored.Id == r.Item.Id && OneEntryEach(r.F, restored.Id, r.Trader) &&
              !InsuredBy(r.F, restored.Id, secondTrader) && r.F.Pmc.InsuredItems!.Count == 1 &&
              r.F.Pmc.Inventory!.FavoriteItems!.Count() == 1 && r.F.Pmc.CheckedChambers!.Count == 1,
            "a snapshot that holds a lost item twice restores one entry per list, the first insurance record");

        var s = Backpack(json, standard);
        s.F.Pmc.InsuredItems!.Add(new InsuredItem { ItemId = s.Item.Id, TId = secondTrader });
        s.F.Pmc.Inventory!.FavoriteItems = s.F.Pmc.Inventory!.FavoriteItems!.Append(s.Item.Id).ToList();
        s.F.Pmc.CheckedChambers!.Add(s.Item.Id.ToString());
        var inPlace = s.F.Capture();
        await s.F.Plan(s.F.Load(inPlace), ["Backpack"]);
        check(Restored(s).Id == s.Item.Id && OneEntryEach(s.F, s.Item.Id, s.Trader) &&
              !InsuredBy(s.F, s.Item.Id, secondTrader),
            "a snapshot that holds an item still in its slot twice restores one entry per list as well");
    }

    private static async Task LossAndRestoreRepeated(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        var counts = new List<(int Insured, int Favorites, int Chambers)>();
        for (int round = 0; round < 4; round++)
        {
            var saved = r.F.Capture(["Backpack"]);
            r.F.Items.Remove(Restored(r));
            await r.F.Plan(r.F.Load(saved), ["Backpack"]);
            var restored = Restored(r);
            counts.Add((Insured(r.F, restored.Id), Favorites(r.F, restored.Id), Chambers(r.F, restored.Id)));
        }
        check(counts.Count == 4 && counts.All(c => c == (1, 1, 1)) && r.F.UniqueIds(),
            "capture, loss and restore in a row leave one entry per list for the item in every round");
    }

    private static async Task UnrelatedEntriesUntouched(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        // An item in a slot the restore does not select, listed twice, and entries without any item.
        var other = r.F.Add(r.F.EquipmentId, "Holster", r.F.NewTemplate());
        var first = new MongoId();
        var second = new MongoId();
        var nowhere = new MongoId();
        var inv = r.F.Pmc.Inventory!;
        r.F.Pmc.InsuredItems!.AddRange(
        [
            new InsuredItem { ItemId = other.Id, TId = first },
            new InsuredItem { ItemId = other.Id, TId = second },
            new InsuredItem { TId = second },
            new InsuredItem { ItemId = nowhere, TId = first }
        ]);
        inv.FavoriteItems = inv.FavoriteItems!.Concat([other.Id, other.Id, nowhere]).ToList();
        r.F.Pmc.CheckedChambers!.AddRange(
            [other.Id.ToString(), other.Id.ToString().ToUpperInvariant(), nowhere.ToString()]);
        var saved = r.F.Capture();
        var insuredBefore = r.F.Pmc.InsuredItems.Where(i => i.ItemId != r.Item.Id).ToList();
        var chambersBefore = r.F.Pmc.CheckedChambers.Where(x =>
            !string.Equals(x, r.Item.Id.ToString(), StringComparison.OrdinalIgnoreCase)).ToList();
        r.F.Items.Remove(r.Item);
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        check(restored.Id == r.Item.Id &&
              r.F.Pmc.InsuredItems!.Where(i => i.ItemId != restored.Id).SequenceEqual(insuredBefore) &&
              r.F.Pmc.InsuredItems!.Where(i => i.ItemId != restored.Id).Zip(insuredBefore)
                  .All(pair => ReferenceEquals(pair.First, pair.Second)) &&
              r.F.Pmc.CheckedChambers!.Where(x =>
                      !string.Equals(x, restored.Id.ToString(), StringComparison.OrdinalIgnoreCase))
                  .SequenceEqual(chambersBefore),
            "the insurance and chamber entries of items the restore does not touch, their duplicates and entries without an item stay as they are");
        // A favorite marks an item once, so one listed twice stays listed once.
        check(inv.FavoriteItems!.Where(id => id != restored.Id).SequenceEqual([other.Id, nowhere]),
            "a favorite of an item the restore does not touch that was listed twice stays listed once");
        check(OneEntryEach(r.F, restored.Id, r.Trader),
            "the lost item ends up with one entry per list beside the untouched entries");
    }

    private static async Task ReplacedItemEntriesDropped(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        // Captured with the insurance alone. In the raid the item is favorited and its chamber checked,
        // and a gun found in the raid, both marks set, is put into the backpack.
        r.F.Pmc.Inventory!.FavoriteItems = [];
        r.F.Pmc.CheckedChambers = [];
        var saved = r.F.Capture();
        var found = r.F.Add(r.F.Slot("Backpack"), "main", r.F.NewTemplate());
        r.F.Pmc.Inventory!.FavoriteItems = [r.Item.Id, found.Id];
        r.F.Pmc.CheckedChambers = [r.Item.Id.ToString(), found.Id.ToString()];
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        check(restored.Id == r.Item.Id && r.F.Items.All(i => i.Id != found.Id) && r.F.UniqueIds(),
            "an item still in its slot is replaced in place and an item found later in the slot is removed");
        check(Insured(r.F, restored.Id) == 1 && InsuredBy(r.F, restored.Id, r.Trader) &&
              r.F.Pmc.InsuredItems!.Count == 1 && Favorites(r.F, found.Id) == 0 && Chambers(r.F, found.Id) == 0 &&
              r.F.Pmc.Inventory!.FavoriteItems!.Count() == 0 && r.F.Pmc.CheckedChambers!.Count == 0,
            "the entries of the replaced items are dropped and the lists take the entries of the snapshot");
    }

    private static async Task LostItemWithPendingInsuranceKeepsQuickSlotAndMagazine(JsonUtil json,
        JsonNode standard, Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        var inv = r.F.Pmc.Inventory!;
        // An item in a slot the restore does not select, bound and with its magazine checked as well.
        var other = r.F.Add(r.F.EquipmentId, "Holster", r.F.NewTemplate());
        inv.FastPanel = new() { ["Item4"] = r.Item.Id, ["Item5"] = other.Id };
        r.F.Pmc.CheckedMagazines = new() { [r.Item.Id.ToString()] = 42, [other.Id.ToString()] = 8 };
        var saved = r.F.Capture();
        // Lost in the raid and about to be sent back by the insurer, which keeps its ID taken.
        r.F.Items.Remove(r.Item);
        r.F.Profile.InsuranceList = [new Insurance { Items = [Copy(r.Item)] }];
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        var binds = inv.FastPanel!;
        check(restored.Id != r.Item.Id && r.F.Profile.InsuranceList is not { Count: > 0 } && r.F.UniqueIds(),
            "an item lost in the raid is restored under a new ID once its pending insurance package is cancelled");
        check(binds.Count == 2 && binds.TryGetValue("Item4", out var bound) && bound == restored.Id &&
              !binds.ContainsValue(r.Item.Id) && binds.TryGetValue("Item5", out var otherBound) &&
              otherBound == other.Id,
            "the quick slot of an item restored under a new ID is bound to the new ID, and the slot of an item the restore does not touch stays");
        check(r.F.Pmc.CheckedMagazines!.Count == 2 && Magazine(r.F, restored.Id, 42) &&
              !r.F.Pmc.CheckedMagazines!.ContainsKey(r.Item.Id.ToString()) && Magazine(r.F, other.Id, 8),
            "the checked-magazine record of an item restored under a new ID moves to the new ID, and the record of an item the restore does not touch stays");
    }

    private static async Task OriginalMovedKeepsQuickSlotAndMagazine(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var moved = f.Add(bag, "main", f.NewTemplate());
        var lost = f.Add(bag, "main", f.NewTemplate());
        var inv = f.Pmc.Inventory!;
        inv.FastPanel = new() { ["Item4"] = moved.Id, ["Item5"] = lost.Id };
        f.Pmc.CheckedMagazines = new() { [moved.Id.ToString()] = 11, [lost.Id.ToString()] = 22 };
        var saved = f.Capture();
        // Before the raid the player puts one item into the stash. The raid costs the other one, whose
        // insurer is about to send it back.
        moved.ParentId = f.StashId;
        moved.SlotId = "hideout";
        f.Items.Remove(lost);
        f.Profile.InsuranceList = [new Insurance { Items = [Copy(lost)] }];
        await f.Plan(f.Load(saved), ["Backpack"]);
        var restoredBag = f.Slot("Backpack");
        var copy = f.Items.Single(i => i.ParentId == restoredBag.Id.ToString() && i.Template == moved.Template);
        var restoredLost = f.Items.Single(i =>
            i.ParentId == restoredBag.Id.ToString() && i.Template == lost.Template);
        var binds = inv.FastPanel!;
        check(copy.Id != moved.Id && restoredLost.Id != lost.Id && f.Items.Contains(moved) && f.UniqueIds(),
            "the copy of the item put into the stash and the lost item are both restored under new IDs");
        check(binds.TryGetValue("Item4", out var original) && original == moved.Id &&
              !binds.ContainsValue(copy.Id),
            "the item that still exists keeps its quick slot and the restored copy does not take it over");
        check(Magazine(f, moved.Id, 11) && Magazine(f, copy.Id, 11),
            "the item that still exists keeps its checked-magazine record and the restored copy gets one of its own");
        check(binds.Count == 2 && binds.TryGetValue("Item5", out var bound) && bound == restoredLost.Id &&
              !binds.ContainsValue(lost.Id) && f.Pmc.CheckedMagazines!.Count == 3 &&
              Magazine(f, restoredLost.Id, 22) && !f.Pmc.CheckedMagazines!.ContainsKey(lost.Id.ToString()),
            "the quick slot and the checked-magazine record of the lost item move to its new ID, none left under the old");
    }

    private static async Task ReplacedItemQuickSlotAndMagazineDropped(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var r = Backpack(json, standard);
        var inv = r.F.Pmc.Inventory!;
        // Captured without a quick slot or a checked magazine. In the raid the item gets both, and a gun
        // found in the raid is bound to another slot with its magazine checked.
        var saved = r.F.Capture();
        var found = r.F.Add(r.F.Slot("Backpack"), "main", r.F.NewTemplate());
        inv.FastPanel = new() { ["Item4"] = r.Item.Id, ["Item5"] = found.Id };
        r.F.Pmc.CheckedMagazines = new() { [r.Item.Id.ToString()] = 7, [found.Id.ToString()] = 8 };
        await r.F.Plan(r.F.Load(saved), ["Backpack"]);
        var restored = Restored(r);
        check(restored.Id == r.Item.Id && r.F.Items.All(i => i.Id != found.Id) && r.F.UniqueIds(),
            "an item still in its slot is replaced in place and an item found later in the slot is removed");
        check(inv.FastPanel!.Count == 0 && r.F.Pmc.CheckedMagazines!.Count == 0,
            "the quick slots and the checked-magazine records of replaced items are dropped");
    }
}
