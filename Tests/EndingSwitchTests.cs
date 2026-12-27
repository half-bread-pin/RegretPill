using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Path = System.IO.Path;
using static RegretPill.Tests.SnapshotJson;

namespace RegretPill.Tests;

// The ending switch on the quest plan: with it off the ending quests stay as they are; with it
// on they go back with the ending, and for the raid the ending is played in the story state and
// the ending achievements go back as a whole.
internal static class EndingSwitchTests
{
    private enum EndingsPresence { Defined, None, NotLoaded }

    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        await StoryOfTheCurrentGameData(json, runtime, check);
        await StoryReadFromTemplates(json, check);
        await SwitchOffKeepsEndingQuests(json, standard, check);
        await SwitchOnPutsTheEndingBack(json, standard, check);
        await EndingNotTakenBackStays(json, standard, check);
        await SwitchOnWithoutCapturedEnding(json, standard, check);
        await EndingRaidRestoresWhole(json, standard, check);
        await FailedSaveKeepsEndingAndAchievements(json, standard, check);
        await MarkedSnapshotNeedsTheSwitch(json, standard, check);
        await TemplatesWithoutEndingData(json, standard, check);
        await SnapshotJsonShape(json, standard, check);
    }

    private sealed record Scenario(StoryRig Rig, EndingStory Story, Cast Cast, Snapshot Shot);

    // The profile before the raid and the snapshot of it.
    private static Scenario BeforeRaid(JsonUtil json, JsonNode standard, Action<StoryTable, ModdedFixture>? extra = null,
        bool withMapRules = false, EndingsPresence endings = EndingsPresence.Defined,
        QuestStatusEnum firstEnding = QuestStatusEnum.Started)
    {
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            if (endings == EndingsPresence.Defined) EndingCast.Build(table, story);
            else
            {
                foreach (var id in story.Quests()) table.Template(id);
                table.WithoutEndings = endings == EndingsPresence.NotLoaded;
            }
            table.Template(cast.Regular);
            table.Template(cast.Changed);
            EndingCast.Seed(f.Pmc, story, cast, firstEnding);
            extra?.Invoke(table, f);
        }, withMapRules ? EndingCast.MapRulesOf(story) : null);
        return new Scenario(rig, story, cast, rig.F.Load(rig.Capture()));
    }

    // The story read from the templates and the map rules of the current game data, compared with
    // what the raw files say. The raw files are read, nothing of the server is started.
    private static async Task StoryOfTheCurrentGameData(JsonUtil json, string runtime, Action<bool, string> check)
    {
        var templates = Path.Combine(runtime, "SPT_Data", "database", "templates");
        string Read(string file) => File.ReadAllText(Path.Combine(templates, file));
        var quests = json.Deserialize<Dictionary<MongoId, Quest>>(Read("quests.json"))!;
        var endings = json.Deserialize<EndingsResponse>(Read("endings.json"))!;
        var terminal = Activator.CreateInstance<Location>();
        terminal.Base = EndingCast.RealEndingMap(json, runtime).Base;
        var story = StoryTemplates.Read(Activator.CreateInstance<TemplateTable>() with
            {
                Items = new Dictionary<MongoId, TemplateItem>(), Quests = quests, Endings = endings
            }, Activator.CreateInstance<LocationTable>() with { Terminal = terminal });

        static IEnumerable<string> Targets(JsonNode? target) => target switch
        {
            JsonArray array => array.Select(x => x!.GetValue<string>()),
            null => [],
            _ => [target.GetValue<string>()]
        };
        static void Index(Dictionary<string, HashSet<string>> index, string key, string quest)
        {
            if (!index.TryGetValue(key, out var set)) index[key] = set = [];
            set.Add(quest);
        }
        var asked = new Dictionary<string, HashSet<string>>();
        var added = new Dictionary<string, HashSet<string>>();
        var granted = new Dictionary<string, HashSet<string>>();
        var successAchievements = new Dictionary<string, HashSet<string>>();
        foreach (var (quest, node) in JsonNode.Parse(Read("quests.json"))!.AsObject())
        {
            foreach (var group in node!["conditions"]!.AsObject())
                foreach (var condition in group.Value!.AsArray())
                {
                    if (condition!["conditionType"]!.GetValue<string>() != "CompletableItem") continue;
                    foreach (var target in Targets(condition["target"])) Index(asked, target, quest);
                }
            if (node["notes"] is JsonObject notes)
                foreach (var note in notes)
                    if (note.Value is { } value) Index(added, value.GetValue<string>(), quest);
            if (node["rewards"] is not JsonObject rewards) continue;
            foreach (var (state, list) in rewards)
                foreach (var reward in list!.AsArray())
                {
                    var type = reward!["type"]?.GetValue<string>();
                    if (type == "Item")
                        foreach (var item in reward["items"]?.AsArray() ?? [])
                            Index(granted, item!["_tpl"]!.GetValue<string>(), quest);
                    else if (type == "Achievement" && state == StoryTable.Success && reward["target"] is { } target)
                        Index(successAchievements, quest, target.GetValue<string>());
                }
        }
        static bool Same(Dictionary<MongoId, HashSet<MongoId>> actual, Dictionary<string, HashSet<string>> expected) =>
            actual.Count == expected.Count && expected.All(kv =>
                actual.TryGetValue(new MongoId(kv.Key), out var set) &&
                set.SetEquals(kv.Value.Select(x => new MongoId(x))));
        check(Same(story.ItemQuests, asked) && Same(story.NoteQuests, added),
            "every note a quest condition asks for and every story note a quest adds is indexed with its quests, from the current game data");
        check(Same(story.RewardQuests, granted.Where(kv => asked.ContainsKey(kv.Key)).ToDictionary()),
            "every asked-for note a quest hands out in any reward state is indexed with the quests handing it out, from the current game data");

        var endingQuests = new HashSet<string>();
        foreach (var element in JsonNode.Parse(Read("endings.json"))!["elements"]!.AsArray())
            foreach (var condition in element!["conditions"]!.AsArray())
                if (condition!["conditionType"]!.GetValue<string>() == "Quest")
                    foreach (var target in Targets(condition["target"])) endingQuests.Add(target);
        var chapters = new Dictionary<string, HashSet<string>>();
        foreach (var (quest, node) in JsonNode.Parse(Read("quests.json"))!.AsObject())
            foreach (var condition in node!["conditions"]!["AvailableForFinish"]!.AsArray())
            {
                if (condition!["conditionType"]!.GetValue<string>() != "Quest") continue;
                foreach (var target in Targets(condition["target"]))
                    if (endingQuests.Contains(target)) Index(chapters, quest, target);
            }
        check(endingQuests.Count == 4 && story.EndingQuests.SetEquals(endingQuests.Select(x => new MongoId(x))),
            "the ending quests of the current game data are the four quests its endings name");
        check(Same(story.EndingChapters, chapters) && chapters.ContainsKey("68da33fe00868edcb6025ac4") &&
              chapters["68da33fe00868edcb6025ac4"].Count == 4,
            "the quests that list an ending quest as a finish step are its chapters, the chapter of the endings with all four");

        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(runtime, "SPT_Data", "database", "locations",
            "terminal", "base.json")))!["ProfileProgressOptions"]!["saveAchievementList"]!.AsArray()
            .Select(x => x!["achievementId"]!.GetValue<string>()).ToHashSet();
        var fromQuests = new HashSet<string>();
        foreach (var quest in endingQuests)
            if (successAchievements.TryGetValue(quest, out var set)) fromQuests.UnionWith(set);
        var achievements = new HashSet<string>(saved);
        achievements.UnionWith(fromQuests);
        check(saved.Count == 8 && story.EndingAchievements.SetEquals(achievements.Select(x => new MongoId(x))),
            "the ending achievements of the current game data are the eight the ending map saves together with those the ending quests award on success");
        check(fromQuests.Count == 4 && saved.IsSupersetOf(fromQuests) &&
              StoryTemplates.Read(Activator.CreateInstance<TemplateTable>() with
                      { Items = new Dictionary<MongoId, TemplateItem>(), Quests = quests, Endings = endings }, null)
                  .EndingAchievements.SetEquals(fromQuests.Select(x => new MongoId(x))),
            "without the map rules the ending achievements are only those the ending quests award on success, and the ending map saves those too");
        await Task.CompletedTask;
    }

    private static async Task StoryReadFromTemplates(JsonUtil json, Action<bool, string> check)
    {
        var table = new StoryTable();
        var s = new EndingStory();
        EndingCast.Build(table, s);
        var item = new MongoId();
        var rewardNote = new MongoId();
        var loose = new MongoId();
        var consumer = new MongoId();
        var note = new MongoId();
        table.Asks(s.End1, StoryTable.AvailableForFinish, item).Asks(consumer, StoryTable.AvailableForFinish, rewardNote)
            .RewardsItem(s.End1, StoryTable.Success, rewardNote).RewardsItem(s.End1, StoryTable.Success, loose)
            .Note(s.End1, StoryTable.Started, note);
        var templates = table.Build();
        var story = StoryTemplates.Read(templates, null);
        check(story.EndingQuests.SetEquals([s.End1, s.End2]),
            "the ending quests are the quests the endings' Quest conditions name");
        check(story.EndingChapters.Count == 3 && EndingCast.Lists(story.EndingChapters, s.Chapter, s.End1) &&
              EndingCast.Lists(story.EndingChapters, s.ChapterOfEnd2, s.End2) &&
              EndingCast.Lists(story.EndingChapters, s.Hidden, s.End1),
            "a quest listing an ending quest as a finish step is a chapter of that ending quest, hidden or not");
        check(story.EndingAchievements.SetEquals([s.RewardAchievement]),
            "without map data the ending achievements are those the ending quests award on success");
        var withMaps = StoryTemplates.Read(templates, EndingCast.MapRulesOf(s));
        check(withMaps.EndingAchievements.SetEquals([s.RewardAchievement, s.TerminalAchievement, s.OtherMapAchievement]),
            "the ending achievements include what every map's rules save, not only the ending map's");
        check(EndingCast.Lists(story.ItemQuests, item, s.End1) &&
              EndingCast.Lists(story.ItemQuests, rewardNote, consumer) &&
              EndingCast.Lists(story.RewardQuests, rewardNote, s.End1) && !story.RewardQuests.ContainsKey(loose) &&
              EndingCast.Lists(story.NoteQuests, note, s.End1),
            "notes are indexed by the quests asking for them, handing them out or adding them to the log");

        var none = new StoryTable();
        none.Template(s.End1);
        check(StoryTemplates.Read(none.Build(), null).EndingQuests.Count == 0,
            "templates holding no endings know no ending quest");
        none.WithoutEndings = true;
        check(StoryTemplates.Read(none.Build(), null)
                  is { EndingQuests.Count: 0, EndingChapters.Count: 0, EndingAchievements.Count: 0 },
            "a template table without the endings loaded reads as knowing no ending");
    }

    private static async Task SwitchOffKeepsEndingQuests(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        foreach (var restoreCompleted in new[] { false, true })
        {
            var d = BeforeRaid(json, standard);
            var (p, s, cast) = (d.Rig.Pmc, d.Story, d.Cast);
            EndingCast.Reach(p, s, cast);
            var ending = p.Ending;
            await d.Rig.Restore(d.Shot, restoreCompletedQuests: restoreCompleted, restoreEnding: false);
            string mode = restoreCompleted ? "completed quests restored" : "completed quests kept";
            check(QuestSeed.Moved(p, s.End1, QuestStatusEnum.Success, 5, 6) &&
                  QuestSeed.Moved(p, s.End2, QuestStatusEnum.Fail, 7, 8),
                $"switch off, {mode}: ending quests keep their status, counters and variables");
            check(QuestSeed.Moved(p, s.Chapter, QuestStatusEnum.Success, 9, 10) &&
                  QuestSeed.At(p, s.Hidden, QuestStatusEnum.Success, 50, 60),
                $"switch off, {mode}: the chapter of a finished ending quest stays finished, and so does its hidden quest without rewards");
            check(QuestSeed.At(p, cast.Changed, QuestStatusEnum.Started, 3, 4) &&
                  (restoreCompleted ? QuestSeed.At(p, cast.Regular, QuestStatusEnum.Started, 1, 2)
                      : QuestSeed.Moved(p, cast.Regular, QuestStatusEnum.Success, 1, 2)),
                $"switch off, {mode}: the other quests restore as the completed-quest switch says");
            check(ReferenceEquals(p.Ending, ending) && p.Ending is { Current: var current, Achieved.Count: 1 } &&
                  current == s.A,
                $"switch off, {mode}: the ending reached stays");
        }
    }

    private static async Task SwitchOnPutsTheEndingBack(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var tutorialNote = new MongoId();
        var unfound = new MongoId();
        var d = BeforeRaid(json, standard, (_, f) => f.Pmc.CompletableItems = new() { [unfound] = false });
        var (p, s, cast) = (d.Rig.Pmc, d.Story, d.Cast);
        EndingCast.Reach(p, s, cast);
        p.CompletableItems = new() { [tutorialNote] = true };
        var achievements = p.Achievements = new() { [s.RewardAchievement] = 500 };
        await d.Rig.Restore(d.Shot, restoreCompletedQuests: true, restoreEnding: true);
        check(QuestSeed.At(p, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
              QuestSeed.At(p, cast.Changed, QuestStatusEnum.Started, 3, 4),
            "switch on: the other quests restore, the ones finished after capture included");
        check(QuestSeed.At(p, s.End1, QuestStatusEnum.Started, 5, 6) &&
              QuestSeed.At(p, s.End2, QuestStatusEnum.Started, 7, 8) &&
              QuestSeed.At(p, s.Chapter, QuestStatusEnum.Started, 9, 10) && p.Quests!.All(q => q.QId != s.Hidden) &&
              !p.TaskConditionCounters!.ContainsKey(s.Hidden) && !p.Variables!.ContainsKey(s.Hidden),
            "switch on: ending quests and their chapter go back to the captured state, a quest absent at capture is removed");
        check(p.Ending is { Current: null, Display: null, Achieved: { Count: 0 } } && p.Ending.Available is { Count: 1 } &&
              ReferenceEquals(p.Achievements, achievements) && p.Achievements[s.RewardAchievement] == 500,
            "switch on: the ending set back is taken back with its quest, the endings open to the character and the achievements stay");
        check(p.CompletableItems!.Count == 1 && p.CompletableItems[tutorialNote],
            "switch on without the marker: the compendium follows the protection rules and is not restored whole");
    }

    private static async Task EndingNotTakenBackStays(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var open = BeforeRaid(json, standard);
        var (p, s, _) = (open.Rig.Pmc, open.Story, open.Cast);
        QuestSeed.Move(p, s.End1, QuestStatusEnum.AvailableForFinish);
        var otherEnding = p.Ending = new ProfileEnding { Current = s.B, Display = s.B, Achieved = [s.B] };
        await open.Rig.Restore(open.Shot, restoreCompletedQuests: true, restoreEnding: true);
        check(QuestSeed.At(p, s.End1, QuestStatusEnum.Started, 5, 6) && ReferenceEquals(p.Ending, otherEnding),
            "switch on: an ending quest that was not finished restores like any quest and leaves the ending alone");

        var done = BeforeRaid(json, standard, firstEnding: QuestStatusEnum.Success);
        var (q, doneStory, _) = (done.Rig.Pmc, done.Story, done.Cast);
        q.TaskConditionCounters![doneStory.End1].Value = 9;
        q.Variables![doneStory.End1] = 9;
        var reached = q.Ending = new ProfileEnding
            { Current = doneStory.A, Display = doneStory.A, Achieved = [doneStory.A, doneStory.B] };
        await done.Rig.Restore(done.Shot, restoreCompletedQuests: true, restoreEnding: true);
        check(QuestSeed.At(q, doneStory.End1, QuestStatusEnum.Success, 5, 6) && ReferenceEquals(q.Ending, reached),
            "switch on: an ending quest finished at capture stays finished and its ending stays reached");
    }

    private static async Task SwitchOnWithoutCapturedEnding(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var tutorialNote = new MongoId();
        var d = BeforeRaid(json, standard);
        var (p, s, cast) = (d.Rig.Pmc, d.Story, d.Cast);
        var legacy = d.Rig.F.Load(Without(d.Rig.Capture(), "Ending", "EndingAchievements"));
        legacy.EndingRaid = true;
        check(legacy.Tasks!.Ending == null && legacy.Tasks.EndingAchievements == null,
            "a snapshot without the ending loads with it absent");
        EndingCast.Reach(p, s, cast);
        p.CompletableItems = new() { [tutorialNote] = true };
        var achievements = p.Achievements = new() { [s.RewardAchievement] = 500 };
        await d.Rig.Restore(legacy, restoreCompletedQuests: true, restoreEnding: true);
        check(QuestSeed.At(p, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
              QuestSeed.At(p, cast.Changed, QuestStatusEnum.Started, 3, 4),
            "switch on with a snapshot without the ending: the other quests restore as usual");
        check(QuestSeed.Moved(p, s.End1, QuestStatusEnum.Success, 5, 6) &&
              QuestSeed.Moved(p, s.End2, QuestStatusEnum.Fail, 7, 8) &&
              QuestSeed.Moved(p, s.Chapter, QuestStatusEnum.Success, 9, 10) &&
              QuestSeed.At(p, s.Hidden, QuestStatusEnum.Success, 50, 60) &&
              p.Ending is { Current: var current, Achieved.Count: 1 } && current == s.A,
            "switch on with a snapshot without the ending: ending quests keep their state, counters and variables and the ending stays");
        check(p.CompletableItems![tutorialNote] && ReferenceEquals(p.Achievements, achievements),
            "a marked snapshot without the ending restores neither story state nor achievements whole");
    }

    // The profile after the raid the ending was played in, and the snapshot taken before it.
    private sealed record EndingRaid(StoryRig Rig, Snapshot Shot, EndingStory Story, Cast Cast, MongoId Quest,
        MongoId Kept, MongoId Asked, MongoId RewardNote, MongoId KeptAsking, MongoId WasRead, MongoId TutorialNote,
        MongoId UnreadNote, MongoId ReadNote, MongoId QuestNote, MongoId KeptNote, MongoId Objective,
        MongoId OtherAchievement, ProfileEnding Ending, Dictionary<MongoId, long> Achievements,
        Dictionary<MongoId, bool> Encyclopedia);

    private static EndingRaid EndingRaidProfile(JsonUtil json, JsonNode standard)
    {
        var quest = new MongoId();
        var kept = new MongoId();
        var asked = new MongoId();
        var rewardNote = new MongoId();
        var keptAsking = new MongoId();
        var wasRead = new MongoId();
        var tutorialNote = new MongoId();
        var unreadNote = new MongoId();
        var readNote = new MongoId();
        var questNote = new MongoId();
        var keptNote = new MongoId();
        var objective = new MongoId();
        var laterObjective = new MongoId();
        var otherAchievement = new MongoId();
        var encyclopediaEntry = new MongoId();
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        var rig = StoryRig.Create(json, standard, (table, f) =>
        {
            EndingCast.Build(table, story);
            table.Asks(quest, StoryTable.AvailableForFinish, asked).Asks(quest, StoryTable.AvailableForFinish, rewardNote)
                .RewardsItem(quest, StoryTable.Success, rewardNote).Note(quest, StoryTable.Started, questNote)
                .Asks(kept, StoryTable.AvailableForStart, asked).Asks(kept, StoryTable.AvailableForStart, keptAsking)
                .RewardsItem(kept, StoryTable.Success, rewardNote).Note(kept, StoryTable.Started, keptNote);
            table.Template(cast.Regular);
            table.Template(cast.Changed);
            EndingCast.Seed(f.Pmc, story, cast);
            QuestSeed.Seed(f.Pmc, quest, QuestStatusEnum.Started, 11, 12);
            var p = f.Pmc;
            p.CompletableItems = new() { [asked] = false, [wasRead] = true };
            p.QuestNotes = new() { [unreadNote] = false, [readNote] = true };
            p.ReadQuestData = [objective];
            p.Achievements = new()
                { [story.RewardAchievement] = 100, [story.OtherMapAchievement] = 300, [otherAchievement] = 800 };
            p.Encyclopedia = new() { [encyclopediaEntry] = true };
        }, EndingCast.MapRulesOf(story));
        var pmc = rig.Pmc;
        var shot = rig.F.Load(rig.Capture());
        shot.EndingRaid = true;
        EndingCast.Reach(pmc, story, cast);
        QuestSeed.Move(pmc, quest, QuestStatusEnum.Fail);
        QuestSeed.Seed(pmc, kept, QuestStatusEnum.Success, 50, 60);
        pmc.CompletableItems = new() { [asked] = true, [rewardNote] = true, [keptAsking] = true, [tutorialNote] = true };
        pmc.QuestNotes = new() { [unreadNote] = true, [questNote] = true, [keptNote] = true };
        pmc.ReadQuestData = [laterObjective];
        pmc.Achievements = new()
            { [story.RewardAchievement] = 500, [story.TerminalAchievement] = 600, [otherAchievement] = 800 };
        return new EndingRaid(rig, shot, story, cast, quest, kept, asked, rewardNote, keptAsking, wasRead, tutorialNote,
            unreadNote, readNote, questNote, keptNote, objective, otherAchievement, pmc.Ending!, pmc.Achievements!,
            pmc.Encyclopedia!);
    }

    private static async Task EndingRaidRestoresWhole(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var d = EndingRaidProfile(json, standard);
        var p = d.Rig.Pmc;
        var s = d.Story;
        var rest = d.Rig.Rest();
        await d.Rig.Restore(d.Shot, restoreCompletedQuests: true, restoreEnding: true);
        check(p.CompletableItems!.Count == 2 && !p.CompletableItems[d.Asked] && p.CompletableItems[d.WasRead],
            "ending raid, switch on: the compendium is the captured one as a whole, notes a kept quest asks for or hands out included");
        check(p.QuestNotes!.Count == 2 && !p.QuestNotes[d.UnreadNote] && p.QuestNotes[d.ReadNote],
            "ending raid, switch on: the story note markers are the captured ones as a whole");
        check(p.ReadQuestData!.SequenceEqual([d.Objective]),
            "ending raid, switch on: the read objectives are the captured list");
        check(p.Achievements!.Count == 3 && p.Achievements[s.RewardAchievement] == 100 &&
              p.Achievements[s.OtherMapAchievement] == 300 && p.Achievements[d.OtherAchievement] == 800 &&
              !p.Achievements.ContainsKey(s.TerminalAchievement),
            "ending raid, switch on: ending achievements return to the captured ones, newly earned removed and missing ones back at their captured time");
        check(ReferenceEquals(p.Encyclopedia, d.Encyclopedia) && p.Encyclopedia!.Count == 1 && d.Rig.Rest() == rest,
            "ending raid, switch on: the item encyclopedia, health, skills and inventory are not touched");
        check(p.Ending is { Current: null, Display: null, Achieved: { Count: 0 } } &&
              QuestSeed.At(p, s.End1, QuestStatusEnum.Started, 5, 6) &&
              QuestSeed.At(p, d.Quest, QuestStatusEnum.Started, 11, 12) && p.Quests!.All(q => q.QId != d.Kept),
            "ending raid, switch on: the ending, its quest and the story quest go back and the quest finished later is removed");
    }

    // The restore of the ending raid with a save that fails: the ending set back and the achievements
    // returned must go back to what they were, as the same objects with the same values.
    private static async Task FailedSaveKeepsEndingAndAchievements(JsonUtil json, JsonNode standard,
        Action<bool, string> check)
    {
        var d = EndingRaidProfile(json, standard);
        var p = d.Rig.Pmc;
        var s = d.Story;
        var ending = d.Ending;
        var reached = ending.Achieved;
        var available = ending.Available;
        var compendium = p.CompletableItems;
        var notes = p.QuestNotes;
        var before = json.Serialize(d.Rig.F.Profile);
        try
        {
            await d.Shot.Plan(d.Rig.F.Profile, [Options.Quests], id => d.Rig.F.Table.Items.ContainsKey(id), true,
                    id => d.Rig.Templates.Quests.ContainsKey(id), id => d.Rig.F.Table.Items.GetValueOrDefault(id), d.Rig.Story, true)
                .Commit(() => throw new IOException("test"));
            throw new Exception("expected rollback");
        }
        catch (IOException)
        {
            check(ReferenceEquals(p.Ending, ending) && ReferenceEquals(ending.Achieved, reached) &&
                  ReferenceEquals(ending.Available, available) && ReferenceEquals(p.Achievements, d.Achievements) &&
                  ReferenceEquals(p.CompletableItems, compendium) && ReferenceEquals(p.QuestNotes, notes),
                "a failed save puts the ending with its reached list and open endings, the achievements and the story state back as the same objects");
        }
        check(before == json.Serialize(d.Rig.F.Profile),
            "a failed save leaves the profile exactly as it was before the restore");
        check(ending is { Current: var current, Display: var display, Achieved: [var only] } && current == s.A &&
              display == s.A && only == s.A && available is { Count: 1 },
            "after a failed save the ending reached and shown and the list of endings reached are as before");
        check(p.Achievements!.Count == 3 && p.Achievements[s.RewardAchievement] == 500 &&
              p.Achievements[s.TerminalAchievement] == 600 && p.Achievements[d.OtherAchievement] == 800 &&
              !p.Achievements.ContainsKey(s.OtherMapAchievement),
            "after a failed save the achievement table holds the same entries and times, the ending achievement earned in the raid still in it");

        // What the failed attempt had to undo: the same restore, succeeding.
        await d.Rig.Restore(d.Shot, restoreCompletedQuests: true, restoreEnding: true);
        check(!ReferenceEquals(p.Ending, ending) && p.Ending is { Current: null, Achieved.Count: 0 } &&
              !ReferenceEquals(p.Achievements, d.Achievements) && p.Achievements!.Count == 3 &&
              p.Achievements[s.RewardAchievement] == 100 && p.Achievements[s.OtherMapAchievement] == 300 &&
              !p.Achievements.ContainsKey(s.TerminalAchievement),
            "the same restore succeeding afterwards sets the ending back and returns the achievements, which the failed one undid");
    }

    private static async Task MarkedSnapshotNeedsTheSwitch(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        foreach (var restoreCompleted in new[] { false, true })
        {
            var d = EndingRaidProfile(json, standard);
            var p = d.Rig.Pmc;
            await d.Rig.Restore(d.Shot, restoreCompletedQuests: restoreCompleted, restoreEnding: false);
            string mode = restoreCompleted ? "completed quests restored" : "completed quests kept";
            var expected = restoreCompleted
                ? new Dictionary<MongoId, bool> { [d.Asked] = false, [d.TutorialNote] = true }
                : new Dictionary<MongoId, bool>
                    { [d.Asked] = true, [d.RewardNote] = true, [d.KeptAsking] = true, [d.TutorialNote] = true };
            check(p.CompletableItems!.Count == expected.Count &&
                  expected.All(kv => p.CompletableItems.TryGetValue(kv.Key, out var value) && value == kv.Value),
                $"marked snapshot, switch off, {mode}: the compendium follows the protection rules instead of being restored whole");
            check(ReferenceEquals(p.Achievements, d.Achievements) &&
                  p.Achievements![d.Story.TerminalAchievement] == 600 && p.Achievements[d.Story.RewardAchievement] == 500,
                $"marked snapshot, switch off, {mode}: the ending achievements are not touched");
            check(ReferenceEquals(p.Ending, d.Ending) && ReferenceEquals(p.Encyclopedia, d.Encyclopedia) &&
                  p.ReadQuestData!.SequenceEqual([d.Objective]) &&
                  QuestSeed.Moved(p, d.Story.End1, QuestStatusEnum.Success, 5, 6),
                $"marked snapshot, switch off, {mode}: the ending and the item encyclopedia stay, read objectives are replaced");
        }
    }

    private static async Task TemplatesWithoutEndingData(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        foreach (var endings in new[] { EndingsPresence.None, EndingsPresence.NotLoaded })
        {
            var d = BeforeRaid(json, standard, endings: endings);
            var (p, s, cast) = (d.Rig.Pmc, d.Story, d.Cast);
            EndingCast.Reach(p, s, cast);
            var ending = p.Ending;
            await d.Rig.Restore(d.Shot, restoreCompletedQuests: true, restoreEnding: true);
            string shape = endings == EndingsPresence.None ? "without endings" : "with no endings loaded";
            check(QuestSeed.At(p, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
                  QuestSeed.At(p, cast.Changed, QuestStatusEnum.Started, 3, 4) &&
                  QuestSeed.At(p, s.End1, QuestStatusEnum.Started, 5, 6) &&
                  QuestSeed.At(p, s.End2, QuestStatusEnum.Started, 7, 8) &&
                  QuestSeed.At(p, s.Chapter, QuestStatusEnum.Started, 9, 10) &&
                  p.Quests!.All(q => q.QId != s.Hidden) && !p.TaskConditionCounters!.ContainsKey(s.Hidden),
                $"switch on, templates {shape}: every quest restores as an ordinary quest and the restore succeeds");
            check(ReferenceEquals(p.Ending, ending),
                $"switch on, templates {shape}: no quest is an ending quest, so no ending is taken back");
        }
    }

    private static async Task SnapshotJsonShape(JsonUtil json, JsonNode standard, Action<bool, string> check)
    {
        var d = BeforeRaid(json, standard, withMapRules: true);
        var p = d.Rig.Pmc;
        var s = d.Story;
        var other = new MongoId();
        p.Ending = new ProfileEnding { Current = s.A, Display = s.B, Achieved = [s.A] };
        p.Achievements = new() { [s.RewardAchievement] = 100, [s.TerminalAchievement] = 300, [other] = 800 };
        var text = d.Rig.Capture();
        var root = JsonNode.Parse(text)!.AsObject();
        var tasks = Member(root, "Tasks")!.AsObject();
        check(root["Format"]!.GetValue<int>() == 1 && root["EndingRaid"]!.GetValue<bool>() == false &&
              Member(tasks, "Ending") != null && Member(tasks, "EndingAchievements") != null,
            "snapshot JSON stores the ending-raid marker, the ending and the ending achievements and keeps format 1");
        var shot = d.Rig.F.Load(text);
        check(shot.EndingRaid == false &&
              shot.Tasks!.Ending is { Current: var current, Display: var display, Achieved.Count: 1 } &&
              current == s.A && display == s.B && shot.Tasks.Ending.Achieved![0] == s.A &&
              shot.Tasks.EndingAchievements!.Count == 2 && shot.Tasks.EndingAchievements[s.RewardAchievement] == 100 &&
              shot.Tasks.EndingAchievements[s.TerminalAchievement] == 300,
            "the ending reached and shown and the ending achievements with their times read back from the snapshot JSON");
        await Task.CompletedTask;
    }
}
