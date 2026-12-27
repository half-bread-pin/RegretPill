using System.Reflection;
using System.Text.Json.Nodes;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using Path = System.IO.Path;
using static RegretPill.Tests.SnapshotJson;

namespace RegretPill.Tests;

// The ending switch as the service applies it: the settings that carry it, the marker put on the
// snapshot when the ending map is entered, and a restore from a marked snapshot.
internal static class EndingSwitchServiceTests
{
    private const string RaidStart = "/client/match/local/start";
    private const string Output = "raid-out";

    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        await ServiceForcesCompletedRestore(json, standard, runtime, check);
        await ServiceMarksTheEndingRaid(json, standard, runtime, check);
        await MarkerAloneChanges(json, standard, runtime, check);
        await ServiceSurvivesAFailedMark(json, standard, runtime, check);
        await ServiceRestoresMarkedSnapshot(json, standard, runtime, check);
        await SettingsCarryTheSwitch(json, standard, runtime, check);
    }

    // A service with the ending templates on its table and the map rules of the ending map.
    private static TestEnv EndingEnv(JsonUtil json, string runtime, EndingStory story, Cast cast)
    {
        var env = TestEnv.Create(json, runtime);
        EndingCast.Register(env, story, cast);
        env.Locations = EndingCast.MapRulesOf(story);
        env.RestartService();
        return env;
    }

    private static TestEnv EndingEnv(JsonUtil json, string runtime) =>
        EndingEnv(json, runtime, new EndingStory(), new Cast(new MongoId(), new MongoId()));

    // A session that synced the ending switch on, with Health and Skills captured.
    private static async Task<Session> SwitchOn(JsonUtil json, TestEnv env, JsonNode standard,
        bool saveOnTransit = false)
    {
        var s = env.AddSession(standard);
        var reply = await s.Send(Options.SettingsPath,
            SettingsText.SyncBody(json, [Options.Health, Options.Skills], saveOnTransit, false, true));
        if (SettingsText.Code(reply) != "ok") throw new Exception("settings sync failed: " + reply);
        return s;
    }

    // The snapshot JSON without the ending-raid marker, to compare a marked snapshot with the one taken.
    private static JsonNode Unmarked(string text) => JsonNode.Parse(WithoutTop(text, "EndingRaid"))!;

    private static async Task ServiceForcesCompletedRestore(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        using var env = EndingEnv(json, runtime, story, cast);
        var s = env.AddSession(standard);
        EndingCast.Seed(s.Pmc, story, cast);
        var sync = await s.Send(Options.SettingsPath, SettingsText.SyncBody(json, [Options.Quests], false, false, true));
        var start = await s.Start("Pmc", Output);
        check(SettingsText.Code(sync) == "ok" && start == Output &&
              s.ReadSnapshot() is { EndingRaid: false, Tasks.Ending: not null },
            "the service captures the ending together with the quest row");
        EndingCast.Reach(s.Pmc, story, cast);
        await s.End();
        var reply = await s.Restore([Options.Quests]);
        check(SettingsText.Code(reply) == "ok" && QuestSeed.At(s.Pmc, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
              QuestSeed.At(s.Pmc, cast.Changed, QuestStatusEnum.Started, 3, 4) &&
              QuestSeed.At(s.Pmc, story.End1, QuestStatusEnum.Started, 5, 6) &&
              QuestSeed.At(s.Pmc, story.End2, QuestStatusEnum.Started, 7, 8) &&
              QuestSeed.At(s.Pmc, story.Chapter, QuestStatusEnum.Started, 9, 10) &&
              s.Pmc.Quests!.All(q => q.QId != story.Hidden) && !s.Pmc.TaskConditionCounters!.ContainsKey(story.Hidden),
            "the service restores quests finished after capture when the ending switch is on, whatever the synced completed-quest switch says");
        check(s.Pmc.Ending is { Current: null, Display: null, Achieved: { Count: 0 } } &&
              s.Pmc.Ending.Available is { Count: 1 },
            "the service takes the ending back together with the ending quest and keeps the endings open to the character");
    }

    private static async Task ServiceMarksTheEndingRaid(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        // Default settings: the snapshot in use is the one taken before the raid, and that one is marked.
        using (var env = EndingEnv(json, runtime))
        {
            var s = await SwitchOn(json, env, standard);
            var first = await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            var takenShot = s.ReadSnapshot();
            var transit = await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(first == Output && takenShot is { EndingRaid: false } && s.ReadSnapshot() is { EndingRaid: true } &&
                  transit == Output && !File.Exists(s.PendingPath),
                "switch on, transit capture off: entering the ending map by transit marks the existing snapshot and saves no new one");
            check(taken != null && JsonNode.DeepEquals(Unmarked(taken), Unmarked(s.SnapshotText()!)),
                "marking a snapshot adds the marker and leaves the rest of it as it was taken");
            var once = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(once == s.SnapshotText(), "a snapshot that is marked already is left as it is");
        }

        using (var env = EndingEnv(json, runtime))
        {
            var s = await SwitchOn(json, env, standard, saveOnTransit: true);
            s.Pmc.Skills!.Points = 10;
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            check(s.ReadSnapshot() is { EndingRaid: false, Skills.Points: 10 },
                "switch on, transit capture on: another map captures a snapshot without the marker");
            s.Pmc.Skills.Points = 20;
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(s.ReadSnapshot() is { EndingRaid: true, Skills.Points: 20 },
                "switch on, transit capture on: entering the ending map by transit captures a new snapshot carrying the marker");
        }

        using (var env = EndingEnv(json, runtime))
        {
            var s = env.AddSession(standard);
            await s.Send(Options.SettingsPath, SettingsText.SyncBody(json, [Options.Health], false, false, false));
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            var transit = await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(transit == Output && taken != null && taken == s.SnapshotText() &&
                  s.ReadSnapshot() is { EndingRaid: false },
                "switch off: entering the ending map by transit marks nothing and saves no new snapshot");
        }

        using (var env = EndingEnv(json, runtime))
        {
            var s = await SwitchOn(json, env, standard);
            await s.Send(RaidStart, MapRules.Start("woods"), Output);
            var taken = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start("woods", transit: true), Output);
            var afterWoods = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start("shoreline", transit: true), Output);
            check(taken != null && taken == afterWoods && afterWoods == s.SnapshotText() &&
                  s.ReadSnapshot() is { EndingRaid: false },
                "switch on: another map entered by transit marks nothing, with map rules or without");
            s.Pmc.Skills!.Points = 33;
            await s.Send(RaidStart, MapRules.Start("woods"), Output);
            check(s.ReadSnapshot() is { EndingRaid: false, Skills.Points: 33 },
                "switch on: another map entered directly captures a snapshot without the marker");
        }

        foreach (var name in new[] { "terminal_ui", "Terminal" })
        {
            using var env = EndingEnv(json, runtime);
            var s = await SwitchOn(json, env, standard);
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start(name, transit: true), Output);
            check(taken != null && s.ReadSnapshot() is { EndingRaid: true },
                $"the ending map is known by its rules when the request names it {name}");
        }

        using (var env = EndingEnv(json, runtime))
        {
            var s = await SwitchOn(json, env, standard);
            var transit = await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(transit == Output && !s.Exists && !File.Exists(s.PendingPath),
                "switch on without a stored snapshot: entering the ending map passes through and saves nothing");
            await s.End();
            var reply = await s.Restore([Options.Quests]);
            check(SettingsText.Code(reply) == "missing",
                "a session that has no snapshot still gets that answer on restore");
        }

        // Settings that cannot be read: a start that would save a snapshot still leaves its pending
        // marker, so that the snapshot of an older raid does not pass for the latest one.
        using (var env = EndingEnv(json, runtime))
        {
            var s = env.AddSession(standard);
            var start = await s.Send(RaidStart, MapRules.Start("terminal"), Output);
            check(start == Output && !s.Exists && File.Exists(s.PendingPath),
                "with settings that cannot be read, a raid start on the ending map passes through and leaves the pending marker");
            await s.End();
        }

        // The rules of the ending map as its own file describes it in the current game data.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.Locations = Activator.CreateInstance<LocationTable>() with { Terminal = EndingCast.RealEndingMap(json, runtime) };
            env.RestartService();
            var s = await SwitchOn(json, env, standard);
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(taken != null && s.ReadSnapshot() is { EndingRaid: true },
                "the rules of the ending map in the current game data are enough to have the snapshot marked");
        }
    }

    // A snapshot taken with every section on. Marking it changes the marker and no other part of it.
    private static async Task MarkerAloneChanges(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = EndingEnv(json, runtime);
        var s = env.AddSession(standard);
        // Something in the slots the character template leaves empty: a slot a mod added, an armband
        // with contents and a carried quest item.
        var f = s.Fixture;
        f.Add(f.EquipmentId, "Belt", f.NewTemplate());
        var band = f.Add(f.EquipmentId, Options.ArmBand, f.NewTemplate());
        f.Add(band, "main", f.NewTemplate());
        f.Add(f.Pmc.Inventory!.QuestRaidItems!.Value.ToString(), "main", f.NewTemplate());
        await s.Send(Options.SettingsPath, SettingsText.SyncBody(json, Options.All, false, false, true));
        await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
        var taken = JsonNode.Parse(s.SnapshotText()!)!.AsObject();
        var shot = s.ReadSnapshot();
        check(shot is { EndingRaid: false, Health: not null, Skills: not null, Tasks: not null, Gear: not null } &&
              shot.Saved.ToHashSet().SetEquals(Options.All) &&
              shot.Gear!.Slots.Keys.ToHashSet().SetEquals(Options.All.Where(Options.IsGear)) &&
              shot.Gear.Slots[Options.CustomSlots].Count > 0 && shot.Gear.Slots[Options.ArmBand].Count > 1 &&
              shot.Gear.Slots[Options.QuestBag].Count > 0,
            "a snapshot taken with every section on holds health, skills, the quest row and every equipment slot");
        await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
        var marked = JsonNode.Parse(s.SnapshotText()!)!.AsObject();
        check(taken["EndingRaid"]!.GetValue<bool>() == false && marked["EndingRaid"]!.GetValue<bool>(),
            "marking the snapshot turns on the marker");
        check(taken.Select(kv => kv.Key).ToHashSet().SetEquals(marked.Select(kv => kv.Key)),
            "marking the snapshot adds no field and removes none");
        foreach (var (name, value) in taken.Where(kv => kv.Key is not ("EndingRaid" or "Gear")))
            check(JsonNode.DeepEquals(value, marked[name]), $"marking the snapshot leaves {name} as it was taken");
        var gear = taken["Gear"]!.AsObject();
        var markedGear = marked["Gear"]!.AsObject();
        var slots = gear["Slots"]!.AsObject();
        var markedSlots = markedGear["Slots"]!.AsObject();
        check(slots.Count == Options.All.Count(Options.IsGear) &&
              slots.Select(kv => kv.Key).ToHashSet().SetEquals(markedSlots.Select(kv => kv.Key)),
            "marking the snapshot keeps every equipment slot the snapshot holds");
        foreach (var (slot, items) in slots)
            check(JsonNode.DeepEquals(items, markedSlots[slot]),
                $"marking the snapshot leaves the {slot} slot with its contents as they were taken");
        foreach (var (name, value) in gear.Where(kv => kv.Key != "Slots"))
            check(JsonNode.DeepEquals(value, markedGear[name]),
                $"marking the snapshot leaves the equipment's {name} as they were taken");
    }

    // A service of its own for one test: it logs into a recorder instead of the environment's logger.
    private static (RaidRouter Router, RaidStateRouter StateRouter, RecordingTestLogger Log) ServiceLoggingTo(TestEnv env)
    {
        var log = DispatchProxy.Create<ISptLogger<RaidService>, RecordingTestLogger>();
        var service = new RaidService(env.Saves, env.Activity, env.Json, env.Table, env.Locations, env.Health, log);
        return (new RaidRouter(env.Json, service), new RaidStateRouter(env.Json, service), (RecordingTestLogger)(object)log);
    }

    // A marker that cannot be written must cost the raid request nothing.
    private static async Task ServiceSurvivesAFailedMark(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = EndingEnv(json, runtime);
        var (router, stateRouter, log) = ServiceLoggingTo(env);
        var s = await SwitchOn(json, env, standard);
        await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
        var taken = s.SnapshotText();
        string path = Path.Combine(env.Cwd, s.SnapshotPath);
        string[] Temps() => Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp");
        // Both routers of a raid request, as the request goes through them.
        async Task<string> EnterEndingMap()
        {
            string body = MapRules.Start("terminal", transit: true);
            string result = (string?)await router.HandleStaticAsync(RaidStart, body, s.Id, Output) ?? "";
            return (string?)await stateRouter.HandleStaticAsync(RaidStart, body, s.Id, result) ?? "";
        }
        const string report = "Could not mark the PMC snapshot as ending raid. " +
            "This raid will not be restored as an ending raid.";

        // The snapshot is held open, so the marked copy cannot take its place. A temporary file an
        // interrupted attempt left behind goes with the one this attempt wrote.
        var stale = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(stale, "left behind");
        using (File.OpenRead(path))
            check(await EnterEndingMap() == Output && taken == s.SnapshotText() && s.ReadSnapshot() is { EndingRaid: false } &&
                  !File.Exists(s.PendingPath) && !File.Exists(stale) && Temps().Length == 0,
                "a marker that cannot be written holds nothing up: the raid request passes through both routers, the snapshot is as taken, and no pending or temporary file is left, an older one included");
        check(log.Lines.Count == 1 && log.Lines[0].StartsWith("Warning ") &&
                  log.Lines[0].Contains(report, StringComparison.Ordinal),
            "a marker that cannot be written is reported as what it is: the snapshot is not marked and the raid is not restored as an ending raid");

        // A snapshot that cannot be read cannot be marked either.
        File.WriteAllText(path, "{ broken");
        check(await EnterEndingMap() == Output && File.ReadAllText(path) == "{ broken" && !File.Exists(s.PendingPath) &&
                  Temps().Length == 0 && log.Lines.Count == 2 && log.Lines[1].StartsWith("Warning ") &&
                  log.Lines[1].Contains(report, StringComparison.Ordinal),
            "a snapshot that cannot be read stays as it is, the raid request passes through and the same report is logged");

        // The next attempt that marks removes a temporary file an interrupted attempt left behind.
        await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
        var fresh = s.SnapshotText();
        File.WriteAllText(stale, "left behind");
        check(await EnterEndingMap() == Output && s.ReadSnapshot() is { EndingRaid: true } && !File.Exists(stale) &&
                  Temps().Length == 0 && fresh != null && JsonNode.DeepEquals(Unmarked(fresh), Unmarked(s.SnapshotText()!)) &&
                  log.Lines.Count == 3 && log.Lines[2].StartsWith("Info "),
            "the next marking succeeds, adds the marker alone and removes the temporary file an interrupted attempt left behind");

        // So does the next client session, after a server was stopped in the middle of a marking.
        File.WriteAllText(stale, "left behind");
        check(await s.GameStart(Output) == Output && !File.Exists(stale) && Temps().Length == 0,
            "a new client session removes a temporary file an interrupted marking left behind");
    }

    // A session with the ending map entered with the switch on and the ending reached in it.
    private static async Task<Session> PlayEndingRaid(JsonUtil json, TestEnv env, JsonNode standard, EndingStory story,
        Cast cast, MongoId tutorialNote, MongoId otherAchievement)
    {
        var s = env.AddSession(standard);
        EndingCast.Seed(s.Pmc, story, cast);
        s.Pmc.CompletableItems = null;
        s.Pmc.QuestNotes = null;
        s.Pmc.ReadQuestData = null;
        s.Pmc.Achievements = new() { [story.RewardAchievement] = 100, [otherAchievement] = 800 };
        await s.Send(Options.SettingsPath, SettingsText.SyncBody(json, [Options.Quests], false, false, true));
        await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
        await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
        EndingCast.Reach(s.Pmc, story, cast);
        s.Pmc.CompletableItems = new() { [tutorialNote] = true };
        s.Pmc.Achievements![story.RewardAchievement] = 500;
        s.Pmc.Achievements[story.TerminalAchievement] = 600;
        return s;
    }

    private static async Task ServiceRestoresMarkedSnapshot(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        var tutorialNote = new MongoId();
        var otherAchievement = new MongoId();
        using (var env = EndingEnv(json, runtime, story, cast))
        {
            var s = await PlayEndingRaid(json, env, standard, story, cast, tutorialNote, otherAchievement);
            s.Pmc.Skills!.Points = 44;
            var rest = json.Serialize(new { s.Pmc.Health, s.Pmc.Skills, s.Pmc.Inventory });
            await s.End();
            var reply = await s.Restore([Options.Quests]);
            check(SettingsText.Code(reply) == "ok" && s.ReadSnapshot() is { EndingRaid: true } &&
                  QuestSeed.At(s.Pmc, story.End1, QuestStatusEnum.Started, 5, 6) &&
                  QuestSeed.At(s.Pmc, cast.Regular, QuestStatusEnum.Started, 1, 2) &&
                  s.Pmc.Ending is { Current: null, Display: null, Achieved: { Count: 0 } } &&
                  s.Pmc.CompletableItems is { Count: 0 } && s.Pmc.QuestNotes is { Count: 0 } &&
                  s.Pmc.ReadQuestData is { Count: 0 },
                "the service restores a marked snapshot whole: ending quests, the ending and the story state");
            check(s.Pmc.Achievements!.Count == 2 && s.Pmc.Achievements[story.RewardAchievement] == 100 &&
                  s.Pmc.Achievements[otherAchievement] == 800 &&
                  !s.Pmc.Achievements.ContainsKey(story.TerminalAchievement),
                "the service returns the ending achievements to the captured ones and leaves the other achievements");
            check(s.Pmc.Skills!.Points == 44 &&
                  rest == json.Serialize(new { s.Pmc.Health, s.Pmc.Skills, s.Pmc.Inventory }),
                "restoring the quest row of a marked snapshot leaves health, skills and inventory as they are");
        }

        using (var env = EndingEnv(json, runtime, story, cast))
        {
            var s = await PlayEndingRaid(json, env, standard, story, cast, tutorialNote, otherAchievement);
            await s.Send(Options.SettingsPath, SettingsText.SyncBody(json, [Options.Quests], false, false, false));
            await s.End();
            var reply = await s.Restore([Options.Quests]);
            check(SettingsText.Code(reply) == "ok" && s.ReadSnapshot() is { EndingRaid: true } &&
                  QuestSeed.Moved(s.Pmc, story.End1, QuestStatusEnum.Success, 5, 6) &&
                  s.Pmc.CompletableItems![tutorialNote] &&
                  s.Pmc.Ending is { Current: var current, Achieved.Count: 1 } && current == story.A,
                "once the switch is off, the service leaves the ending and the story state of a marked snapshot alone");
            check(s.Pmc.Achievements![story.RewardAchievement] == 500 &&
                  s.Pmc.Achievements[story.TerminalAchievement] == 600,
                "once the switch is off, the service leaves the ending achievements of a marked snapshot alone");
        }
    }

    private static async Task SettingsCarryTheSwitch(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        // Synced and saved with the profile; a fresh service reads it back.
        using (var env = EndingEnv(json, runtime))
        {
            var s = await SwitchOn(json, env, standard);
            var saved = JsonNode.Parse(File.ReadAllText(s.SettingsPath))!;
            check(saved[Options.RestoreEnding]!.GetValue<bool>() &&
                  saved[Options.RestoreCompletedQuests]!.GetValue<bool>() == false,
                "settings sync stores the ending switch on next to the completed-quest switch off");
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            env.RestartService();
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(s.ReadSnapshot() is { EndingRaid: true },
                "a fresh service reads the ending switch back from the settings saved with the profile");
        }

        using (var env = EndingEnv(json, runtime))
        {
            var s = env.AddSession(standard);
            var reply = await s.Send(Options.SettingsPath,
                SettingsText.SyncBody(json, [Options.Health], false, false, null));
            var saved = JsonNode.Parse(File.ReadAllText(s.SettingsPath))!;
            check(SettingsText.Code(reply) == "ok" && saved[Options.RestoreEnding]!.GetValue<bool>() == false,
                "a settings request without the ending switch is accepted and has it off");
            foreach (var (name, body) in new (string, string)[]
                     {
                         ("SaveOnTransit", SettingsText.SyncBody(json, [Options.Health], null, false, true)),
                         ("RestoreCompletedQuests", SettingsText.SyncBody(json, [Options.Health], false, null, true))
                     })
            {
                var before = File.ReadAllText(s.SettingsPath);
                var rejected = await s.Send(Options.SettingsPath, body);
                check(SettingsText.Code(rejected) == "config" && before == File.ReadAllText(s.SettingsPath),
                    $"a settings request without {name} is still refused and leaves the saved settings as they were");
            }
        }

        // An old settings file, written without the ending switch.
        var story = new EndingStory();
        var cast = new Cast(new MongoId(), new MongoId());
        using (var env = EndingEnv(json, runtime, story, cast))
        {
            var s = env.AddSession(standard);
            EndingCast.Seed(s.Pmc, story, cast);
            Directory.CreateDirectory(Path.GetDirectoryName(s.SettingsPath)!);
            File.WriteAllText(s.SettingsPath, json.Serialize(new
            {
                SaveOnTransit = false, RestoreCompletedQuests = false,
                Capture = Options.All.ToDictionary(k => k, k => k == Options.Quests)
            })!);
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            QuestSeed.Move(s.Pmc, cast.Regular, QuestStatusEnum.Success);
            await s.End();
            var reply = await s.Restore([Options.Quests]);
            check(taken != null && taken == s.SnapshotText() && SettingsText.Code(reply) == "ok" &&
                  QuestSeed.Moved(s.Pmc, cast.Regular, QuestStatusEnum.Success, 1, 2),
                "an old settings file without the ending switch has it off: nothing is marked and completed quests are kept");
        }

        // The local config stands in when no settings were synced.
        using (var env = EndingEnv(json, runtime))
        {
            env.WriteRawConfig(SettingsText.Config([Options.Health], [Options.Health], false, false,
                Options.RestoreEnding + " = true"));
            var s = env.AddSession(standard);
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(s.ReadSnapshot() is { EndingRaid: true }, "the local config turns the switch on");
        }
        using (var env = EndingEnv(json, runtime))
        {
            env.WriteRawConfig(SettingsText.Config([Options.Health], [Options.Health], false, false));
            var s = env.AddSession(standard);
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            check(taken != null && taken == s.SnapshotText() && s.ReadSnapshot() is { EndingRaid: false },
                "an old local config without the ending switch has it off");
        }
        foreach (var (kind, line) in new (string, string)[]
                 {
                     ("an invalid", Options.RestoreEnding + " = maybe"),
                     ("a repeated", Options.RestoreEnding + " = true\n" + Options.RestoreEnding + " = false")
                 })
        {
            using var env = EndingEnv(json, runtime);
            env.WriteRawConfig(SettingsText.Config([Options.Health], [Options.Health], false, false));
            var s = env.AddSession(standard);
            await s.Send(RaidStart, MapRules.Start("shoreline"), Output);
            var taken = s.SnapshotText();
            env.WriteRawConfig(SettingsText.Config([Options.Health], [Options.Health], false, false, line));
            var transit = await s.Send(RaidStart, MapRules.Start("terminal", transit: true), Output);
            await s.End();
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.Health]);
            check(transit == Output && taken == s.SnapshotText() && !File.Exists(s.PendingPath) &&
                  SettingsText.Code(reply) == "config" && before == json.Serialize(s.Fixture.Profile),
                $"{kind} ending switch in the local config marks no snapshot, saves none and refuses a restore");
        }
    }
}

// Keeps every line the service logs and fails the test on an error, as the logger of the other tests does.
public class RecordingTestLogger : DispatchProxy
{
    public List<string> Lines { get; } = [];

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name is "Error" or "Critical") throw args![1] as Exception ?? new Exception((string)args[0]!);
        Lines.Add(method.Name + " " + args![0]);
        return null;
    }
}
