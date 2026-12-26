
using Microsoft.Data.Sqlite;

namespace SunflowerNotifier.Data;

public class ResourcePreferenceRepository
{
    private readonly string _connectionString;

    public static readonly string[] Categories =
    [
        "Crop",
        "Tree",
        "Stone",
        "Iron",
        "Gold",
        "Crimstone",
        "Sunstone",
        "Oil",
        "Fruit",
        "Cooking"
    ];

    public ResourcePreferenceRepository(IHostEnvironment environment)
    {
        var databasePath = Path.Combine(
            environment.ContentRootPath,
            "sunflower.db");

        _connectionString = $"Data Source={databasePath}";
    }

    private SqliteConnection CreateConnection()
        => new(_connectionString);

    public async Task InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS UserResourcePreferences (
                TelegramUserId INTEGER NOT NULL,
                Category TEXT NOT NULL,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (TelegramUserId, Category)
            );
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> IsCategoryEnabledAsync(
        long telegramUserId,
        string category)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT IsEnabled
            FROM UserResourcePreferences
            WHERE TelegramUserId = $userId
            AND Category = $category;
            """;

        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$category", category);

        var result = await command.ExecuteScalarAsync();

        // No saved preference means enabled by default.
        return result is null || Convert.ToInt32(result) == 1;
    }

    public async Task SetCategoryEnabledAsync(
        long telegramUserId,
        string category,
        bool enabled)
    {
        if (!Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Unknown resource category.");

        // Store the canonical category spelling.
        category = Categories.First(
            c => c.Equals(category, StringComparison.OrdinalIgnoreCase));

        await using var connection = CreateConnection();
        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO UserResourcePreferences
                (TelegramUserId, Category, IsEnabled)
            VALUES
                ($userId, $category, $enabled)
            ON CONFLICT(TelegramUserId, Category)
            DO UPDATE SET IsEnabled = excluded.IsEnabled;
            """;

        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);

        await command.ExecuteNonQueryAsync();
    }

    public async Task SetAllEnabledAsync(
        long telegramUserId,
        bool enabled)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();

        using var transaction = connection.BeginTransaction();

        foreach (var category in Categories)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText = """
                INSERT INTO UserResourcePreferences
                    (TelegramUserId, Category, IsEnabled)
                VALUES
                    ($userId, $category, $enabled)
                ON CONFLICT(TelegramUserId, Category)
                DO UPDATE SET IsEnabled = excluded.IsEnabled;
                """;

            command.Parameters.AddWithValue("$userId", telegramUserId);
            command.Parameters.AddWithValue("$category", category);
            command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);

            await command.ExecuteNonQueryAsync();
        }

        transaction.Commit();
    }

    public async Task<Dictionary<string, bool>> GetPreferencesAsync(
        long telegramUserId)
    {
        var preferences = Categories.ToDictionary(
            category => category,
            _ => true);

        await using var connection = CreateConnection();
        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Category, IsEnabled
            FROM UserResourcePreferences
            WHERE TelegramUserId = $userId;
            """;

        command.Parameters.AddWithValue("$userId", telegramUserId);

        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            preferences[reader.GetString(0)] =
                reader.GetInt32(1) == 1;
        }

        return preferences;
    }
}
