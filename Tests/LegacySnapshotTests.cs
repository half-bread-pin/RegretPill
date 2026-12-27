using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using static RegretPill.Tests.SnapshotJson;

namespace RegretPill.Tests;

// Old snapshots that hold no story state and no ending, the quest entries of the story chapters,
// and the equipment the character template of the current game data comes with.
internal static class LegacySnapshotTests
{
    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        await UnknownFieldUnderTasks(json, standard, check);
        await SnapshotWithoutStoryAndEnding(json, standard, check);
        await ChaptersAndStoryQuestsRoundTrip(json, standard, check);
        await StockSpecialEquipment(json, standard, runtime, check);
    }

    // A raid with an ending reached in it, captured whole; the test trims its snapshot into an old one.
    private static (StoryRig Rig, EndingStory Story, Cast Cast, string Text) RaidBefore(JsonUtil json, JsonNode standard)
    {
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            EndingCast.Build(table, story);
            table.Template(cast.Regular);
            table.Template(cast.Changed);
            EndingCast.Seed(f.Pmc, story, cast);
        });
        return (rig, story, cast, rig.Capture());
    }

    private static async Task UnknownFieldUnderTasks(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var quest = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Template(quest);
            QuestSeed.Seed(f.Pmc, quest, QuestStatusEnum.Started, 1, 2);
        });
        var p = rig.Pmc;
        var old = With(rig.Capture(), "IcebreakerVisits",
            JsonNode.Parse("""{"Visits":3,"LastLocation":"labyrinth"}""")!, "Tasks");
        var shot = rig.F.Load(old);
        check(shot.Format == 1 && typeof(QuestData).GetProperty("IcebreakerVisits") == null,
            "a snapshot holding an unknown field under Tasks loads, and the snapshot has no such member");
        QuestSeed.Move(p, quest, QuestStatusEnum.Fail);
        await rig.Restore(shot);
        check(QuestSeed.At(p, quest, QuestStatusEnum.Started, 1, 2) &&
              !(json.Serialize(shot) ?? "").Contains("IcebreakerVisits"),
            "the unknown field under Tasks is ignored on restore and is not written back");
    }

    private static async Task SnapshotWithoutStoryAndEnding(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var d = RaidBefore(json, standard);
        var p = d.Rig.Pmc;
        var old = WithoutTop(
            Without(d.Text, "CompletableItems", "QuestNotes", "ReadQuestData", "Ending", "EndingAchievements"),
            "EndingRaid");
        var shot = d.Rig.F.Load(old);
        check(shot.Format == 1 && shot.EndingRaid == false && shot.Tasks!.CompletableItems == null &&
              shot.Tasks.QuestNotes == null && shot.Tasks.ReadQuestData == null && shot.Tasks.Ending == null &&
              shot.Tasks.EndingAchievements == null,
            "a snapshot without the story state, the ending and the marker loads with them absent and keeps format 1");
        EndingCast.Reach(p, d.Story, d.Cast);
        var note = new MongoId();
        p.CompletableItems = new() { [note] = true };
        p.QuestNotes = new() { [note] = true };
        p.ReadQuestData = [note];
        var compendium = p.CompletableItems;
        var notes = p.QuestNotes;
        var objectives = p.ReadQuestData;
        var ending = p.Ending;
        var achievements = p.Achievements = new() { [d.Story.RewardAchievement] = 500 };
        await d.Rig.Restore(shot, restoreCompletedQuests: true, restoreEnding: true);
        check(ReferenceEquals(p.CompletableItems, compendium) && ReferenceEquals(p.QuestNotes, notes) &&
              ReferenceEquals(p.ReadQuestData, objectives) && ReferenceEquals(p.Achievements, achievements) &&
              p.CompletableItems![note] && p.QuestNotes![note] && p.ReadQuestData!.SequenceEqual([note]),
            "restoring a snapshot without the story state leaves the current story state and achievements untouched");
        check(QuestSeed.At(p, d.Cast.Regular, QuestStatusEnum.Started, 1, 2) &&
              QuestSeed.At(p, d.Cast.Changed, QuestStatusEnum.Started, 3, 4) &&
              QuestSeed.Moved(p, d.Story.End1, QuestStatusEnum.Success, 5, 6) &&
              QuestSeed.Moved(p, d.Story.End2, QuestStatusEnum.Fail, 7, 8) &&
              QuestSeed.Moved(p, d.Story.Chapter, QuestStatusEnum.Success, 9, 10) &&
              ReferenceEquals(p.Ending, ending),
            "restoring a snapshot without the ending with the switch on: other quests restore, ending quests and the ending stay");
    }

    // The chapter the endings are reached through, an ending quest and two story quests, under the quest
    // identifiers of the current game data. The templates around them are built here, not read from it.
    private static async Task ChaptersAndStoryQuestsRoundTrip(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var ticket = new MongoId("68da33fe00868edcb6025ac4");
        var endingQuest = new MongoId("67bdf8c066ca1d79a202463a");
        var storyQuest = new MongoId("68e2ecfeb88d405a420774f5");
        var noteQuest = new MongoId("6895bbb0e7dac53c7c08797b");
        var ending = new MongoId("67bdf8c066ca1d79a2024f00");
        var achievement = new MongoId("68e8f02ff3a1196d1a05f2cb");
        var ticketCounter = new MongoId("67c1b1ce6ca792f90f09e4f3");
        var endingCounter = new MongoId("67c1b3c2b4221784e8006959");
        var storyVariable = new MongoId("67062a4b8f2bc9c116000001");
        QuestStatus Entry(MongoId quest, QuestStatusEnum status, int timer, params string[] completed) => new()
        {
            QId = quest, StartTime = 1700000000, Status = status,
            StatusTimers = new() { [QuestStatusEnum.Started] = 1, [status] = timer },
            CompletedConditions = completed.ToList()
        };
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Ending(ending, endingQuest).Chapter(ticket, endingQuest)
                .RewardsAchievement(endingQuest, StoryTable.Success, achievement);
            table.Template(storyQuest);
            table.Template(noteQuest);
            var p = f.Pmc;
            p.Quests =
            [
                Entry(ticket, QuestStatusEnum.AvailableForFinish, 3, endingQuest.ToString()),
                Entry(endingQuest, QuestStatusEnum.Started, 2),
                Entry(storyQuest, QuestStatusEnum.Success, 4),
                Entry(noteQuest, QuestStatusEnum.Started, 2)
            ];
            p.TaskConditionCounters = new()
            {
                [ticketCounter] = new() { Id = ticketCounter, SourceId = ticket, Value = 2 },
                [endingCounter] = new() { Id = endingCounter, SourceId = endingQuest, Value = 2 }
            };
            p.Variables = new() { [storyVariable] = 1, [endingQuest] = 4 };
        });
        var p = rig.Pmc;
        QuestStatus Quest(MongoId id) => p.Quests!.Single(q => q.QId == id);
        var text = rig.Capture();
        var tasks = rig.F.Load(text).Tasks!;
        check(tasks.Status!.Select(q => q.QId).ToHashSet().SetEquals([ticket, endingQuest, storyQuest, noteQuest]) &&
              tasks.Completed![ticket].SequenceEqual([endingQuest.ToString()]) &&
              tasks.Status!.Single(q => q.QId == storyQuest).Status == QuestStatusEnum.Success &&
              tasks.Counters![ticketCounter].Value == 2 && tasks.Counters[ticketCounter].SourceId == ticket &&
              tasks.Variables![storyVariable] == 1 && tasks.Ending != null,
            "the chapter, the ending quest and the story quests are captured with conditions, counters and variables");

        // The raid: the chapter fails, the story quest is set back to started, the note quest fails
        // and the progress of the ending quest moves.
        void AfterRaid()
        {
            Quest(ticket).Status = QuestStatusEnum.Fail;
            Quest(storyQuest).Status = QuestStatusEnum.Started;
            Quest(noteQuest).Status = QuestStatusEnum.Fail;
            p.TaskConditionCounters![ticketCounter].Value = 9;
            p.TaskConditionCounters[new MongoId()] = new() { Id = new MongoId(), SourceId = ticket, Value = 5 };
            p.TaskConditionCounters[endingCounter].Value = 9;
            p.Variables![storyVariable] = 7;
            p.Variables[endingQuest] = 6;
        }
        AfterRaid();
        await rig.Restore(rig.F.Load(text));
        check(Quest(ticket).Status == QuestStatusEnum.AvailableForFinish &&
              Quest(storyQuest).Status == QuestStatusEnum.Success &&
              Quest(noteQuest).Status == QuestStatusEnum.Started &&
              Quest(ticket).CompletedConditions!.SequenceEqual([endingQuest.ToString()]) &&
              p.TaskConditionCounters!.Count(kv => kv.Value.SourceId == ticket) == 1 &&
              p.TaskConditionCounters![ticketCounter].Value == 2 && p.Variables![storyVariable] == 1,
            "chapter and story quest entries go back to the captured status, conditions, counters and variables");
        check(p.TaskConditionCounters![endingCounter].Value == 9 && p.Variables![endingQuest] == 6,
            "the counter and variable of the ending quest stay at their current values while the switch is off");

        AfterRaid();
        await rig.Restore(rig.F.Load(text), restoreCompletedQuests: true, restoreEnding: true);
        check(Quest(noteQuest).Status == QuestStatusEnum.Started &&
              p.TaskConditionCounters![endingCounter].Value == 2 && p.Variables![endingQuest] == 4,
            "with the switch on the ending quest goes back with its counter and variable, and so do the other quests");
    }

    private static async Task StockSpecialEquipment(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        var f = ModdedFixture.Create(json, ModdedFixture.LoadCharacterTemplate(runtime, withStockSpecialEquipment: true));
        var stock = f.Items.Single(i => i.SlotId == "SpecialSlot1" && i.ParentId == f.Pocket.Id.ToString());
        var saved = f.Capture();
        var loaded = f.Load(saved);
        check(loaded.Gear!.Slots["SpecialSlot1"].Select(i => i.Id).ToHashSet().SetEquals([stock.Id]) &&
              loaded.Gear.Slots[Options.Pockets].All(i => i.Id != stock.Id) &&
              loaded.Gear.Slots[Options.CustomSlots].Count == 0,
            "the item the character template puts in the first special slot is captured under that slot alone");
        stock.ParentId = f.StashId;
        stock.SlotId = "hideout";
        await f.Plan(f.Load(saved), ["SpecialSlot1"]);
        var restored = f.Items.Single(i => i.SlotId == "SpecialSlot1" && i.ParentId == f.Pocket.Id.ToString());
        check(restored.Template == stock.Template && restored.Id != stock.Id && f.UniqueIds() &&
              f.Items.Single(i => i.Id == stock.Id).ParentId == f.StashId,
            "the item of the first special slot is restored under the current pockets, and the copy in the stash stays");
    }
}
