using Microsoft.EntityFrameworkCore;

namespace FolderSyncEr.Server.Data;

/// <summary>
/// Applies idempotent SQLite schema upgrades for existing databases created prior to new tables/columns.
/// </summary>
public static class SchemaUpgrader
{
    public static async Task EnsureSchemaUpToDateAsync(ServerDbContext db, CancellationToken cancellationToken = default)
    {
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose)
        {
            await conn.OpenAsync(cancellationToken);
        }

        try
        {
            // 1. Users.QuotaBytes
            if (!await ColumnExistsAsync(conn, "Users", "QuotaBytes", cancellationToken))
            {
                await ExecuteNonQueryAsync(conn, "ALTER TABLE Users ADD COLUMN QuotaBytes INTEGER NULL;", cancellationToken);
            }

            // 2. FolderSnapshots table
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS FolderSnapshots (
                    Id TEXT NOT NULL CONSTRAINT PK_FolderSnapshots PRIMARY KEY,
                    UserId INTEGER NOT NULL,
                    FolderPath TEXT NOT NULL,
                    FolderPathKey TEXT NOT NULL,
                    Name TEXT NOT NULL,
                    SequenceNumber INTEGER NOT NULL,
                    FileCount INTEGER NOT NULL,
                    DirectoryCount INTEGER NOT NULL,
                    LogicalSizeBytes INTEGER NOT NULL,
                    CreatedUtc TEXT NOT NULL,
                    CreatedByDeviceId TEXT NULL,
                    CreatedByDeviceName TEXT NULL
                );
                """, cancellationToken);

            await ExecuteNonQueryAsync(conn, """
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FolderSnapshots_UserId_FolderPathKey_SequenceNumber
                ON FolderSnapshots (UserId, FolderPathKey, SequenceNumber);
                """, cancellationToken);

            // 3. FolderSnapshotEntries table
            await ExecuteNonQueryAsync(conn, """
                CREATE TABLE IF NOT EXISTS FolderSnapshotEntries (
                    Id INTEGER NOT NULL CONSTRAINT PK_FolderSnapshotEntries PRIMARY KEY AUTOINCREMENT,
                    SnapshotId TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    PathKey TEXT NOT NULL,
                    IsDirectory INTEGER NOT NULL,
                    FileId TEXT NULL,
                    FileVersionId INTEGER NULL,
                    Version INTEGER NOT NULL,
                    BlobRelativePath TEXT NULL,
                    Sha256 TEXT NULL,
                    Size INTEGER NOT NULL,
                    LastModifiedUtc TEXT NOT NULL,
                    CONSTRAINT FK_FolderSnapshotEntries_FolderSnapshots_SnapshotId
                        FOREIGN KEY (SnapshotId) REFERENCES FolderSnapshots (Id) ON DELETE CASCADE
                );
                """, cancellationToken);

            await ExecuteNonQueryAsync(conn, """
                CREATE INDEX IF NOT EXISTS IX_FolderSnapshotEntries_SnapshotId
                ON FolderSnapshotEntries (SnapshotId);
                """, cancellationToken);

            await ExecuteNonQueryAsync(conn, """
                CREATE INDEX IF NOT EXISTS IX_FolderSnapshotEntries_FileVersionId
                ON FolderSnapshotEntries (FileVersionId);
                """, cancellationToken);
        }
        finally
        {
            if (shouldClose)
            {
                await conn.CloseAsync();
            }
        }
    }

    private static async Task<bool> ColumnExistsAsync(
        System.Data.Common.DbConnection conn,
        string tableName,
        string columnName,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(1);
            if (string.Equals(name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task ExecuteNonQueryAsync(
        System.Data.Common.DbConnection conn,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
