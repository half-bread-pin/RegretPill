using System;
using System.Collections.Generic;
using System.Linq;

namespace RegretPill;

internal static class Options
{
    public const string Id = "com.halfbreadpin.regretpill";
    public const string SaveOnTransit = "SaveOnTransit";
    public const string RestoreCompletedQuests = "RestoreCompletedQuests";
    public const string RestoreEnding = "RestoreEnding";
    public const string RestorePath = "/regretpill/restore";
    public const string SettingsPath = "/regretpill/settings";
    public const string Health = "Health", Skills = "Skills", Quests = "Quests",
        QuestBag = "QuestRaidItems", Pockets = "Pockets",
        ArmBand = "ArmBand", CustomSlots = "CustomSlots";

    // Keys are stable across languages. Vanilla keys double as EFT slot identifiers;
    // QuestRaidItems and CustomSlots are option keys.
    public static readonly (string Key, string En, string Zh)[] Rows =
    {
        (Health, "Health and effects", "健康状态和伤势"),
        (Skills, "Skills and mastery", "技能和武器精通"),
        (Quests, "Quest status and progress", "任务状态和进度"),
        (QuestBag, "Carried quest items", "随身任务物品"),
        ("Earpiece", "Earpiece", "耳机"),
        ("Headwear", "Headwear", "头部装备"),
        ("FaceCover", "Face cover", "面部装备"),
        ("ArmorVest", "Body armor", "身体护甲"),
        ("Eyewear", "Eyewear", "眼部装备"),
        ("Holster", "Holster", "枪套"),
        ("FirstPrimaryWeapon", "Primary weapon 1", "主武器 1"),
        ("SecondPrimaryWeapon", "Primary weapon 2", "主武器 2"),
        ("TacticalVest", "Tactical rig", "战术胸挂"),
        (Pockets, "Pockets", "口袋"),
        (ArmBand, "Armband", "臂带"),
        ("Backpack", "Backpack", "背包"),
        ("SecuredContainer", "Secure container", "安全箱"),
        ("SpecialSlot1", "Special slot 1", "特殊装备 1"),
        ("SpecialSlot2", "Special slot 2", "特殊装备 2"),
        ("SpecialSlot3", "Special slot 3", "特殊装备 3"),
        (CustomSlots, "Modded slots", "模组自定义插槽")
    };

    public static readonly HashSet<string> All = new HashSet<string>(Rows.Select(x => x.Key));
    public static readonly HashSet<string> ExcludedSlots = new(StringComparer.OrdinalIgnoreCase)
        { "Dogtag", "Scabbard" };
    public static readonly HashSet<string> KnownSlots = new(
        Rows.Select(x => x.Key).Where(k => k != CustomSlots && k != QuestBag && IsGear(k)),
        StringComparer.OrdinalIgnoreCase);
    public static bool IsSpecial(string key) => key.Contains("SpecialSlot", StringComparison.OrdinalIgnoreCase);
    public static bool IsExcludedSlot(string slot) => ExcludedSlots.Contains(slot);
    public static bool IsKnownSlot(string slot) => KnownSlots.Contains(slot);
    public static bool IsGear(string key) => key != Health && key != Skills && key != Quests;
}
