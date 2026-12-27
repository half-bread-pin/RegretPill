using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Inventory;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using Insurance = SPTarkov.Server.Core.Models.Eft.Profile.Insurance;

namespace RegretPill.Tests;

internal static class ModdedTests
{
    public static async Task Run(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        await BackpackGunSlot(json, standard, check);
        await ExtraSpecialSlots(json, standard, check);
        await CustomEquipmentRootSlot(json, standard, check);
        await PackNStrapArmBand(json, standard, check);
        await CustomItemsAndContainers(json, standard, check);
        await CustomTraderQuestsAndRepeatables(json, standard, check);
        await LegacySnapshotCompatibility(json, standard, check);
        await CaseInsensitiveItemTree(json, standard, check);
        await MixedCaseChamberAndMagazineIds(json, standard, check);
        await CustomRootParentsRoundTrip(json, standard, check);
        await SpecialSlotNamedEquipmentRoot(json, standard, check);
        await TamperedCustomSlotSnapshots(json, standard, check);
        await EmptyCustomSlotsClearsLateEquipmentRoot(json, standard, check);
        await ExcludedSlotsSurviveRestore(json, standard, check);
        await MixedCustomRoots(json, standard, check);
        await RepeatableVariableRerollProtection(json, standard, check);
        await CustomItemReferences(json, standard, check);
        await RestoreCancelsPendingInsurance(json, standard, check);
        await InsurancePartialSelectionAndHealthOnly(json, standard, check);
        await InsuranceEmptyPackages(json, standard, check);
        await InsuranceTreePruning(json, standard, check);
        await InsuranceCaseInsensitiveAndCyclePruning(json, standard, check);
        await InsuranceRollback(json, standard, check);
        await InsuranceAlreadyReturnedUntouched(json, standard, check);
        await LegacyCustomRootFallback(json, standard, check);
        await VisitApiQuestExtensions(json, standard, check);
        await VisitApiQuestVariables(json, standard, check);
    }

    private static async Task BackpackGunSlot(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var gunTemplate = f.NewTemplate();
        var attachmentTemplate = f.NewTemplate();
        var gun = new Item
        {
            Id = new MongoId(), ParentId = bag.Id.ToString(), SlotId = "mod_backpack_weapon", Template = gunTemplate
        };
        var attachment = new Item
        {
            Id = new MongoId(), ParentId = gun.Id.ToString(), SlotId = "mod_scope", Template = attachmentTemplate
        };
        f.Items.Add(gun);
        f.Items.Add(attachment);

        var saved = f.Capture();
        var loaded = f.Load(saved);
        var captured = loaded.Gear!.Slots["Backpack"];
        check(captured.Any(i => i.Id == bag.Id) &&
              captured.Any(i => i.Id == gun.Id && i.SlotId == "mod_backpack_weapon") &&
              captured.Any(i => i.Id == attachment.Id && i.ParentId == gun.Id.ToString()),
            "mod backpack weapon and attachment captured under Backpack");
        check(loaded.Gear!.Slots[Options.CustomSlots].Count == 0,
            "backpack child mod slot is not treated as a custom equipment-root slot");

        bag.ParentId = f.StashId;
        bag.SlotId = "hideout";
        await f.Plan(f.Load(saved), Options.All);

        var restoredBag = f.Slot("Backpack");
        var restoredGun = f.Items.Single(i =>
            i.ParentId == restoredBag.Id.ToString() && i.SlotId == "mod_backpack_weapon");
        var restoredAttachment = f.Items.Single(i =>
            i.ParentId == restoredGun.Id.ToString() && i.SlotId == "mod_scope");
        check(restoredBag.Id != bag.Id && restoredGun.Id != gun.Id && restoredAttachment.Id != attachment.Id,
            "modded backpack slot tree restored with new IDs after stash collision");
        check(restoredGun.ParentId == restoredBag.Id.ToString() &&
              restoredGun.SlotId == "mod_backpack_weapon" &&
              restoredGun.Template == gunTemplate &&
              restoredAttachment.ParentId == restoredGun.Id.ToString() &&
              restoredAttachment.SlotId == "mod_scope" &&
              restoredAttachment.Template == attachmentTemplate,
            "modded backpack gun and attachment keep slot IDs and parent chain on restore");
        check(f.UniqueIds(), "modded backpack slot restore keeps all item IDs unique");
    }

    private static async Task ExtraSpecialSlots(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        // Capture categorizes extra special sockets separately from vanilla special slots.
        var captureSetup = CreateSpecialSetup(json, standard);
        var captureShot = captureSetup.F.Capture();
        var captureLoaded = captureSetup.F.Load(captureShot);
        var customIds = captureLoaded.Gear!.Slots[Options.CustomSlots].Select(i => i.Id).ToHashSet();
        var expectedCustom = captureSetup.Extra.Append(captureSetup.Nested).Select(i => i.Id).ToHashSet();
        check(customIds.SetEquals(expectedCustom) && customIds.Count == expectedCustom.Count,
            "extra special slots and their contents captured under CustomSlots");
        check(captureSetup.Known.Select(k => k.Id).All(id => !customIds.Contains(id)),
            "vanilla special slots are not duplicated into CustomSlots");
        check(captureSetup.Known.All(k => captureLoaded.Gear!.Slots[k.SlotId!].Select(i => i.Id).ToHashSet().SetEquals([k.Id])),
            "vanilla SpecialSlot1-3 remain separate captured sections");
        check(captureSetup.Pocket != null && captureLoaded.Gear!.Slots[Options.Pockets].All(i =>
                captureSetup.Extra.Concat(captureSetup.Known).All(s => s.Id != i.Id)),
            "Pockets section excludes independently selectable special slots");

        // Pockets-only restore preserves extra special roots and reparents them to the restored pocket.
        var pocketsOnly = CreateSpecialSetup(json, standard);
        var pocketsShot = pocketsOnly.F.Capture();
        var currentPocketId = new MongoId();
        foreach (var child in pocketsOnly.F.Items
                     .Where(i => string.Equals(i.ParentId, pocketsOnly.Pocket.Id.ToString(), StringComparison.OrdinalIgnoreCase))
                     .ToList())
            child.ParentId = currentPocketId.ToString();
        pocketsOnly.Pocket.Id = currentPocketId;
        pocketsOnly.Extra[0].Upd = new Upd { StackObjectsCount = 7 };
        pocketsOnly.Extra[0].ExtensionData!["current"] = "kept";
        await pocketsOnly.F.Plan(pocketsOnly.F.Load(pocketsShot), [Options.Pockets]);

        var restoredPocket = pocketsOnly.F.Slot(Options.Pockets);
        check(restoredPocket.Id != currentPocketId &&
              pocketsOnly.Known.Concat(pocketsOnly.Extra).All(s =>
                  pocketsOnly.F.Items.Count(i => i.Id == s.Id) == 1 &&
                  pocketsOnly.F.Items.Single(i => i.Id == s.Id).ParentId == restoredPocket.Id.ToString()),
            "pockets-only restore preserves and reparents custom special slot roots to the new pocket");
        var preservedExtra = pocketsOnly.F.Items.Single(i => i.Id == pocketsOnly.Extra[0].Id);
        var preservedNested = pocketsOnly.F.Items.Single(i => i.Id == pocketsOnly.Nested.Id);
        check(preservedExtra.Upd!.StackObjectsCount == 7 &&
              preservedExtra.ExtensionData!["current"]?.ToString() == "kept" &&
              preservedNested.ParentId == pocketsOnly.Extra[1].Id.ToString(),
            "pockets-only restore preserves unselected custom special slot contents");

        // CustomSlots-only restore attaches extra special roots to the current pocket with fresh IDs.
        var customOnly = CreateSpecialSetup(json, standard);
        var customShot = customOnly.F.Capture();
        var originalSlots = customOnly.Extra.Select(e => e.SlotId!).ToArray();
        var originalIds = customOnly.Extra.Select(e => e.Id).ToArray();
        foreach (var root in customOnly.Extra)
        {
            root.ParentId = customOnly.F.StashId;
            root.SlotId = "hideout";
        }
        await customOnly.F.Plan(customOnly.F.Load(customShot), [Options.CustomSlots]);
        var currentPocket = customOnly.F.Pocket;
        var restoredExtras = customOnly.Extra.Select((e, index) => customOnly.F.Items.Single(i =>
            i.ParentId == currentPocket.Id.ToString() && i.SlotId == originalSlots[index])).ToArray();
        check(restoredExtras.Length == 3 &&
              restoredExtras.All(i => originalIds.All(old => old != i.Id)) &&
              restoredExtras.Select(i => i.Id).Distinct().Count() == 3,
            "customSlots-only restore gives extra special items new IDs under the current pocket");
        check(restoredExtras.Select(i => i.SlotId).SequenceEqual(originalSlots),
            "customSlots-only restore keeps original SlotId of extra special items");
        var restoredNested = customOnly.F.Items.Single(i =>
            i.Id != customOnly.Nested.Id &&
            i.ParentId == restoredExtras[1].Id.ToString() &&
            i.SlotId == "mod_special_nested");
        check(restoredNested.ParentId == restoredExtras[1].Id.ToString() &&
              customOnly.F.UniqueIds(),
            "customSlots-only restore keeps nested special slot tree and unique IDs");

        // Pockets + CustomSlots restore attaches custom specials to the newly mapped pocket ID.
        var both = CreateSpecialSetup(json, standard);
        var bothShot = both.F.Capture();
        var capturedPocketId = both.Pocket.Id;
        var replacedPocketId = new MongoId();
        foreach (var child in both.F.Items
                     .Where(i => string.Equals(i.ParentId, capturedPocketId.ToString(), StringComparison.OrdinalIgnoreCase))
                     .ToList())
            child.ParentId = replacedPocketId.ToString();
        both.Pocket.Id = replacedPocketId;
        var blockerTemplate = both.F.NewTemplate();
        var blocker = new Item
        {
            Id = capturedPocketId, ParentId = both.F.StashId, SlotId = "hideout", Template = blockerTemplate
        };
        both.F.Items.Add(blocker);
        await both.F.Plan(both.F.Load(bothShot), [Options.Pockets, Options.CustomSlots]);
        var mappedPocket = both.F.Slot(Options.Pockets);
        check(mappedPocket.Id != capturedPocketId && mappedPocket.Id != replacedPocketId &&
              mappedPocket.Id != blocker.Id,
            "pockets and customSlots restore maps pocket to a fresh ID on collision");
        var mappedExtras = both.Extra.Select(e => both.F.Items.Single(i =>
            i.ParentId == mappedPocket.Id.ToString() && i.SlotId == e.SlotId)).ToArray();
        check(mappedExtras.Length == both.Extra.Length &&
              mappedExtras.All(i => i.ParentId == mappedPocket.Id.ToString()) &&
              mappedExtras.Select(i => i.SlotId).SequenceEqual(both.Extra.Select(e => e.SlotId)),
            "combined restore attaches extra special items to the newly mapped pocket");
        var mappedNested = both.F.Items.Single(i =>
            i.ParentId == mappedExtras[1].Id.ToString() && i.SlotId == "mod_special_nested");
        check(mappedNested.Template != default && both.F.UniqueIds(),
            "combined restore keeps extra special nested tree intact with unique IDs");

        // Empty CustomSlots capture clears a custom special slot added later.
        var empty = ModdedFixture.Create(json, standard);
        var pocket = empty.Pocket;
        var vanillaSpecial = empty.Add(pocket, "SpecialSlot1", empty.NewTemplate());
        var emptyShot = empty.Capture();
        var emptyLoaded = empty.Load(emptyShot);
        check(emptyLoaded.Gear!.Slots[Options.CustomSlots].Count == 0,
            "empty CustomSlots section captured when no modded slots exist");
        var lateSpecial = empty.Add(pocket, "SpecialSlot4", empty.NewTemplate());
        var lateNested = empty.Add(lateSpecial, "mod_nested", empty.NewTemplate());
        await empty.Plan(empty.Load(emptyShot), [Options.CustomSlots]);
        check(empty.Items.All(i => i.Id != lateSpecial.Id && i.Id != lateNested.Id) &&
              empty.Items.Any(i => i.Id == vanillaSpecial.Id),
            "restoring an empty CustomSlots section clears later custom special slot items");

        // Excluded standard slots never enter CustomSlots; ArmBand has its own section.
        var excluded = ModdedFixture.Create(json, standard);
        var armBand = excluded.Add(excluded.EquipmentId, Options.ArmBand, excluded.NewTemplate());
        var armBandChild = excluded.Add(armBand, "mod_arm_content", excluded.NewTemplate());
        var dogtag = excluded.Add(excluded.EquipmentId, "Dogtag", excluded.NewTemplate());
        var scabbard = excluded.Slot("Scabbard");
        var excludedShot = excluded.Capture();
        var excludedLoaded = excluded.Load(excludedShot);
        check(excludedLoaded.Gear!.Slots[Options.CustomSlots].Count == 0 &&
              excludedLoaded.Gear!.Slots[Options.CustomSlots].All(i =>
                  i.Id != armBand.Id && i.Id != armBandChild.Id && i.Id != dogtag.Id && i.Id != scabbard.Id),
            "ArmBand, Dogtag and Scabbard items stay out of CustomSlots");
        check(excludedLoaded.Gear!.Slots[Options.ArmBand].Select(i => i.Id).ToHashSet()
                .SetEquals([armBand.Id, armBandChild.Id]),
            "ArmBand item and nested contents captured under their own section");
    }

    private static async Task CustomEquipmentRootSlot(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var beltTemplate = f.NewTemplate();
        var containerTemplate = f.NewTemplate();
        var nestedTemplate = f.NewTemplate();
        var belt = f.Add(f.EquipmentId, "Belt", beltTemplate);
        var container = f.Add(belt, "main", containerTemplate);
        var nested = f.Add(container, "mod_nested", nestedTemplate);

        var saved = f.Capture();
        var loaded = f.Load(saved);
        check(loaded.Gear!.Slots[Options.CustomSlots].Select(i => i.Id).ToHashSet()
                .SetEquals([belt.Id, container.Id, nested.Id]),
            "custom equipment-root slot and nested container tree captured under CustomSlots");

        belt.ParentId = f.StashId;
        belt.SlotId = "hideout";
        await f.Plan(f.Load(saved), Options.All);
        var restoredBelt = f.Items.Single(i => i.ParentId == f.EquipmentId && i.SlotId == "Belt");
        var restoredContainer = f.Items.Single(i =>
            i.ParentId == restoredBelt.Id.ToString() && i.SlotId == "main");
        var restoredNested = f.Items.Single(i =>
            i.ParentId == restoredContainer.Id.ToString() && i.SlotId == "mod_nested");
        check(restoredBelt.Id != belt.Id && restoredBelt.Template == beltTemplate &&
              restoredBelt.SlotId == "Belt" && restoredBelt.ParentId == f.EquipmentId,
            "custom equipment-root slot restored at equipment root with SlotId and new ID");
        check(restoredContainer.Id != container.Id && restoredNested.Id != nested.Id &&
              restoredContainer.ParentId == restoredBelt.Id.ToString() &&
              restoredNested.ParentId == restoredContainer.Id.ToString() &&
              restoredNested.Template == nestedTemplate && f.UniqueIds(),
            "custom equipment-root slot nested tree restored with new IDs and parent links");

        var untouched = ModdedFixture.Create(json, standard);
        var keepBelt = untouched.Add(untouched.EquipmentId, "Belt", untouched.NewTemplate());
        var keepContainer = untouched.Add(keepBelt, "main", untouched.NewTemplate());
        var keepNested = untouched.Add(keepContainer, "mod_nested", untouched.NewTemplate());
        var untouchedShot = untouched.Capture();
        keepNested.Upd = new Upd { StackObjectsCount = 5 };
        await untouched.Plan(untouched.Load(untouchedShot), ["Backpack"]);
        var beltAfter = untouched.Items.Single(i => i.Id == keepBelt.Id);
        var containerAfter = untouched.Items.Single(i => i.Id == keepContainer.Id);
        var nestedAfter = untouched.Items.Single(i => i.Id == keepNested.Id);
        check(untouched.Items.Count(i => i.Id == keepBelt.Id) == 1 &&
              beltAfter.ParentId == untouched.EquipmentId && beltAfter.SlotId == "Belt" &&
              containerAfter.ParentId == keepBelt.Id.ToString() &&
              nestedAfter.ParentId == keepContainer.Id.ToString() &&
              nestedAfter.Upd!.StackObjectsCount == 5,
            "custom equipment-root slot tree stays untouched when CustomSlots is unselected");
    }

    private static async Task PackNStrapArmBand(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        BeltSetup CreateBelt()
        {
            var f = ModdedFixture.Create(json, standard);
            var belt = f.Add(f.EquipmentId, Options.ArmBand, f.NewTemplate());
            var itemCase = f.Add(belt, "main", f.NewTemplate());
            itemCase.Location = new ItemLocation { X = 0, Y = 0, Rotation = false };
            var caseItem = f.Add(itemCase, "main", f.NewTemplate());
            caseItem.Location = new ItemLocation { X = 2, Y = 1, Rotation = true };
            caseItem.Upd = new Upd { StackObjectsCount = 1 };
            caseItem.ExtensionData!["wttField"] = "inside";
            var weapon = f.Add(belt, "GridView (1)", f.NewTemplate());
            weapon.Location = new ItemLocation { X = 0, Y = 0, Rotation = false };
            var scope = f.Add(weapon, "mod_scope", f.NewTemplate());
            var scopeMod = f.Add(scope, "mod_scope_mod", f.NewTemplate());
            var ammo = f.Add(belt, "main", f.NewTemplate());
            ammo.Location = new ItemLocation { X = 3, Y = 2, Rotation = true };
            ammo.Upd = new Upd { StackObjectsCount = 60 };
            ammo.ExtensionData!["wttStack"] = "keep";
            var modSlot = f.Add(belt, "mod_belt_slot", f.NewTemplate());
            var modSlotChild = f.Add(modSlot, "mod_belt_nested", f.NewTemplate());
            return new BeltSetup(f, belt, itemCase, caseItem, weapon, scope, scopeMod, ammo,
                modSlot, modSlotChild, f.Capture());
        }

        var captured = CreateBelt();
        var capturedIds = captured.All().Select(i => i.Id).ToHashSet();
        var loaded = captured.F.Load(captured.Saved);
        var armBand = loaded.Gear!.Slots[Options.ArmBand];
        check(armBand.Select(i => i.Id).ToHashSet().SetEquals(capturedIds) &&
              armBand.Count == capturedIds.Count,
            "WTT belt with multiple grids and nested contents captured under ArmBand");
        check(loaded.Gear!.Slots[Options.CustomSlots].Count == 0 &&
              loaded.Gear.Slots[Options.Pockets].All(i => !capturedIds.Contains(i.Id)),
            "WTT belt and nested mod slots stay out of CustomSlots and Pockets");
        var savedAmmo = armBand.Single(i => i.Id == captured.Ammo.Id);
        check(IntProp(savedAmmo.Location, json, "x") == 3 && IntProp(savedAmmo.Location, json, "y") == 2 &&
              savedAmmo.Upd!.StackObjectsCount == 60 &&
              savedAmmo.ExtensionData!["wttStack"]?.ToString() == "keep",
            "WTT nested ammo location, stack count and custom field captured");

        var lost = CreateBelt();
        var lostShot = lost.F.Load(lost.Saved);
        var lostOldIds = lost.All().Select(i => i.Id).ToHashSet();
        Item Restored(BeltSetup setup, Item original, HashSet<MongoId> oldIds) =>
            setup.F.Items.Single(i => i.Template == original.Template && !oldIds.Contains(i.Id));
        lost.Belt.ParentId = lost.F.StashId;
        lost.Belt.SlotId = "hideout";
        await lost.F.Plan(lostShot, Options.All);
        var restoredRoot = lost.F.Slot(Options.ArmBand);
        var restoredCase = Restored(lost, lost.Case, lostOldIds);
        var restoredCaseItem = Restored(lost, lost.CaseItem, lostOldIds);
        var restoredWeapon = Restored(lost, lost.Weapon, lostOldIds);
        var restoredScope = Restored(lost, lost.Scope, lostOldIds);
        var restoredScopeMod = Restored(lost, lost.ScopeMod, lostOldIds);
        var restoredAmmo = Restored(lost, lost.Ammo, lostOldIds);
        var restoredModSlot = Restored(lost, lost.ModSlot, lostOldIds);
        var restoredModSlotChild = Restored(lost, lost.ModSlotChild, lostOldIds);
        check(lost.F.Items.Count(i => i.ParentId == lost.F.EquipmentId && i.SlotId == Options.ArmBand) == 1 &&
              restoredRoot.ParentId == lost.F.EquipmentId && restoredRoot.SlotId == Options.ArmBand &&
              restoredRoot.Template == lost.Belt.Template && restoredRoot.Id != lost.Belt.Id,
            "lost ArmBand belt recreated at equipment root with SlotId ArmBand and fresh ID");
        check(restoredCase.ParentId == restoredRoot.Id.ToString() && restoredCase.SlotId == "main" &&
              restoredCaseItem.ParentId == restoredCase.Id.ToString() && restoredCaseItem.SlotId == "main" &&
              restoredWeapon.ParentId == restoredRoot.Id.ToString() && restoredWeapon.SlotId == "GridView (1)" &&
              restoredScope.ParentId == restoredWeapon.Id.ToString() && restoredScope.SlotId == "mod_scope" &&
              restoredScopeMod.ParentId == restoredScope.Id.ToString() &&
              restoredModSlot.ParentId == restoredRoot.Id.ToString() &&
              restoredModSlot.SlotId == "mod_belt_slot" &&
              restoredModSlotChild.ParentId == restoredModSlot.Id.ToString(),
            "WTT belt multiple grids, case, weapon attachments and mod slot tree restored with parent links");
        var restoredIds = new[]
        {
            restoredRoot.Id, restoredCase.Id, restoredCaseItem.Id, restoredWeapon.Id, restoredScope.Id,
            restoredScopeMod.Id, restoredAmmo.Id, restoredModSlot.Id, restoredModSlotChild.Id
        };
        check(lost.F.Items.Single(i => i.Id == lost.Belt.Id).ParentId == lost.F.StashId &&
              lostOldIds.All(old => restoredIds.All(id => id != old)) &&
              restoredIds.Distinct().Count() == restoredIds.Length &&
              restoredCaseItem.Upd!.StackObjectsCount == 1 &&
              restoredCaseItem.ExtensionData!["wttField"]?.ToString() == "inside" &&
              restoredAmmo.ParentId == restoredRoot.Id.ToString() &&
              IntProp(restoredAmmo.Location, json, "x") == 3 && IntProp(restoredAmmo.Location, json, "y") == 2 &&
              restoredAmmo.Upd!.StackObjectsCount == 60 &&
              restoredAmmo.ExtensionData!["wttStack"]?.ToString() == "keep" &&
              lost.F.UniqueIds(),
            "stash ID collisions remap every nested belt item uniquely with fields preserved");

        // A different belt currently equipped is replaced entirely.
        var replaced = CreateBelt();
        var replacedShot = replaced.F.Load(replaced.Saved);
        var replacedOldIds = replaced.All().Select(i => i.Id).ToHashSet();
        replaced.Belt.ParentId = replaced.F.StashId;
        replaced.Belt.SlotId = "hideout";
        var currentBelt = replaced.F.Add(replaced.F.EquipmentId, Options.ArmBand, replaced.F.NewTemplate());
        var currentGrid = replaced.F.Add(currentBelt, "main", replaced.F.NewTemplate());
        var currentNested = replaced.F.Add(currentGrid, "mod_current_child", replaced.F.NewTemplate());
        var removedCurrentIds = new[] { currentBelt.Id, currentGrid.Id, currentNested.Id };
        await replaced.F.Plan(replacedShot, Options.All);
        var replacedRoot = replaced.F.Slot(Options.ArmBand);
        var replacedCase = Restored(replaced, replaced.Case, replacedOldIds);
        var replacedCaseItem = Restored(replaced, replaced.CaseItem, replacedOldIds);
        var replacedAmmo = Restored(replaced, replaced.Ammo, replacedOldIds);
        check(removedCurrentIds.All(old => replaced.F.Items.All(i => i.Id != old)) &&
              replacedRoot.Id != replaced.Belt.Id && replacedRoot.Template == replaced.Belt.Template &&
              replacedCase.ParentId == replacedRoot.Id.ToString() &&
              replacedCaseItem.ParentId == replacedCase.Id.ToString() &&
              replacedAmmo.ParentId == replacedRoot.Id.ToString() &&
              replacedOldIds.All(old => new[]
              {
                  replacedRoot.Id, replacedCase.Id, replacedCaseItem.Id, replacedAmmo.Id
              }.All(id => id != old)) &&
              replaced.F.UniqueIds(),
            "restoring ArmBand replaces the current belt tree and removes its old children");
        check(replaced.F.Items.Single(i => i.Id == replaced.Belt.Id).ParentId == replaced.F.StashId,
            "old belt copy in the stash stays untouched");

        var empty = ModdedFixture.Create(json, standard);
        var emptyShot = empty.Capture([Options.ArmBand]);
        var emptyLoaded = empty.Load(emptyShot);
        check(emptyLoaded.Gear!.Slots[Options.ArmBand].Count == 0 &&
              emptyLoaded.Saved.Contains(Options.ArmBand),
            "empty ArmBand section captured when the slot is empty");
        var lateBelt = empty.Add(empty.EquipmentId, Options.ArmBand, empty.NewTemplate());
        var lateChild = empty.Add(lateBelt, "main", empty.NewTemplate());
        var lateNested = empty.Add(lateChild, "mod_late", empty.NewTemplate());
        var bagIdBefore = empty.Slot("Backpack").Id;
        await empty.Plan(emptyLoaded, [Options.ArmBand]);
        check(empty.Items.All(i => i.Id != lateBelt.Id && i.Id != lateChild.Id && i.Id != lateNested.Id) &&
              empty.Items.Any(i => i.Id == bagIdBefore),
            "restoring empty ArmBand section clears late belt and nested contents");

        var untouched = CreateBelt();
        var bag = untouched.F.Slot("Backpack");
        var bagChild = untouched.F.Items.First(i =>
            i.ParentId == bag.Id.ToString() && i.Upd?.StackObjectsCount != null);
        var bagChildCount = bagChild.Upd!.StackObjectsCount;
        var untouchedShot = untouched.F.Capture();
        var untouchedLoaded = untouched.F.Load(untouchedShot);
        untouched.Ammo.Upd!.StackObjectsCount = 1;
        untouched.CaseItem.ExtensionData!["wttField"] = "changed";
        bagChild.Upd.StackObjectsCount = 11;
        await untouched.F.Plan(untouchedLoaded, ["Backpack"]);
        var restoredBag = untouched.F.Slot("Backpack");
        var restoredBagChild = untouched.F.Items.Single(i =>
            i.ParentId == restoredBag.Id.ToString() && i.Template == bagChild.Template);
        check(untouched.F.Items.Single(i => i.Id == untouched.Belt.Id).ParentId == untouched.F.EquipmentId &&
              untouched.F.Items.Single(i => i.Id == untouched.Case.Id).ParentId == untouched.Belt.Id.ToString() &&
              untouched.F.Items.Single(i => i.Id == untouched.Ammo.Id).Upd!.StackObjectsCount == 1 &&
              untouched.F.Items.Single(i => i.Id == untouched.CaseItem.Id).ExtensionData!["wttField"]?.ToString() == "changed",
            "unselected ArmBand belt and nested contents stay untouched");
        check(restoredBagChild.Upd!.StackObjectsCount == bagChildCount,
            "selected Backpack restores while ArmBand is unselected");

        var missing = CreateBelt();
        var missingShot = missing.F.Load(missing.Saved);
        var beforeMissing = json.Serialize(missing.F.Profile);
        var rejected = false;
        try
        {
            await missing.F.Plan(missingShot, Options.All, id => id != missing.CaseItem.Template);
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }
        check(rejected && beforeMissing == json.Serialize(missing.F.Profile),
            "missing nested belt item template rejects restore without changing the profile");

        var legacy = CreateBelt();
        var legacyKeys = Options.All.Where(k => k != Options.ArmBand).ToHashSet();
        var legacyShot = legacy.F.Capture(legacyKeys);
        var legacyLoaded = legacy.F.Load(legacyShot);
        check(!legacyLoaded.Saved.Contains(Options.ArmBand) &&
              !legacyLoaded.Gear!.Slots.ContainsKey(Options.ArmBand),
            "legacy snapshot without ArmBand stores no ArmBand payload");
        legacy.Ammo.Upd!.StackObjectsCount = 4;
        legacy.CaseItem.ExtensionData!["wttField"] = "later";
        await legacy.F.Plan(legacy.F.Load(legacyShot), legacyKeys);
        check(legacy.F.Items.Single(i => i.Id == legacy.Belt.Id).ParentId == legacy.F.EquipmentId &&
              legacy.F.Items.Single(i => i.Id == legacy.Ammo.Id).Upd!.StackObjectsCount == 4 &&
              legacy.F.Items.Single(i => i.Id == legacy.CaseItem.Id).ExtensionData!["wttField"]?.ToString() == "later" &&
              legacy.F.UniqueIds(),
            "legacy snapshot restore leaves current ArmBand belt untouched");

        var refs = CreateBelt();
        var refsOldIds = refs.All().Select(i => i.Id).ToHashSet();
        var inv = refs.F.Pmc.Inventory!;
        inv.FastPanel = new() { ["Item4"] = refs.Ammo.Id };
        inv.FavoriteItems = [refs.CaseItem.Id];
        refs.F.Pmc.InsuredItems = [new InsuredItem { ItemId = refs.ModSlot.Id, TId = new MongoId() }];
        refs.F.Pmc.CheckedChambers = [refs.Scope.Id.ToString()];
        refs.F.Pmc.CheckedMagazines = new() { [refs.Weapon.Id.ToString()] = 42 };
        var refShot = refs.F.Capture();
        var refLoaded = refs.F.Load(refShot);
        check(refLoaded.Gear!.Binds["Item4"] == refs.Ammo.Id &&
              refLoaded.Gear.Favorites.SequenceEqual([refs.CaseItem.Id]) &&
              refLoaded.Gear.Insurance.Any(i => i.ItemId == refs.ModSlot.Id) &&
              refLoaded.Gear.Chambers.SequenceEqual([refs.Scope.Id.ToString()]) &&
              refLoaded.Gear.Magazines.TryGetValue(refs.Weapon.Id.ToString(), out var savedMagazine) &&
              savedMagazine == 42,
            "nested belt item references captured in snapshot");
        refs.Belt.ParentId = refs.F.StashId;
        refs.Belt.SlotId = "hideout";
        inv.FastPanel!.Clear();
        inv.FavoriteItems = [];
        refs.F.Pmc.InsuredItems = [];
        refs.F.Pmc.CheckedChambers = [];
        refs.F.Pmc.CheckedMagazines = new();
        await refs.F.Plan(refs.F.Load(refShot), Options.All);
        var refRoot = refs.F.Slot(Options.ArmBand);
        var refAmmo = Restored(refs, refs.Ammo, refsOldIds);
        var refCaseItem = Restored(refs, refs.CaseItem, refsOldIds);
        var refModSlot = Restored(refs, refs.ModSlot, refsOldIds);
        var refScope = Restored(refs, refs.Scope, refsOldIds);
        var refWeapon = Restored(refs, refs.Weapon, refsOldIds);
        check(refAmmo.ParentId == refRoot.Id.ToString() && refAmmo.Id != refs.Ammo.Id &&
              inv.FastPanel!.TryGetValue("Item4", out var bound) && bound == refAmmo.Id &&
              inv.FavoriteItems!.SequenceEqual([refCaseItem.Id]) &&
              refs.F.Pmc.InsuredItems!.Any(i => i.ItemId == refModSlot.Id) &&
              refs.F.Pmc.CheckedChambers!.SequenceEqual([refScope.Id.ToString()]) &&
              refs.F.Pmc.CheckedMagazines!.Count == 1 &&
              refs.F.Pmc.CheckedMagazines.TryGetValue(refWeapon.Id.ToString(), out var restoredMagazine) &&
              restoredMagazine == 42,
            "nested belt item references remap to restored IDs");
        check(inv.FastPanel!.Values.All(id => id != refs.Ammo.Id) &&
              inv.FavoriteItems!.All(id => id != refs.CaseItem.Id) &&
              refs.F.Pmc.InsuredItems!.All(i => i.ItemId != refs.ModSlot.Id) &&
              refs.F.Pmc.CheckedChambers!.All(x => x != refs.Scope.Id.ToString()) &&
              !refs.F.Pmc.CheckedMagazines!.ContainsKey(refs.Weapon.Id.ToString()) &&
              refs.F.UniqueIds(),
            "old nested belt IDs are removed from restored references");
    }

    private static async Task CustomItemsAndContainers(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var containerTemplate = f.NewTemplate();
        var gridTemplate = f.NewTemplate();
        var slotTemplate = f.NewTemplate();
        check(new[] { containerTemplate, gridTemplate, slotTemplate }.All(f.Table.Items.ContainsKey),
            "modded item templates are registered in the TemplateTable dictionary");

        var container = f.Add(f.EquipmentId, "ModContainer", containerTemplate);
        var gridItem = f.Add(container, "61afb620726b3782be0c8803", gridTemplate);
        gridItem.Location = new ItemLocation { X = 14, Y = 9, Rotation = true };
        gridItem.Upd = new Upd { StackObjectsCount = 3 };
        gridItem.Upd.ExtensionData!["modStat"] = 42;
        var slotChild = f.Add(gridItem, "mod_custom_slot", slotTemplate);

        var saved = f.Capture();
        var loaded = f.Load(saved);
        var captured = loaded.Gear!.Slots[Options.CustomSlots];
        check(captured.Select(i => i.Id).ToHashSet().SetEquals([container.Id, gridItem.Id, slotChild.Id]),
            "modded container, custom grid item and custom slot child captured under CustomSlots");
        var savedGrid = captured.Single(i => i.Id == gridItem.Id);
        check(IntProp(savedGrid.Location, json, "x") == 14 &&
              IntProp(savedGrid.Location, json, "y") == 9 &&
              savedGrid.SlotId == "61afb620726b3782be0c8803" &&
              savedGrid.Upd!.ExtensionData!["modStat"]?.ToString() == "42",
            "capture preserves modded grid slot ID, location and custom update field");

        var beforeMissing = json.Serialize(f.Profile);
        var rejected = false;
        try
        {
            await f.Load(saved).Plan(f.Profile, Options.All, id => id != gridTemplate)
                .Commit(() => Task.CompletedTask);
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }
        check(rejected && beforeMissing == json.Serialize(f.Profile),
            "missing modded item template rejects restore without changing the profile");

        container.ParentId = f.StashId;
        container.SlotId = "hideout";
        await f.Plan(f.Load(saved), Options.All);
        var restoredContainer = f.Items.Single(i =>
            i.ParentId == f.EquipmentId && i.SlotId == "ModContainer");
        var restoredGrid = f.Items.Single(i =>
            i.ParentId == restoredContainer.Id.ToString() && i.SlotId == "61afb620726b3782be0c8803");
        var restoredSlotChild = f.Items.Single(i =>
            i.ParentId == restoredGrid.Id.ToString() && i.SlotId == "mod_custom_slot");
        check(restoredContainer.Id != container.Id && restoredContainer.Template == containerTemplate &&
              restoredGrid.Id != gridItem.Id && restoredGrid.Template == gridTemplate &&
              restoredSlotChild.Id != slotChild.Id && restoredSlotChild.Template == slotTemplate,
            "modded container restore accepts present templates and gives new IDs");
        check(IntProp(restoredGrid.Location, json, "x") == 14 &&
              IntProp(restoredGrid.Location, json, "y") == 9 &&
              restoredGrid.Upd!.ExtensionData!["modStat"]?.ToString() == "42",
            "restore preserves modded grid location coordinates and custom update field");
        check(restoredSlotChild.ParentId == restoredGrid.Id.ToString() &&
              restoredSlotChild.SlotId == "mod_custom_slot" &&
              f.UniqueIds(),
            "restore preserves custom slot child and nested modded item tree");
    }

    private static async Task CustomTraderQuestsAndRepeatables(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var customTrader = new MongoId();
        var mainCustom = MakeQuest();
        mainCustom.ExtensionData!["modQuestField"] = "saved";
        var dailyRef = MakeQuest();
        dailyRef.ExtensionData!["modDailyField"] = "daily";
        var weeklyRef = MakeQuest();
        weeklyRef.ExtensionData!["modWeeklyField"] = "weekly";
        var scavCustom = MakeQuest();
        scavCustom.ExtensionData!["modScavField"] = "scav";
        p.Quests = [mainCustom, dailyRef, weeklyRef, scavCustom];
        p.RepeatableQuests =
        [
            Group("Daily_Ref", dailyRef, "Pmc"),
            Group("Weekly_Ref", weeklyRef, "Pmc"),
            Group("Custom_Scav_Ref", scavCustom, "Scav", QuestStatusEnum.AvailableForFinish)
        ];
        var achievement = new MongoId();
        p.TaskConditionCounters = p.Quests.Select(q => q.QId).Append(achievement)
            .ToDictionary(x => x, x => new TaskConditionCounter { Id = x, SourceId = x, Value = 2 });
        p.Variables = new() { [mainCustom.QId] = 11, [dailyRef.QId] = 12, [weeklyRef.QId] = 13 };
        var dialogueId = new MongoId();
        var nodeId = new MongoId();
        var dialogue = new NodePathTraveled
        {
            TraderId = customTrader, DialogueId = dialogueId, NodeId = nodeId
        };
        dialogue.ExtensionData!["modDialogue"] = "saved";
        f.Profile.DialogueProgress = [dialogue];

        var saved = f.Capture();
        var loaded = f.Load(saved);
        var tasks = loaded.Tasks!;
        check(tasks.Recurring.ToHashSet().SetEquals([dailyRef.QId, weeklyRef.QId]),
            "custom Daily_Ref and Weekly_Ref repeatables captured as PMC periods");
        check(!saved.Contains(scavCustom.QId.ToString()),
            "custom Scav repeatables excluded from capture");
        var savedMain = tasks.Status!.Single(q => q.QId == mainCustom.QId);
        check(savedMain.ExtensionData!["modQuestField"]?.ToString() == "saved" &&
              savedMain.StatusTimers![QuestStatusEnum.AvailableForFinish] == 99 &&
              tasks.Completed![mainCustom.QId].Single() == "first" &&
              tasks.Counters!.ContainsKey(mainCustom.QId) &&
              !tasks.Counters!.ContainsKey(scavCustom.QId),
            "custom quest status, timers, conditions and counters captured");
        check(tasks.Variables![mainCustom.QId] == 11 &&
              tasks.Dialogue!.Single(d => d.NodeId == nodeId).ExtensionData!["modDialogue"]?.ToString() == "saved",
            "custom quest variables and dialogue captured");

        foreach (var q in p.Quests)
        {
            q.Status = QuestStatusEnum.Fail;
            q.CompletedConditions = ["changed"];
            q.StatusTimers = new() { [QuestStatusEnum.Fail] = 500 };
            q.ExtensionData!["modQuestField"] = "changed";
            q.ExtensionData!["modDailyField"] = "changed";
            q.ExtensionData!["modWeeklyField"] = "changed";
            q.ExtensionData!["modScavField"] = "changed";
        }
        foreach (var group in p.RepeatableQuests)
        {
            var entry = group.ActiveQuests!.Single();
            entry.QuestStatus!.Status = 5;
            entry.SptStatus = QuestStatusEnum.Fail;
        }
        foreach (var counter in p.TaskConditionCounters.Values) counter.Value = 7;
        p.Variables[mainCustom.QId] = 19;
        f.Profile.DialogueProgress =
        [
            new NodePathTraveled { TraderId = customTrader, DialogueId = new MongoId(), NodeId = new MongoId() }
        ];
        var later = MakeQuest();
        p.Quests.Add(later);
        p.TaskConditionCounters[later.QId] = new() { Id = later.QId, SourceId = later.QId, Value = 1 };

        await f.Plan(f.Load(saved), [Options.Quests]);
        var restoredMain = p.Quests.Single(q => q.QId == mainCustom.QId);
        check(restoredMain.Status == QuestStatusEnum.Started &&
              restoredMain.CompletedConditions!.Single() == "first" &&
              restoredMain.ExtensionData!["modQuestField"]?.ToString() == "saved" &&
              restoredMain.StatusTimers![QuestStatusEnum.AvailableForFinish] == 99,
            "custom trader quest status, timers and extension data restored");
        check(p.TaskConditionCounters[mainCustom.QId].Value == 2 &&
              p.Variables[mainCustom.QId] == 11 && p.Variables[dailyRef.QId] == 12 &&
              p.Variables[weeklyRef.QId] == 13 &&
              p.Quests.All(q => q.QId != later.QId) &&
              !p.TaskConditionCounters.ContainsKey(later.QId),
            "custom quest counters and variables restored and added quest removed");
        var restoredDialogue = f.Profile.DialogueProgress!.Single();
        check(restoredDialogue.NodeId == nodeId && restoredDialogue.DialogueId == dialogueId &&
              restoredDialogue.ExtensionData!["modDialogue"]?.ToString() == "saved",
            "custom dialogue progress restored");
        check(new[] { dailyRef.QId, weeklyRef.QId }.All(qid =>
                p.Quests.Single(q => q.QId == qid).Status == QuestStatusEnum.Started &&
                p.Quests.Single(q => q.QId == qid).CompletedConditions!.Single() == "first" &&
                p.TaskConditionCounters[qid].Value == 2 &&
                p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == qid).QuestStatus!.Status == 2 &&
                p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == qid).SptStatus == QuestStatusEnum.Started),
            "custom Daily_Ref and Weekly_Ref status, progress and cycle state restored");
        check(p.Quests.Single(q => q.QId == scavCustom.QId).Status == QuestStatusEnum.Fail &&
              p.Quests.Single(q => q.QId == scavCustom.QId).CompletedConditions!.Single() == "changed" &&
              p.TaskConditionCounters[scavCustom.QId].Value == 7 &&
              p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == scavCustom.QId)
                  .QuestStatus!.Status == 5 &&
              p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == scavCustom.QId)
                  .SptStatus == QuestStatusEnum.Fail,
            "custom Scav repeatables remain untouched by restore");

        var newDay = MakeQuest();
        newDay.Status = QuestStatusEnum.Success;
        newDay.CompletedConditions = ["new"];
        p.Quests.RemoveAll(q => q.QId == dailyRef.QId);
        p.Quests.Add(newDay);
        var dailyIndex = p.RepeatableQuests.FindIndex(g => g.Name == "Daily_Ref");
        p.RepeatableQuests[dailyIndex] = Group("Daily_Ref", newDay, "Pmc", QuestStatusEnum.Success);
        p.TaskConditionCounters.Remove(dailyRef.QId);
        p.TaskConditionCounters[newDay.QId] =
            new() { Id = newDay.QId, SourceId = newDay.QId, Value = 22 };
        await f.Plan(f.Load(saved), [Options.Quests]);
        check(p.Quests.All(q => q.QId != dailyRef.QId) &&
              !p.TaskConditionCounters.ContainsKey(dailyRef.QId) &&
              p.Quests.Single(q => q.QId == newDay.QId).Status == QuestStatusEnum.Success &&
              p.TaskConditionCounters[newDay.QId].Value == 22,
            "rerolled Daily_Ref retained without resurrecting old custom daily");
        check(p.Quests.Single(q => q.QId == scavCustom.QId).Status == QuestStatusEnum.Fail &&
              p.TaskConditionCounters[scavCustom.QId].Value == 7 &&
              p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == scavCustom.QId)
                  .QuestStatus!.Status == 5,
            "custom Scav repeatables stay untouched after custom daily reroll");
    }

    private static async Task LegacySnapshotCompatibility(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());
        var nested = f.Add(belt, "mod_nested", f.NewTemplate());
        nested.ExtensionData!["modMark"] = "belt";
        var special4 = f.Add(f.Pocket, "SpecialSlot4", f.NewTemplate());
        var specialChild = f.Add(special4, "mod_special_nested", f.NewTemplate());
        var legacyKeys = Options.All.Where(k => k != Options.CustomSlots).ToHashSet();

        var saved = f.Capture(legacyKeys);
        var loaded = f.Load(saved);
        check(!loaded.Saved.Contains(Options.CustomSlots) &&
              !loaded.Gear!.Slots.ContainsKey(Options.CustomSlots),
            "legacy snapshot without CustomSlots stores no CustomSlots payload");

        var originalPoints = f.Pmc.Skills!.Points;
        f.Pmc.Skills.Points = originalPoints + 7;
        await f.Plan(f.Load(saved), legacyKeys);
        check(f.Pmc.Skills.Points == originalPoints,
            "legacy snapshot without CustomSlots restores selected sections");

        var beltAfter = f.Items.Single(i => i.Id == belt.Id);
        var nestedAfter = f.Items.Single(i => i.Id == nested.Id);
        var specialAfter = f.Items.Single(i => i.Id == special4.Id);
        var specialChildAfter = f.Items.Single(i => i.Id == specialChild.Id);
        check(beltAfter.ParentId == f.EquipmentId && beltAfter.SlotId == "Belt" &&
              nestedAfter.ParentId == belt.Id.ToString() &&
              nestedAfter.ExtensionData!["modMark"]?.ToString() == "belt" &&
              specialAfter.ParentId == f.Pocket.Id.ToString() && specialAfter.SlotId == "SpecialSlot4" &&
              specialChildAfter.ParentId == special4.Id.ToString() &&
              f.Items.Count(i => i.Id == belt.Id) == 1 &&
              f.UniqueIds(),
            "legacy snapshot restore leaves custom slot items untouched");
    }

    private static async Task CaseInsensitiveItemTree(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        bag.SlotId = "backpack";
        var gunTemplate = f.NewTemplate();
        var attachmentTemplate = f.NewTemplate();
        var specialTemplate = f.NewTemplate();
        var gunId = new MongoId("d1e2f3a4b5c6d7e8f9a0b1c2");
        var gun = new Item
        {
            Id = gunId,
            ParentId = bag.Id.ToString().ToUpperInvariant(),
            SlotId = "mod_backpack_weapon",
            Template = gunTemplate
        };
        var attachment = new Item
        {
            Id = new MongoId("c1d2e3f4a5b6c7d8e9f0a1b2"),
            ParentId = gun.Id.ToString().ToUpperInvariant(),
            SlotId = "mod_attachment",
            Template = attachmentTemplate
        };
        f.Items.Add(gun);
        f.Items.Add(attachment);
        var pocket = f.Pocket;
        var specialId = new MongoId("a1b2c3d4e5f6a7b8c9d0e1f2");
        var special4 = new Item
        {
            Id = specialId,
            ParentId = pocket.Id.ToString(),
            SlotId = "specialslot4",
            Template = specialTemplate
        };
        var specialChild = new Item
        {
            Id = new MongoId("b1c2d3e4f5a6b7c8d9e0f1a2"),
            ParentId = specialId.ToString().ToUpperInvariant(),
            SlotId = "MOD_Child",
            Template = specialTemplate
        };
        f.Items.Add(special4);
        f.Items.Add(specialChild);

        var uppercaseBag = bag.Id.ToString().ToUpperInvariant();
        var roundGun = json.Deserialize<Item>(json.Serialize(gun)!)!;
        check(uppercaseBag != bag.Id.ToString() && roundGun.ParentId == uppercaseBag,
            "uppercase item parent ID survives JSON round trip");

        var saved = f.Capture();
        var loaded = f.Load(saved);
        var backpackItems = loaded.Gear!.Slots["Backpack"];
        check(backpackItems.Any(i => i.Id == bag.Id) &&
              backpackItems.Any(i => i.Id == gun.Id && i.ParentId == uppercaseBag) &&
              backpackItems.Any(i => i.Id == attachment.Id && i.ParentId == gun.Id.ToString().ToUpperInvariant()),
            "case-insensitive item tree captures modded backpack slot children");
        var customItems = loaded.Gear!.Slots[Options.CustomSlots];
        check(customItems.Select(i => i.Id).ToHashSet().SetEquals([special4.Id, specialChild.Id]) &&
              loaded.Gear!.Slots[Options.Pockets].All(i => i.Id != special4.Id),
            "case-insensitive special slot names captured under CustomSlots");

        bag.ParentId = f.StashId;
        bag.SlotId = "hideout";
        special4.ParentId = f.StashId;
        special4.SlotId = "hideout";
        await f.Plan(f.Load(saved), Options.All);
        var restoredBag = f.Items.Single(i =>
            i.ParentId == f.EquipmentId &&
            string.Equals(i.SlotId, "backpack", StringComparison.OrdinalIgnoreCase));
        var restoredGun = f.Items.Single(i =>
            i.ParentId == restoredBag.Id.ToString() && i.SlotId == "mod_backpack_weapon");
        var restoredAttachment = f.Items.Single(i =>
            i.ParentId == restoredGun.Id.ToString() && i.SlotId == "mod_attachment");
        check(restoredBag.Id != bag.Id && restoredGun.Id != gun.Id && restoredAttachment.Id != attachment.Id &&
              restoredGun.ParentId == restoredBag.Id.ToString() &&
              restoredAttachment.ParentId == restoredGun.Id.ToString() &&
              restoredGun.Template == gunTemplate && restoredAttachment.Template == attachmentTemplate,
            "uppercase parent IDs remap to restored backpack tree parents");
        var restoredSpecial = f.Items.Single(i =>
            i.ParentId == f.Pocket.Id.ToString() && i.SlotId == "specialslot4");
        var restoredSpecialChild = f.Items.Single(i =>
            i.ParentId == restoredSpecial.Id.ToString() && i.SlotId == "MOD_Child");
        check(restoredSpecial.Id != special4.Id && restoredSpecial.Template == specialTemplate &&
              restoredSpecialChild.ParentId == restoredSpecial.Id.ToString() &&
              restoredSpecialChild.Template == specialTemplate && f.UniqueIds(),
            "case-insensitive custom special slot tree restored and remapped");
    }

    private static async Task MixedCaseChamberAndMagazineIds(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var itemTemplate = f.NewTemplate();
        var itemId = new MongoId("a1b2c3d4e5f6a7b8c9d0e1f2");
        var item = new Item
        {
            Id = itemId, ParentId = bag.Id.ToString(), SlotId = "mod_chamber_item", Template = itemTemplate
        };
        f.Items.Add(item);
        var upperId = itemId.ToString().ToUpperInvariant();
        f.Pmc.CheckedChambers = [upperId];
        f.Pmc.CheckedMagazines = new() { [upperId] = 5 };

        var saved = f.Capture();
        var loaded = f.Load(saved);
        check(upperId != itemId.ToString() &&
              loaded.Gear!.Chambers.SequenceEqual([upperId]) &&
              loaded.Gear.Magazines.TryGetValue(upperId, out var count) && count == 5,
            "mixed-case chamber and magazine IDs captured in snapshot");

        item.Upd = new Upd { StackObjectsCount = 9 };
        await f.Plan(f.Load(saved), Options.All);
        var restored = f.Items.Single(i => i.Template == itemTemplate);
        check(restored.Id == itemId &&
              f.Pmc.CheckedChambers!.SequenceEqual([itemId.ToString()]) &&
              f.Pmc.CheckedMagazines!.Count == 1 &&
              f.Pmc.CheckedMagazines.TryGetValue(itemId.ToString(), out var restoredCount) &&
              restoredCount == 5 &&
              !f.Pmc.CheckedChambers.Contains(upperId) &&
              !f.Pmc.CheckedMagazines.ContainsKey(upperId),
            "mixed-case chamber and magazine IDs remapped with old entries removed case-insensitively");
    }

    private static async Task CustomRootParentsRoundTrip(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());
        var beltChild = f.Add(belt, "mod_belt_child", f.NewTemplate());
        var special = f.Add(f.Pocket, "SpecialSlot4", f.NewTemplate());

        var saved = f.Capture([Options.Pockets, Options.CustomSlots]);
        var loaded = f.Load(saved);
        var parents = loaded.Gear!.CustomRootParents;
        check(parents != null && parents.Count == 2 &&
              parents.TryGetValue(belt.Id, out var beltPocket) && !beltPocket &&
              parents.TryGetValue(special.Id, out var specialPocket) && specialPocket &&
              !parents.ContainsKey(beltChild.Id),
            "CustomRootParents records equipment and pocket roots across JSON round trip");

        belt.ParentId = f.StashId;
        belt.SlotId = "hideout";
        special.ParentId = f.StashId;
        special.SlotId = "hideout";
        await f.Plan(f.Load(saved), [Options.Pockets, Options.CustomSlots]);
        var restoredBelt = f.Items.Single(i => i.ParentId == f.EquipmentId && i.SlotId == "Belt");
        var restoredChild = f.Items.Single(i =>
            i.ParentId == restoredBelt.Id.ToString() && i.SlotId == "mod_belt_child");
        var restoredSpecial = f.Items.Single(i =>
            i.ParentId == f.Pocket.Id.ToString() && i.SlotId == "SpecialSlot4");
        check(restoredBelt.Id != belt.Id && restoredChild.Id != beltChild.Id && restoredSpecial.Id != special.Id &&
              restoredChild.ParentId == restoredBelt.Id.ToString() && f.UniqueIds(),
            "CustomRootParents restore attaches roots to equipment and pockets with new nested IDs");
    }

    private static async Task SpecialSlotNamedEquipmentRoot(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var rootTemplate = f.NewTemplate();
        var childTemplate = f.NewTemplate();
        var root = f.Add(f.EquipmentId, "SpecialSlotGear", rootTemplate);
        var child = f.Add(root, "mod_gear_child", childTemplate);

        var saved = f.Capture([Options.Pockets, Options.CustomSlots]);
        var loaded = f.Load(saved);
        check(loaded.Gear!.CustomRootParents!.TryGetValue(root.Id, out var pocketRoot) && !pocketRoot &&
              loaded.Gear.Slots[Options.CustomSlots].Any(i => i.Id == root.Id && i.SlotId == "SpecialSlotGear") &&
              loaded.Gear.Slots[Options.Pockets].All(i => i.Id != root.Id),
            "equipment-root slot containing SpecialSlot is captured as equipment root");

        root.ParentId = f.StashId;
        root.SlotId = "hideout";
        await f.Plan(f.Load(saved), [Options.CustomSlots]);
        var restoredRoot = f.Items.Single(i => i.SlotId == "SpecialSlotGear" && i.ParentId == f.EquipmentId);
        var restoredChild = f.Items.Single(i =>
            i.ParentId == restoredRoot.Id.ToString() && i.SlotId == "mod_gear_child");
        check(restoredRoot.Id != root.Id && restoredChild.Id != child.Id &&
              restoredRoot.Template == rootTemplate && restoredChild.Template == childTemplate &&
              restoredChild.ParentId == restoredRoot.Id.ToString() && f.UniqueIds(),
            "SpecialSlot-named equipment root restores at equipment root instead of pockets");
    }

    private static async Task TamperedCustomSlotSnapshots(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        (ModdedFixture F, Item Belt, Item BeltChild, Item Special, string Saved) CreateRoots()
        {
            var f = ModdedFixture.Create(json, standard);
            var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());
            var beltChild = f.Add(belt, "mod_belt_child", f.NewTemplate());
            var special = f.Add(f.Pocket, "SpecialSlot4", f.NewTemplate());
            var saved = f.Capture([Options.Pockets, Options.CustomSlots]);
            return (f, belt, beltChild, special, saved);
        }

        async Task Reject(string description, ModdedFixture f, string saved, Action<Snapshot> tamper,
            string expected, Action? arrange = null)
        {
            var shot = f.Load(saved);
            tamper(shot);
            arrange?.Invoke();
            var before = json.Serialize(f.Profile);
            string? actual = null;
            try
            {
                await f.Plan(shot, [Options.CustomSlots]);
            }
            catch (InvalidDataException ex)
            {
                actual = ex.Message;
            }
            check(actual == expected && before == json.Serialize(f.Profile), description);
        }

        var known = CreateRoots();
        await Reject("custom slot root rejects known slot name", known.F, known.Saved,
            shot => shot.Gear!.Slots[Options.CustomSlots].Single(i => i.Id == known.Belt.Id).SlotId = "Backpack",
            "Invalid custom slot root");

        var excluded = CreateRoots();
        await Reject("custom slot root rejects excluded slot name", excluded.F, excluded.Saved,
            shot => shot.Gear!.Slots[Options.CustomSlots].Single(i => i.Id == excluded.Belt.Id).SlotId = "Dogtag",
            "Invalid custom slot root");

        var armBand = CreateRoots();
        await Reject("custom slot root rejects ArmBand slot name", armBand.F, armBand.Saved,
            shot => shot.Gear!.Slots[Options.CustomSlots].Single(i => i.Id == armBand.Belt.Id).SlotId = "ArmBand",
            "Invalid custom slot root");

        var foreign = CreateRoots();
        await Reject("custom slot non-root rejects foreign parent", foreign.F, foreign.Saved,
            shot => shot.Gear!.Slots[Options.CustomSlots].Single(i => i.Id == foreign.BeltChild.Id).ParentId =
                new MongoId().ToString(),
            "Broken item tree");

        var branchParent = CreateRoots();
        await Reject("custom slot root rejects parent inside branch", branchParent.F, branchParent.Saved,
            shot => shot.Gear!.Slots[Options.CustomSlots].Single(i => i.Id == branchParent.Belt.Id).ParentId =
                branchParent.BeltChild.Id.ToString(),
            "Broken item tree");

        var missingRoot = CreateRoots();
        await Reject("declared custom root missing from branch is rejected", missingRoot.F, missingRoot.Saved,
            shot => shot.Gear!.CustomRootParents![new MongoId()] = false,
            "Broken item tree");

        var emptyBranch = CreateRoots();
        await Reject("empty CustomSlots branch with declared roots is rejected", emptyBranch.F, emptyBranch.Saved,
            shot => shot.Gear!.Slots[Options.CustomSlots].Clear(),
            "Broken item tree");

        var noPockets = CreateRoots();
        await Reject("custom pocket root without current pockets is rejected", noPockets.F, noPockets.Saved,
            _ => { }, "Missing pockets", () => noPockets.F.Items.Remove(noPockets.F.Pocket));
    }

    private static async Task EmptyCustomSlotsClearsLateEquipmentRoot(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var saved = f.Capture([Options.CustomSlots]);
        var loaded = f.Load(saved);
        check(loaded.Gear!.Slots[Options.CustomSlots].Count == 0 &&
              loaded.Gear.CustomRootParents is { Count: 0 },
            "empty CustomSlots capture stores no custom roots");

        var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());
        var beltChild = f.Add(belt, "mod_belt_child", f.NewTemplate());
        await f.Plan(f.Load(saved), [Options.CustomSlots]);
        check(f.Items.All(i => i.Id != belt.Id && i.Id != beltChild.Id) &&
              f.Items.Any(i => i.ParentId == f.EquipmentId && i.SlotId == "Backpack"),
            "restoring empty CustomSlots removes late custom equipment-root slot tree");
    }

    private static async Task ExcludedSlotsSurviveRestore(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var dogtag = f.Add(f.EquipmentId, "Dogtag", f.NewTemplate());
        var dogtagChild = f.Add(dogtag, "mod_dog_content", f.NewTemplate());
        var scabbard = f.Slot("Scabbard");
        var scabbardChild = f.Add(scabbard, "mod_scabbard_content", f.NewTemplate());
        var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());

        var saved = f.Capture();
        var oldIds = new[]
        {
            dogtag.Id, dogtagChild.Id, scabbard.Id, scabbardChild.Id
        };
        var newDogtagId = new MongoId();
        dogtag.Id = newDogtagId;
        dogtagChild.ParentId = newDogtagId.ToString();
        var newDogtagChildId = new MongoId();
        dogtagChild.Id = newDogtagChildId;
        dogtagChild.Upd = new Upd { StackObjectsCount = 7 };
        var oldScabbardId = scabbard.Id;
        var newScabbardId = new MongoId();
        foreach (var child in f.Items
                     .Where(i => string.Equals(i.ParentId, oldScabbardId.ToString(), StringComparison.OrdinalIgnoreCase))
                     .ToList())
            child.ParentId = newScabbardId.ToString();
        scabbard.Id = newScabbardId;
        var newScabbardChildId = new MongoId();
        scabbardChild.Id = newScabbardChildId;
        scabbardChild.Upd = new Upd { StackObjectsCount = 8 };

        await f.Plan(f.Load(saved), Options.All);
        check(f.Items.Single(i => i.Id == newDogtagId).ParentId == f.EquipmentId &&
              f.Items.Single(i => i.Id == newDogtagChildId).ParentId == newDogtagId.ToString() &&
              f.Items.Single(i => i.Id == newScabbardId).ParentId == f.EquipmentId &&
              f.Items.Single(i => i.Id == newScabbardChildId).ParentId == newScabbardId.ToString(),
            "excluded Dogtag and Scabbard items keep mutated IDs and parent links through restore");
        check(f.Items.All(i => oldIds.All(old => old != i.Id)) &&
              f.Items.Single(i => i.Id == newDogtagChildId).Upd!.StackObjectsCount == 7 &&
              f.Items.Single(i => i.Id == newScabbardChildId).Upd!.StackObjectsCount == 8 &&
              f.UniqueIds(),
            "excluded slot contents stay untouched and old IDs are not resurrected");
    }

    private static async Task MixedCustomRoots(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        (ModdedFixture F, Item Belt, Item BeltChild, Item Sling, Item SlingChild, Item Special, Item SpecialChild,
            string Saved) CreateMixed()
        {
            var f = ModdedFixture.Create(json, standard);
            var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());
            var beltChild = f.Add(belt, "mod_belt_child", f.NewTemplate());
            var sling = f.Add(f.EquipmentId, "Sling", f.NewTemplate());
            var slingChild = f.Add(sling, "mod_sling_child", f.NewTemplate());
            var special = f.Add(f.Pocket, "SpecialSlot4", f.NewTemplate());
            var specialChild = f.Add(special, "mod_special_child", f.NewTemplate());
            var saved = f.Capture([Options.Pockets, Options.CustomSlots]);
            return (f, belt, beltChild, sling, slingChild, special, specialChild, saved);
        }

        var alone = CreateMixed();
        var parents = alone.F.Load(alone.Saved).Gear!.CustomRootParents!;
        check(parents.Count == 3 && !parents[alone.Belt.Id] && !parents[alone.Sling.Id] &&
              parents[alone.Special.Id],
            "mixed custom roots record equipment and pockets parent roles");
        foreach (var root in new[] { alone.Belt, alone.Sling, alone.Special })
        {
            root.ParentId = alone.F.StashId;
            root.SlotId = "hideout";
        }
        await alone.F.Plan(alone.F.Load(alone.Saved), [Options.CustomSlots]);
        var beltRoot = alone.F.Items.Single(i => i.ParentId == alone.F.EquipmentId && i.SlotId == "Belt");
        var slingRoot = alone.F.Items.Single(i => i.ParentId == alone.F.EquipmentId && i.SlotId == "Sling");
        var specialRoot = alone.F.Items.Single(i =>
            i.ParentId == alone.F.Pocket.Id.ToString() && i.SlotId == "SpecialSlot4");
        check(beltRoot.Id != alone.Belt.Id && slingRoot.Id != alone.Sling.Id &&
              specialRoot.Id != alone.Special.Id &&
              beltRoot.ParentId == alone.F.EquipmentId && slingRoot.ParentId == alone.F.EquipmentId &&
              specialRoot.ParentId == alone.F.Pocket.Id.ToString(),
            "CustomSlots-only restore attaches mixed equipment and pocket roots to correct parents");
        var beltNested = alone.F.Items.Single(i =>
            i.ParentId == beltRoot.Id.ToString() && i.SlotId == "mod_belt_child");
        var slingNested = alone.F.Items.Single(i =>
            i.ParentId == slingRoot.Id.ToString() && i.SlotId == "mod_sling_child");
        var specialNested = alone.F.Items.Single(i =>
            i.ParentId == specialRoot.Id.ToString() && i.SlotId == "mod_special_child");
        check(beltNested.Id != alone.BeltChild.Id && slingNested.Id != alone.SlingChild.Id &&
              specialNested.Id != alone.SpecialChild.Id &&
              beltNested.ParentId == beltRoot.Id.ToString() &&
              slingNested.ParentId == slingRoot.Id.ToString() &&
              specialNested.ParentId == specialRoot.Id.ToString() && alone.F.UniqueIds(),
            "mixed custom root nested trees restore with new IDs and parent links");

        var both = CreateMixed();
        var capturedPocketId = both.F.Pocket.Id;
        var replacementPocketId = new MongoId();
        foreach (var child in both.F.Items
                     .Where(i => string.Equals(i.ParentId, capturedPocketId.ToString(), StringComparison.OrdinalIgnoreCase))
                     .ToList())
            child.ParentId = replacementPocketId.ToString();
        both.F.Pocket.Id = replacementPocketId;
        foreach (var root in new[] { both.Belt, both.Sling, both.Special })
        {
            root.ParentId = both.F.StashId;
            root.SlotId = "hideout";
        }
        var blocker = new Item
        {
            Id = capturedPocketId, ParentId = both.F.StashId, SlotId = "hideout", Template = both.F.NewTemplate()
        };
        both.F.Items.Add(blocker);
        await both.F.Plan(both.F.Load(both.Saved), [Options.Pockets, Options.CustomSlots]);
        var mappedPocket = both.F.Slot(Options.Pockets);
        var mappedBelt = both.F.Items.Single(i => i.ParentId == both.F.EquipmentId && i.SlotId == "Belt");
        var mappedSling = both.F.Items.Single(i => i.ParentId == both.F.EquipmentId && i.SlotId == "Sling");
        var mappedSpecial = both.F.Items.Single(i =>
            i.ParentId == mappedPocket.Id.ToString() && i.SlotId == "SpecialSlot4");
        check(mappedPocket.Id != capturedPocketId && mappedPocket.Id != replacementPocketId &&
              mappedPocket.Id != blocker.Id && mappedBelt.Id != both.Belt.Id &&
              mappedSling.Id != both.Sling.Id && mappedSpecial.Id != both.Special.Id,
            "Pockets and CustomSlots restore maps pocket and mixed roots to fresh IDs");
        var mappedBeltChild = both.F.Items.Single(i =>
            i.ParentId == mappedBelt.Id.ToString() && i.SlotId == "mod_belt_child");
        var mappedSlingChild = both.F.Items.Single(i =>
            i.ParentId == mappedSling.Id.ToString() && i.SlotId == "mod_sling_child");
        var mappedSpecialChild = both.F.Items.Single(i =>
            i.ParentId == mappedSpecial.Id.ToString() && i.SlotId == "mod_special_child");
        check(mappedBelt.ParentId == both.F.EquipmentId && mappedSling.ParentId == both.F.EquipmentId &&
              mappedSpecial.ParentId == mappedPocket.Id.ToString() &&
              mappedBeltChild.ParentId == mappedBelt.Id.ToString() &&
              mappedSlingChild.ParentId == mappedSling.Id.ToString() &&
              mappedSpecialChild.ParentId == mappedSpecial.Id.ToString() && both.F.UniqueIds(),
            "combined Pockets and CustomSlots restore attaches each root and nested tree correctly");
    }

    private static async Task RepeatableVariableRerollProtection(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var common = MakeQuest();
        var dailyRef = MakeQuest();
        var scav = MakeQuest();
        var inactive = MakeQuest();
        p.Quests = [common, dailyRef, scav, inactive];
        var dailyGroup = Group("Daily_Ref", dailyRef, "Pmc");
        dailyGroup.InactiveQuests = Group("Daily_Ref", inactive, "Pmc").ActiveQuests;
        p.RepeatableQuests =
        [
            dailyGroup,
            Group("Custom_Scav_Ref", scav, "Scav")
        ];
        p.TaskConditionCounters = p.Quests.ToDictionary(x => x.QId,
            x => new TaskConditionCounter { Id = x.QId, SourceId = x.QId, Value = 2 });
        p.Variables = new()
        {
            [common.QId] = 44, [dailyRef.QId] = 11, [scav.QId] = 77, [inactive.QId] = 88
        };

        var saved = f.Capture([Options.Quests]);
        var loaded = f.Load(saved);
        check(loaded.Tasks!.Variables!.Count == 2 &&
              loaded.Tasks.Variables[common.QId] == 44 &&
              loaded.Tasks.Variables[dailyRef.QId] == 11 &&
              !loaded.Tasks.Variables.ContainsKey(scav.QId) &&
              !loaded.Tasks.Variables.ContainsKey(inactive.QId),
            "capture excludes Scav and inactive repeatable variables from snapshot");

        var newDailyRef = MakeQuest();
        newDailyRef.Status = QuestStatusEnum.Success;
        p.Quests.RemoveAll(q => q.QId == dailyRef.QId);
        p.Quests.Add(newDailyRef);
        var newDailyGroup = Group("Daily_Ref", newDailyRef, "Pmc", QuestStatusEnum.Success);
        newDailyGroup.InactiveQuests = Group("Daily_Ref", inactive, "Pmc").ActiveQuests;
        var dailyIndex = p.RepeatableQuests.FindIndex(g => g.Name == "Daily_Ref");
        p.RepeatableQuests[dailyIndex] = newDailyGroup;
        p.TaskConditionCounters.Remove(dailyRef.QId);
        p.TaskConditionCounters[newDailyRef.QId] =
            new() { Id = newDailyRef.QId, SourceId = newDailyRef.QId, Value = 22 };
        p.Variables.Remove(dailyRef.QId);
        p.Variables[newDailyRef.QId] = 22;
        p.Variables[common.QId] = 99;
        p.Variables[scav.QId] = 33;
        p.Variables[inactive.QId] = 55;

        await f.Plan(f.Load(saved), [Options.Quests]);
        check(!p.Variables.ContainsKey(dailyRef.QId) &&
              p.Variables.TryGetValue(newDailyRef.QId, out var newDailyValue) && newDailyValue == 22 &&
              p.Variables.TryGetValue(scav.QId, out var scavValue) && scavValue == 33 &&
              p.Variables.TryGetValue(inactive.QId, out var inactiveValue) && inactiveValue == 55 &&
              p.Variables[common.QId] == 44,
            "progress restore drops old daily variable, keeps rerolled and Scav variables, and restores common quest variable");
    }

    private static async Task CustomItemReferences(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var itemTemplate = f.NewTemplate();
        var customItem = new Item
        {
            Id = new MongoId(), ParentId = bag.Id.ToString(), SlotId = "mod_ref_item", Template = itemTemplate
        };
        f.Items.Add(customItem);
        var inv = f.Pmc.Inventory!;
        inv.FastPanel = new() { ["Item4"] = customItem.Id };
        inv.FavoriteItems = [customItem.Id];
        f.Pmc.InsuredItems = [new InsuredItem { ItemId = customItem.Id, TId = new MongoId() }];
        f.Pmc.CheckedChambers = [customItem.Id.ToString()];

        var saved = f.Capture();
        var loaded = f.Load(saved);
        check(loaded.Gear!.Binds["Item4"] == customItem.Id &&
              loaded.Gear.Favorites.SequenceEqual([customItem.Id]) &&
              loaded.Gear.Insurance.Any(i => i.ItemId == customItem.Id) &&
              loaded.Gear.Chambers.SequenceEqual([customItem.Id.ToString()]),
            "custom item references captured in snapshot");

        var oldId = customItem.Id;
        bag.ParentId = f.StashId;
        bag.SlotId = "hideout";
        inv.FastPanel!.Clear();
        inv.FavoriteItems = [];
        f.Pmc.InsuredItems = [];
        f.Pmc.CheckedChambers = [];
        await f.Plan(f.Load(saved), Options.All);
        var restoredBag = f.Slot("Backpack");
        var restoredItem = f.Items.Single(i =>
            i.ParentId == restoredBag.Id.ToString() && i.SlotId == "mod_ref_item");
        check(restoredItem.Id != oldId && restoredItem.Template == itemTemplate &&
              inv.FastPanel!.TryGetValue("Item4", out var boundId) && boundId == restoredItem.Id &&
              inv.FavoriteItems!.SequenceEqual([restoredItem.Id]) &&
              f.Pmc.InsuredItems!.Any(i => i.ItemId == restoredItem.Id) &&
              f.Pmc.CheckedChambers!.SequenceEqual([restoredItem.Id.ToString()]),
            "captured custom item references restore to the new item ID");
        check(inv.FastPanel!.Values.All(id => id != oldId) &&
              inv.FavoriteItems!.All(id => id != oldId) &&
              f.Pmc.InsuredItems!.All(i => i.ItemId != oldId) &&
              f.Pmc.CheckedChambers!.All(x => x != oldId.ToString()) &&
              f.UniqueIds(),
            "old custom item ID is removed from all restored references");
    }

    private static async Task RestoreCancelsPendingInsurance(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var itemTemplate = f.NewTemplate();
        var nestedTemplate = f.NewTemplate();
        var item = f.Add(bag, "main", itemTemplate);
        var nested = f.Add(item, "mod_nested", nestedTemplate);
        var bagTid = new MongoId();
        var itemTid = new MongoId();
        var nestedTid = new MongoId();
        f.Pmc.InsuredItems =
        [
            new InsuredItem { ItemId = bag.Id, TId = bagTid },
            new InsuredItem { ItemId = item.Id, TId = itemTid },
            new InsuredItem { ItemId = nested.Id, TId = nestedTid }
        ];
        var saved = f.Capture();
        var lostIds = new HashSet<MongoId> { bag.Id, item.Id, nested.Id };
        f.Items.RemoveAll(i => lostIds.Contains(i.Id));
        f.Pmc.InsuredItems = f.Pmc.InsuredItems
            .Where(i => i.ItemId is not { } id || !lostIds.Contains(id)).ToList();

        var pending = new Insurance
        {
            ScheduledTime = 1, TraderId = new MongoId(), MaxStorageTime = 2, MessageTemplateId = "test",
            ExtensionData = new() { ["pending"] = "kept" },
            Items = [CopyItem(bag), CopyItem(item), CopyItem(nested)]
        };
        var unrelatedItem = new Item { Id = new MongoId(), Template = f.NewTemplate() };
        var unrelated = new Insurance
        {
            Items = [unrelatedItem], ExtensionData = new() { ["mark"] = "keep" }
        };
        f.Profile.InsuranceList = [pending, unrelated];

        await f.Plan(f.Load(saved), ["Backpack"]);
        var restoredBag = f.Slot("Backpack");
        var restoredItem = f.Items.Single(i => i.Template == itemTemplate);
        var restoredNested = f.Items.Single(i => i.Template == nestedTemplate);
        check(restoredBag.Id != bag.Id && restoredItem.Id != item.Id && restoredNested.Id != nested.Id &&
              restoredItem.ParentId == restoredBag.Id.ToString() &&
              restoredNested.ParentId == restoredItem.Id.ToString() && f.UniqueIds(),
            "restored backpack tree receives fresh IDs while pending insurance holds old IDs");
        check(pending.Items!.Count == 3 && f.Profile.InsuranceList!.Count == 1 &&
              ReferenceEquals(f.Profile.InsuranceList[0], unrelated) &&
              f.Profile.InsuranceList[0].Items!.Single() == unrelatedItem,
            "restored items cancel their pending insurance package while unrelated package remains");
        check(f.Pmc.InsuredItems!.Any(i => i.ItemId == restoredBag.Id && i.TId == bagTid) &&
              f.Pmc.InsuredItems.Any(i => i.ItemId == restoredItem.Id && i.TId == itemTid) &&
              f.Pmc.InsuredItems.Any(i => i.ItemId == restoredNested.Id && i.TId == nestedTid) &&
              f.Pmc.InsuredItems.All(i => i.ItemId is not { } id || !lostIds.Contains(id)),
            "restored items keep original insurance flags mapped to restored IDs");
    }

    private static async Task InsurancePartialSelectionAndHealthOnly(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var bagItem = f.Add(bag, "main", f.NewTemplate());
        var band = f.Add(f.EquipmentId, Options.ArmBand, f.NewTemplate());
        var bandChild = f.Add(band, "mod_band_item", f.NewTemplate());
        var bandTid = new MongoId();
        var bandChildTid = new MongoId();
        f.Pmc.InsuredItems =
        [
            new InsuredItem { ItemId = bag.Id, TId = new MongoId() },
            new InsuredItem { ItemId = bagItem.Id, TId = new MongoId() },
            new InsuredItem { ItemId = band.Id, TId = bandTid },
            new InsuredItem { ItemId = bandChild.Id, TId = bandChildTid }
        ];
        var saved = f.Capture();
        f.Items.RemoveAll(i => i.Id == bag.Id || i.Id == bagItem.Id || i.Id == band.Id ||
                               i.Id == bandChild.Id);
        f.Pmc.InsuredItems = [];
        var bagPackage = new Insurance { Items = [CopyItem(bag), CopyItem(bagItem)] };
        var unrelated = new Item { Id = new MongoId(), Template = f.NewTemplate() };
        var bandPackage = new Insurance
        {
            Items = [CopyItem(band), CopyItem(bandChild), unrelated]
        };
        f.Profile.InsuranceList = [bagPackage, bandPackage];

        await f.Plan(f.Load(saved), ["Backpack"]);
        var restoredBag = f.Slot("Backpack");
        check(f.Profile.InsuranceList!.Count == 1 &&
              ReferenceEquals(f.Profile.InsuranceList[0], bandPackage) &&
              bandPackage.Items!.Count == 3 &&
              bandPackage.Items[0].Id == band.Id &&
              bandPackage.Items[1].Id == bandChild.Id &&
              bandPackage.Items[2] == unrelated &&
              bagPackage.Items!.Count == 2 &&
              f.Pmc.InsuredItems!.Any(i => i.ItemId == restoredBag.Id) &&
              f.Items.All(i => i.Id != band.Id && i.Id != bandChild.Id) && f.UniqueIds(),
            "restoring one gear slot removes only its pending insurance and keeps other slot package");

        await f.Plan(f.Load(saved), [Options.ArmBand]);
        var restoredBand = f.Slot(Options.ArmBand);
        var restoredBandChild = f.Items.Single(i =>
            i.ParentId == restoredBand.Id.ToString() && i.SlotId == "mod_band_item");
        var keptBand = f.Profile.InsuranceList!.Single();
        check(restoredBand.Id != band.Id && restoredBandChild.Id != bandChild.Id &&
              restoredBandChild.ParentId == restoredBand.Id.ToString() &&
              f.Pmc.InsuredItems!.Any(i => i.ItemId == restoredBand.Id && i.TId == bandTid) &&
              f.Pmc.InsuredItems.Any(i => i.ItemId == restoredBandChild.Id && i.TId == bandChildTid) &&
              !ReferenceEquals(keptBand, bandPackage) &&
              keptBand.Items!.Count == 1 && keptBand.Items[0] == unrelated &&
              bandPackage.Items!.Count == 3 && f.UniqueIds(),
            "restoring ArmBand cancels its pending insurance items while keeping unrelated items");

        var health = ModdedFixture.Create(json, standard);
        var healthBag = health.Slot("Backpack");
        var healthItem = health.Add(healthBag, "main", health.NewTemplate());
        health.Pmc.InsuredItems =
        [
            new InsuredItem { ItemId = healthBag.Id, TId = new MongoId() },
            new InsuredItem { ItemId = healthItem.Id, TId = new MongoId() }
        ];
        var healthSaved = health.Capture();
        health.Items.RemoveAll(i => i.Id == healthBag.Id || i.Id == healthItem.Id);
        health.Pmc.InsuredItems = [];
        var healthPackage = new Insurance { Items = [CopyItem(healthBag), CopyItem(healthItem)] };
        health.Profile.InsuranceList = [healthPackage];
        var healthList = health.Profile.InsuranceList;
        await health.Plan(health.Load(healthSaved), [Options.Health]);
        check(ReferenceEquals(health.Profile.InsuranceList, healthList) &&
              health.Profile.InsuranceList!.Single() == healthPackage &&
              healthPackage.Items!.Count == 2,
            "health-only restore leaves pending insurance list untouched");
    }

    private static async Task InsuranceEmptyPackages(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var saved = f.Capture();
        f.Items.RemoveAll(i => i.Id == bag.Id);
        var nullPackage = new Insurance
        {
            Items = null, ExtensionData = new() { ["kind"] = "null" }
        };
        var emptyPackage = new Insurance
        {
            Items = [], ExtensionData = new() { ["kind"] = "empty" }
        };
        var originalList = new List<Insurance> { nullPackage, emptyPackage };
        f.Profile.InsuranceList = originalList;

        await f.Plan(f.Load(saved), ["Backpack"]);
        check(ReferenceEquals(f.Profile.InsuranceList, originalList) &&
              f.Profile.InsuranceList!.Count == 2 &&
              ReferenceEquals(f.Profile.InsuranceList[0], nullPackage) &&
              nullPackage.Items == null &&
              ReferenceEquals(f.Profile.InsuranceList[1], emptyPackage) &&
              emptyPackage.Items is { Count: 0 } &&
              nullPackage.ExtensionData!["kind"]?.ToString() == "null" &&
              emptyPackage.ExtensionData!["kind"]?.ToString() == "empty",
            "packages with null or empty items stay untouched when restore has no pending matches");

        var g = ModdedFixture.Create(json, standard);
        var gBag = g.Slot("Backpack");
        var gSaved = g.Capture();
        g.Items.RemoveAll(i => i.Id == gBag.Id);
        var gNull = new Insurance
        {
            Items = null, ExtensionData = new() { ["kind"] = "null" }
        };
        var gMatch = new Insurance { Items = [CopyItem(gBag)] };
        var gEmpty = new Insurance
        {
            Items = [], ExtensionData = new() { ["kind"] = "empty" }
        };
        g.Profile.InsuranceList = [gNull, gMatch, gEmpty];

        await g.Plan(g.Load(gSaved), ["Backpack"]);
        var restoredBag = g.Slot("Backpack");
        check(restoredBag.Id != gBag.Id &&
              g.Profile.InsuranceList!.Count == 2 &&
              ReferenceEquals(g.Profile.InsuranceList[0], gNull) && gNull.Items == null &&
              ReferenceEquals(g.Profile.InsuranceList[1], gEmpty) && gEmpty.Items is { Count: 0 } &&
              gMatch.Items!.Count == 1,
            "matching restore removes its pending insurance while preserving null and empty packages");
    }

    private static async Task InsuranceTreePruning(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var item1 = f.Add(bag, "main", f.NewTemplate());
        var item2 = f.Add(item1, "mod_nested", f.NewTemplate());
        var other = f.Add(bag, "main", f.NewTemplate());
        var saved = f.Capture();
        f.Items.RemoveAll(i => i.Id == bag.Id || i.Id == item1.Id || i.Id == item2.Id || i.Id == other.Id);

        var phantom = new Item
        {
            Id = new MongoId(), ParentId = item2.Id.ToString(), Template = f.NewTemplate()
        };
        var phantomChild = new Item
        {
            Id = new MongoId(), ParentId = phantom.Id.ToString(), Template = f.NewTemplate()
        };
        var before = new Item { Id = new MongoId(), Template = f.NewTemplate() };
        var after = new Item { Id = new MongoId(), Template = f.NewTemplate() };
        var package1 = new Insurance
        {
            Items = [CopyItem(bag), CopyItem(item1), CopyItem(item2), phantom, phantomChild]
        };
        var scheduledTime = 4321;
        var traderId = new MongoId();
        var maxStorageTime = 8765;
        var systemData = new SystemData
        {
            Date = "2026-01-02", Time = "03:04:05", Location = "bigmap"
        };
        var templateId = "tree_template";
        var package2 = new Insurance
        {
            ScheduledTime = scheduledTime,
            TraderId = traderId,
            MaxStorageTime = maxStorageTime,
            SystemData = systemData,
            MessageType = MessageType.InsuranceReturn,
            MessageTemplateId = templateId,
            Items = [before, CopyItem(other), after],
            ExtensionData = new() { ["tree"] = "keep" }
        };
        var package3 = new Insurance
        {
            Items = [new Item { Id = new MongoId(), Template = f.NewTemplate() }]
        };
        var package4 = new Insurance
        {
            Items = [new Item { Id = new MongoId(), Template = f.NewTemplate() }]
        };
        f.Profile.InsuranceList = [package1, package3, package2, package4];

        await f.Plan(f.Load(saved), ["Backpack"]);
        var list = f.Profile.InsuranceList!;
        var cloned = list.FirstOrDefault(p => !ReferenceEquals(p, package3) && !ReferenceEquals(p, package4));
        check(list.Count == 3 && ReferenceEquals(list[0], package3) &&
              ReferenceEquals(list[2], package4) && cloned != null &&
              !ReferenceEquals(cloned, package2) &&
              cloned.Items!.Select(i => i.Id).SequenceEqual([before.Id, after.Id]) &&
              package1.Items!.Count == 5 && package2.Items!.Count == 3 &&
              package3.Items!.Count == 1 && package4.Items!.Count == 1,
            "pending insurance tree pruning preserves remaining item order and surviving package order");
        check(cloned != null &&
              cloned.ScheduledTime == scheduledTime &&
              cloned.TraderId == traderId &&
              cloned.MaxStorageTime == maxStorageTime &&
              cloned.SystemData is { Date: "2026-01-02", Time: "03:04:05", Location: "bigmap" } &&
              cloned.MessageType == MessageType.InsuranceReturn &&
              cloned.MessageTemplateId == templateId &&
              cloned.ExtensionData!["tree"]?.ToString() == "keep",
            "partially pruned pending insurance package preserves all cloned metadata and extension data");
    }

    private static async Task InsuranceCaseInsensitiveAndCyclePruning(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var oldBagId = bag.Id;
        bag.Id = new MongoId("d1e2f3a4b5c6d7e8f9a0b1c2");
        foreach (var item in f.Items.Where(i =>
                     string.Equals(i.ParentId, oldBagId.ToString(), StringComparison.OrdinalIgnoreCase)))
            item.ParentId = bag.Id.ToString();
        var upperBagId = bag.Id.ToString().ToUpperInvariant();
        var saved = f.Capture();
        f.Items.RemoveAll(i => i.Id == bag.Id);
        var caseChild = new Item
        {
            Id = new MongoId(), ParentId = upperBagId, Template = f.NewTemplate()
        };
        var caseNested = new Item
        {
            Id = new MongoId(), ParentId = caseChild.Id.ToString().ToUpperInvariant(), Template = f.NewTemplate()
        };
        var unrelated = new Item { Id = new MongoId(), Template = f.NewTemplate() };
        var casePackage = new Insurance
        {
            Items = [CopyItem(bag), caseChild, caseNested, unrelated]
        };
        var untouched = new Insurance
        {
            Items = [new Item { Id = new MongoId(), Template = f.NewTemplate() }]
        };
        f.Profile.InsuranceList = [casePackage, untouched];

        await f.Plan(f.Load(saved), ["Backpack"]);
        var restoredBag = f.Slot("Backpack");
        check(upperBagId != bag.Id.ToString() && restoredBag.Id != bag.Id &&
              f.Profile.InsuranceList!.Count == 2 &&
              !ReferenceEquals(f.Profile.InsuranceList[0], casePackage) &&
              f.Profile.InsuranceList[0].Items!.Select(i => i.Id).SequenceEqual([unrelated.Id]) &&
              casePackage.Items!.Count == 4 &&
              ReferenceEquals(f.Profile.InsuranceList[1], untouched),
            "case-insensitive pending parent ID chains prune descendants of restored items");

        var g = ModdedFixture.Create(json, standard);
        var gBag = g.Slot("Backpack");
        var gSaved = g.Capture();
        g.Items.RemoveAll(i => i.Id == gBag.Id);
        var selfId = new MongoId();
        var selfLoop = new Item
        {
            Id = selfId, ParentId = selfId.ToString(), Template = g.NewTemplate()
        };
        var cycleAId = new MongoId();
        var cycleBId = new MongoId();
        var cycleA = new Item
        {
            Id = cycleAId, ParentId = cycleBId.ToString(), Template = g.NewTemplate()
        };
        var cycleB = new Item
        {
            Id = cycleBId, ParentId = cycleAId.ToString().ToUpperInvariant(), Template = g.NewTemplate()
        };
        var gUnrelated = new Item { Id = new MongoId(), Template = g.NewTemplate() };
        var cyclePackage = new Insurance
        {
            Items = [CopyItem(gBag), cycleA, cycleB, selfLoop, gUnrelated]
        };
        var cycleOnlyId = new MongoId();
        var cycleOnlyPartnerId = new MongoId();
        var cycleOnly = new Item
        {
            Id = cycleOnlyId, ParentId = cycleOnlyPartnerId.ToString().ToUpperInvariant(),
            Template = g.NewTemplate()
        };
        var cycleOnlyPartner = new Item
        {
            Id = cycleOnlyPartnerId, ParentId = cycleOnlyId.ToString(), Template = g.NewTemplate()
        };
        var cycleOnlyPackage = new Insurance
        {
            Items = [cycleOnly, cycleOnlyPartner]
        };
        g.Profile.InsuranceList = [cyclePackage, cycleOnlyPackage];

        await g.Plan(g.Load(gSaved), ["Backpack"]);
        var gRestoredBag = g.Slot("Backpack");
        var cycleCloned = g.Profile.InsuranceList![0];
        check(gRestoredBag.Id != gBag.Id && g.Profile.InsuranceList!.Count == 2 &&
              !ReferenceEquals(cycleCloned, cyclePackage) &&
              cycleCloned.Items!.Select(i => i.Id).SequenceEqual(
                  [cycleAId, cycleBId, selfId, gUnrelated.Id]) &&
              cyclePackage.Items!.Count == 5 &&
              ReferenceEquals(g.Profile.InsuranceList[1], cycleOnlyPackage) &&
              cycleOnlyPackage.Items!.Select(i => i.Id).SequenceEqual([cycleOnlyId, cycleOnlyPartnerId]),
            "cyclic pending insurance parent chains terminate and keep remaining items");
    }

    private static async Task InsuranceRollback(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var child = f.Add(bag, "main", f.NewTemplate());
        f.Pmc.InsuredItems =
        [
            new InsuredItem { ItemId = bag.Id, TId = new MongoId() },
            new InsuredItem { ItemId = child.Id, TId = new MongoId() }
        ];
        var saved = f.Capture();
        f.Items.RemoveAll(i => i.Id == bag.Id || i.Id == child.Id);
        f.Pmc.InsuredItems = [];
        f.Profile.InsuranceList = [new Insurance { Items = [CopyItem(bag), CopyItem(child)] }];
        var originalList = f.Profile.InsuranceList;
        var originalJson = json.Serialize(f.Profile);
        try
        {
            await f.Load(saved).Plan(f.Profile, ["Backpack"], id => f.Table.Items.ContainsKey(id))
                .Commit(() => throw new IOException("test"));
            throw new Exception("expected rollback");
        }
        catch (IOException)
        {
            check(ReferenceEquals(f.Profile.InsuranceList, originalList) &&
                  originalJson == json.Serialize(f.Profile),
                "failed save restores original pending insurance list");
        }
    }

    private static async Task InsuranceAlreadyReturnedUntouched(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var bag = f.Slot("Backpack");
        var child = f.Add(bag, "main", f.NewTemplate());
        f.Pmc.InsuredItems =
        [
            new InsuredItem { ItemId = bag.Id, TId = new MongoId() },
            new InsuredItem { ItemId = child.Id, TId = new MongoId() }
        ];
        var saved = f.Capture();
        var oldBagId = bag.Id;
        var oldChildId = child.Id;
        f.Items.RemoveAll(i => i.Id == oldBagId || i.Id == oldChildId);
        f.Pmc.InsuredItems = [];
        f.Profile.InsuranceList = [new Insurance { Items = [CopyItem(bag), CopyItem(child)] }];

        var stashTemplate = f.NewTemplate();
        var stashItem = new Item
        {
            Id = oldBagId, ParentId = f.StashId, SlotId = "hideout", Template = stashTemplate,
            ExtensionData = new() { ["stash"] = "keep" }
        };
        f.Items.Add(stashItem);
        var returnedChild = new Item
        {
            Id = oldChildId, ParentId = f.StashId, SlotId = "hideout", Template = f.NewTemplate()
        };
        var trader = new MongoId();
        f.Profile.DialogueRecords = new()
        {
            [trader] = new Dialogue
            {
                Id = trader,
                Messages =
                [
                    new Message
                    {
                        Id = new MongoId(), UserId = trader, TemplateId = "InsuranceReturn", Text = "returned",
                        Items = new MessageItems { Data = [returnedChild] }
                    }
                ]
            }
        };
        var dialogueBefore = json.Serialize(f.Profile.DialogueRecords);
        var stashBefore = json.Serialize(f.Items.Where(i => i.ParentId == f.StashId).ToList());

        await f.Plan(f.Load(saved), ["Backpack"]);
        var restoredBag = f.Slot("Backpack");
        check(f.Items.Contains(stashItem) && stashItem.Id == oldBagId && stashItem.ParentId == f.StashId &&
              stashItem.Template == stashTemplate &&
              stashItem.ExtensionData!["stash"]?.ToString() == "keep" &&
              restoredBag.Id != oldBagId &&
              json.Serialize(f.Profile.DialogueRecords) == dialogueBefore &&
              json.Serialize(f.Items.Where(i => i.ParentId == f.StashId).ToList()) == stashBefore &&
              f.Profile.InsuranceList!.Count == 0 && f.UniqueIds(),
            "already returned items in stash and dialogue stay untouched while pending insurance is cancelled");
    }

    private static Item CopyItem(Item item) => item with { ExtensionData = item.ExtensionData };

    private static async Task LegacyCustomRootFallback(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var belt = f.Add(f.EquipmentId, "Belt", f.NewTemplate());
        var special = f.Add(f.Pocket, "SpecialSlot4", f.NewTemplate());
        var saved = f.Capture([Options.Pockets, Options.CustomSlots]);
        var node = JsonNode.Parse(saved)!.AsObject();
        var gear = node.First(kv => string.Equals(kv.Key, "Gear", StringComparison.OrdinalIgnoreCase))
            .Value!.AsObject();
        var parentsKey = gear.FirstOrDefault(kv =>
            string.Equals(kv.Key, "CustomRootParents", StringComparison.OrdinalIgnoreCase)).Key;
        if (parentsKey != null) gear.Remove(parentsKey);
        var legacy = f.Load(node.ToJsonString());
        check(legacy.Gear!.CustomRootParents == null &&
              legacy.Gear.Slots[Options.CustomSlots].Count == 2,
            "snapshot without CustomRootParents keeps CustomSlots payload for fallback restore");

        belt.ParentId = f.StashId;
        belt.SlotId = "hideout";
        special.ParentId = f.StashId;
        special.SlotId = "hideout";
        await f.Plan(legacy, [Options.CustomSlots]);
        var restoredBelt = f.Items.Single(i => i.ParentId == f.EquipmentId && i.SlotId == "Belt");
        var restoredSpecial = f.Items.Single(i =>
            i.ParentId == f.Pocket.Id.ToString() && i.SlotId == "SpecialSlot4");
        check(restoredBelt.Id != belt.Id && restoredSpecial.Id != special.Id && f.UniqueIds(),
            "CustomSlots restore without CustomRootParents uses slot-name parent fallback");
    }

    private static async Task VisitApiQuestExtensions(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        f.Profile.ExtensionData = new()
        {
            ["visitapi"] = JsonSerializer.SerializeToElement(new { read = new[] { "q1" }, objective = 3 }),
            ["visitapi.invites"] = JsonNode.Parse("""{"invited":true,"trader":"trader-1"}""")!,
            ["visitapi.extra"] = new { text = "other" },
            ["visitapi.null"] = null,
            ["othermod"] = JsonSerializer.SerializeToElement(new { keep = "yes" }),
            ["visitapiOther"] = "untouched",
            ["VisitAPI"] = JsonSerializer.SerializeToElement(new { keep = "case" })
        };

        var saved = f.Capture([Options.Quests]);
        var loaded = f.Load(saved);
        var extensions = loaded.Tasks!.Extensions;
        check(extensions != null && extensions.Count == 4 &&
              extensions["visitapi"].GetProperty("objective").GetInt32() == 3 &&
              extensions["visitapi"].GetProperty("read").EnumerateArray()
                  .Select(x => x.GetString()).SequenceEqual(["q1"]) &&
              extensions["visitapi.invites"].GetProperty("invited").GetBoolean() &&
              extensions["visitapi.invites"].GetProperty("trader").GetString() == "trader-1" &&
              extensions["visitapi.extra"].GetProperty("text").GetString() == "other" &&
              extensions["visitapi.null"].ValueKind == JsonValueKind.Null &&
              !extensions.ContainsKey("othermod") && !extensions.ContainsKey("visitapiOther") &&
              !extensions.ContainsKey("VisitAPI"),
            "Quests capture includes VisitAPI extension keys and round-trips JsonElement values");

        f.Profile.ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { read = Array.Empty<string>() });
        f.Profile.ExtensionData!["visitapi.invites"] = JsonSerializer.SerializeToElement(new { invited = false });
        f.Profile.ExtensionData!["visitapi.late"] = JsonSerializer.SerializeToElement("late");
        f.Profile.ExtensionData!["othermod"] = JsonSerializer.SerializeToElement(new { keep = "current" });
        f.Profile.ExtensionData!["newmod"] = JsonSerializer.SerializeToElement(new { x = 1 });
        await f.Plan(loaded, [Options.Quests]);
        var restored = JsonNode.Parse(json.Serialize(f.Profile.ExtensionData)!)!;
        var restoredObject = restored.AsObject();
        check(restored["visitapi"]?["objective"]?.GetValue<int>() == 3 &&
              restored["visitapi"]?["read"]![0]?.GetValue<string>() == "q1" &&
              restored["visitapi.invites"]?["invited"]?.GetValue<bool>() == true &&
              restored["visitapi.extra"]?["text"]?.GetValue<string>() == "other" &&
              restoredObject.ContainsKey("visitapi.null") && restoredObject["visitapi.null"] == null &&
              restored["visitapi.late"] == null &&
              restored["visitapiOther"]?.GetValue<string>() == "untouched" &&
              restored["VisitAPI"]?["keep"]?.GetValue<string>() == "case" &&
              restored["othermod"]?["keep"]?.GetValue<string>() == "current" &&
              restored["newmod"]?["x"]?.GetValue<int>() == 1,
            "Quests restore reapplies VisitAPI extensions and preserves other extension keys");

        var node = JsonNode.Parse(saved)!.AsObject();
        var tasks = node.First(kv =>
            string.Equals(kv.Key, "Tasks", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
        var key = tasks.FirstOrDefault(kv =>
            string.Equals(kv.Key, "Extensions", StringComparison.OrdinalIgnoreCase)).Key;
        if (key != null) tasks.Remove(key);
        var legacy = f.Load(node.ToJsonString());
        check(legacy.Tasks!.Extensions == null,
            "legacy snapshot without Extensions deserializes to null");
        var legacyBefore = json.Serialize(f.Profile.ExtensionData);
        await f.Plan(legacy, [Options.Quests]);
        check(json.Serialize(f.Profile.ExtensionData) == legacyBefore,
            "legacy snapshot restore leaves current ExtensionData untouched");

        var g = ModdedFixture.Create(json, standard);
        g.Profile.ExtensionData = new() { ["othermod"] = JsonSerializer.SerializeToElement(new { keep = 1 }) };
        var emptySaved = g.Capture([Options.Quests]);
        var emptyLoaded = g.Load(emptySaved);
        check(emptyLoaded.Tasks!.Extensions is { Count: 0 },
            "Quests capture without VisitAPI keys stores an empty extension snapshot");
        g.Profile.ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { read = 1 });
        g.Profile.ExtensionData!["visitapi.invites"] = JsonSerializer.SerializeToElement(new { invited = true });
        await g.Plan(emptyLoaded, [Options.Quests]);
        var cleared = JsonNode.Parse(json.Serialize(g.Profile.ExtensionData)!)!;
        check(cleared["visitapi"] == null && cleared["visitapi.invites"] == null &&
              cleared["othermod"]?["keep"]?.GetValue<int>() == 1,
            "empty extension snapshot clears late VisitAPI keys and keeps other keys");

        g.Profile.ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { read = 2 });
        var rollbackBefore = json.Serialize(g.Profile.ExtensionData);
        try
        {
            await emptyLoaded.Plan(g.Profile, [Options.Quests], _ => true)
                .Commit(() => throw new IOException("test"));
            throw new Exception("expected rollback");
        }
        catch (IOException)
        {
            check(json.Serialize(g.Profile.ExtensionData) == rollbackBefore,
                "failed save rolls back ExtensionData changes");
        }

        var h = ModdedFixture.Create(json, standard);
        h.Profile.ExtensionData = new();
        var emptyReference = h.Profile.ExtensionData;
        var nullLoaded = h.Load(h.Capture([Options.Quests]));
        check(nullLoaded.Tasks!.Extensions != null && nullLoaded.Tasks.Extensions.Count == 0,
            "Quests capture with no ExtensionData stores an empty extension snapshot");
        await h.Plan(nullLoaded, [Options.Quests]);
        check(ReferenceEquals(h.Profile.ExtensionData, emptyReference) && h.Profile.ExtensionData.Count == 0,
            "empty extension snapshot does not replace empty ExtensionData");

        var nullProfile = ModdedFixture.Create(json, standard);
        nullProfile.Profile.ExtensionData = null;
        var nullProfileLoaded = nullProfile.Load(nullProfile.Capture([Options.Quests]));
        check(nullProfileLoaded.Tasks!.Extensions is { Count: 0 },
            "Quests capture with null ExtensionData stores an empty extension snapshot");
        await nullProfile.Plan(nullProfileLoaded, [Options.Quests]);
        check(nullProfile.Profile.ExtensionData is not { Count: > 0 },
            "empty extension snapshot leaves absent/null ExtensionData empty and untouched");

        var combined = f.Load(f.Capture([Options.Quests]));
        f.Profile.ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { read = Array.Empty<string>() });
        await f.Plan(combined, [Options.Quests]);
        var combinedExtensions = JsonNode.Parse(json.Serialize(f.Profile.ExtensionData)!)!;
        check(combinedExtensions["visitapi"]?["objective"]?.GetValue<int>() == 3,
            "unified quests restore re-applies VisitAPI extensions");

        var k = ModdedFixture.Create(json, standard);
        var questsOnly = k.Load(k.Capture([Options.Quests]));
        check(questsOnly.Tasks!.Extensions is { Count: 0 },
            "Quests capture without VisitAPI keys stores an empty extension snapshot");
        var noQuests = k.Load(k.Capture([]));
        check(noQuests.Tasks == null,
            "capture without Quests leaves Tasks null");
    }

    private static async Task VisitApiQuestVariables(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var visitQuest = new MongoId("b497094aec7ae2bf7b042169");
        var visitChanged = new MongoId("f843777de4768deb95cab01c");
        var visitCreated = new MongoId("b07c69060e1c2b2234a954f9");
        var normalVariable = new MongoId("111111111111111111111111");
        var visitConditionOnly = new MongoId("121212121212121212121212");
        var visitDialogueLinked = new MongoId("131313131313131313131313");
        var visitQuestLinked = new MongoId("141414141414141414141414");
        var nativeVariable = new MongoId("151515151515151515151515");
        var nativeAdded = new MongoId("161616161616161616161616");
        var nonProfileVariable = new MongoId("171717171717171717171717");
        var nonSetVariable = new MongoId("181818181818181818181818");

        static SPTarkov.Server.Core.Utils.Json.ListOrT<string> TargetOf(MongoId variable) =>
            new(null, variable.ToString());

        static QuestCondition VariableCondition(SPTarkov.Server.Core.Utils.Json.ListOrT<string>? target) =>
            new()
            {
                Id = new MongoId(), DynamicLocale = false, ConditionType = "GlobalVariableValue",
                Target = target!
            };

        QuestStatus TaskStatus(MongoId id, QuestStatusEnum status) => new()
        {
            QId = id, StartTime = 1, Status = status, StatusTimers = new(), CompletedConditions = []
        };

        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        f.RegisterQuestTemplate(visitQuest);
        f.Table.Quests[visitQuest].ExtensionData!["QuestName"] = JsonSerializer.SerializeToElement("尝试联系SORA");
        f.Table.Quests[visitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitChanged)));
        f.Table.Quests[visitQuest].Conditions.AutoStart = [VariableCondition(TargetOf(visitConditionOnly))];
        var visitCreatedQuest = new MongoId("191919191919191919191919");
        f.RegisterQuestTemplate(visitCreatedQuest);
        f.Table.Quests[visitCreatedQuest].ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { });
        f.Table.Quests[visitCreatedQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitCreated)));
        var story = StoryTemplates.Read(f.Table with
        {
            Dialogue = DialogueTable(
                DialogueElement(DialogueLine(
                    DialogueAction("SetVariable", "Profile", visitChanged),
                    DialogueAction("SetVariable", "Profile", visitCreated),
                    DialogueAction("SetVariable", "Profile", visitDialogueLinked),
                    DialogueAction("SetVariable", "Dialogue", nonProfileVariable),
                    DialogueAction("ShowNotification", "Profile", nonSetVariable))),
                DialogueElement(DialogueLine(
                    DialogueAction("ShowNotification", "Profile", null, questId: visitQuest),
                    DialogueAction("SetVariable", "Profile", visitQuestLinked))),
                DialogueElement(DialogueLine(
                    DialogueAction("SetVariable", "Profile", nativeVariable))))
        }, null);
        check(story.VisitApiQuests.SetEquals([visitQuest, visitCreatedQuest]) &&
              story.VisitApiVariables.SetEquals([
                  visitChanged, visitConditionOnly, visitCreated, visitDialogueLinked, visitQuestLinked
              ]) &&
              !story.VisitApiVariables.Contains(nativeVariable) &&
              !story.VisitApiVariables.Contains(nonProfileVariable) &&
              !story.VisitApiVariables.Contains(nonSetVariable),
            "VisitAPI quest templates and linked dialogue contribute profile variables including global variable conditions");

        var visitTask = TaskStatus(visitQuest, QuestStatusEnum.Started);
        p.Quests = [visitTask];
        p.Variables = new() { [visitChanged] = 0, [normalVariable] = 5, [nativeVariable] = 5 };
        var saved = f.Capture([Options.Quests]);
        visitTask.Status = QuestStatusEnum.Success;
        p.Variables[visitChanged] = 2;
        p.Variables[visitCreated] = 1;
        p.Variables[visitConditionOnly] = 3;
        p.Variables[visitDialogueLinked] = 4;
        p.Variables[visitQuestLinked] = 5;
        p.Variables[nativeVariable] = 9;
        p.Variables[nativeAdded] = 11;
        p.Variables[normalVariable] = 9;
        await f.Plan(f.Load(saved), [Options.Quests], story: story);
        check(p.Quests.Single(q => q.QId == visitQuest).Status == QuestStatusEnum.Success &&
              p.Variables[visitChanged] == 2 &&
              p.Variables.TryGetValue(visitCreated, out var created) && created == 1 &&
              p.Variables[visitConditionOnly] == 3 &&
              p.Variables[visitDialogueLinked] == 4 &&
              p.Variables[visitQuestLinked] == 5 &&
              p.Variables[nativeVariable] == 5 &&
              !p.Variables.ContainsKey(nativeAdded) &&
              p.Variables[normalVariable] == 5,
            "default restore keeps a completed VisitAPI task and its current linked variables while restoring others");

        var b = ModdedFixture.Create(json, standard);
        var bp = b.Pmc;
        var normalQuest = new MongoId("222222222222222222222222");
        var otherVisitQuest = new MongoId("232323232323232323232323");
        b.RegisterQuestTemplate(normalQuest);
        b.RegisterQuestTemplate(otherVisitQuest);
        b.Table.Quests[otherVisitQuest].ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { });
        b.Table.Quests[otherVisitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitChanged)));
        var visitStory = StoryTemplates.Read(b.Table, null);
        check(!visitStory.VisitApiQuests.Contains(normalQuest) &&
              visitStory.VisitApiQuests.SetEquals([otherVisitQuest]) &&
              visitStory.VisitApiVariables.SetEquals([visitChanged]),
            "a non-VisitAPI quest template is not marked as a VisitAPI quest");
        var normalTask = TaskStatus(normalQuest, QuestStatusEnum.Started);
        bp.Quests = [normalTask];
        bp.Variables = new() { [visitChanged] = 0, [normalVariable] = 5 };
        var bSaved = b.Capture([Options.Quests]);
        normalTask.Status = QuestStatusEnum.Success;
        bp.Variables[visitChanged] = 2;
        bp.Variables[visitCreated] = 1;
        bp.Variables[normalVariable] = 9;
        await b.Plan(b.Load(bSaved), [Options.Quests], story: visitStory);
        check(bp.Quests.Single(q => q.QId == normalQuest).Status == QuestStatusEnum.Success &&
              bp.Variables[visitChanged] == 0 &&
              !bp.Variables.ContainsKey(visitCreated) &&
              bp.Variables[normalVariable] == 5,
            "a kept non-VisitAPI task does not preserve VisitAPI variables");

        var c = ModdedFixture.Create(json, standard);
        var cp = c.Pmc;
        c.RegisterQuestTemplate(visitQuest);
        c.Table.Quests[visitQuest].ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { chapter = true });
        c.Table.Quests[visitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitChanged)));
        c.Table.Quests[visitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitCreated)));
        var restoreAllStory = StoryTemplates.Read(c.Table with
        {
            Dialogue = DialogueTable(DialogueElement(DialogueLine(
                DialogueAction("SetVariable", "Profile", visitChanged),
                DialogueAction("SetVariable", "Profile", visitCreated))))
        }, null);
        var restoreAllTask = TaskStatus(visitQuest, QuestStatusEnum.Started);
        cp.Quests = [restoreAllTask];
        cp.Variables = new() { [visitChanged] = 0, [normalVariable] = 5 };
        var cSaved = c.Capture([Options.Quests]);
        restoreAllTask.Status = QuestStatusEnum.Success;
        cp.Variables[visitChanged] = 2;
        cp.Variables[visitCreated] = 1;
        cp.Variables[normalVariable] = 9;
        await c.Plan(c.Load(cSaved), [Options.Quests], restoreCompletedQuests: true, story: restoreAllStory);
        check(cp.Quests.Single(q => q.QId == visitQuest).Status == QuestStatusEnum.Started &&
              cp.Variables[visitChanged] == 0 &&
              !cp.Variables.ContainsKey(visitCreated) &&
              cp.Variables[normalVariable] == 5,
            "restoring completed quests rolls a VisitAPI task and its variables back to the snapshot");

        var d = ModdedFixture.Create(json, standard);
        var emptyStory = StoryTemplates.Read(d.Table, null);
        check(emptyStory.VisitApiQuests.Count == 0 && emptyStory.VisitApiVariables.Count == 0,
            "story templates without dialogue or VisitAPI quests carry no VisitAPI state");

        var visitTemplate = new MongoId("333333333333333333333333");
        var plainTemplate = new MongoId("444444444444444444444444");
        var noConditionsTemplate = new MongoId("555555555555555555555555");
        var validVariable = new MongoId("666666666666666666666666");
        var rewardVariable = new MongoId("777777777777777777777777");
        var ignoredScope = new MongoId("888888888888888888888888");
        var missingScope = new MongoId("999999999999999999999999");
        var ignoredType = new MongoId("aaaaaaaaaaaaaaaaaaaaaaaa");
        var unlinkedVariable = new MongoId("c1c1c1c1c1c1c1c1c1c1c1c1");
        var questLinkedVariable = new MongoId("c2c2c2c2c2c2c2c2c2c2c2c2");
        var startedVariable = new MongoId("d1d1d1d1d1d1d1d1d1d1d1d1");
        var finishVariable = new MongoId("d2d2d2d2d2d2d2d2d2d2d2d2");
        var successVariable = new MongoId("e1e1e1e1e1e1e1e1e1e1e1e1");
        var failVariable = new MongoId("e2e2e2e2e2e2e2e2e2e2e2e2");
        var listVariable = new MongoId("f1f1f1f1f1f1f1f1f1f1f1f1");
        var plainVariable = new MongoId("f2f2f2f2f2f2f2f2f2f2f2f2");
        var linkedExtraVariable = new MongoId("f3f3f3f3f3f3f3f3f3f3f3f3");
        d.RegisterQuestTemplate(visitTemplate);
        d.Table.Quests[visitTemplate].ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { });
        d.Table.Quests[visitTemplate].Conditions.Started = [VariableCondition(TargetOf(startedVariable))];
        d.Table.Quests[visitTemplate].Conditions.AvailableForStart.Add(null!);
        d.Table.Quests[visitTemplate].Conditions.AvailableForStart.Add(new QuestCondition
        {
            Id = new MongoId(), DynamicLocale = false, ConditionType = "GlobalVariableValue", Target = null!
        });
        d.Table.Quests[visitTemplate].Conditions.AvailableForStart.Add(VariableCondition(
            new SPTarkov.Server.Core.Utils.Json.ListOrT<string>(null, null)));
        d.Table.Quests[visitTemplate].Conditions.AvailableForStart.Add(VariableCondition(
            new SPTarkov.Server.Core.Utils.Json.ListOrT<string>(null, "not-an-id")));
        d.Table.Quests[visitTemplate].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(validVariable)));
        d.Table.Quests[visitTemplate].Conditions.AvailableForFinish.Add(VariableCondition(TargetOf(finishVariable)));
        d.Table.Quests[visitTemplate].Conditions.Success = [VariableCondition(TargetOf(successVariable))];
        d.Table.Quests[visitTemplate].Conditions.Fail.Add(VariableCondition(TargetOf(failVariable)));
        d.Table.Quests[visitTemplate].Conditions.AutoStart =
        [
            VariableCondition(new SPTarkov.Server.Core.Utils.Json.ListOrT<string>(
                new List<string> { "not-an-id", listVariable.ToString() }, null))
        ];
        d.Table.Quests[visitTemplate].Rewards = new()
        {
            ["Success"] =
            [
                null!,
                new Reward
                {
                    Id = new MongoId(), Type = RewardType.GlobalVariable, Target = null, Value = 1
                },
                new Reward { Id = new MongoId(), Type = RewardType.GlobalVariable, Target = "invalid", Value = 1 },
                new Reward
                {
                    Id = new MongoId(), Type = RewardType.GlobalVariable, Target = rewardVariable.ToString(), Value = 1
                }
            ],
            ["Fail"] = null!
        };
        d.RegisterQuestTemplate(plainTemplate);
        d.Table.Quests[plainTemplate].ExtensionData!["othermod"] = "not visitapi";
        d.Table.Quests[plainTemplate].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(plainVariable)));
        d.RegisterQuestTemplate(noConditionsTemplate);
        d.Table.Quests[noConditionsTemplate].Conditions = null!;
        d.Table.Quests[noConditionsTemplate].ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { });
        d.Table.Quests[new MongoId("bbbbbbbbbbbbbbbbbbbbbbbb")] = null!;
        var malformedStory = StoryTemplates.Read(d.Table with
        {
            Dialogue = DialogueTable(
                null!,
                new TraderDialogElement
                {
                    Id = new MongoId(), IsStart = false, MainVariable = new MongoId(), MainTrader = new MongoId(),
                    SubTraders = [], Lines = null!, StartPoints = [], LocalizationDictionary = []
                },
                DialogueElement(
                    null!,
                    new TraderDialogLine
                    {
                        Id = new MongoId(), DialogSide = "Npc", IconType = "default",
                        AnimationData = null!, Trigger = null!, Actions = null!
                    },
                    DialogueLine(
                        null!,
                        DialogueAction("SetVariable", "Profile", validVariable),
                        DialogueAction("SetVariable", "Profile", linkedExtraVariable),
                        DialogueAction("SetVariable", "Dialogue", ignoredScope),
                        DialogueAction("SetVariable", null, missingScope),
                        DialogueAction("SetVariable", "Profile", null),
                        DialogueAction(null, "Profile", ignoredType),
                        DialogueAction("ShowNotification", "Profile", ignoredType))),
                DialogueElement(DialogueLine(
                    DialogueAction("ShowNotification", "Profile", null, questId: visitTemplate),
                    DialogueAction("SetVariable", "Profile", questLinkedVariable))),
                DialogueElement(DialogueLine(
                    DialogueAction("SetVariable", "Profile", unlinkedVariable))))
        }, null);
        check(malformedStory.VisitApiQuests.SetEquals([visitTemplate, noConditionsTemplate]) &&
              malformedStory.VisitApiVariables.SetEquals([
                  validVariable, rewardVariable, startedVariable, finishVariable, successVariable,
                  failVariable, listVariable, linkedExtraVariable, questLinkedVariable
              ]) &&
              !malformedStory.VisitApiVariables.Contains(ignoredScope) &&
              !malformedStory.VisitApiVariables.Contains(missingScope) &&
              !malformedStory.VisitApiVariables.Contains(ignoredType) &&
              !malformedStory.VisitApiVariables.Contains(unlinkedVariable) &&
              !malformedStory.VisitApiVariables.Contains(plainVariable),
            "VisitAPI template extraction ignores malformed fields and only reads linked dialogue variables");

        var noConditions = ModdedFixture.Create(json, standard);
        var noConditionsQuest = new MongoId("a1a1a1a1a1a1a1a1a1a1a1a1");
        var noConditionsReward = new MongoId("a2a2a2a2a2a2a2a2a2a2a2a2");
        noConditions.RegisterQuestTemplate(noConditionsQuest);
        noConditions.Table.Quests[noConditionsQuest].ExtensionData!["visitapi"] =
            JsonSerializer.SerializeToElement(new { });
        noConditions.Table.Quests[noConditionsQuest].Conditions = null!;
        noConditions.Table.Quests[noConditionsQuest].Rewards = new()
        {
            ["Success"] =
            [
                new Reward
                {
                    Id = new MongoId(), Type = RewardType.GlobalVariable,
                    Target = noConditionsReward.ToString(), Value = 1
                }
            ]
        };
        var noConditionsStory = StoryTemplates.Read(noConditions.Table, null);
        check(noConditionsStory.VisitApiQuests.Contains(noConditionsQuest) &&
              noConditionsStory.VisitApiVariables.SetEquals([noConditionsReward]),
            "a VisitAPI quest with null Conditions still collects GlobalVariable reward targets");

        var linkage = ModdedFixture.Create(json, standard);
        var linkageQuest = new MongoId("b1b1b1b1b1b1b1b1b1b1b1b1");
        var linkedV1 = new MongoId("b2b2b2b2b2b2b2b2b2b2b2b2");
        var linkedV2 = new MongoId("b3b3b3b3b3b3b3b3b3b3b3b3");
        var unlinkedV = new MongoId("b4b4b4b4b4b4b4b4b4b4b4b4");
        linkage.RegisterQuestTemplate(linkageQuest);
        linkage.Table.Quests[linkageQuest].ExtensionData!["visitapi"] = JsonSerializer.SerializeToElement(new { });
        var linkageStory = StoryTemplates.Read(linkage.Table with
        {
            Dialogue = DialogueTable(
                DialogueElement(DialogueLine(
                    DialogueAction("SetVariable", "Profile", linkedV1),
                    DialogueAction("SetVariable", "Profile", linkedV2))),
                DialogueElement(DialogueLine(
                    DialogueAction("ShowNotification", "Profile", null, questId: linkageQuest),
                    DialogueAction("SetVariable", "Profile", linkedV1))),
                DialogueElement(DialogueLine(
                    DialogueAction("SetVariable", "Profile", unlinkedV))))
        }, null);
        check(linkageStory.VisitApiVariables.SetEquals([linkedV1, linkedV2]) &&
              !linkageStory.VisitApiVariables.Contains(unlinkedV),
            "dialogue variables linked through a VisitAPI quest expand transitively regardless of element order");

        var gate = ModdedFixture.Create(json, standard);
        var gp = gate.Pmc;
        gate.RegisterQuestTemplate(visitQuest);
        gate.Table.Quests[visitQuest].ExtensionData!["QuestName"] = JsonSerializer.SerializeToElement("尝试联系SORA");
        gate.Table.Quests[visitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitChanged)));
        var endingStory = StoryTemplates.Read(gate.Table with
        {
            Endings = new SPTarkov.Server.Core.Models.Eft.Quests.EndingsResponse
            {
                Elements =
                [
                    new SPTarkov.Server.Core.Models.Eft.Quests.EndingElement
                    {
                        Id = new MongoId(),
                        Conditions =
                        [
                            new QuestCondition
                            {
                                Id = new MongoId(), DynamicLocale = false, ConditionType = "Quest",
                                Target = TargetOf(visitQuest)
                            }
                        ]
                    }
                ]
            }
        }, null);
        check(endingStory.EndingQuests.SetEquals([visitQuest]) &&
              endingStory.VisitApiQuests.SetEquals([visitQuest]) &&
              endingStory.VisitApiVariables.SetEquals([visitChanged]),
            "a VisitAPI quest listed as an ending is read from templates");
        var gateTask = TaskStatus(visitQuest, QuestStatusEnum.Started);
        gp.Quests = [gateTask];
        gp.Variables = new() { [visitChanged] = 0, [normalVariable] = 5 };
        var gateSaved = gate.Capture([Options.Quests]);
        gp.Variables[visitChanged] = 2;
        gp.Variables[visitCreated] = 1;
        gp.Variables[normalVariable] = 9;
        await gate.Plan(gate.Load(gateSaved), [Options.Quests], story: endingStory);
        check(gp.Quests.Single(q => q.QId == visitQuest).Status == QuestStatusEnum.Started &&
              gp.Variables[visitChanged] == 0 &&
              !gp.Variables.ContainsKey(visitCreated) &&
              gp.Variables[normalVariable] == 5,
            "a VisitAPI quest skipped as an ending does not preserve VisitAPI variables");

        var ended = ModdedFixture.Create(json, standard);
        var endedPmc = ended.Pmc;
        ended.RegisterQuestTemplate(visitQuest);
        ended.Table.Quests[visitQuest].ExtensionData!["QuestName"] = JsonSerializer.SerializeToElement("尝试联系SORA");
        ended.Table.Quests[visitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitChanged)));
        ended.Table.Quests[visitQuest].Conditions.AvailableForStart.Add(VariableCondition(TargetOf(visitCreated)));
        var endedStory = StoryTemplates.Read(ended.Table with
        {
            Endings = new SPTarkov.Server.Core.Models.Eft.Quests.EndingsResponse
            {
                Elements =
                [
                    new SPTarkov.Server.Core.Models.Eft.Quests.EndingElement
                    {
                        Id = new MongoId(),
                        Conditions =
                        [
                            new QuestCondition
                            {
                                Id = new MongoId(), DynamicLocale = false, ConditionType = "Quest",
                                Target = TargetOf(visitQuest)
                            }
                        ]
                    }
                ]
            }
        }, null);
        var endedTask = TaskStatus(visitQuest, QuestStatusEnum.Started);
        endedPmc.Quests = [endedTask];
        endedPmc.Variables = new() { [visitChanged] = 0, [normalVariable] = 5 };
        var endedSaved = ended.Capture([Options.Quests]);
        endedTask.Status = QuestStatusEnum.Success;
        endedPmc.Variables[visitChanged] = 2;
        endedPmc.Variables[visitCreated] = 1;
        endedPmc.Variables[normalVariable] = 9;
        await ended.Plan(ended.Load(endedSaved), [Options.Quests], story: endedStory);
        check(endedPmc.Quests.Single(q => q.QId == visitQuest).Status == QuestStatusEnum.Success &&
              endedPmc.Variables[visitChanged] == 2 &&
              endedPmc.Variables[visitCreated] == 1 &&
              endedPmc.Variables[normalVariable] == 5,
            "a VisitAPI quest completed after capture and skipped as an ending still preserves its variables");
    }

    private static TraderDialogs DialogueTable(params TraderDialogElement[] elements) =>
        new() { Elements = [.. elements] };

    private static TraderDialogElement DialogueElement(params TraderDialogLine[] lines) => new()
    {
        Id = new MongoId(),
        IsStart = false,
        MainVariable = new MongoId(),
        MainTrader = new MongoId(),
        SubTraders = [],
        Lines = [.. lines],
        StartPoints = [],
        LocalizationDictionary = []
    };

    private static TraderDialogLine DialogueLine(params TraderDialogAction[] actions) => new()
    {
        Id = new MongoId(),
        DialogSide = "Npc",
        IconType = "default",
        AnimationData = null!,
        Trigger = null!,
        Actions = [.. actions]
    };

    private static TraderDialogAction DialogueAction(string? type, string? saveScope, MongoId? variableId,
        MongoId? questId = null) => new()
    {
        Id = new MongoId(),
        Type = type!,
        SaveScope = saveScope,
        VariableId = variableId,
        QuestId = questId
    };

    private static SpecialSetup CreateSpecialSetup(JsonUtil json, JsonNode standard)
    {
        var f = ModdedFixture.Create(json, standard);
        var pocket = f.Pocket;
        var known = Enumerable.Range(1, 3)
            .Select(i => f.Add(pocket, $"SpecialSlot{i}", f.NewTemplate())).ToArray();
        var extra = Enumerable.Range(4, 3)
            .Select(i => f.Add(pocket, $"SpecialSlot{i}", f.NewTemplate())).ToArray();
        var nested = f.Add(extra[1], "mod_special_nested", f.NewTemplate());
        return new SpecialSetup(f, pocket, known, extra, nested);
    }

    private static QuestStatus MakeQuest()
    {
        return new QuestStatus
        {
            QId = new MongoId(),
            StartTime = 1,
            Status = QuestStatusEnum.Started,
            StatusTimers = new()
            {
                [QuestStatusEnum.Started] = 1,
                [QuestStatusEnum.AvailableForFinish] = 99
            },
            CompletedConditions = ["first"]
        };
    }

    private static PmcDataRepeatableQuest Group(string name, QuestStatus quest, string side = "Pmc",
        QuestStatusEnum sptStatus = QuestStatusEnum.Started)
    {
        var entry = new RepeatableQuest
        {
            FailMessageText = "", Note = "", StartedMessageText = "", SuccessMessageText = "",
            DeclinePlayerMessage = "", CompletePlayerMessage = "", ChangeQuestMessageText = "",
            ProgressSource = "", IsKey = false, InstantComplete = false, SecretQuest = false,
            Status = default, RankingModes = [], GameModes = [], ArenaLocations = [],
            Id = quest.QId,
            TraderId = new MongoId(),
            CanShowNotificationsInGame = true,
            ChangeCost = [],
            Conditions = new() { AvailableForFinish = [], AvailableForStart = [], Fail = [] },
            Description = "modded",
            Name = "modded",
            Location = "any",
            Image = "",
            Type = default,
            Side = side,
            Restartable = false
        };
        entry.QuestStatus = new() { QId = quest.QId, Status = 2 };
        entry.SptStatus = sptStatus;
        return new() { Name = name, ActiveQuests = [entry], ChangeRequirement = [] };
    }

    private static int? IntProp(object? value, JsonUtil json, string name)
    {
        if (value == null) return null;
        var node = JsonNode.Parse(json.Serialize(value) ?? "null") as JsonObject;
        if (node == null) return null;
        var property = node.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        if (property == null) return null;
        try { return property.GetValue<int>(); }
        catch
        {
            return int.TryParse(property.ToString(), out var parsed) ? parsed : null;
        }
    }

    private sealed record SpecialSetup(ModdedFixture F, Item Pocket, Item[] Known, Item[] Extra, Item Nested);

    private sealed record BeltSetup(ModdedFixture F, Item Belt, Item Case, Item CaseItem, Item Weapon,
        Item Scope, Item ScopeMod, Item Ammo, Item ModSlot, Item ModSlotChild, string Saved)
    {
        public IEnumerable<Item> All() =>
            [Belt, Case, CaseItem, Weapon, Scope, ScopeMod, Ammo, ModSlot, ModSlotChild];
    }
}

internal sealed class ModdedFixture
{
    private ModdedFixture(JsonUtil json, SptProfile profile, TemplateTable table)
    {
        Json = json;
        Profile = profile;
        Table = table;
    }

    public JsonUtil Json { get; }
    public SptProfile Profile { get; }
    public TemplateTable Table { get; }
    public PmcData Pmc => Profile.CharacterData!.PmcData!;
    public List<Item> Items => Pmc.Inventory!.Items!;
    public string EquipmentId => Pmc.Inventory!.Equipment!.Value.ToString();
    public string StashId => Pmc.Inventory!.Stash!.Value.ToString();
    public Item Pocket => Slot(Options.Pockets);

    // The character template of the current game data comes with an item in the first special equipment
    // slot. The fixtures equip their own, so the template's item is left out unless a test asks for it.
    public static JsonNode LoadCharacterTemplate(string runtime, bool withStockSpecialEquipment = false)
    {
        var node = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(runtime, "SPT_Data", "database",
            "templates", "profiles.json")))!["Standard"]!["bear"]!["character"]!;
        if (!withStockSpecialEquipment)
        {
            static string? Text(JsonNode? item, string name) => (string?)item?[name];
            var items = node["Inventory"]!["items"]!.AsArray();
            var pockets = items.Where(i => Text(i, "slotId") == Options.Pockets)
                .Select(i => Text(i, "_id")).ToHashSet();
            foreach (var item in items.Where(i => Text(i, "slotId") == "SpecialSlot1" &&
                                                 Text(i, "parentId") is { } parent && pockets.Contains(parent))
                         .ToList())
                items.Remove(item);
        }
        node["Info"]!["RegistrationDate"] = 1234;
        node["aid"] = 1234;
        return node;
    }

    public static ModdedFixture Create(JsonUtil json, JsonNode standard)
    {
        var node = JsonNode.Parse(standard.ToJsonString())!;
        node["Info"]!["RegistrationDate"] = 1234;
        node["aid"] = 1234;
        var pmc = json.Deserialize<PmcData>(node.ToJsonString())!;
        pmc.Id = new MongoId();
        var profile = new SptProfile
        {
            ProfileInfo = new SPTarkov.Server.Core.Models.Eft.Profile.Info { ProfileId = new MongoId() },
            CharacterData = new Characters { PmcData = pmc }
        };
        var inventory = pmc.Inventory!;
        foreach (var duplicate in inventory.Items!.GroupBy(i => i.Id).SelectMany(g => g.Skip(1)).ToList())
            duplicate.Id = new MongoId();
        pmc.Quests ??= [];
        pmc.RepeatableQuests ??= [];
        pmc.TaskConditionCounters ??= [];
        pmc.Variables ??= [];
        var table = Activator.CreateInstance<TemplateTable>() with
        {
            Items = inventory.Items!.Select(i => i.Template).Distinct()
                .ToDictionary(x => x, x => new TemplateItem { Id = x, Properties = null! }),
            Quests = new Dictionary<MongoId, Quest>()
        };
        return new ModdedFixture(json, profile, table);
    }

    public Item Slot(string key) => Items.Single(i =>
        string.Equals(i.ParentId, EquipmentId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(i.SlotId, key, StringComparison.OrdinalIgnoreCase));

    public MongoId NewTemplate()
    {
        var id = new MongoId();
        Table.Items[id] = new TemplateItem { Id = id, Properties = null! };
        return id;
    }

    public static Quest QuestTemplate(MongoId id) => new()
    {
        FailMessageText = "", Note = "", StartedMessageText = "", SuccessMessageText = "",
        DeclinePlayerMessage = "", CompletePlayerMessage = "", ChangeQuestMessageText = "",
        ProgressSource = "", IsKey = false, InstantComplete = false, SecretQuest = false,
        Status = default, RankingModes = [], GameModes = [], ArenaLocations = [],
        Id = id,
        CanShowNotificationsInGame = false,
        Conditions = new QuestConditionTypes
        {
            Started = [], AvailableForFinish = [], AvailableForStart = [], Success = [], Fail = []
        },
        Description = "quest",
        Name = "quest",
        TraderId = new MongoId(),
        Location = "any",
        Image = "",
        Type = default,
        Restartable = false,
        Side = "Pmc"
    };

    public void RegisterQuestTemplate(MongoId id) => Table.Quests[id] = QuestTemplate(id);

    public Item Add(Item parent, string slotId, MongoId template) => Add(parent.Id.ToString(), slotId, template);

    public Item Add(string parentId, string slotId, MongoId template)
    {
        var item = new Item
        {
            Id = new MongoId(), ParentId = parentId, SlotId = slotId, Template = template
        };
        Items.Add(item);
        return item;
    }

    public string Capture(HashSet<string>? keys = null) =>
        Json.Serialize(Snapshot.Capture(Profile, keys ?? Options.All))!;

    public Snapshot Load(string text) => Json.Deserialize<Snapshot>(text)!;

    public Task Plan(Snapshot shot, HashSet<string> keys, Func<MongoId, bool>? templateExists = null,
        bool restoreCompletedQuests = false, Func<MongoId, bool>? questTemplateExists = null,
        Func<MongoId, TemplateItem?>? templateLookup = null, StoryTemplates? story = null) =>
        shot.Plan(Profile, keys, templateExists ?? (id => Table.Items.ContainsKey(id)),
                restoreCompletedQuests, questTemplateExists,
                templateLookup: templateLookup ?? (id => Table.Items.GetValueOrDefault(id)), story: story)
            .Commit(() => Task.CompletedTask);

    public bool UniqueIds() => Items.Select(i => i.Id).Distinct().Count() == Items.Count;
}
