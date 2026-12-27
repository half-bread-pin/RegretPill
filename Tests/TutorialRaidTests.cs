using System.Text.Json.Nodes;
using SPTarkov.Server.Core.Utils;
using Options = RegretPill.Options;

namespace RegretPill.Tests;

// A tutorial raid does not merge its outcome into the profile, so it must not replace the snapshot
// of the raid before it.
internal static class TutorialRaidTests
{
    private const string RaidStart = "/client/match/local/start";
    private const string Output = "raid-out";

    public static async Task Run(JsonUtil json, JsonNode standard, string runtime, Action<bool, string> check)
    {
        // No raid before it: nothing is saved, and the raid state is still tracked.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, Options.Skills], [Options.Health, Options.Skills], false);
            var s = env.AddSession(standard);
            var before = json.Serialize(s.Fixture.Profile);
            var start = await s.Send(RaidStart, MapRules.Start("sandbox_start"), Output);
            check(start == Output && !s.Exists && !File.Exists(s.PendingPath) &&
                  before == json.Serialize(s.Fixture.Profile),
                "a tutorial raid start passes through, saves no snapshot and no pending marker and leaves the profile as it is");
            var inRaid = await s.Restore([Options.Health, Options.Skills]);
            check(SettingsText.Code(inRaid) == "raid",
                "a tutorial raid start still marks the session as in raid");
            var end = await s.End(Output);
            var after = await s.Restore([Options.Health, Options.Skills]);
            check(end == Output && SettingsText.Code(after) == "missing",
                "a tutorial raid end clears the raid state and there is still no snapshot to restore");
        }

        // A raid before it: its snapshot is the one that stays.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, Options.Skills], [Options.Health, Options.Skills], false);
            var s = env.AddSession(standard);
            s.Pmc.Skills!.Points = 10;
            await s.Send(RaidStart, MapRules.Start("woods"), Output);
            var taken = s.SnapshotText();
            await s.End();
            s.Pmc.Skills.Points = 77;
            var start = await s.Send(RaidStart, MapRules.Start("sandbox_start"), Output);
            check(start == Output && taken != null && taken == s.SnapshotText() && !File.Exists(s.PendingPath),
                "a tutorial raid start leaves the snapshot of the raid before as it was and writes no pending marker");
            await s.End();
            var restored = await s.Restore([Options.Health, Options.Skills]);
            check(SettingsText.Code(restored) == "ok" && s.Pmc.Skills.Points == 10,
                "the snapshot from before the tutorial raid is still the one that restores");
        }

        // The name of the tutorial map whatever its case, and a tutorial raid entered by transit.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, Options.Skills], [Options.Health, Options.Skills], false);
            var s = env.AddSession(standard);
            await s.Send(RaidStart, MapRules.Start("SANDBOX_START"), Output);
            check(!s.Exists && !File.Exists(s.PendingPath),
                "the tutorial map is known whatever the case of its name");
            await s.End();
            await s.Send(RaidStart, MapRules.Start("Sandbox_Start", transit: true), Output);
            check(!s.Exists && !File.Exists(s.PendingPath),
                "a tutorial raid entered by transit saves nothing either");
            await s.End();
        }

        // The other maps of the same area are ordinary raids.
        using (var env = TestEnv.Create(json, runtime))
        {
            env.WriteConfig([Options.Health, Options.Skills], [Options.Health, Options.Skills], false);
            var s = env.AddSession(standard);
            s.Pmc.Skills!.Points = 10;
            await s.Send(RaidStart, MapRules.Start("sandbox"), Output);
            var sandbox = s.ReadSnapshot();
            await s.End();
            check(sandbox != null && sandbox.Skills!.Points == 10,
                "a raid on another map of the training area captures a snapshot as usual");
            s.Pmc.Skills.Points = 20;
            await s.Send(RaidStart, MapRules.Start("sandbox_high"), Output);
            var high = s.ReadSnapshot();
            await s.End();
            check(high != null && high.Skills!.Points == 20,
                "a raid on the high part of the training area captures a snapshot as usual");
        }
    }
}
