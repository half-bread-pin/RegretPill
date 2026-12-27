using System.Reflection;
using System.Text.Json.Nodes;
using Mono.Cecil;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers.Static;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Profile;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;
using Path = System.IO.Path;

namespace RegretPill.Tests;

internal static class FikaTests
{
    private const string Output = "output-sentinel";

    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, string clientPath,
        Action<bool, string> check)
    {
        var previous = Directory.GetCurrentDirectory();
        var template = JsonNode.Parse(standard.ToJsonString())!;
        try
        {
            await SettingsSync(json, template, runtime, check);
            await InvalidSettings(json, template, runtime, check);
            await SyncedCapture(json, template, runtime, check);
            await SessionIsolation(json, template, runtime, check);
            await RestoreCompletedQuestSettings(json, template, runtime, check);
            await SettingsPersistence(json, template, runtime, check);
            await SyncedRestoreSelection(json, template, runtime, check);
            await CorruptSettingsFallback(json, template, runtime, check);
            await RaidGuard(json, template, runtime, check);
            await FikaPassiveRouting(json, template, runtime, check);
            await FikaRaidLifecycle(json, template, runtime, check);
            await RouteRegistration(json, template, runtime, check);
            ClientContract(runtime, clientPath, check);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    private static string? Code(string reply) => JsonNode.Parse(reply)?["Code"]?.GetValue<string>();

    private static async Task SettingsSync(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        var s = env.AddSession(template);
        var reply = await s.Sync([Options.Health, Options.Skills], false, Output);
        check(reply == "{\"Code\":\"ok\"}", "valid settings sync returns Code ok without echoing output");
        var exists = File.Exists(s.SettingsPath);
        var node = exists ? JsonNode.Parse(File.ReadAllText(s.SettingsPath))! : null;
        var capture = node?["Capture"] as JsonObject;
        check(exists && node?["SaveOnTransit"]?.GetValue<bool>() == false &&
              node?["RestoreCompletedQuests"]?.GetValue<bool>() == false &&
              capture != null && capture.Count == Options.All.Count &&
              capture.Select(kv => kv.Key).ToHashSet().SetEquals(Options.All) &&
              capture["Health"]!.GetValue<bool>() && capture["Skills"]!.GetValue<bool>() &&
              !capture["Backpack"]!.GetValue<bool>(),
            "settings sync persists full capture map, transit and completed-quest flags under the session path");
    }

    private static async Task InvalidSettings(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        var s = env.AddSession(template);
        await s.Sync([Options.Health], true);
        var before = File.ReadAllText(s.SettingsPath);

        Dictionary<string, bool> All() => Options.All.ToDictionary(k => k, _ => true);
        var missingKey = All();
        missingKey.Remove(Options.Skills);
        var extraKey = All();
        extraKey["UnknownOption"] = true;
        var unknownReplacement = All();
        unknownReplacement.Remove("Backpack");
        unknownReplacement["UnknownOption"] = true;
        var wrongCase = All();
        wrongCase.Remove(Options.Health);
        wrongCase["health"] = true;

        var cases = new (string Name, string Body)[]
        {
            ("missing SaveOnTransit", env.SettingsBodyRaw(All(), null)),
            ("missing RestoreCompletedQuests", json.Serialize(new { Capture = All(), SaveOnTransit = true })!),
            ("missing Capture", env.SettingsBodyRaw(null, true)),
            ("empty payload", "{}"),
            ("missing an option key", env.SettingsBodyRaw(missingKey, true)),
            ("extra unknown option key", env.SettingsBodyRaw(extraKey, true)),
            ("unknown option replacing a valid key", env.SettingsBodyRaw(unknownReplacement, true)),
            ("wrong-case option key", env.SettingsBodyRaw(wrongCase, true)),
            ("empty capture object", env.SettingsBodyRaw([], true))
        };
        foreach (var (name, body) in cases)
        {
            var reply = await s.Send(Options.SettingsPath, body, Output);
            check(Code(reply) == "config" && File.ReadAllText(s.SettingsPath) == before,
                "invalid settings rejected without overwriting: " + name);
        }

        var emptyId = await env.Send(default(MongoId), Options.SettingsPath,
            env.SettingsBody([Options.Health, Options.Skills], false), Output);
        check(Code(emptyId) == "config", "settings sync with empty session id returns config");
    }

    private static async Task SyncedCapture(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.DeleteConfig();
        var a = env.AddSession(template);
        var syncA = await a.Sync([Options.Health, Options.Skills], false);
        var startA = await a.Start("Pmc", Output);
        check(Code(syncA) == "ok" && startA == Output && a.Exists && !File.Exists(a.PendingPath),
            "synced settings capture works with missing cfg and passes raid output through");
        var shotA = a.ReadSnapshot();
        check(shotA != null && shotA.Saved.ToHashSet().SetEquals([Options.Health, Options.Skills]) &&
              shotA.Health != null && shotA.Skills != null && shotA.Gear == null && shotA.Tasks == null,
            "synced capture keys select exactly the saved snapshot sections");

        env.WriteConfig([], [], false);
        var b = env.AddSession(template);
        await b.Sync([Options.Skills], false);
        var startB = await b.Start("Pmc", Output);
        var shotB = b.ReadSnapshot();
        check(startB == Output && shotB != null &&
              shotB.Saved.ToHashSet().SetEquals([Options.Skills]) &&
              shotB.Skills != null && shotB.Health == null && shotB.Gear == null && shotB.Tasks == null,
            "synced capture overrides valid cfg that has all capture off");

        env.WriteConfig(Options.All, Options.All, false);
        var c = env.AddSession(template);
        var syncC = await c.Sync([], false);
        var startC = await c.Start("Pmc", Output);
        var shotC = c.ReadSnapshot();
        check(Code(syncC) == "ok" && startC == Output && c.Exists &&
              shotC != null && shotC.Saved.Length == 0 &&
              shotC.Health == null && shotC.Skills == null && shotC.Gear == null && shotC.Tasks == null,
            "synced all-false capture ignores all-true cfg and stores an empty snapshot");
        c.Pmc.Skills!.Points = 314;
        await c.End();
        var restoreC = await c.Restore([Options.Health, Options.Skills]);
        check(Code(restoreC) == "empty" && c.Pmc.Skills.Points == 314,
            "empty synced capture snapshot restores nothing and cfg restore is not used");
    }

    private static async Task SessionIsolation(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Options.Health], [Options.Health], false);
        var a = env.AddSession(template);
        var b = env.AddSession(template);
        var c = env.AddSession(template);
        await a.Sync([Options.Health, Options.Skills], false);
        await b.Sync([Options.Skills], false);
        await a.Start("Pmc");
        await b.Start("Pmc");
        await c.Start("Pmc");
        var shotA = a.ReadSnapshot();
        var shotB = b.ReadSnapshot();
        var shotC = c.ReadSnapshot();
        check(shotA != null && shotA.Saved.ToHashSet().SetEquals([Options.Health, Options.Skills]),
            "isolated session A captures only its synced Health and Skills");
        check(shotB != null && shotB.Saved.ToHashSet().SetEquals([Options.Skills]),
            "isolated session B captures only its synced Skills");
        check(shotC != null && !File.Exists(c.SettingsPath) &&
              shotC.Saved.ToHashSet().SetEquals([Options.Health]),
            "isolated session C without synced settings falls back to cfg capture");
    }

    private static async Task RestoreCompletedQuestSettings(JsonUtil json, JsonNode template,
        string runtime, Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            var s = env.AddSession(template);
            var falseReply = await s.Sync([Options.Quests], false, "", restoreCompletedQuests: false);
            var falseNode = JsonNode.Parse(File.ReadAllText(s.SettingsPath))!;
            check(Code(falseReply) == "ok" &&
                  falseNode["RestoreCompletedQuests"]?.GetValue<bool>() == false,
                "settings sync persists RestoreCompletedQuests false");
            var trueReply = await s.Sync([Options.Quests], false, "", restoreCompletedQuests: true);
            var trueNode = JsonNode.Parse(File.ReadAllText(s.SettingsPath))!;
            check(Code(trueReply) == "ok" &&
                  trueNode["RestoreCompletedQuests"]?.GetValue<bool>() == true,
                "settings sync persists RestoreCompletedQuests true");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests], [Options.Quests], false, restoreCompletedQuests: true);
            var a = env.AddSession(template);
            var b = env.AddSession(template);
            var seedA = SeedQuests(a);
            var seedB = SeedQuests(b);
            await a.Sync([Options.Quests], false, "", restoreCompletedQuests: false);
            await b.Sync([Options.Quests], false, "", restoreCompletedQuests: true);
            await a.Start("Pmc");
            await b.Start("Pmc");
            await a.End();
            await b.End();
            FinishQuests(a, seedA);
            FinishQuests(b, seedB);
            var replyA = await a.Restore([Options.Quests]);
            var replyB = await b.Restore([Options.Quests]);
            check(Code(replyA) == "ok" && KeepsFinishedQuest(a, seedA),
                "synced RestoreCompletedQuests false keeps newly completed quests on restore");
            check(Code(replyB) == "ok" && RevertsFinishedQuest(b, seedB),
                "synced RestoreCompletedQuests true reverts newly completed quests on the same server");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests], [Options.Quests], false);
            var s = env.AddSession(template);
            var seed = SeedQuests(s);
            await s.Start("Pmc");
            await s.End();
            FinishQuests(s, seed);
            var reply = await s.Restore([Options.Quests]);
            check(Code(reply) == "ok" && KeepsFinishedQuest(s, seed),
                "local config without RestoreCompletedQuests defaults to keeping completed quests");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests], [Options.Quests], false, restoreCompletedQuests: true);
            var s = env.AddSession(template);
            var seed = SeedQuests(s);
            await s.Start("Pmc");
            await s.End();
            FinishQuests(s, seed);
            var reply = await s.Restore([Options.Quests]);
            check(Code(reply) == "ok" && RevertsFinishedQuest(s, seed),
                "local config RestoreCompletedQuests true reverts completed quests and removes added quests");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Quests], [Options.Quests], false, restoreCompletedQuests: true);
            var s = env.AddSession(template);
            var seed = SeedQuests(s);
            await s.Start("Pmc");
            await s.End();
            FinishQuests(s, seed);
            await env.Saves.SaveProfileAsync(s.Id);
            var valid = File.ReadAllText(env.ConfigPath);
            var memoryBefore = json.Serialize(s.Fixture.Profile);
            var diskBefore = File.ReadAllText(ProfileFile(env, s));
            var flagLine = $"{Options.RestoreCompletedQuests} = true";

            async Task CheckConfigRejected(string description)
            {
                var reply = await s.Restore([Options.Quests]);
                check(Code(reply) == "config" && json.Serialize(s.Fixture.Profile) == memoryBefore &&
                      File.ReadAllText(ProfileFile(env, s)) == diskBefore,
                    description);
            }

            env.WriteRawConfig(valid.Replace(flagLine,
                $"{Options.RestoreCompletedQuests} = not-a-bool"));
            await CheckConfigRejected("invalid RestoreCompletedQuests value blocks restore without mutation");

            env.WriteRawConfig(valid.Replace(flagLine,
                $"{Options.RestoreCompletedQuests} = true\n{Options.RestoreCompletedQuests} = false"));
            await CheckConfigRejected("repeated RestoreCompletedQuests entry blocks restore without mutation");

            env.WriteRawConfig("[General]\nLanguage = English\n" + flagLine +
                "\n[Capture]\nHealth = true\n[Restore]\nHealth = true\n");
            await CheckConfigRejected("incomplete capture and restore sections still block restore without mutation");
        }
    }

    private static string ProfileFile(TestEnv env, Session s) =>
        Path.Combine(env.Cwd, "user", "profiles", s.Id.ToString() + ".json");

    private sealed record QuestSeed(MongoId StartedId, MongoId OtherId, MongoId AbsentSuccessId,
        MongoId AbsentStartedId, MongoId RepId, MongoId ToFailId, MongoId WasSuccessId,
        MongoId CounterId, MongoId GhostCounterId);

    private static QuestSeed SeedQuests(Session s)
    {
        var started = NewQuest(QuestStatusEnum.Started, "stage");
        started.StatusTimers = new()
        {
            [QuestStatusEnum.Started] = 1, [QuestStatusEnum.AvailableForFinish] = 99
        };
        started.ExtensionData!["modQuestField"] = "capture";
        var other = NewQuest(QuestStatusEnum.Started, "other-stage");
        other.StatusTimers = new() { [QuestStatusEnum.Started] = 2 };
        other.ExtensionData!["modQuestField"] = "capture-other";
        var rep = NewQuest(QuestStatusEnum.Started, "rep-stage");
        rep.StatusTimers = new()
        {
            [QuestStatusEnum.Started] = 3, [QuestStatusEnum.AvailableForFinish] = 4
        };
        rep.ExtensionData!["modQuestField"] = "capture-rep";
        var toFail = NewQuest(QuestStatusEnum.Started, "fail-stage");
        toFail.StatusTimers = new()
        {
            [QuestStatusEnum.Started] = 5, [QuestStatusEnum.AvailableForFinish] = 6
        };
        toFail.ExtensionData!["modQuestField"] = "capture-fail";
        var wasSuccess = NewQuest(QuestStatusEnum.Success, "success-stage");
        wasSuccess.StatusTimers = new() { [QuestStatusEnum.Success] = 9 };
        wasSuccess.ExtensionData!["modQuestField"] = "capture-success";
        s.Pmc.Quests = [started, other, rep, toFail, wasSuccess];
        s.Pmc.RepeatableQuests = [Group("Daily_Server", rep, "Pmc")];
        s.RegisterQuestTemplate(started.QId);
        s.RegisterQuestTemplate(other.QId);
        s.RegisterQuestTemplate(toFail.QId);
        s.RegisterQuestTemplate(wasSuccess.QId);
        var startedCounter = new TaskConditionCounter { Id = new MongoId(), SourceId = started.QId, Value = 2 };
        var ghostCounter = new TaskConditionCounter { Id = new MongoId(), SourceId = started.QId, Value = 3 };
        var otherCounter = new TaskConditionCounter { Id = new MongoId(), SourceId = other.QId, Value = 4 };
        var repCounter = new TaskConditionCounter { Id = new MongoId(), SourceId = rep.QId, Value = 6 };
        var failCounter = new TaskConditionCounter { Id = toFail.QId, SourceId = toFail.QId, Value = 5 };
        var successCounter = new TaskConditionCounter { Id = wasSuccess.QId, SourceId = wasSuccess.QId, Value = 7 };
        s.Pmc.TaskConditionCounters = new()
        {
            [startedCounter.Id.GetValueOrDefault()] = startedCounter,
            [ghostCounter.Id.GetValueOrDefault()] = ghostCounter,
            [otherCounter.Id.GetValueOrDefault()] = otherCounter,
            [repCounter.Id.GetValueOrDefault()] = repCounter,
            [failCounter.Id.GetValueOrDefault()] = failCounter,
            [successCounter.Id.GetValueOrDefault()] = successCounter
        };
        s.Pmc.Variables = new()
        {
            [started.QId] = 11, [other.QId] = 12, [rep.QId] = 13,
            [toFail.QId] = 14, [wasSuccess.QId] = 15
        };
        return new QuestSeed(started.QId, other.QId, new MongoId(), new MongoId(), rep.QId,
            toFail.QId, wasSuccess.QId, startedCounter.Id.GetValueOrDefault(),
            ghostCounter.Id.GetValueOrDefault());
    }

    private static QuestStatus NewQuest(QuestStatusEnum status, params string[] conditions) => new()
    {
        QId = new MongoId(), StartTime = 1, Status = status,
        StatusTimers = new() { [status] = 1 }, CompletedConditions = conditions.ToList()
    };

    private static void FinishQuests(Session s, QuestSeed seed)
    {
        var started = s.Pmc.Quests!.Single(q => q.QId == seed.StartedId);
        started.Status = QuestStatusEnum.Success;
        started.StatusTimers = new() { [QuestStatusEnum.Success] = 555 };
        started.CompletedConditions = ["done"];
        started.ExtensionData!["modQuestField"] = "current";
        s.Pmc.TaskConditionCounters![seed.CounterId].Value = 7;
        s.Pmc.TaskConditionCounters.Remove(seed.GhostCounterId);
        var added = new TaskConditionCounter { Id = new MongoId(), SourceId = seed.StartedId, Value = 44 };
        s.Pmc.TaskConditionCounters[added.Id.GetValueOrDefault()] = added;
        s.Pmc.Variables![seed.StartedId] = 19;

        var other = s.Pmc.Quests!.Single(q => q.QId == seed.OtherId);
        other.Status = QuestStatusEnum.Fail;
        other.StatusTimers = new() { [QuestStatusEnum.Fail] = 77 };
        other.CompletedConditions = ["changed"];
        other.ExtensionData!["modQuestField"] = "other-current";
        s.Pmc.TaskConditionCounters.Values.Single(c => c.SourceId == seed.OtherId).Value = 8;
        s.Pmc.Variables[seed.OtherId] = 99;

        var lateSuccess = NewQuest(QuestStatusEnum.Success, "late");
        lateSuccess.QId = seed.AbsentSuccessId;
        lateSuccess.StatusTimers = new() { [QuestStatusEnum.Success] = 66 };
        s.Pmc.Quests!.Add(lateSuccess);
        s.Pmc.TaskConditionCounters[seed.AbsentSuccessId] =
            new() { Id = seed.AbsentSuccessId, SourceId = seed.AbsentSuccessId, Value = 55 };
        s.Pmc.Variables[seed.AbsentSuccessId] = 55;

        var lateStarted = NewQuest(QuestStatusEnum.Started, "late-started");
        lateStarted.QId = seed.AbsentStartedId;
        lateStarted.StatusTimers = new() { [QuestStatusEnum.Started] = 2 };
        s.Pmc.Quests!.Add(lateStarted);
        s.Pmc.TaskConditionCounters[seed.AbsentStartedId] =
            new() { Id = seed.AbsentStartedId, SourceId = seed.AbsentStartedId, Value = 56 };
        s.Pmc.Variables[seed.AbsentStartedId] = 56;

        var rep = s.Pmc.Quests!.Single(q => q.QId == seed.RepId);
        rep.Status = QuestStatusEnum.Success;
        rep.StatusTimers = new() { [QuestStatusEnum.Success] = 444 };
        rep.CompletedConditions = ["rep-done"];
        rep.ExtensionData!["modQuestField"] = "rep-current";
        var repEntry = Entry(s.Pmc, seed.RepId);
        repEntry.QuestStatus!.Status = 5;
        repEntry.SptStatus = QuestStatusEnum.Success;
        s.Pmc.TaskConditionCounters.Values.Single(c => c.SourceId == seed.RepId).Value = 9;
        s.Pmc.Variables[seed.RepId] = 29;

        var toFail = s.Pmc.Quests!.Single(q => q.QId == seed.ToFailId);
        toFail.Status = QuestStatusEnum.Fail;
        toFail.StatusTimers = new() { [QuestStatusEnum.Fail] = 88 };
        toFail.CompletedConditions = ["fail-current"];
        toFail.ExtensionData!["modQuestField"] = "fail-current";
        s.Pmc.TaskConditionCounters[seed.ToFailId].Value = 10;
        s.Pmc.Variables[seed.ToFailId] = 24;

        var wasSuccess = s.Pmc.Quests!.Single(q => q.QId == seed.WasSuccessId);
        wasSuccess.Status = QuestStatusEnum.Fail;
        wasSuccess.StatusTimers = new() { [QuestStatusEnum.Fail] = 91 };
        wasSuccess.CompletedConditions = ["success-current"];
        wasSuccess.ExtensionData!["modQuestField"] = "success-current";
        s.Pmc.TaskConditionCounters[seed.WasSuccessId].Value = 11;
        s.Pmc.Variables[seed.WasSuccessId] = 25;
    }

    private static bool KeepsFinishedQuest(Session s, QuestSeed seed)
    {
        var quests = s.Pmc.Quests!;
        var started = quests.Single(q => q.QId == seed.StartedId);
        var other = quests.Single(q => q.QId == seed.OtherId);
        var rep = quests.Single(q => q.QId == seed.RepId);
        var repEntry = Entry(s.Pmc, seed.RepId);
        var late = quests.Single(q => q.QId == seed.AbsentSuccessId);
        var toFail = quests.Single(q => q.QId == seed.ToFailId);
        var wasSuccess = quests.Single(q => q.QId == seed.WasSuccessId);
        return started.Status == QuestStatusEnum.Success &&
               started.StatusTimers![QuestStatusEnum.Success] == 555 &&
               started.StatusTimers.Count == 1 &&
               started.CompletedConditions!.Single() == "done" &&
               started.ExtensionData!["modQuestField"]?.ToString() == "current" &&
               s.Pmc.TaskConditionCounters![seed.CounterId].Value == 7 &&
               !s.Pmc.TaskConditionCounters.ContainsKey(seed.GhostCounterId) &&
               s.Pmc.TaskConditionCounters.Values.Any(c => c.SourceId == seed.StartedId && c.Value == 44) &&
               s.Pmc.Variables![seed.StartedId] == 19 &&
               rep.Status == QuestStatusEnum.Success &&
               rep.StatusTimers![QuestStatusEnum.Success] == 444 &&
               rep.CompletedConditions!.Single() == "rep-done" &&
               rep.ExtensionData!["modQuestField"]?.ToString() == "rep-current" &&
               repEntry.QuestStatus!.Status == 5 &&
               repEntry.SptStatus == QuestStatusEnum.Success &&
               s.Pmc.TaskConditionCounters.Values.Single(c => c.SourceId == seed.RepId).Value == 9 &&
               s.Pmc.Variables[seed.RepId] == 29 &&
               late.Status == QuestStatusEnum.Success &&
               late.CompletedConditions!.Single() == "late" &&
               s.Pmc.TaskConditionCounters.Values.Any(c =>
                   c.SourceId == seed.AbsentSuccessId && c.Value == 55) &&
               s.Pmc.Variables[seed.AbsentSuccessId] == 55 &&
               quests.All(q => q.QId != seed.AbsentStartedId) &&
               s.Pmc.TaskConditionCounters.Values.All(c => c.SourceId != seed.AbsentStartedId) &&
               !s.Pmc.Variables.ContainsKey(seed.AbsentStartedId) &&
               other.Status == QuestStatusEnum.Started &&
               other.StatusTimers![QuestStatusEnum.Started] == 2 &&
               other.CompletedConditions!.Single() == "other-stage" &&
               other.ExtensionData!["modQuestField"]?.ToString() == "capture-other" &&
               s.Pmc.TaskConditionCounters.Values.Single(c => c.SourceId == seed.OtherId).Value == 4 &&
               s.Pmc.Variables[seed.OtherId] == 12 &&
               toFail.Status == QuestStatusEnum.Started &&
               toFail.StatusTimers![QuestStatusEnum.Started] == 5 &&
               toFail.StatusTimers[QuestStatusEnum.AvailableForFinish] == 6 &&
               toFail.CompletedConditions!.Single() == "fail-stage" &&
               toFail.ExtensionData!["modQuestField"]?.ToString() == "capture-fail" &&
               s.Pmc.TaskConditionCounters[seed.ToFailId].Value == 5 &&
               s.Pmc.Variables[seed.ToFailId] == 14 &&
               wasSuccess.Status == QuestStatusEnum.Success &&
               wasSuccess.StatusTimers![QuestStatusEnum.Success] == 9 &&
               wasSuccess.CompletedConditions!.Single() == "success-stage" &&
               wasSuccess.ExtensionData!["modQuestField"]?.ToString() == "capture-success" &&
               s.Pmc.TaskConditionCounters[seed.WasSuccessId].Value == 7 &&
               s.Pmc.Variables[seed.WasSuccessId] == 15;
    }

    private static bool RevertsFinishedQuest(Session s, QuestSeed seed)
    {
        var quests = s.Pmc.Quests!;
        var started = quests.Single(q => q.QId == seed.StartedId);
        var other = quests.Single(q => q.QId == seed.OtherId);
        var rep = quests.Single(q => q.QId == seed.RepId);
        var repEntry = Entry(s.Pmc, seed.RepId);
        var toFail = quests.Single(q => q.QId == seed.ToFailId);
        var wasSuccess = quests.Single(q => q.QId == seed.WasSuccessId);
        return started.Status == QuestStatusEnum.Started &&
               started.StatusTimers![QuestStatusEnum.Started] == 1 &&
               started.StatusTimers[QuestStatusEnum.AvailableForFinish] == 99 &&
               started.CompletedConditions!.Single() == "stage" &&
               started.ExtensionData!["modQuestField"]?.ToString() == "capture" &&
               s.Pmc.TaskConditionCounters![seed.CounterId].Value == 2 &&
               s.Pmc.TaskConditionCounters.ContainsKey(seed.GhostCounterId) &&
               s.Pmc.TaskConditionCounters[seed.GhostCounterId].Value == 3 &&
               s.Pmc.TaskConditionCounters.Values.All(c =>
                   !(c.SourceId == seed.StartedId && c.Value == 44)) &&
               s.Pmc.Variables![seed.StartedId] == 11 &&
               rep.Status == QuestStatusEnum.Started &&
               rep.StatusTimers![QuestStatusEnum.Started] == 3 &&
               rep.StatusTimers[QuestStatusEnum.AvailableForFinish] == 4 &&
               rep.CompletedConditions!.Single() == "rep-stage" &&
               rep.ExtensionData!["modQuestField"]?.ToString() == "capture-rep" &&
               repEntry.QuestStatus!.Status == 2 &&
               repEntry.SptStatus == QuestStatusEnum.Started &&
               s.Pmc.TaskConditionCounters.Values.Single(c => c.SourceId == seed.RepId).Value == 6 &&
               s.Pmc.Variables[seed.RepId] == 13 &&
               quests.All(q => q.QId != seed.AbsentSuccessId) &&
               quests.All(q => q.QId != seed.AbsentStartedId) &&
               s.Pmc.TaskConditionCounters.Values.All(c => c.SourceId != seed.AbsentSuccessId) &&
               s.Pmc.TaskConditionCounters.Values.All(c => c.SourceId != seed.AbsentStartedId) &&
               !s.Pmc.Variables.ContainsKey(seed.AbsentSuccessId) &&
               !s.Pmc.Variables.ContainsKey(seed.AbsentStartedId) &&
               other.Status == QuestStatusEnum.Started &&
               other.StatusTimers![QuestStatusEnum.Started] == 2 &&
               other.CompletedConditions!.Single() == "other-stage" &&
               other.ExtensionData!["modQuestField"]?.ToString() == "capture-other" &&
               s.Pmc.TaskConditionCounters.Values.Single(c => c.SourceId == seed.OtherId).Value == 4 &&
               s.Pmc.Variables[seed.OtherId] == 12 &&
               toFail.Status == QuestStatusEnum.Started &&
               toFail.StatusTimers![QuestStatusEnum.Started] == 5 &&
               toFail.StatusTimers[QuestStatusEnum.AvailableForFinish] == 6 &&
               toFail.CompletedConditions!.Single() == "fail-stage" &&
               toFail.ExtensionData!["modQuestField"]?.ToString() == "capture-fail" &&
               s.Pmc.TaskConditionCounters[seed.ToFailId].Value == 5 &&
               s.Pmc.Variables[seed.ToFailId] == 14 &&
               wasSuccess.Status == QuestStatusEnum.Success &&
               wasSuccess.StatusTimers![QuestStatusEnum.Success] == 9 &&
               wasSuccess.CompletedConditions!.Single() == "success-stage" &&
               wasSuccess.ExtensionData!["modQuestField"]?.ToString() == "capture-success" &&
               s.Pmc.TaskConditionCounters[seed.WasSuccessId].Value == 7 &&
               s.Pmc.Variables[seed.WasSuccessId] == 15;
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

    private static async Task SettingsPersistence(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        var s = env.AddSession(template);
        s.Pmc.Skills!.Points = 10;
        var sync = await s.Sync([Options.Health, Options.Skills], false);
        env.DeleteConfig();
        check(Code(sync) == "ok" && File.Exists(s.SettingsPath) && !File.Exists(env.ConfigPath),
            "synced settings persist on disk without a cfg file");
        env.RestartService();
        var start = await s.Start("Pmc", Output);
        var shot = s.ReadSnapshot();
        check(start == Output && shot != null &&
              shot.Saved.ToHashSet().SetEquals([Options.Health, Options.Skills]) &&
              shot.Skills != null && shot.Health != null,
            "fresh service captures from persisted synced settings with no cfg file");
        s.Pmc.Skills.Points = 77;
        env.WriteRawConfig("[Capture]\nHealth = invalid\n");
        env.RestartService();
        var restore = await s.Restore([Options.Health, Options.Skills]);
        check(Code(restore) == "ok" && s.Pmc.Skills.Points == 10,
            "fresh service restores per persisted synced settings despite corrupt cfg");
    }

    private static async Task SyncedRestoreSelection(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        var a = env.AddSession(template);
        a.Pmc.Skills!.Points = 10;
        a.Pmc.Health!.Energy!.Current = 70;
        await a.Sync([Options.Health, Options.Skills], false);
        await a.Start("Pmc");
        var shotA = a.ReadSnapshot();
        check(shotA != null && shotA.Saved.ToHashSet().SetEquals([Options.Health, Options.Skills]),
            "synced capture saves Health and Skills before restore selection checks");
        a.Pmc.Skills.Points = 55;
        a.Pmc.Health.Energy.Current = 15;
        var resync = await a.Sync([Options.Skills], false);
        await a.End();
        env.WriteRawConfig("[Capture]\nHealth = invalid\n");
        var replyA = await a.Restore([Options.Health, Options.Skills]);
        check(Code(resync) == "ok" && Code(replyA) == "ok",
            "synced restore succeeds and ignores a corrupt cfg file");
        check(a.Pmc.Skills.Points == 10 && a.Pmc.Health.Energy.Current == 15,
            "synced restore applies only synced capture keys and leaves other keys modified");

        var b = env.AddSession(template);
        b.Pmc.Skills!.Points = 20;
        b.Pmc.Health!.Energy!.Current = 60;
        await b.Sync([Options.Skills], false);
        await b.Start("Pmc");
        b.Pmc.Skills.Points = 99;
        b.Pmc.Health.Energy.Current = 11;
        await b.Sync([Options.Health, Options.Skills], false);
        await b.End();
        var replyB = await b.Restore([Options.Health, Options.Skills]);
        check(Code(replyB) == "partial",
            "synced restore returns partial when a synced key was not captured");
        check(b.Pmc.Skills.Points == 20 && b.Pmc.Health.Energy.Current == 11,
            "partial synced restore applies captured key and leaves uncaptured key untouched");
    }

    private static async Task CorruptSettingsFallback(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        // Malformed synced settings fail closed even with an all-true cfg fallback available.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(Options.All, Options.All, false);
            var a = env.AddSession(template);
            a.Pmc.Skills!.Points = 66;
            a.Pmc.Health!.Energy!.Current = 44;
            await a.Start("Pmc");
            await a.End();
            var snapshotBefore = a.SnapshotText();
            a.Pmc.Skills.Points = 77;
            a.Pmc.Health.Energy.Current = 5;
            Directory.CreateDirectory(Path.GetDirectoryName(a.SettingsPath)!);
            File.WriteAllText(a.SettingsPath, "{ broken json");
            env.RestartService();
            var startA = await a.Start("Pmc", Output);
            check(startA == Output && File.Exists(a.PendingPath) &&
                  a.SnapshotText() == snapshotBefore &&
                  a.Pmc.Skills.Points == 77 && a.Pmc.Health.Energy.Current == 5,
                "malformed settings fail closed: start passes through without overwriting the snapshot");
            await a.End();
            var gameOut = await a.GameStart(Output);
            var restoreA = await a.Restore([Options.Health, Options.Skills]);
            var repeatA = await a.Restore([Options.Health, Options.Skills]);
            check(gameOut == Output && !File.Exists(a.PendingPath) &&
                  Code(restoreA) == "config" && Code(repeatA) == "config" &&
                  a.Pmc.Skills.Points == 77 && a.Pmc.Health.Energy.Current == 5,
                "malformed settings fail closed: cached restore returns config without cfg fallback");

            var resyncA = await a.Sync([Options.Health, Options.Skills], false);
            var syncedA = JsonNode.Parse(File.ReadAllText(a.SettingsPath))?["Capture"] as JsonObject;
            check(Code(resyncA) == "ok" && syncedA != null && syncedA.Count == Options.All.Count &&
                  syncedA[Options.Health]!.GetValue<bool>() &&
                  syncedA[Options.Skills]!.GetValue<bool>() &&
                  !syncedA["Backpack"]!.GetValue<bool>(),
                "valid re-sync overwrites malformed settings and clears invalid state");
            a.Pmc.Skills.Points = 20;
            a.Pmc.Health.Energy.Current = 30;
            var startA2 = await a.Start("Pmc", Output);
            var shotA = a.ReadSnapshot();
            check(startA2 == Output && shotA != null &&
                  shotA.Saved.ToHashSet().SetEquals([Options.Health, Options.Skills]) &&
                  shotA.Health != null && shotA.Skills != null,
                "capture after re-sync follows the newly synced settings");
            a.Pmc.Skills.Points = 91;
            a.Pmc.Health.Energy.Current = 12;
            await a.End();
            var restoreA2 = await a.Restore([Options.Health, Options.Skills]);
            check(Code(restoreA2) == "ok" && a.Pmc.Skills.Points == 20 &&
                  a.Pmc.Health.Energy.Current == 30,
                "restore after re-sync follows the newly synced settings");
        }

        // Partial (schema-invalid) synced settings also fail closed on a fresh service.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(Options.All, Options.All, false);
            var b = env.AddSession(template);
            b.Pmc.Skills!.Points = 12;
            b.Pmc.Health!.Energy!.Current = 33;
            await b.Start("Pmc");
            await b.End();
            var snapshotBefore = b.SnapshotText();
            b.Pmc.Skills.Points = 88;
            b.Pmc.Health.Energy.Current = 9;
            Directory.CreateDirectory(Path.GetDirectoryName(b.SettingsPath)!);
            File.WriteAllText(b.SettingsPath, json.Serialize(new
            {
                SaveOnTransit = true,
                Capture = new Dictionary<string, bool> { [Options.Health] = true }
            })!);
            env.RestartService();
            var startB = await b.Start("Pmc", Output);
            check(startB == Output && File.Exists(b.PendingPath) &&
                  b.SnapshotText() == snapshotBefore &&
                  b.Pmc.Skills.Points == 88 && b.Pmc.Health.Energy.Current == 9,
                "partial settings fail closed: start passes through without overwriting the snapshot");
            await b.End();
            var gameOut = await b.GameStart(Output);
            var restoreB = await b.Restore([Options.Health, Options.Skills]);
            var repeatB = await b.Restore([Options.Health, Options.Skills]);
            check(gameOut == Output && !File.Exists(b.PendingPath) &&
                  Code(restoreB) == "config" && Code(repeatB) == "config" &&
                  b.Pmc.Skills.Points == 88 && b.Pmc.Health.Energy.Current == 9,
                "partial settings fail closed: fresh-service restore returns config without cfg fallback");
        }

        // A valid snapshot captured earlier is not restored with corrupt synced settings on a fresh service.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(Options.All, Options.All, false);
            var c = env.AddSession(template);
            c.Pmc.Skills!.Points = 10;
            c.Pmc.Health!.Energy!.Current = 40;
            await c.Sync([Options.Health, Options.Skills], false);
            await c.Start("Pmc");
            await c.End();
            var snapshotBefore = c.SnapshotText();
            c.Pmc.Skills.Points = 60;
            c.Pmc.Health.Energy.Current = 15;
            File.WriteAllText(c.SettingsPath, "{ broken json");
            env.RestartService();
            var restoreC = await c.Restore([Options.Health, Options.Skills]);
            var repeatC = await c.Restore([Options.Health, Options.Skills]);
            check(Code(restoreC) == "config" && Code(repeatC) == "config" &&
                  c.Pmc.Skills.Points == 60 && c.Pmc.Health.Energy.Current == 15 &&
                  c.SnapshotText() == snapshotBefore,
                "valid snapshot with corrupt settings returns config on fresh service restore");
        }
    }

    private static async Task RaidGuard(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, Options.Skills], [Options.Health, Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            s.Pmc.Health!.Energy!.Current = 45;
            var startOut = await s.Start("Pmc", Output);
            var shot = s.ReadSnapshot();
            check(startOut == Output && shot != null &&
                  shot.Saved.ToHashSet().SetEquals([Options.Health, Options.Skills]),
                "PMC start captures snapshot and passes output through");
            check(!env.Activity.IsInRaid(s.Id),
                "route start does not depend on SPT ProfileActivityService in-raid flag");
            s.Pmc.Skills.Points = 77;
            var blocked = await s.Restore([Options.Health, Options.Skills]);
            check(Code(blocked) == "raid" && s.Pmc.Skills.Points == 77,
                "Fika-style PMC start blocks restore while server-side raid is active");
            var endOut = await s.End(Output);
            check(endOut == Output, "match local end passes non-empty session output through");
            var restored = await s.Restore([Options.Health, Options.Skills]);
            check(Code(restored) == "ok" && s.Pmc.Skills.Points == 10,
                "match local end clears active raid so restore succeeds");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var routerOnlyOut = await s.StartRouterOnly("Pmc", Output);
            var shot = s.ReadSnapshot();
            check(routerOnlyOut == Output && shot != null &&
                  shot.Saved.ToHashSet().SetEquals([Options.Skills]),
                "pre-raid router start alone still captures a snapshot");
            s.Pmc.Skills.Points = 55;
            var allowed = await s.Restore([Options.Skills]);
            check(Code(allowed) == "ok" && s.Pmc.Skills.Points == 10,
                "downstream start failure does not mark the session active or leak a raid block");
            await s.Start("Pmc");
            s.Pmc.Skills.Points = 77;
            var blocked = await s.Restore([Options.Skills]);
            check(Code(blocked) == "raid" && s.Pmc.Skills.Points == 77,
                "chain start after a pre-raid-only start marks the session active again");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(Options.All, Options.All, false);
            var s = env.AddSession(template);
            var emptyOut = await env.Send(default(MongoId), "/client/match/local/start",
                "{\"playerSide\":\"Pmc\"}", Output);
            var activeField = typeof(RaidService).GetField("activeRaids",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var active = (HashSet<MongoId>)activeField.GetValue(env.Service)!;
            check(emptyOut == Output &&
                  !File.Exists(Path.Combine(env.Cwd, "user", "RegretPill", ".json.pending")) &&
                  !File.Exists(Path.Combine(env.Cwd, "user", "RegretPill", ".json")) &&
                  active.Count == 0,
                "chain start with empty session id passes through without snapshot files or active raid");
            s.Pmc.Skills!.Points = 10;
            var realOut = await s.Start("Pmc", Output);
            s.Pmc.Skills.Points = 77;
            var blocked = await s.Restore([Options.Skills]);
            check(realOut == Output && Code(blocked) == "raid" &&
                  active.Count == 1 && active.Contains(s.Id) && !active.Contains(default(MongoId)),
                "empty session id start does not interfere with a real session chain start");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 33;
            var scavOut = await s.Start("Savage", Output);
            check(scavOut == Output && !s.Exists,
                "Scav start passes output through without saving a PMC snapshot");
            var blocked = await s.Restore([Options.Skills]);
            check(Code(blocked) == "raid" && s.Pmc.Skills.Points == 33,
                "Scav start marks raid active and blocks restore");
            s.Pmc.Skills.Points = 44;
            var endOut = await s.End(Output);
            var afterEnd = await s.Restore([Options.Skills]);
            check(endOut == Output && Code(afterEnd) == "missing" && s.Pmc.Skills.Points == 44,
                "Scav end passes output through and clears active raid without a snapshot");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 12;
            var startOut = await s.Start("Pmc", Output);
            check(startOut == Output && !s.Exists && File.Exists(s.PendingPath),
                "failed capture passes output through and leaves only a pending marker");
            var blocked = await s.Restore([Options.Skills]);
            check(Code(blocked) == "raid" && s.Pmc.Skills.Points == 12,
                "failed PMC capture still marks the session in raid");
            s.Pmc.Skills.Points = 66;
            var endOut = await s.End(Output);
            var afterEnd = await s.Restore([Options.Skills]);
            check(endOut == Output && Code(afterEnd) == "failed",
                "match end after failed capture clears active raid but pending blocks restore");
            var gameOut = await s.GameStart(Output);
            var afterGame = await s.Restore([Options.Skills]);
            check(gameOut == Output && !File.Exists(s.PendingPath) && Code(afterGame) == "missing",
                "game start clears interrupted capture marker and passes output through");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            await s.Start("Pmc");
            var first = s.ReadSnapshot();
            check(first != null && first.Saved.ToHashSet().SetEquals([Options.Skills]) &&
                  s.Pmc.Skills.Points == 10,
                "complete snapshot saved before abnormal exit");
            var snapshotBefore = s.SnapshotText()!;
            env.DeleteConfig();
            s.Pmc.Skills.Points = 77;
            env.Activity.SetInRaid(s.Id, true);
            var failedStartOut = await s.Start("Pmc", Output);
            check(failedStartOut == Output && s.SnapshotText() == snapshotBefore &&
                  File.Exists(s.PendingPath),
                "interrupted capture preserves last complete snapshot and pending marker");
            var blocked = await s.Restore([Options.Skills]);
            check(Code(blocked) == "raid" && s.Pmc.Skills.Points == 77,
                "abnormal exit leaves server raid active until game start");
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var gameOut = await s.GameStart(Output);
            check(gameOut == Output && !env.Activity.IsInRaid(s.Id) && !File.Exists(s.PendingPath),
                "game start clears stale active and SPT in-raid state and pending marker");
            var restored = await s.Restore([Options.Skills]);
            check(Code(restored) == "ok" && s.Pmc.Skills.Points == 10,
                "restore after game start uses last complete snapshot without an end request");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var a = env.AddSession(template);
            var b = env.AddSession(template);
            a.Pmc.Skills!.Points = 11;
            b.Pmc.Skills!.Points = 22;
            await a.Start("Pmc");
            await b.Start("Pmc");
            var shotA = a.ReadSnapshot();
            var shotB = b.ReadSnapshot();
            check(shotA != null && shotB != null &&
                  shotA.Saved.ToHashSet().SetEquals([Options.Skills]) &&
                  shotB.Saved.ToHashSet().SetEquals([Options.Skills]),
                "two concurrent sessions each save their own snapshot");
            a.Pmc.Skills.Points = 111;
            b.Pmc.Skills.Points = 222;
            var endA = await a.End(Output);
            var restoreA = await a.Restore([Options.Skills]);
            check(endA == Output && Code(restoreA) == "ok" && a.Pmc.Skills.Points == 11,
                "ending session A allows A restore while B remains active");
            var restoreB = await b.Restore([Options.Skills]);
            check(Code(restoreB) == "raid" && b.Pmc.Skills.Points == 222,
                "session B stays blocked after session A ends");
            var endB = await b.End(Output);
            var restoreB2 = await b.Restore([Options.Skills]);
            check(endB == Output && Code(restoreB2) == "ok" && b.Pmc.Skills.Points == 22,
                "ending session B then allows B restore");
        }
    }

    private static async Task FikaPassiveRouting(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            var match = new MongoId().ToString();
            var add = await s.AddPlayer(match, spectator: true, output: Output);
            var start = await s.Start("Pmc", Output);
            check(add == Output && start == Output && s.SnapshotText() == before,
                "Fika spectator addplayer keeps the previous PMC snapshot");
            await s.End();
            s.Pmc.Skills.Points = 55;
            await s.Start("Pmc");
            check(s.SnapshotText() != before,
                "normal Fika raid after a spectator start captures a new snapshot");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            var match = new MongoId().ToString();
            var create = await s.CreateRaid(match, spectator: true, output: Output);
            var start = await s.Start("Pmc", Output);
            check(create == Output && start == Output && s.SnapshotText() == before,
                "Fika spectator host create keeps the previous PMC snapshot");
            s.Pmc.Skills.Points = 55;
            await s.End();
            var restore = await s.Restore([Options.Skills]);
            check(Code(restore) == "ok" && s.Pmc.Skills.Points == 10,
                "restore after a Fika spectator start uses the preserved snapshot");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            await s.AddPlayer(match, spectator: false);
            var reconnect = await s.Start("Pmc", Output);
            check(before != null && reconnect == Output && s.SnapshotText() == before,
                "Fika reconnect addplayer keeps the snapshot of the same raid");
            await s.End();
            s.Pmc.Skills.Points = 88;
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            check(s.SnapshotText() != before,
                "Fika join for the same match after a raid end captures a new snapshot");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 12;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            check(s.ReadSnapshot() != null,
                "Fika addplayer repeated before the raid starts still captures a snapshot");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 21;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: true);
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            check(s.ReadSnapshot() != null,
                "Fika normal addplayer clears a pending spectator flag");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 20;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: true);
            await s.GameStart();
            await s.Start("Pmc");
            check(s.ReadSnapshot() != null,
                "client restart clears a pending Fika spectator flag");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            await s.GameStart(Output);
            await s.AddPlayer(match, spectator: false);
            var reconnect = await s.Start("Pmc", Output);
            check(before != null && reconnect == Output && s.SnapshotText() == before,
                "Fika reconnect after a client restart keeps the snapshot of the running raid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            await s.CreateRaid(match, spectator: false);
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            check(before != null && s.SnapshotText() != before,
                "Fika new match with the same server id resets membership before capture");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var leave = await s.Send("/fika/raid/leave",
                "{\"serverId\":123,\"profileId\":[]}", Output);
            var add = await s.Send("/fika/update/addplayer",
                "{\"serverId\":123,\"profileId\":[],\"isSpectator\":{\"x\":1}}", Output);
            var create = await s.Send("/fika/raid/create",
                "{\"serverId\":null,\"isSpectator\":\"yes\"}", Output);
            var empty = await s.Send("/fika/update/addplayer", "{}", Output);
            var emptyLeave = await s.Send("/fika/raid/leave", "{}", Output);
            var emptyId = await env.Send(default(MongoId), "/fika/update/addplayer", "{}", Output);
            var emptyIdLeave = await env.Send(default(MongoId), "/fika/raid/leave", "{}", Output);
            await s.Start("Pmc");
            check(leave == Output && add == Output && create == Output && empty == Output &&
                  emptyLeave == Output && emptyId == Output && emptyIdLeave == Output &&
                  s.ReadSnapshot() != null,
                "unexpected Fika request fields pass through without blocking normal capture");
        }
    }

    private static async Task FikaRaidLifecycle(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            var transitEnd = await s.EndTransit(Output);
            var transitStart = await s.StartTransit(output: Output);
            s.Pmc.Skills.Points = 88;
            await s.AddPlayer(match, spectator: false);
            var reconnect = await s.Start("Pmc", Output);
            check(before != null && transitEnd == Output && transitStart == Output &&
                  reconnect == Output && s.SnapshotText() == before,
                "Fika transit end keeps the room record so a reconnect after transit preserves the snapshot with transit capture off");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], true);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            var first = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            var transitEnd = await s.EndTransit(Output);
            var transitStart = await s.StartTransit(output: Output);
            var afterTransit = s.SnapshotText();
            var shotAfterTransit = s.ReadSnapshot();
            s.Pmc.Skills.Points = 88;
            await s.AddPlayer(match, spectator: false);
            var reconnect = await s.Start("Pmc", Output);
            check(first != null && transitEnd == Output && transitStart == Output &&
                  afterTransit != null && afterTransit != first &&
                  shotAfterTransit is { Skills.Points: 77 } &&
                  reconnect == Output && s.SnapshotText() == afterTransit,
                "Fika transit end keeps the room record so a reconnect after transit preserves the new map snapshot with transit capture on");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 12;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: true);
            var leave = await s.Leave(match, output: Output);
            var start = await s.Start("Pmc", Output);
            check(leave == Output && start == Output && s.ReadSnapshot() is { Skills.Points: 12 },
                "Fika leave clears a pending spectator flag before the raid starts");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: false);
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            await s.AddPlayer(match, spectator: false);
            var leave = await s.Leave(match, output: Output);
            s.Pmc.Skills.Points = 88;
            await s.Start("Pmc");
            check(before != null && leave == Output && s.ReadSnapshot() is { Skills.Points: 88 },
                "Fika leave clears a pending reconnect flag before the next raid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var host = env.AddSession(template);
            var spectator = env.AddSession(template);
            var reconnector = env.AddSession(template);
            var match = host.Id.ToString();
            await host.CreateRaid(match, spectator: false);
            reconnector.Pmc.Skills!.Points = 10;
            await reconnector.AddPlayer(match, spectator: false);
            await reconnector.Start("Pmc");
            var reconnectorBefore = reconnector.SnapshotText();
            reconnector.Pmc.Skills.Points = 77;
            await reconnector.AddPlayer(match, spectator: false);
            spectator.Pmc.Skills!.Points = 21;
            await spectator.AddPlayer(match, spectator: true);
            var leave = await host.Leave(match, host.Id, Output);
            spectator.Pmc.Skills.Points = 22;
            reconnector.Pmc.Skills.Points = 88;
            await spectator.Start("Pmc");
            await reconnector.Start("Pmc");
            check(leave == Output &&
                  spectator.ReadSnapshot() is { Skills.Points: 22 } &&
                  reconnectorBefore != null && reconnector.ReadSnapshot() is { Skills.Points: 88 },
                "Fika host leave clears the room and the pending spectator and reconnect flags of its members");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var first = new MongoId().ToString();
            await s.AddPlayer(first, spectator: false);
            await s.Start("Pmc");
            var before = s.SnapshotText();
            s.Pmc.Skills.Points = 77;
            await s.AddPlayer(first, spectator: false);
            var own = new MongoId().ToString();
            var create = await s.CreateRaid(own, spectator: false, output: Output);
            s.Pmc.Skills.Points = 88;
            await s.Start("Pmc");
            check(before != null && create == Output && s.ReadSnapshot() is { Skills.Points: 88 },
                "Fika create clears the session's own pending reconnect flag");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var host = env.AddSession(template);
            var member = env.AddSession(template);
            var match = new MongoId().ToString();
            member.Pmc.Skills!.Points = 21;
            await member.AddPlayer(match, spectator: true);
            var create = await host.CreateRaid(match, spectator: false, output: Output);
            member.Pmc.Skills.Points = 22;
            await member.Start("Pmc");
            check(create == Output && member.ReadSnapshot() is { Skills.Points: 22 },
                "Fika create clears pending spectator flags of the old room's members");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var s = env.AddSession(template);
            s.Pmc.Skills!.Points = 10;
            var match = new MongoId().ToString();
            await s.AddPlayer(match, spectator: true);
            var start = await s.Start("Pmc", Output);
            check(start == Output && !s.Exists && s.SnapshotText() == null,
                "Fika spectator start without an existing snapshot does not create one");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var host = env.AddSession(template);
            var member = env.AddSession(template);
            var match = host.Id.ToString();
            await host.CreateRaid(match, spectator: false);
            member.Pmc.Skills!.Points = 10;
            await member.Start("Pmc");
            var before = member.SnapshotText();
            member.Pmc.Skills.Points = 77;
            await member.AddPlayer(match, spectator: true);
            var leave = await host.Send("/fika/raid/leave", "{}", Output);
            var start = await member.Start("Pmc", Output);
            check(leave == Output && start == Output && before != null &&
                  member.SnapshotText() == before,
                "malformed Fika leave without a room id does not clear another member's pending flag");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Skills], [Options.Skills], false);
            var host = env.AddSession(template);
            var member = env.AddSession(template);
            var match = host.Id.ToString();
            await host.CreateRaid(match, spectator: false);
            member.Pmc.Skills!.Points = 10;
            await member.AddPlayer(match, spectator: false);
            await member.Start("Pmc");
            var before = member.SnapshotText();
            member.Pmc.Skills.Points = 77;
            var otherMatch = new MongoId().ToString();
            await member.AddPlayer(otherMatch, spectator: true);
            await host.CreateRaid(match, spectator: false);
            member.Pmc.Skills.Points = 88;
            var start = await member.Start("Pmc", Output);
            check(start == Output && before != null && member.SnapshotText() == before,
                "Fika old room reset does not clear a member's pending flag for another room");
        }
    }

    private static async Task RouteRegistration(JsonUtil json, JsonNode template, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        string[] raidRoutes =
        [
            "/client/match/local/start", "/client/game/start", "/client/game/profile/select",
            Options.SettingsPath, Options.RestorePath
        ];
        check(raidRoutes.All(r => env.Router.CanHandle(r)) &&
              !env.Router.CanHandle("/client/match/local/end") &&
              !env.Router.CanHandle("/regretpill/unknown"),
            "RaidRouter handles start, game start, profile select, settings and restore routes only");
        check(env.StateRouter.CanHandle("/client/match/local/start") &&
              env.StateRouter.CanHandle("/client/match/local/end") &&
              !env.StateRouter.CanHandle("/client/game/start") &&
              !env.StateRouter.CanHandle(Options.SettingsPath) &&
              !env.StateRouter.CanHandle(Options.RestorePath) &&
              !env.StateRouter.CanHandle("/regretpill/unknown"),
            "RaidStateRouter handles start and end routes only");
        check(env.FikaRouter.CanHandle("/fika/raid/create") &&
              env.FikaRouter.CanHandle("/fika/update/addplayer") &&
              env.FikaRouter.CanHandle("/fika/raid/leave") &&
              !env.FikaRouter.CanHandle("/fika/raid/join") &&
              !env.FikaRouter.CanHandle("/fika/update/playerdied") &&
              !env.FikaRouter.CanHandle("/client/match/local/start") &&
              !env.FikaRouter.CanHandle(Options.SettingsPath),
            "FikaPassiveRouter handles raid create, update addplayer and raid leave routes only");
        var raidPriority = typeof(RaidRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var statePriority = typeof(RaidStateRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var fikaPriority = typeof(FikaPassiveRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var matchPriority = typeof(MatchStaticRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var gamePriority = typeof(GameStaticRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        var notifierPriority = typeof(NotifierStaticRouter).GetCustomAttribute<Injectable>()!.TypePriority;
        check(raidPriority == 399990 && matchPriority == 400000 && gamePriority == 400000 &&
              notifierPriority == 400000 && statePriority == 400010 &&
              fikaPriority == 400020 && fikaPriority < int.MaxValue &&
              raidPriority < matchPriority && raidPriority < notifierPriority &&
              matchPriority < statePriority && statePriority < fikaPriority,
            "router priorities are RaidRouter 399990 < match/game/notifier 400000 < RaidStateRouter 400010 < FikaPassiveRouter 400020 < Fika default int.MaxValue");
        var endOut = await env.Send(default(MongoId), "/client/match/local/end", "{}", "end-out");
        var gameOut = await env.Send(default(MongoId), "/client/game/start", "{}", "game-out");
        check(endOut == "end-out" && gameOut == "game-out",
            "end and game start pass output through for an empty session id");
    }

    private static void ClientContract(string runtime, string clientPath, Action<bool, string> check)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetFullPath(Path.Combine(runtime, "..", "BepInEx", "core")));
        using var client = AssemblyDefinition.ReadAssembly(clientPath,
            new ReaderParameters { AssemblyResolver = resolver });
        var module = client.MainModule;
        var scopes = module.AssemblyReferences.Select(r => r.Name ?? "")
            .Concat(module.GetTypeReferences().Select(t => t.Scope?.Name ?? "")).ToList();
        check(scopes.All(n => n.IndexOf("fika", StringComparison.OrdinalIgnoreCase) < 0),
            "client assembly has no Fika assembly or type dependency");
        var literals = module.GetTypes()
            .SelectMany(t => t.Methods)
            .Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand)
            .OfType<string>()
            .ToHashSet();
        check(literals.Contains("/regretpill/settings"),
            "client DLL user strings contain /regretpill/settings");
        check(literals.Contains("是否还原已完成任务进度"),
            "client DLL user strings contain the exact Chinese RestoreCompletedQuests label");
        check(literals.Contains(Options.RestoreCompletedQuests) &&
              Options.RestoreCompletedQuests == "RestoreCompletedQuests",
            "client DLL user strings contain the RestoreCompletedQuests setting key");
        check(Options.SettingsPath == "/regretpill/settings" &&
              Options.SettingsPath != Options.RestorePath,
            "Options.SettingsPath is the settings endpoint distinct from restore");
        var rowKeys = Options.Rows.Select(r => r.Key).ToArray();
        check(rowKeys.Length == Options.All.Count && rowKeys.Distinct().Count() == Options.All.Count &&
              rowKeys.All(k => Options.All.Contains(k)),
            "options rows cover every unique synced settings key");
        check(Options.Rows.Any(r => r.Key == Options.Quests) &&
              Options.All.Contains(Options.Quests) &&
              !Options.All.Contains("QuestStatus") && !Options.All.Contains("QuestProgress") &&
              Options.Rows.All(r => r.Key != "QuestStatus" && r.Key != "QuestProgress"),
            "client options expose one unified Quests row without split status or progress keys");
    }
}

internal sealed class TestEnv : IDisposable
{
    private readonly string previous;
    private readonly ISptLogger<RaidService> log;

    private TestEnv(JsonUtil json, string runtime, string previous, bool throwOnError)
    {
        Json = json;
        this.previous = previous;
        log = throwOnError
            ? DispatchProxy.Create<ISptLogger<RaidService>, global::TestLogger>()
            : DispatchProxy.Create<ISptLogger<RaidService>, QuietTestLogger>();
        Root = Path.Combine(AppContext.BaseDirectory, "runs", Guid.NewGuid().ToString("N"));
        Cwd = Path.Combine(Root, "SPT_Runtime");
        Directory.CreateDirectory(Path.Combine(Cwd, "user", "profiles"));
        ConfigPath = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "BepInEx", "config")).FullName,
            Options.Id + ".cfg");
        Directory.SetCurrentDirectory(Cwd);
        Time = new TimeUtil();
        var core = json.DeserializeFromFile<CoreConfig>(
            Path.Combine(runtime, "SPT_Data", "configs", "core.json"))!;
        Saves = new SaveServer(new FileUtil(), [], json, new HashUtil(null!), null!, null!, null!, core);
        Activity = new ProfileActivityService(Time, Saves);
        Table = Activator.CreateInstance<TemplateTable>() with
        {
            Items = new Dictionary<MongoId, TemplateItem>(),
            Quests = new Dictionary<MongoId, Quest>()
        };
        Health = new HealthHelper(null!, Time, null!);
        Service = new RaidService(Saves, Activity, json, Table, Locations, Health, log, Mailer);
        Router = new RaidRouter(json, Service);
        StateRouter = new RaidStateRouter(json, Service);
        FikaRouter = new FikaPassiveRouter(json, Service);
    }

    public JsonUtil Json { get; }
    public string Root { get; }
    public string Cwd { get; }
    public string ConfigPath { get; }
    public TimeUtil Time { get; }
    public SaveServer Saves { get; }
    public ProfileActivityService Activity { get; }
    // A table or location list set here reaches the service on the next RestartService().
    public TemplateTable Table { get; set; }
    public LocationTable Locations { get; set; } = Activator.CreateInstance<LocationTable>();
    public HealthHelper Health { get; }
    public TestItemMailer Mailer { get; } = new();
    public RaidService Service { get; private set; }
    public RaidRouter Router { get; private set; }
    public RaidStateRouter StateRouter { get; private set; }
    public FikaPassiveRouter FikaRouter { get; private set; }

    public static TestEnv Create(JsonUtil json, string runtime, bool throwOnError = true) =>
        new(json, runtime, Directory.GetCurrentDirectory(), throwOnError);

    public async Task<string> Send(MongoId sessionId, string path, string? body, string output)
    {
        string result = output;
        if (Router.CanHandle(path))
            result = (string?)await Router.HandleStaticAsync(path, body, sessionId, result) ?? "";
        if (StateRouter.CanHandle(path))
            result = (string?)await StateRouter.HandleStaticAsync(path, body, sessionId, result) ?? "";
        if (FikaRouter.CanHandle(path))
            result = (string?)await FikaRouter.HandleStaticAsync(path, body, sessionId, result) ?? "";
        return result;
    }

    public Session AddSession(JsonNode template)
    {
        var fixture = ModdedFixture.Create(Json, template);
        fixture.Pmc.Health!.UpdateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var kv in fixture.Table.Items) Table.Items[kv.Key] = kv.Value;
        Saves.AddProfile(fixture.Profile);
        var id = fixture.Profile.ProfileInfo!.ProfileId!.Value;
        Activity.AddActiveProfile(id, Time.GetTimeStamp());
        return new Session(this, fixture, id);
    }

    public void RestartService()
    {
        Service = new RaidService(Saves, Activity, Json, Table, Locations, Health, log, Mailer);
        Router = new RaidRouter(Json, Service);
        StateRouter = new RaidStateRouter(Json, Service);
        FikaRouter = new FikaPassiveRouter(Json, Service);
    }

    public void WriteConfig(IEnumerable<string> captureOn, IEnumerable<string> restoreOn,
        bool? saveOnTransit = null, bool? restoreCompletedQuests = null)
    {
        var capture = captureOn.ToHashSet();
        var restore = restoreOn.ToHashSet();
        string Section(string name, HashSet<string> on) => "[" + name + "]\n" +
            string.Join("\n", Options.All.Select(k => k + " = " + (on.Contains(k) ? "true" : "false"))) + "\n";
        var general = "[General]\nLanguage = English\n" +
            (saveOnTransit is { } transit
                ? Options.SaveOnTransit + " = " + (transit ? "true" : "false") + "\n"
                : "") +
            (restoreCompletedQuests is { } restoreCompleted
                ? Options.RestoreCompletedQuests + " = " + (restoreCompleted ? "true" : "false") + "\n"
                : "");
        File.WriteAllText(ConfigPath, general + Section("Capture", capture) + Section("Restore", restore));
    }

    public void WriteRawConfig(string text) => File.WriteAllText(ConfigPath, text);

    public void DeleteConfig()
    {
        if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
    }

    public string SettingsBody(IEnumerable<string> enabled, bool saveOnTransit,
        bool restoreCompletedQuests = false)
    {
        var on = enabled.ToHashSet();
        return SettingsBodyRaw(Options.All.ToDictionary(k => k, k => on.Contains(k)), saveOnTransit,
            restoreCompletedQuests);
    }

    public string SettingsBodyRaw(Dictionary<string, bool>? capture, bool? saveOnTransit,
        bool? restoreCompletedQuests = false) =>
        Json.Serialize(new { Capture = capture, SaveOnTransit = saveOnTransit,
            RestoreCompletedQuests = restoreCompletedQuests })!;

    public void Dispose() => Directory.SetCurrentDirectory(previous);
}

public class QuietTestLogger : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
}

internal sealed class TestItemMailer : IItemMailer
{
    public sealed record SentMail(MongoId SessionId, string Message, List<Item> Items, long MaxStorageTimeSeconds);

    private readonly List<SentMail> sent = [];

    public IReadOnlyList<SentMail> SentMessages => sent;
    public bool ThrowOnSend { get; set; }
    public int Attempts { get; private set; }

    public void SendSystemMessage(MongoId sessionId, string message, List<Item> items, long maxStorageTimeSeconds)
    {
        Attempts++;
        if (ThrowOnSend) throw new InvalidOperationException("Mail service unavailable");
        sent.Add(new SentMail(sessionId, message, items, maxStorageTimeSeconds));
    }
}

internal sealed class Session
{
    private readonly TestEnv env;

    public Session(TestEnv env, ModdedFixture fixture, MongoId id)
    {
        this.env = env;
        Fixture = fixture;
        Id = id;
    }

    public ModdedFixture Fixture { get; }
    public MongoId Id { get; }
    public PmcData Pmc => Fixture.Pmc;
    public MongoId PmcId => Fixture.Pmc.Id!.Value;
    public bool Exists => File.Exists(SnapshotPath);
    public string SnapshotPath => Path.Combine("user", "RegretPill", Id + ".json");
    public string PendingPath => SnapshotPath + ".pending";
    public string SettingsPath => Path.Combine("user", "RegretPill", "settings", Id + ".json");

    public async Task<string> Send(string path, string? body, string output = "") =>
        await env.Send(Id, path, body, output);

    public void RegisterQuestTemplate(MongoId id) =>
        env.Table.Quests![id] = ModdedFixture.QuestTemplate(id);

    public Task<string> Sync(IEnumerable<string> enabled, bool saveOnTransit = false, string output = "",
        bool restoreCompletedQuests = false) =>
        Send(Options.SettingsPath, env.SettingsBody(enabled, saveOnTransit, restoreCompletedQuests), output);

    public Task<string> Start(string side = "Pmc", string output = "") =>
        Send("/client/match/local/start", "{\"playerSide\":\"" + side + "\"}", output);

    public async Task<string> StartRouterOnly(string side = "Pmc", string output = "") =>
        (string?)await env.Router.HandleStaticAsync("/client/match/local/start",
            "{\"playerSide\":\"" + side + "\"}", Id, output) ?? "";

    public Task<string> End(string output = "") => Send("/client/match/local/end", "{}", output);

    public Task<string> EndTransit(string output = "") =>
        Send("/client/match/local/end", "{\"results\":{\"result\":\"Transit\"}}", output);

    public Task<string> StartTransit(string location = "shoreline", string output = "") =>
        Send("/client/match/local/start",
            "{\"playerSide\":\"Pmc\",\"location\":\"" + location +
            "\",\"transition\":{\"transitionRaidId\":\"hop\",\"transitionCount\":1}}", output);

    public Task<string> GameStart(string output = "") => Send("/client/game/start", "{}", output);

    public Task<string> Leave(string serverId, MongoId? profileId = null, string output = "") =>
        Send("/fika/raid/leave", env.Json.Serialize(new
        {
            serverId, profileId = (profileId ?? Id).ToString()
        })!, output);

    public Task<string> CreateRaid(string serverId, bool spectator = false, string output = "") =>
        Send("/fika/raid/create", env.Json.Serialize(new
        {
            serverId, isSpectator = spectator
        })!, output);

    public Task<string> AddPlayer(string serverId, bool spectator = false, string output = "") =>
        Send("/fika/update/addplayer", env.Json.Serialize(new
        {
            serverId, profileId = Id.ToString(), isSpectator = spectator
        })!, output);

    public Task<string> Restore(IEnumerable<string> keys, string output = "") =>
        Send(Options.RestorePath,
            env.Json.Serialize(new { Pmc = PmcId.ToString(), Keys = keys.ToArray() })!, output);

    public Snapshot? ReadSnapshot() => env.Json.DeserializeFromFile<Snapshot>(SnapshotPath);

    public string? SnapshotText() => File.Exists(SnapshotPath) ? File.ReadAllText(SnapshotPath) : null;
}
