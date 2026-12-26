
using Microsoft.Data.Sqlite;

namespace SunflowerNotifier.Data;

public record TelegramUser(
    long TelegramUserId,
    string? FarmId,
    DateTimeOffset? RegisteredAt,
    bool IsAwaitingFarmId,
    bool PendingFarmChange,
    bool IsActive
);

public class TelegramUserRepository
{
    private readonly string _connectionString;

    public TelegramUserRepository(IHostEnvironment environment)
    {
        var databasePath = Path.Combine(
            environment.ContentRootPath,
            "sunflower.db"
        );

        _connectionString = $"Data Source={databasePath}";
    }

    public async Task InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            new SqliteConnection(_connectionString);

        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS TelegramUsers (
                TelegramUserId INTEGER PRIMARY KEY,
                FarmId TEXT NULL,
                RegisteredAt TEXT NULL,
                IsAwaitingFarmId INTEGER NOT NULL DEFAULT 0,
                PendingFarmChange INTEGER NOT NULL DEFAULT 0,
                IsActive INTEGER NOT NULL DEFAULT 1
            );
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<TelegramUser?> GetUserAsync(
        long telegramUserId,
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            new SqliteConnection(_connectionString);

        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT TelegramUserId, FarmId, RegisteredAt,
                   IsAwaitingFarmId, PendingFarmChange, IsActive
            FROM TelegramUsers
            WHERE TelegramUserId = $userId;
            """;

        command.Parameters.AddWithValue("$userId", telegramUserId);

        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new TelegramUser(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2)
                ? null
                : DateTimeOffset.Parse(reader.GetString(2)),
            reader.GetInt64(3) == 1,
            reader.GetInt64(4) == 1,
            reader.GetInt64(5) == 1
        );
    }

    public async Task SetAwaitingFarmIdAsync(
        long telegramUserId,
        bool isFarmChange = false,
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            new SqliteConnection(_connectionString);

        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO TelegramUsers (
                TelegramUserId,
                IsAwaitingFarmId,
                PendingFarmChange
            )
            VALUES ($userId, 1, $pendingChange)

            ON CONFLICT(TelegramUserId)
            DO UPDATE SET
                IsAwaitingFarmId = 1,
                PendingFarmChange = $pendingChange,
                IsActive = 1;
            """;

        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue(
            "$pendingChange",
            isFarmChange ? 1 : 0
        );

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveFarmAsync(
        long telegramUserId,
        string farmId,
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            new SqliteConnection(_connectionString);

        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO TelegramUsers (
                TelegramUserId,
                FarmId,
                RegisteredAt,
                IsAwaitingFarmId,
                PendingFarmChange,
                IsActive
            )
            VALUES (
                $userId,
                $farmId,
                $registeredAt,
                0,
                0,
                1
            )

            ON CONFLICT(TelegramUserId)
            DO UPDATE SET
                FarmId = $farmId,
                RegisteredAt = $registeredAt,
                IsAwaitingFarmId = 0,
                PendingFarmChange = 0,
                IsActive = 1;
            """;

        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$farmId", farmId);
        command.Parameters.AddWithValue(
            "$registeredAt",
            DateTimeOffset.UtcNow.ToString("O")
        );

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<List<TelegramUser>> GetActiveFarmAssignmentsAsync(
        CancellationToken cancellationToken = default)
    {
        var users = new List<TelegramUser>();

        await using var connection =
            new SqliteConnection(_connectionString);

        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT TelegramUserId, FarmId, RegisteredAt,
                   IsAwaitingFarmId, PendingFarmChange, IsActive
            FROM TelegramUsers
            WHERE IsActive = 1
              AND FarmId IS NOT NULL;
            """;

        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(new TelegramUser(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(2)),
                reader.GetInt64(3) == 1,
                reader.GetInt64(4) == 1,
                reader.GetInt64(5) == 1
            ));
        }

        return users;
    }
}
