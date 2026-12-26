
using Microsoft.Data.Sqlite;
using SunflowerNotifier.Models;

namespace SunflowerNotifier.Data;

public record NotificationOutboxItem(
    long Id,
    long TelegramUserId,
    string EventKey,
    string FarmId,
    string Category,
    string Name,
    string NodeId,
    int Attempts
);

public class FarmEventRepository
{
    private readonly string _connectionString;

    public FarmEventRepository(IHostEnvironment environment)
    {
        var databasePath = Path.Combine(
            environment.ContentRootPath,
            "sunflower.db");

        _connectionString = $"Data Source={databasePath}";
    }

    private SqliteConnection CreateConnection()
    {
        return new SqliteConnection(_connectionString);
    }

    // =========================================================
    // DATABASE INITIALIZATION
    // =========================================================

    public async Task InitializeAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        var command = connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS FarmEvents (
                EventKey TEXT PRIMARY KEY,
                FarmId TEXT NOT NULL,
                Category TEXT NOT NULL,
                Name TEXT NOT NULL,
                NodeId TEXT NOT NULL,
                ReadyAt TEXT NOT NULL,
                Status TEXT NOT NULL DEFAULT 'Pending'
            );

            CREATE INDEX IF NOT EXISTS IX_FarmEvents_Status_ReadyAt
            ON FarmEvents(Status, ReadyAt);

            CREATE TABLE IF NOT EXISTS UserResourcePreferences (
                TelegramUserId INTEGER NOT NULL,
                Category TEXT NOT NULL,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                PRIMARY KEY (TelegramUserId, Category)
            );
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);

        // Check whether NotificationOutbox already exists
        // and whether it supports multiple Telegram recipients.
        var columns = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        var columnCommand = connection.CreateCommand();
        columnCommand.Transaction = transaction;
        columnCommand.CommandText =
            "PRAGMA table_info(NotificationOutbox);";

        await using (var reader =
            await columnCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                columns.Add(reader.GetString(1));
            }
        }

        if (columns.Count == 0)
        {
            await CreateOutboxTableAsync(
                connection,
                transaction,
                cancellationToken);
        }
        else if (!columns.Contains("TelegramUserId"))
        {
            // Migrate the old single-recipient outbox.
            var migrationCommand = connection.CreateCommand();
            migrationCommand.Transaction = transaction;

            migrationCommand.CommandText = """
                ALTER TABLE NotificationOutbox
                RENAME TO NotificationOutbox_Legacy;
                """;

            await migrationCommand.ExecuteNonQueryAsync(cancellationToken);

            await CreateOutboxTableAsync(
                connection,
                transaction,
                cancellationToken);

            // Distribute old pending notifications to currently
            // registered users who are subscribed to that category.
            migrationCommand = connection.CreateCommand();
            migrationCommand.Transaction = transaction;

            migrationCommand.CommandText = """
                INSERT OR IGNORE INTO NotificationOutbox (
                    EventKey,
                    TelegramUserId,
                    FarmId,
                    Category,
                    Name,
                    NodeId,
                    CreatedAt,
                    Status,
                    Attempts,
                    NextAttemptAt,
                    LastError
                )
                SELECT
                    old.EventKey,
                    u.TelegramUserId,
                    old.FarmId,
                    old.Category,
                    old.Name,
                    old.NodeId,
                    old.CreatedAt,
                    'Pending',
                    old.Attempts,
                    old.NextAttemptAt,
                    old.LastError
                FROM NotificationOutbox_Legacy old
                INNER JOIN TelegramUsers u
                    ON u.FarmId = old.FarmId
                    AND u.IsActive = 1
                LEFT JOIN UserResourcePreferences p
                    ON p.TelegramUserId = u.TelegramUserId
                    AND p.Category = old.Category
                WHERE old.Status IN ('Pending', 'Processing', 'Failed')
                  AND COALESCE(p.IsEnabled, 1) = 1;

                UPDATE FarmEvents
                SET Status = 'Sent'
                WHERE EventKey IN (
                    SELECT EventKey
                    FROM NotificationOutbox_Legacy
                    WHERE Status = 'Delivered'
                );

                DROP TABLE NotificationOutbox_Legacy;
                """;

            await migrationCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var indexCommand = connection.CreateCommand();
        indexCommand.Transaction = transaction;

        indexCommand.CommandText = """
            CREATE INDEX IF NOT EXISTS IX_NotificationOutbox_Status
            ON NotificationOutbox(Status, NextAttemptAt);

            CREATE INDEX IF NOT EXISTS IX_NotificationOutbox_Recipient
            ON NotificationOutbox(TelegramUserId, Status);
            """;

        await indexCommand.ExecuteNonQueryAsync(cancellationToken);

        transaction.Commit();
    }

    private static async Task CreateOutboxTableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS NotificationOutbox (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                EventKey TEXT NOT NULL,
                TelegramUserId INTEGER NOT NULL,
                FarmId TEXT NOT NULL,
                Category TEXT NOT NULL,
                Name TEXT NOT NULL,
                NodeId TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                Status TEXT NOT NULL DEFAULT 'Pending',
                Attempts INTEGER NOT NULL DEFAULT 0,
                NextAttemptAt TEXT,
                LastError TEXT,
                UNIQUE(EventKey, TelegramUserId)
            );
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // =========================================================
    // FARM EVENT RECONCILIATION
    // =========================================================

    public async Task ReconcileAsync(
        string farmId,
        IEnumerable<FarmResource> resources,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        // Get currently pending events for this farm.
        var existingEvents = new Dictionary<string, string>();

        var selectCommand = connection.CreateCommand();
        selectCommand.Transaction = transaction;

        selectCommand.CommandText = """
            SELECT EventKey, ReadyAt
            FROM FarmEvents
            WHERE FarmId = $farmId
              AND Status = 'Pending';
            """;

        selectCommand.Parameters.AddWithValue("$farmId", farmId);

        await using (var reader =
            await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                existingEvents[reader.GetString(0)] =
                    reader.GetString(1);
            }
        }

        var activeKeys = new HashSet<string>();
        var now = DateTimeOffset.UtcNow;

        foreach (var resource in resources)
        {
            activeKeys.Add(resource.EventKey);

            var readyAt = resource.ReadyAt.UtcDateTime.ToString("O");

            if (existingEvents.ContainsKey(resource.EventKey))
            {
                var updateCommand = connection.CreateCommand();
                updateCommand.Transaction = transaction;

                updateCommand.CommandText = """
                    UPDATE FarmEvents
                    SET Category = $category,
                        Name = $name,
                        NodeId = $nodeId,
                        ReadyAt = $readyAt
                    WHERE EventKey = $eventKey
                      AND FarmId = $farmId
                      AND Status = 'Pending';
                    """;

                updateCommand.Parameters.AddWithValue(
                    "$eventKey", resource.EventKey);

                updateCommand.Parameters.AddWithValue(
                    "$farmId", farmId);

                updateCommand.Parameters.AddWithValue(
                    "$category", resource.Category);

                updateCommand.Parameters.AddWithValue(
                    "$name", resource.Name);

                updateCommand.Parameters.AddWithValue(
                    "$nodeId", resource.NodeId);

                updateCommand.Parameters.AddWithValue(
                    "$readyAt", readyAt);

                await updateCommand.ExecuteNonQueryAsync(cancellationToken);
            }
            else if (resource.ReadyAt > now)
            {
                var insertCommand = connection.CreateCommand();
                insertCommand.Transaction = transaction;

                insertCommand.CommandText = """
                    INSERT OR IGNORE INTO FarmEvents (
                        EventKey,
                        FarmId,
                        Category,
                        Name,
                        NodeId,
                        ReadyAt,
                        Status
                    )
                    VALUES (
                        $eventKey,
                        $farmId,
                        $category,
                        $name,
                        $nodeId,
                        $readyAt,
                        'Pending'
                    );
                    """;

                insertCommand.Parameters.AddWithValue(
                    "$eventKey", resource.EventKey);

                insertCommand.Parameters.AddWithValue(
                    "$farmId", farmId);

                insertCommand.Parameters.AddWithValue(
                    "$category", resource.Category);

                insertCommand.Parameters.AddWithValue(
                    "$name", resource.Name);

                insertCommand.Parameters.AddWithValue(
                    "$nodeId", resource.NodeId);

                insertCommand.Parameters.AddWithValue(
                    "$readyAt", readyAt);

                await insertCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        // Cancel pending events that disappeared from the latest snapshot.
        foreach (var existingKey in existingEvents.Keys)
        {
            if (activeKeys.Contains(existingKey))
                continue;

            var cancelCommand = connection.CreateCommand();
            cancelCommand.Transaction = transaction;

            cancelCommand.CommandText = """
                UPDATE FarmEvents
                SET Status = 'Cancelled'
                WHERE EventKey = $eventKey
                  AND FarmId = $farmId
                  AND Status = 'Pending';

                UPDATE NotificationOutbox
                SET Status = 'Cancelled'
                WHERE EventKey = $eventKey
                  AND Status = 'Pending';
                """;

            cancelCommand.Parameters.AddWithValue(
                "$eventKey", existingKey);

            cancelCommand.Parameters.AddWithValue(
                "$farmId", farmId);

            await cancelCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
    }

    // =========================================================
    // DUE EVENTS
    // =========================================================

    public async Task<List<FarmResource>> GetDueEventsAsync(
        CancellationToken cancellationToken = default)
    {
        var resources = new List<FarmResource>();

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            SELECT EventKey, Category, Name, NodeId, ReadyAt
            FROM FarmEvents
            WHERE Status = 'Pending'
              AND ReadyAt <= $now;
            """;

        command.Parameters.AddWithValue(
            "$now",
            DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));

        await using var reader =
            await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            resources.Add(new FarmResource(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4))));
        }

        return resources;
    }

    public async Task MarkAsSentAsync(
        string eventKey,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE FarmEvents
            SET Status = 'Sent'
            WHERE EventKey = $eventKey
              AND Status = 'Pending';
            """;

        command.Parameters.AddWithValue("$eventKey", eventKey);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // =========================================================
    // QUEUE NOTIFICATIONS PER TELEGRAM USER
    // =========================================================

    public async Task<int> QueueDueEventsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");

        // Create one outbox record for every eligible recipient.
        var insertCommand = connection.CreateCommand();
        insertCommand.Transaction = transaction;

        insertCommand.CommandText = """
            INSERT OR IGNORE INTO NotificationOutbox (
                EventKey,
                TelegramUserId,
                FarmId,
                Category,
                Name,
                NodeId,
                CreatedAt,
                Status
            )
            SELECT
                f.EventKey,
                u.TelegramUserId,
                f.FarmId,
                f.Category,
                f.Name,
                f.NodeId,
                $now,
                'Pending'
            FROM FarmEvents f
            INNER JOIN TelegramUsers u
                ON u.FarmId = f.FarmId
                AND u.IsActive = 1
            LEFT JOIN UserResourcePreferences p
                ON p.TelegramUserId = u.TelegramUserId
                AND p.Category = f.Category
            WHERE f.Status = 'Pending'
              AND f.ReadyAt <= $now
              AND COALESCE(p.IsEnabled, 1) = 1;
            """;

        insertCommand.Parameters.AddWithValue("$now", now);

        await insertCommand.ExecuteNonQueryAsync(cancellationToken);

        var countCommand = connection.CreateCommand();
        countCommand.Transaction = transaction;
        countCommand.CommandText = "SELECT changes();";

        var inserted = Convert.ToInt32(
            await countCommand.ExecuteScalarAsync(cancellationToken));

        // Update each event's status after checking its recipients.
        var updateCommand = connection.CreateCommand();
        updateCommand.Transaction = transaction;

        updateCommand.CommandText = """
            UPDATE FarmEvents
            SET Status = CASE
                WHEN EXISTS (
                    SELECT 1
                    FROM NotificationOutbox o
                    WHERE o.EventKey = FarmEvents.EventKey
                      AND o.Status IN ('Pending', 'Processing', 'Failed')
                )
                THEN 'Queued'

                WHEN EXISTS (
                    SELECT 1
                    FROM NotificationOutbox o
                    WHERE o.EventKey = FarmEvents.EventKey
                      AND o.Status = 'Delivered'
                )
                THEN 'Sent'

                ELSE 'NoSubscribers'
            END
            WHERE Status = 'Pending'
              AND ReadyAt <= $now;
            """;

        updateCommand.Parameters.AddWithValue("$now", now);

        await updateCommand.ExecuteNonQueryAsync(cancellationToken);

        transaction.Commit();

        return inserted;
    }

    // =========================================================
    // CLAIM NEXT NOTIFICATION FOR DELIVERY
    // =========================================================

    public async Task<NotificationOutboxItem?> TryGetNextOutboxItemAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        // Do not send old notifications to users who have changed farms
        // or are no longer active.
        var cleanupCommand = connection.CreateCommand();
        cleanupCommand.Transaction = transaction;

        cleanupCommand.CommandText = """
            UPDATE NotificationOutbox
            SET Status = 'Cancelled',
                LastError = 'User is no longer assigned to this farm'
            WHERE Status = 'Pending'
              AND NOT EXISTS (
                  SELECT 1
                  FROM TelegramUsers u
                  WHERE u.TelegramUserId =
                        NotificationOutbox.TelegramUserId
                    AND u.FarmId = NotificationOutbox.FarmId
                    AND u.IsActive = 1
              );
            """;

        await cleanupCommand.ExecuteNonQueryAsync(cancellationToken);

        // Select the oldest notification that is ready for delivery.
        var selectCommand = connection.CreateCommand();
        selectCommand.Transaction = transaction;

        selectCommand.CommandText = """
            SELECT
                o.Id,
                o.TelegramUserId,
                o.EventKey,
                o.FarmId,
                o.Category,
                o.Name,
                o.NodeId,
                o.Attempts
            FROM NotificationOutbox o
            INNER JOIN TelegramUsers u
                ON u.TelegramUserId = o.TelegramUserId
                AND u.FarmId = o.FarmId
                AND u.IsActive = 1
            WHERE o.Status = 'Pending'
              AND (
                  o.NextAttemptAt IS NULL
                  OR o.NextAttemptAt <= $now
              )
            ORDER BY o.CreatedAt, o.Id
            LIMIT 1;
            """;

        selectCommand.Parameters.AddWithValue(
            "$now",
            DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));

        NotificationOutboxItem? item = null;

        await using (var reader =
            await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                item = new NotificationOutboxItem(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetInt32(7));
            }
        }

        if (item != null)
        {
            // Claim the notification so another dispatcher cannot
            // pick up the same pending record.
            var claimCommand = connection.CreateCommand();
            claimCommand.Transaction = transaction;

            claimCommand.CommandText = """
                UPDATE NotificationOutbox
                SET Status = 'Processing'
                WHERE Id = $id
                  AND Status = 'Pending';
                """;

            claimCommand.Parameters.AddWithValue("$id", item.Id);

            var claimed = await claimCommand.ExecuteNonQueryAsync(
                cancellationToken);

            if (claimed == 0)
                item = null;
        }

        transaction.Commit();

        return item;
    }

    // =========================================================
    // SUCCESSFUL DELIVERY
    // =========================================================

    public async Task MarkOutboxDeliveredAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        var outboxCommand = connection.CreateCommand();
        outboxCommand.Transaction = transaction;

        outboxCommand.CommandText = """
            UPDATE NotificationOutbox
            SET Status = 'Delivered',
                LastError = NULL,
                NextAttemptAt = NULL
            WHERE Id = $id
              AND Status = 'Processing';
            """;

        outboxCommand.Parameters.AddWithValue("$id", id);

        await outboxCommand.ExecuteNonQueryAsync(cancellationToken);

        // Mark the farm event Sent only when no recipient is still
        // waiting for delivery or retry.
        var eventCommand = connection.CreateCommand();
        eventCommand.Transaction = transaction;

        eventCommand.CommandText = """
            UPDATE FarmEvents
            SET Status = CASE
                WHEN EXISTS (
                    SELECT 1
                    FROM NotificationOutbox o
                    WHERE o.EventKey = FarmEvents.EventKey
                      AND o.Status = 'Delivered'
                )
                THEN 'Sent'
                ELSE 'Cancelled'
            END
            WHERE EventKey = (
                SELECT EventKey
                FROM NotificationOutbox
                WHERE Id = $id
            )
            AND Status = 'Queued'
            AND NOT EXISTS (
                SELECT 1
                FROM NotificationOutbox o
                WHERE o.EventKey = FarmEvents.EventKey
                  AND o.Status IN ('Pending', 'Processing', 'Failed')
            );
            """;

        eventCommand.Parameters.AddWithValue("$id", id);

        await eventCommand.ExecuteNonQueryAsync(cancellationToken);

        transaction.Commit();
    }

    // =========================================================
    // FAILED DELIVERY AND RETRIES
    // =========================================================

    public async Task RecordOutboxFailureAsync(
        long id,
        int attempts,
        string error,
        CancellationToken cancellationToken = default)
    {
        attempts = Math.Max(1, attempts);

        var delayMinutes = Math.Min(
            Math.Pow(2, attempts),
            60);

        var nextAttempt = DateTimeOffset.UtcNow
            .AddMinutes(delayMinutes)
            .UtcDateTime
            .ToString("O");

        if (error.Length > 2000)
            error = error[..2000];

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE NotificationOutbox
            SET Status = 'Pending',
                Attempts = $attempts,
                NextAttemptAt = $nextAttempt,
                LastError = $error
            WHERE Id = $id
              AND Status = 'Processing';
            """;

        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$attempts", attempts);
        command.Parameters.AddWithValue("$nextAttempt", nextAttempt);
        command.Parameters.AddWithValue("$error", error);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
