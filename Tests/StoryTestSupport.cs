using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Quests;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Json;
using Options = RegretPill.Options;

namespace RegretPill.Tests;

// Quest templates carrying story state, ending definitions and the per-map progress rules.
internal sealed class StoryTable
{
    public const string Started = "Started", AvailableForStart = "AvailableForStart",
        AvailableForFinish = "AvailableForFinish", Success = "Success", Fail = "Fail", AutoStart = "AutoStart",
        FailRandomized = "FailRandomized";

    public static readonly string[] ConditionGroups = [Started, AvailableForStart, AvailableForFinish, Success, Fail, AutoStart];
    public static readonly string[] RewardStates = [Started, Success, Fail, FailRandomized];

    // The current templates hold no endings at all, as when the endings file is missing.
    public bool WithoutEndings { get; set; }

    private readonly Dictionary<MongoId, Quest> quests = [];
    private readonly List<EndingElement> endings = [];
    private TraderDialogs? dialogue;

    public Quest Template(MongoId id)
    {
        if (!quests.TryGetValue(id, out var quest)) quests[id] = quest = ModdedFixture.QuestTemplate(id);
        return quest;
    }

    public StoryTable Asks(MongoId questId, string group, MongoId item)
    {
        List<QuestCondition> conditions = group switch
        {
            Started => Template(questId).Conditions.Started ??= [],
            AvailableForStart => Template(questId).Conditions.AvailableForStart,
            AvailableForFinish => Template(questId).Conditions.AvailableForFinish,
            Success => Template(questId).Conditions.Success ??= [],
            Fail => Template(questId).Conditions.Fail,
            AutoStart => Template(questId).Conditions.AutoStart ??= [],
            _ => throw new ArgumentOutOfRangeException(nameof(group))
        };
        conditions.Add(Condition("CompletableItem", item));
        return this;
    }

    public StoryTable Chapter(MongoId questId, params MongoId[] endingQuests)
    {
        foreach (var endingQuest in endingQuests)
            Template(questId).Conditions.AvailableForFinish.Add(Condition("Quest", endingQuest));
        return this;
    }

    public StoryTable Step(MongoId questId, string group, MongoId otherQuest)
    {
        List<QuestCondition> conditions = group switch
        {
            Started => Template(questId).Conditions.Started ??= [],
            Success => Template(questId).Conditions.Success ??= [],
            _ => throw new ArgumentOutOfRangeException(nameof(group))
        };
        conditions.Add(Condition("Quest", otherQuest));
        return this;
    }

    public StoryTable Ending(MongoId endingId, params MongoId[] endingQuests)
    {
        var element = new EndingElement { Id = endingId, Conditions = [] };
        foreach (var endingQuest in endingQuests) element.Conditions.Add(Condition("Quest", endingQuest));
        endings.Add(element);
        return this;
    }

    // An ending whose conditions name no quest: another condition type, an empty target and a malformed id.
    public StoryTable EndingWithoutQuest(MongoId endingId)
    {
        endings.Add(new EndingElement
        {
            Id = endingId,
            Conditions =
            [
                Condition("Level", new MongoId().ToString()),
                Condition("Quest", ""),
                Condition("Quest", "not-an-id")
            ]
        });
        return this;
    }

    public StoryTable RewardsAchievement(MongoId questId, string state, MongoId achievement)
    {
        Reward(questId, state).Add(new Reward { Type = RewardType.Achievement, Target = achievement.ToString() });
        return this;
    }

    public StoryTable RewardsItem(MongoId questId, string state, params MongoId[] items)
    {
        Reward(questId, state).Add(new Reward
        {
            Type = RewardType.Item, Items = items.Select(item => new Item { Id = new MongoId(), Template = item }).ToList()
        });
        return this;
    }

    public StoryTable RewardsVariable(MongoId questId, string state, MongoId variable, string? target = null)
    {
        Reward(questId, state).Add(new Reward
        {
            Type = RewardType.GlobalVariable, Target = target ?? variable.ToString(), Value = 1
        });
        return this;
    }

    public StoryTable Dialogue(params TraderDialogElement[] elements)
    {
        dialogue = new TraderDialogs { Elements = [.. elements] };
        return this;
    }

    public StoryTable Hidden(MongoId questId) => Modify(questId, quest => quest.SecretQuest = true);

    public StoryTable Modify(MongoId questId, Action<Quest> change)
    {
        change(Template(questId));
        return this;
    }

    // A quest adds at most one story note per status, as the templates do.
    public StoryTable Note(MongoId questId, string state, MongoId note)
    {
        var notes = Template(questId).Notes ??= [];
        notes[state] = JsonSerializer.SerializeToElement(note.ToString());
        return this;
    }

    private List<Reward> Reward(MongoId questId, string state)
    {
        var rewards = Template(questId).Rewards ??= [];
        if (!rewards.TryGetValue(state, out var list)) rewards[state] = list = [];
        return list;
    }

    public TemplateTable Build()
    {
        var items = quests.Values.Where(q => q.Rewards != null).SelectMany(q => q.Rewards!.Values)
            .SelectMany(rewards => rewards).SelectMany(reward => reward.Items ?? [])
            .Select(i => i.Template).Distinct()
            .ToDictionary(x => x, x => new TemplateItem { Id = x, Properties = null! });
        return Activator.CreateInstance<TemplateTable>() with
        {
            Items = items, Quests = quests,
            Endings = WithoutEndings ? null! : new EndingsResponse { Elements = endings },
            Dialogue = dialogue!
        };
    }

    public StoryTemplates Read(LocationTable? locations = null) => StoryTemplates.Read(Build(), locations);

    public static QuestCondition Condition(string type, string target) => new()
    {
        Id = new MongoId(), DynamicLocale = false, ConditionType = type,
        Target = new ListOrT<string>(null, target)
    };
}

// The map rules that take story items away before the raid and keep a list of achievements.
internal static class MapRules
{
    public static LocationTable Locations(
        params (string Map, string[] RemovedBeforeRaid, string[] SavedAchievements)[] maps)
    {
        var table = Activator.CreateInstance<LocationTable>();
        foreach (var (map, removed, achievements) in maps)
        {
            var location = Activator.CreateInstance<Location>();
            location.Base = Activator.CreateInstance<LocationBase>();
            location.Base.ProfileProgressOptions = new ProfileProgressOptions
            {
                RemoveItemListBeforeRaidStart = removed
                    .Select(id => new ProfileProgressTemplateId { TemplateId = id }).ToList(),
                SaveAchievementList = achievements
                    .Select(id => new ProfileProgressAchievementId { AchievementId = id }).ToList()
            };
            table = map switch
            {
                "terminal" => table with { Terminal = location },
                "terminal_ui" => table with { TerminalUi = location },
                "labyrinth" => table with { Labyrinth = location },
                "shoreline" => table with { Shoreline = location },
                _ => throw new ArgumentOutOfRangeException(nameof(maps))
            };
        }
        return table;
    }

    // A raid start request. EFT sends the transition fields when it enters the next map of a raid.
    public static string Start(string location, string side = "Pmc", bool transit = false) =>
        "{\"playerSide\":\"" + side + "\",\"location\":\"" + location + "\"" +
        (transit ? ",\"transition\":{\"transitionRaidId\":\"hop\",\"transitionCount\":1}" : "") + "}";
}

// A profile, the quest templates around it and the story read from them, wired as the service does.
internal sealed class StoryRig
{
    private StoryRig(JsonUtil json, JsonNode standard) => F = ModdedFixture.Create(json, standard);

    public ModdedFixture F { get; }
    public StoryTable Table { get; } = new();
    public LocationTable? Locations { get; private init; }
    public TemplateTable Templates { get; private set; } = null!;

    public static StoryRig Create(JsonUtil json, JsonNode standard, Action<StoryTable, ModdedFixture> build,
        LocationTable? locations = null)
    {
        var rig = new StoryRig(json, standard) { Locations = locations };
        build(rig.Table, rig.F);
        rig.Templates = rig.Table.Build();
        return rig;
    }

    public PmcData Pmc => F.Pmc;
    public StoryTemplates Story => StoryTemplates.Read(Templates, Locations);

    public string Capture() => F.Json.Serialize(Snapshot.Capture(F.Profile, [Options.Quests], Story))!;

    // The profile outside the quest row, to see that a restore leaves it as it is.
    public string Rest() => F.Json.Serialize(new
    {
        F.Pmc.Health, F.Pmc.Skills, F.Pmc.Inventory, F.Pmc.InsuredItems, F.Pmc.Encyclopedia
    })!;

    public Task Restore(Snapshot shot, bool restoreCompletedQuests = false, bool restoreEnding = false) =>
        shot.Plan(F.Profile, [Options.Quests], id => F.Table.Items.ContainsKey(id), restoreCompletedQuests,
            id => Templates.Quests.ContainsKey(id), id => F.Table.Items.GetValueOrDefault(id), Story, restoreEnding)
            .Commit(() => Task.CompletedTask);
}

// Reads and trims the snapshot JSON by field name, whatever the casing the serializer writes.
internal static class SnapshotJson
{
    public static JsonNode? Member(JsonNode node, string name)
    {
        if (node is not JsonObject obj) return node[name];
        return obj.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    // The snapshot JSON without some fields under Tasks, as an old snapshot has none of them.
    public static string Without(string text, params string[] names) => Trim(text, "Tasks", names);

    // The snapshot JSON without some top-level fields.
    public static string WithoutTop(string text, params string[] names) => Trim(text, null, names);

    // The snapshot JSON with an extra field, under Tasks or at the top level.
    public static string With(string text, string field, JsonNode value, string? parent = null)
    {
        var root = JsonNode.Parse(text)!.AsObject();
        (parent == null ? root : Member(root, parent)!.AsObject())[field] = value;
        return root.ToJsonString();
    }

    private static string Trim(string text, string? parent, string[] names)
    {
        var root = JsonNode.Parse(text)!.AsObject();
        var holder = parent == null ? root : Member(root, parent)!.AsObject();
        foreach (var name in names)
            holder.Remove(holder.First(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Key);
        return root.ToJsonString();
    }
}

// A quest on the profile with a counter and a variable of its own, so that a restore moving any
// of the three is visible.
internal static class QuestSeed
{
    public static QuestStatus Seed(PmcData p, MongoId id, QuestStatusEnum status, int counter, int variable)
    {
        var quest = new QuestStatus
        {
            QId = id, StartTime = 1, Status = status,
            StatusTimers = new() { [status] = 10 + (int)status },
            CompletedConditions = ["done-" + status]
        };
        p.Quests!.Add(quest);
        p.TaskConditionCounters![id] = new() { Id = id, SourceId = id, Value = counter };
        p.Variables![id] = variable;
        return quest;
    }

    // Moves the quest on: another status, and a counter and variable 100 above the seeded ones.
    public static void Move(PmcData p, MongoId id, QuestStatusEnum status)
    {
        var quest = p.Quests!.Single(q => q.QId == id);
        quest.Status = status;
        quest.StatusTimers = new() { [status] = 900 + (int)status };
        quest.CompletedConditions = ["later-" + status];
        p.TaskConditionCounters![id].Value += 100;
        p.Variables![id] += 100;
    }

    // The quest on the profile is in the seeded state, by its values and not by object identity.
    public static bool At(PmcData p, MongoId id, QuestStatusEnum status, int counter, int variable) =>
        State(p, id, status, counter, variable, 10, "done-");

    // The quest on the profile is in the state Move() left it in.
    public static bool Moved(PmcData p, MongoId id, QuestStatusEnum status, int counter, int variable) =>
        State(p, id, status, counter + 100, variable + 100, 900, "later-");

    private static bool State(PmcData p, MongoId id, QuestStatusEnum status, int counter, int variable,
        int timer, string condition)
    {
        var quests = p.Quests!.Where(q => q.QId == id).ToList();
        return quests.Count == 1 && quests[0].Status == status &&
               quests[0].StatusTimers is { Count: 1 } timers && timers[status] == timer + (int)status &&
               quests[0].CompletedConditions!.SequenceEqual([condition + status]) &&
               p.TaskConditionCounters!.TryGetValue(id, out var saved) && saved.Value == counter &&
               p.TaskConditionCounters.Count(kv => kv.Value.SourceId == id) == 1 &&
               p.Variables!.TryGetValue(id, out var value) && value == variable;
    }
}
