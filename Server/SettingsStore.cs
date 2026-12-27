using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Utils;

namespace RegretPill;

internal sealed class SettingsException(string message) : Exception(message);

internal sealed class SessionSettings
{
    public required bool SaveOnTransit { get; init; }
    public required bool RestoreCompletedQuests { get; init; }
    public required bool RestoreEnding { get; init; }
    public required Dictionary<string, bool> Capture { get; init; }

    public static SessionSettings? TryCreate(bool? saveOnTransit, bool? restoreCompletedQuests,
        bool? restoreEnding, Dictionary<string, bool>? capture)
    {
        if (saveOnTransit is not { } save || restoreCompletedQuests is not { } restoreCompleted ||
            capture == null || capture.Count != Options.All.Count ||
            capture.Keys.Any(k => !Options.All.Contains(k))) return null;
        return new SessionSettings
        {
            SaveOnTransit = save,
            RestoreCompletedQuests = restoreCompleted,
            // Settings stored or sent without the switch have it off.
            RestoreEnding = restoreEnding ?? false,
            Capture = new Dictionary<string, bool>(capture)
        };
    }

    public HashSet<string> EnabledKeys() => Capture.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet();
}

// Fika clients share one SPT server, so each session keeps its own synced settings.
// Sessions without synced settings fall back to the local BepInEx config file.
internal sealed class SettingsStore(JsonUtil json, string folder, string configPath, ISptLogger<RaidService> log)
{
    private enum CacheState { Absent, Valid, Invalid }

    private sealed record CacheEntry(CacheState State, SessionSettings? Settings);

    private readonly Dictionary<MongoId, CacheEntry> cache = [];

    private sealed class SettingsFile
    {
        public bool? SaveOnTransit { get; set; }
        public bool? RestoreCompletedQuests { get; set; }
        public bool? RestoreEnding { get; set; }
        public Dictionary<string, bool>? Capture { get; set; }
    }

    public bool SaveOnTransit(MongoId id) =>
        Find(id)?.SaveOnTransit ?? ReadFlags(configPath, "General").GetValueOrDefault(Options.SaveOnTransit);

    public bool RestoreCompletedQuests(MongoId id) =>
        Find(id)?.RestoreCompletedQuests ??
        ReadFlags(configPath, "General").GetValueOrDefault(Options.RestoreCompletedQuests);

    public bool RestoreEnding(MongoId id) =>
        Find(id)?.RestoreEnding ?? ReadFlags(configPath, "General").GetValueOrDefault(Options.RestoreEnding);

    public HashSet<string> Capture(MongoId id) =>
        Find(id)?.EnabledKeys() ?? ReadSettings(configPath, "Capture");

    public HashSet<string> RestoreKeys(MongoId id, string[]? requested)
    {
        if (Find(id) is { } settings)
        {
            var selected = settings.EnabledKeys();
            selected.IntersectWith(requested ?? []);
            return selected;
        }
        var keys = ReadSettings(configPath, "Capture");
        keys.IntersectWith(ReadSettings(configPath, "Restore"));
        keys.IntersectWith(requested ?? []);
        return keys;
    }

    public void Save(MongoId id, SessionSettings settings)
    {
        var path = Path.Combine(folder, "settings", id + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(json.Serialize(new
                {
                    settings.SaveOnTransit,
                    settings.RestoreCompletedQuests,
                    settings.RestoreEnding,
                    settings.Capture
                }));
                writer.Flush();
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            foreach (var stale in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, id + ".json.*.tmp"))
            {
                try { File.Delete(stale); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        cache[id] = new CacheEntry(CacheState.Valid, settings);
    }

    private SessionSettings? Find(MongoId id)
    {
        if (cache.TryGetValue(id, out var cached))
        {
            if (cached.State == CacheState.Invalid) throw new SettingsException("Invalid synced settings.");
            return cached.Settings;
        }
        var path = Path.Combine(folder, "settings", id + ".json");
        if (!File.Exists(path))
        {
            cache[id] = new CacheEntry(CacheState.Absent, null);
            return null;
        }
        try
        {
            var file = json.Deserialize<SettingsFile>(File.ReadAllText(path));
            var settings = SessionSettings.TryCreate(file?.SaveOnTransit, file?.RestoreCompletedQuests,
                file?.RestoreEnding, file?.Capture);
            if (settings != null)
            {
                cache[id] = new CacheEntry(CacheState.Valid, settings);
                return settings;
            }
            Fail(id, "Settings are incomplete or invalid.");
        }
        catch (Exception e)
        {
            Fail(id, e.Message);
        }
        throw new SettingsException("Invalid synced settings.");
    }

    private void Fail(MongoId id, string reason)
    {
        cache[id] = new CacheEntry(CacheState.Invalid, null);
        log.Warning($"[RegretPill] Invalid synced settings for {id}. {reason}");
    }

    // The local client and server share the same installation. Read the config
    // on demand so the next raid respects F12 changes without a server restart.
    private static Dictionary<string, bool> ReadFlags(string path, string section)
    {
        Dictionary<string, bool> values = [];
        bool inside = false;
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SettingsException("Cannot read the file. Start the matching client plugin first.");
        }
        foreach (string line in lines)
        {
            string text = line.Trim();
            if (text.StartsWith('[')) inside = text == "[" + section + "]";
            if (!inside || text.StartsWith('#')) continue;
            int at = text.IndexOf('=');
            if (at < 1) continue;
            string key = text[..at].Trim();
            if (section == "General"
                    ? key == Options.SaveOnTransit || key == Options.RestoreCompletedQuests ||
                        key == Options.RestoreEnding
                    : Options.All.Contains(key))
            {
                if (!bool.TryParse(text[(at + 1)..].Trim(), out var value) || !values.TryAdd(key, value))
                    throw new SettingsException($"Invalid or repeated entry [{section}] {key}.");
            }
        }
        return values;
    }

    private static HashSet<string> ReadSettings(string path, string section)
    {
        var values = ReadFlags(path, section);
        if (values.Count != Options.All.Count) throw new SettingsException($"Incomplete [{section}] section.");
        return values.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet();
    }
}
