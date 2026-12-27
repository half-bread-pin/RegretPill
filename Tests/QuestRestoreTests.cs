using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;

namespace RegretPill.Tests;

internal static class QuestRestoreTests
{
    public static async Task Run(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        await DefaultRestoreKeepsNewlyCompletedQuests(json, standard, check);
        await DefaultRestoreProtectsCompletedRepeatables(json, standard, check);
        await EnabledRestoreRevertsNewlyCompletedQuests(json, standard, check);
        await LegacySnapshotWithoutRecurringRestoresSafely(json, standard, check);
        await RestoreKeepsActiveRepeatableCountersAbsentFromQuests(json, standard, check);
        await CapturedCompletedRepeatableAbsentFromQuestsStillRestores(json, standard, check);
        await ExistingTemplateQuestRestoresNormally(json, standard, check);
        await MissingTemplateSnapshotQuestIsNotRestored(json, standard, check);
        await MissingTemplateSharedQuestStaysUntouched(json, standard, check);
        await ActiveCustomRepeatableExemptFromTemplateFilter(json, standard, check);
    }

    private static async Task DefaultRestoreKeepsNewlyCompletedQuests(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var a = Quest(QuestStatusEnum.Started, "snap-a");
        a.ExtensionData!["modQuestField"] = "capture-a";
        var b = Quest(QuestStatusEnum.Started, "snap-b");
        b.ExtensionData!["modQuestField"] = "capture-b";
        var toFail = Quest(QuestStatusEnum.Started, "snap-fail");
        toFail.ExtensionData!["modQuestField"] = "capture-fail";
        var toFinish = Quest(QuestStatusEnum.Started, "snap-finish");
        toFinish.ExtensionData!["modQuestField"] = "capture-finish";
        var wasSuccess = Quest(QuestStatusEnum.Success, "snap-success");
        wasSuccess.StatusTimers = new() { [QuestStatusEnum.Success] = 9 };
        wasSuccess.ExtensionData!["modQuestField"] = "capture-success";
        var achievement = new MongoId();
        p.Quests = [a, b, toFail, toFinish, wasSuccess];

        var a1 = Counter(a.QId, 2);
        var aGhost = Counter(a.QId, 3);
        var b1 = Counter(b.QId, 4);
        var fail1 = Counter(toFail.QId, 5);
        var finish1 = Counter(toFinish.QId, 6);
        var success1 = Counter(wasSuccess.QId, 7);
        var ach = Counter(achievement, 8);
        p.TaskConditionCounters = new()
        {
            [a1.Id.GetValueOrDefault()] = a1, [aGhost.Id.GetValueOrDefault()] = aGhost, [b1.Id.GetValueOrDefault()] = b1,
            [fail1.Id.GetValueOrDefault()] = fail1, [finish1.Id.GetValueOrDefault()] = finish1, [success1.Id.GetValueOrDefault()] = success1, [ach.Id.GetValueOrDefault()] = ach
        };
        p.Variables = new()
        {
            [a.QId] = 11, [b.QId] = 12, [toFail.QId] = 13, [toFinish.QId] = 14, [wasSuccess.QId] = 15
        };

        var saved = f.Capture([Options.Quests]);
        var loaded = f.Load(saved);
        var savedA = loaded.Tasks!.Status!.Single(q => q.QId == a.QId);
        check(savedA.Status == QuestStatusEnum.Started &&
              loaded.Tasks.Completed![a.QId].Single() == "snap-a" &&
              loaded.Tasks.Counters!.Values.Any(c => c.SourceId == a.QId && c.Value == 2) &&
              loaded.Tasks.Variables![a.QId] == 11,
            "Quests capture stores status, completed conditions, counters and variables together");
        var noQuests = f.Load(f.Capture([]));
        check(noQuests.Tasks == null, "capture without Quests leaves Tasks null");

        a.Status = QuestStatusEnum.Success;
        a.StatusTimers = new() { [QuestStatusEnum.Success] = 555 };
        a.CompletedConditions = ["done-a"];
        a.ExtensionData!["modQuestField"] = "restore-a";
        a1.Value = 21;
        p.TaskConditionCounters.Remove(aGhost.Id.GetValueOrDefault());
        var aNew = Counter(a.QId, 44);
        p.TaskConditionCounters[aNew.Id.GetValueOrDefault()] = aNew;
        p.Variables[a.QId] = 31;

        b.Status = QuestStatusEnum.Success;
        b.StatusTimers = new() { [QuestStatusEnum.Success] = 666 };
        b.CompletedConditions = ["done-b"];
        b.ExtensionData!["modQuestField"] = "restore-b";
        p.TaskConditionCounters.Remove(b1.Id.GetValueOrDefault());
        p.Variables.Remove(b.QId);

        toFail.Status = QuestStatusEnum.Fail;
        toFail.StatusTimers = new() { [QuestStatusEnum.Fail] = 100 };
        toFail.CompletedConditions = ["changed-fail"];
        toFail.ExtensionData!["modQuestField"] = "fail-current";
        fail1.Value = 25;
        p.Variables[toFail.QId] = 33;

        toFinish.Status = QuestStatusEnum.AvailableForFinish;
        toFinish.StatusTimers = new() { [QuestStatusEnum.AvailableForFinish] = 200 };
        toFinish.CompletedConditions = ["changed-finish"];
        toFinish.ExtensionData!["modQuestField"] = "finish-current";
        finish1.Value = 26;
        p.Variables[toFinish.QId] = 34;

        wasSuccess.Status = QuestStatusEnum.Fail;
        wasSuccess.StatusTimers = new() { [QuestStatusEnum.Fail] = 300 };
        wasSuccess.CompletedConditions = ["changed-success"];
        wasSuccess.ExtensionData!["modQuestField"] = "success-current";
        success1.Value = 27;
        p.Variables[wasSuccess.QId] = 35;
        ach.Value = 29;

        var lateSuccess = Quest(QuestStatusEnum.Success, "late-done");
        lateSuccess.ExtensionData!["modQuestField"] = "late-success";
        p.Quests.Add(lateSuccess);
        var late1 = Counter(lateSuccess.QId, 55);
        p.TaskConditionCounters[late1.Id.GetValueOrDefault()] = late1;
        p.Variables[lateSuccess.QId] = 55;

        var lateStarted = Quest(QuestStatusEnum.Started, "late-started");
        p.Quests.Add(lateStarted);
        var late2 = Counter(lateStarted.QId, 66);
        p.TaskConditionCounters[late2.Id.GetValueOrDefault()] = late2;
        p.Variables[lateStarted.QId] = 66;

        await f.Plan(f.Load(saved), [Options.Quests]);

        var ra = p.Quests.Single(q => q.QId == a.QId);
        check(ra.Status == QuestStatusEnum.Success &&
              ra.StatusTimers!.Count == 1 && ra.StatusTimers[QuestStatusEnum.Success] == 555 &&
              ra.CompletedConditions!.SequenceEqual(["done-a"]) &&
              ra.ExtensionData!["modQuestField"]?.ToString() == "restore-a" &&
              p.TaskConditionCounters[a1.Id.GetValueOrDefault()].Value == 21 &&
              p.TaskConditionCounters[aNew.Id.GetValueOrDefault()].Value == 44 &&
              !p.TaskConditionCounters.ContainsKey(aGhost.Id.GetValueOrDefault()) &&
              p.Variables[a.QId] == 31,
            "newly completed quest keeps current status, timers, conditions, counters and variable");

        var rb = p.Quests.Single(q => q.QId == b.QId);
        check(rb.Status == QuestStatusEnum.Success &&
              rb.StatusTimers![QuestStatusEnum.Success] == 666 &&
              rb.CompletedConditions!.Single() == "done-b" &&
              rb.ExtensionData!["modQuestField"]?.ToString() == "restore-b" &&
              !p.TaskConditionCounters.ContainsKey(b1.Id.GetValueOrDefault()) &&
              !p.Variables.ContainsKey(b.QId),
            "newly completed quest does not resurrect removed counter or variable");

        var rl = p.Quests.Single(q => q.QId == lateSuccess.QId);
        check(rl.Status == QuestStatusEnum.Success &&
              rl.CompletedConditions!.Single() == "late-done" &&
              rl.ExtensionData!["modQuestField"]?.ToString() == "late-success" &&
              p.TaskConditionCounters[late1.Id.GetValueOrDefault()].Value == 55 &&
              p.Variables[lateSuccess.QId] == 55,
            "quest absent at capture completed after capture stays untouched");

        check(p.Quests.All(q => q.QId != lateStarted.QId) &&
              !p.TaskConditionCounters.ContainsKey(late2.Id.GetValueOrDefault()) &&
              !p.Variables.ContainsKey(lateStarted.QId),
            "quest absent at capture and unfinished now is removed with counters and variables");

        var rf = p.Quests.Single(q => q.QId == toFail.QId);
        var rfin = p.Quests.Single(q => q.QId == toFinish.QId);
        check(rf.Status == QuestStatusEnum.Started &&
              rf.CompletedConditions!.Single() == "snap-fail" &&
              rf.StatusTimers![QuestStatusEnum.Started] == 1 &&
              rf.StatusTimers[QuestStatusEnum.AvailableForFinish] == 2 &&
              rf.ExtensionData!["modQuestField"]?.ToString() == "capture-fail" &&
              p.TaskConditionCounters[fail1.Id.GetValueOrDefault()].Value == 5 && p.Variables[toFail.QId] == 13 &&
              rfin.Status == QuestStatusEnum.Started &&
              rfin.CompletedConditions!.Single() == "snap-finish" &&
              p.TaskConditionCounters[finish1.Id.GetValueOrDefault()].Value == 6 && p.Variables[toFinish.QId] == 14,
            "Fail and AvailableForFinish after capture are not completed and restore snapshot progress");

        var rw = p.Quests.Single(q => q.QId == wasSuccess.QId);
        check(rw.Status == QuestStatusEnum.Success &&
              rw.StatusTimers![QuestStatusEnum.Success] == 9 &&
              rw.CompletedConditions!.Single() == "snap-success" &&
              rw.ExtensionData!["modQuestField"]?.ToString() == "capture-success" &&
              p.TaskConditionCounters[success1.Id.GetValueOrDefault()].Value == 7 && p.Variables[wasSuccess.QId] == 15,
            "quest completed at capture restores snapshot status and progress after Fail");

        check(p.TaskConditionCounters[ach.Id.GetValueOrDefault()].Value == 29,
            "unrelated achievement counter stays unchanged");
    }

    private static async Task DefaultRestoreProtectsCompletedRepeatables(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var repDone = Quest(QuestStatusEnum.Started, "snap-done");
        repDone.ExtensionData!["modQuestField"] = "capture-done";
        var repOther = Quest(QuestStatusEnum.Started, "snap-other");
        repOther.ExtensionData!["modQuestField"] = "capture-other";
        var repMissing = Quest(QuestStatusEnum.Started, "snap-missing");
        var inactive = Quest(QuestStatusEnum.Started, "snap-inactive");
        var scav = Quest(QuestStatusEnum.Started, "snap-scav");
        p.Quests = [repDone, repOther, repMissing, inactive, scav];
        var daily = Group("Daily_Test", repDone, "Pmc");
        daily.InactiveQuests = Group("Daily_Test", inactive, "Pmc").ActiveQuests;
        p.RepeatableQuests =
        [
            daily,
            Group("Weekly_Test", repOther, "Pmc"),
            Group("Missing_Test", repMissing, "Pmc"),
            Group("Daily_Savage", scav, "Scav")
        ];
        p.TaskConditionCounters = p.Quests.ToDictionary(q => q.QId,
            q => new TaskConditionCounter { Id = q.QId, SourceId = q.QId, Value = 2 });
        p.Variables = new()
        {
            [repDone.QId] = 11, [repOther.QId] = 12, [repMissing.QId] = 13,
            [inactive.QId] = 14, [scav.QId] = 15
        };

        var saved = f.Capture([Options.Quests]);
        var loaded = f.Load(saved);
        check(loaded.Tasks!.Recurring.ToHashSet().SetEquals([repDone.QId, repOther.QId, repMissing.QId]),
            "active PMC repeatables captured with their cycle state");

        repDone.Status = QuestStatusEnum.Success;
        repDone.StatusTimers = new() { [QuestStatusEnum.Success] = 123 };
        repDone.CompletedConditions = ["done"];
        repDone.ExtensionData!["modQuestField"] = "current-done";
        var doneEntry = Entry(p, repDone.QId);
        doneEntry.QuestStatus!.Status = 5;
        doneEntry.SptStatus = QuestStatusEnum.Success;
        p.TaskConditionCounters[repDone.QId].Value = 7;
        var doneAdded = Counter(repDone.QId, 44);
        p.TaskConditionCounters[doneAdded.Id.GetValueOrDefault()] = doneAdded;
        p.Variables[repDone.QId] = 19;

        repOther.Status = QuestStatusEnum.Fail;
        repOther.StatusTimers = new() { [QuestStatusEnum.Fail] = 300 };
        repOther.CompletedConditions = ["changed-other"];
        repOther.ExtensionData!["modQuestField"] = "current-other";
        var otherEntry = Entry(p, repOther.QId);
        otherEntry.QuestStatus!.Status = 5;
        otherEntry.SptStatus = QuestStatusEnum.Fail;
        p.TaskConditionCounters[repOther.QId].Value = 7;
        p.Variables[repOther.QId] = 99;

        p.Quests.RemoveAll(q => q.QId == repMissing.QId);
        var missingEntry = Entry(p, repMissing.QId);
        missingEntry.QuestStatus!.Status = 5;
        missingEntry.SptStatus = QuestStatusEnum.Success;
        p.TaskConditionCounters[repMissing.QId].Value = 7;
        p.Variables[repMissing.QId] = 88;

        inactive.Status = QuestStatusEnum.Fail;
        inactive.CompletedConditions = ["changed-inactive"];
        p.TaskConditionCounters[inactive.QId].Value = 7;
        p.Variables[inactive.QId] = 77;

        scav.Status = QuestStatusEnum.Fail;
        scav.CompletedConditions = ["changed-scav"];
        var scavEntry = Entry(p, scav.QId);
        scavEntry.QuestStatus!.Status = 5;
        scavEntry.SptStatus = QuestStatusEnum.Fail;
        p.TaskConditionCounters[scav.QId].Value = 7;
        p.Variables[scav.QId] = 66;

        await f.Plan(f.Load(saved), [Options.Quests]);

        var rd = p.Quests.Single(q => q.QId == repDone.QId);
        var doneEntryNow = Entry(p, repDone.QId);
        check(rd.Status == QuestStatusEnum.Success &&
              rd.StatusTimers![QuestStatusEnum.Success] == 123 &&
              rd.CompletedConditions!.Single() == "done" &&
              rd.ExtensionData!["modQuestField"]?.ToString() == "current-done" &&
              doneEntryNow.QuestStatus!.Status == 5 && doneEntryNow.SptStatus == QuestStatusEnum.Success &&
              p.TaskConditionCounters[repDone.QId].Value == 7 &&
              p.TaskConditionCounters[doneAdded.Id.GetValueOrDefault()].Value == 44 &&
              p.Variables[repDone.QId] == 19,
            "newly completed active PMC repeatable keeps quest, cycle, counters and variable");

        var missingEntryNow = Entry(p, repMissing.QId);
        check(p.Quests.All(q => q.QId != repMissing.QId) &&
              missingEntryNow.QuestStatus!.Status == 5 &&
              missingEntryNow.SptStatus == QuestStatusEnum.Success &&
              p.TaskConditionCounters[repMissing.QId].Value == 7 &&
              p.Variables[repMissing.QId] == 88,
            "active repeatable completed through entry status fallback stays untouched");

        var ro = p.Quests.Single(q => q.QId == repOther.QId);
        var otherEntryNow = Entry(p, repOther.QId);
        check(ro.Status == QuestStatusEnum.Started &&
              ro.StatusTimers![QuestStatusEnum.Started] == 1 &&
              ro.StatusTimers[QuestStatusEnum.AvailableForFinish] == 2 &&
              ro.CompletedConditions!.Single() == "snap-other" &&
              ro.ExtensionData!["modQuestField"]?.ToString() == "capture-other" &&
              otherEntryNow.QuestStatus!.Status == 2 &&
              otherEntryNow.SptStatus == QuestStatusEnum.Started &&
              p.TaskConditionCounters[repOther.QId].Value == 2 && p.Variables[repOther.QId] == 12,
            "other active PMC repeatable restores status, progress and cycle state");

        check(p.Quests.Single(q => q.QId == inactive.QId).Status == QuestStatusEnum.Fail &&
              p.Quests.Single(q => q.QId == inactive.QId).CompletedConditions!.Single() == "changed-inactive" &&
              p.TaskConditionCounters[inactive.QId].Value == 7 && p.Variables[inactive.QId] == 77 &&
              p.Quests.Single(q => q.QId == scav.QId).Status == QuestStatusEnum.Fail &&
              p.TaskConditionCounters[scav.QId].Value == 7 && p.Variables[scav.QId] == 66 &&
              Entry(p, scav.QId).QuestStatus!.Status == 5,
            "Scav and inactive repeatables stay untouched by completed-quest protection");
    }

    private static async Task EnabledRestoreRevertsNewlyCompletedQuests(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var started = Quest(QuestStatusEnum.Started, "snap");
        started.ExtensionData!["modQuestField"] = "capture";
        var rep = Quest(QuestStatusEnum.Started, "snap-rep");
        rep.ExtensionData!["modQuestField"] = "capture-rep";
        p.Quests = [started, rep];
        p.RepeatableQuests = [Group("Daily_Option", rep, "Pmc")];
        p.TaskConditionCounters = new()
        {
            [started.QId] = new() { Id = started.QId, SourceId = started.QId, Value = 2 },
            [rep.QId] = new() { Id = rep.QId, SourceId = rep.QId, Value = 3 }
        };
        p.Variables = new() { [started.QId] = 11, [rep.QId] = 12 };

        var saved = f.Capture([Options.Quests]);

        started.Status = QuestStatusEnum.Success;
        started.StatusTimers = new() { [QuestStatusEnum.Success] = 555 };
        started.CompletedConditions = ["done"];
        started.ExtensionData!["modQuestField"] = "restore";
        p.TaskConditionCounters[started.QId].Value = 7;
        p.Variables[started.QId] = 19;

        rep.Status = QuestStatusEnum.Success;
        rep.StatusTimers = new() { [QuestStatusEnum.Success] = 666 };
        rep.CompletedConditions = ["done-rep"];
        rep.ExtensionData!["modQuestField"] = "restore-rep";
        var repEntry = Entry(p, rep.QId);
        repEntry.QuestStatus!.Status = 5;
        repEntry.SptStatus = QuestStatusEnum.Success;
        p.TaskConditionCounters[rep.QId].Value = 8;
        p.Variables[rep.QId] = 20;

        var late = Quest(QuestStatusEnum.Success, "late");
        p.Quests.Add(late);
        p.TaskConditionCounters[late.QId] =
            new() { Id = late.QId, SourceId = late.QId, Value = 55 };
        p.Variables[late.QId] = 55;

        await f.Plan(f.Load(saved), [Options.Quests], restoreCompletedQuests: true);

        var rs = p.Quests.Single(q => q.QId == started.QId);
        check(rs.Status == QuestStatusEnum.Started &&
              rs.CompletedConditions!.Single() == "snap" &&
              rs.ExtensionData!["modQuestField"]?.ToString() == "capture" &&
              rs.StatusTimers![QuestStatusEnum.Started] == 1 &&
              rs.StatusTimers[QuestStatusEnum.AvailableForFinish] == 2 &&
              p.TaskConditionCounters[started.QId].Value == 2 && p.Variables[started.QId] == 11,
            "enabled restore reverts newly completed quest to snapshot status and progress");

        var rr = p.Quests.Single(q => q.QId == rep.QId);
        var repEntryNow = Entry(p, rep.QId);
        check(rr.Status == QuestStatusEnum.Started &&
              rr.CompletedConditions!.Single() == "snap-rep" &&
              rr.ExtensionData!["modQuestField"]?.ToString() == "capture-rep" &&
              rr.StatusTimers![QuestStatusEnum.Started] == 1 &&
              p.TaskConditionCounters[rep.QId].Value == 3 && p.Variables[rep.QId] == 12 &&
              repEntryNow.QuestStatus!.Status == 2 &&
              repEntryNow.SptStatus == QuestStatusEnum.Started,
            "enabled restore reverts active repeatable status and cycle state");

        check(p.Quests.All(q => q.QId != late.QId) &&
              !p.TaskConditionCounters.ContainsKey(late.QId) &&
              !p.Variables.ContainsKey(late.QId),
            "enabled restore removes quests absent from snapshot that completed after capture");
    }

    private static async Task LegacySnapshotWithoutRecurringRestoresSafely(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var regular = Quest(QuestStatusEnum.Started, "snap");
        regular.ExtensionData!["modQuestField"] = "capture";
        var rep = Quest(QuestStatusEnum.Started, "snap-rep");
        rep.ExtensionData!["modQuestField"] = "capture-rep";
        p.Quests = [regular, rep];
        p.RepeatableQuests = [Group("Daily_Legacy", rep, "Pmc")];
        p.TaskConditionCounters = new()
        {
            [regular.QId] = new() { Id = regular.QId, SourceId = regular.QId, Value = 2 },
            [rep.QId] = new() { Id = rep.QId, SourceId = rep.QId, Value = 3 }
        };
        p.Variables = new() { [regular.QId] = 11, [rep.QId] = 12 };

        var saved = f.Capture([Options.Quests]);
        var node = JsonNode.Parse(saved)!.AsObject();
        var tasks = node.First(kv =>
            string.Equals(kv.Key, "Tasks", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
        var recurringKey = tasks.FirstOrDefault(kv =>
            string.Equals(kv.Key, "Recurring", StringComparison.OrdinalIgnoreCase)).Key;
        check(recurringKey != null, "captured snapshot stores Recurring before legacy removal");
        tasks.Remove(recurringKey!);
        var legacy = f.Load(node.ToJsonString());
        check(legacy.Tasks!.Recurring.Length == 0,
            "legacy snapshot without Recurring deserializes with an empty repeatable list");

        regular.Status = QuestStatusEnum.Fail;
        regular.CompletedConditions = ["changed"];
        regular.ExtensionData!["modQuestField"] = "current";
        p.TaskConditionCounters[regular.QId].Value = 7;
        p.Variables[regular.QId] = 19;

        rep.Status = QuestStatusEnum.Fail;
        rep.CompletedConditions = ["changed-rep"];
        rep.ExtensionData!["modQuestField"] = "current-rep";
        var repEntry = Entry(p, rep.QId);
        repEntry.QuestStatus!.Status = 5;
        repEntry.SptStatus = QuestStatusEnum.Fail;
        p.TaskConditionCounters[rep.QId].Value = 8;
        p.Variables[rep.QId] = 20;

        await f.Plan(legacy, [Options.Quests]);

        var rr = p.Quests.Single(q => q.QId == regular.QId);
        var repNow = p.Quests.Single(q => q.QId == rep.QId);
        var repEntryNow = Entry(p, rep.QId);
        check(rr.Status == QuestStatusEnum.Started &&
              rr.CompletedConditions!.Single() == "snap" &&
              rr.ExtensionData!["modQuestField"]?.ToString() == "capture" &&
              p.TaskConditionCounters[regular.QId].Value == 2 && p.Variables[regular.QId] == 11,
            "legacy snapshot without Recurring restores normal quest status and progress");
        check(repNow.Status == QuestStatusEnum.Fail &&
              repNow.CompletedConditions!.Single() == "changed-rep" &&
              repNow.ExtensionData!["modQuestField"]?.ToString() == "current-rep" &&
              repEntryNow.QuestStatus!.Status == 5 && repEntryNow.SptStatus == QuestStatusEnum.Fail &&
              p.TaskConditionCounters[rep.QId].Value == 8 && p.Variables[rep.QId] == 20,
            "legacy snapshot without Recurring leaves current PMC repeatable rotation untouched");
    }

    private static async Task RestoreKeepsActiveRepeatableCountersAbsentFromQuests(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var rep = Quest(QuestStatusEnum.Started, "snap-absent");
        var scav = Quest(QuestStatusEnum.Started, "snap-scav-counter");
        p.Quests = [scav];
        p.RepeatableQuests =
        [
            Group("Daily_Absent", rep, "Pmc"),
            Group("Daily_Savage", scav, "Scav")
        ];
        var savedCounter = Counter(rep.QId, 3);
        var scavCounter = Counter(scav.QId, 4);
        p.TaskConditionCounters = new()
        {
            [savedCounter.Id.GetValueOrDefault()] = savedCounter,
            [scavCounter.Id.GetValueOrDefault()] = scavCounter
        };
        p.Variables = new() { [rep.QId] = 11, [scav.QId] = 12 };

        var saved = f.Capture([Options.Quests]);
        var loaded = f.Load(saved);
        check(loaded.Tasks!.Counters!.Values.Any(c => c.SourceId == rep.QId && c.Value == 3) &&
              loaded.Tasks.Counters.Values.All(c => c.SourceId != scav.QId),
            "capture stores counters for absent active repeatables and excludes Scav repeatables");

        p.TaskConditionCounters.Remove(savedCounter.Id.GetValueOrDefault());
        var currentOnly = Counter(rep.QId, 44);
        p.TaskConditionCounters[currentOnly.Id.GetValueOrDefault()] = currentOnly;
        scavCounter.Value = 9;
        p.Variables[rep.QId] = 19;
        p.Variables[scav.QId] = 20;

        await f.Plan(f.Load(saved), [Options.Quests]);

        check(p.TaskConditionCounters.TryGetValue(savedCounter.Id.GetValueOrDefault(), out var restored) &&
              restored.Value == 3 &&
              !p.TaskConditionCounters.ContainsKey(currentOnly.Id.GetValueOrDefault()) &&
              p.TaskConditionCounters.Values.Count(c => c.SourceId == rep.QId) == 1 &&
              p.Variables[rep.QId] == 11,
            "absent active PMC repeatable counters restore from snapshot and drop current-only counters");
        check(p.TaskConditionCounters[scavCounter.Id.GetValueOrDefault()].Value == 9 &&
              p.Variables[scav.QId] == 20 &&
              p.Quests.Single(q => q.QId == scav.QId).Status == QuestStatusEnum.Started,
            "skipped Scav repeatable counters and variables stay current");
    }

    private static async Task CapturedCompletedRepeatableAbsentFromQuestsStillRestores(
        JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var rep = Quest(QuestStatusEnum.Started, "snap-captured-done");
        p.Quests = [];
        p.RepeatableQuests = [Group("Daily_CapturedDone", rep, "Pmc", QuestStatusEnum.Success)];
        var savedCounter = Counter(rep.QId, 4);
        p.TaskConditionCounters = new()
        {
            [savedCounter.Id.GetValueOrDefault()] = savedCounter
        };
        p.Variables = new() { [rep.QId] = 13 };

        var saved = f.Capture([Options.Quests]);
        var loaded = f.Load(saved);
        var cycle = loaded.Tasks!.CycleStates![rep.QId];
        check(cycle.SptStatus == QuestStatusEnum.Success &&
              loaded.Tasks.Status!.All(q => q.QId != rep.QId),
            "capture records completed repeatable cycle state without a Quests entry");

        var entry = Entry(p, rep.QId);
        entry.QuestStatus!.Status = 5;
        entry.SptStatus = QuestStatusEnum.Success;
        p.TaskConditionCounters[savedCounter.Id.GetValueOrDefault()].Value = 9;
        p.Variables[rep.QId] = 99;

        await f.Plan(f.Load(saved), [Options.Quests]);

        var entryNow = Entry(p, rep.QId);
        check(entryNow.QuestStatus!.Status == 2 &&
              entryNow.SptStatus == QuestStatusEnum.Success &&
              p.TaskConditionCounters[savedCounter.Id.GetValueOrDefault()].Value == 4 &&
              p.Variables[rep.QId] == 13,
            "captured-completed repeatable absent from Quests restores snapshot cycle state and progress");
    }

    private static async Task ExistingTemplateQuestRestoresNormally(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var quest = Quest(QuestStatusEnum.Started, "snap-normal");
        quest.ExtensionData!["modQuestField"] = "capture";
        f.RegisterQuestTemplate(quest.QId);
        p.Quests = [quest];
        var counter = Counter(quest.QId, 2);
        p.TaskConditionCounters = new() { [counter.Id.GetValueOrDefault()] = counter };
        p.Variables = new() { [quest.QId] = 11 };
        var saved = f.Capture([Options.Quests]);

        quest.Status = QuestStatusEnum.Fail;
        quest.StatusTimers = new() { [QuestStatusEnum.Fail] = 55 };
        quest.CompletedConditions = ["changed"];
        quest.ExtensionData!["modQuestField"] = "current";
        counter.Value = 7;
        p.Variables[quest.QId] = 19;

        await f.Plan(f.Load(saved), [Options.Quests],
            questTemplateExists: id => f.Table.Quests.ContainsKey(id));

        var restored = p.Quests.Single(q => q.QId == quest.QId);
        check(restored.Status == QuestStatusEnum.Started &&
              restored.CompletedConditions!.Single() == "snap-normal" &&
              restored.StatusTimers!.Count == 2 &&
              restored.StatusTimers[QuestStatusEnum.Started] == 1 &&
              restored.StatusTimers[QuestStatusEnum.AvailableForFinish] == 2 &&
              restored.ExtensionData!["modQuestField"]?.ToString() == "capture" &&
              p.TaskConditionCounters[counter.Id.GetValueOrDefault()].Value == 2 &&
              p.Variables[quest.QId] == 11,
            "quest with existing SPT template restores status, conditions, timers, counters and variable");
    }

    private static async Task MissingTemplateSnapshotQuestIsNotRestored(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var snapshotOnly = Quest(QuestStatusEnum.Started, "snap-orphan");
        p.Quests = [snapshotOnly];
        var counter = Counter(snapshotOnly.QId, 2);
        p.TaskConditionCounters = new() { [counter.Id.GetValueOrDefault()] = counter };
        p.Variables = new() { [snapshotOnly.QId] = 11 };
        var saved = f.Capture([Options.Quests]);

        p.Quests.RemoveAll(q => q.QId == snapshotOnly.QId);
        p.TaskConditionCounters.Remove(counter.Id.GetValueOrDefault());
        p.Variables.Remove(snapshotOnly.QId);
        var currentOnly = Quest(QuestStatusEnum.Started, "current-only");
        f.RegisterQuestTemplate(currentOnly.QId);
        p.Quests.Add(currentOnly);
        var currentCounter = Counter(currentOnly.QId, 5);
        p.TaskConditionCounters[currentCounter.Id.GetValueOrDefault()] = currentCounter;
        p.Variables[currentOnly.QId] = 15;

        await f.Plan(f.Load(saved), [Options.Quests],
            questTemplateExists: id => f.Table.Quests.ContainsKey(id));

        check(p.Quests.All(q => q.QId != snapshotOnly.QId) &&
              !p.TaskConditionCounters.ContainsKey(counter.Id.GetValueOrDefault()) &&
              p.TaskConditionCounters.Values.All(c => c.SourceId != snapshotOnly.QId) &&
              !p.Variables.ContainsKey(snapshotOnly.QId),
            "snapshot-only quest with missing SPT template is not re-added with counters or variables");
        check(p.Quests.All(q => q.QId != currentOnly.QId) &&
              !p.TaskConditionCounters.ContainsKey(currentCounter.Id.GetValueOrDefault()) &&
              !p.Variables.ContainsKey(currentOnly.QId),
            "current-only unfinished quest absent from snapshot is still removed");
    }

    private static async Task MissingTemplateSharedQuestStaysUntouched(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var quest = Quest(QuestStatusEnum.Started, "snap-shared");
        quest.ExtensionData!["modQuestField"] = "capture";
        p.Quests = [quest];
        var counter = Counter(quest.QId, 2);
        p.TaskConditionCounters = new() { [counter.Id.GetValueOrDefault()] = counter };
        p.Variables = new() { [quest.QId] = 11 };
        var saved = f.Capture([Options.Quests]);

        quest.Status = QuestStatusEnum.Fail;
        quest.StatusTimers = new() { [QuestStatusEnum.Fail] = 55 };
        quest.CompletedConditions = ["current"];
        quest.ExtensionData!["modQuestField"] = "current";
        counter.Value = 7;
        var added = Counter(quest.QId, 44);
        p.TaskConditionCounters[added.Id.GetValueOrDefault()] = added;
        p.Variables[quest.QId] = 19;

        await f.Plan(f.Load(saved), [Options.Quests],
            questTemplateExists: id => f.Table.Quests.ContainsKey(id));

        var current = p.Quests.Single(q => q.QId == quest.QId);
        check(current.Status == QuestStatusEnum.Fail &&
              current.StatusTimers![QuestStatusEnum.Fail] == 55 &&
              current.CompletedConditions!.Single() == "current" &&
              current.ExtensionData!["modQuestField"]?.ToString() == "current" &&
              p.TaskConditionCounters[counter.Id.GetValueOrDefault()].Value == 7 &&
              p.TaskConditionCounters[added.Id.GetValueOrDefault()].Value == 44 &&
              p.Variables[quest.QId] == 19,
            "missing-template quest present in snapshot and profile stays untouched");
    }

    private static async Task ActiveCustomRepeatableExemptFromTemplateFilter(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, standard);
        var p = f.Pmc;
        var rep = Quest(QuestStatusEnum.Started, "custom-rep");
        rep.ExtensionData!["modQuestField"] = "capture";
        p.Quests = [rep];
        p.RepeatableQuests = [Group("CustomWeekly", rep, "Pmc")];
        var counter = Counter(rep.QId, 3);
        p.TaskConditionCounters = new() { [counter.Id.GetValueOrDefault()] = counter };
        p.Variables = new() { [rep.QId] = 11 };
        var saved = f.Capture([Options.Quests]);

        rep.Status = QuestStatusEnum.Fail;
        rep.StatusTimers = new() { [QuestStatusEnum.Fail] = 55 };
        rep.CompletedConditions = ["changed"];
        rep.ExtensionData!["modQuestField"] = "current";
        var entry = Entry(p, rep.QId);
        entry.QuestStatus!.Status = 5;
        entry.SptStatus = QuestStatusEnum.Fail;
        counter.Value = 9;
        p.Variables[rep.QId] = 29;

        await f.Plan(f.Load(saved), [Options.Quests],
            questTemplateExists: id => f.Table.Quests.ContainsKey(id));

        var restored = p.Quests.Single(q => q.QId == rep.QId);
        var entryNow = Entry(p, rep.QId);
        check(!f.Table.Quests.ContainsKey(rep.QId) &&
              restored.Status == QuestStatusEnum.Started &&
              restored.CompletedConditions!.Single() == "custom-rep" &&
              restored.StatusTimers![QuestStatusEnum.Started] == 1 &&
              restored.StatusTimers[QuestStatusEnum.AvailableForFinish] == 2 &&
              restored.ExtensionData!["modQuestField"]?.ToString() == "capture" &&
              entryNow.QuestStatus!.Status == 2 && entryNow.SptStatus == QuestStatusEnum.Started &&
              p.TaskConditionCounters[counter.Id.GetValueOrDefault()].Value == 3 &&
              p.Variables[rep.QId] == 11,
            "active custom PMC repeatable without SPT template still restores");
    }

    private static QuestStatus Quest(QuestStatusEnum status, params string[] conditions) => new()
    {
        QId = new MongoId(),
        StartTime = 1,
        Status = status,
        StatusTimers = new()
        {
            [QuestStatusEnum.Started] = 1,
            [QuestStatusEnum.AvailableForFinish] = 2
        },
        CompletedConditions = conditions.ToList()
    };

    private static TaskConditionCounter Counter(MongoId source, int value)
    {
        var id = new MongoId();
        return new TaskConditionCounter { Id = id, SourceId = source, Value = value };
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

    private static RepeatableQuest Entry(PmcData p, MongoId id) =>
        p.RepeatableQuests!.SelectMany(g => g.ActiveQuests ?? []).Single(q => q.Id == id);
}
