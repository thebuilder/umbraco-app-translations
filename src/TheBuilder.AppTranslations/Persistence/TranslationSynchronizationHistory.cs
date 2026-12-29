using NPoco;

namespace TheBuilder.AppTranslations.Persistence;

internal static class TranslationSynchronizationHistory
{
    /// <summary>How many syncs each source keeps. An hourly schedule fills this in about eight days.</summary>
    internal const int Retained = 200;

    internal static void Insert(IDatabase database, SyncRow row)
    {
        database.Insert(row);
        Trim(database, row.SourceId);
    }

    private static void Trim(IDatabase database, Guid sourceId) =>
        database.Execute($"""
            DELETE FROM {Constants.Tables.Syncs}
            WHERE Id IN (
                SELECT Id FROM (
                    SELECT Id, ROW_NUMBER() OVER (ORDER BY StartedAt DESC) AS Recency
                    FROM {Constants.Tables.Syncs}
                    WHERE SourceId = @0
                ) ranked
                WHERE Recency > @1)
            """, sourceId, Retained);

    internal static bool TryInsertFailure(IDatabase database, SyncRow row)
    {
        var inserted = database.Execute($"""
            INSERT INTO {Constants.Tables.Syncs}
                (Id, SourceId, Revision, StartedAt, CompletedAt, Status, AddedCount, ChangedCount, MissingCount, InvalidCount, Error)
            SELECT @0, @1, @2, @3, @4, @5, @6, @7, @8, @9, @10
            WHERE EXISTS (SELECT 1 FROM {Constants.Tables.Sources} WHERE Id = @1)
            """,
            row.Id, row.SourceId, row.Revision, row.StartedAt, row.CompletedAt, row.Status,
            row.AddedCount, row.ChangedCount, row.MissingCount, row.InvalidCount,
            row.Error is null ? DBNull.Value : row.Error);
        Trim(database, row.SourceId);
        return inserted == 1;
    }
}
