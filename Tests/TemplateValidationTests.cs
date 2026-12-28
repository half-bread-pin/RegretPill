using System.Text.Json;
using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;

namespace RegretPill.Tests;

internal static class TemplateValidationTests
{
    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        await ScalarLimits(json, standard, runtime, check);
        await GridRules(json, standard, runtime, check);
        await StackSlotRules(json, standard, runtime, check);
        await SlotFilterRules(json, standard, runtime, check);
        await EffectiveSizes(json, standard, runtime, check);
        await FoldableHeightReduction(json, standard, runtime, check);
        await CartridgeAndStackSlotLimits(json, standard, runtime, check);
        await UnknownAndRootSlots(json, standard, runtime, check);
        await GridLocationRequired(json, standard, runtime, check);
        await MultiFilterGridRules(json, standard, runtime, check);
        await ValidItemsRestore(json, standard, runtime, check);
        await MissingTemplateStillFails(json, standard, runtime, check);
    }

    private static async Task ScalarLimits(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, "Backpack"], [Options.Health, "Backpack"], false);
            var s = env.AddSession(standard);
            s.Pmc.Health!.Energy!.Current = 63;
            var bag = s.Fixture.Slot("Backpack");
            var stackTpl = Template(env, new TemplateItemProperties { StackMaxSize = 5 });
            var stackItem = s.Fixture.Add(bag, "main", stackTpl);
            stackItem.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            stackItem.Upd = new Upd { StackObjectsCount = 5 };
            await Capture(s);
            env.Table.Items[stackTpl]!.Properties!.StackMaxSize = 2;
            s.Pmc.Health.Energy.Current = 8;
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.Health, "Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before &&
                  s.Pmc.Health.Energy.Current == 8,
                "restored stack exceeding current StackMaxSize returns invalid and rolls back staged health");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var keyTpl = Template(env, new TemplateItemProperties { MaximumNumberOfUsage = 3 });
            var key = s.Fixture.Add(bag, "main", keyTpl);
            key.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            key.Upd = new Upd { Key = new UpdKey { NumberOfUsages = 4 } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "restored key exceeding MaximumNumberOfUsage returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var medKitTpl = Template(env, new TemplateItemProperties { MaxHpResource = 100 });
            var medKit = s.Fixture.Add(bag, "main", medKitTpl);
            medKit.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            medKit.Upd = new Upd { MedKit = new UpdMedKit { HpResource = 120 } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "restored medkit exceeding MaxHpResource returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var foodTpl = Template(env, new TemplateItemProperties { MaxResource = 100 });
            var food = s.Fixture.Add(bag, "main", foodTpl);
            food.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            food.Upd = new Upd { FoodDrink = new UpdFoodDrink { HpPercent = 120 } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "restored food exceeding MaxResource returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var amuletTpl = Template(env, new TemplateItemProperties { MaxUsages = 1 });
            var amulet = s.Fixture.Add(bag, "main", amuletTpl);
            amulet.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            amulet.Upd = new Upd { CultistAmulet = new UpdCultistAmulet { NumberOfUsages = 2 } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "restored cultist amulet exceeding MaxUsages returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var kitTpl = Template(env, new TemplateItemProperties { MaxRepairResource = 4 });
            var kit = s.Fixture.Add(bag, "main", kitTpl);
            kit.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            kit.Upd = new Upd { RepairKit = new UpdRepairKit { Resource = 5 } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "restored repair kit exceeding MaxRepairResource returns invalid");
        }
    }

    private static async Task GridRules(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var gridProps = new GridProperties { CellsH = 2, CellsV = 2 };
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[] { new Grid { Name = "main", Id = "main", Properties = gridProps } }
            });
            var itemTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var child = s.Fixture.Add(container, "main", itemTpl);
            child.Location = new ItemLocation { X = 1, Y = 1, R = ItemRotation.Horizontal };
            await Capture(s);
            gridProps.CellsH = 1;
            gridProps.CellsV = 1;
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "container grid shrink making restored item out of bounds returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var gridProps = new GridProperties { CellsH = 2, CellsV = 2 };
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[] { new Grid { Name = "main", Id = "main", Properties = gridProps } }
            });
            var itemTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var child = s.Fixture.Add(container, "main", itemTpl);
            child.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            await Capture(s);
            var grid = env.Table.Items[containerTpl]!.Properties!.Grids!.First();
            grid.Name = "other";
            grid.Id = "other";
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "grid slot name mismatch with grid location returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 4, Height = 4,
                Grids = new[]
                {
                    new Grid { Name = "main", Id = "main", Properties = new GridProperties { CellsH = 4, CellsV = 4 } }
                }
            });
            var itemTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var first = s.Fixture.Add(container, "main", itemTpl);
            first.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var second = s.Fixture.Add(container, "main", itemTpl);
            second.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "overlapping restored items in the same grid return invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[]
                {
                    new Grid { Name = "main", Id = "main", Properties = new GridProperties { CellsH = 2, CellsV = 2 } }
                }
            });
            var itemTpl = Template(env, new TemplateItemProperties { Width = 2, Height = 1 });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var child = s.Fixture.Add(container, "main", itemTpl);
            child.Location = new ItemLocation { X = 0, Y = 1, R = ItemRotation.Vertical };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "vertical rotation swaps item dimensions when checking grid bounds");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var baseTpl = Template(env, new TemplateItemProperties());
            var otherTpl = Template(env, new TemplateItemProperties());
            var childTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var gridProps = new GridProperties
            {
                CellsH = 2, CellsV = 2,
                Filters = new[] { new GridFilter { Filter = new HashSet<MongoId> { otherTpl } } }
            };
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[] { new Grid { Name = "main", Id = "main", Properties = gridProps } }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var child = s.Fixture.Add(container, "main", childTpl);
            child.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var rejected = await s.Restore(["Backpack"]);
            check(Code(rejected) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "grid filter excluding restored item template returns invalid");

            gridProps.Filters = new[] { new GridFilter { Filter = new HashSet<MongoId> { childTpl } } };
            var matched = await s.Restore(["Backpack"]);
            check(Code(matched) == "ok", "grid filter matching restored item template allows restore");

            env.Table.Items[childTpl]!.Parent = baseTpl;
            gridProps.Filters = new[] { new GridFilter { Filter = new HashSet<MongoId> { baseTpl } } };
            var ancestor = await s.Restore(["Backpack"]);
            check(Code(ancestor) == "ok", "grid filter matching restored item base class allows restore");

            gridProps.Filters = new[]
            {
                new GridFilter
                {
                    Filter = new HashSet<MongoId> { childTpl },
                    ExcludedFilter = new HashSet<MongoId> { childTpl }
                }
            };
            var excluded = await s.Restore(["Backpack"]);
            check(Code(excluded) == "invalid", "grid filter excluded list rejects restored item template");
        }
    }

    private static async Task StackSlotRules(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig(["Backpack"], ["Backpack"], false);
        var s = env.AddSession(standard);
        var bag = s.Fixture.Slot("Backpack");
        var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
        var otherTpl = Template(env, new TemplateItemProperties());
        var stackSlot = new StackSlot
        {
            Name = "cartridges",
            Id = "0",
            MaxCount = 10,
            Properties = new StackSlotProperties
            {
                Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } }
            }
        };
        var boxTpl = Template(env, new TemplateItemProperties
        {
            StackSlots = new[] { stackSlot }
        });
        var box = s.Fixture.Add(bag, "main", boxTpl);
        box.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        var ammo = s.Fixture.Add(box, "cartridges", ammoTpl);
        ammo.Upd = new Upd { StackObjectsCount = 11 };
        await Capture(s);
        var before = json.Serialize(s.Fixture.Profile);
        var tooMany = await s.Restore(["Backpack"]);
        check(Code(tooMany) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
            "ammo box child stack exceeding StackSlot MaxCount returns invalid");

        stackSlot.MaxCount = 50;
        var withinMax = await s.Restore(["Backpack"]);
        check(Code(withinMax) == "ok", "ammo box child stack within StackSlot MaxCount restores");

        stackSlot.Properties!.Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { otherTpl } } };
        var rejected = await s.Restore(["Backpack"]);
        check(Code(rejected) == "invalid", "ammo box StackSlot filter rejecting ammo returns invalid");

        stackSlot.Properties!.Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } };
        var accepted = await s.Restore(["Backpack"]);
        check(Code(accepted) == "ok", "ammo box StackSlot filter accepting ammo restores");
    }

    private static async Task SlotFilterRules(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
            var otherTpl = Template(env, new TemplateItemProperties());
            var cartridgeSlot = new Slot
            {
                Id = default, Parent = default,
                Name = "cartridges",
                Properties = new SlotProperties
                {
                    Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { otherTpl } } }
                }
            };
            var magTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Cartridges = new[] { cartridgeSlot }
            });
            var magazine = s.Fixture.Add(bag, "main", magTpl);
            magazine.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var ammo = s.Fixture.Add(magazine, "cartridges", ammoTpl);
            ammo.Upd = new Upd { StackObjectsCount = 5 };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var rejected = await s.Restore(["Backpack"]);
            check(Code(rejected) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "magazine cartridge slot filter rejecting ammo returns invalid");

            cartridgeSlot.Properties!.Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } };
            var accepted = await s.Restore(["Backpack"]);
            check(Code(accepted) == "ok", "magazine cartridge slot filter accepting ammo restores");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
            var otherTpl = Template(env, new TemplateItemProperties());
            var chamberSlot = new Slot
            {
                Id = default, Parent = default,
                Name = "patron_in_weapon",
                Properties = new SlotProperties
                {
                    Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { otherTpl } } }
                }
            };
            var weaponTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 1,
                Chambers = new[] { chamberSlot }
            });
            var weapon = s.Fixture.Add(bag, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var ammo = s.Fixture.Add(weapon, "patron_in_weapon", ammoTpl);
            ammo.Upd = new Upd { StackObjectsCount = 1 };
            await Capture(s);
            var rejected = await s.Restore(["Backpack"]);
            check(Code(rejected) == "invalid", "weapon chamber slot filter rejecting ammo returns invalid");

            chamberSlot.Properties!.Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } };
            var accepted = await s.Restore(["Backpack"]);
            check(Code(accepted) == "ok", "weapon chamber slot filter accepting ammo restores");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
            var otherTpl = Template(env, new TemplateItemProperties());
            var weaponSlot = new Slot
            {
                Id = default, Parent = default,
                Name = "mod_magazine",
                Properties = new SlotProperties
                {
                    Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { otherTpl } } }
                }
            };
            var weaponTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 1,
                Slots = new[] { weaponSlot }
            });
            var weapon = s.Fixture.Add(bag, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var ammo = s.Fixture.Add(weapon, "mod_magazine", ammoTpl);
            ammo.Upd = new Upd { StackObjectsCount = 1 };
            await Capture(s);
            var rejected = await s.Restore(["Backpack"]);
            check(Code(rejected) == "invalid", "slot filter rejecting restored item returns invalid");

            weaponSlot.Properties!.Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } };
            var accepted = await s.Restore(["Backpack"]);
            check(Code(accepted) == "ok", "slot filter accepting restored item restores");
        }
    }

    private static async Task ValidItemsRestore(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig(["Backpack"], ["Backpack"], false);
        var s = env.AddSession(standard);
        var bag = s.Fixture.Slot("Backpack");
        var baseTpl = Template(env, new TemplateItemProperties());
        var gridItemTpl = Template(env, new TemplateItemProperties { Width = 2, Height = 1 }, baseTpl);
        var containerTpl = Template(env, new TemplateItemProperties
        {
            Width = 2, Height = 2,
            Grids = new[]
            {
                new Grid
                {
                    Name = "main", Id = "main",
                    Properties = new GridProperties
                    {
                        CellsH = 2, CellsV = 2,
                        Filters = new[]
                        {
                            new GridFilter { Filter = new HashSet<MongoId> { baseTpl } }
                        }
                    }
                }
            }
        });
        var container = s.Fixture.Add(bag, "main", containerTpl);
        container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        var gridItem = s.Fixture.Add(container, "main", gridItemTpl);
        gridItem.Location = new ItemLocation { X = 1, Y = 0, R = ItemRotation.Vertical };
        gridItem.Upd = new Upd { StackObjectsCount = 1 };

        var keyTpl = Template(env, new TemplateItemProperties { MaximumNumberOfUsage = 3 });
        var key = s.Fixture.Add(bag, "main", keyTpl);
        key.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        key.Upd = new Upd { Key = new UpdKey { NumberOfUsages = 2 } };

        var medKitTpl = Template(env, new TemplateItemProperties { MaxHpResource = 100 });
        var medKit = s.Fixture.Add(bag, "main", medKitTpl);
        medKit.Location = new ItemLocation { X = 1, Y = 0, R = ItemRotation.Horizontal };
        medKit.Upd = new Upd { MedKit = new UpdMedKit { HpResource = 80 } };

        var foodTpl = Template(env, new TemplateItemProperties { MaxResource = 100 });
        var food = s.Fixture.Add(bag, "main", foodTpl);
        food.Location = new ItemLocation { X = 2, Y = 0, R = ItemRotation.Horizontal };
        food.Upd = new Upd { FoodDrink = new UpdFoodDrink { HpPercent = 60 } };

        var boxAmmoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
        var boxTpl = Template(env, new TemplateItemProperties
        {
            Width = 1, Height = 1,
            StackSlots = new[]
            {
                new StackSlot
                {
                    Name = "cartridges", Id = "0", MaxCount = 10,
                    Properties = new StackSlotProperties
                    {
                        Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { boxAmmoTpl } } }
                    }
                }
            }
        });
        var box = s.Fixture.Add(bag, "main", boxTpl);
        box.Location = new ItemLocation { X = 3, Y = 0, R = ItemRotation.Horizontal };
        var boxAmmo = s.Fixture.Add(box, "cartridges", boxAmmoTpl);
        boxAmmo.Upd = new Upd { StackObjectsCount = 7 };

        var magAmmoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
        var magTpl = Template(env, new TemplateItemProperties
        {
            Width = 1, Height = 1,
            Cartridges = new[]
            {
                new Slot
                {
                    Id = default, Parent = default,
                    Name = "cartridges",
                    Properties = new SlotProperties
                    {
                        Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { magAmmoTpl } } }
                    }
                }
            }
        });
        var magazine = s.Fixture.Add(bag, "main", magTpl);
        magazine.Location = new ItemLocation { X = 4, Y = 0, R = ItemRotation.Horizontal };
        var magAmmo = s.Fixture.Add(magazine, "cartridges", magAmmoTpl);
        magAmmo.Upd = new Upd { StackObjectsCount = 5 };

        await Capture(s);
        var reply = await s.Restore(["Backpack"]);
        var restoredContainer = s.Fixture.Items.Single(i => i.Template == containerTpl);
        var restoredGridItem = s.Fixture.Items.Single(i => i.Template == gridItemTpl);
        var restoredKey = s.Fixture.Items.Single(i => i.Template == keyTpl);
        var restoredMedKit = s.Fixture.Items.Single(i => i.Template == medKitTpl);
        var restoredFood = s.Fixture.Items.Single(i => i.Template == foodTpl);
        var restoredBoxAmmo = s.Fixture.Items.Single(i => i.Template == boxAmmoTpl);
        var restoredMagAmmo = s.Fixture.Items.Single(i => i.Template == magAmmoTpl);
        var location = restoredGridItem.GetParsedLocation();
        check(Code(reply) == "ok" &&
              restoredGridItem.ParentId == restoredContainer.Id.ToString() &&
              location is { X: 1, Y: 0 } && location.IsVertical() &&
              restoredKey.Upd!.Key!.NumberOfUsages == 2 &&
              restoredMedKit.Upd!.MedKit!.HpResource == 80 &&
              restoredFood.Upd!.FoodDrink!.HpPercent == 60 &&
              restoredBoxAmmo.Upd!.StackObjectsCount == 7 &&
              restoredMagAmmo.Upd!.StackObjectsCount == 5,
            "template-compatible custom items restore successfully and preserve Upd and layout");
    }

    private static async Task MissingTemplateStillFails(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime, throwOnError: false);
        env.WriteConfig(["Backpack"], ["Backpack"], false);
        var s = env.AddSession(standard);
        var bag = s.Fixture.Slot("Backpack");
        var tpl = Template(env, new TemplateItemProperties { StackMaxSize = 5 });
        var item = s.Fixture.Add(bag, "main", tpl);
        item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        item.Upd = new Upd { StackObjectsCount = 1 };
        await Capture(s);
        env.Table.Items.Remove(tpl);
        var saved = s.Fixture.Load(s.SnapshotText()!);
        var before = json.Serialize(s.Fixture.Profile);
        Exception? directError = null;
        try { await s.Fixture.Plan(saved, ["Backpack"]); }
        catch (Exception e) { directError = e; }
        var reply = await s.Restore(["Backpack"]);
        check(directError is InvalidDataException && directError is not TemplateConflictException &&
              Code(reply) == "failed" && json.Serialize(s.Fixture.Profile) == before,
            "missing item template throws InvalidDataException and restore returns failed without mutation");
    }

    private static async Task EffectiveSizes(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemTpl = Template(env, new TemplateItemProperties
            {
                Width = 4, Height = 1, Foldable = true, SizeReduceRight = 2
            });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 1 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            await Capture(s);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok", "folded restored item fits 2x1 grid using reduced effective width");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemTpl = Template(env, new TemplateItemProperties
            {
                Width = 4, Height = 1, Foldable = true, SizeReduceRight = 2
            });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 1 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = false } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "unfolded item width 4 exceeds 2x1 grid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponBaseTpl = Template(env, new TemplateItemProperties(), BaseClasses.WEAPON);
            var weaponTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_scope" } }
            }, weaponBaseTpl);
            var scopeTpl = Template(env, new TemplateItemProperties { ExtraSizeRight = 2 });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 2 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var weapon = s.Fixture.Add(container, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(weapon, "mod_scope", scopeTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "weapon attached mod ExtraSizeRight expands effective size beyond 2x2 grid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponBaseTpl = Template(env, new TemplateItemProperties(), BaseClasses.WEAPON);
            var weaponTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_scope" } }
            }, weaponBaseTpl);
            var scopeTpl = Template(env, new TemplateItemProperties { ExtraSizeRight = 2 });
            var siblingTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 4, Height = 2,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 4, CellsV = 2 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var weapon = s.Fixture.Add(container, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(weapon, "mod_scope", scopeTpl);
            var sibling = s.Fixture.Add(container, "main", siblingTpl);
            sibling.Location = new ItemLocation { X = 2, Y = 0, R = ItemRotation.Horizontal };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "sibling overlap uses weapon effective size including attached mod ExtraSizeRight");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponBaseTpl = Template(env, new TemplateItemProperties(), BaseClasses.WEAPON);
            var weaponTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_a" } }
            }, weaponBaseTpl);
            var modATpl = Template(env, new TemplateItemProperties
            {
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_b" } }
            });
            var modBTpl = Template(env, new TemplateItemProperties { ExtraSizeRight = 2 });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 1 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var weapon = s.Fixture.Add(container, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var modA = s.Fixture.Add(weapon, "mod_a", modATpl);
            s.Fixture.Add(modA, "mod_b", modBTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "nested mod_ attachment ExtraSizeRight expands weapon effective size");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponBaseTpl = Template(env, new TemplateItemProperties(), BaseClasses.WEAPON);
            var weaponTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_a" }, new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_b" } }
            }, weaponBaseTpl);
            var childTpl = Template(env, new TemplateItemProperties
            {
                ExtraSizeRight = 2, ExtraSizeForceAdd = true
            });
            var containerProps = new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 5, CellsV = 1 }
                    }
                }
            };
            var containerTpl = Template(env, containerProps);
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var weapon = s.Fixture.Add(container, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(weapon, "mod_a", childTpl);
            s.Fixture.Add(weapon, "mod_b", childTpl);
            await Capture(s);
            var fits = await s.Restore(["Backpack"]);
            check(Code(fits) == "ok", "ForceAdd attachment extras stack to 5x1 effective width");
            containerProps.Grids!.First().Properties!.CellsH = 4;
            var before = json.Serialize(s.Fixture.Profile);
            var tooBig = await s.Restore(["Backpack"]);
            check(Code(tooBig) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "ForceAdd attachment stacking exceeds 4x1 grid width");
        }
    }

    private static async Task FoldableHeightReduction(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        async Task<string> FoldedReply(Action<TemplateItemProperties>? configure, int itemY, int cellsV,
            bool folded = true, ItemRotation rotation = ItemRotation.Horizontal, int cellsH = 2)
        {
            using var env = TestEnv.Create(json, runtime);
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemProps = new TemplateItemProperties { Width = 2, Height = 2, Foldable = true };
            configure?.Invoke(itemProps);
            var itemTpl = Template(env, itemProps);
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = cellsH, Height = cellsV,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = cellsH, CellsV = cellsV }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = itemY, R = rotation };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = folded } };
            await Capture(s);
            return await s.Restore(["Backpack"]);
        }

        check(Code(await FoldedReply(p => p.ExtensionData!["SizeReduceDown"] = 1, 1, 2)) == "ok",
            "folded item with SizeReduceDown fits grid bottom using reduced height");
        check(Code(await FoldedReply(
                p => p.ExtensionData!["SizeReduceDown"] = JsonSerializer.SerializeToElement(1), 1, 2)) == "ok",
            "folded item reads SizeReduceDown from JsonElement");
        check(Code(await FoldedReply(
                p => p.ExtensionData!["SizeReduceDown"] = JsonNode.Parse("1")!, 1, 2)) == "ok",
            "folded item reads SizeReduceDown from JsonNode");
        check(Code(await FoldedReply(p => p.ExtensionData!["SizeReduceDown"] = 5, 1, 1)) == "invalid",
            "folded height reduction clamps to 1 and still rejects grid overflow");

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemProps = new TemplateItemProperties { Width = 2, Height = 2, Foldable = true };
            itemProps.ExtensionData!["SizeReduceDown"] = 1;
            var itemTpl = Template(env, itemProps);
            var siblingTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 2 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            var sibling = s.Fixture.Add(container, "main", siblingTpl);
            sibling.Location = new ItemLocation { X = 0, Y = 1, R = ItemRotation.Horizontal };
            await Capture(s);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok",
                "folded item with SizeReduceDown avoids overlap with neighbor below");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemProps = new TemplateItemProperties { Width = 2, Height = 2, Foldable = true };
            itemProps.ExtensionData!["SizeReduceDown"] = 1;
            var itemTpl = Template(env, itemProps);
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 2 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 1, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = false } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "unfolded item with SizeReduceDown still conflicts with full height");
        }

        check(Code(await FoldedReply(null, 1, 2)) == "invalid",
            "folded item missing SizeReduceDown keeps full height and conflicts");
        check(Code(await FoldedReply(p => p.ExtensionData!["SizeReduceDown"] = "bad", 1, 2)) == "invalid",
            "folded item invalid SizeReduceDown text is treated as zero");
        check(Code(await FoldedReply(p => p.ExtensionData!["SizeReduceDown"] = -2, 1, 2)) == "invalid",
            "folded item negative SizeReduceDown is treated as zero");
        check(Code(await FoldedReply(
                p => p.ExtensionData!["SizeReduceDown"] = JsonSerializer.SerializeToElement(new { value = 1 }),
                1, 2)) == "invalid",
            "folded item non-numeric SizeReduceDown JSON value is treated as zero");

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemProps = new TemplateItemProperties
            {
                Width = 4, Height = 2, Foldable = true, SizeReduceRight = 2
            };
            itemProps.ExtensionData!["SizeReduceDown"] = 1;
            var itemTpl = Template(env, itemProps);
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 1 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            await Capture(s);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok",
                "folded item still applies width reduction alongside height reduction");
        }

        check(Code(await FoldedReply(p =>
            {
                p.Foldable = false;
                p.ExtensionData!["SizeReduceDown"] = 1;
            }, 1, 2)) == "invalid",
            "non-foldable item ignores folded height reduction");

        check(Code(await FoldedReply(p =>
            {
                p.FoldedSlot = "mod_folded";
                p.ExtensionData!["SizeReduceDown"] = 1;
            }, 1, 2)) == "invalid",
            "folded item with FoldedSlot ignores height reduction");

        check(Code(await FoldedReply(p =>
            {
                p.Width = 4;
                p.Height = 1;
                p.FoldedSlot = "mod_folded";
                p.SizeReduceRight = 2;
            }, 0, 1)) == "invalid",
            "folded item with FoldedSlot ignores width reduction");

        check(Code(await FoldedReply(p => p.ExtensionData!["SizeReduceDown"] = 1, 0, 2,
                rotation: ItemRotation.Vertical, cellsH: 1)) == "ok",
            "folded vertical item uses reduced height as width");

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemProps = new TemplateItemProperties
            {
                Width = 2, Height = 1, Foldable = true, SizeReduceRight = -3
            };
            var itemTpl = Template(env, itemProps);
            var siblingTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 4, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 4, CellsV = 1 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            var sibling = s.Fixture.Add(container, "main", siblingTpl);
            sibling.Location = new ItemLocation { X = 2, Y = 0, R = ItemRotation.Horizontal };
            await Capture(s);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok",
                "folded item negative SizeReduceRight does not expand width into sibling");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var itemProps = new TemplateItemProperties
            {
                Width = 2, Height = 1, Foldable = true, SizeReduceRight = -3
            };
            var itemTpl = Template(env, itemProps);
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 1, CellsV = 1 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "folded item negative SizeReduceRight still validates normal width");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponBaseTpl = Template(env, new TemplateItemProperties(), BaseClasses.WEAPON);
            var itemProps = new TemplateItemProperties
            {
                Width = 2, Height = 2, Foldable = true,
                Slots = new[]
                {
                    new Slot
                    {
                        Id = default, Parent = default,
                        Properties = new SlotProperties { Filters = [] },
                        Name = "mod_scope"
                    }
                }
            };
            itemProps.ExtensionData!["SizeReduceDown"] = 2;
            var itemTpl = Template(env, itemProps, weaponBaseTpl);
            var childTpl = Template(env, new TemplateItemProperties
            {
                ExtraSizeRight = 1, ExtraSizeDown = 3
            });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 3, Height = 4,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 3, CellsV = 4 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            s.Fixture.Add(item, "mod_scope", childTpl);
            await Capture(s);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok",
                "folded variable-size item applies reduced base height before ExtraSize contributions");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponBaseTpl = Template(env, new TemplateItemProperties(), BaseClasses.WEAPON);
            var itemProps = new TemplateItemProperties
            {
                Width = 2, Height = 2, Foldable = true,
                Slots = new[]
                {
                    new Slot
                    {
                        Id = default, Parent = default,
                        Properties = new SlotProperties { Filters = [] },
                        Name = "mod_scope"
                    }
                }
            };
            itemProps.ExtensionData!["SizeReduceDown"] = 2;
            var itemTpl = Template(env, itemProps, weaponBaseTpl);
            var childTpl = Template(env, new TemplateItemProperties
            {
                ExtraSizeRight = 1, ExtraSizeDown = 3
            });
            var siblingTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 4, Height = 4,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 4, CellsV = 4 }
                    }
                }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var item = s.Fixture.Add(container, "main", itemTpl);
            item.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            item.Upd = new Upd { Foldable = new UpdFoldable { Folded = true } };
            s.Fixture.Add(item, "mod_scope", childTpl);
            var sibling = s.Fixture.Add(container, "main", siblingTpl);
            sibling.Location = new ItemLocation { X = 2, Y = 3, R = ItemRotation.Horizontal };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "folded variable-size item ExtraSizeRight and Down expand the reduced base size into a sibling");
        }
    }

    private static async Task CartridgeAndStackSlotLimits(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        async Task<string> MagazineReply(ItemLocationOrIndex? firstLocation, ItemLocationOrIndex? secondLocation,
            int firstCount, int secondCount, double maxCount = 10, bool withSecond = true)
        {
            using var env = TestEnv.Create(json, runtime);
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
            var slot = new Slot
            {
                Id = default, Parent = default,
                Name = "cartridges", MaxCount = maxCount,
                Properties = new SlotProperties
                {
                    Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } }
                }
            };
            var magTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1, Cartridges = new[] { slot }
            });
            var mag = s.Fixture.Add(bag, "main", magTpl);
            mag.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var first = s.Fixture.Add(mag, "cartridges", ammoTpl);
            first.Location = firstLocation;
            first.Upd = new Upd { StackObjectsCount = firstCount };
            if (withSecond)
            {
                var second = s.Fixture.Add(mag, "cartridges", ammoTpl);
                second.Location = secondLocation;
                second.Upd = new Upd { StackObjectsCount = secondCount };
            }
            await Capture(s);
            return await s.Restore(["Backpack"]);
        }

        check(Code(await MagazineReply(0, 1, 6, 4)) == "ok",
            "magazine 6+4 within MaxCount 10 and positions 0,1 restores");
        check(Code(await MagazineReply(0, 1, 6, 6)) == "invalid",
            "magazine 6+6 exceeding cartridge MaxCount 10 returns invalid");
        check(Code(await MagazineReply(0, 2, 3, 3)) == "invalid",
            "magazine non-contiguous cartridge positions 0,2 returns invalid");
        check(Code(await MagazineReply(0, 0, 3, 3)) == "invalid",
            "magazine duplicate cartridge positions 0,0 returns invalid");
        check(Code(await MagazineReply(new ItemLocation(), 1, 3, 3)) == "invalid",
            "magazine non-numeric cartridge position returns invalid");
        check(Code(await MagazineReply(null, null, 7, 0, 10, false)) == "ok",
            "single magazine cartridge stack without location restores");

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
            var stackSlot = new StackSlot
            {
                Name = "cartridges", Id = "0", MaxCount = 100,
                Properties = new StackSlotProperties
                {
                    Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } }
                }
            };
            var boxTpl = Template(env, new TemplateItemProperties
            {
                StackSlots = new[] { stackSlot }
            });
            var box = s.Fixture.Add(bag, "main", boxTpl);
            box.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var first = s.Fixture.Add(box, "cartridges", ammoTpl);
            first.Location = 0;
            first.Upd = new Upd { StackObjectsCount = 60 };
            var second = s.Fixture.Add(box, "cartridges", ammoTpl);
            second.Location = 1;
            second.Upd = new Upd { StackObjectsCount = 40 };
            await Capture(s);
            var within = await s.Restore(["Backpack"]);
            check(Code(within) == "ok",
                "stack slot 60+40 within MaxCount 100 and positions 0,1 restores");
            stackSlot.MaxCount = 70;
            var before = json.Serialize(s.Fixture.Profile);
            var shrunk = await s.Restore(["Backpack"]);
            check(Code(shrunk) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "shrunken stack slot MaxCount 70 rejects total stack count 100");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 60 });
            var stackSlot = new StackSlot
            {
                Name = "cartridges", Id = "0", MaxCount = 50,
                Properties = new StackSlotProperties
                {
                    Filters = new[] { new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } } }
                }
            };
            var boxTpl = Template(env, new TemplateItemProperties
            {
                StackSlots = new[] { stackSlot }
            });
            var box = s.Fixture.Add(bag, "main", boxTpl);
            box.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var first = s.Fixture.Add(box, "cartridges", ammoTpl);
            first.Location = 0;
            first.Upd = new Upd { StackObjectsCount = 50 };
            var second = s.Fixture.Add(box, "cartridges", ammoTpl);
            second.Location = 1;
            second.Upd = new Upd { StackObjectsCount = 50 };
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "stack slot 50+50 exceeding MaxCount 50 returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var ammoTpl = Template(env, new TemplateItemProperties { StackMaxSize = 10 });
            var filter = new SlotFilter { Filter = new HashSet<MongoId> { ammoTpl } };
            var slotProps = new SlotProperties { MaxStackCount = 1, Filters = new[] { filter } };
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[] { new Slot { Id = default, Parent = default, Name = "mod_ammo", Properties = slotProps } }
            });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var ammo = s.Fixture.Add(container, "mod_ammo", ammoTpl);
            ammo.Upd = new Upd { StackObjectsCount = 2 };
            await Capture(s);
            var slotMaxReply = await s.Restore(["Backpack"]);
            check(Code(slotMaxReply) == "invalid", "slot MaxStackCount 1 rejects restored stack of 2");
            slotProps.MaxStackCount = null;
            filter.MaxStackCount = 1;
            var before = json.Serialize(s.Fixture.Profile);
            var filterMaxReply = await s.Restore(["Backpack"]);
            check(Code(filterMaxReply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "slot filter MaxStackCount 1 rejects restored stack of 2");
        }
    }

    private static async Task UnknownAndRootSlots(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var weaponProps = new TemplateItemProperties
            {
                Width = 1, Height = 1,
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_magazine" } }
            };
            var weaponTpl = Template(env, weaponProps);
            var magTpl = Template(env, new TemplateItemProperties());
            var weapon = s.Fixture.Add(bag, "main", weaponTpl);
            weapon.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(weapon, "mod_magazine", magTpl);
            await Capture(s);
            var defined = await s.Restore(["Backpack"]);
            check(Code(defined) == "ok", "restored weapon attachment in defined slot passes");
            weaponProps.Slots = Array.Empty<Slot>();
            var before = json.Serialize(s.Fixture.Profile);
            var removed = await s.Restore(["Backpack"]);
            check(Code(removed) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "removing mod_magazine from weapon Slots rejects restored attachment");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var containerTpl = Template(env, new TemplateItemProperties { Width = 2, Height = 2 });
            var childTpl = Template(env, new TemplateItemProperties());
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(container, "", childTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "restored item with empty SlotId under populated parent template returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack", Options.ArmBand], ["Backpack", Options.ArmBand], false);
            var s = env.AddSession(standard);
            var eqRoot = s.Fixture.Items.Single(i =>
                string.Equals(i.Id.ToString(), s.Fixture.EquipmentId, StringComparison.OrdinalIgnoreCase));
            var eqProps = new TemplateItemProperties
            {
                Slots = new[]
                {
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "Backpack" },
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = Options.ArmBand },
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = Options.Pockets }
                }
            };
            env.Table.Items[eqRoot.Template] = new TemplateItem
            {
                Id = eqRoot.Template, Properties = eqProps
            };
            var armTpl = Template(env, new TemplateItemProperties());
            s.Fixture.Add(s.Fixture.EquipmentId, Options.ArmBand, armTpl);
            await Capture(s);
            var bagReply = await s.Restore(["Backpack"]);
            var armReply = await s.Restore([Options.ArmBand]);
            check(Code(bagReply) == "ok" && Code(armReply) == "ok",
                "root Backpack and ArmBand slots defined in Default Inventory restore");
            eqProps.Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = Options.ArmBand }, new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = Options.Pockets } };
            var beforeBag = json.Serialize(s.Fixture.Profile);
            var removedBag = await s.Restore(["Backpack"]);
            check(Code(removedBag) == "invalid" && json.Serialize(s.Fixture.Profile) == beforeBag,
                "removing Backpack slot from Default Inventory template rejects restore");
            eqProps.Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "Backpack" }, new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = Options.Pockets } };
            var beforeArm = json.Serialize(s.Fixture.Profile);
            var removedArm = await s.Restore([Options.ArmBand]);
            check(Code(removedArm) == "invalid" && json.Serialize(s.Fixture.Profile) == beforeArm,
                "removing ArmBand slot from Default Inventory template rejects restore");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["SpecialSlot1"], ["SpecialSlot1"], false);
            var s = env.AddSession(standard);
            var pocket = s.Fixture.Pocket;
            var pocketProps = new TemplateItemProperties
            {
                Slots = new[]
                {
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot1" },
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot2" },
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot3" }
                }
            };
            env.Table.Items[pocket.Template] = new TemplateItem
            {
                Id = pocket.Template, Properties = pocketProps
            };
            var specialTpl = Template(env, new TemplateItemProperties());
            s.Fixture.Add(pocket, "SpecialSlot1", specialTpl);
            await Capture(s);
            var defined = await s.Restore(["SpecialSlot1"]);
            check(Code(defined) == "ok", "SpecialSlot1 defined in Pockets template restores");
            pocketProps.Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot2" }, new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot3" } };
            var before = json.Serialize(s.Fixture.Profile);
            var removed = await s.Restore(["SpecialSlot1"]);
            check(Code(removed) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "removing SpecialSlot1 from Pockets template rejects restore");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.CustomSlots], [Options.CustomSlots], false);
            var s = env.AddSession(standard);
            var eqRoot = s.Fixture.Items.Single(i =>
                string.Equals(i.Id.ToString(), s.Fixture.EquipmentId, StringComparison.OrdinalIgnoreCase));
            var eqProps = new TemplateItemProperties
            {
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "Backpack" }, new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = Options.Pockets } }
            };
            env.Table.Items[eqRoot.Template] = new TemplateItem
            {
                Id = eqRoot.Template, Properties = eqProps
            };
            var beltTpl = Template(env, new TemplateItemProperties());
            s.Fixture.Add(s.Fixture.EquipmentId, "Belt", beltTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.CustomSlots]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "custom equipment-root slot missing from populated root template returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.CustomSlots], [Options.CustomSlots], false);
            var s = env.AddSession(standard);
            var pocket = s.Fixture.Pocket;
            var pocketProps = new TemplateItemProperties
            {
                Slots = new[]
                {
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot1" },
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot2" },
                    new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot3" }
                }
            };
            env.Table.Items[pocket.Template] = new TemplateItem
            {
                Id = pocket.Template, Properties = pocketProps
            };
            var specialTpl = Template(env, new TemplateItemProperties());
            s.Fixture.Add(pocket, "SpecialSlot4", specialTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.CustomSlots]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "SpecialSlot4 missing from populated Pockets template returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Pockets], [Options.Pockets], false);
            var s = env.AddSession(standard);
            var pocket = s.Fixture.Pocket;
            env.Table.Items[pocket.Template] = new TemplateItem
            {
                Id = pocket.Template,
                Properties = new TemplateItemProperties
                {
                    Slots = new[]
                    {
                        new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot1" },
                        new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot2" },
                        new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "SpecialSlot3" }
                    }
                }
            };
            var extraTpl = Template(env, new TemplateItemProperties());
            s.Fixture.Add(pocket, "pocket4", extraTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.Pockets]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "non-special unknown slot under Pockets returns invalid");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var parentTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Slots = new[] { new Slot { Id = default, Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_custom_slot" } }
            });
            var childTpl = Template(env, new TemplateItemProperties());
            var parent = s.Fixture.Add(bag, "main", parentTpl);
            parent.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(parent, "mod_custom_slot", childTpl);
            await Capture(s);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "ok", "custom internal slot defined in parent Slots restores");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var internalId = new MongoId().ToString();
            var parentTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Slots = new[] { new Slot { Parent = default, Properties = new SlotProperties { Filters = [] }, Name = "mod_slot", Id = internalId } }
            });
            var childTpl = Template(env, new TemplateItemProperties());
            var parent = s.Fixture.Add(bag, "main", parentTpl);
            parent.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            s.Fixture.Add(parent, internalId, childTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore(["Backpack"]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "internal slot id is not accepted as a restored SlotId");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.QuestBag], [Options.QuestBag], false);
            var s = env.AddSession(standard);
            var rootId = s.Fixture.Pmc.Inventory!.QuestRaidItems!.Value;
            var questRoot = s.Fixture.Items.Single(i => i.Id == rootId);
            env.Table.Items[questRoot.Template] = new TemplateItem
            {
                Id = questRoot.Template,
                Properties = new TemplateItemProperties
                {
                    Width = 1, Height = 1,
                    Grids = new[]
                    {
                        new Grid
                        {
                            Name = "hideout", Id = "hideout",
                            Properties = new GridProperties { CellsH = 10, CellsV = 28 }
                        }
                    }
                }
            };
            var questTpl = Template(env, new TemplateItemProperties());
            s.Fixture.Add(questRoot, "main", questTpl);
            await Capture(s);
            var before = json.Serialize(s.Fixture.Profile);
            var reply = await s.Restore([Options.QuestBag]);
            check(Code(reply) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
                "QuestRaidItems root rejects unknown slot");
        }

        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.QuestBag], [Options.QuestBag], false);
            var s = env.AddSession(standard);
            var rootId = s.Fixture.Pmc.Inventory!.QuestRaidItems!.Value;
            var questRoot = s.Fixture.Items.Single(i => i.Id == rootId);
            env.Table.Items[questRoot.Template] = new TemplateItem
            {
                Id = questRoot.Template,
                Properties = new TemplateItemProperties
                {
                    Width = 1, Height = 1,
                    Grids = new[]
                    {
                        new Grid
                        {
                            Name = "hideout", Id = "hideout",
                            Properties = new GridProperties { CellsH = 10, CellsV = 28 }
                        }
                    }
                }
            };
            var questTpl = Template(env, new TemplateItemProperties());
            var good = s.Fixture.Add(questRoot, "hideout", questTpl);
            good.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            await Capture(s);
            var reply = await s.Restore([Options.QuestBag]);
            check(Code(reply) == "ok", "QuestRaidItems grid child with matching slot restores");
        }
    }

    private static async Task GridLocationRequired(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        async Task<string> GridChildReply(Action<Item> configure)
        {
            using var env = TestEnv.Create(json, runtime);
            env.WriteConfig(["Backpack"], ["Backpack"], false);
            var s = env.AddSession(standard);
            var bag = s.Fixture.Slot("Backpack");
            var containerTpl = Template(env, new TemplateItemProperties
            {
                Width = 2, Height = 2,
                Grids = new[]
                {
                    new Grid
                    {
                        Name = "main", Id = "main",
                        Properties = new GridProperties { CellsH = 2, CellsV = 2 }
                    }
                }
            });
            var childTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 });
            var container = s.Fixture.Add(bag, "main", containerTpl);
            container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
            var child = s.Fixture.Add(container, "main", childTpl);
            configure(child);
            await Capture(s);
            return await s.Restore(["Backpack"]);
        }

        check(Code(await GridChildReply(child => child.Location = null!)) == "invalid",
            "grid child with null location returns invalid");
        check(Code(await GridChildReply(child => child.Location = new ItemLocation())) == "invalid",
            "grid child with empty location returns invalid");
        check(Code(await GridChildReply(child => child.Location = new ItemLocation { X = 0 })) == "invalid",
            "grid child with only one coordinate returns invalid");
    }

    private static async Task MultiFilterGridRules(JsonUtil json, JsonNode standard, string runtime,
        Action<bool, string> check)
    {
        using var env = TestEnv.Create(json, runtime);
        env.WriteConfig(["Backpack"], ["Backpack"], false);
        var s = env.AddSession(standard);
        var bag = s.Fixture.Slot("Backpack");
        var baseTpl = Template(env, new TemplateItemProperties());
        var childTpl = Template(env, new TemplateItemProperties { Width = 1, Height = 1 }, baseTpl);
        var otherTpl = Template(env, new TemplateItemProperties());
        var gridProps = new GridProperties { CellsH = 2, CellsV = 2 };
        var containerTpl = Template(env, new TemplateItemProperties
        {
            Width = 2, Height = 2,
            Grids = new[]
            {
                new Grid { Name = "main", Id = "main", Properties = gridProps }
            }
        });
        var container = s.Fixture.Add(bag, "main", containerTpl);
        container.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        var child = s.Fixture.Add(container, "main", childTpl);
        child.Location = new ItemLocation { X = 0, Y = 0, R = ItemRotation.Horizontal };
        await Capture(s);

        gridProps.Filters = new[]
        {
            new GridFilter
            {
                Filter = new HashSet<MongoId> { childTpl },
                ExcludedFilter = new HashSet<MongoId> { baseTpl }
            }
        };
        var before = json.Serialize(s.Fixture.Profile);
        var excluded = await s.Restore(["Backpack"]);
        check(Code(excluded) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
            "grid filter excluding base class ancestor rejects restored item");

        gridProps.Filters = new[]
        {
            new GridFilter { Filter = new HashSet<MongoId> { childTpl } },
            new GridFilter
            {
                Filter = new HashSet<MongoId> { childTpl },
                ExcludedFilter = new HashSet<MongoId> { childTpl }
            }
        };
        before = json.Serialize(s.Fixture.Profile);
        var mixed = await s.Restore(["Backpack"]);
        check(Code(mixed) == "invalid" && json.Serialize(s.Fixture.Profile) == before,
            "grid filters reject when any filter excludes restored item even if another allows it");

        gridProps.Filters = new[]
        {
            new GridFilter { Filter = new HashSet<MongoId> { childTpl } },
            new GridFilter
            {
                Filter = new HashSet<MongoId> { otherTpl },
                ExcludedFilter = new HashSet<MongoId> { otherTpl }
            }
        };
        var allowed = await s.Restore(["Backpack"]);
        check(Code(allowed) == "ok",
            "grid filters allow when one filter allows item and another excludes unrelated template");

        gridProps.Filters = new[] { new GridFilter { Filter = new HashSet<MongoId>() } };
        var emptyAllowed = await s.Restore(["Backpack"]);
        check(Code(emptyAllowed) == "ok",
            "grid filter with empty Filter allows item when no filter excludes it");
    }

    private static MongoId Template(TestEnv env, TemplateItemProperties? properties = null, MongoId? parent = null)
    {
        var id = new MongoId();
        env.Table.Items[id] = new TemplateItem
        {
            Id = id,
            Parent = parent ?? default,
            Properties = properties!
        };
        return id;
    }

    private static async Task Capture(Session session)
    {
        await session.Start("Pmc");
        await session.End();
    }

    private static string? Code(string reply) => JsonNode.Parse(reply)?["Code"]?.GetValue<string>();
}
