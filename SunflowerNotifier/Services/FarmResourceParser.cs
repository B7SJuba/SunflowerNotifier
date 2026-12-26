using System.Text.Json;
using SunflowerNotifier.Models;

namespace SunflowerNotifier.Services;

public class FarmResourceParser
{
    public List<FarmResource> Parse(JsonElement farm)
    {
        var resources = new List<FarmResource>();

        // Crops
        AddNodes(
            farm, "crops", "crop", "Crop",
            "cycleStartedAt", "plantedAt", resources);

        // Trees
        AddNodes(
            farm, "trees", "wood", "Tree",
            "choppedAt", "choppedAt", resources);

        // Mining resources
        AddNodes(
            farm, "stones", "stone", "Stone",
            "cycleStartedAt", "minedAt", resources);

        AddNodes(
            farm, "iron", "stone", "Iron",
            "cycleStartedAt", "minedAt", resources);

        AddNodes(
            farm, "gold", "stone", "Gold",
            "cycleStartedAt", "minedAt", resources);

        AddNodes(
            farm, "crimstones", "stone", "Crimstone",
            "cycleStartedAt", "minedAt", resources);

        AddNodes(
            farm, "sunstones", "stone", "Sunstone",
            "cycleStartedAt", "minedAt", resources);

        // Oil
        AddNodes(
            farm, "oilReserves", "oil", "Oil",
            "drilledAt", "drilledAt", resources);

        // Fruit patches
        AddFruitPatches(farm, resources);

        // Cooking and other crafting queues
        AddCraftingQueues(farm, resources);

        return resources;
    }

    private static void AddNodes(
        JsonElement farm,
        string collectionName,
        string dataProperty,
        string category,
        string primaryStartField,
        string fallbackStartField,
        List<FarmResource> resources)
    {
        if (!farm.TryGetProperty(collectionName, out var collection) ||
            collection.ValueKind != JsonValueKind.Object)
            return;

        foreach (var node in collection.EnumerateObject())
        {
            var value = node.Value;

            if (IsRemoved(value))
                continue;

            if (!value.TryGetProperty(dataProperty, out var data))
                continue;

            var start = ReadTimestamp(data, primaryStartField)
                        ?? ReadTimestamp(data, fallbackStartField);

            var duration = ReadLong(data, "baseDurationMs");

            // Unknown or zero durations are deliberately ignored.
            if (start is null || duration is null || duration <= 0)
                continue;

            AddResource(
                resources,
                category,
                category,
                node.Name,
                start.Value,
                duration.Value);
        }
    }

    private static void AddFruitPatches(
        JsonElement farm,
        List<FarmResource> resources)
    {
        if (!farm.TryGetProperty("fruitPatches", out var patches) ||
            patches.ValueKind != JsonValueKind.Object)
            return;

        foreach (var patch in patches.EnumerateObject())
        {
            var value = patch.Value;

            if (!value.TryGetProperty("fruit", out var fruit))
                continue;

            var name = ReadString(fruit, "name") ?? "Fruit";

            var start = ReadTimestamp(fruit, "harvestedAt")
                        ?? ReadTimestamp(fruit, "plantedAt");

            var duration = ReadLong(fruit, "baseDurationMs");

            if (start is null || duration is null || duration <= 0)
                continue;

            AddResource(
                resources,
                "Fruit",
                name,
                patch.Name,
                start.Value,
                duration.Value);
        }
    }

    private static void AddCraftingQueues(
        JsonElement element,
        List<FarmResource> resources)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("crafting") &&
                    property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        var name = ReadString(item, "name");
                        var id = ReadString(item, "id");
                        var readyAt = ReadTimestamp(item, "readyAt");

                        if (name is null || id is null || readyAt is null)
                            continue;

                        resources.Add(new FarmResource(
                            $"Crafting:{id}:{readyAt.Value.ToUnixTimeMilliseconds()}",
                            "Cooking",
                            name,
                            id,
                            readyAt.Value));
                    }
                }
                else
                {
                    AddCraftingQueues(property.Value, resources);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                AddCraftingQueues(item, resources);
        }
    }

    private static void AddResource(
        List<FarmResource> resources,
        string category,
        string name,
        string nodeId,
        DateTimeOffset start,
        long durationMs)
    {
        var readyAt = start.AddMilliseconds(durationMs);

        resources.Add(new FarmResource(
            $"{category}:{nodeId}:{start.ToUnixTimeMilliseconds()}",
            category,
            name,
            nodeId,
            readyAt));
    }

    private static bool IsRemoved(JsonElement node)
    {
        if (!node.TryGetProperty("removedAt", out var removed))
            return false;

        return removed.ValueKind != JsonValueKind.Null &&
               removed.ValueKind != JsonValueKind.Undefined &&
               ReadLongValue(removed) is > 0;
    }

    private static DateTimeOffset? ReadTimestamp(
        JsonElement element,
        string propertyName)
    {
        var value = ReadLong(element, propertyName);

        if (value is null || value <= 0)
            return null;

        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(value.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static long? ReadLong(
        JsonElement element,
        string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value)
            ? ReadLongValue(value)
            : null;
    }

    private static long? ReadLongValue(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var number))
            return number;

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), out number))
            return number;

        return null;
    }

    private static string? ReadString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return null;

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}