using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace DiskAtlas.Core.Content;

internal sealed class SharedBody : IDisposable
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS body_data(k INTEGER PRIMARY KEY, fp INTEGER NOT NULL, zdata BLOB NOT NULL);
        CREATE INDEX IF NOT EXISTS body_fp ON body_data(fp);
        CREATE TABLE IF NOT EXISTS body_ref(id INTEGER PRIMARY KEY, k INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS body_users ON body_ref(k);
        CREATE VIEW IF NOT EXISTS doc_text AS SELECT id,(SELECT zdata FROM body_data b WHERE b.k=r.k) AS zdata FROM body_ref r;
        CREATE TRIGGER IF NOT EXISTS body_release AFTER DELETE ON body_ref BEGIN
            DELETE FROM body_data WHERE k=OLD.k AND NOT EXISTS(SELECT 1 FROM body_ref WHERE k=OLD.k);
        END;
        """;

    private readonly sqlite3 _db;
    private readonly sqlite3_stmt _find, _add, _link;
    private HashSet<long>? _knownFps;

    internal SharedBody(SqliteConnection cn)
    {
        _db = cn.Handle!;
        using (var probe = cn.CreateCommand())
        {
            probe.CommandText = "SELECT EXISTS(SELECT 1 FROM body_data)";
            if (Convert.ToInt64(probe.ExecuteScalar()) == 0) _knownFps = new HashSet<long>();
        }
        Check(raw.sqlite3_prepare_v2(_db, "SELECT k FROM body_data WHERE fp=?1 AND zdata=?2 LIMIT 1", out _find));
        try
        {
            Check(raw.sqlite3_prepare_v2(_db, "INSERT INTO body_data(fp,zdata) VALUES(?1,?2) RETURNING k", out _add));
            try
            {
                Check(raw.sqlite3_prepare_v2(_db, "INSERT INTO body_ref(id,k) VALUES(?1,?2)", out _link));
            }
            catch { _add.Dispose(); throw; }
        }
        catch { _find.Dispose(); throw; }
    }

    private void Check(int rc)
    {
        if (rc != raw.SQLITE_OK) SqliteException.ThrowExceptionForRC(rc, _db);
    }

    internal void Insert(SqliteTransaction tx, long id, byte[] data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        long fp = BinaryPrimitives.ReadInt64LittleEndian(digest);
        long k = -1;
        bool mightExist = _knownFps is null || _knownFps.Contains(fp);
        if (mightExist)
        {
            Check(raw.sqlite3_bind_int64(_find, 1, fp));
            Check(raw.sqlite3_bind_blob(_find, 2, data));
            int rc = raw.sqlite3_step(_find);
            if (rc == raw.SQLITE_ROW) k = raw.sqlite3_column_int64(_find, 0);
            raw.sqlite3_reset(_find);
            raw.sqlite3_clear_bindings(_find);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) SqliteException.ThrowExceptionForRC(rc, _db);
        }
        if (k < 0)
        {
            Check(raw.sqlite3_bind_int64(_add, 1, fp));
            Check(raw.sqlite3_bind_blob(_add, 2, data));
            int rc = raw.sqlite3_step(_add);
            if (rc == raw.SQLITE_ROW) k = raw.sqlite3_column_int64(_add, 0);
            raw.sqlite3_reset(_add);
            raw.sqlite3_clear_bindings(_add);
            if (rc != raw.SQLITE_ROW) SqliteException.ThrowExceptionForRC(rc, _db);
            if (_knownFps is not null)
            {
                if (_knownFps.Count < 250_000) _knownFps.Add(fp);
                else _knownFps = null;
            }
        }
        Check(raw.sqlite3_bind_int64(_link, 1, id));
        Check(raw.sqlite3_bind_int64(_link, 2, k));
        int linkRc = raw.sqlite3_step(_link);
        raw.sqlite3_reset(_link);
        if (linkRc != raw.SQLITE_DONE) SqliteException.ThrowExceptionForRC(linkRc, _db);
    }

    public void Dispose()
    {
        _find.Dispose(); _add.Dispose(); _link.Dispose();
    }
}
