using Microsoft.Data.Sqlite;

namespace Apap.Core;

/// <summary>
/// Something that happened on one line of a task. A "found" event keeps the line from running again
/// until it is resolved as "caught" or as a false alarm, or is forgotten. A "cleared" event only
/// records when a spot on the line was dealt with.
/// </summary>
public sealed record LineEvent(long Id, DateTimeOffset Time, string Scope, string Line, string Kind, string Note,
    WorldPoint? Position, string Image, string State);

public sealed partial class RunJournal
{
    public const string Found = "found", Cleared = "cleared", Caught = "caught", FalseAlarm = "false";

    /// <summary>
    /// Records an event on a line, in the queue with the other records. A found event holds its line
    /// from the moment it is queued, so nothing can run the line while the record is on its way.
    /// </summary>
    public void NoteLine(string scope, string line, string kind, string note, WorldPoint? position = null, string image = "")
    {
        long stamp = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        string key = scope + "\u001f" + line;
        if (kind == Found)
        {
            lock (_held) (_opening ??= new(StringComparer.Ordinal)).Add(key);
        }
        Enqueue(db =>
        {
            Execute(db, """
                INSERT INTO line_events(time,scope,line,kind,note,x,y,image,state) VALUES($0,$1,$2,$3,$4,$5,$6,$7,'')
                """, stamp, scope, line, kind, note ?? "", position?.X, position?.Y, image ?? "");
            if (kind == Found) lock (_held) _opening!.Remove(key);
        });
    }

    /// <summary>
    /// A find of a task that reports by line: the line event and its discovery mark are written
    /// together, in the queue. The mark's origin carries the event id, so closing the event closes
    /// the mark as well. Like <see cref="NoteLine"/> the line is held from the moment this is queued.
    /// </summary>
    public void FoundSpecial(string scope, string line, string kind, string note, WorldPoint position, string image, string mapId)
    {
        long stamp = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        string key = scope + "\u001f" + line;
        lock (_held) (_opening ??= new(StringComparer.Ordinal)).Add(key);
        Enqueue(db =>
        {
            using var insert = Query(db, """
                INSERT INTO line_events(time,scope,line,kind,note,x,y,image,state) VALUES($0,$1,$2,$3,$4,$5,$6,$7,'')
                RETURNING id
                """, stamp, scope, line, Found, note ?? "", position.X, position.Y, image ?? "");
            long id = (long)insert.ExecuteScalar()!;
            Execute(db, """
                INSERT INTO discoveries(time,kind,x,y,map,origin,note) VALUES($0,$1,$2,$3,$4,$5,$6)
                """, stamp, kind, position.X, position.Y, mapId, MarkOrigin(scope, line, id), note ?? "");
            lock (_held) _opening!.Remove(key);
        });
    }

    /// <summary>The origin of the discovery mark that belongs to one event of a line.</summary>
    public static string MarkOrigin(string scope, string line, long eventId) => $"{scope}:{line}:{eventId}";

    // A false alarm, or an event nobody keeps any more, takes its mark along. A capture keeps it.
    private static void DropMark(SqliteConnection db, long id)
    {
        Execute(db, """
            DELETE FROM discoveries WHERE origin =
                (SELECT scope || ':' || line || ':' || id FROM line_events WHERE id=$0 AND kind=$1)
            """, id, Found);
    }

    private readonly Lock _held = new();
    // Lines whose found record is still on its way to the database.
    private HashSet<string>? _opening;

    /// <summary>The newest events of a scope, or of one kind within it.</summary>
    public IReadOnlyList<LineEvent> LineEvents(string scope, string? kind = null, int limit = 200)
    {
        using var db = Open();
        using var command = Query(db, """
            SELECT id,time,scope,line,kind,note,x,y,image,state FROM line_events WHERE scope=$0 AND ($2 IS NULL OR kind=$2)
            ORDER BY time DESC,id DESC LIMIT $1
            """, scope, Math.Clamp(limit, 1, 2000), kind);
        using var rows = command.ExecuteReader();
        var result = new List<LineEvent>();
        while (rows.Read())
            result.Add(new(rows.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(1)).ToLocalTime(),
                rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5),
                rows.IsDBNull(6) || rows.IsDBNull(7) ? null : new WorldPoint(rows.GetDouble(6), rows.GetDouble(7)),
                rows.GetString(8), rows.GetString(9)));
        return result;
    }

    /// <summary>
    /// Closes a found event: the line may run again. Only an open event can be resolved.
    /// A false alarm also removes the mark the find left in the discoveries.
    /// </summary>
    public bool ResolveLine(long id, string state)
    {
        if (state is not (Caught or FalseAlarm)) throw new DataError("error.command");
        using var db = Open();
        using var command = Query(db, "UPDATE line_events SET state=$1 WHERE id=$0 AND kind=$2 AND state=''", id, state, Found);
        if (command.ExecuteNonQuery() <= 0) return false;
        if (state == FalseAlarm)
        {
            DropMark(db, id);
            Interlocked.Increment(ref _revision);
        }
        return true;
    }

    /// <summary>Removes an event and with it whatever it held, its mark included.</summary>
    public bool Forgetline(long id)
    {
        using var db = Open();
        DropMark(db, id);
        using var command = Query(db, "DELETE FROM line_events WHERE id=$0", id);
        if (command.ExecuteNonQuery() <= 0) return false;
        Interlocked.Increment(ref _revision);
        return true;
    }

    /// <summary>Every line of the scope that has a found event nobody has resolved yet.</summary>
    public IReadOnlySet<string> OpenLines(string scope)
    {
        using var db = Open();
        using var command = Query(db, "SELECT DISTINCT line FROM line_events WHERE scope=$0 AND kind=$1 AND state=''", scope, Found);
        using var rows = command.ExecuteReader();
        var result = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) result.Add(rows.GetString(0));
        lock (_held)
            if (_opening is { } opening)
                foreach (string pending in opening)
                    if (pending.StartsWith(scope + "\u001f", StringComparison.Ordinal)) result.Add(pending[(scope.Length + 1)..]);
        return result;
    }
}
