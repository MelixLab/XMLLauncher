using System.Text.Json.Serialization;

namespace LinxLauncher.Services;

[JsonSerializable(typeof(WardrobeBook))]
internal sealed partial class WardrobeJsonContext : JsonSerializerContext { }

public sealed record WardrobeLook(string Texture, string Model, int Height, string Name, bool Favorite = false)
{
    [JsonIgnore] public string Id => Texture + "." + Model;
}

internal sealed class WardrobeBook
{
    [JsonRequired] public int Schema { get; set; } = 1;
    [JsonRequired] public Dictionary<string, WardrobeLook> Looks { get; set; } = new();
    [JsonRequired] public Dictionary<string, string> Display { get; set; } = new();
    [JsonRequired] public Dictionary<string, string> Migrated { get; set; } = new();
    [JsonRequired] public Dictionary<string, WardrobeWrite> InstanceWrites { get; set; } = new();
    public Dictionary<string, WardrobeConfirmation> ConfirmedProfiles { get; set; } = new();
    [JsonRequired] public Dictionary<string, string> PendingProfiles { get; set; } = new();
}

internal sealed record WardrobeWrite(Guid InstanceId, Guid RootId, string PhysicalKey, string Relative,
    string AccountId, string Uuid, string? Before, string After, string LookId);

internal sealed record WardrobeConfirmation(string LookId, DateTimeOffset ConfirmedAt);
