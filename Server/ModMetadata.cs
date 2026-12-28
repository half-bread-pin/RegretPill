using SPTarkov.Server.Core.Models.Spt.Mod;

namespace RegretPill;

public sealed record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = Options.Id;
    public string Name { get; init; } = "RegretPill";
    public string Author { get; init; } = "halfbreadpin";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("1.0.1");
    public SemanticVersioning.Range SptVersion { get; init; } = new(">=5.0.0 <=5.0.1");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
}
