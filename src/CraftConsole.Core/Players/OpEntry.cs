using System.Text.Json.Serialization;

namespace CraftConsole.Core.Players;

/// <summary>An entry in the server's ops.json.</summary>
public record OpEntry(
    [property: JsonPropertyName("uuid")] string Uuid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("level")] int Level,
    [property: JsonPropertyName("bypassesPlayerLimit")] bool BypassesPlayerLimit);
