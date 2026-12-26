namespace SunflowerNotifier.Models;

public record FarmResource(
    string EventKey,
    string Category,
    string Name,
    string NodeId,
    DateTimeOffset ReadyAt
);

public record FarmSnapshot(
    string UpdatedAt,
    System.Text.Json.JsonElement Farm
);