using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using BotBaseHealth = SPTarkov.Server.Core.Models.Eft.Common.Tables.BotBaseHealth;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Request;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Profile;
using SPTarkov.Server.Core.Utils;

namespace RegretPill;

public sealed class RestoreRequest : IRequestData
{
    public string? Pmc { get; set; }
    public string[]? Keys { get; set; }
}

public sealed class SettingsRequest : IRequestData
{
    public Dictionary<string, bool>? Capture { get; set; }
    public bool? SaveOnTransit { get; set; }
    public bool? RestoreCompletedQuests { get; set; }
    public bool? RestoreEnding { get; set; }
}

// MatchStaticRouter has priority 400000 and may wipe equipment on raid start.
// SPT runs matching routers in ascending order, passing the response through.
[Injectable(TypePriority = 399990)]
public sealed class RaidRouter(JsonUtil json, RaidService service) : StaticRouter(json,
[
    new RouteAction<StartLocalRaidRequestData>("/client/match/local/start",
        (_, request, id, output, _) => service.Start(request, id, output)),
    new RouteAction<EmptyRequestData>("/client/game/start",
        (_, _, id, output, _) => service.GameStart(id, output)),
    new RouteAction<EmptyRequestData>("/client/game/profile/list",
        (_, _, id, output, _) => service.ProfileList(id, output)),
    new RouteAction<UIDRequestData>("/client/game/profile/select",
        (_, _, id, output, _) => service.ProfileSelect(id, output)),
    new RouteAction<SettingsRequest>(Options.SettingsPath,
        (_, request, id, _, _) => service.SyncSettings(request, id)),
    new RouteAction<RestoreRequest>(Options.RestorePath,
        (_, request, id, _, _) => service.Restore(request, id))
]);

// Raid state changes only after SPT and Fika handlers succeed; an exception aborts the chain.
[Injectable(TypePriority = 400010)]
public sealed class RaidStateRouter(JsonUtil json, RaidService service) : StaticRouter(json,
[
    new RouteAction("/client/match/local/start",
        async (_, _, id, output, _) => (object)await service.MarkStarted(id, output)),
    new RouteAction<EndLocalRaidRequestData>("/client/match/local/end",
        (_, request, id, output, _) => service.End(request, id, output))
]);

[Injectable(InjectionType.Singleton)]
public sealed class RaidService
{
    private readonly SaveServer saves;
    private readonly ProfileActivityService activity;
    private readonly JsonUtil json;
    private readonly TemplateTable templates;
    private readonly LocationTable locations;
    private readonly HealthHelper health;
    private readonly ISptLogger<RaidService> log;
    private readonly IItemMailer? mailer;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string folder = Path.GetFullPath(Path.Combine("user", "RegretPill"));
    private readonly string config = Path.GetFullPath(Path.Combine("..", "BepInEx", "config", Options.Id + ".cfg"));
    private readonly HashSet<MongoId> activeRaids = [];
    private readonly Dictionary<MongoId, PendingHealth> pendingHealth = [];
    private readonly object fikaLock = new();
    private readonly Dictionary<MongoId, HashSet<MongoId>> fikaMatchPlayers = [];
    private readonly HashSet<(MongoId Match, MongoId Player)> fikaStarted = [];
    private readonly Dictionary<MongoId, MongoId> fikaPendingMatch = [];
    private readonly HashSet<MongoId> fikaSpectatorPending = [];
    private readonly HashSet<MongoId> fikaReconnectPending = [];
    private readonly SettingsStore settings;

    private const int PendingHealthSeconds = 120;

    private sealed record PendingHealth(MongoId Pmc, BotBaseHealth Health, DateTimeOffset Expires);

    private sealed class PocketConflictException : Exception;

    public RaidService(SaveServer saves, ProfileActivityService activity, JsonUtil json,
        TemplateTable templates, LocationTable locations, HealthHelper health, ISptLogger<RaidService> log,
        IItemMailer? mailer = null)
    {
        this.saves = saves;
        this.activity = activity;
        this.json = json;
        this.templates = templates;
        this.locations = locations;
        this.health = health;
        this.log = log;
        this.mailer = mailer;
        settings = new SettingsStore(json, folder, config, log);
    }

    public async ValueTask<string> Start(StartLocalRaidRequestData request, MongoId id, string? output)
    {
        if (id.IsEmpty) return output ?? "";
        await gate.WaitAsync();
        try
        {
            pendingHealth.Remove(id);
            bool fikaSkip = ConsumeFikaSkip(id, out var fikaReason);
            if (!string.Equals(request.PlayerSide, "pmc", StringComparison.OrdinalIgnoreCase)) return output ?? "";
            // A tutorial raid does not merge its outcome into the profile, so it must not replace
            // the snapshot of the raid before it.
            if (string.Equals(request.Location, "sandbox_start", StringComparison.OrdinalIgnoreCase))
                return output ?? "";
            // EFT may omit transition fields on the next map. SPT retains them until
            // MatchStaticRouter handles this request.
            bool transit = activity.GetProfileActivityRaidData(id).LocationTransit != null ||
                !string.IsNullOrEmpty(request.Transition?.TransitionRaidId) || request.Transition?.TransitionCount > 0;
            // The ending is played in the location that takes the story items away, which is only
            // reached by transit. With transit capture off the snapshot in use is the one taken
            // before it, so that is the one the marker goes onto.
            if (transit && !settings.SaveOnTransit(id))
            {
                if (TakesStoryItems(request.Location) && settings.RestoreEnding(id))
                {
                    // Without the marker the raid is restored like any other, so nothing else is held up.
                    try { MarkEndingRaid(id); }
                    catch (Exception e)
                    {
                        log.Warning("[RegretPill] Could not mark the PMC snapshot as ending raid. " +
                            $"This raid will not be restored as an ending raid. {e.Message}");
                    }
                }
                return output ?? "";
            }
            // Fika spectators and reconnecting players must not replace the snapshot of the raid
            // they are watching or returning to.
            if (fikaSkip)
            {
                log.Info($"[RegretPill] PMC snapshot not replaced: Fika {fikaReason} session.");
                return output ?? "";
            }
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, id + ".json");
            // Fail closed if capture fails. A stale snapshot must not appear to be the latest raid.
            File.WriteAllText(path + ".pending", "");
            var keys = settings.Capture(id);
            bool endingRaid = TakesStoryItems(request.Location) && settings.RestoreEnding(id);
            var profile = saves.GetProfile(id);
            var shot = Snapshot.Capture(profile, keys, StoryTemplates.Read(templates, locations));
            shot.EndingRaid = endingRaid;
            if (shot.Health != null)
            {
                // Account for time spent in the menu without updating the live profile.
                var copy = json.Deserialize<BotBaseHealth>(json.Serialize(shot.Health))!;
                health.UpdateProfileHealthValues(profile.CharacterData!.PmcData! with { Health = copy });
                shot.Health = copy;
            }
            var text = json.Serialize(shot) ?? throw new InvalidDataException();
            _ = json.Deserialize<Snapshot>(text) ?? throw new InvalidDataException();
            File.WriteAllText(path + ".pending", text);
            File.Move(path + ".pending", path, true);
            MarkFikaStarted(id);
            log.Info($"[RegretPill] PMC snapshot saved on {(transit ? "transit" : "raid start")} ({keys.Count} sections).");
        }
        catch (SettingsException e)
        {
            log.Warning($"[RegretPill] Snapshot not saved. Check BepInEx/config/{Options.Id}.cfg. {e.Message}");
        }
        catch (Exception e)
        {
            log.Error("[RegretPill] Could not save PMC snapshot.", e);
        }
        finally { gate.Release(); }
        return output ?? "";
    }

    // Fika sends this before the host's raid start request. A new match reuses the host's
    // profile id as server id, so records from the previous match are dropped first.
    public string ObserveFikaCreate(FikaCreateRequest request, MongoId sessionId, string? output)
    {
        if (sessionId.IsEmpty) return output ?? "";
        try
        {
            var matchId = ReadId(request.ServerId, sessionId);
            var spectator = request.IsSpectator.ValueKind == JsonValueKind.True;
            lock (fikaLock)
            {
                // Abandoning a reconnect attempt does not carry over to a match this player creates.
                fikaReconnectPending.Remove(sessionId);
                if (fikaMatchPlayers.Remove(matchId, out var previousPlayers))
                {
                    foreach (var member in previousPlayers)
                    {
                        if (!fikaPendingMatch.TryGetValue(member, out var pending) || pending != matchId) continue;
                        fikaPendingMatch.Remove(member);
                        fikaSpectatorPending.Remove(member);
                        fikaReconnectPending.Remove(member);
                    }
                }
                fikaReconnectPending.RemoveWhere(player =>
                    fikaPendingMatch.GetValueOrDefault(player) == matchId);
                fikaStarted.RemoveWhere(entry => entry.Match == matchId);
                fikaPendingMatch[sessionId] = matchId;
                SetSpectator(sessionId, spectator);
            }
        }
        catch (Exception e)
        {
            log.Warning($"[RegretPill] Could not read Fika raid create request. {e.Message}");
        }
        return output ?? "";
    }

    // Fika keeps a player in a match across a disconnect. A repeat addplayer for a match
    // that already captured a snapshot is a reconnect; a repeat before that is a lobby rejoin.
    public string ObserveFikaAddPlayer(FikaAddPlayerRequest request, MongoId sessionId, string? output)
    {
        if (sessionId.IsEmpty) return output ?? "";
        try
        {
            var player = ReadId(request.ProfileId, sessionId);
            var matchId = ReadId(request.ServerId, player);
            var spectator = request.IsSpectator.ValueKind == JsonValueKind.True;
            lock (fikaLock)
            {
                foreach (var (otherMatch, otherPlayers) in fikaMatchPlayers.ToList())
                {
                    if (otherMatch == matchId || !otherPlayers.Remove(player)) continue;
                    if (otherPlayers.Count == 0) fikaMatchPlayers.Remove(otherMatch);
                    fikaStarted.Remove((otherMatch, player));
                }
                if (!fikaMatchPlayers.TryGetValue(matchId, out var players))
                    fikaMatchPlayers[matchId] = players = [];
                if (players.Add(player) || !fikaStarted.Contains((matchId, player)))
                    fikaReconnectPending.Remove(player);
                else
                    fikaReconnectPending.Add(player);
                fikaPendingMatch[player] = matchId;
                SetSpectator(player, spectator);
            }
        }
        catch (Exception e)
        {
            log.Warning($"[RegretPill] Could not read Fika add player request. {e.Message}");
        }
        return output ?? "";
    }

    // Fika removes a player from the match on leave, and ends the whole match when the host
    // leaves (serverId == profileId). Normal exits may send leave around the match end;
    // reconnects and transit do not send leave.
    public string ObserveFikaLeave(FikaAddPlayerRequest request, MongoId sessionId, string? output)
    {
        if (sessionId.IsEmpty) return output ?? "";
        try
        {
            var hasProfile = TryReadId(request.ProfileId, out var profileId);
            var player = hasProfile ? profileId : sessionId;
            if (!TryReadId(request.ServerId, out var matchId))
            {
                // A leave without a room id can only clear the leaving player's own state.
                ClearFikaSession(player);
                return output ?? "";
            }
            lock (fikaLock)
            {
                if (hasProfile && matchId == profileId)
                {
                    fikaMatchPlayers.Remove(matchId);
                    fikaStarted.RemoveWhere(entry => entry.Match == matchId);
                    foreach (var (member, pending) in fikaPendingMatch.ToList())
                    {
                        if (pending != matchId) continue;
                        fikaPendingMatch.Remove(member);
                        fikaSpectatorPending.Remove(member);
                        fikaReconnectPending.Remove(member);
                    }
                }
                else
                {
                    if (fikaMatchPlayers.TryGetValue(matchId, out var players))
                    {
                        players.Remove(player);
                        if (players.Count == 0) fikaMatchPlayers.Remove(matchId);
                    }
                    fikaStarted.Remove((matchId, player));
                    fikaSpectatorPending.Remove(player);
                    fikaReconnectPending.Remove(player);
                    if (fikaPendingMatch.TryGetValue(player, out var pending) && pending == matchId)
                        fikaPendingMatch.Remove(player);
                }
            }
        }
        catch (Exception e)
        {
            log.Warning($"[RegretPill] Could not read Fika leave request. {e.Message}");
        }
        return output ?? "";
    }

    private static bool TryReadId(JsonElement value, out MongoId id)
    {
        id = default;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 24 } text)
            return false;
        try
        {
            id = new MongoId(text);
            return !id.IsEmpty;
        }
        catch (Exception e) when (e is ArgumentException or FormatException) { return false; }
    }

    private static MongoId ReadId(JsonElement value, MongoId fallback) =>
        TryReadId(value, out var id) ? id : fallback;

    private void SetSpectator(MongoId player, bool spectator)
    {
        if (spectator) fikaSpectatorPending.Add(player);
        else fikaSpectatorPending.Remove(player);
    }

    private bool ConsumeFikaSkip(MongoId id, out string reason)
    {
        lock (fikaLock)
        {
            bool spectator = fikaSpectatorPending.Remove(id);
            bool reconnect = fikaReconnectPending.Remove(id);
            reason = spectator ? "spectator" : "reconnect";
            return spectator || reconnect;
        }
    }

    private void MarkFikaStarted(MongoId player)
    {
        lock (fikaLock)
        {
            if (fikaPendingMatch.TryGetValue(player, out var matchId))
                fikaStarted.Add((matchId, player));
        }
    }

    // A finished raid ends the current match membership for this player.
    private void ClearFikaSession(MongoId player)
    {
        lock (fikaLock)
        {
            fikaSpectatorPending.Remove(player);
            fikaReconnectPending.Remove(player);
            fikaPendingMatch.Remove(player);
            fikaStarted.RemoveWhere(entry => entry.Player == player);
            foreach (var (matchId, players) in fikaMatchPlayers.ToList())
            {
                players.Remove(player);
                if (players.Count == 0) fikaMatchPlayers.Remove(matchId);
            }
        }
    }

    // A new client session cannot continue an unfinished start, but a running Fika match
    // can still be rejoined, so match membership and captured-state records stay.
    private void ResetFikaPending(MongoId player)
    {
        lock (fikaLock)
        {
            fikaSpectatorPending.Remove(player);
            fikaReconnectPending.Remove(player);
            fikaPendingMatch.Remove(player);
        }
    }

    // The location's own data tells whether it takes story items before the raid. No location is named here.
    private bool TakesStoryItems(string? location)
    {
        var removed = string.IsNullOrEmpty(location) ? null :
            locations.GetLocation(location)?.Base?.ProfileProgressOptions?.RemoveItemListBeforeRaidStart;
        return removed?.Any(entry => !string.IsNullOrEmpty(entry?.TemplateId)) == true;
    }

    // Only the marker is added; the rest of the stored snapshot stays as it was taken.
    private void MarkEndingRaid(MongoId id)
    {
        var path = Path.Combine(folder, id + ".json");
        // Without a stored snapshot there is nothing to mark and nothing to restore as an ending raid.
        if (!File.Exists(path)) return;
        var shot = json.DeserializeFromFile<Snapshot>(path);
        if (shot == null || shot.EndingRaid) return;
        shot.EndingRaid = true;
        var text = json.Serialize(shot) ?? throw new InvalidDataException();
        _ = json.Deserialize<Snapshot>(text) ?? throw new InvalidDataException();
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, true);
        }
        // The temporary file is of no use once the attempt failed or a crash cut it short.
        finally { RemoveLeftoverTemps(path); }
        log.Info("[RegretPill] PMC snapshot marked as ending raid.");
    }

    private static void RemoveLeftoverTemps(string path)
    {
        try
        {
            foreach (var stale in Directory.EnumerateFiles(Path.GetDirectoryName(path)!,
                       Path.GetFileName(path) + ".*.tmp"))
            {
                try { File.Delete(stale); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Fika replaces SPT's start handler and never sets ProfileActivityService in raid,
    // so track active raids after the start handler chain succeeds for every player side.
    public async ValueTask<string> MarkStarted(MongoId id, string? output)
    {
        if (id.IsEmpty) return output ?? "";
        await gate.WaitAsync();
        try { activeRaids.Add(id); }
        finally { gate.Release(); }
        return output ?? "";
    }

    public async ValueTask<string> End(EndLocalRaidRequestData request, MongoId id, string? output)
    {
        if (id.IsEmpty) return output ?? "";
        await gate.WaitAsync();
        try
        {
            activeRaids.Remove(id);
            // Transit continues the same Fika match on the next map, so room membership,
            // captured-state and pending records stay for reconnects after transit.
            if (request.Results?.Result != ExitStatus.TRANSIT)
                ClearFikaSession(id);
        }
        finally { gate.Release(); }
        return output ?? "";
    }

    public async ValueTask<string> GameStart(MongoId id, string? output)
    {
        if (id.IsEmpty) return output ?? "";
        await gate.WaitAsync();
        try
        {
            // A new client session means any previous raid ended, including crashes,
            // Alt+F4, shutdowns and power loss where SPT never receives a raid end.
            bool stale = activeRaids.Remove(id);
            if (activity.IsInRaid(id))
            {
                activity.SetInRaid(id, false);
                stale = true;
            }
            if (stale) log.Info("[RegretPill] Cleared stale raid state left by an abnormal client exit.");
            // A profile reload sends /client/game/start before the client fetches
            // /client/game/profile/list, so pending restored health must survive here
            // and be re-applied when the profile is fetched.
            // An interrupted capture attempt cannot continue in a new client session,
            // so release its marker and keep the last complete snapshot restorable.
            var pending = Path.Combine(folder, id + ".json") + ".pending";
            if (File.Exists(pending))
            {
                try
                {
                    File.Delete(pending);
                    log.Info($"[RegretPill] Removed leftover interrupted snapshot marker for {id}.");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.Warning($"[RegretPill] Could not remove leftover snapshot marker. {e.Message}");
                }
            }
            // The temporary file of a marking a crash cut short goes the same way.
            RemoveLeftoverTemps(Path.Combine(folder, id + ".json"));
            ResetFikaPending(id);
        }
        finally { gate.Release(); }
        return output ?? "";
    }

    public async ValueTask<string> ProfileList(MongoId id, string? output) =>
        await ReapplyPendingHealth(id, output);

    public async ValueTask<string> ProfileSelect(MongoId id, string? output) =>
        await ReapplyPendingHealth(id, output);

    private async ValueTask<string> ReapplyPendingHealth(MongoId id, string? output)
    {
        if (id.IsEmpty) return output ?? "";
        await gate.WaitAsync();
        try
        {
            if (!pendingHealth.Remove(id, out var pending)) return output ?? "";
            if (pending.Expires <= DateTimeOffset.UtcNow) return output ?? "";
            if (!saves.ProfileExists(id) || saves.IsProfileInvalidOrUnloadable(id)) return output ?? "";
            var profile = saves.GetProfile(id);
            var pmc = profile?.CharacterData?.PmcData;
            if (pmc?.Id is not { } pmcId || pmcId != pending.Pmc) return output ?? "";
            var previous = pmc.Health;
            try
            {
                var restored = CloneHealth(pending.Health);
                restored.UpdateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                pmc.Health = restored;
                await saves.SaveProfileAsync(id);
                log.Info("[RegretPill] Re-applied restored health while the profile was fetched.");
            }
            catch (Exception e)
            {
                pmc.Health = previous;
                log.Warning($"[RegretPill] Could not re-apply restored health after profile reload. {e.Message}");
            }
        }
        catch (Exception e)
        {
            log.Warning($"[RegretPill] Could not re-apply restored health after profile reload. {e.Message}");
        }
        finally { gate.Release(); }
        return output ?? "";
    }

    public async ValueTask<string> SyncSettings(SettingsRequest request, MongoId id)
    {
        if (id.IsEmpty || SessionSettings.TryCreate(request.SaveOnTransit, request.RestoreCompletedQuests,
                request.RestoreEnding, request.Capture) is not { } synced)
            return Reply("config");
        await gate.WaitAsync();
        try
        {
            try { settings.Save(id, synced); }
            catch (Exception e)
            {
                log.Warning($"[RegretPill] Could not save settings for {id}. {e.Message}");
                return Reply("config");
            }
            log.Info($"[RegretPill] Synced settings for {id}.");
            return Reply("ok");
        }
        finally { gate.Release(); }
    }

    public async ValueTask<string> Restore(RestoreRequest request, MongoId id)
    {
        if (!await gate.WaitAsync(0)) return Reply("busy");
        try
        {
            pendingHealth.Remove(id);
            if (!saves.ProfileExists(id) || saves.IsProfileInvalidOrUnloadable(id)) return Reply("profile");
            if (activity.IsInRaid(id) || activeRaids.Contains(id)) return Reply("raid");
            var profile = saves.GetProfile(id);
            if (string.IsNullOrEmpty(request.Pmc) ||
                profile.CharacterData?.PmcData?.Id?.ToString() != request.Pmc) return Reply("profile");
            var path = Path.Combine(folder, id + ".json");
            if (File.Exists(path + ".pending")) return Reply("failed");
            if (!File.Exists(path)) return Reply("missing");

            var shot = json.DeserializeFromFile<Snapshot>(path) ?? throw new InvalidDataException();
            var keys = settings.RestoreKeys(id, request.Keys);
            // Restoring the ending also restores the quests finished after capture, whatever the synced value says.
            var restoreEnding = settings.RestoreEnding(id);
            var restoreCompletedQuests = restoreEnding || settings.RestoreCompletedQuests(id);
            int requested = keys.Count;
            keys.IntersectWith(shot.Saved);
            if (keys.Count == 0) return Reply("empty");
            Func<MongoId, bool>? questTemplateExists = null;
            if (templates.Quests != null) questTemplateExists = templates.Quests.ContainsKey;
            var changes = shot.Plan(profile, keys, templates.Items.ContainsKey, restoreCompletedQuests,
                questTemplateExists,
                id => templates.Items.TryGetValue(id, out var template) ? template : null,
                StoryTemplates.Read(templates, locations), restoreEnding);
            await changes.Commit(async () =>
            {
                ValidatePockets(profile, keys);
                await saves.SaveProfileAsync(id);
            });
            if (shot.Gear?.Mail is { Count: > 0 } mail)
            {
                if (mailer == null)
                {
                    log.Warning("[RegretPill] Could not mail restored Keymaster keys: mail service unavailable.");
                }
                else
                {
                    try
                    {
                        mailer.SendSystemMessage(id, KeymasterCompat.MailMessage, mail.ToList(),
                            KeymasterCompat.MailStorageSeconds);
                        log.Info($"[RegretPill] Mailed {mail.Count} restored Keymaster key(s) to {id}.");
                        try
                        {
                            await saves.SaveProfileAsync(id);
                        }
                        catch (Exception e)
                        {
                            log.Warning($"[RegretPill] Could not save profile {id} after mailing restored Keymaster keys. {e.Message}");
                        }
                    }
                    catch (Exception e)
                    {
                        log.Warning($"[RegretPill] Could not mail {mail.Count} restored Keymaster key(s) to {id}. {e.Message}");
                    }
                }
            }
            if (keys.Contains(Options.Health))
            {
                var pmc = profile.CharacterData?.PmcData;
                if (pmc?.Id is { } pmcId && pmc.Health != null)
                    pendingHealth[id] = new PendingHealth(pmcId, CloneHealth(pmc.Health),
                        DateTimeOffset.UtcNow.AddSeconds(PendingHealthSeconds));
            }
            log.Info($"[RegretPill] Restored {keys.Count} sections from {shot.Created:u}.");
            return Reply(keys.Count < requested ? "partial" : "ok");
        }
        catch (PocketConflictException)
        {
            log.Warning("[RegretPill] Restore cancelled: pockets conflict with completed pocket-reward quests. Enable RestoreCompletedQuests and restore pockets and quests together.");
            return Reply("conflict");
        }
        catch (TemplateConflictException e)
        {
            log.Warning($"[RegretPill] Restore cancelled: restored items do not match current item templates. {e.Message}");
            return Reply("invalid");
        }
        catch (SettingsException e)
        {
            log.Warning($"[RegretPill] Restore cancelled. Check BepInEx/config/{Options.Id}.cfg. {e.Message}");
            return Reply("config");
        }
        catch (Exception e)
        {
            log.Error("[RegretPill] Restore failed.", e);
            return Reply("failed");
        }
        finally { gate.Release(); }
    }

    private BotBaseHealth CloneHealth(BotBaseHealth source) =>
        json.Deserialize<BotBaseHealth>(json.Serialize(source))!;

    // TraderGen derives the pocket item template from the last completed pocket-reward quest.
    private void ValidatePockets(SptProfile profile, HashSet<string> keys)
    {
        if (!keys.Contains(Options.Pockets) && !keys.Contains(Options.Quests)) return;
        if (templates.Quests == null) return;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (questId, quest) in templates.Quests)
        {
            if (quest?.Rewards == null ||
                !quest.Rewards.TryGetValue("Success", out var rewards) || rewards == null) continue;
            foreach (var reward in rewards)
            {
                if (reward?.Type == RewardType.Pockets && !string.IsNullOrEmpty(reward.Target) &&
                    templates.Items.TryGetValue(reward.Target, out var target) &&
                    target?.Name != null &&
                    target.Name.StartsWith("TraderGen Custom Pocket ", StringComparison.Ordinal))
                {
                    map[questId.ToString()] = reward.Target;
                    if (!quest.Id.IsEmpty) map[quest.Id.ToString()] = reward.Target;
                }
            }
        }
        if (map.Count == 0) return;
        string? expected = null;
        foreach (var quest in profile.CharacterData?.PmcData?.Quests ?? [])
        {
            if (quest.Status == QuestStatusEnum.Success &&
                map.TryGetValue(quest.QId.ToString(), out var target))
                expected = target;
        }
        if (expected == null) return;
        var items = profile.CharacterData?.PmcData?.Inventory?.Items;
        if (items == null) return;
        var pockets = items
            .Where(i => string.Equals(i.SlotId, Options.Pockets, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (pockets.Count == 0) return;
        if (pockets.Any(i => !string.Equals(i.Template.ToString(), expected, StringComparison.OrdinalIgnoreCase)))
            throw new PocketConflictException();
    }

    private string Reply(string code) => json.Serialize(new { Code = code })!;
}
