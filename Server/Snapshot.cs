using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Inventory;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;

namespace RegretPill;

// A snapshot is a projection. Never serialize a whole profile or its Inventory.
// Capture is serialized immediately. Restore consumes a newly deserialized copy.
internal sealed class Snapshot
{
    public required int Format { get; init; }
    public required MongoId Pmc { get; init; }
    public int? Registered { get; init; }
    public int? Prestige { get; init; }
    public required DateTimeOffset Created { get; init; }
    public required string[] Saved { get; init; }
    // The snapshot belongs to a raid in the location that takes the story items away, the one played for an ending.
    public bool EndingRaid { get; set; }
    public BotBaseHealth? Health { get; set; }
    public Skills? Skills { get; set; }
    public GearData? Gear { get; set; }
    public QuestData? Tasks { get; set; }

    public static Snapshot Capture(SptProfile profile, HashSet<string> keys, StoryTemplates? story = null)
    {
        var p = profile.CharacterData!.PmcData!;
        var shot = new Snapshot
        {
            Format = 1, Pmc = p.Id!.Value, Registered = p.Info?.RegistrationDate,
            Prestige = p.Info?.PrestigeLevel, Created = DateTimeOffset.UtcNow,
            Saved = keys.ToArray()
        };
        if (keys.Contains(Options.Health)) shot.Health = p.Health ?? throw new InvalidDataException("Health");
        if (keys.Contains(Options.Skills)) shot.Skills = p.Skills ?? throw new InvalidDataException("Skills");
        if (keys.Any(Options.IsGear)) shot.Gear = GearData.Capture(p, keys);
        if (keys.Contains(Options.Quests)) shot.Tasks = QuestData.Capture(profile, story);
        return shot;
    }

    public Changes Plan(SptProfile profile, HashSet<string> keys, Func<MongoId, bool> templateExists,
        bool restoreCompletedQuests = false, Func<MongoId, bool>? questTemplateExists = null,
        Func<MongoId, TemplateItem?>? templateLookup = null, StoryTemplates? story = null,
        bool restoreEnding = false)
    {
        var p = profile.CharacterData!.PmcData!;
        if (Format != 1 || Pmc != p.Id || Registered != p.Info?.RegistrationDate ||
            Prestige != p.Info?.PrestigeLevel || Saved.Any(k => !Options.All.Contains(k)) ||
            !keys.IsSubsetOf(Saved) || keys.Count == 0)
            throw new InvalidDataException("Incompatible snapshot");

        var changes = new Changes();
        if (keys.Contains(Options.Health))
        {
            if (Health?.BodyParts == null) throw new InvalidDataException("Health");
            // Offline regeneration must resume from now, not from the start of the raid.
            Health.UpdateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            changes.Set(p.Health, Health, v => p.Health = v);
        }
        if (keys.Contains(Options.Skills))
        {
            if (Skills?.Common == null) throw new InvalidDataException("Skills");
            changes.Set(p.Skills, Skills, v => p.Skills = v);
        }
        if (keys.Contains(Options.Quests))
            (Tasks ?? throw new InvalidDataException("Tasks")).Plan(profile, restoreCompletedQuests,
                restoreEnding, EndingRaid, story, changes, questTemplateExists);
        if (keys.Any(Options.IsGear))
            (Gear ?? throw new InvalidDataException("Gear")).Plan(profile, keys, changes, templateExists,
                templateLookup);
        return changes;
    }
}

// Stage all validation and list construction before touching SPT's live objects.
internal sealed class Changes
{
    private readonly List<(Action Apply, Action Undo)> steps = [];

    public void Set<T>(T before, T after, Action<T> assign) =>
        steps.Add((() => assign(after), () => assign(before)));

    public async Task Commit(Func<Task> save)
    {
        int done = 0;
        try
        {
            for (; done < steps.Count; done++) steps[done].Apply();
            await save();
        }
        catch
        {
            while (done > 0) steps[--done].Undo();
            throw;
        }
    }
}

internal sealed class QuestData
{
    public sealed record CycleState(RepeatableQuestStatus? QuestStatus,
        SPTarkov.Server.Core.Models.Enums.QuestStatusEnum? SptStatus);

    // The ending reached, the ending shown for the character and every ending reached so far.
    public sealed record EndingState(string? Current, string? Display, List<string>? Achieved);

    public MongoId[] Recurring { get; init; } = [];
    public Dictionary<MongoId, CycleState>? CycleStates { get; init; }
    public List<QuestStatus>? Status { get; init; }
    public Dictionary<MongoId, List<string>>? Completed { get; init; }
    public Dictionary<MongoId, TaskConditionCounter>? Counters { get; init; }
    public Dictionary<MongoId, int>? Variables { get; init; }
    public List<NodePathTraveled>? Dialogue { get; init; }
    // VisitAPI/Astral Divide custom quest state stored on the profile.
    public Dictionary<string, JsonElement>? Extensions { get; init; }
    // Notes and tapes found or read, story notes and quest objectives already read.
    public Dictionary<MongoId, bool>? CompletableItems { get; init; }
    public Dictionary<MongoId, bool>? QuestNotes { get; init; }
    public List<MongoId>? ReadQuestData { get; init; }
    public EndingState? Ending { get; init; }
    // Ending achievements with the time each was earned.
    public Dictionary<MongoId, long>? EndingAchievements { get; init; }

    private const string VisitApi = "visitapi";

    private static bool IsVisitApi(string? key) =>
        key != null && (key == VisitApi || key.StartsWith(VisitApi + ".", StringComparison.Ordinal));

    private static Dictionary<string, JsonElement> CaptureExtensions(
        IEnumerable<KeyValuePair<string?, object?>>? source)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (source == null) return result;
        foreach (var (key, value) in source)
        {
            if (key != null && IsVisitApi(key)) result[key] = NormalizeExtension(value);
        }
        return result;
    }

    private static JsonElement NormalizeExtension(object? value)
    {
        if (value == null) return JsonSerializer.SerializeToElement<object?>(null);
        switch (value)
        {
            case JsonElement element:
                return element.ValueKind == JsonValueKind.Undefined
                    ? JsonSerializer.SerializeToElement<object?>(null)
                    : element.Clone();
            case JsonNode node:
            {
                using var document = JsonDocument.Parse(node.ToJsonString());
                return document.RootElement.Clone();
            }
            default:
                return JsonSerializer.SerializeToElement(value, value.GetType());
        }
    }

    // SPT stores both sides' repeatables on the PMC. Check the quest side and
    // the group name so custom Scav weeklies are protected as well.
    private static bool IsScav(string? value) =>
        value?.Contains("Scav", StringComparison.OrdinalIgnoreCase) == true ||
        value?.Contains("Savage", StringComparison.OrdinalIgnoreCase) == true;

    private static (HashSet<MongoId> Protected, HashSet<MongoId> Other) Groups(PmcData p)
    {
        HashSet<MongoId> skip = [], other = [];
        foreach (var group in p.RepeatableQuests ?? [])
        {
            bool scavGroup = IsScav(group.Name);
            foreach (var q in group.InactiveQuests ?? []) skip.Add(q.Id);
            foreach (var q in group.ActiveQuests ?? [])
                (scavGroup || IsScav(q.Side) ? skip : other).Add(q.Id);
        }
        other.ExceptWith(skip);
        return (skip, other);
    }

    // The story state is copied: SPT changes the profile's own dictionaries in place afterwards.
    public static QuestData Capture(SptProfile profile, StoryTemplates? story = null)
    {
        story ??= new StoryTemplates();
        var p = profile.CharacterData!.PmcData!;
        var (skip, active) = Groups(p);
        var quests = p.Quests!.Where(q => !skip.Contains(q.QId)).ToList();
        var ids = quests.Select(q => q.QId).ToHashSet();
        ids.UnionWith(active);
        return new QuestData
        {
            Recurring = active.ToArray(),
            CycleStates = (p.RepeatableQuests ?? []).SelectMany(g => g.ActiveQuests ?? [])
                .Where(q => active.Contains(q.Id))
                .ToDictionary(q => q.Id, q => new CycleState(q.QuestStatus, q.SptStatus)),
            Status = quests.Select(q => q with
                { CompletedConditions = null, ExtensionData = q.ExtensionData }).ToList(),
            Completed = quests.ToDictionary(q => q.QId, q => q.CompletedConditions ?? []),
            Counters = (p.TaskConditionCounters ?? [])
                .Where(kv => kv.Value.SourceId is {} src && ids.Contains(src)).ToDictionary(),
            Variables = p.Variables?.Where(kv => !skip.Contains(kv.Key)).ToDictionary(),
            Dialogue = profile.DialogueProgress,
            Extensions = CaptureExtensions(profile.ExtensionData),
            // Empty collections rather than null keep a new snapshot from reading as one without story state.
            CompletableItems = new Dictionary<MongoId, bool>(p.CompletableItems ?? []),
            QuestNotes = new Dictionary<MongoId, bool>(p.QuestNotes ?? []),
            ReadQuestData = new List<MongoId>(p.ReadQuestData ?? []),
            Ending = new EndingState(p.Ending?.Current, p.Ending?.Display,
                new List<string>(p.Ending?.Achieved ?? [])),
            EndingAchievements = (p.Achievements ?? [])
                .Where(kv => story.EndingAchievements.Contains(kv.Key)).ToDictionary()
        };
    }

    public void Plan(SptProfile profile, bool restoreCompletedQuests, bool restoreEnding, bool endingRaid,
        StoryTemplates? story, Changes changes, Func<MongoId, bool>? questTemplateExists = null)
    {
        story ??= new StoryTemplates();
        var p = profile.CharacterData!.PmcData!;
        var (skip, active) = Groups(p);
        // Restore only instances active at both times. This also protects PMC
        // dailies when loading a legacy snapshot that did not capture them.
        var recurring = Recurring ?? [];
        skip.UnionWith(active.Except(recurring));
        skip.UnionWith(recurring.Except(active));
        if (Status == null || CycleStates == null || Completed == null || Counters == null)
            throw new InvalidDataException("Quest payload missing");
        // Snapshot quests whose SPT template no longer exists are not restored as orphans.
        if (questTemplateExists != null)
            skip.UnionWith(Status
                .Where(q => !active.Contains(q.QId) && !questTemplateExists(q.QId))
                .Select(q => q.QId));

        var current = p.Quests!.ToDictionary(q => q.QId);
        var currentCompleted = p.Quests!
            .Where(q => q.Status == QuestStatusEnum.Success)
            .Select(q => q.QId)
            .ToHashSet();
        foreach (var entry in (p.RepeatableQuests ?? []).SelectMany(g => g.ActiveQuests ?? []))
            if (active.Contains(entry.Id) && !current.ContainsKey(entry.Id) &&
                entry.SptStatus == QuestStatusEnum.Success)
                currentCompleted.Add(entry.Id);
        HashSet<MongoId> newlyCompleted = [];
        if (!restoreCompletedQuests)
        {
            var snapshotCompleted = Status
                .Where(q => q.Status == QuestStatusEnum.Success)
                .Select(q => q.QId)
                .ToHashSet();
            foreach (var (id, cycle) in CycleStates)
                if (cycle?.SptStatus == QuestStatusEnum.Success) snapshotCompleted.Add(id);
            newlyCompleted = currentCompleted.Where(id => !snapshotCompleted.Contains(id)).ToHashSet();
            // Leave quests finished after capture untouched so their rewards,
            // counters, variables and extension state stay as they are.
            skip.UnionWith(newlyCompleted);
        }
        // VisitAPI profile variables are kept only while a VisitAPI quest
        // completed after capture is one of those untouched quests.
        var keepVisitApiVariables = !restoreCompletedQuests &&
            newlyCompleted.Any(id => story.VisitApiQuests.Contains(id));

        // The ending is put back only from a snapshot that stored it. Otherwise the ending quests keep
        // their state, counters and variables, and so does their chapter once an ending quest is
        // finished: a chapter set back while its ending quest stays finished is completed, and rewarded, again.
        EndingState? ending = restoreEnding ? Ending : null;
        if (ending == null)
        {
            skip.UnionWith(story.EndingQuests);
            skip.UnionWith(story.EndingChapters.Where(chapter => chapter.Value.Overlaps(currentCompleted))
                .Select(chapter => chapter.Key));
        }

        // Replace by ID in the existing order. Keep skipped tasks in place even
        // when they are interleaved with PMC tasks in the same profile.
        var replacements = new Dictionary<MongoId, QuestStatus>();
        foreach (var q in Status.Where(q => !skip.Contains(q.QId)))
        {
            var conditions = Completed.GetValueOrDefault(q.QId);
            replacements.Add(q.QId, q with
                { CompletedConditions = conditions ?? [], ExtensionData = q.ExtensionData });
        }
        List<QuestStatus> next = [];
        foreach (var q in p.Quests!)
        {
            if (skip.Contains(q.QId)) next.Add(q);
            else if (replacements.Remove(q.QId, out var saved)) next.Add(saved);
        }
        next.AddRange(replacements.Values);
        changes.Set(p.Quests, next, v => p.Quests = v);
        // Quests finished after the restore hand no reward out again.
        var finished = next.Where(q => q.Status == QuestStatusEnum.Success).Select(q => q.QId).ToHashSet();

        // The ending is taken back only when this restore sets a finished ending quest back;
        // an ending whose quest stays finished stays reached.
        if (ending != null && story.EndingQuests.Any(id => currentCompleted.Contains(id) &&
            !next.Any(q => q.QId == id && q.Status == QuestStatusEnum.Success)))
            changes.Set(p.Ending, (p.Ending ?? new ProfileEnding()) with
            {
                Current = ending.Current, Display = ending.Display,
                Achieved = new List<string>(ending.Achieved ?? [])
            }, v => p.Ending = v);

        foreach (var g in p.RepeatableQuests ?? [])
        foreach (var q in g.ActiveQuests ?? [])
        {
            if (skip.Contains(q.Id) || !CycleStates.TryGetValue(q.Id, out var saved)) continue;
            changes.Set(q.QuestStatus, saved.QuestStatus, v => q.QuestStatus = v);
            changes.Set(q.SptStatus, saved.SptStatus, v => q.SptStatus = v);
        }

        var nextIds = next.Select(q => q.QId).ToHashSet();
        var affected = current.Keys.Concat(nextIds).Concat(active).Except(skip).ToHashSet();
        var restoreIds = nextIds.Concat(active).ToHashSet();
        // Achievement counters share this dictionary. Retain all unrelated sources.
        var pending = Counters!.Where(kv => kv.Value.SourceId is {} src &&
            affected.Contains(src) && restoreIds.Contains(src)).ToDictionary();
        var counters = new Dictionary<MongoId, TaskConditionCounter>();
        foreach (var (id, counter) in p.TaskConditionCounters ?? [])
        {
            if (counter.SourceId is not {} src || !affected.Contains(src)) counters.Add(id, counter);
            else if (pending.Remove(id, out var saved)) counters.Add(id, saved);
        }
        foreach (var (id, counter) in pending) counters.Add(id, counter);
        changes.Set(p.TaskConditionCounters, counters, v => p.TaskConditionCounters = v);
        // Variables of tasks left untouched stay as they are: the task ids in skip and every
        // profile variable the kept tasks' rewards or quest dialogue write. VisitAPI quest
        // variables follow their own rule, so a VisitAPI quest finished after capture and left
        // untouched keeps all VisitAPI variables as they are under hashed ids that do not match
        // the quest ids in skip; otherwise they roll back with the snapshot. All other variables
        // are restored from the snapshot.
        HashSet<MongoId> keptVariables = [];
        foreach (var questId in skip)
            if (!story.VisitApiQuests.Contains(questId) &&
                story.QuestVariables.TryGetValue(questId, out var written))
                keptVariables.UnionWith(written);
        bool IsKept(MongoId id) =>
            skip.Contains(id) || keptVariables.Contains(id) ||
            (keepVisitApiVariables && story.VisitApiVariables.Contains(id));
        var variables = (p.Variables ?? []).Where(kv => IsKept(kv.Key)).ToDictionary();
        foreach (var (id, value) in Variables ?? [])
            if (!IsKept(id))
                variables[id] = value;
        changes.Set(p.Variables, variables, v => p.Variables = v);
        changes.Set(profile.DialogueProgress, Dialogue, v => profile.DialogueProgress = v);
        if (Extensions != null)
        {
            // Keep other mods' extension keys and replace only VisitAPI's state.
            var existingExtensions = profile.ExtensionData;
#pragma warning disable CS8714 // SPT annotates profile extension keys as nullable strings.
            var extras = new Dictionary<string?, object?>();
#pragma warning restore CS8714
            if (existingExtensions != null)
            {
                foreach (var (key, value) in existingExtensions)
                {
                    if (key != null && !IsVisitApi(key)) extras[key] = value;
                }
            }
            foreach (var (key, value) in Extensions) extras[key] = value;
            if (existingExtensions is { Count: > 0 } || extras.Count > 0)
                changes.Set(existingExtensions, extras, v => profile.ExtensionData = v);
        }

        // Notes, tapes and read markers follow the quest row. A snapshot that holds none leaves them as they are.
        if (CompletableItems != null && QuestNotes != null && ReadQuestData != null)
        {
            var items = new Dictionary<MongoId, bool>(p.CompletableItems ?? []);
            var notes = new Dictionary<MongoId, bool>(p.QuestNotes ?? []);
            if (ending != null && endingRaid)
            {
                // The ending raid rewinds them as a whole: what was read on the way to the ending is unread
                // again, except a note a kept or still finished quest handed out.
                items = new Dictionary<MongoId, bool>(CompletableItems);
                notes = new Dictionary<MongoId, bool>(QuestNotes);
                foreach (var (item, granting) in story.RewardQuests)
                {
                    if (!KeepsReward(granting, skip, finished)) continue;
                    if (p.CompletableItems?.TryGetValue(item, out var read) == true) items[item] = read;
                    else items.Remove(item);
                }
            }
            else
            {
                // Only notes and tapes a quest condition asks for go back, and not while a kept quest
                // requires them or a kept or still finished quest handed them out. An entry the snapshot
                // lacks is removed, not set to unread.
                foreach (var item in CompletableItems.Keys.Concat(items.Keys).ToHashSet())
                {
                    if (!story.ItemQuests.TryGetValue(item, out var requiring) || requiring.Overlaps(skip)) continue;
                    if (story.RewardQuests.TryGetValue(item, out var granting) && KeepsReward(granting, skip, finished)) continue;
                    if (CompletableItems.TryGetValue(item, out var read)) items[item] = read;
                    else items.Remove(item);
                }
                // A story note a kept quest adds stays in the log as it is. The others take the
                // captured value, and one the snapshot lacks is dropped.
                var keptNotes = story.NoteQuests.Where(kv => kv.Value.Overlaps(skip)).Select(kv => kv.Key).ToHashSet();
                foreach (var (note, read) in QuestNotes)
                    if (!keptNotes.Contains(note)) notes[note] = read;
                foreach (var note in notes.Keys.Where(note => !QuestNotes.ContainsKey(note) && !keptNotes.Contains(note) &&
                        story.NoteQuests.ContainsKey(note)).ToList())
                    notes.Remove(note);
            }
            changes.Set(p.CompletableItems, items, v => p.CompletableItems = v);
            changes.Set(p.QuestNotes, notes, v => p.QuestNotes = v);
            changes.Set(p.ReadQuestData, new List<MongoId>(ReadQuestData), v => p.ReadQuestData = v);
            if (ending != null && endingRaid && EndingAchievements != null)
            {
                // Ending achievements go back to the snapshot, the newly earned ones included.
                // What they paid out is not taken back.
                var achievements = new Dictionary<MongoId, long>(p.Achievements ?? []);
                foreach (var id in story.EndingAchievements) achievements.Remove(id);
                foreach (var (id, earned) in EndingAchievements) achievements[id] = earned;
                changes.Set(p.Achievements, achievements, v => p.Achievements = v);
            }
        }
    }

    // A kept quest is not touched, and a quest still finished once the restore is done is not
    // completed again: neither hands its reward out a second time.
    private static bool KeepsReward(HashSet<MongoId> granting, HashSet<MongoId> skip, HashSet<MongoId> finished) =>
        granting.Any(quest => skip.Contains(quest) || finished.Contains(quest));
}

// What the current templates say about the story: which quests lead to an ending and which
// quests require, hand out or add a piece of story state.
internal sealed class StoryTemplates
{
    public HashSet<MongoId> EndingQuests { get; } = [];
    // A quest that lists an ending quest as one of its steps, with the ending quests it lists.
    public Dictionary<MongoId, HashSet<MongoId>> EndingChapters { get; } = [];
    // The achievements the ending quests award on success and every map's rules save.
    public HashSet<MongoId> EndingAchievements { get; } = [];
    // The notes and tapes a quest condition asks for, with the quests asking for them.
    public Dictionary<MongoId, HashSet<MongoId>> ItemQuests { get; } = [];
    // The notes and tapes a quest hands out as a reward, with the quests handing them out.
    public Dictionary<MongoId, HashSet<MongoId>> RewardQuests { get; } = [];
    // The story notes a quest adds to the log, with the quests adding them.
    public Dictionary<MongoId, HashSet<MongoId>> NoteQuests { get; } = [];
    // Quests from VisitAPI content packs, marked by the visitapi or QuestName template extension.
    public HashSet<MongoId> VisitApiQuests { get; } = [];
    // Profile variables VisitAPI dialogue actions and quest rewards write, under hashed ids unrelated to quest ids.
    public HashSet<MongoId> VisitApiVariables { get; } = [];
    // Profile variables a quest's rewards or its dialogue branches write, with the quests they belong to.
    public Dictionary<MongoId, HashSet<MongoId>> QuestVariables { get; } = [];

    public static StoryTemplates Read(TemplateTable templates, LocationTable? locations)
    {
        var story = new StoryTemplates();
        foreach (var element in templates.Endings?.Elements ?? [])
            foreach (var condition in element?.Conditions ?? [])
                if (condition?.ConditionType == "Quest" && Id(condition.Target?.Item) is { } endingQuest)
                    story.EndingQuests.Add(endingQuest);
        foreach (var (questId, quest) in templates.Quests ?? [])
        {
            if (quest == null) continue;
            var isVisitApi = false;
            if (quest.ExtensionData is { } extensions &&
                (extensions.ContainsKey("visitapi") || extensions.ContainsKey("QuestName")))
            {
                story.VisitApiQuests.Add(questId);
                isVisitApi = true;
            }
            if (quest.Conditions is { } conditions)
            {
                List<QuestCondition>?[] groups =
                [
                    conditions.Started, conditions.AvailableForStart, conditions.AvailableForFinish,
                    conditions.Success, conditions.Fail, conditions.AutoStart
                ];
                foreach (var group in groups)
                    foreach (var condition in group ?? [])
                    {
                        if (condition == null) continue;
                        if (condition.ConditionType == "CompletableItem" &&
                            Id(condition.Target?.Item) is { } item)
                            Add(story.ItemQuests, item, questId);
                        if (isVisitApi && condition.ConditionType == "GlobalVariableValue")
                            AddTargetVariables(story.VisitApiVariables, condition.Target);
                    }
                foreach (var condition in conditions.AvailableForFinish ?? [])
                {
                    if (condition?.ConditionType != "Quest" || Id(condition.Target?.Item) is not { } step ||
                        !story.EndingQuests.Contains(step)) continue;
                    if (!story.EndingChapters.TryGetValue(questId, out var steps))
                        story.EndingChapters[questId] = steps = [];
                    steps.Add(step);
                }
            }
            if (story.EndingQuests.Contains(questId))
                foreach (var reward in quest.Rewards?.GetValueOrDefault("Success") ?? [])
                    if (reward?.Type == RewardType.Achievement && Id(reward.Target) is { } achievement)
                        story.EndingAchievements.Add(achievement);
            foreach (var (_, rewards) in quest.Rewards ?? [])
                foreach (var reward in rewards ?? [])
                {
                    if (reward?.Type == RewardType.Item)
                    {
                        foreach (var rewardItem in reward.Items ?? [])
                            if (rewardItem is { Template.IsEmpty: false })
                                Add(story.RewardQuests, rewardItem.Template, questId);
                    }
                    else if (reward?.Type == RewardType.GlobalVariable && Id(reward.Target) is { } variable)
                    {
                        if (story.VisitApiQuests.Contains(questId)) story.VisitApiVariables.Add(variable);
                        Add(story.QuestVariables, questId, variable);
                    }
                }
            foreach (var (_, note) in quest.Notes ?? [])
                if (Id(note?.ToString()) is { } noteId) Add(story.NoteQuests, noteId, questId);
        }
        // Only profile variables from dialogue elements linked to VisitAPI quests or
        // already-known VisitAPI variables belong to VisitAPI; other dialogues keep their state.
        // Expand to a fixed point so an element linked through a variable written by a later
        // element is included no matter how the dialogue elements are ordered.
        if (templates.Dialogue?.Elements is { } elements)
        {
            bool added;
            do
            {
                added = false;
                foreach (var element in elements)
                {
                    if (!IsVisitApiDialogue(element, story.VisitApiQuests, story.VisitApiVariables)) continue;
                    foreach (var line in element!.Lines ?? [])
                        foreach (var action in line?.Actions ?? [])
                            if (ProfileVariable(action) is { } variable &&
                                story.VisitApiVariables.Add(variable))
                                added = true;
                }
            } while (added);
        }
        // Profile variables written by a dialogue line, or reachable from it through SwitchDialog
        // actions, belong to the quests the line references. A quest's dialogue id claims the
        // variables reachable from the element it names.
        if (templates.Dialogue?.Elements is { } dialogueElements)
            ReadQuestDialogueVariables(story, templates.Quests, dialogueElements);
        // Only notes and tapes a quest condition asks for are ever looked up by who hands them out.
        foreach (var item in story.RewardQuests.Keys.Where(item => !story.ItemQuests.ContainsKey(item)).ToList())
            story.RewardQuests.Remove(item);
        foreach (var location in locations?.GetDictionary() ?? [])
            foreach (var entry in location.Value?.Base?.ProfileProgressOptions?.SaveAchievementList ?? [])
                if (Id(entry?.AchievementId) is { } achievement) story.EndingAchievements.Add(achievement);
        return story;
    }

    private static void ReadQuestDialogueVariables(StoryTemplates story,
        Dictionary<MongoId, Quest>? quests, List<TraderDialogElement> elements)
    {
        // Index each dialogue element once: the profile variables its lines write and the
        // dialogue elements its SwitchDialog actions lead to.
        var direct = new Dictionary<MongoId, HashSet<MongoId>>();
        var switches = new Dictionary<MongoId, HashSet<MongoId>>();
        foreach (var element in elements)
        {
            if (element == null || element.Id.IsEmpty) continue;
            if (!direct.TryGetValue(element.Id, out var variables)) direct[element.Id] = variables = [];
            if (!switches.TryGetValue(element.Id, out var targets)) switches[element.Id] = targets = [];
            foreach (var line in element.Lines ?? [])
            {
                if (line == null) continue;
                foreach (var action in line.Actions ?? [])
                {
                    if (action == null) continue;
                    if (ProfileVariable(action) is { IsEmpty: false } variable) variables.Add(variable);
                    if (action.Type == "SwitchDialog" && action.DialogId is { IsEmpty: false } dialog)
                        targets.Add(dialog);
                }
            }
        }
        var reachable = SwitchReachableVariables(direct, switches);
        foreach (var element in elements)
        {
            if (element == null) continue;
            foreach (var line in element.Lines ?? [])
            {
                if (line == null) continue;
                HashSet<MongoId> referenced = [];
                CollectQuestReferences(line.Trigger, referenced);
                HashSet<MongoId> variables = [];
                foreach (var action in line.Actions ?? [])
                {
                    if (action == null) continue;
                    if (action.QuestId is { IsEmpty: false } questId) referenced.Add(questId);
                    if (ProfileVariable(action) is { IsEmpty: false } variable) variables.Add(variable);
                    if (action.Type == "SwitchDialog" && action.DialogId is { IsEmpty: false } dialog &&
                        reachable.TryGetValue(dialog, out var switched))
                        variables.UnionWith(switched);
                }
                if (referenced.Count == 0 || variables.Count == 0) continue;
                foreach (var questId in referenced)
                    foreach (var variable in variables)
                        Add(story.QuestVariables, questId, variable);
            }
        }
        if (quests == null) return;
        foreach (var (questId, quest) in quests)
        {
            if (quest == null || quest.DialogueId is null) continue;
            var dialogueId = quest.DialogueId.Value;
            if (dialogueId.IsEmpty || !reachable.TryGetValue(dialogueId, out var variables)) continue;
            foreach (var variable in variables)
                Add(story.QuestVariables, questId, variable);
        }
    }

    // Profile variables reachable from each dialogue element through SwitchDialog actions,
    // including the element itself. Switch cycles are collapsed first so each element's set is built once.
    private static Dictionary<MongoId, HashSet<MongoId>> SwitchReachableVariables(
        Dictionary<MongoId, HashSet<MongoId>> direct, Dictionary<MongoId, HashSet<MongoId>> switches)
    {
        var edges = switches.ToDictionary(kv => kv.Key,
            kv => kv.Value.Where(direct.ContainsKey).ToList());
        var reverse = direct.Keys.ToDictionary(id => id, _ => new List<MongoId>());
        foreach (var (from, targets) in edges)
            foreach (var to in targets)
                reverse[to].Add(from);

        // Finishing order of the switch graph.
        List<MongoId> order = [];
        HashSet<MongoId> visited = [];
        foreach (var start in direct.Keys)
        {
            if (!visited.Add(start)) continue;
            var stack = new Stack<(MongoId Node, int Index)>();
            stack.Push((start, 0));
            while (stack.Count > 0)
            {
                var (node, index) = stack.Pop();
                var targets = edges[node];
                if (index < targets.Count)
                {
                    stack.Push((node, index + 1));
                    var target = targets[index];
                    if (visited.Add(target)) stack.Push((target, 0));
                }
                else
                {
                    order.Add(node);
                }
            }
        }

        // Strongly connected components in topological order, each starting with its own variables.
        Dictionary<MongoId, int> component = [];
        List<HashSet<MongoId>> componentVariables = [];
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var start = order[i];
            if (component.ContainsKey(start)) continue;
            var id = componentVariables.Count;
            HashSet<MongoId> variables = [];
            componentVariables.Add(variables);
            component[start] = id;
            var stack = new Stack<MongoId>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                variables.UnionWith(direct[node]);
                foreach (var from in reverse[node])
                    if (component.TryAdd(from, id)) stack.Push(from);
            }
        }

        var componentEdges = componentVariables.Select(_ => new HashSet<int>()).ToList();
        foreach (var (from, targets) in edges)
        {
            var fromComponent = component[from];
            foreach (var to in targets)
            {
                var toComponent = component[to];
                if (toComponent != fromComponent) componentEdges[fromComponent].Add(toComponent);
            }
        }
        var closures = componentVariables.Select(variables => new HashSet<MongoId>(variables)).ToList();
        for (var i = closures.Count - 1; i >= 0; i--)
            foreach (var to in componentEdges[i])
                closures[i].UnionWith(closures[to]);
        return component.ToDictionary(kv => kv.Key, kv => closures[kv.Value]);
    }

    private static void CollectQuestReferences(TraderDialogTrigger? trigger, HashSet<MongoId> quests)
    {
        foreach (var group in trigger?.Conditions ?? [])
            foreach (var condition in group?.Conditions ?? [])
            {
                if (condition is TraderDialogQuestStatusCondition status)
                {
                    if (!status.QuestId.IsEmpty) quests.Add(status.QuestId);
                }
                else if (condition is TraderDialogQuestConditionStatusCondition conditionStatus)
                {
                    if (!conditionStatus.QuestId.IsEmpty) quests.Add(conditionStatus.QuestId);
                }
                else if (condition is TraderDialogHasItemForHandoverCondition handover)
                {
                    if (!handover.QuestId.IsEmpty) quests.Add(handover.QuestId);
                }
            }
    }

    // Template data is text; an id that is not well formed takes part in nothing and stays null
    // instead of becoming MongoId's empty id.
    private static MongoId? Id(string? value)
    {
        if (value.TryParseMongoId(out var id)) return id;
        return null;
    }

    private static void AddTargetVariables(HashSet<MongoId> variables, ListOrT<string>? target)
    {
        if (target == null) return;
        if (Id(target.Item) is { } item) variables.Add(item);
        foreach (var value in target.List ?? [])
            if (Id(value) is { } variable) variables.Add(variable);
    }

    private static MongoId? ProfileVariable(TraderDialogAction? action)
    {
        if (action == null) return null;
        if (action.Type != "SetVariable" || action.SaveScope != "Profile") return null;
        return action.VariableId;
    }

    private static bool IsVisitApiDialogue(TraderDialogElement? element, HashSet<MongoId> quests,
        HashSet<MongoId> variables)
    {
        foreach (var line in element?.Lines ?? [])
            foreach (var action in line?.Actions ?? [])
            {
                if (action?.QuestId is { } questId && quests.Contains(questId)) return true;
                if (ProfileVariable(action) is { } variable && variables.Contains(variable)) return true;
            }
        return false;
    }

    private static void Add(Dictionary<MongoId, HashSet<MongoId>> index, MongoId key, MongoId quest)
    {
        if (!index.TryGetValue(key, out var quests)) index[key] = quests = [];
        quests.Add(quest);
    }
}
