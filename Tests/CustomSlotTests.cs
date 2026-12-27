using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;

namespace RegretPill.Tests;

// A slot a mod added is restored when the current template of its parent defines it, and the whole
// restore is refused when the template of one parent does not.
internal static class CustomSlotTests
{
    private const string Nested = "mod_custom_nested";

    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        await PocketSlotTheTemplateDefines(json, standard, runtime, check);
        await EquipmentRootSlotTheTemplateDefines(json, standard, runtime, check);
        await OneSlotNoTemplateDefines(json, standard, runtime, check);
    }

    private static Slot Named(string name) => new()
    {
        Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = name
    };

    private static TemplateItemProperties VanillaSpecialSlots() => new()
    {
        Slots = [Named("SpecialSlot1"), Named("SpecialSlot2"), Named("SpecialSlot3")]
    };

    private static MongoId Template(TestEnv env, TemplateItemProperties? properties = null)
    {
        var id = new MongoId();
        env.Table.Items[id] = new TemplateItem { Id = id, Parent = default, Properties = properties! };
        return id;
    }

    private static Item EquipmentRoot(Session s) => s.Fixture.Items.Single(i =>
        string.Equals(i.Id.ToString(), s.Fixture.EquipmentId, StringComparison.OrdinalIgnoreCase));

    private static async Task Capture(Session session)
    {
        await session.Start("Pmc");
        await session.End();
    }

    // Moves an item with its contents to the stash, so that a restored copy needs a new ID.
    private static void ToStash(Session s, Item item)
    {
        item.ParentId = s.Fixture.StashId;
        item.SlotId = "hideout";
    }

    private static async Task PocketSlotTheTemplateDefines(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Options.CustomSlots, Options.Pockets], [Options.CustomSlots], false);
        var s = env.AddSession(standard);
        var pocket = s.Fixture.Pocket;
        var pocketsProps = VanillaSpecialSlots();
        pocketsProps.Slots = [.. pocketsProps.Slots!, Named("SpecialSlot4")];
        env.Table.Items[pocket.Template] = new TemplateItem { Id = pocket.Template, Properties = pocketsProps };
        var itemTemplate = Template(env, new TemplateItemProperties { Slots = [Named(Nested)] });
        var contentTemplate = Template(env);
        var special = s.Fixture.Add(pocket, "SpecialSlot4", itemTemplate);
        var content = s.Fixture.Add(special, Nested, contentTemplate);
        await Capture(s);
        var captured = s.ReadSnapshot();
        ToStash(s, special);
        var reply = await s.Restore([Options.CustomSlots]);
        var restored = s.Fixture.Items.SingleOrDefault(i =>
            i.ParentId == pocket.Id.ToString() && i.SlotId == "SpecialSlot4");
        var restoredContent = s.Fixture.Items.SingleOrDefault(i => restored != null && i.ParentId == restored.Id.ToString());
        check(captured != null && captured.Gear!.Slots[Options.CustomSlots].Select(i => i.Id).ToHashSet()
                  .SetEquals([special.Id, content.Id]) &&
              captured.Gear.Slots[Options.Pockets].All(i => i.Id != special.Id && i.Id != content.Id),
            "an extra special slot the pockets template defines is captured under modded slots only");
        check(Code(reply) == "ok" && restored != null && restored.Template == itemTemplate && restored.Id != special.Id &&
              restoredContent is { Template: var contentTpl } && contentTpl == contentTemplate &&
              s.Fixture.Items.Single(i => i.Id == special.Id).ParentId == s.Fixture.StashId && s.Fixture.UniqueIds(),
            "an extra special slot the pockets template defines is restored under the current pockets with its contents");
    }

    private static async Task EquipmentRootSlotTheTemplateDefines(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Options.CustomSlots], [Options.CustomSlots], false);
        var s = env.AddSession(standard);
        var root = EquipmentRoot(s);
        var rootProps = new TemplateItemProperties
        {
            Slots = [Named("Backpack"), Named(Options.Pockets), Named("Belt"), Named("Sling")]
        };
        env.Table.Items[root.Template] = new TemplateItem { Id = root.Template, Properties = rootProps };
        var beltTemplate = Template(env, new TemplateItemProperties { Slots = [Named("mod_belt_pouch")] });
        var slingTemplate = Template(env);
        var pouchTemplate = Template(env);
        var belt = s.Fixture.Add(s.Fixture.EquipmentId, "Belt", beltTemplate);
        var sling = s.Fixture.Add(s.Fixture.EquipmentId, "Sling", slingTemplate);
        var pouch = s.Fixture.Add(belt, "mod_belt_pouch", pouchTemplate);
        await Capture(s);
        var captured = s.ReadSnapshot();
        ToStash(s, belt);
        ToStash(s, sling);
        var reply = await s.Restore([Options.CustomSlots]);
        var restoredBelt = s.Fixture.Items.SingleOrDefault(i => i.ParentId == s.Fixture.EquipmentId && i.SlotId == "Belt");
        var restoredSling = s.Fixture.Items.SingleOrDefault(i => i.ParentId == s.Fixture.EquipmentId && i.SlotId == "Sling");
        var restoredPouch = s.Fixture.Items.SingleOrDefault(i =>
            restoredBelt != null && i.ParentId == restoredBelt.Id.ToString() && i.SlotId == "mod_belt_pouch");
        check(captured != null && captured.Gear!.Slots[Options.CustomSlots].Select(i => i.Id).ToHashSet()
                  .SetEquals([belt.Id, sling.Id, pouch.Id]),
            "equipment slots a mod added are captured under modded slots");
        check(Code(reply) == "ok" && restoredBelt is { Template: var beltTpl } && beltTpl == beltTemplate &&
              restoredBelt.Id != belt.Id && restoredSling is { Template: var slingTpl } && slingTpl == slingTemplate &&
              restoredPouch is { Template: var pouchTpl } && pouchTpl == pouchTemplate && s.Fixture.UniqueIds(),
            "equipment slots a mod added are restored under the equipment root when its template defines them, contents included");

        // The mod is gone: the equipment root no longer has one of the slots.
        rootProps.Slots = [Named("Backpack"), Named(Options.Pockets), Named("Belt")];
        var before = json.Serialize(s.Fixture.Profile);
        var refused = await s.Restore([Options.CustomSlots]);
        check(Code(refused) == "invalid" && before == json.Serialize(s.Fixture.Profile),
            "a mod-added equipment slot the current equipment root does not define refuses the snapshot and changes nothing");
    }

    private static async Task OneSlotNoTemplateDefines(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig([Options.CustomSlots], [Options.CustomSlots], false);
        var s = env.AddSession(standard);
        var root = EquipmentRoot(s);
        var rootProps = new TemplateItemProperties { Slots = [Named("Backpack"), Named(Options.Pockets), Named("Belt")] };
        env.Table.Items[root.Template] = new TemplateItem { Id = root.Template, Properties = rootProps };
        var pocket = s.Fixture.Pocket;
        env.Table.Items[pocket.Template] = new TemplateItem { Id = pocket.Template, Properties = VanillaSpecialSlots() };
        var belt = s.Fixture.Add(s.Fixture.EquipmentId, "Belt", Template(env));
        var extra = s.Fixture.Add(pocket, "SpecialSlot4", Template(env));
        await Capture(s);
        ToStash(s, belt);
        ToStash(s, extra);
        var before = json.Serialize(s.Fixture.Profile);
        var reply = await s.Restore([Options.CustomSlots]);
        check(Code(reply) == "invalid" && before == json.Serialize(s.Fixture.Profile) &&
              s.Fixture.Items.All(i => i.SlotId != "Belt" && i.SlotId != "SpecialSlot4"),
            "one extra slot no current template defines refuses the whole modded-slot restore, slots that are defined included");
    }

    private static string? Code(string reply) => JsonNode.Parse(reply)?["Code"]?.GetValue<string>();
}
