using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using Path = System.IO.Path;

namespace RegretPill.Tests;

// Two endings reached through a quest and one whose conditions name no quest. The first ending
// quest has a chapter, a second chapter belongs to the second ending quest, and a hidden quest
// also lists the first ending quest as a step without rewarding anything.
internal sealed record EndingStory
{
    public MongoId EndingA { get; } = new();
    public MongoId EndingB { get; } = new();
    public MongoId EndingWithoutQuest { get; } = new();
    public MongoId End1 { get; } = new();
    public MongoId End2 { get; } = new();
    public MongoId Chapter { get; } = new();
    public MongoId ChapterOfEnd2 { get; } = new();
    public MongoId Hidden { get; } = new();
    public MongoId OtherStep { get; } = new();
    public MongoId RewardAchievement { get; } = new();
    public MongoId StartedAchievement { get; } = new();
    public MongoId TerminalAchievement { get; } = new();
    public MongoId OtherMapAchievement { get; } = new();
    public MongoId StoryItem { get; } = new();

    public string A => EndingA.ToString();
    public string B => EndingB.ToString();

    // Every quest the story names, ending quests, their chapters and the quest naming an ending
    // quest in a condition that does not make it a chapter.
    public MongoId[] Quests() => [End1, End2, Chapter, ChapterOfEnd2, Hidden, OtherStep];
}

// The quests besides the ending ones: one finishes after capture, one fails after capture.
internal sealed record Cast(MongoId Regular, MongoId Changed);

internal static class EndingCast
{
    public static void Build(StoryTable table, EndingStory s)
    {
        table.Ending(s.EndingA, s.End1).Ending(s.EndingB, s.End2).EndingWithoutQuest(s.EndingWithoutQuest);
        table.Chapter(s.Chapter, s.End1).Chapter(s.ChapterOfEnd2, s.End2).Chapter(s.Hidden, s.End1).Hidden(s.Hidden);
        table.Template(s.End2);
        table.Template(s.OtherStep);
        table.RewardsAchievement(s.End1, StoryTable.Success, s.RewardAchievement);
        table.RewardsAchievement(s.End1, StoryTable.Started, s.StartedAchievement);
        table.Step(s.OtherStep, StoryTable.Started, s.End1);
    }

    // Map rules: the ending map and its list view take a story item away and save achievements,
    // another map saves achievements but takes nothing, a third map has rules that do neither.
    public static LocationTable MapRulesOf(EndingStory s) => MapRules.Locations(
        ("terminal", [s.StoryItem.ToString()], [s.TerminalAchievement.ToString()]),
        ("terminal_ui", [s.StoryItem.ToString()], [s.TerminalAchievement.ToString()]),
        ("labyrinth", [], [s.OtherMapAchievement.ToString()]),
        ("shoreline", [], []));

    // The profile before the raid: on the way to the first ending, no ending reached yet. The first
    // ending quest can already be finished, as when the player was in the ending raid before.
    public static void Seed(PmcData p, EndingStory s, Cast cast, QuestStatusEnum firstEnding = QuestStatusEnum.Started)
    {
        QuestSeed.Seed(p, cast.Regular, QuestStatusEnum.Started, 1, 2);
        QuestSeed.Seed(p, cast.Changed, QuestStatusEnum.Started, 3, 4);
        QuestSeed.Seed(p, s.End1, firstEnding, 5, 6);
        QuestSeed.Seed(p, s.End2, QuestStatusEnum.Started, 7, 8);
        QuestSeed.Seed(p, s.Chapter, QuestStatusEnum.Started, 9, 10);
        p.Ending = new ProfileEnding { Available = new() { ["regular"] = [s.A, s.B] } };
    }

    // The raid reaches the first ending: its quest and chapter are finished, so is the hidden
    // quest of that chapter; another quest is finished and another one fails.
    public static void Reach(PmcData p, EndingStory s, Cast cast)
    {
        QuestSeed.Move(p, cast.Regular, QuestStatusEnum.Success);
        QuestSeed.Move(p, cast.Changed, QuestStatusEnum.Fail);
        QuestSeed.Move(p, s.End1, QuestStatusEnum.Success);
        QuestSeed.Move(p, s.End2, QuestStatusEnum.Fail);
        QuestSeed.Move(p, s.Chapter, QuestStatusEnum.Success);
        QuestSeed.Seed(p, s.Hidden, QuestStatusEnum.Success, 50, 60);
        p.Ending = (p.Ending ?? new ProfileEnding()) with { Current = s.A, Display = s.A, Achieved = [s.A] };
    }

    // The same templates for a service: the endings on its table, every quest template registered,
    // those of the cast's other quests included.
    public static void Register(TestEnv env, EndingStory s, Cast cast)
    {
        var table = new StoryTable();
        Build(table, s);
        table.Template(cast.Regular);
        table.Template(cast.Changed);
        var built = table.Build();
        env.Table = env.Table with { Endings = built.Endings };
        foreach (var (id, quest) in built.Quests) env.Table.Quests![id] = quest;
    }

    // The ending map as its own file describes it in the current game data.
    public static Location RealEndingMap(JsonUtil json, string runtime)
    {
        var location = Activator.CreateInstance<Location>();
        location.Base = json.Deserialize<LocationBase>(File.ReadAllText(
            Path.Combine(runtime, "SPT_Data", "database", "locations", "terminal", "base.json")))!;
        return location;
    }

    public static bool Lists(Dictionary<MongoId, HashSet<MongoId>> index, MongoId key, params MongoId[] quests) =>
        index.TryGetValue(key, out var set) && set.SetEquals(quests);
}

// The settings as the client sends them and as they stand in the local config file.
internal static class SettingsText
{
    // Null leaves a switch out of the request, as a client that does not know it would.
    public static string SyncBody(JsonUtil json, IEnumerable<string> enabled, bool? saveOnTransit,
        bool? restoreCompletedQuests, bool? restoreEnding)
    {
        var on = enabled.ToHashSet();
        return json.Serialize(new
        {
            Capture = Options.All.ToDictionary(k => k, k => on.Contains(k)),
            SaveOnTransit = saveOnTransit,
            RestoreCompletedQuests = restoreCompletedQuests,
            RestoreEnding = restoreEnding
        })!;
    }

    public static string Config(IEnumerable<string> captureOn, IEnumerable<string> restoreOn, bool? saveOnTransit,
        bool? restoreCompletedQuests, params string[] endingLines)
    {
        var capture = captureOn.ToHashSet();
        var restore = restoreOn.ToHashSet();
        string Section(string name, HashSet<string> on) => "[" + name + "]\n" +
            string.Join("\n", Options.All.Select(k => k + " = " + (on.Contains(k) ? "true" : "false"))) + "\n";
        var general = "[General]\nLanguage = English\n";
        if (saveOnTransit is { } transit) general += Options.SaveOnTransit + " = " + (transit ? "true" : "false") + "\n";
        if (restoreCompletedQuests is { } completed)
            general += Options.RestoreCompletedQuests + " = " + (completed ? "true" : "false") + "\n";
        foreach (var line in endingLines) general += line + "\n";
        return general + Section("Capture", capture) + Section("Restore", restore);
    }

    public static string? Code(string reply) => JsonNode.Parse(reply)?["Code"]?.GetValue<string>();
}
