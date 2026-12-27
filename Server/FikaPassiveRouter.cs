using System.Text.Json;
using System.Text.Json.Serialization;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;

namespace RegretPill;

// Fika 3.0.0 request fields needed to recognize spectator joins and reconnects.
// Values stay raw JSON so a changed field type cannot throw during deserialization.
public sealed class FikaCreateRequest : IRequestData
{
    [JsonPropertyName("serverId")]
    public JsonElement ServerId { get; set; }

    [JsonPropertyName("isSpectator")]
    public JsonElement IsSpectator { get; set; }
}

public sealed class FikaAddPlayerRequest : IRequestData
{
    [JsonPropertyName("serverId")]
    public JsonElement ServerId { get; set; }

    [JsonPropertyName("profileId")]
    public JsonElement ProfileId { get; set; }

    [JsonPropertyName("isSpectator")]
    public JsonElement IsSpectator { get; set; }
}

// Observes Fika's match requests and returns the incoming output unchanged.
// Fika Server 3.0.0 registers its handlers at the default int.MaxValue priority,
// so this router runs before them without replacing their handling.
[Injectable(TypePriority = 400020)]
public sealed class FikaPassiveRouter(JsonUtil json, RaidService service) : StaticRouter(json,
[
    new RouteAction("/fika/raid/create",
        (_, info, id, output, _) => ValueTask.FromResult<object>(
            info is FikaCreateRequest request ? service.ObserveFikaCreate(request, id, output) : output ?? ""),
        typeof(FikaCreateRequest)),
    new RouteAction("/fika/update/addplayer",
        (_, info, id, output, _) => ValueTask.FromResult<object>(
            info is FikaAddPlayerRequest request ? service.ObserveFikaAddPlayer(request, id, output) : output ?? ""),
        typeof(FikaAddPlayerRequest)),
    new RouteAction("/fika/raid/leave",
        (_, info, id, output, _) => ValueTask.FromResult<object>(
            info is FikaAddPlayerRequest request ? service.ObserveFikaLeave(request, id, output) : output ?? ""),
        typeof(FikaAddPlayerRequest))
]);
