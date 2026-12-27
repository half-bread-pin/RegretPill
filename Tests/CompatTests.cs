using System.Reflection;
using System.Text.Json.Nodes;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers.Static;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using Path = System.IO.Path;

namespace RegretPill.Tests;

internal static class CompatTests
{
    private const string Secured = "SecuredContainer";
    private const string KmCaseId = "6707ed1c4b4d4b6d00000001";
    private const string KmVaultId = "6707ed1c4b4d4b6d00000002";
    private const string KmKeyCategoryId = "543be5e94bdc2df1348b4568";
    private const string RubId = "5449016a4bdc2d6f028b456f";

    public static async Task Run(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        var raidPriority = typeof(RaidRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var profilePriority = typeof(ProfileStaticRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var notifierPriority = typeof(NotifierStaticRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        check(raidPriority == 399990 && profilePriority == 400000 && notifierPriority == 400000 &&
              raidPriority < profilePriority && raidPriority < notifierPriority,
            "RaidRouter priority precedes ProfileStaticRouter and NotifierStaticRouter for profile routes");
        await ProfileSelectHealthReapply(json, standard, runtime, check);
        await TraderGenPocketConflict(json, standard, runtime, check);
        await MissingQuestTemplateRestore(json, standard, runtime, check);
        await KeymasterTransitDuplication(json, standard, runtime, check);
        await KeymasterKeyStates(json, standard, runtime, check);
        await KeymasterBoxAdoption(json, standard, runtime, check);
        await KeymasterRestoreFailure(json, standard, runtime, check);
        await KeymasterAbsentTemplates(json, standard, runtime, check);
        await KeymasterListEntriesCleanup(json, standard, runtime, check);
        await KeymasterCustomRootAdoption(json, standard, runtime, check);
        await KeymasterBoxPairing(json, standard, runtime, check);
        await KeymasterLooseKeyInBox(json, standard, runtime, check);
        await KeymasterMailCopy(json, standard, runtime, check);
        await KeymasterKeyClassification(json, standard, runtime, check);
        await KeymasterAliasReferences(json, standard, runtime, check);
        await KeymasterSaveFailure(json, standard, runtime, check);
    }

    private static async Task MissingQuestTemplateRestore(JsonUtil json, JsonNode standard,
        string runtime, Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests], [Options.Quests], false);
            var s = env.AddSession(standard);
            var questId = new MongoId();
            s.RegisterQuestTemplate(questId);
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Started));
            var counter = new TaskConditionCounter { Id = new MongoId(), SourceId = questId, Value = 2 };
            s.Pmc.TaskConditionCounters![counter.Id.GetValueOrDefault()] = counter;
            s.Pmc.Variables![questId] = 11;
            await s.Start("Pmc");
            await s.End();

            env.Table.Quests!.Remove(questId);
            s.Pmc.Quests.RemoveAll(q => q.QId == questId);
            s.Pmc.TaskConditionCounters.Remove(counter.Id.GetValueOrDefault());
            s.Pmc.Variables.Remove(questId);

            var reply = await s.Restore([Options.Quests]);
            check(Code(reply) == "ok" &&
                  s.Pmc.Quests!.All(q => q.QId != questId) &&
                  s.Pmc.TaskConditionCounters.Values.All(c => c.SourceId != questId) &&
                  !s.Pmc.Variables.ContainsKey(questId),
                "restore skips snapshot quest whose SPT template was removed and returns ok");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests], [Options.Quests], false);
            var s = env.AddSession(standard);
            var questId = new MongoId();
            s.RegisterQuestTemplate(questId);
            var quest = MakeQuest(questId, QuestStatusEnum.Started);
            s.Pmc.Quests!.Add(quest);
            var counter = new TaskConditionCounter { Id = new MongoId(), SourceId = questId, Value = 2 };
            s.Pmc.TaskConditionCounters![counter.Id.GetValueOrDefault()] = counter;
            s.Pmc.Variables![questId] = 11;
            await s.Start("Pmc");
            await s.End();

            quest.Status = QuestStatusEnum.Fail;
            quest.CompletedConditions = ["changed"];
            counter.Value = 7;
            s.Pmc.Variables[questId] = 19;

            var reply = await s.Restore([Options.Quests]);
            var restored = s.Pmc.Quests!.Single(q => q.QId == questId);
            check(Code(reply) == "ok" &&
                  restored.Status == QuestStatusEnum.Started &&
                  restored.CompletedConditions!.Count == 0 &&
                  s.Pmc.TaskConditionCounters[counter.Id.GetValueOrDefault()].Value == 2 &&
                  s.Pmc.Variables[questId] == 11,
                "restore keeps normal quest whose SPT template exists");
        }
    }

    private static async Task KeymasterTransitDuplication(JsonUtil json, JsonNode standard,
        string runtime, Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var rubTpl = RegisterItemTemplate(env, new MongoId(RubId));
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a1 = AddKey(s.Fixture, box, keyTpl, 3);
            var a2 = AddKey(s.Fixture, box, keyTpl, 7);
            var cash = AddCash(s.Fixture, box, rubTpl, 5000);
            var boxId = box.Id;
            var a1Id = a1.Id;
            var a2Id = a2.Id;
            var cashId = cash.Id;
            await Capture(s);

            // Keymaster returns both keys to the stash after the raid and loads a spare key into the case.
            a1.ParentId = s.Fixture.StashId;
            a1.SlotId = "hideout";
            a1.Location = null;
            a1.Upd!.Key!.NumberOfUsages = 99;
            a2.ParentId = s.Fixture.StashId;
            a2.SlotId = "hideout";
            a2.Location = null;
            var b1 = AddKey(s.Fixture, box, keyTpl, 4);
            var b1Id = b1.Id;
            var extraCash = AddCash(s.Fixture, box, rubTpl, 900);
            var extraCashId = extraCash.Id;

            var reply = await s.Restore([Secured]);
            var restored = s.Fixture.Slot(Secured);
            var restoredKeyCount = s.Fixture.Items.Count(i =>
                i.ParentId == restored.Id.ToString() && i.Template == keyTpl);
            var a1Restored = ItemById(s.Fixture, a1Id);
            var a2Restored = ItemById(s.Fixture, a2Id);
            var cashRestored = ItemById(s.Fixture, cashId);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restored.Id == boxId && restored.Template == caseTpl &&
                  restoredKeyCount == 2 &&
                  a1Restored != null && a1Restored.ParentId == restored.Id.ToString() &&
                  a1Restored.Upd?.Key?.NumberOfUsages == 3 &&
                  a2Restored != null && a2Restored.ParentId == restored.Id.ToString() &&
                  a2Restored.Upd?.Key?.NumberOfUsages == 7 &&
                  cashRestored != null && cashRestored.ParentId == restored.Id.ToString() &&
                  cashRestored.Template == rubTpl && cashRestored.Upd?.StackObjectsCount == 5000 &&
                  s.Fixture.Items.All(i => i.Id != b1Id && i.Id != extraCashId) &&
                  s.Fixture.UniqueIds(),
                "Keymaster restore adopts snapshot keys from the stash and drops extra current cash");
            check(mail != null && mail.SessionId == s.Id &&
                  mail.Message == "返还部分Keymaster模组管理的钥匙，其余已在仓库中进行还原。" &&
                  mail.MaxStorageTimeSeconds == 172800 && mail.Items.Count == 1 &&
                  mail.Items[0].Template == keyTpl && mail.Items[0].Id != b1Id &&
                  mail.Items[0].ParentId == null && mail.Items[0].SlotId == null &&
                  mail.Items[0].Location == null && mail.Items[0].Upd?.Key?.NumberOfUsages == 4,
                "extra Keymaster key leaves by mail with exact text, lifetime and a clean root copy");
        }
    }

    private static async Task KeymasterKeyStates(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var k1 = AddKey(s.Fixture, box, keyTpl, 4);
            var k1Id = k1.Id;
            await Capture(s);
            k1.Upd!.Key!.NumberOfUsages = 9;

            var reply = await s.Restore([Secured]);
            var restoredBox = s.Fixture.Slot(Secured);
            var restored = ItemById(s.Fixture, k1Id);
            check(Code(reply) == "ok" && env.Mailer.Attempts == 0 &&
                  restored != null && restored.ParentId == restoredBox.Id.ToString() &&
                  restored.Upd?.Key?.NumberOfUsages == 4 && s.Fixture.UniqueIds(),
                "snapshot key still in the selected case is restored in place and not mailed");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var k1 = AddKey(s.Fixture, box, keyTpl, 5);
            var k1Id = k1.Id;
            await Capture(s);
            s.Fixture.Items.Remove(k1);

            var reply = await s.Restore([Secured]);
            var restoredBox = s.Fixture.Slot(Secured);
            var restored = ItemById(s.Fixture, k1Id);
            check(Code(reply) == "ok" && env.Mailer.Attempts == 0 &&
                  restored != null && restored.ParentId == restoredBox.Id.ToString() &&
                  restored.Template == keyTpl && restored.Upd?.Key?.NumberOfUsages == 5 &&
                  s.Fixture.UniqueIds(),
                "snapshot key missing from the profile is recreated in the box with snapshot state");
        }
    }

    private static async Task KeymasterBoxAdoption(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a1 = AddKey(s.Fixture, box, keyTpl, 2);
            var boxId = box.Id;
            var a1Id = a1.Id;
            await Capture(s);

            s.Fixture.Items.RemoveAll(i => i.Id == boxId || i.Id == a1Id || i.ParentId == boxId.ToString());
            var y = new Item
            {
                Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
            };
            s.Fixture.Items.Add(y);
            var z = AddKey(s.Fixture, y, keyTpl, 6);
            var yId = y.Id;
            var zId = z.Id;

            var reply = await s.Restore([Secured]);
            var restored = s.Fixture.Slot(Secured);
            var restoredKey = ItemById(s.Fixture, a1Id);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restored.Id == yId && restored.Template == caseTpl &&
                  s.Fixture.Items.Count(i => i.Template == caseTpl) == 1 &&
                  restoredKey != null && restoredKey.ParentId == restored.Id.ToString() &&
                  restoredKey.Upd?.Key?.NumberOfUsages == 2 &&
                  s.Fixture.Items.All(i => i.Id != zId) &&
                  mail != null && mail.Items.Count == 1 && mail.Items[0].Template == keyTpl &&
                  mail.Items[0].Id != zId && mail.Items[0].Upd?.Key?.NumberOfUsages == 6 &&
                  s.Fixture.UniqueIds(),
                "lost case is replaced by the current case from the stash and its extra key is mailed");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var rubTpl = RegisterItemTemplate(env, new MongoId(RubId));
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a1 = AddKey(s.Fixture, box, keyTpl, 2);
            var boxId = box.Id;
            var a1Id = a1.Id;
            await Capture(s);

            box.ParentId = s.Fixture.StashId;
            box.SlotId = "hideout";
            box.Location = null;
            var b = AddKey(s.Fixture, box, keyTpl, 5);
            var droppedCash = AddCash(s.Fixture, box, rubTpl, 1200);
            var y = new Item
            {
                Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
            };
            s.Fixture.Items.Add(y);
            var z = AddKey(s.Fixture, y, keyTpl, 8);
            var bId = b.Id;
            var zId = z.Id;
            var droppedCashId = droppedCash.Id;
            var yId = y.Id;

            var reply = await s.Restore([Secured]);
            var restored = s.Fixture.Slot(Secured);
            var restoredKey = ItemById(s.Fixture, a1Id);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restored.Id == boxId &&
                  s.Fixture.Items.Count(i => i.Template == caseTpl) == 1 &&
                  restoredKey != null && restoredKey.ParentId == restored.Id.ToString() &&
                  restoredKey.Upd?.Key?.NumberOfUsages == 2 &&
                  s.Fixture.Items.All(i => i.Id != yId && i.Id != bId && i.Id != zId &&
                                           i.Id != droppedCashId) &&
                  mail != null && mail.Items.Count == 2 &&
                  mail.Items.All(i => i.Template == keyTpl && i.Id != bId && i.Id != zId &&
                                      i.ParentId == null && i.SlotId == null && i.Location == null) &&
                  mail.Items.Select(i => i.Upd?.Key?.NumberOfUsages).ToHashSet().SetEquals([5, 8]) &&
                  s.Fixture.UniqueIds(),
                "same-ID case is adopted and the other case with its keys and cash is removed or mailed");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var vaultTpl = RegisterItemTemplate(env, new MongoId(KmVaultId));
            var keyTpl = RegisterKeyTemplate(env);
            var bag = s.Fixture.Slot("Backpack");
            var vault = s.Fixture.Add(bag, "main", vaultTpl);
            var a1 = AddKey(s.Fixture, vault, keyTpl, 3);
            var bagId = bag.Id;
            var vaultId = vault.Id;
            var a1Id = a1.Id;
            await Capture(s);

            s.Fixture.Items.RemoveAll(i =>
                i.Id == vaultId || i.Id == a1Id || i.ParentId == vaultId.ToString());
            var y = new Item
            {
                Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = vaultTpl
            };
            s.Fixture.Items.Add(y);
            var z = AddKey(s.Fixture, y, keyTpl, 4);
            var yId = y.Id;
            var zId = z.Id;

            var reply = await s.Restore(["Backpack"]);
            var restoredBag = s.Fixture.Slot("Backpack");
            var restoredVault = ItemById(s.Fixture, yId);
            var restoredKey = ItemById(s.Fixture, a1Id);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restoredBag.Id == bagId &&
                  s.Fixture.Items.Count(i => i.Template == vaultTpl) == 1 &&
                  restoredVault != null && restoredVault.ParentId == restoredBag.Id.ToString() &&
                  restoredKey != null && restoredKey.ParentId == restoredVault.Id.ToString() &&
                  restoredKey.Upd?.Key?.NumberOfUsages == 3 &&
                  s.Fixture.Items.All(i => i.Id != zId) &&
                  mail != null && mail.Items.Count == 1 && mail.Items[0].Template == keyTpl &&
                  mail.Items[0].Upd?.Key?.NumberOfUsages == 4 &&
                  s.Fixture.UniqueIds(),
                "Keymaster Vault carried in the snapshot adopts the current Vault and mails an extra key");
        }
    }

    private static async Task KeymasterRestoreFailure(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env, maxUsage: 2);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a1 = AddKey(s.Fixture, box, keyTpl, 4);
            var a1Id = a1.Id;
            await Capture(s);
            var b1 = AddKey(s.Fixture, box, keyTpl, 1);
            var b1Id = b1.Id;
            var before = json.Serialize(s.Fixture.Profile);

            var reply = await s.Restore([Secured]);
            var keptKey = ItemById(s.Fixture, a1Id);
            check(Code(reply) == "invalid" && env.Mailer.Attempts == 0 &&
                  env.Mailer.SentMessages.Count == 0 && json.Serialize(s.Fixture.Profile) == before &&
                  keptKey != null && keptKey.ParentId == box.Id.ToString() &&
                  keptKey.Upd?.Key?.NumberOfUsages == 4 && ItemById(s.Fixture, b1Id) != null,
                "template conflict cancels the Keymaster restore without sending mail or changing the profile");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a1 = AddKey(s.Fixture, box, keyTpl, 3);
            var a1Id = a1.Id;
            await Capture(s);
            var b1 = AddKey(s.Fixture, box, keyTpl, 6);
            var b1Id = b1.Id;
            env.Mailer.ThrowOnSend = true;

            var reply = await s.Restore([Secured]);
            var restoredKey = ItemById(s.Fixture, a1Id);
            check(Code(reply) == "ok" && env.Mailer.Attempts == 1 &&
                  env.Mailer.SentMessages.Count == 0 &&
                  restoredKey != null && restoredKey.Upd?.Key?.NumberOfUsages == 3 &&
                  s.Fixture.Items.All(i => i.Id != b1Id) && s.Fixture.UniqueIds(),
                "mail failure does not fail or roll back a Keymaster restore");
        }
    }

    private static async Task KeymasterAbsentTemplates(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var itemTpl = RegisterItemTemplate(env);
            var box = s.Fixture.Slot(Secured);
            var child = s.Fixture.Add(box, "main", itemTpl);
            child.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            child.Upd = new Upd { StackObjectsCount = 2 };
            var childId = child.Id;
            await Capture(s);

            child.ParentId = s.Fixture.StashId;
            child.SlotId = "hideout";
            child.Location = null;
            var reply = await s.Restore([Secured]);
            var restoredBox = s.Fixture.Slot(Secured);
            var copies = s.Fixture.Items.Where(i => i.Template == itemTpl).ToList();
            check(Code(reply) == "ok" && env.Mailer.Attempts == 0 &&
                  copies.Count == 2 &&
                  copies.Count(i => i.Id == childId && i.ParentId == s.Fixture.StashId) == 1 &&
                  copies.Count(i => i.ParentId == restoredBox.Id.ToString() && i.Id != childId &&
                                    i.Upd?.StackObjectsCount == 2) == 1 &&
                  s.Fixture.UniqueIds(),
                "profiles without Keymaster templates keep the ordinary restore behavior");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            RegisterItemTemplate(env, new MongoId(KmCaseId));
            RegisterItemTemplate(env, new MongoId(KmVaultId));
            var itemTpl = RegisterItemTemplate(env);
            var box = s.Fixture.Slot(Secured);
            var child = s.Fixture.Add(box, "main", itemTpl);
            child.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            child.Upd = new Upd { StackObjectsCount = 2 };
            var childId = child.Id;
            await Capture(s);

            child.ParentId = s.Fixture.StashId;
            child.SlotId = "hideout";
            child.Location = null;
            var reply = await s.Restore([Secured]);
            var restoredBox = s.Fixture.Slot(Secured);
            var copies = s.Fixture.Items.Where(i => i.Template == itemTpl).ToList();
            check(Code(reply) == "ok" && env.Mailer.Attempts == 0 &&
                  copies.Count == 2 &&
                  copies.Count(i => i.Id == childId && i.ParentId == s.Fixture.StashId) == 1 &&
                  copies.Count(i => i.ParentId == restoredBox.Id.ToString() && i.Id != childId &&
                                    i.Upd?.StackObjectsCount == 2) == 1 &&
                  s.Fixture.UniqueIds(),
                "present Keymaster Case and Vault templates do not affect a profile without boxes");
        }
    }

    private static async Task KeymasterListEntriesCleanup(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a1 = AddKey(s.Fixture, box, keyTpl, 2);
            var boxId = box.Id;
            var a1Id = a1.Id;
            await Capture(s);

            box.ParentId = s.Fixture.StashId;
            box.SlotId = "hideout";
            box.Location = null;
            var extra = AddKey(s.Fixture, box, keyTpl, 5);
            var extraId = extra.Id;
            var inv = s.Pmc.Inventory!;
            inv.FastPanel = new() { ["Item4"] = extraId };
            inv.FavoriteItems = [extraId];
            s.Pmc.CheckedChambers = [extraId.ToString()];
            s.Pmc.CheckedMagazines = new() { [extraId.ToString()] = 9 };
            s.Pmc.InsuredItems = [new InsuredItem { ItemId = extraId, TId = new MongoId() }];

            var reply = await s.Restore([Secured]);
            var restored = s.Fixture.Slot(Secured);
            var restoredKey = ItemById(s.Fixture, a1Id);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restored.Id == boxId &&
                  restoredKey != null && restoredKey.ParentId == restored.Id.ToString() &&
                  restoredKey.Upd?.Key?.NumberOfUsages == 2 &&
                  s.Fixture.Items.All(i => i.Id != extraId) &&
                  (inv.FastPanel ?? []).Values.All(id => id != extraId) &&
                  (inv.FavoriteItems ?? []).All(id => id != extraId) &&
                  (s.Pmc.CheckedChambers ?? []).All(id => id != extraId.ToString()) &&
                  (s.Pmc.CheckedMagazines ?? []).All(kv => kv.Key != extraId.ToString()) &&
                  (s.Pmc.InsuredItems ?? []).All(i => i.ItemId != extraId) &&
                  mail != null && mail.Items.Count == 1 && mail.Items[0].Id != extraId &&
                  s.Fixture.UniqueIds(),
                "FastPanel, favorite, chamber, magazine and insurance entries for mailed keys are removed");
        }
    }

    private static async Task KeymasterCustomRootAdoption(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Options.CustomSlots], [Options.CustomSlots], false);
        var s = env.AddSession(standard);
        var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
        var keyTpl = RegisterKeyTemplate(env);
        var box = s.Fixture.Add(s.Fixture.EquipmentId, "Belt", caseTpl);
        var key = AddKey(s.Fixture, box, keyTpl, 2);
        var boxId = box.Id;
        var keyId = key.Id;
        await Capture(s);
        var shot = s.ReadSnapshot();
        check(shot?.Gear?.CustomRootParents is { } roots &&
              roots.TryGetValue(boxId, out var pocketRoot) && !pocketRoot &&
              shot.Gear.Slots[Options.CustomSlots].Any(i => i.Id == boxId),
            "Keymaster box in a custom slot is captured as an equipment custom root");

        s.Fixture.Items.RemoveAll(i => i.Id == boxId || i.Id == keyId);
        var y = new Item
        {
            Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
        };
        s.Fixture.Items.Add(y);
        var extra = AddKey(s.Fixture, y, keyTpl, 6);
        var yId = y.Id;
        var extraId = extra.Id;

        var reply = await s.Restore([Options.CustomSlots]);
        var restoredBox = s.Fixture.Items.SingleOrDefault(i =>
            i.ParentId == s.Fixture.EquipmentId && i.SlotId == "Belt");
        var restoredKey = ItemById(s.Fixture, keyId);
        var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
        check(Code(reply) == "ok" && restoredBox != null && restoredBox.Id == yId &&
              restoredBox.Template == caseTpl && restoredBox.ParentId == s.Fixture.EquipmentId &&
              restoredKey != null && restoredKey.ParentId == restoredBox.Id.ToString() &&
              restoredKey.Template == keyTpl && restoredKey.Upd?.Key?.NumberOfUsages == 2 &&
              s.Fixture.Items.All(i => i.Id != boxId && i.Id != extraId) &&
              s.Fixture.UniqueIds(),
            "adopted Keymaster custom-slot box follows its remapped CustomRootParents key and keeps its snapshot key");
        check(mail != null && mail.Items.Count == 1 && mail.Items[0].Template == keyTpl &&
              mail.Items[0].Id != extraId && mail.Items[0].Upd?.Key?.NumberOfUsages == 6,
            "extra key of the adopted custom-slot Keymaster box leaves by mail");
    }

    private static async Task KeymasterBoxPairing(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a = AddKey(s.Fixture, box, keyTpl, 2);
            var y = s.Fixture.Add(box, "main", caseTpl);
            var b = AddKey(s.Fixture, y, keyTpl, 3);
            var boxId = box.Id;
            var aId = a.Id;
            var yId = y.Id;
            var bId = b.Id;
            await Capture(s);

            s.Fixture.Items.RemoveAll(i => i.Id == boxId || i.Id == aId || i.Id == yId || i.Id == bId);
            var currentY = new Item
            {
                Id = yId, ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
            };
            s.Fixture.Items.Add(currentY);
            var extra = AddKey(s.Fixture, currentY, keyTpl, 9);
            var extraId = extra.Id;

            var reply = await s.Restore([Secured]);
            var restoredBox = s.Fixture.Slot(Secured);
            var restoredY = ItemById(s.Fixture, yId);
            var restoredA = ItemById(s.Fixture, aId);
            var restoredB = ItemById(s.Fixture, bId);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restoredBox.Id == boxId && restoredBox.Template == caseTpl &&
                  restoredY != null && restoredY.Template == caseTpl &&
                  restoredY.ParentId == boxId.ToString() &&
                  restoredA != null && restoredA.ParentId == boxId.ToString() &&
                  restoredA.Upd?.Key?.NumberOfUsages == 2 &&
                  restoredB != null && restoredB.ParentId == yId.ToString() &&
                  restoredB.Upd?.Key?.NumberOfUsages == 3 &&
                  s.Fixture.Items.Count(i => i.Template == caseTpl) == 2 &&
                  s.Fixture.Items.All(i => i.Id != extraId) && s.Fixture.UniqueIds(),
                "two snapshot boxes pair by exact ID without aliasing one onto the other");
            check(mail != null && mail.Items.Count == 1 && mail.Items[0].Template == keyTpl &&
                  mail.Items[0].Id != extraId && mail.Items[0].Upd?.Key?.NumberOfUsages == 9,
                "extra key of the exact-ID paired box leaves by mail");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Secured], [Secured], false);
            var s = env.AddSession(standard);
            var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
            var keyTpl = RegisterKeyTemplate(env);
            var box = s.Fixture.Slot(Secured);
            box.Template = caseTpl;
            var a = AddKey(s.Fixture, box, keyTpl, 2);
            var boxId = box.Id;
            var aId = a.Id;
            await Capture(s);

            s.Fixture.Items.RemoveAll(i => i.Id == boxId || i.Id == aId);
            var c = new Item
            {
                Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
            };
            var d = new Item
            {
                Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
            };
            s.Fixture.Items.Add(c);
            s.Fixture.Items.Add(d);
            var ck = AddKey(s.Fixture, c, keyTpl, 5);
            var dk = AddKey(s.Fixture, d, keyTpl, 6);
            var cId = c.Id;
            var dId = d.Id;
            var ckId = ck.Id;
            var dkId = dk.Id;
            var expectedId = new[] { cId, dId }.OrderBy(id => id.ToString(), StringComparer.Ordinal).First();

            var reply = await s.Restore([Secured]);
            var restored = s.Fixture.Slot(Secured);
            var restoredA = ItemById(s.Fixture, aId);
            var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
            check(Code(reply) == "ok" && restored.Id == expectedId && restored.Template == caseTpl &&
                  s.Fixture.Items.Count(i => i.Template == caseTpl) == 1 &&
                  restoredA != null && restoredA.ParentId == restored.Id.ToString() &&
                  restoredA.Upd?.Key?.NumberOfUsages == 2 &&
                  s.Fixture.Items.All(i => i.Id != ckId && i.Id != dkId) && s.Fixture.UniqueIds(),
                "exactly one current box is adopted deterministically and other current boxes are removed");
            check(mail != null && mail.Items.Count == 2 &&
                  mail.Items.All(i => i.Template == keyTpl && i.Id != ckId && i.Id != dkId &&
                                      i.ParentId == null && i.SlotId == null && i.Location == null) &&
                  mail.Items.Select(i => i.Upd?.Key?.NumberOfUsages).ToHashSet().SetEquals([5, 6]),
                "keys of adopted and removed extra current boxes leave by mail without duplicates");
        }
    }

    private static async Task KeymasterLooseKeyInBox(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Secured, "Backpack"], [Secured, "Backpack"], false);
        var s = env.AddSession(standard);
        var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
        var keyTpl = RegisterKeyTemplate(env);
        var box = s.Fixture.Slot(Secured);
        box.Template = caseTpl;
        var a = AddKey(s.Fixture, box, keyTpl, 2);
        var bag = s.Fixture.Slot("Backpack");
        var loose = AddKey(s.Fixture, bag, keyTpl, 3);
        var boxId = box.Id;
        var bagId = bag.Id;
        var aId = a.Id;
        var looseId = loose.Id;
        await Capture(s);

        loose.ParentId = box.Id.ToString();
        loose.SlotId = "keys";
        loose.Upd!.Key!.NumberOfUsages = 9;

        var reply = await s.Restore([Secured, "Backpack"]);
        var restoredBag = s.Fixture.Slot("Backpack");
        var restoredBox = s.Fixture.Slot(Secured);
        var restoredA = ItemById(s.Fixture, aId);
        var restoredLoose = ItemById(s.Fixture, looseId);
        check(Code(reply) == "ok" && env.Mailer.Attempts == 0 &&
              restoredBag.Id == bagId && restoredBox.Id == boxId &&
              restoredLoose != null && restoredLoose.ParentId == restoredBag.Id.ToString() &&
              restoredLoose.Template == keyTpl && restoredLoose.Upd?.Key?.NumberOfUsages == 3 &&
              restoredLoose.ParentId != restoredBox.Id.ToString() &&
              restoredA != null && restoredA.ParentId == restoredBox.Id.ToString() &&
              restoredA.Upd?.Key?.NumberOfUsages == 2 &&
              s.Fixture.Items.Count(i => i.Id == looseId) == 1 &&
              s.Fixture.Items.Count(i => i.Template == keyTpl) == 2 && s.Fixture.UniqueIds(),
            "snapshot key outside a box that currently sits in a box is restored at its snapshot location and not mailed");
    }

    private static async Task KeymasterMailCopy(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Secured], [Secured], false);
        var s = env.AddSession(standard);
        var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
        var keyTpl = RegisterKeyTemplate(env);
        var box = s.Fixture.Slot(Secured);
        box.Template = caseTpl;
        var a = AddKey(s.Fixture, box, keyTpl, 2);
        var boxId = box.Id;
        var aId = a.Id;
        await Capture(s);

        box.ParentId = s.Fixture.StashId;
        box.SlotId = "hideout";
        box.Location = null;
        var extra = AddKey(s.Fixture, box, keyTpl, 5);
        extra.Desc = "modified key description";
        extra.ExtensionData ??= new();
        extra.ExtensionData["modField"] = "saved";
        var nested = new Dictionary<string, object> { ["inner"] = 1 };
        extra.ExtensionData["nested"] = nested;
        extra.Upd!.ExtensionData ??= new();
        extra.Upd.ExtensionData["modUpd"] = "savedUpd";
        var extraId = extra.Id;

        var reply = await s.Restore([Secured]);
        var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
        var mailed = mail?.Items.Count == 1 ? mail.Items[0] : null;
        check(Code(reply) == "ok" && mailed != null &&
              mailed.Id != extraId && mailed.ParentId == null && mailed.SlotId == null &&
              mailed.Location == null && mailed.Template == keyTpl &&
              mailed.Desc == "modified key description" && mailed.Upd?.Key?.NumberOfUsages == 5 &&
              !ReferenceEquals(mailed.Upd, extra.Upd) &&
              !ReferenceEquals(mailed.Upd?.Key, extra.Upd?.Key) &&
              !ReferenceEquals(mailed.ExtensionData, extra.ExtensionData) &&
              !ReferenceEquals(mailed.ExtensionData!["nested"], extra.ExtensionData!["nested"]) &&
              mailed.ExtensionData!["modField"]?.ToString() == "saved" &&
              mailed.Upd?.ExtensionData?["modUpd"]?.ToString() == "savedUpd" &&
              s.Fixture.Items.All(i => i.Id != extraId) && s.Fixture.UniqueIds(),
            "mailed Keymaster key keeps its description and deep-copied update and extension state as a clean root");
        if (mailed != null)
        {
            nested["inner"] = 2;
            extra.ExtensionData["modField"] = "changed";
            extra.Upd!.Key!.NumberOfUsages = 77;
            check(mailed.Desc == "modified key description" && mailed.Upd?.Key?.NumberOfUsages == 5 &&
                  mailed.ExtensionData?["modField"]?.ToString() == "saved" &&
                  mailed.Upd?.ExtensionData?["modUpd"]?.ToString() == "savedUpd" &&
                  mailed.ExtensionData?["nested"] is IReadOnlyDictionary<string, object?> mailedNested &&
                  mailedNested["inner"]?.ToString() == "1",
                "mailed Keymaster key copy is independent of later changes to the removed current item");
        }
    }

    private static async Task KeymasterKeyClassification(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Secured], [Secured], false);
        var s = env.AddSession(standard);
        var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
        var keyTpl = RegisterKeyTemplate(env);
        var categoryTpl = new MongoId(KmKeyCategoryId);
        env.Table.Items[categoryTpl] = new TemplateItem { Id = categoryTpl, Parent = default, Properties = null! };
        var box = s.Fixture.Slot(Secured);
        box.Template = caseTpl;
        var a = AddKey(s.Fixture, box, keyTpl, 2);
        var aId = a.Id;
        await Capture(s);

        var categoryItem = s.Fixture.Add(box, "keys", categoryTpl);
        var childKey = AddKey(s.Fixture, box, keyTpl, 6);
        var categoryId = categoryItem.Id;
        var childKeyId = childKey.Id;

        var reply = await s.Restore([Secured]);
        var restoredA = ItemById(s.Fixture, aId);
        var mail = env.Mailer.SentMessages.Count == 1 ? env.Mailer.SentMessages[0] : null;
        check(Code(reply) == "ok" && restoredA != null && restoredA.Upd?.Key?.NumberOfUsages == 2 &&
              s.Fixture.Items.All(i => i.Id != categoryId && i.Id != childKeyId) &&
              mail != null && mail.Items.Count == 1 && mail.Items[0].Template == keyTpl &&
              mail.Items[0].Id != childKeyId && mail.Items[0].Upd?.Key?.NumberOfUsages == 6 &&
              s.Fixture.UniqueIds(),
            "KeyCategory template itself is not mailed as a key while a child template of KeyCategory is");
    }

    private static async Task KeymasterAliasReferences(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Secured], [Secured], false);
        var s = env.AddSession(standard);
        var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
        var keyTpl = RegisterKeyTemplate(env);
        var box = s.Fixture.Slot(Secured);
        box.Template = caseTpl;
        var a = AddKey(s.Fixture, box, keyTpl, 2);
        var boxId = box.Id;
        var aId = a.Id;
        var inv = s.Pmc.Inventory!;
        inv.FastPanel = new() { ["Item4"] = boxId };
        inv.FavoriteItems = [boxId];
        s.Pmc.InsuredItems = [new InsuredItem { ItemId = boxId, TId = new MongoId() }];
        s.Pmc.CheckedChambers = [boxId.ToString()];
        s.Pmc.CheckedMagazines = new() { [boxId.ToString()] = 3 };
        s.Fixture.Profile.InsuranceList =
        [
            new SPTarkov.Server.Core.Models.Eft.Profile.Insurance
            {
                Items = [new Item { Id = boxId, Template = caseTpl, ParentId = boxId.ToString() }]
            }
        ];
        await Capture(s);

        s.Fixture.Items.RemoveAll(i => i.Id == boxId || i.Id == aId || i.ParentId == boxId.ToString());
        var y = new Item
        {
            Id = new MongoId(), ParentId = s.Fixture.StashId, SlotId = "hideout", Template = caseTpl
        };
        s.Fixture.Items.Add(y);
        var yId = y.Id;

        var reply = await s.Restore([Secured]);
        var restored = s.Fixture.Slot(Secured);
        var restoredKey = ItemById(s.Fixture, aId);
        check(Code(reply) == "ok" && restored.Id == yId && restored.Template == caseTpl &&
              restoredKey != null && restoredKey.ParentId == yId.ToString() &&
              restoredKey.Upd?.Key?.NumberOfUsages == 2 &&
              inv.FastPanel != null && inv.FastPanel.TryGetValue("Item4", out var bind) && bind == yId &&
              inv.FavoriteItems != null && inv.FavoriteItems.Contains(yId) &&
              inv.FavoriteItems.All(id => id != boxId) &&
              s.Pmc.InsuredItems != null && s.Pmc.InsuredItems.Count == 1 &&
              s.Pmc.InsuredItems[0].ItemId == yId &&
              s.Pmc.CheckedChambers != null && s.Pmc.CheckedChambers.Contains(yId.ToString()) &&
              !s.Pmc.CheckedChambers.Contains(boxId.ToString()) &&
              s.Pmc.CheckedMagazines != null &&
              s.Pmc.CheckedMagazines.TryGetValue(yId.ToString(), out var magazine) && magazine == 3 &&
              !s.Pmc.CheckedMagazines.ContainsKey(boxId.ToString()) &&
              s.Fixture.Profile.InsuranceList != null && s.Fixture.Profile.InsuranceList.Count == 0 &&
              s.Fixture.Items.All(i => i.Id != boxId) && s.Fixture.UniqueIds(),
            "snapshot box list and insurance references follow the adopted box ID without dangling old IDs");
    }

    private static async Task KeymasterSaveFailure(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime, throwOnError: false);
        env.WriteConfig([Secured], [Secured], false);
        var s = env.AddSession(standard);
        var caseTpl = RegisterItemTemplate(env, new MongoId(KmCaseId));
        var keyTpl = RegisterKeyTemplate(env);
        var box = s.Fixture.Slot(Secured);
        box.Template = caseTpl;
        var a = AddKey(s.Fixture, box, keyTpl, 2);
        var boxId = box.Id;
        var aId = a.Id;
        await Capture(s);

        box.ParentId = s.Fixture.StashId;
        box.SlotId = "hideout";
        box.Location = null;
        var extra = AddKey(s.Fixture, box, keyTpl, 5);
        var extraId = extra.Id;
        var before = json.Serialize(s.Fixture.Profile);
        Directory.CreateDirectory(ProfileFile(env, s));

        var reply = await s.Restore([Secured]);
        var boxAfter = ItemById(s.Fixture, boxId);
        var aAfter = ItemById(s.Fixture, aId);
        var extraAfter = ItemById(s.Fixture, extraId);
        check(Code(reply) == "failed" && env.Mailer.Attempts == 0 &&
              env.Mailer.SentMessages.Count == 0 && json.Serialize(s.Fixture.Profile) == before &&
              boxAfter != null && boxAfter.ParentId == s.Fixture.StashId && boxAfter.SlotId == "hideout" &&
              aAfter != null && aAfter.ParentId == boxId.ToString() &&
              extraAfter != null && extraAfter.ParentId == boxId.ToString() &&
              s.Fixture.UniqueIds(),
            "failed Keymaster save rolls back the profile and sends no mail");
    }

    private static MongoId RegisterItemTemplate(TestEnv env, MongoId? id = null)
    {
        var templateId = id ?? new MongoId();
        // Keys and cash share (0,0) inside a Case/Vault, so those containers define Slots instead of Grids.
        var properties = templateId == new MongoId(KmCaseId) || templateId == new MongoId(KmVaultId)
            ? new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[]
                {
                    FilteredSlot("keys", new MongoId(KmKeyCategoryId)),
                    FilteredSlot("money0", new MongoId(RubId)),
                    FilteredSlot("main", new MongoId(KmCaseId), new MongoId(KmVaultId))
                }
            }
            : templateId == new MongoId(RubId)
                ? new TemplateItemProperties { Width = 1, Height = 1, StackMaxSize = 500000 }
                : new TemplateItemProperties { Width = 1, Height = 1, StackMaxSize = 10 };
        env.Table.Items[templateId] = new TemplateItem { Id = templateId, Properties = properties };
        return templateId;
    }

    private static MongoId RegisterKeyTemplate(TestEnv env, int? maxUsage = null)
    {
        var id = new MongoId();
        env.Table.Items[id] = new TemplateItem
        {
            Id = id,
            Parent = new MongoId(KmKeyCategoryId),
            Properties = new TemplateItemProperties
            {
                Width = 1, Height = 1, StackMaxSize = 1, MaximumNumberOfUsage = maxUsage
            }
        };
        return id;
    }

    private static Slot FilteredSlot(string name, params MongoId[] allowed) => new()
    {
        Id = default, Parent = default, Name = name,
        Properties = new SlotProperties
        {
            Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId>(allowed) } }
        }
    };

    private static Item AddKey(ModdedFixture f, Item parent, MongoId template, int usages)
    {
        var key = f.Add(parent, "keys", template);
        key.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        key.Upd = new Upd { Key = new UpdKey { NumberOfUsages = usages } };
        return key;
    }

    private static Item AddCash(ModdedFixture f, Item parent, MongoId template, double count)
    {
        var cash = f.Add(parent, "money0", template);
        cash.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        cash.Upd = new Upd { StackObjectsCount = count };
        return cash;
    }

    private static async Task Capture(Session session)
    {
        await session.Start("Pmc");
        await session.End();
    }

    private static Item? ItemById(ModdedFixture f, MongoId id)
    {
        var matches = f.Items.Where(i => i.Id == id).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static string? Code(string reply) => JsonNode.Parse(reply)?["Code"]?.GetValue<string>();

    private static string SelectBody(JsonUtil json, Session s) =>
        json.Serialize(new { uid = s.PmcId.ToString() })!;

    private static string ProfileFile(TestEnv env, Session s) =>
        Path.Combine(env.Cwd, "user", "profiles", s.Id.ToString() + ".json");

    private static async Task ProfileSelectHealthReapply(JsonUtil json, JsonNode standard,
        string runtime, Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health], [Options.Health], false);
            var s = env.AddSession(standard);
            s.Pmc.Health!.Energy!.Current = 63;
            var startOut = await s.Start("Pmc", "start-out");
            check(startOut == "start-out" && env.Router.CanHandle("/client/game/profile/list") &&
                  env.Router.CanHandle("/client/game/profile/select"),
                "RaidRouter handles profile list and select routes and passes raid output through");
            await s.End();
            s.Pmc.Health.Energy.Current = 8;
            var restored = await s.Restore([Options.Health]);
            check(Code(restored) == "ok" && s.Pmc.Health.Energy.Current == 63,
                "health restore applies restored health before profile reload");
            s.Pmc.Health.Energy.Current = 100;
            var body = SelectBody(json, s);
            var selectOut = await s.Send("/client/game/profile/select", body, "select-out");
            check(selectOut == "select-out" && s.Pmc.Health.Energy.Current == 63,
                "profile select re-applies restored health after post-reload healing");
            var disk = json.DeserializeFromFile<SptProfile>(ProfileFile(env, s))!;
            check(disk.CharacterData!.PmcData!.Health!.Energy!.Current == 63,
                "re-applied health is persisted to the profile file");
            s.Pmc.Health.Energy.Current = 50;
            var secondOut = await s.Send("/client/game/profile/select", body, "second-out");
            check(secondOut == "second-out" && s.Pmc.Health.Energy.Current == 50,
                "second profile select without pending health leaves profile unchanged");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, Options.Skills], [Options.Health, Options.Skills], false);
            var s = env.AddSession(standard);
            s.Pmc.Health!.Energy!.Current = 70;
            s.Pmc.Skills!.Points = 10;
            await s.Start("Pmc");
            await s.End();
            s.Pmc.Health.Energy.Current = 20;
            s.Pmc.Skills.Points = 55;
            var reply = await s.Restore([Options.Skills]);
            check(Code(reply) == "ok" && s.Pmc.Skills.Points == 10 &&
                  s.Pmc.Health.Energy.Current == 20,
                "skills-only restore does not touch health");
            var selectOut = await s.Send("/client/game/profile/select", SelectBody(json, s), "select-out");
            check(selectOut == "select-out" && s.Pmc.Health.Energy.Current == 20,
                "restore without Health does not queue pending health");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health], [Options.Health], false);
            var s = env.AddSession(standard);
            s.Pmc.Health!.Energy!.Current = 40;
            await s.Start("Pmc");
            await s.End();
            s.Pmc.Health.Energy.Current = 5;
            check(Code(await s.Restore([Options.Health])) == "ok" &&
                  s.Pmc.Health.Energy.Current == 40,
                "health restore queues pending health for the next profile select");
            var startOut = await s.Start("Pmc", "start-out");
            s.Pmc.Health.Energy.Current = 22;
            var selectOut = await s.Send("/client/game/profile/select", SelectBody(json, s), "select-out");
            check(startOut == "start-out" && selectOut == "select-out" &&
                  s.Pmc.Health.Energy.Current == 22,
                "later raid start clears pending restored health");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health], [Options.Health], false);
            var s = env.AddSession(standard);
            s.Pmc.Health!.Energy!.Current = 45;
            await s.Start("Pmc");
            await s.End();
            s.Pmc.Health.Energy.Current = 6;
            check(Code(await s.Restore([Options.Health])) == "ok" &&
                  s.Pmc.Health.Energy.Current == 45,
                "health restore queues pending health before a failed restore");
            var wrong = json.Serialize(new
            {
                Pmc = new MongoId().ToString(),
                Keys = new[] { Options.Health }
            })!;
            var failed = await s.Send(Options.RestorePath, wrong);
            check(Code(failed) == "profile",
                "mismatched PMC restore is rejected");
            s.Pmc.Health.Energy.Current = 33;
            await s.Send("/client/game/profile/select", SelectBody(json, s));
            check(s.Pmc.Health.Energy.Current == 33,
                "failed restore start clears stale pending health");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health], [Options.Health], false);
            var s = env.AddSession(standard);
            s.Pmc.Health!.Energy!.Current = 63;
            await s.Start("Pmc");
            await s.End();
            s.Pmc.Health.Energy.Current = 8;
            check(Code(await s.Restore([Options.Health])) == "ok" &&
                  s.Pmc.Health.Energy.Current == 63,
                "health restore queues pending health before a realistic reload");
            var startOut = await s.GameStart("start-out");
            // Simulate HealthPerLevel-style healing during client session start.
            s.Pmc.Health.Energy.Current = 100;
            var listOut = await s.Send("/client/game/profile/list", "{}", "list-out");
            check(startOut == "start-out" && listOut == "list-out" &&
                  s.Pmc.Health.Energy.Current == 63,
                "game start keeps pending health and profile list re-applies it with output passed through");
            var disk = json.DeserializeFromFile<SptProfile>(ProfileFile(env, s))!;
            check(disk.CharacterData!.PmcData!.Health!.Energy!.Current == 63,
                "health re-applied on profile list is persisted to the profile file");
            s.Pmc.Health.Energy.Current = 50;
            var selectOut = await s.Send("/client/game/profile/select", SelectBody(json, s), "select-out");
            check(selectOut == "select-out" && s.Pmc.Health.Energy.Current == 50,
                "profile select after profile list leaves health unchanged");
        }
    }

    private static async Task TraderGenPocketConflict(JsonUtil json, JsonNode standard,
        string runtime, Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests],
                [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var custom = RegisterPocket(env);
            var other = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, custom);
            s.Fixture.Pocket.Template = custom;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Success));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = other;
            s.Pmc.Quests.Single(q => q.QId == questId).Status = QuestStatusEnum.Fail;
            var reply = await s.Restore([Options.Pockets, Options.Quests]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == custom &&
                  s.Pmc.Quests.Single(q => q.QId == questId).Status == QuestStatusEnum.Success,
                "coupled pockets and quest status restore matching derived template succeeds");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests, Options.Skills],
                [Options.Pockets, Options.Quests, Options.Skills], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var derivedPocket = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, derivedPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Started));
            s.Pmc.Skills!.Points = 10;
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = derivedPocket;
            s.Pmc.Quests.Single(q => q.QId == questId).Status = QuestStatusEnum.Success;
            s.Pmc.Skills.Points = 55;
            await env.Saves.SaveProfileAsync(s.Id);
            var diskBefore = File.ReadAllText(ProfileFile(env, s));
            var memoryBefore = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.Pockets, Options.Skills]);
            check(Code(reply) == "conflict" &&
                  s.Fixture.Pocket.Template == derivedPocket && s.Pmc.Skills.Points == 55 &&
                  json.Serialize(s.Fixture.Profile) == memoryBefore &&
                  File.ReadAllText(ProfileFile(env, s)) == diskBefore,
                "pockets-only restore conflicting with completed pocket quest returns conflict and rolls back");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests, Options.Pockets],
                [Options.Quests, Options.Pockets], false);
            var s = env.AddSession(standard);
            var derivedPocket = RegisterPocket(env);
            var currentPocket = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, derivedPocket);
            s.Fixture.Pocket.Template = derivedPocket;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Success));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = currentPocket;
            s.Pmc.Quests.Single(q => q.QId == questId).Status = QuestStatusEnum.Fail;
            await env.Saves.SaveProfileAsync(s.Id);
            var diskBefore = File.ReadAllText(ProfileFile(env, s));
            var memoryBefore = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.Quests]);
            check(Code(reply) == "conflict" &&
                  s.Pmc.Quests.Single(q => q.QId == questId).Status == QuestStatusEnum.Fail &&
                  s.Fixture.Pocket.Template == currentPocket &&
                  json.Serialize(s.Fixture.Profile) == memoryBefore &&
                  File.ReadAllText(ProfileFile(env, s)) == diskBefore,
                "quest status restore conflicting with current pocket template returns conflict and rolls back");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests],
                [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var derivedPocket = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, derivedPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Started));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = derivedPocket;
            var reply = await s.Restore([Options.Pockets]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == snapshotPocket,
                "pockets restore without a completed pocket-reward quest succeeds");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests, "Backpack"],
                [Options.Pockets, Options.Quests, "Backpack"], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var derivedPocket = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, derivedPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Success));
            var bag = s.Fixture.Slot("Backpack");
            var bagTemplate = bag.Template;
            await s.Start("Pmc");
            await s.End();
            bag.Template = Register(env);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok" && s.Fixture.Slot("Backpack").Template == bagTemplate &&
                  s.Fixture.Pocket.Template == snapshotPocket,
                "backpack-only restore skips pocket conflict validation");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets], [Options.Pockets], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            s.Fixture.Pocket.Template = snapshotPocket;
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = RegisterPocket(env);
            env.Table.Quests!.Clear();
            var reply = await s.Restore([Options.Pockets]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == snapshotPocket,
                "empty quest template table does not block pockets restore");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets], [Options.Pockets], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var vanillaPocket = Register(env, "Standard Pockets");
            var unnamedPocket = Register(env);
            var vanillaQuest = new MongoId();
            var unnamedQuest = new MongoId();
            var missingQuest = new MongoId();
            SetPocketQuest(env.Table, vanillaQuest, vanillaPocket);
            SetPocketQuest(env.Table, unnamedQuest, unnamedPocket);
            SetPocketQuest(env.Table, missingQuest, new MongoId());
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(vanillaQuest, QuestStatusEnum.Success));
            s.Pmc.Quests.Add(MakeQuest(unnamedQuest, QuestStatusEnum.Success));
            s.Pmc.Quests.Add(MakeQuest(missingQuest, QuestStatusEnum.Success));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = vanillaPocket;
            var reply = await s.Restore([Options.Pockets]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == snapshotPocket,
                "vanilla-style pocket-reward quests do not conflict with a TraderGen pocket restore");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests],
                [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var vanillaPocket = Register(env, "Standard Pockets");
            var derivedQuest = new MongoId();
            var vanillaQuest = new MongoId();
            SetPocketQuest(env.Table, derivedQuest, snapshotPocket);
            SetPocketQuest(env.Table, vanillaQuest, vanillaPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(derivedQuest, QuestStatusEnum.Success));
            s.Pmc.Quests.Add(MakeQuest(vanillaQuest, QuestStatusEnum.Success));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = vanillaPocket;
            var reply = await s.Restore([Options.Pockets]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == snapshotPocket,
                "traderGen pocket quest remains the derived template when a vanilla quest completes after it");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests],
                [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var vanillaPocket = Register(env, "Standard Pockets");
            var vanillaQuest = new MongoId();
            var derivedQuest = new MongoId();
            SetPocketQuest(env.Table, vanillaQuest, vanillaPocket);
            SetPocketQuest(env.Table, derivedQuest, snapshotPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(vanillaQuest, QuestStatusEnum.Success));
            s.Pmc.Quests.Add(MakeQuest(derivedQuest, QuestStatusEnum.Success));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = vanillaPocket;
            var reply = await s.Restore([Options.Pockets]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == snapshotPocket,
                "traderGen pocket quest remains the derived template when a vanilla quest completes before it");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests],
                [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var firstPocket = RegisterPocket(env);
            var secondPocket = RegisterPocket(env);
            var firstQuest = new MongoId();
            var secondQuest = new MongoId();
            SetPocketQuest(env.Table, firstQuest, firstPocket);
            SetPocketQuest(env.Table, secondQuest, secondPocket);
            s.Fixture.Pocket.Template = secondPocket;
            s.Pmc.Quests!.Add(MakeQuest(firstQuest, QuestStatusEnum.Success));
            s.Pmc.Quests.Add(MakeQuest(secondQuest, QuestStatusEnum.Success));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = firstPocket;
            var restored = await s.Restore([Options.Pockets]);
            check(Code(restored) == "ok" && s.Fixture.Pocket.Template == secondPocket,
                "last completed traderGen pocket quest template wins for pockets restore");
            s.Fixture.Pocket.Template = firstPocket;
            await s.Start("Pmc");
            await s.End();
            var conflict = await s.Restore([Options.Pockets]);
            check(Code(conflict) == "conflict" && s.Fixture.Pocket.Template == firstPocket,
                "pockets restore conflicting with the last completed traderGen quest is rejected");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests], [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var derivedPocket = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, derivedPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Started));
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = derivedPocket;
            s.Pmc.Quests.Single(q => q.QId == questId).Status = QuestStatusEnum.Success;
            await env.Saves.SaveProfileAsync(s.Id);
            var diskBefore = File.ReadAllText(ProfileFile(env, s));
            var memoryBefore = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.Pockets, Options.Quests]);
            check(Code(reply) == "conflict" &&
                  s.Pmc.Quests.Single(q => q.QId == questId).Status == QuestStatusEnum.Success &&
                  s.Fixture.Pocket.Template == derivedPocket &&
                  json.Serialize(s.Fixture.Profile) == memoryBefore &&
                  File.ReadAllText(ProfileFile(env, s)) == diskBefore,
                "default completed-quest restore keeps quest and conflicts with restored pocket template");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets, Options.Quests], [Options.Pockets, Options.Quests], false);
            var s = env.AddSession(standard);
            var snapshotPocket = RegisterPocket(env);
            var derivedPocket = RegisterPocket(env);
            var questId = new MongoId();
            SetPocketQuest(env.Table, questId, derivedPocket);
            s.Fixture.Pocket.Template = snapshotPocket;
            s.Pmc.Quests!.Add(MakeQuest(questId, QuestStatusEnum.Started));
            await s.Sync([Options.Pockets, Options.Quests], false, "", restoreCompletedQuests: true);
            await s.Start("Pmc");
            await s.End();
            s.Fixture.Pocket.Template = derivedPocket;
            s.Pmc.Quests.Single(q => q.QId == questId).Status = QuestStatusEnum.Success;
            var reply = await s.Restore([Options.Pockets, Options.Quests]);
            check(Code(reply) == "ok" && s.Fixture.Pocket.Template == snapshotPocket &&
                  s.Pmc.Quests.Single(q => q.QId == questId).Status == QuestStatusEnum.Started,
                "enabled completed-quest restore reverts quest and restores pockets without conflict");
        }
    }

    private static MongoId Register(TestEnv env, string? name = null)
    {
        var id = new MongoId();
        var item = new TemplateItem { Id = id, Properties = null! };
        if (name != null) item.Name = name;
        env.Table.Items[id] = item;
        return id;
    }

    private static MongoId RegisterPocket(TestEnv env)
    {
        var id = new MongoId();
        env.Table.Items[id] = new TemplateItem
        {
            Id = id, Name = $"TraderGen Custom Pocket {id.ToString()[..8]}",
            Properties = null!
        };
        return id;
    }

    private static QuestStatus MakeQuest(MongoId questId, QuestStatusEnum status) => new()
    {
        QId = questId,
        StartTime = 1,
        Status = status,
        StatusTimers = new(),
        CompletedConditions = []
    };

    private static void SetPocketQuest(TemplateTable table, MongoId questId, MongoId target)
    {
        table.Quests![questId] = new()
        {
            FailMessageText = "", Note = "", StartedMessageText = "", SuccessMessageText = "",
            DeclinePlayerMessage = "", CompletePlayerMessage = "", ChangeQuestMessageText = "",
            ProgressSource = "", IsKey = false, InstantComplete = false, SecretQuest = false,
            Status = default, RankingModes = [], GameModes = [], ArenaLocations = [],
            Id = questId,
            CanShowNotificationsInGame = false,
            Conditions = new QuestConditionTypes
            {
                Started = [], AvailableForFinish = [], AvailableForStart = [], Success = [], Fail = []
            },
            Description = "pocket quest",
            Name = "pocket quest",
            TraderId = new MongoId(),
            Location = "any",
            Image = "",
            Type = default,
            Restartable = false,
            Side = "Pmc",
            Rewards = new Dictionary<string, List<Reward>>
            {
                ["Success"] = [new Reward { Type = RewardType.Pockets, Target = target.ToString() }]
            }
        };
    }
}
