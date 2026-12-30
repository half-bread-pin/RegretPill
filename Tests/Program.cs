using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using RegretPill;
using RegretPill.Tests;
using Options = RegretPill.Options;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Routers.Static;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Profile;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Json;
using Path = System.IO.Path;
using Task = System.Threading.Tasks.Task;

var runtime = Path.GetFullPath(args[0]);
var clientPath = Path.GetFullPath(args[1]);
if (!File.Exists(clientPath))
    throw new FileNotFoundException(
        $"Client DLL not found at {clientPath}. Run build.ps1 first to build the client.", clientPath);
var sourceRoot = Path.GetDirectoryName(clientPath);
while (sourceRoot is not null &&
       !(Directory.Exists(Path.Combine(sourceRoot, "Client")) && Directory.Exists(Path.Combine(sourceRoot, "Shared"))))
    sourceRoot = Path.GetDirectoryName(sourceRoot);
if (sourceRoot is not null)
{
    string newestFile = "";
    var newestTime = DateTime.MinValue;
    foreach (var directory in new[] { "Client", "Shared" })
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(sourceRoot, directory), "*.cs", SearchOption.TopDirectoryOnly))
        {
            var modified = File.GetLastWriteTimeUtc(file);
            if (modified > newestTime)
            {
                newestTime = modified;
                newestFile = file;
            }
        }
    }
    if (newestTime > File.GetLastWriteTimeUtc(clientPath))
        throw new InvalidOperationException(
            $"Client DLL {clientPath} is older than source file {newestFile}. Run build.ps1 first to rebuild the client.");
}
var json = new JsonUtil([new SptJsonConverterRegistrator()]);
int count = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    Console.WriteLine("PASS  " + description);
    count++;
}

var metadata = new ModMetadata();
Check(metadata.ModGuid == "com.halfbreadpin.regretpill" && metadata.Name == "RegretPill" &&
    metadata.Author == "halfbreadpin" && metadata.License == "MIT", "server identity and MIT license");
Check(metadata.Version.ToString() == "1.0.2" && metadata.SptVersion.IsSatisfied("5.0.0") &&
    metadata.SptVersion.IsSatisfied("5.0.1") && !metadata.SptVersion.IsSatisfied("4.1.7") &&
    !metadata.SptVersion.IsSatisfied("5.0.2") && !metadata.SptVersion.IsSatisfied("5.1.0"),
    "mod 1.0.2 targets SPT 5.0.0 through 5.0.1");
using var resolver = new Mono.Cecil.DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetFullPath(Path.Combine(runtime, "..", "BepInEx", "core")));
using (var client = Mono.Cecil.AssemblyDefinition.ReadAssembly(clientPath,
    new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver }))
{
    var plugin = client.MainModule.Types.Single(t => t.BaseType?.FullName == "BepInEx.Unity.IL2CPP.BasePlugin");
    var info = plugin.CustomAttributes.Single(a => a.AttributeType.FullName == "BepInEx.BepInPlugin");
    Check(info.ConstructorArguments.Select(a => (string)a.Value).SequenceEqual(
        [metadata.ModGuid, metadata.Author + "-" + metadata.Name, metadata.Version.ToString()]) &&
        metadata.Version.ToString() == "1.0.2",
        "compiled BepInPlugin attribute matches server GUID, author, name and version");
    var dependencies = plugin.CustomAttributes.Where(a => a.AttributeType.FullName == "BepInEx.BepInDependency")
        .Select(a => a.ConstructorArguments.Select(arg => arg.Value).ToArray()).ToList();
    Check(dependencies.Select(a => (string)a[0]!).ToHashSet()
            .SetEquals(["com.sptushonka.core", "com.sptushonka.singleplayer", "com.bepis.bepinex.configurationmanager"]) &&
          new[] { "com.sptushonka.core", "com.sptushonka.singleplayer" }.All(guid => dependencies.Any(a =>
              (string)a[0]! == guid && a.Length > 1 && a[1] is string version && version == ">=5.0.0 <=5.0.1")),
        "client declares the SPT core and singleplayer dependencies at >=5.0.0 <=5.0.1 and Configuration Manager");
    Check(client.Name.Version == new System.Version("1.0.2.0") &&
        client.Name.Version == typeof(ModMetadata).Assembly.GetName().Version,
        "client and server DLL versions agree at 1.0.2");
}
var optionKeys = Options.Rows.Select(r => r.Key).ToList();
Check(optionKeys.Distinct().Count() == optionKeys.Count &&
      optionKeys.IndexOf(Options.Pockets) + 1 == optionKeys.IndexOf(Options.ArmBand) &&
      optionKeys.IndexOf(Options.ArmBand) + 1 == optionKeys.IndexOf("Backpack") &&
      Options.Rows.Any(r => r.Key == Options.ArmBand && r.Zh == "臂带") &&
      Options.All.Contains(Options.ArmBand) && Options.IsKnownSlot(Options.ArmBand) &&
      !Options.IsExcludedSlot(Options.ArmBand) && Options.IsGear(Options.ArmBand) &&
      Options.IsExcludedSlot("Dogtag") && Options.IsExcludedSlot("Scabbard") &&
      !Options.IsKnownSlot("Dogtag") && !Options.IsKnownSlot("Scabbard"),
    "ArmBand is a unique known gear option between Pockets and Backpack");
var questRows = Options.Rows.Where(r => r.Key == Options.Quests).ToList();
Check(questRows.Count == 1 && questRows[0].Zh.Contains("任务") &&
      questRows[0].En == "Quest status and progress" &&
      optionKeys.IndexOf(Options.Skills) + 1 == optionKeys.IndexOf(Options.Quests) &&
      optionKeys.IndexOf(Options.Quests) + 1 == optionKeys.IndexOf(Options.QuestBag) &&
      Options.All.Contains(Options.Quests) &&
      !Options.All.Contains("QuestStatus") && !Options.All.Contains("QuestProgress") &&
      Options.Rows.All(r => r.Key != "QuestStatus" && r.Key != "QuestProgress") &&
      !Options.IsGear(Options.Quests) &&
      Options.RestoreCompletedQuests == "RestoreCompletedQuests",
    "quests use one non-gear option row between Skills and QuestBag");

var root = Path.Combine(AppContext.BaseDirectory, "runs", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, "SPT_Runtime", "user", "profiles"));
Directory.SetCurrentDirectory(Path.Combine(root, "SPT_Runtime"));
string cfgDir = Directory.CreateDirectory(Path.Combine(root, "BepInEx", "config")).FullName;
string settings = Path.Combine(cfgDir, Options.Id + ".cfg");
string previous = Path.Combine(cfgDir, "com.regretpill.spt.cfg");
Check(!LocalSetup.ImportPreviousConfig(settings) && !File.Exists(settings), "clean install starts with no config");
File.WriteAllText(previous, "[General]\nLanguage = English\nSaveOnTransit = true");
Check(LocalSetup.ImportPreviousConfig(settings) && File.ReadAllText(settings) == File.ReadAllText(previous),
    "old GUID config is copied intact");
File.WriteAllText(settings, "edited");
Check(!LocalSetup.ImportPreviousConfig(settings) && File.ReadAllText(settings) == "edited",
    "existing settings take priority over old GUID");
void Configure(string[] off, string[] skip, bool? saveOnTransit = null)
{
    string Section(string name, string[] excluded) => "[" + name + "]\n" +
        string.Join("\n", Options.All.Select(k => $"# test\n{k} = {(!excluded.Contains(k)).ToString().ToLowerInvariant()}")) + "\n";
    string general = "[General]\nLanguage = Chinese\n" +
        (saveOnTransit == null ? "" : $"{Options.SaveOnTransit} = {saveOnTransit}\n");
    File.WriteAllText(settings, general + Section("Capture", off) + Section("Restore", skip));
}
Configure([], []);

var standard = ModdedFixture.LoadCharacterTemplate(runtime);
var p = json.Deserialize<PmcData>(standard.ToJsonString())!;
var id = new MongoId();
p.Id = new MongoId();
var full = new SptProfile
{
    ProfileInfo = new SPTarkov.Server.Core.Models.Eft.Profile.Info { ProfileId = id },
    CharacterData = new Characters { PmcData = p }
};
var inv = p.Inventory!;
// Standard BEAR template reuses several armor plate IDs before character creation.
foreach (var duplicate in inv.Items!.GroupBy(i => i.Id).SelectMany(g => g.Skip(1)).ToList())
    duplicate.Id = new MongoId();
var eq = inv.Equipment!.Value.ToString();
Item Slot(string key) => inv.Items!.Single(i => i.ParentId == eq && i.SlotId == key);
Item Add(string parent, string key)
{
    var i = new Item { Id = new MongoId(), ParentId = parent, SlotId = key, Template = Slot("Backpack").Template };
    inv.Items!.Add(i);
    return i;
}
var bag = Slot("Backpack");
var box = Add(bag.Id, "main");
var nested = Add(box.Id, "main");
nested.Upd = new Upd { StackObjectsCount = 17, Repairable = new UpdRepairable { Durability = 33, MaxDurability = 45 } };
nested.ExtensionData!["testExtra"] = "saved";
var special = Add(Slot(Options.Pockets).Id, "SpecialSlot1");
var other = Add(Slot(Options.Pockets).Id, "SpecialSlot2");
var questItem = Add(inv.QuestRaidItems!.Value, "main");
var stashQuest = Add(inv.QuestStashItems!.Value, "main");
var band = Add(eq, "ArmBand");
var bandBox = Add(band.Id, "main");
var bandItem = Add(bandBox.Id, "main");
bandItem.Upd = new Upd { StackObjectsCount = 9 };
bandItem.ExtensionData!["modMark"] = "band";
var dog = Add(eq, "Dogtag");
inv.FastPanel = new() { ["Item4"] = nested.Id };
inv.FavoriteItems = [nested.Id];
p.InsuredItems = [new InsuredItem { ItemId = bag.Id, TId = new MongoId() }];
p.Health!.Energy!.Current = 63;
p.Health.UpdateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
p.Skills!.Points = 123;
QuestStatus MakeQuest() => new() { QId = new MongoId(), StartTime = 1, Status = QuestStatusEnum.Started,
    StatusTimers = new() { [QuestStatusEnum.Started] = 1 }, CompletedConditions = ["first"] };
var main = MakeQuest();
var daily = MakeQuest();
var scav = MakeQuest();
var week = MakeQuest();
var scavWeek = MakeQuest();
var customScav = MakeQuest();
p.Quests = [main, daily, scav, week, scavWeek, customScav];
PmcDataRepeatableQuest Group(string name, QuestStatus q, string side = "Pmc")
{
    var entry = new RepeatableQuest
    {
        FailMessageText = "", Note = "", StartedMessageText = "", SuccessMessageText = "",
        DeclinePlayerMessage = "", CompletePlayerMessage = "", ChangeQuestMessageText = "",
        ProgressSource = "", IsKey = false, InstantComplete = false, SecretQuest = false,
        Status = default, RankingModes = [], GameModes = [], ArenaLocations = [],
        Id = q.QId, TraderId = new MongoId(), CanShowNotificationsInGame = true, ChangeCost = [],
        Conditions = new() { AvailableForFinish = [], AvailableForStart = [], Fail = [] },
        Description = "example", Name = "example", Location = "any", Image = "", Type = default,
        Side = side, Restartable = false
    };
    entry.QuestStatus = new() { QId = q.QId, Status = 2 };
    return new() { Name = name, ActiveQuests = [entry], ChangeRequirement = [] };
}
p.RepeatableQuests = [Group("Daily", daily), Group("Daily_Savage", scav, "Scav"), Group("Weekly", week),
    Group("Weekly_Savage", scavWeek), Group("CustomWeekly", customScav, "Scav")];
var achievement = new MongoId();
p.TaskConditionCounters = p.Quests.Select(q => q.QId).Append(achievement)
    .ToDictionary(x => x, x => new TaskConditionCounter { Id = x, SourceId = x, Value = 2 });
p.Variables = new() { [main.QId] = 11 };
var all = Options.All;
var snap = json.Serialize(Snapshot.Capture(full, all))!;
Snapshot Load() => json.Deserialize<Snapshot>(snap)!;
Check(Load().Tasks!.Recurring.ToHashSet().SetEquals([daily.QId, week.QId]), "both PMC repeatable periods captured");
Check(new[] { scav.QId, scavWeek.QId, customScav.QId, achievement }.All(q => !snap.Contains(q.ToString())),
    "Scav daily, weekly, custom Scav group and achievement counters excluded");
Check(!snap.Contains(stashQuest.Id.ToString()) &&
      !snap.Contains(dog.Id.ToString()) && !snap.Contains(Slot("Scabbard").Id.ToString()) &&
      !snap.Contains(inv.Stash!.Value.ToString()), "stash, dogtag and scabbard excluded");
var savedBand = Load().Gear!.Slots[Options.ArmBand];
Check(savedBand.Select(i => i.Id).ToHashSet().SetEquals([band.Id, bandBox.Id, bandItem.Id]) &&
      Load().Gear!.Slots[Options.CustomSlots].All(i =>
          i.Id != band.Id && i.Id != bandBox.Id && i.Id != bandItem.Id) &&
      Load().Gear!.Slots[Options.Pockets].All(i => i.Id != band.Id),
    "armband and nested contents captured under ArmBand only");
Check(Load().Gear!.Slots["Holster"].Count == 0 && Load().Gear!.Slots[Options.Pockets].All(i => i.Id != special.Id),
    "empty slots and independent special slots");
// A legacy snapshot lacks Daily IDs in all task fields.
var originalName = p.RepeatableQuests[0].Name;
p.RepeatableQuests[0].Name = "Daily_Savage";
var legacy = json.Deserialize<Snapshot>(json.Serialize(Snapshot.Capture(full, all)))!;
p.RepeatableQuests[0].Name = originalName;
daily.Status = QuestStatusEnum.AvailableForFinish;
p.TaskConditionCounters[daily.QId].Value = 9;
await legacy.Plan(full, [Options.Quests], _ => true).Commit(() => Task.CompletedTask);
Check(p.Quests.Single(q => q.QId == daily.QId).Status == QuestStatusEnum.AvailableForFinish &&
    p.TaskConditionCounters[daily.QId].Value == 9, "legacy snapshot keeps current PMC daily intact");

var newHolster = Add(eq, "Holster");
var replacementChild = Add(newHolster.Id, "mod");
var newPocketId = new MongoId();
var oldPocket = Slot(Options.Pockets);
foreach (var i in inv.Items!.Where(i => i.ParentId == oldPocket.Id.ToString())) i.ParentId = newPocketId;
oldPocket.Id = newPocketId;
special.Upd = new() { StackObjectsCount = 3 };
other.Upd = new() { StackObjectsCount = 4 };
bag.ParentId = inv.Stash!.Value;
bag.SlotId = "hideout";
nested.Upd.Repairable!.Durability = 1;
bandItem.Upd.StackObjectsCount = 1;
bandItem.ExtensionData!["modMark"] = "changed";
inv.FastPanel.Clear();
p.Health.Energy.Current = 8;
p.Skills.Points = 5;
foreach (var q in p.Quests) { q.Status = QuestStatusEnum.Fail; q.CompletedConditions = ["changed"]; }
foreach (var group in p.RepeatableQuests) group.ActiveQuests!.Single().QuestStatus!.Status = 5;
foreach (var counter in p.TaskConditionCounters.Values) counter.Value = 7;
p.Variables[main.QId] = 19;
var later = MakeQuest();
p.Quests.Add(later);
p.TaskConditionCounters[later.QId] = new() { Id = later.QId, SourceId = later.QId, Value = 1 };
var before = json.Serialize(full);
try
{
    await Load().Plan(full, all, _ => true).Commit(() => throw new IOException("test"));
    throw new Exception("expected rollback");
}
catch (IOException) { Check(before == json.Serialize(full), "failed save rolls back all staged changes"); }

await Load().Plan(full, [Options.Pockets, "SpecialSlot1"], _ => true).Commit(() => Task.CompletedTask);
Check(inv.Items!.Single(i => i.Id == special.Id).Upd == null &&
    inv.Items!.Single(i => i.Id == other.Id).Upd!.StackObjectsCount == 4 &&
    inv.Items!.Single(i => i.Id == other.Id).ParentId == Slot(Options.Pockets).Id.ToString(),
    "selective pocket replacement preserves and reparents other special equipment");
Check(p.Health.Energy.Current == 8 && p.Skills.Points == 5 && inv.Items!.Contains(newHolster), "unselected data untouched");
Check(Load().Tasks is { Status: not null, Completed: not null, Counters: not null, Variables: not null },
    "Quests snapshot stores status, completed conditions, counters and variables together");
var withoutQuests = json.Deserialize<Snapshot>(json.Serialize(Snapshot.Capture(full,
    all.Where(k => k != Options.Quests).ToHashSet())))!;
Check(withoutQuests.Tasks == null, "snapshot captured without Quests leaves tasks null");
await Load().Plan(full, [Options.Quests], _ => true).Commit(() => Task.CompletedTask);
Check(p.Quests.Single(q => q.QId == main.QId).Status == QuestStatusEnum.Started &&
    p.Quests.Single(q => q.QId == main.QId).CompletedConditions!.Single() == "first" &&
    p.TaskConditionCounters[main.QId].Value == 2 && p.Variables[main.QId] == 11 &&
    p.Quests.Single(q => q.QId == daily.QId).Status == QuestStatusEnum.Started &&
    p.Quests.Single(q => q.QId == daily.QId).CompletedConditions!.Single() == "first" &&
    p.TaskConditionCounters[daily.QId].Value == 2 &&
    p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == daily.QId).QuestStatus!.Status == 2,
    "Quests restore reverts status, conditions, counters, variables and repeatable cycle together");
p.Quests.Add(later);
await Load().Plan(full, all, _ => true).Commit(() => Task.CompletedTask);
Check(inv.Items!.All(i => i.Id != newHolster.Id && i.Id != replacementChild.Id), "empty slot deletes entire current tree");
var restoredBag = Slot("Backpack");
var restored = inv.Items!.Single(i => i.Id == inv.FastPanel["Item4"]);
Check(restoredBag.Id != bag.Id && bag.ParentId == inv.Stash.ToString() && nested.Upd.Repairable.Durability == 1 &&
    restored.Upd!.Repairable!.Durability == 33 && restored.Upd.StackObjectsCount == 17 &&
    restored.ExtensionData!["testExtra"]!.ToString() == "saved" &&
    inv.Items!.Single(i => i.Id.ToString() == restored.ParentId).ParentId == restoredBag.Id.ToString(),
    "nested contents, durability, extra fields, stash collision and binding");
Check(inv.Items!.Select(i => i.Id).Distinct().Count() == inv.Items!.Count &&
    p.InsuredItems!.Any(i => i.ItemId == restoredBag.Id) && inv.FavoriteItems!.Contains(restored.Id), "unique IDs, insurance and favorites");
var restoredBand = Slot("ArmBand");
var restoredBandBox = inv.Items!.Single(i => i.ParentId == restoredBand.Id.ToString() && i.SlotId == "main");
var restoredBandItem = inv.Items!.Single(i => i.ParentId == restoredBandBox.Id.ToString() && i.SlotId == "main");
Check(restoredBand.ParentId == eq && restoredBand.SlotId == "ArmBand" &&
      restoredBandItem.Upd!.StackObjectsCount == 9 &&
      restoredBandItem.ExtensionData!["modMark"]!.ToString() == "band",
    "armband root and nested contents restored");
Check(p.Health.Energy.Current == 63 && p.Skills.Points == 123, "health and skills restored");
Check(p.Quests.All(q => q.QId != later.QId) && !p.TaskConditionCounters.ContainsKey(later.QId) &&
    p.Quests.Single(q => q.QId == main.QId).CompletedConditions!.Single() == "first" &&
    p.TaskConditionCounters[main.QId].Value == 2 && p.Variables[main.QId] == 11, "task replacement, conditions, counters and variables");
Check(new[] { daily.QId, week.QId }.All(qid =>
    p.Quests.Single(q => q.QId == qid).Status == QuestStatusEnum.Started &&
    p.TaskConditionCounters[qid].Value == 2 &&
    p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == qid).QuestStatus!.Status == 2),
    "PMC daily and weekly status, nested state and progress restored");
Check(new[] { scav.QId, scavWeek.QId, customScav.QId }.All(qid =>
    p.Quests.Single(q => q.QId == qid).Status == QuestStatusEnum.Fail &&
    p.Quests.Single(q => q.QId == qid).CompletedConditions!.Single() == "changed" &&
    p.TaskConditionCounters[qid].Value == 7 &&
    p.RepeatableQuests.SelectMany(g => g.ActiveQuests!).Single(q => q.Id == qid).QuestStatus!.Status == 5)
    && p.TaskConditionCounters[achievement].Value == 7, "Scav repeatables and achievements remain unchanged");
var newDay = MakeQuest();
newDay.Status = QuestStatusEnum.Success;
p.Quests.RemoveAll(q => q.QId == daily.QId);
p.Quests.Add(newDay);
p.RepeatableQuests[0] = Group("Daily", newDay);
p.TaskConditionCounters.Remove(daily.QId);
p.TaskConditionCounters[newDay.QId] = new() { SourceId = newDay.QId, Id = newDay.QId, Value = 22 };
var newWeek = MakeQuest();
newWeek.Status = QuestStatusEnum.AvailableForFinish;
p.Quests.RemoveAll(q => q.QId == week.QId);
p.Quests.Add(newWeek);
p.RepeatableQuests[2] = Group("Weekly", newWeek);
await Load().Plan(full, [Options.Quests], _ => true).Commit(() => Task.CompletedTask);
Check(p.Quests.All(q => q.QId != daily.QId) && !p.TaskConditionCounters.ContainsKey(daily.QId) &&
    p.Quests.Single(q => q.QId == newDay.QId).Status == QuestStatusEnum.Success &&
    p.TaskConditionCounters[newDay.QId].Value == 22, "rerolled PMC daily retained without resurrecting old quest");
Check(p.Quests.All(q => q.QId != week.QId) && p.Quests.Single(q => q.QId == newWeek.QId).Status ==
    QuestStatusEnum.AvailableForFinish, "do not resurrect expired weeklies or overwrite a new rotation");
var wrongProfile = json.Deserialize<SptProfile>(json.Serialize(full))!;
wrongProfile.CharacterData!.PmcData!.Id = new MongoId();
try
{
    Load().Plan(wrongProfile, all, _ => true);
    throw new Exception("expected rejection");
}
catch (InvalidDataException) { Check(true, "foreign PMC snapshot rejected"); }

// SPT router, DI, JSON converters and SaveServer are real. Only the profile and paths are fixtures.
var time = new TimeUtil();
var config = json.DeserializeFromFile<CoreConfig>(Path.Combine(runtime, "SPT_Data", "configs", "core.json"))!;
var saves = new SaveServer(new FileUtil(), [], json, new HashUtil(null!), null!, null!, null!, config);
saves.AddProfile(full);
var activity = new ProfileActivityService(time, saves);
activity.AddActiveProfile(id, time.GetTimeStamp());
var table = Activator.CreateInstance<TemplateTable>() with
{
    Items = inv.Items!.Select(i => i.Template)
        .Distinct().ToDictionary(x => x, x => new TemplateItem { Id = x, Properties = null! }),
    Quests = new Dictionary<MongoId, Quest>
    {
        [main.QId] = ModdedFixture.QuestTemplate(main.QId)
    }
};
var locations = Activator.CreateInstance<LocationTable>();
var services = new ServiceCollection();
var handler = new DependencyInjectionHandler(services);
handler.AddInjectableTypesFromAssembly(typeof(RaidRouter).Assembly);
handler.InjectAll();
services.AddSingleton(saves).AddSingleton(activity).AddSingleton(json).AddSingleton(table)
    .AddSingleton(locations)
    .AddSingleton<IItemMailer>(new TestItemMailer())
    .AddSingleton(new HealthHelper(null!, time, null!))
    .AddSingleton(DispatchProxy.Create<ISptLogger<RaidService>, TestLogger>());
using var provider = services.BuildServiceProvider();
var routers = provider.GetServices<StaticRouter>().ToList();
var router = routers.OfType<RaidRouter>().Single();
var stateRouter = routers.OfType<RaidStateRouter>().Single();
var start = "/client/match/local/start";
const string request = """{"playerSide":"Pmc","location":"woods"}""";
var restore = json.Serialize(new { Pmc = p.Id.ToString(), Keys = all.ToArray() });
async Task<string> Chain(RaidRouter first, RaidStateRouter second, string route, string? body,
    MongoId sessionId, string output)
{
    string result = output;
    if (first.CanHandle(route))
        result = (string?)await first.HandleStaticAsync(route, body, sessionId, result) ?? "";
    if (second.CanHandle(route))
        result = (string?)await second.HandleStaticAsync(route, body, sessionId, result) ?? "";
    return result;
}
async Task<string> Send(string route, string? body, string output = "") =>
    await Chain(router, stateRouter, route, body, id, output);
async Task<string> Restore() => await Send(Options.RestorePath, restore);
Check(router.CanHandle(start) && !router.CanHandle("/client/match/local/end") &&
    stateRouter.CanHandle(start) && stateRouter.CanHandle("/client/match/local/end") &&
    typeof(RaidRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority <
    typeof(MatchStaticRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority &&
    typeof(RaidRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority <
    typeof(GameStaticRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority &&
    typeof(MatchStaticRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority <
    typeof(RaidStateRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority &&
    typeof(RaidRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority <
    typeof(NotifierStaticRouter).GetCustomAttribute<SPTarkov.DI.Annotations.Injectable>()!.TypePriority,
    "SPT DI and pre-raid router order before match, game, notifier and post-raid state routers");
Check((await Restore()).Contains("missing"), "missing snapshot blocked");
Configure([Options.Health], []);
Check(await Send(start, request, "original") == "original", "raid response passed through");
string path = Path.Combine("user", "RegretPill", id.ToString() + ".json");
var captured = File.ReadAllText(path);
Check(json.Deserialize<Snapshot>(captured)!.Health == null, "capture preferences enforced at server");
p.Health.Energy.Current = 4;
p.Skills.Points = 78;
await Send(start, """{"playerSide":"Savage"}""");
Check(captured == File.ReadAllText(path), "scav start leaves PMC snapshot unchanged");
activity.GetProfileActivityRaidData(id).LocationTransit = new LocationTransit { TransitionRaidId = "transit" };
await Send(start, request);
Check(captured == File.ReadAllText(path), "server-side map transfer preserves original snapshot");
activity.GetProfileActivityRaidData(id).LocationTransit = null;
activity.SetInRaid(id, true);
Check((await Restore()).Contains("raid"), "in-raid restore denied");
activity.SetInRaid(id, false);
await Send("/client/match/local/end", "{}");
Configure([], []);
Check((await Restore()).Contains("partial") && p.Health.Energy.Current == 4 && p.Skills.Points == 123,
    "latest snapshot cannot restore uncaptured fields");
await Send(start, request);
await Send("/client/match/local/end", "{}");
Configure([], [Options.Skills]);
p.Skills.Points = 92;
p.Health.Energy.Current = 2;
Check((await Restore()).Contains("ok") && p.Skills.Points == 92 && p.Health.Energy.Current == 4, "live restore preferences and health");
var disk = json.DeserializeFromFile<SptProfile>(Path.Combine("user", "profiles", id.ToString() + ".json"));
Check(disk!.CharacterData!.PmcData!.Skills!.Points == 92, "SPT saved the isolated profile");
const string transfer = """{"playerSide":"Pmc","transition":{"transitionRaidId":"hop","transitionCount":1}}""";
var beforeTransit = File.ReadAllText(path);
Configure([], [], false);
await Send(start, transfer);
Check(File.ReadAllText(path) == beforeTransit, "disabled client-reported transfer preserves snapshot");
Configure([Options.Health], [], true);
activity.GetProfileActivityRaidData(id).LocationTransit = new LocationTransit { TransitionRaidId = "next" };
await Send(start, request);
var hop = json.DeserializeFromFile<Snapshot>(path)!;
Check(hop.Skills!.Points == 92 && hop.Health == null, "server-reported transfer replaces snapshot with current selections");
activity.GetProfileActivityRaidData(id).LocationTransit = null;
p.Skills.Points = 94;
await Send(start, transfer);
Check(json.DeserializeFromFile<Snapshot>(path)!.Skills!.Points == 94, "enabled client-reported transfer replaces snapshot");
p.Skills.Points = 96;
await Send(start, """{"playerSide":"Savage","transition":{"transitionCount":1}}""");
Check(json.DeserializeFromFile<Snapshot>(path)!.Skills!.Points == 94, "Scav transfer never overwrites PMC data");
Configure([Options.Health], [], false);
await Send(start, transfer);
await Send("/client/match/local/end", "{}");
Check((await Restore()).Contains("ok") && p.Skills.Points == 94, "switch off mid-raid keeps last saved transfer for restore");
var unchanged = json.Serialize(full);
File.AppendAllText(settings, "Health = true\n");
Check((await Restore()).Contains("config") && unchanged == json.Serialize(full), "duplicate option blocks restore");
File.WriteAllText(settings, "[Capture]\nHealth = invalid\n");
Check((await Restore()).Contains("config") && unchanged == json.Serialize(full), "invalid option cannot modify a profile");
File.Move(settings, settings + ".off");
Check((await Restore()).Contains("config") && unchanged == json.Serialize(full), "missing config blocks restore");
Check(await Send(start, request, "unchanged") == "unchanged" &&
    File.Exists(path + ".pending"), "missing config does not break raid start or silently reuse old capture");
await Send("/client/match/local/end", "{}");
Configure([], []);
Check((await Restore()).Contains("failed"), "interrupted capture blocks stale restore");
const string gameStart = "/client/game/start";
activity.SetInRaid(id, true);
Check(await Send(gameStart, "{}", "original") == "original",
    "game start response passed through while clearing stale state");
Check(!activity.IsInRaid(id), "new client session clears stale in-raid flag");
Check(!File.Exists(path + ".pending"), "new client session removes interrupted snapshot marker");
p.Skills.Points = 55;
Check((await Restore()).Contains("partial") && p.Skills.Points == 94,
    "restore after abnormal exit uses last committed snapshot");
activity.SetInRaid(id, true);
p.Skills.Points = 44;
var restartedService = new RaidService(saves, new ProfileActivityService(time, saves), json, table, locations,
    new HealthHelper(null!, time, null!), DispatchProxy.Create<ISptLogger<RaidService>, TestLogger>(),
    new TestItemMailer());
var restartedRouter = new RaidRouter(json, restartedService);
var restartedStateRouter = new RaidStateRouter(json, restartedService);
var restartedResult = await Chain(restartedRouter, restartedStateRouter, Options.RestorePath, restore, id, "");
Check(restartedResult.Contains("partial") && p.Skills.Points == 94,
    "server restart restores persisted snapshot without a stale in-raid flag");
activity.SetInRaid(id, false);

await ModdedTests.Run(json, standard, Check);
await QuestRestoreTests.Run(json, standard, Check);
await FikaTests.Run(json, standard, runtime, clientPath, Check);
await CompatTests.Run(json, standard, runtime, Check);
await TemplateValidationTests.Run(json, standard, runtime, Check);
await StoryStateTests.Run(json, standard, runtime, Check);
await EndingSwitchTests.Run(json, standard, runtime, Check);
await EndingSwitchServiceTests.Run(json, standard, runtime, Check);
await TutorialRaidTests.Run(json, standard, runtime, Check);
await LegacySnapshotTests.Run(json, standard, runtime, Check);
await CustomSlotTests.Run(json, standard, runtime, Check);
await ClientTextTests.Run(runtime, clientPath, Check);
await MainThreadContextTests.Run(Check);
await GearListTests.Run(json, standard, Check);

if (args.Contains("--read-profiles"))
{
    foreach (var file in Directory.GetFiles(Path.Combine(runtime, "user", "profiles"), "*.json"))
    {
        // No SaveServer is attached to any real character. Test in memory only.
        var sample = json.DeserializeFromFile<SptProfile>(file)!;
        if (sample.CharacterData?.PmcData?.Inventory?.Equipment == null) continue;
        var pmc = sample.CharacterData.PmcData;
        string Items() => json.Serialize(pmc.Inventory!.Items!.OrderBy(i => i.Id).ToArray())!;
        string Daily()
        {
            var groups = (pmc.RepeatableQuests ?? []).Where(g => g.Name!.StartsWith("Daily")).ToList();
            var ids = groups.SelectMany(g => (g.ActiveQuests ?? []).Concat(g.InactiveQuests ?? []))
                .Select(q => q.Id).ToHashSet();
            return json.Serialize(new { groups, quests = pmc.Quests!.Where(q => ids.Contains(q.QId)).ToList(),
                counters = pmc.TaskConditionCounters!.Where(kv => kv.Value.SourceId is {} src && ids.Contains(src)).ToList() })!;
        }
        string itemsBefore = Items(), dailyBefore = Daily();
        var saved = json.Serialize(Snapshot.Capture(sample, all));
        var loaded = json.Deserialize<Snapshot>(saved)!;
        var activeQuests = (pmc.RepeatableQuests ?? []).SelectMany(g => g.ActiveQuests ?? []).ToList();
        if (activeQuests.Count > 0)
            Check(activeQuests.All(q => loaded.Tasks!.Recurring.Contains(q.Id) == (q.Side == "Pmc")),
                "local repeatables selected according to task side");
        await loaded.Plan(sample, all, _ => true).Commit(() => Task.CompletedTask);
        Check(itemsBefore == Items(), "all inventory item records unchanged by round trip");
        Check(dailyBefore == Daily(), "daily definitions, statuses, counters and order unchanged by round trip");
        Check(json.Deserialize<SptProfile>(json.Serialize(sample)) != null, "local profile round trip (in memory only)");
    }
}
Console.WriteLine($"{count} checks passed.");

public class TestLogger : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "Error") throw (Exception)args![1]!;
        return null;
    }
}
