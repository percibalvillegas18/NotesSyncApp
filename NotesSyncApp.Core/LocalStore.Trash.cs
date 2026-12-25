namespace NotesSyncApp;

public partial class LocalStore
{
    /// <summary>Soft-deleted notes, newest deletion first.</summary>
    public List<NoteItem> GetRecentlyDeletedNotes(int limit = 100)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = NoteSelect + " WHERE IsDeleted = 1 ORDER BY UpdatedAtUtc DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", limit);
        return ReadNotes(conn, cmd, includeChildren: false);
    }

    /// <summary>
    /// Brings a soft-deleted note back. It is marked dirty with a fresh timestamp so the restore
    /// is pushed on the next sync (and wins over the older remote tombstone).
    /// </summary>
    public bool RestoreNote(string noteId)
    {
        using var conn = OpenConnection();
        // Read + update run in one transaction so two concurrent restores cannot both read the
        // same previous timestamp and write the same "new" one.
        using var tx = conn.BeginTransaction();

        using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT UpdatedAtUtc FROM Notes WHERE Id = $id AND IsDeleted = 1;";
        read.Parameters.AddWithValue("$id", noteId);
        if (read.ExecuteScalar() is not string previous) return false;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE Notes
            SET IsDeleted = 0, IsDirty = 1, UpdatedAtUtc = $now
            WHERE Id = $id AND IsDeleted = 1;
            """;
        cmd.Parameters.AddWithValue("$now", NextTimestamp(previous));
        cmd.Parameters.AddWithValue("$id", noteId);
        if (cmd.ExecuteNonQuery() == 0) return false;

        tx.Commit();
        return true;
    }

    /// <summary>Permanently removes a soft-deleted note and its link / attachment rows.</summary>
    public bool PurgeNote(string noteId)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        int removed;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Notes WHERE Id = $id AND IsDeleted = 1;";
            cmd.Parameters.AddWithValue("$id", noteId);
            removed = cmd.ExecuteNonQuery();
        }

        if (removed > 0)
        {
            foreach (var table in new[] { "Links", "Attachments" })
            {
                using var child = conn.CreateCommand();
                child.Transaction = tx;
                child.CommandText = $"DELETE FROM {table} WHERE NoteId = $id;";
                child.Parameters.AddWithValue("$id", noteId);
                child.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return removed > 0;
    }
}
