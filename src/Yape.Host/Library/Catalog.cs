using Microsoft.Data.Sqlite;

namespace Yape.Host.Library;

/// <summary>
/// The catalog: SQLite (WAL) at %AppData%\yape\yape.db (docs/design.md §3). Folders you added and the
/// photos found in them; later ratings, tags, recipes. Open a connection per operation — SQLite pools them.
/// </summary>
public sealed class Catalog
{
    readonly string _connectionString;

    public Catalog(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        using var c = Open();
        Exec(c, "PRAGMA journal_mode = WAL;");
        Migrate(c);
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        Exec(c, "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");
        return c;
    }

    static void Migrate(SqliteConnection c)
    {
        var version = Convert.ToInt32(Scalar(c, "PRAGMA user_version;"));
        // Each step moves the schema one version forward; never edit a step that has shipped.
        string[] steps =
        [
            """
            CREATE TABLE folders (
                id         INTEGER PRIMARY KEY,
                path       TEXT NOT NULL UNIQUE COLLATE NOCASE,
                added_at   TEXT NOT NULL,
                scanned_at TEXT
            );
            CREATE TABLE photos (
                id           INTEGER PRIMARY KEY,
                folder_id    INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
                rel_path     TEXT NOT NULL,              -- '/'-separated, relative to the folder
                size         INTEGER NOT NULL,
                mtime        INTEGER NOT NULL,           -- unix ms, last write
                fingerprint  TEXT NOT NULL,              -- Fingerprint.Of: identifies the content across renames
                format       TEXT NOT NULL,              -- jpeg | tiff
                width        INTEGER,                    -- as displayed: EXIF orientation applied
                height       INTEGER,
                orientation  INTEGER,
                taken_at     TEXT,                       -- EXIF DateTimeOriginal, ISO 8601 local time
                camera       TEXT,
                lens         TEXT,
                iso          INTEGER,
                exposure     TEXT,                       -- '1/250', '2.5'
                aperture     REAL,
                focal_length REAL,
                missing      INTEGER NOT NULL DEFAULT 0, -- gone from disk; kept so a moved file re-links
                UNIQUE (folder_id, rel_path)
            );
            CREATE INDEX photos_fingerprint ON photos (fingerprint);
            """,
            // Culling: your marks, and what the analyzer measured (for hints and bursts).
            """
            ALTER TABLE photos ADD COLUMN rating    INTEGER NOT NULL DEFAULT 0;  -- 0–5 stars
            ALTER TABLE photos ADD COLUMN flag      INTEGER NOT NULL DEFAULT 0;  -- 1 pick, -1 reject, 0 none
            ALTER TABLE photos ADD COLUMN label     TEXT;                        -- Red | Yellow | Green | Blue | Purple
            ALTER TABLE photos ADD COLUMN sharpness REAL;                        -- Laplacian variance at 1024 px
            ALTER TABLE photos ADD COLUMN clip_high REAL;                        -- share of pixels blown to white
            ALTER TABLE photos ADD COLUMN clip_low  REAL;                        -- share of pixels with luminance ≤ 5
            ALTER TABLE photos ADD COLUMN dhash     TEXT;                        -- 64-bit difference hash, hex
            ALTER TABLE photos ADD COLUMN analyzed  TEXT;                        -- '<fingerprint>:<Analyzer.Version>' measured
            """,
            // Develop: the edit (Develop/Recipe.cs as JSON; NULL = untouched).
            """
            ALTER TABLE photos ADD COLUMN recipe TEXT;
            """,
        ];
        for (var v = version; v < steps.Length; v++)
        {
            using var tx = c.BeginTransaction();
            Exec(c, steps[v], tx);
            Exec(c, $"PRAGMA user_version = {v + 1};", tx);
            tx.Commit();
        }
    }

    public static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}

public static class SqliteExtensions
{
    public static SqliteCommand Command(this SqliteConnection c, string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    public static string? GetStringOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static int? GetIntOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
    public static double? GetDoubleOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
}
