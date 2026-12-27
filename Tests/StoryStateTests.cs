using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using static RegretPill.Tests.SnapshotJson;

namespace RegretPill.Tests;

// Notes and tapes found or read, story notes read and quest objectives read follow the quest row.
internal static class StoryStateTests
{
    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        await CapturedAsCopies(json, standard, check);
        await SnapshotWithoutThemSkipsThem(json, standard, check);
        await AutoStartNoteRollsBack(json, standard, check);
        await RewardNoteStaysWhileItsQuestIsKept(json, standard, check);
        await RewardNoteOfAQuestFinishedEarlierStays(json, standard, check);
        await EntryOfAKeptQuestStays(json, standard, check);
        await EntryNoQuestAsksForStays(json, standard, check);
        await StoryNoteMarkersFollowTheirQuests(json, standard, check);
        await KeptQuestsKeepTheirNotes(json, standard, check);
        await ReadObjectivesAreReplaced(json, standard, check);
        await EveryConditionGroupIsFollowed(json, standard, check);
        await EveryRewardStateIsFollowed(json, standard, check);
        await FailedSaveUndoesStoryState(json, standard, check);
        await ServiceRestoresStoryState(json, standard, runtime, check);
    }

    private static async Task CapturedAsCopies(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var rig = StoryRig.Create(json, standard, (_, _) => { });
        var p = rig.Pmc;
        var found = new MongoId();
        var held = new MongoId();
        var read = new MongoId();
        var unread = new MongoId();
        var objective1 = new MongoId();
        var objective2 = new MongoId();
        p.CompletableItems = new() { [found] = true, [held] = false };
        p.QuestNotes = new() { [read] = true, [unread] = false };
        p.ReadQuestData = [objective1, objective2];
        var shot = Snapshot.Capture(rig.F.Profile, [Options.Quests], rig.Story);
        // SPT changes the profile's own collections in place after the snapshot was taken.
        p.CompletableItems[found] = false;
        p.QuestNotes.Clear();
        p.ReadQuestData.Clear();
        check(shot.Tasks!.CompletableItems!.Count == 2 && shot.Tasks.CompletableItems[found] &&
              !shot.Tasks.CompletableItems[held] && shot.Tasks.QuestNotes!.Count == 2 &&
              shot.Tasks.QuestNotes[read] && !shot.Tasks.QuestNotes[unread] &&
              shot.Tasks.ReadQuestData!.SequenceEqual([objective1, objective2]),
            "compendium, story note markers and read objectives are captured as copies");

        p.CompletableItems = new() { [found] = true, [held] = false };
        p.QuestNotes = new() { [read] = true, [unread] = false };
        p.ReadQuestData = [objective1, objective2];
        var text = rig.Capture();
        var loaded = rig.F.Load(text);
        check(loaded.Tasks!.CompletableItems!.Count == 2 && loaded.Tasks.CompletableItems[found] &&
              !loaded.Tasks.CompletableItems[held] && loaded.Tasks.QuestNotes!.Count == 2 &&
              loaded.Tasks.QuestNotes[read] && !loaded.Tasks.QuestNotes[unread],
            "compendium and story note markers keep their entries and values through the snapshot JSON");
        check(loaded.Tasks.ReadQuestData!.SequenceEqual([objective1, objective2]),
            "read objectives keep their entries and order through the snapshot JSON");
        var root = JsonNode.Parse(text)!.AsObject();
        var tasks = Member(root, "Tasks")!.AsObject();
        check(root["Format"]!.GetValue<int>() == 1 &&
              Member(Member(tasks, "CompletableItems")!.AsObject(), found)!.GetValue<bool>() &&
              Member(Member(tasks, "CompletableItems")!.AsObject(), held)!.GetValue<bool>() == false &&
              Member(Member(tasks, "QuestNotes")!.AsObject(), read)!.GetValue<bool>() &&
              Member(Member(tasks, "QuestNotes")!.AsObject(), unread)!.GetValue<bool>() == false &&
              Member(tasks, "ReadQuestData")!.AsArray().Select(x => x!.GetValue<string>())
                  .SequenceEqual([objective1.ToString(), objective2.ToString()]),
            "snapshot JSON stores the three story fields under Tasks and keeps format 1");

        p.CompletableItems = null;
        p.QuestNotes = null;
        p.ReadQuestData = null;
        var empty = rig.F.Load(rig.Capture());
        check(empty.Tasks!.CompletableItems is { Count: 0 } && empty.Tasks.QuestNotes is { Count: 0 } &&
              empty.Tasks.ReadQuestData is { Count: 0 },
            "a profile without story state is captured with empty collections, not as a snapshot without them");
        p.ReadQuestData = [objective1];
        await rig.Restore(empty);
        check(p.ReadQuestData is { Count: 0 },
            "a snapshot captured without story state still replaces the current story state");
    }

    private static async Task SnapshotWithoutThemSkipsThem(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var quest = new MongoId();
        var note = new MongoId();
        var other = new MongoId();
        var objective = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Template(quest);
            QuestSeed.Seed(f.Pmc, quest, QuestStatusEnum.Started, 1, 2);
        });
        var p = rig.Pmc;
        p.CompletableItems = new() { [note] = true };
        p.QuestNotes = new() { [note] = true };
        p.ReadQuestData = [objective];
        var legacy = rig.F.Load(Without(rig.Capture(), "CompletableItems", "QuestNotes", "ReadQuestData"));
        check(legacy.Tasks!.CompletableItems == null && legacy.Tasks.QuestNotes == null &&
              legacy.Tasks.ReadQuestData == null,
            "a snapshot JSON without the story fields loads with them absent");
        QuestSeed.Move(p, quest, QuestStatusEnum.Fail);
        p.CompletableItems = new() { [note] = false, [other] = true };
        p.QuestNotes = new() { [other] = true };
        p.ReadQuestData = [other, objective];
        var compendium = p.CompletableItems;
        var notes = p.QuestNotes;
        var objectives = p.ReadQuestData;
        await rig.Restore(legacy);
        check(ReferenceEquals(p.CompletableItems, compendium) && ReferenceEquals(p.QuestNotes, notes) &&
              ReferenceEquals(p.ReadQuestData, objectives) && p.CompletableItems!.Count == 2 &&
              !p.CompletableItems[note] && p.CompletableItems[other] && p.QuestNotes!.Count == 1 &&
              p.QuestNotes[other] && p.ReadQuestData!.SequenceEqual([other, objective]),
            "a snapshot without the story fields leaves the current story state untouched");
        check(QuestSeed.At(p, quest, QuestStatusEnum.Started, 1, 2),
            "a snapshot without the story fields still restores quests");
    }

    private static async Task AutoStartNoteRollsBack(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var auto = new MongoId();
        var other = new MongoId();
        var note = new MongoId();
        void Build(StoryTable table, ModdedFixture f)
        {
            table.Asks(auto, StoryTable.AutoStart, note).Asks(auto, StoryTable.AvailableForStart, note).Template(other);
            QuestSeed.Seed(f.Pmc, other, QuestStatusEnum.Started, 1, 2);
        }
        // The note was found but not read before the raid.
        var rig = StoryRig.Create(json, standard, Build);
        var p = rig.Pmc;
        p.CompletableItems = new() { [note] = false };
        var shot = rig.F.Load(rig.Capture());
        check(shot.Tasks is { Status: not null } && shot.Tasks.Status!.All(q => q.QId != auto) &&
              shot.Tasks.CompletableItems![note] == false,
            "a quest its note has not read yet is absent from the snapshot");
        var rest = rig.Rest();
        ReadInRaid(p, other, auto, note);
        await rig.Restore(shot);
        check(QuestSeed.At(p, other, QuestStatusEnum.Started, 1, 2) && p.Quests!.All(q => q.QId != auto) &&
              !p.TaskConditionCounters!.ContainsKey(auto) && !p.Variables!.ContainsKey(auto),
            "a quest started in the raid by reading a note is removed again with its counter and variable");
        check(p.CompletableItems![note] == false,
            "a note found but unread at capture is found but unread again");
        check(rig.Rest() == rest,
            "restoring the quest row leaves health, skills, inventory and the item encyclopedia as they are");

        // The note was never found before the raid.
        var fresh = StoryRig.Create(json, standard, Build);
        var q = fresh.Pmc;
        q.CompletableItems = new();
        var freshShot = fresh.F.Load(fresh.Capture());
        ReadInRaid(q, other, auto, note);
        await fresh.Restore(freshShot);
        check(q.CompletableItems!.Count == 0 && QuestSeed.At(q, other, QuestStatusEnum.Started, 1, 2),
            "a note first read in the raid leaves the compendium instead of turning unread");

        static void ReadInRaid(PmcData p, MongoId other, MongoId auto, MongoId note)
        {
            QuestSeed.Move(p, other, QuestStatusEnum.Fail);
            QuestSeed.Seed(p, auto, QuestStatusEnum.Started, 50, 60);
            p.CompletableItems![note] = true;
        }
    }

    private static async Task RewardNoteStaysWhileItsQuestIsKept(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var source = new MongoId();
        var consumer = new MongoId();
        var rewardNote = new MongoId();
        var looseNote = new MongoId();
        void Build(StoryTable table, ModdedFixture f)
        {
            table.RewardsItem(source, StoryTable.Success, rewardNote)
                .Asks(consumer, StoryTable.AvailableForFinish, rewardNote)
                .Asks(consumer, StoryTable.AvailableForFinish, looseNote);
            QuestSeed.Seed(f.Pmc, source, QuestStatusEnum.Started, 1, 2);
            QuestSeed.Seed(f.Pmc, consumer, QuestStatusEnum.Started, 3, 4);
        }
        // Default: the quest finished after capture stays finished, so its one-time reward note is not handed out again.
        var kept = StoryRig.Create(json, standard, Build);
        var p = kept.Pmc;
        p.CompletableItems = new();
        var shot = kept.F.Load(kept.Capture());
        QuestSeed.Move(p, source, QuestStatusEnum.Success);
        p.CompletableItems![rewardNote] = true;
        p.CompletableItems[looseNote] = true;
        await kept.Restore(shot);
        check(QuestSeed.Moved(p, source, QuestStatusEnum.Success, 1, 2) &&
              QuestSeed.At(p, consumer, QuestStatusEnum.Started, 3, 4),
            "default restore keeps the quest that finished after capture and restores the other");
        check(p.CompletableItems!.Count == 1 && p.CompletableItems[rewardNote],
            "a note handed out once by a quest kept finished stays read, while a loose note the restored quest asks for leaves the compendium");

        // Completed quests are restored as well: the source quest goes back and hands the note out again.
        var reverted = StoryRig.Create(json, standard, Build);
        var q = reverted.Pmc;
        q.CompletableItems = new();
        var revertedShot = reverted.F.Load(reverted.Capture());
        QuestSeed.Move(q, source, QuestStatusEnum.Success);
        q.CompletableItems![rewardNote] = true;
        q.CompletableItems[looseNote] = true;
        await reverted.Restore(revertedShot, restoreCompletedQuests: true);
        check(QuestSeed.At(q, source, QuestStatusEnum.Started, 1, 2) && q.CompletableItems!.Count == 0,
            "a note handed out by a quest that is set back leaves the compendium with it");
    }

    // The source quest was finished before the raid and stays finished, so its reward note is not
    // handed out again. The note was claimed and read after the snapshot.
    private static async Task RewardNoteOfAQuestFinishedEarlierStays(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var source = new MongoId();
        var consumer = new MongoId();
        var rewardNote = new MongoId();
        var looseNote = new MongoId();
        var tutorialNote = new MongoId();
        void Build(StoryTable table, ModdedFixture f)
        {
            table.RewardsItem(source, StoryTable.Success, rewardNote)
                .Asks(consumer, StoryTable.AvailableForFinish, rewardNote)
                .Asks(consumer, StoryTable.AvailableForFinish, looseNote);
            QuestSeed.Seed(f.Pmc, source, QuestStatusEnum.Success, 1, 2);
            QuestSeed.Seed(f.Pmc, consumer, QuestStatusEnum.Started, 3, 4);
        }
        // The consumer quest fails in the raid, and both notes it asks for are read.
        void Raid(PmcData p)
        {
            QuestSeed.Move(p, consumer, QuestStatusEnum.Fail);
            p.CompletableItems![rewardNote] = true;
            p.CompletableItems[looseNote] = true;
        }
        foreach (var restoreCompleted in new[] { false, true })
        {
            var rig = StoryRig.Create(json, standard, Build);
            var p = rig.Pmc;
            p.CompletableItems = new();
            var shot = rig.F.Load(rig.Capture());
            Raid(p);
            await rig.Restore(shot, restoreCompletedQuests: restoreCompleted);
            string mode = restoreCompleted ? "completed quests restored" : "completed quests kept";
            check(QuestSeed.At(p, source, QuestStatusEnum.Success, 1, 2) &&
                  QuestSeed.At(p, consumer, QuestStatusEnum.Started, 3, 4),
                $"a source quest finished before capture stays finished, {mode}");
            check(p.CompletableItems!.Count == 1 && p.CompletableItems[rewardNote],
                $"a reward note read after capture stays read while the quest that handed it out stays finished, {mode}");
        }

        // The raid the ending is played in: the compendium goes back as a whole, that note excepted.
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        var raid = StoryRig.Create(json, standard, (table, f) =>
        {
            EndingCast.Build(table, story);
            table.Template(cast.Regular);
            table.Template(cast.Changed);
            Build(table, f);
            EndingCast.Seed(f.Pmc, story, cast);
        }, EndingCast.MapRulesOf(story));
        var q = raid.Pmc;
        q.CompletableItems = new() { [looseNote] = false };
        var raidShot = raid.F.Load(raid.Capture());
        raidShot.EndingRaid = true;
        EndingCast.Reach(q, story, cast);
        Raid(q);
        q.CompletableItems![tutorialNote] = true;
        await raid.Restore(raidShot, restoreCompletedQuests: true, restoreEnding: true);
        check(q.Ending is { Current: null, Achieved.Count: 0 } &&
              QuestSeed.At(q, story.End1, QuestStatusEnum.Started, 5, 6),
            "ending raid, switch on: the ending is taken back, so the compendium is the captured one as a whole");
        check(QuestSeed.At(q, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
              QuestSeed.At(q, cast.Changed, QuestStatusEnum.Started, 3, 4),
            "ending raid, switch on: the other quests changed after capture are restored too");
        check(q.CompletableItems!.Count == 2 && q.CompletableItems[rewardNote] && !q.CompletableItems[looseNote],
            "ending raid, switch on: a reward note whose source quest stays finished stays read while a loose note is unread again and an unrelated one leaves");
    }

    private static async Task EntryOfAKeptQuestStays(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var restored = new MongoId();
        var kept = new MongoId();
        var item = new MongoId();
        var captured = new MongoId();
        var note = new MongoId();
        var restoredNote = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Asks(restored, StoryTable.AvailableForFinish, item).Asks(kept, StoryTable.AvailableForStart, item)
                .Note(restored, StoryTable.Started, captured).Note(restored, StoryTable.Success, restoredNote)
                .Note(restored, StoryTable.Fail, note).Note(kept, StoryTable.Started, note);
            QuestSeed.Seed(f.Pmc, restored, QuestStatusEnum.Started, 1, 2);
        });
        var p = rig.Pmc;
        p.CompletableItems = new();
        p.QuestNotes = new() { [captured] = false };
        var shot = rig.F.Load(rig.Capture());
        QuestSeed.Move(p, restored, QuestStatusEnum.Fail);
        QuestSeed.Seed(p, kept, QuestStatusEnum.Success, 50, 60);
        p.CompletableItems![item] = true;
        p.QuestNotes![captured] = true;
        p.QuestNotes[note] = true;
        p.QuestNotes[restoredNote] = true;
        await rig.Restore(shot);
        check(QuestSeed.At(p, restored, QuestStatusEnum.Started, 1, 2),
            "one restore reverts the quest changed after capture");
        check(QuestSeed.At(p, kept, QuestStatusEnum.Success, 50, 60),
            "one restore keeps the quest finished after capture");
        check(p.CompletableItems!.Count == 1 && p.CompletableItems[item],
            "a note a kept quest asks for stays read although a restored quest asks for it too");
        check(p.QuestNotes!.Count == 2 && !p.QuestNotes[captured] && p.QuestNotes[note] &&
              !p.QuestNotes.ContainsKey(restoredNote),
            "a story note of both a restored and a kept quest stays read while the restored quest's other notes follow it");
    }

    private static async Task EntryNoQuestAsksForStays(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var quest = new MongoId();
        var looseNote = new MongoId();
        var tutorialNote = new MongoId();
        var unfound = new MongoId();
        var unrelated = new MongoId();
        var missing = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Asks(quest, StoryTable.AvailableForFinish, looseNote);
            QuestSeed.Seed(f.Pmc, quest, QuestStatusEnum.Started, 1, 2);
        });
        var p = rig.Pmc;
        p.CompletableItems = new() { [unfound] = false };
        p.QuestNotes = new() { [missing] = false };
        var shot = rig.F.Load(rig.Capture());
        QuestSeed.Move(p, quest, QuestStatusEnum.Fail);
        p.CompletableItems = new() { [tutorialNote] = true, [looseNote] = true };
        p.QuestNotes = new() { [unrelated] = true };
        await rig.Restore(shot);
        check(QuestSeed.At(p, quest, QuestStatusEnum.Started, 1, 2) && p.CompletableItems!.Count == 1 &&
              p.CompletableItems[tutorialNote] && !p.CompletableItems.ContainsKey(unfound) &&
              !p.CompletableItems.ContainsKey(looseNote),
            "an entry no quest condition asks for is neither removed nor added back, an asked one is removed");
        check(p.QuestNotes!.Count == 2 && p.QuestNotes[unrelated] && !p.QuestNotes[missing],
            "a story note no quest adds stays, and a captured one is set back to its captured value");
    }

    private static async Task StoryNoteMarkersFollowTheirQuests(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var restored = new MongoId();
        var kept = new MongoId();
        var wasUnread = new MongoId();
        var onlyRestored = new MongoId();
        var wasReadAgain = new MongoId();
        var onlyKept = new MongoId();
        var both = new MongoId();
        var nobody = new MongoId();
        void Build(StoryTable table, ModdedFixture f)
        {
            table.Note(restored, StoryTable.Started, wasUnread).Note(restored, StoryTable.Success, onlyRestored)
                .Note(restored, StoryTable.Fail, both).Note(kept, StoryTable.Started, onlyKept)
                .Note(kept, StoryTable.Success, both);
            QuestSeed.Seed(f.Pmc, restored, QuestStatusEnum.Started, 1, 2);
        }
        // Default: the quest finished after capture is kept, so its notes stay in the log.
        var rig = StoryRig.Create(json, standard, Build);
        var p = rig.Pmc;
        p.QuestNotes = new() { [wasUnread] = false, [wasReadAgain] = true };
        var shot = rig.F.Load(rig.Capture());
        QuestSeed.Move(p, restored, QuestStatusEnum.Fail);
        QuestSeed.Seed(p, kept, QuestStatusEnum.Success, 50, 60);
        p.QuestNotes![wasUnread] = true;
        p.QuestNotes.Remove(wasReadAgain);
        p.QuestNotes[onlyRestored] = true;
        p.QuestNotes[onlyKept] = true;
        p.QuestNotes[both] = true;
        p.QuestNotes[nobody] = true;
        await rig.Restore(shot);
        check(QuestSeed.At(p, restored, QuestStatusEnum.Started, 1, 2) && p.QuestNotes!.Count == 5 &&
              !p.QuestNotes[wasUnread] && p.QuestNotes[wasReadAgain],
            "a story note unread at capture is unread again and one read at capture is back in the log");
        check(!p.QuestNotes!.ContainsKey(onlyRestored) && p.QuestNotes[nobody],
            "a note added by a restored quest is dropped and a note no quest adds stays");
        check(p.QuestNotes!.ContainsKey(onlyKept) && p.QuestNotes[both],
            "a note of a kept quest stays in the log, also when a restored quest adds it too");

        // Completed quests are restored as well, so the kept quest no longer keeps its notes.
        var all = StoryRig.Create(json, standard, Build);
        var q = all.Pmc;
        q.QuestNotes = new();
        var allShot = all.F.Load(all.Capture());
        QuestSeed.Move(q, restored, QuestStatusEnum.Fail);
        QuestSeed.Seed(q, kept, QuestStatusEnum.Success, 50, 60);
        q.QuestNotes![onlyKept] = true;
        q.QuestNotes[both] = true;
        await all.Restore(allShot, restoreCompletedQuests: true);
        check(q.QuestNotes!.Count == 0 && q.Quests!.All(x => x.QId != kept),
            "notes of a quest reverted together with completed quests are dropped too");
    }

    // A kept quest keeps its notes as they are, a note found before and read after the snapshot
    // included. The notes of a restored quest go back with it.
    private static async Task KeptQuestsKeepTheirNotes(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var restored = new MongoId();
        var kept = new MongoId();
        var restoredNote = new MongoId();
        var keptNote = new MongoId();
        var sharedNote = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Note(restored, StoryTable.Started, restoredNote).Note(restored, StoryTable.Fail, sharedNote)
                .Note(kept, StoryTable.Started, keptNote).Note(kept, StoryTable.Success, sharedNote);
            QuestSeed.Seed(f.Pmc, restored, QuestStatusEnum.Started, 1, 2);
        });
        // Default: the quest finished after capture is kept. The other fails, and every note is read in the raid.
        var p = rig.Pmc;
        p.QuestNotes = new() { [restoredNote] = false, [keptNote] = false, [sharedNote] = false };
        var shot = rig.F.Load(rig.Capture());
        QuestSeed.Move(p, restored, QuestStatusEnum.Fail);
        QuestSeed.Seed(p, kept, QuestStatusEnum.Success, 50, 60);
        p.QuestNotes![restoredNote] = true;
        p.QuestNotes[keptNote] = true;
        p.QuestNotes[sharedNote] = true;
        await rig.Restore(shot);
        check(QuestSeed.At(p, restored, QuestStatusEnum.Started, 1, 2) && QuestSeed.At(p, kept, QuestStatusEnum.Success, 50, 60),
            "default restore: the quest changed after capture is restored and the quest finished after capture is kept");
        check(p.QuestNotes!.Count == 3 && !p.QuestNotes[restoredNote] && p.QuestNotes[keptNote] && p.QuestNotes[sharedNote],
            "default restore: a restored quest's note is unread again, a kept quest's note stays read, also when the restored quest adds it too");

        // Switch off, completed quests restored: the ending quest and its finished chapter are kept.
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        var endingNote = new MongoId();
        var chapterNote = new MongoId();
        var otherNote = new MongoId();
        var off = StoryRig.Create(json, standard, (table, f) =>
        {
            EndingCast.Build(table, story);
            table.Template(cast.Regular);
            table.Note(story.End1, StoryTable.Started, endingNote).Note(story.Chapter, StoryTable.Started, chapterNote)
                .Note(cast.Changed, StoryTable.Started, otherNote);
            EndingCast.Seed(f.Pmc, story, cast);
        });
        var q = off.Pmc;
        q.QuestNotes = new() { [endingNote] = false, [chapterNote] = false, [otherNote] = false };
        var offShot = off.F.Load(off.Capture());
        EndingCast.Reach(q, story, cast);
        q.QuestNotes![endingNote] = true;
        q.QuestNotes[chapterNote] = true;
        q.QuestNotes[otherNote] = true;
        await off.Restore(offShot, restoreCompletedQuests: true, restoreEnding: false);
        check(QuestSeed.Moved(q, story.End1, QuestStatusEnum.Success, 5, 6) &&
              QuestSeed.Moved(q, story.Chapter, QuestStatusEnum.Success, 9, 10) &&
              QuestSeed.At(q, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
              QuestSeed.At(q, cast.Changed, QuestStatusEnum.Started, 3, 4),
            "switch off, completed quests restored: the ending quest and its finished chapter are kept, the other quests restore");
        check(q.QuestNotes!.Count == 3 && q.QuestNotes[endingNote] && q.QuestNotes[chapterNote] && !q.QuestNotes[otherNote],
            "switch off, completed quests restored: the notes of the kept ending quest and chapter stay read, the restored quest's note is unread again");
    }

    private static async Task ReadObjectivesAreReplaced(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var quest = new MongoId();
        var first = new MongoId();
        var second = new MongoId();
        var later = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Template(quest);
            QuestSeed.Seed(f.Pmc, quest, QuestStatusEnum.Started, 1, 2);
        });
        var p = rig.Pmc;
        p.ReadQuestData = [second, first];
        var shot = rig.F.Load(rig.Capture());
        QuestSeed.Move(p, quest, QuestStatusEnum.Fail);
        p.ReadQuestData = [first, later];
        await rig.Restore(shot);
        check(p.ReadQuestData!.SequenceEqual([second, first]),
            "read objectives are replaced by the captured list, later ones removed and missing ones back in order");
    }

    private static async Task EveryConditionGroupIsFollowed(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var restored = StoryTable.ConditionGroups.ToDictionary(g => g, _ => new MongoId());
        var kept = StoryTable.ConditionGroups.ToDictionary(g => g, _ => new MongoId());
        var asked = StoryTable.ConditionGroups.ToDictionary(g => g, _ => new MongoId());
        var keptAsking = StoryTable.ConditionGroups.ToDictionary(g => g, _ => new MongoId());
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            foreach (var group in StoryTable.ConditionGroups)
            {
                table.Asks(restored[group], group, asked[group]).Asks(kept[group], group, keptAsking[group]);
                QuestSeed.Seed(f.Pmc, restored[group], QuestStatusEnum.Started, 1, 2);
            }
        });
        var p = rig.Pmc;
        p.CompletableItems = new();
        var shot = rig.F.Load(rig.Capture());
        foreach (var group in StoryTable.ConditionGroups)
        {
            QuestSeed.Move(p, restored[group], QuestStatusEnum.Fail);
            QuestSeed.Seed(p, kept[group], QuestStatusEnum.Success, 50, 60);
            p.CompletableItems![asked[group]] = true;
            p.CompletableItems[keptAsking[group]] = true;
        }
        await rig.Restore(shot);
        check(StoryTable.ConditionGroups.All(g => QuestSeed.At(p, restored[g], QuestStatusEnum.Started, 1, 2)),
            "quests asking for a note in any condition group are restored");
        foreach (var group in StoryTable.ConditionGroups)
            check(!p.CompletableItems!.ContainsKey(asked[group]) && p.CompletableItems[keptAsking[group]],
                $"a note asked for in the {group} conditions follows its quest, and stays with a kept quest");
    }

    private static async Task EveryRewardStateIsFollowed(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var consumer = new MongoId();
        var kept = StoryTable.RewardStates.ToDictionary(s => s, _ => new MongoId());
        var reverted = StoryTable.RewardStates.ToDictionary(s => s, _ => new MongoId());
        var protectedNote = StoryTable.RewardStates.ToDictionary(s => s, _ => new MongoId());
        var rolledBack = StoryTable.RewardStates.ToDictionary(s => s, _ => new MongoId());
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            foreach (var state in StoryTable.RewardStates)
            {
                table.RewardsItem(kept[state], state, protectedNote[state]).RewardsItem(reverted[state], state, rolledBack[state])
                    .Asks(consumer, StoryTable.AvailableForFinish, protectedNote[state])
                    .Asks(consumer, StoryTable.AvailableForFinish, rolledBack[state]);
                QuestSeed.Seed(f.Pmc, reverted[state], QuestStatusEnum.Started, 1, 2);
            }
            QuestSeed.Seed(f.Pmc, consumer, QuestStatusEnum.Started, 3, 4);
        });
        var p = rig.Pmc;
        p.CompletableItems = new();
        var shot = rig.F.Load(rig.Capture());
        foreach (var state in StoryTable.RewardStates)
        {
            QuestSeed.Move(p, reverted[state], QuestStatusEnum.Fail);
            QuestSeed.Seed(p, kept[state], QuestStatusEnum.Success, 50, 60);
            p.CompletableItems![protectedNote[state]] = true;
            p.CompletableItems[rolledBack[state]] = true;
        }
        await rig.Restore(shot);
        check(QuestSeed.At(p, consumer, QuestStatusEnum.Started, 3, 4) &&
              StoryTable.RewardStates.All(s => QuestSeed.At(p, kept[s], QuestStatusEnum.Success, 50, 60)) &&
              p.CompletableItems!.Count == StoryTable.RewardStates.Length,
            "quests handing out a note in any reward state are kept or restored like their status says");
        foreach (var state in StoryTable.RewardStates)
            check(p.CompletableItems![protectedNote[state]] && !p.CompletableItems.ContainsKey(rolledBack[state]),
                $"a note handed out as a {state} reward stays read with a kept quest and leaves with a restored quest");
    }

    private static async Task FailedSaveUndoesStoryState(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var quest = new MongoId();
        var item = new MongoId();
        var note = new MongoId();
        var objective = new MongoId();
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            table.Asks(quest, StoryTable.AvailableForFinish, item).Note(quest, StoryTable.Success, note);
            QuestSeed.Seed(f.Pmc, quest, QuestStatusEnum.Started, 1, 2);
        });
        var p = rig.Pmc;
        p.CompletableItems = new();
        p.QuestNotes = new();
        p.ReadQuestData = [];
        var shot = rig.F.Load(rig.Capture());
        QuestSeed.Move(p, quest, QuestStatusEnum.Fail);
        p.CompletableItems![item] = true;
        p.QuestNotes![note] = true;
        p.ReadQuestData = [objective];
        var compendium = p.CompletableItems;
        var notes = p.QuestNotes;
        var objectives = p.ReadQuestData;
        var quests = p.Quests;
        var counters = p.TaskConditionCounters;
        var variables = p.Variables;
        var before = json.Serialize(rig.F.Profile);
        try
        {
            await shot.Plan(rig.F.Profile, [Options.Quests], id => rig.F.Table.Items.ContainsKey(id), false,
                    id => rig.Templates.Quests.ContainsKey(id), id => rig.F.Table.Items.GetValueOrDefault(id), rig.Story)
                .Commit(() => throw new IOException("test"));
            throw new Exception("expected rollback");
        }
        catch (IOException)
        {
            check(ReferenceEquals(p.CompletableItems, compendium) && ReferenceEquals(p.QuestNotes, notes) &&
                  ReferenceEquals(p.ReadQuestData, objectives) && ReferenceEquals(p.Quests, quests) &&
                  ReferenceEquals(p.TaskConditionCounters, counters) && ReferenceEquals(p.Variables, variables),
                "a failed save puts the story state, quests, counters and variables back as the same objects");
        }
        check(before == json.Serialize(rig.F.Profile) && p.CompletableItems!.Count == 1 && p.CompletableItems[item] &&
              p.QuestNotes![note] && p.ReadQuestData!.SequenceEqual([objective]) &&
              QuestSeed.Moved(p, quest, QuestStatusEnum.Fail, 1, 2),
            "a failed save leaves the profile exactly as it was before the restore");
    }

    private static async Task ServiceRestoresStoryState(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        var previous = Directory.GetCurrentDirectory();
        try
        {
            using var env = TestEnv.Create(json, runtime);
            var s = env.AddSession(standard);
            var auto = new MongoId();
            var other = new MongoId();
            var note = new MongoId();
            var story = new StoryTable();
            story.Asks(auto, StoryTable.AutoStart, note).Template(other);
            env.Table.Quests![auto] = story.Template(auto);
            env.Table.Quests[other] = story.Template(other);
            QuestSeed.Seed(s.Pmc, other, QuestStatusEnum.Started, 1, 2);
            s.Pmc.CompletableItems = null;
            s.Pmc.QuestNotes = null;
            s.Pmc.ReadQuestData = null;
            var sync = await s.Sync([Options.Quests], false);
            var start = await s.Start("Pmc", "start-out");
            var captured = s.ReadSnapshot();
            check(Code(sync) == "ok" && start == "start-out" && captured != null &&
                  captured.Saved.ToHashSet().SetEquals([Options.Quests]) &&
                  captured.Tasks is { CompletableItems: { Count: 0 }, QuestNotes: { Count: 0 }, ReadQuestData: { Count: 0 } },
                "a snapshot saved by the service holds empty story collections for a profile without story state");
            QuestSeed.Move(s.Pmc, other, QuestStatusEnum.Fail);
            QuestSeed.Seed(s.Pmc, auto, QuestStatusEnum.Started, 50, 60);
            s.Pmc.CompletableItems = new() { [note] = true };
            s.Pmc.QuestNotes = new() { [note] = true };
            s.Pmc.ReadQuestData = [note];
            await s.End();
            var reply = await s.Restore([Options.Quests]);
            check(Code(reply) == "ok" && QuestSeed.At(s.Pmc, other, QuestStatusEnum.Started, 1, 2) &&
                  s.Pmc.Quests!.All(q => q.QId != auto) && s.Pmc.CompletableItems!.Count == 0,
                "the service restores the quest row with the compendium, as the quest templates say");
            check(s.Pmc.QuestNotes!.Count == 1 && s.Pmc.ReadQuestData!.Count == 0,
                "the service leaves a story note no quest names alone and replaces the read objectives");
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    private static string? Code(string reply) => JsonNode.Parse(reply)?["Code"]?.GetValue<string>();
}
