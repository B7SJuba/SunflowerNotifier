
using Microsoft.Data.Sqlite;
using SunflowerNotifier.Models;

namespace SunflowerNotifier.Data;

public record NotificationOutboxEntry(
    long Id,
    string EventKey,
    string Name,
    string NodeId,
    int Attempts
);

public record NotificationOutboxGroup(
    long TelegramUserId,
    string FarmId,
    string Category,
    List<NotificationOutboxEntry> Items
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
    // 1. DATABASE INITIALIZATION AND MIGRATION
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

        // Check the existing NotificationOutbox schema.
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
            // Migrate the previous single-recipient outbox.
            var renameCommand = connection.CreateCommand();
            renameCommand.Transaction = transaction;

            renameCommand.CommandText = """
                ALTER TABLE NotificationOutbox
                RENAME TO NotificationOutbox_Legacy;
                """;

            await renameCommand.ExecuteNonQueryAsync(cancellationToken);

            await CreateOutboxTableAsync(
                connection,
                transaction,
                cancellationToken);

            // Recreate pending notifications for active users
            // assigned to the corresponding farms.
            var migrationCommand = connection.CreateCommand();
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

        // Recover notifications that were being processed when
        // the application was previously stopped.
        var recoveryCommand = connection.CreateCommand();
        recoveryCommand.Transaction = transaction;

        recoveryCommand.CommandText = """
            UPDATE NotificationOutbox
            SET Status = 'Pending'
            WHERE Status = 'Processing';
            """;

        await recoveryCommand.ExecuteNonQueryAsync(cancellationToken);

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
    // 2. FARM EVENT RECONCILIATION
    // =========================================================

    public async Task ReconcileAsync(
        string farmId,
        IEnumerable<FarmResource> resources,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        // Retrieve all currently pending events for this farm.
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
                // Update an existing pending event.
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
                // Insert a new future event.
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

        // Cancel pending events that disappeared from the snapshot.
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
    // 3. GET DUE EVENTS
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

    // Retained for compatibility with the earlier implementation.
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
    // 4. QUEUE DUE EVENTS PER TELEGRAM USER
    // =========================================================

    public async Task<int> QueueDueEventsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        // One timestamp identifies this queue batch.
        // All events queued in this operation share the same timestamp.
        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");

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

        var inserted = await insertCommand.ExecuteNonQueryAsync(
            cancellationToken);

        // Move events out of Pending after processing their recipients.
        var updateCommand = connection.CreateCommand();
        updateCommand.Transaction = transaction;

        updateCommand.CommandText = """
            UPDATE FarmEvents
            SET Status = CASE
                WHEN EXISTS (
                    SELECT 1
                    FROM NotificationOutbox o
                    WHERE o.EventKey = FarmEvents.EventKey
                      AND o.Status IN (
                          'Pending',
                          'Processing',
                          'Failed'
                      )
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
    // 5. GET AND CLAIM NEXT NOTIFICATION GROUP
    // =========================================================

    public async Task<NotificationOutboxGroup?> TryGetNextOutboxGroupAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");

        // Cancel pending messages for users who changed farms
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

        // Find the oldest eligible notification group.
        var selectCommand = connection.CreateCommand();
        selectCommand.Transaction = transaction;

        selectCommand.CommandText = """
            SELECT
                o.TelegramUserId,
                o.FarmId,
                o.Category,
                o.CreatedAt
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

        selectCommand.Parameters.AddWithValue("$now", now);

        long telegramUserId;
        string farmId;
        string category;
        string createdAt;

        await using (var reader =
            await selectCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                transaction.Commit();
                return null;
            }

            telegramUserId = reader.GetInt64(0);
            farmId = reader.GetString(1);
            category = reader.GetString(2);
            createdAt = reader.GetString(3);
        }

        // Retrieve every notification belonging to this exact group.
        var items = new List<NotificationOutboxEntry>();

        var groupCommand = connection.CreateCommand();
        groupCommand.Transaction = transaction;

        groupCommand.CommandText = """
            SELECT
                Id,
                EventKey,
                Name,
                NodeId,
                Attempts
            FROM NotificationOutbox
            WHERE TelegramUserId = $userId
              AND FarmId = $farmId
              AND Category = $category
              AND CreatedAt = $createdAt
              AND Status = 'Pending'
              AND (
                  NextAttemptAt IS NULL
                  OR NextAttemptAt <= $now
              )
            ORDER BY Name, Id;
            """;

        groupCommand.Parameters.AddWithValue("$userId", telegramUserId);
        groupCommand.Parameters.AddWithValue("$farmId", farmId);
        groupCommand.Parameters.AddWithValue("$category", category);
        groupCommand.Parameters.AddWithValue("$createdAt", createdAt);
        groupCommand.Parameters.AddWithValue("$now", now);

        await using (var reader =
            await groupCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new NotificationOutboxEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4)));
            }
        }

        // Claim all items in this group.
        foreach (var item in items)
        {
            var claimCommand = connection.CreateCommand();
            claimCommand.Transaction = transaction;

            claimCommand.CommandText = """
                UPDATE NotificationOutbox
                SET Status = 'Processing'
                WHERE Id = $id
                  AND Status = 'Pending';
                """;

            claimCommand.Parameters.AddWithValue("$id", item.Id);

            await claimCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();

        if (items.Count == 0)
            return null;

        return new NotificationOutboxGroup(
            telegramUserId,
            farmId,
            category,
            items);
    }

    // =========================================================
    // 6. MARK GROUP AS DELIVERED
    // =========================================================

    public async Task MarkOutboxGroupDeliveredAsync(
        NotificationOutboxGroup group,
        CancellationToken cancellationToken = default)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        // Mark every item in the group as delivered.
        foreach (var item in group.Items)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText = """
                UPDATE NotificationOutbox
                SET Status = 'Delivered',
                    LastError = NULL,
                    NextAttemptAt = NULL
                WHERE Id = $id
                  AND Status = 'Processing';
                """;

            command.Parameters.AddWithValue("$id", item.Id);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // Update the associated farm events.
        // An event is Sent only when it has no remaining deliveries.
        var eventKeys = group.Items
            .Select((item, index) => $"$event{index}")
            .ToList();

        var eventCommand = connection.CreateCommand();
        eventCommand.Transaction = transaction;

        eventCommand.CommandText = $"""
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
            WHERE EventKey IN ({string.Join(", ", eventKeys)})
              AND Status = 'Queued'
              AND NOT EXISTS (
                  SELECT 1
                  FROM NotificationOutbox o
                  WHERE o.EventKey = FarmEvents.EventKey
                    AND o.Status IN (
                        'Pending',
                        'Processing',
                        'Failed'
                    )
              );
            """;

        for (var i = 0; i < group.Items.Count; i++)
        {
            eventCommand.Parameters.AddWithValue(
                eventKeys[i],
                group.Items[i].EventKey);
        }

        await eventCommand.ExecuteNonQueryAsync(cancellationToken);

        transaction.Commit();
    }

    // =========================================================
    // 7. RECORD GROUP DELIVERY FAILURE AND RETRY
    // =========================================================

    public async Task RecordOutboxGroupFailureAsync(
        NotificationOutboxGroup group,
        string error,
        CancellationToken cancellationToken = default)
    {
        if (error.Length > 2000)
            error = error[..2000];

        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var transaction = connection.BeginTransaction();

        foreach (var item in group.Items)
        {
            var attempts = item.Attempts + 1;

            var delayMinutes = Math.Min(
                Math.Pow(2, attempts),
                60);

            var nextAttempt = DateTimeOffset.UtcNow
                .AddMinutes(delayMinutes)
                .UtcDateTime
                .ToString("O");

            var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText = """
                UPDATE NotificationOutbox
                SET Status = 'Pending',
                    Attempts = $attempts,
                    NextAttemptAt = $nextAttempt,
                    LastError = $error
                WHERE Id = $id
                  AND Status = 'Processing';
                """;

            command.Parameters.AddWithValue("$id", item.Id);
            command.Parameters.AddWithValue("$attempts", attempts);
            command.Parameters.AddWithValue("$nextAttempt", nextAttempt);
            command.Parameters.AddWithValue("$error", error);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        transaction.Commit();
    }
}
