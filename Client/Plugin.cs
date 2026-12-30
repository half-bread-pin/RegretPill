#nullable enable annotations
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.UI.Screens;
using SPTushonka.Common.Http;
using SPTushonka.Reflection.Il2Cpp;
using UnityEngine;
using Manager = ConfigurationManager.ConfigurationManager;

namespace RegretPill;

// ConfigurationManager reads fields of a tag with this type name by reflection.
internal sealed class ConfigurationManagerAttributes
{
    public string Category, DispName, Description;
    public int? Order;
    public bool? Browsable, ReadOnly, HideDefaultButton;
    public Action<ConfigEntryBase> CustomDrawer;
}

[BepInPlugin(Options.Id, "halfbreadpin-RegretPill", "1.0.2")]
// Every await below captures the plugin's own MainThreadContext, whose queue the per-frame update
// runs on the main thread. No SynchronizationContext installed by SPT or another plugin is relied on.
[BepInDependency("com.sptushonka.core", ">=5.0.0 <=5.0.1")]
[BepInDependency("com.sptushonka.singleplayer", ">=5.0.0 <=5.0.1")]
[BepInDependency(Manager.GUID)]
public sealed class Plugin : BasePlugin
{
    // BasePlugin is a plain class. This injected component supplies the per-frame Update.
    public sealed class FrameDriver : MonoBehaviour
    {
        public FrameDriver(IntPtr pointer) : base(pointer) { }
        internal Plugin? owner;
        public void Update() => owner?.Frame();
    }

    private sealed class Response
    {
        public string? Code { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public enum Language
    {
        [System.ComponentModel.Description("简体中文")] Chinese,
        [System.ComponentModel.Description("English")] English
    }
    private ConfigEntry<Language> language;
    private ConfigEntry<bool> saveOnTransit;
    private ConfigEntry<bool> restoreCompletedQuests;
    private ConfigEntry<bool> restoreEnding;
    private ConfigurationManagerAttributes completedTag;
    private readonly List<Action> translate = new();
    private readonly Dictionary<string, (ConfigEntry<bool> Save, ConfigEntry<bool> Restore)> flags = new();
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private bool rebuild, busy, syncing, settingsDirty, syncWarned, initialized;
    private int settingsVersion;
    private float syncRetryAt;
    private string status;
    private Manager manager;
    private readonly MainThreadContext context;
    private bool contextLogged;
    // Write-only. Keeps the managed wrapper of the injected component alive: if it were collected, the
    // next Unity callback would create a new wrapper through the IntPtr constructor with owner unset,
    // and the per-frame logic would stop silently.
    private FrameDriver driver;

    private string L(string zh, string en) => language.Value == Language.Chinese ? zh : en;

    public Plugin()
    {
        context = new(e => Log.LogError(e));
    }

    public override void Load()
    {
        // The hard dependency above guarantees that Configuration Manager has been instantiated already.
        var chainloader = IL2CPPChainloader.Instance;
        if (chainloader == null || !chainloader.Plugins.TryGetValue(Manager.GUID, out var plugin) ||
            !(plugin.Instance is Manager configManager))
        {
            Log.LogError("SPT Configuration Manager is unavailable. Check your SPT installation.");
            return;
        }
        manager = configManager;
        try
        {
            // BasePlugin creates ConfigFile without saving on init and only reads an existing file,
            // so the file left under the previous GUID can still be imported here.
            if (LocalSetup.ImportPreviousConfig(Config.ConfigFilePath)) Config.Reload();
            BindSettings();
            initialized = true;
            Log.LogInfo("RegretPill ready");
        }
        catch (Exception e)
        {
            Log.LogError("Could not initialize the RegretPill settings. Check BepInEx/config. " + e.Message);
        }
        driver = AddComponent<FrameDriver>();
        driver.owner = this;
    }

    private void BindSettings()
    {
        Config.SaveOnConfigSet = false;
        try
        {
            language = Config.Bind("General", "Language", Language.Chinese,
                new ConfigDescription("Language / 语言", null, Label(0, 3, "语言 / Language", "Language / 语言",
                    "切换此菜单的显示语言", "Change this menu's language", null)));
            language.SettingChanged += (_, _) => { Translate(); rebuild = true; };

            saveOnTransit = Config.Bind("General", Options.SaveOnTransit, false, new ConfigDescription(
                "Replace the PMC snapshot when entering another map during a raid.", null,
                Label(0, 2, "在战局内进行地图转移", "Save again on transit",
                    "开启后，每次 PMC 转场进入下一张地图时都会按当前保存选项覆盖上次快照。关闭时保留原快照。",
                    "On each PMC map transfer, replace the snapshot using the current capture settings. Leave off to keep the previous snapshot.", null)));
            saveOnTransit.SettingChanged += (_, _) => MarkSettingsChanged();

            restoreCompletedQuests = Config.Bind("General", Options.RestoreCompletedQuests, false, new ConfigDescription(
                "Restore quests completed after capture to the captured status and progress.", null,
                completedTag = Label(1, 0, "是否还原已完成任务进度", "Restore completed quests",
                    "开启后，捕获时未完成、还原时已完成的任务会还原为捕获时的状态和进度。关闭时（默认），这些已完成的任务保持不变。",
                    "When enabled, quests that were unfinished at capture and completed at restore time are reverted to the captured status and progress. When off (default), those completed quests are left untouched.", DrawCompletedQuests)));
            // This row keeps its Reset button. While the row is locked, ConfigurationManager's Set refuses the write.
            completedTag.HideDefaultButton = false;
            restoreCompletedQuests.SettingChanged += (_, _) => MarkSettingsChanged();

            restoreEnding = Config.Bind("General", Options.RestoreEnding, false, new ConfigDescription(
                "Roll back an achieved ending and its ending quests. Restoring completed quests is forced on while this is enabled.", null,
                Label(1, -1, "是否开启回退结局任务及进度功能", "Restore ending quests and progress",
                    "打开后，可以回退已达成的结局，但将自动开启保存和还原已完成任务功能，建议仅在开始结局任务前开启。",
                    "When enabled, an achieved ending can be rolled back. But the function of saving and restoring completed tasks will be automatically enabled. It is recommended to only open it before starting the ending task.", null)));
            restoreEnding.SettingChanged += (_, _) => { EnforceEnding(); rebuild = true; MarkSettingsChanged(); };
            EnforceEnding();
            // A reload sets the two switches in file order and raises SettingChanged only for a value that
            // changes, so the lock is applied again once every value has been read.
            Config.ConfigReloaded += (_, _) => EnforceEnding();

            Config.Bind("General", "RestoreButton", false, new ConfigDescription("Restore", null,
                Label(0, 1, "最近的 PMC 快照", "Latest PMC snapshot",
                    "仅限主菜单。选中的数据会被覆盖，快照中为空的栏位也会被清空。",
                    "Main menu only. Replaces the selected data. Empty saved slots clear current items.", DrawRestore)));

            int order = Options.Rows.Length;
            foreach (var row in Options.Rows)
            {
                var key = row.Key;
                string zh = "勾选进局保存后才能还原。还原会覆盖当前数据。";
                string en = "Capture is required for restore. Restoring replaces the current data.";
                if (key == Options.Quests)
                {
                    zh = "包含任务状态、阶段、计时器、已完成条件、计数器、变量、对话进度、VisitAPI/Astral Divide 自定义任务扩展状态、笔记与磁带图鉴、剧情笔记已读标记、已读任务目标，以及本期 PMC 每日和每周任务；排除 Scav 任务。建议同时选择随身任务物品。还原会覆盖任务状态和进度。";
                    en = "Includes quest status, stages, timers, completed conditions, counters, variables, dialogue progress, VisitAPI/Astral Divide custom quest extension state, the note and tape compendium, read markers for story notes, read quest objectives, and current PMC dailies and weeklies. Excludes Scav tasks. Selecting carried quest items as well is recommended. Restoring replaces quest status and progress.";
                }
                else if (key == Options.Pockets)
                {
                    zh = "包含口袋内物品。三个特殊装备栏分别设置，特殊装备 4 及以上由模组自定义插槽管理。还原会覆盖口袋内容。";
                    en = "Includes pocket contents. The three special slots have separate settings; extra special slots are covered by Modded slots. Restoring replaces pocket contents.";
                }
                else if (key == Options.ArmBand)
                {
                    zh = "包含臂带及其内部全部物品。部分模组会把腰带或容器装入此栏位，其中的物品也会一并保存和还原。若快照中此栏为空，还原将清空此栏。";
                    en = "Includes the armband and all item contents. Mods can equip belts or containers in this slot; their contents are saved and restored too. An empty saved slot clears this slot.";
                }
                else if (key == Options.CustomSlots)
                {
                    zh = "包含模组新增的装备栏和特殊装备栏（例如特殊装备 4 及以上）。若快照中这些栏位为空，还原会清空它们。";
                    en = "Includes mod-added equipment slots and extra special slots (such as Special slots 4+). Empty saved slots are cleared on restore.";
                }
                else if (Options.IsGear(key))
                {
                    zh = "包含全部嵌套物品和耐久度。若快照中此栏为空，还原将清空此栏。";
                    en = "Includes durability and all nested items. Empty saved slots are cleared on restore.";
                }

                var capture = Config.Bind("Capture", key, true,
                    new ConfigDescription(en, null, Label(Options.IsGear(key) && key != Options.QuestBag ? 2 : 1,
                        order--, row.Zh, row.En, zh, en, _ => DrawPair(key))));
                var restore = Config.Bind("Restore", key, true, new ConfigDescription("Restore " + row.En, null,
                    new ConfigurationManagerAttributes { Browsable = false }));
                flags.Add(key, (capture, restore));
                void Enforce()
                {
                    if (!capture.Value && restore.Value) restore.Value = false;
                }
                capture.SettingChanged += (_, _) => Enforce();
                restore.SettingChanged += (_, _) => Enforce();
                Enforce();
                capture.SettingChanged += (_, _) => MarkSettingsChanged();
                restore.SettingChanged += (_, _) => MarkSettingsChanged();
            }
            Translate();
            Config.Save();
        }
        finally { Config.SaveOnConfigSet = true; }
        MarkSettingsChanged();
    }

    private void MarkSettingsChanged()
    {
        settingsVersion++;
        settingsDirty = true;
    }

    // While ending rollback is on, completed quests are always restored and the setting cannot be turned off.
    private void EnforceEnding()
    {
        if (restoreEnding.Value && !restoreCompletedQuests.Value) restoreCompletedQuests.Value = true;
        completedTag.ReadOnly = restoreEnding.Value;
    }

    private ConfigurationManagerAttributes Label(int section, int order, string zh, string en,
        string tipZh, string tipEn, Action<ConfigEntryBase> draw)
    {
        // ConfigurationManager copies these fields by value when it builds its list, so Translate()
        // has to be followed by manager.BuildSettingList() (rebuild flag handled in Update).
        var tag = new ConfigurationManagerAttributes { Order = order, CustomDrawer = draw, HideDefaultButton = true };
        translate.Add(() =>
        {
            tag.DispName = L(zh, en);
            tag.Description = L(tipZh, tipEn);
            tag.Category = section switch
            {
                0 => L("0. 操作", "0. Controls"),
                1 => L("1. 角色和任务", "1. Character and quests"),
                _ => L("2. 装备和容器", "2. Equipment and containers")
            };
        });
        return tag;
    }

    private void Translate()
    {
        foreach (var change in translate) change();
    }

    // Per-frame entry of FrameDriver, on the game's main thread. The plugin's context is current for the
    // whole call and the context found on entry is restored afterwards, so ConfigurationManager, SPT and
    // other plugins are unaffected. Every async method started below captures it: each await queues its
    // continuation here and the next frame runs it, whatever SynchronizationContext is otherwise installed.
    private void Frame()
    {
        if (!contextLogged)
        {
            contextLogged = true;
            // Tells in game whether another plugin leaves a SynchronizationContext on the main thread.
            var outer = SynchronizationContext.Current;
            Log.LogInfo("Frame update entered with SynchronizationContext.Current = " +
                (outer == null ? "none" : outer.GetType().FullName));
        }
        using var scope = context.Enter();
        context.RunPending();
        Update();
    }

    private void Update()
    {
        if (rebuild)
        {
            rebuild = false;
            manager?.BuildSettingList();
        }
        if (!initialized || !settingsDirty || syncing || saveOnTransit == null ||
            restoreCompletedQuests == null || restoreEnding == null || Time.realtimeSinceStartup < syncRetryAt || !SessionReady()) return;
        syncing = true;
        _ = PushInBackground();
    }

    // TarkovApplication.Session is IEftSession in the interop assemblies; Profile comes from IProfileSession.
    private bool SessionReady() => TarkovApplication.Exist(out var app) && app.Session?.Profile != null;

    private async Task PushInBackground()
    {
        try { await PushSettingsAsync(false); }
        catch (Exception e) { FailSync("network", e.Message); }
        finally { syncing = false; }
    }

    private async Task<string?> PushSettingsAsync(bool force)
    {
        if (!force && !settingsDirty) return null;
        await syncGate.WaitAsync();
        try
        {
            if (!force && !settingsDirty) return null;
            int version = settingsVersion;
            string body = JsonSerializer.Serialize(new
            {
                Capture = flags.ToDictionary(kv => kv.Key, kv => kv.Value.Save.Value),
                SaveOnTransit = saveOnTransit.Value,
                RestoreCompletedQuests = restoreCompletedQuests.Value,
                RestoreEnding = restoreEnding.Value
            });
            string response;
            try { response = await RequestHandler.PostJsonAsync(Options.SettingsPath, body); }
            catch (Exception e) { return FailSync("network", e.Message); }
            string code;
            try { code = ReadCode(response); }
            catch (Exception e) { return FailSync("network", e.Message); }
            if (code != "ok")
            {
                if (string.IsNullOrEmpty(code))
                    return FailSync("network", "server returned no code");
                return FailSync(code == "config" ? "config" : "network", "server returned " + code);
            }
            if (settingsVersion == version) settingsDirty = false;
            syncWarned = false;
            syncRetryAt = 0;
            return null;
        }
        finally { syncGate.Release(); }
    }

    // The code property of the server reply is matched regardless of its casing.
    private static string? ReadCode(string? response) =>
        string.IsNullOrEmpty(response) ? null : JsonSerializer.Deserialize<Response>(response, JsonOptions)?.Code;

    private string FailSync(string status, string message)
    {
        syncRetryAt = Time.realtimeSinceStartup + 10f;
        if (syncWarned)
        {
            Log.LogDebug("Settings sync retry: " + message);
            return status;
        }
        syncWarned = true;
        Log.LogWarning("Could not sync RegretPill settings; retrying. " + message);
        return status;
    }

    private void DrawPair(string key)
    {
        var pair = flags[key];
        bool enabled = GUI.enabled;
        GUILayout.BeginHorizontal();
        try
        {
            GUI.enabled = enabled && !busy;
            // The interop GUILayout members take an array of layout options; a managed array converts implicitly.
            pair.Save.Value = GUILayout.Toggle(pair.Save.Value, L("进局保存", "Capture"), new[] { GUILayout.Width(125f) });
            GUI.enabled = enabled && !busy && pair.Save.Value;
            bool restore = GUILayout.Toggle(pair.Restore.Value, L("还原", "Restore"));
            pair.Restore.Value = pair.Save.Value && restore;
        }
        finally { GUI.enabled = enabled; GUILayout.EndHorizontal(); }
    }

    // ConfigurationManager's default checkbox ignores ReadOnly, so the setting is drawn here:
    // same checkbox as the default one, greyed out and fixed while it is locked.
    private void DrawCompletedQuests(ConfigEntryBase entry)
    {
        bool enabled = GUI.enabled, locked = completedTag.ReadOnly == true;
        try
        {
            GUI.enabled = enabled && !locked;
            bool value = GUILayout.Toggle(restoreCompletedQuests.Value, restoreCompletedQuests.Value ? "Enabled" : "Disabled",
                new[] { GUILayout.ExpandWidth(true) });
            if (!locked) restoreCompletedQuests.Value = value;
        }
        finally { GUI.enabled = enabled; }
    }

    private static bool MainMenu() => TarkovApplication.Exist(out var app) &&
        app.Session?.Profile != null && EftScreenManager.Instance != null &&
        EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.MainMenu);

    // ConfigurationManager calls this drawer from OnGUI. The plugin's context is current for the whole
    // call, so the async restore started by the button captures it as well.
    private void DrawRestore(ConfigEntryBase entry)
    {
        using var scope = context.Enter();
        bool enabled = GUI.enabled;
        GUILayout.BeginVertical();
        try
        {
            bool menu = MainMenu();
            bool any = flags.Values.Any(f => f.Save.Value && f.Restore.Value);
            if ((!menu || !any) && (status == "ok" || status == "partial")) status = null;
            GUI.enabled = enabled && !busy && menu && any;
            if (GUILayout.Button(busy ? L("处理中…", "Working…") : L("还原", "Restore"), new[] { GUILayout.Height(28f) }))
                _ = RestoreAsync();
            GUI.enabled = enabled;
            var hint = !menu ? L("请返回主菜单", "Return to the main menu") :
                !any ? L("请先勾选还原项目", "Select data to restore") : Notice();
            if (!string.IsNullOrEmpty(hint)) GUILayout.Label(hint);
        }
        finally { GUI.enabled = enabled; GUILayout.EndVertical(); }
    }

    private string Notice() => status switch
    {
        "wait" => L("正在还原，请勿操作角色", "Restoring. Please wait."),
        "ok" => L("已还原，角色数据已重新加载", "Restored and reloaded."),
        "partial" => L("已还原，跳过了上次进局未保存的项目", "Restored. Uncaptured sections were skipped."),
        "missing" => L("没有快照，请先以 PMC 进入战局", "No snapshot. Start a PMC raid first."),
        "empty" => L("上次进局未保存这些项目", "None of these sections were captured."),
        "profile" => L("角色不匹配，未还原", "Profile mismatch. Nothing restored."),
        "busy" => L("服务端繁忙，请稍后再试", "Server busy. Try again shortly."),
        "raid" => L("服务端仍在战局中，请等待结算", "Server still in raid. Wait for raid end."),
        "reload" => L("已写入，请重启客户端刷新角色", "Saved. Restart the client to reload."),
        "config" => L("配置缺失或无效，请检查 BepInEx/config 后重启游戏", "Check the file in BepInEx/config and restart the game."),
        "conflict" => L("口袋槽位取决于已完成任务，请开启“是否还原已完成任务进度”并同时还原口袋与任务", "Pockets depend on completed quests. Enable restoring completed quests and restore pockets and quests together."),
        "invalid" => L("还原已取消：物品与当前物品模板不兼容，请检查物品包或先整理角色", "Restore cancelled: items no longer match the current item templates. Check the item pack or tidy the character first."),
        "network" => L("无法确认结果，请检查服务端并重启客户端", "No confirmation. Check the server and restart the client."),
        "failed" => L("还原失败，请检查服务端日志和快照", "Restore failed. Check the server log and snapshot."),
        _ => L("将覆盖所选项目，空栏也会清空", "Replaces selected data, including empty slots.")
    };

    private async Task RestoreAsync()
    {
        if (busy || !MainMenu() || !TarkovApplication.Exist(out var app)) return;
        busy = true;
        status = "wait";
        bool applied = false;
        try
        {
            var session = app.Session;
            var keys = flags.Where(kv => kv.Value.Save.Value && kv.Value.Restore.Value)
                .Select(kv => kv.Key).ToArray();
            try { Config.Save(); }
            catch (Exception e)
            {
                status = "config";
                Log.LogError("Could not save RegretPill settings. " + e.Message);
                return;
            }
            // Leave the IMGUI event before doing any work that can recreate menu objects.
            // Every continuation below is queued on MainThreadContext and runs in a later frame's update.
            await Task.Yield();
            string? error;
            try { error = await PushSettingsAsync(true); }
            catch (Exception e) { error = FailSync("network", e.Message); }
            if (error != null)
            {
                status = error;
                Log.LogWarning("Restore cancelled because settings sync failed: " + error);
                return;
            }
            // Il2Cpp tasks are wrapped into managed tasks by AsManaged().
            await session.FlushOperationQueue().AsManaged();
            // Compare native pointers: interop interface wrappers are not guaranteed to be the same managed object.
            if (!MainMenu() || session.Pointer != app.Session.Pointer) { status = "profile"; return; }
            string body = JsonSerializer.Serialize(new { Pmc = session.Profile.Id, Keys = keys });
            string response = await RequestHandler.PostJsonAsync(Options.RestorePath, body);
            string? code = ReadCode(response);
            if (code != "ok" && code != "partial")
            {
                status = string.IsNullOrEmpty(code) ? "network" : code;
                Log.LogWarning("Restore not completed: " + status);
                return;
            }
            applied = true;
            // Rebuild the same session through EFT's built-in mode-switch path.
            // GetProfiles alone leaves the inventory and quest controllers pointing at old objects.
            await app.RecreateBackend(session.GameMode, true).AsManaged();
            status = code;
            Log.LogInfo("Restore completed: " + code);
        }
        catch (Exception e)
        {
            status = applied ? "reload" : "network";
            Log.LogError(e);
        }
        finally { busy = false; }
    }
}
