using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TypeWhisper.Core.Services.HistorySearch;

/// <summary>An index file that is damaged or is not an index of this format, or another SQLite error.</summary>
public sealed class HistorySearchIndexException(string message, bool isUnusableFile, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>True when the file is damaged or is not an index of this format. Other errors, such as a locked file, can pass.</summary>
    public bool IsUnusableFile { get; } = isUnusableFile;
}

/// <summary>The full-text index over History, in a SQLite file of its own in the data folder.</summary>
/// <remarks>
///     It is derived data: every record in it can be made again from History, so a file that is damaged or has another
///     format is deleted and built again, and exports and settings backups leave it out. Every member is thread-safe;
///     one connection serves them one at a time.
/// </remarks>
public sealed class HistorySearchIndex : IDisposable
{
    /// <summary>The index's folder in the data folder.</summary>
    public const string DirectoryName = "HistorySearch";

    /// <summary>The index file in <see cref="DirectoryName" />.</summary>
    public const string FileName = "index.sqlite";

    /// <summary>Raise it when the tables or what they hold change. An index with another format is built again.</summary>
    private const string FormatVersion = "3";

    // A passage's ID is its record's row ID times PassagesPerRecord plus its position, so a record's passages are one
    // range of IDs.
    private const long PassagesPerRecord = 1L << 14;

    // A word that more than this share of the passages holds is left out of a search: it matches so much that it costs
    // time and tells passages apart the least. Small indexes keep every word.
    private const double CommonWordShare = 0.1;
    private const int PassagesForCommonWords = 500;

    private const int SqliteError = 1;
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADatabase = 26;

    private const string Schema = $"""
        BEGIN;
        CREATE TABLE records(
          id INTEGER PRIMARY KEY,
          record_id TEXT NOT NULL UNIQUE,
          recorded_at REAL NOT NULL,
          content_hash TEXT NOT NULL
        );
        CREATE TABLE passages(
          id INTEGER PRIMARY KEY,
          record_row INTEGER NOT NULL,
          kind TEXT NOT NULL,
          text TEXT NOT NULL
        );
        CREATE VIRTUAL TABLE passages_fts USING fts5(
          text,
          content='passages', content_rowid='id',
          tokenize='unicode61 remove_diacritics 2'
        );
        INSERT INTO passages_fts(passages_fts, rank) VALUES('secure-delete', 1);
        CREATE TRIGGER passages_inserted AFTER INSERT ON passages BEGIN
          INSERT INTO passages_fts(rowid, text) VALUES(new.id, new.text);
        END;
        CREATE TRIGGER passages_deleted AFTER DELETE ON passages BEGIN
          INSERT INTO passages_fts(passages_fts, rowid, text) VALUES('delete', old.id, old.text);
        END;
        CREATE TABLE index_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
        INSERT INTO index_meta(key, value) VALUES('format', '{FormatVersion}');
        COMMIT;
        """;

    private readonly Lock _gate = new();
    private readonly string _directory;
    private SqliteConnection? _connection;

    // How many passages the last search counted. Every write clears it.
    private long? _passageCount;

    /// <summary>Creates the index over the folder; nothing is opened or created yet.</summary>
    /// <param name="directory">The folder that holds the index file and nothing else.</param>
    public HistorySearchIndex(string directory)
    {
        _directory = directory;
    }

    private string FilePath => Path.Join(_directory, FileName);

    /// <summary>Whether an index file exists.</summary>
    public bool Exists
    {
        get
        {
            lock (_gate)
            {
                return _connection is not null || File.Exists(FilePath);
            }
        }
    }

    /// <summary>Called, while the index is locked, after it deleted a file that was damaged or had another format.</summary>
    public event Action? Damaged;

    /// <inheritdoc />
    public void Dispose() => Close();

    /// <summary>Creates an empty index when none exists.</summary>
    public void Create()
    {
        lock (_gate)
        {
            Open(creating: true);
        }
    }

    /// <summary>Adds the records, replacing what the index holds for them. Creates the index when needed.</summary>
    public void Upsert(IReadOnlyCollection<HistorySearchRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var connection = Open(creating: true)!;
            Transaction(connection, () =>
            {
                foreach (var record in records)
                {
                    Delete(connection, record.Id);
                    Run(connection, "INSERT INTO records(record_id, recorded_at, content_hash) VALUES(@record, @at, @hash)",
                        ("@record", record.Id), ("@at", record.RecordedAt.ToUnixTimeMilliseconds() / 1000.0),
                        ("@hash", record.ContentHash));
                    var rowId = Scalar(connection, "SELECT last_insert_rowid()");
                    var ordinal = 0L;
                    foreach (var passage in record.Passages.Take((int)PassagesPerRecord))
                    {
                        Run(connection, "INSERT INTO passages(id, record_row, kind, text) VALUES(@id, @row, @kind, @text)",
                            ("@id", rowId * PassagesPerRecord + ordinal), ("@row", rowId),
                            ("@kind", passage.Kind == HistoryPassageKind.Result ? "result" : "transcript"),
                            ("@text", HistoryFullTextQuery.Indexed(passage.Text)));
                        ordinal++;
                    }
                }
            });
        }
    }

    /// <summary>Removes the records. Does nothing without an index file.</summary>
    public void Remove(IReadOnlyCollection<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (Open(creating: false) is not { } connection)
            {
                return;
            }

            Transaction(connection, () =>
            {
                foreach (var id in ids)
                {
                    Delete(connection, id);
                }
            });
        }
    }

    /// <summary>
    ///     Closes the index and deletes its files. Files that cannot be deleted are emptied instead. Returns false when
    ///     text of History may still be in the folder.
    /// </summary>
    public bool Destroy()
    {
        lock (_gate)
        {
            return DestroyFiles();
        }
    }

    /// <summary>Closes the index file; the next use opens it again.</summary>
    public void Close()
    {
        lock (_gate)
        {
            CloseConnection();
        }
    }

    /// <summary>The content hash of every indexed record. Empty without an index file and for a damaged one, which is deleted.</summary>
    public IReadOnlyDictionary<string, string> ContentHashes() => Reading(
        new Dictionary<string, string>(StringComparer.Ordinal),
        connection =>
        {
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (id, hash) in Rows(connection, "SELECT record_id, content_hash FROM records",
                         row => (row.GetString(0), row.GetString(1))))
            {
                hashes.TryAdd(id, hash);
            }

            return hashes;
        });

    /// <summary>How many records and passages the index holds.</summary>
    public (int Records, int Passages) Counts() => Reading((0, 0), connection =>
        ((int)Scalar(connection, "SELECT count(*) FROM records"), (int)Scalar(connection, "SELECT count(*) FROM passages")));

    /// <summary>Throws when the full-text table no longer matches the stored passages.</summary>
    public void CheckIntegrity()
    {
        lock (_gate)
        {
            if (Open(creating: false) is not { } connection)
            {
                return;
            }

            try
            {
                // Without a rank of 1, FTS5 only checks the full-text table against itself.
                Run(connection, "INSERT INTO passages_fts(passages_fts, rank) VALUES('integrity-check', 1)");
            }
            catch (SqliteException ex)
            {
                throw Wrap(ex);
            }
        }
    }

    /// <summary>
    ///     The records whose passages match the words of <paramref name="text" /> best, best first, newest first among
    ///     equals. Every word also finds longer words that start with it. Empty without an index and for a damaged one,
    ///     which is deleted.
    /// </summary>
    public IReadOnlyList<HistorySearchMatch> Search(string text, int limit)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (limit <= 0)
        {
            return [];
        }

        // Common-word filtering queries SQLite for each word while holding the index lock.
        var words = HistoryFullTextQuery.Words(text).Take(HistoryFullTextQuery.MaximumWords).ToArray();
        return Reading<IReadOnlyList<HistorySearchMatch>>([], connection =>
        {
            if (HistoryFullTextQuery.Expression(WithoutCommonWords(connection, words)) is not { } expression)
            {
                return [];
            }

            // A record ranks by its best passage. bm25() works only in the full-text query itself, so the window
            // function, which SQLite does not flatten into it, picks that passage.
            return Rows(connection, $"""
                SELECT r.record_id, r.content_hash FROM (
                    SELECT record_row, score FROM (
                        SELECT id / {PassagesPerRecord} AS record_row, score,
                               row_number() OVER (PARTITION BY id / {PassagesPerRecord} ORDER BY score) AS place
                        FROM (SELECT rowid AS id, bm25(passages_fts) AS score FROM passages_fts WHERE passages_fts MATCH @query)
                    )
                    WHERE place = 1
                ) m JOIN records r ON r.id = m.record_row
                ORDER BY m.score, r.recorded_at DESC
                LIMIT @limit
                """,
                row => new HistorySearchMatch(row.GetString(0), row.GetString(1)),
                ("@query", expression), ("@limit", (long)limit));
        });
    }

    // Runs a query. Without an index file, and for a damaged one, which is deleted, the result is `empty`.
    private T Reading<T>(T empty, Func<SqliteConnection, T> body)
    {
        lock (_gate)
        {
            if (Open(creating: false) is not { } connection)
            {
                return empty;
            }

            try
            {
                return body(connection);
            }
            catch (SqliteException ex) when (IsUnusable(ex))
            {
                DestroyDamagedFile();
                return empty;
            }
            catch (SqliteException ex)
            {
                throw Wrap(ex);
            }
        }
    }

    private List<string> WithoutCommonWords(SqliteConnection connection, IReadOnlyList<string> words)
    {
        // The full-text table's row sizes: one small row per passage. Callers hold _gate.
        // ReSharper disable once InconsistentlySynchronizedField -- only reached from Reading, inside lock (_gate).
        var total = _passageCount ??= Scalar(connection, "SELECT count(*) FROM passages_fts_docsize");
        if (total < PassagesForCommonWords)
        {
            return [.. words];
        }

        Run(connection, "CREATE VIRTUAL TABLE IF NOT EXISTS temp.passage_words USING fts5vocab(main, passages_fts, row)");
        var maximum = (long)(CommonWordShare * total);
        var rare = words.Where(word =>
        {
            // As the index stores the word. A longer word also counts those that start with it.
            var stored = HistoryFullTextQuery.Folded(word);
            var isPrefix = new StringInfo(word).LengthInTextElements >= HistoryFullTextQuery.PrefixLength;
            var sum = Scalar(connection,
                "SELECT COALESCE(SUM(doc), 0) FROM temp.passage_words WHERE term >= @low AND term <= @high",
                ("@low", stored), ("@high", isPrefix ? stored + "\U0010FFFF" : stored));
            if (!isPrefix || sum <= maximum)
            {
                return sum <= maximum;
            }

            // The sum counts a passage once for every word with the prefix it holds: "budget budgets". Counted up to
            // the share, each passage counts once.
            var passages = Scalar(connection,
                "SELECT count(*) FROM (SELECT rowid FROM passages_fts WHERE passages_fts MATCH @query LIMIT @limit)",
                ("@query", "\"" + stored.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"*"), ("@limit", maximum + 1));
            return passages <= maximum;
        }).ToList();
        // A search made of common words only still looks for them.
        return rare.Count == 0 ? [.. words] : rare;
    }

    private static void Delete(SqliteConnection connection, string id)
    {
        foreach (var rowId in Rows(connection, "SELECT id FROM records WHERE record_id = @record", row => row.GetInt64(0),
                     ("@record", id)))
        {
            Run(connection, "DELETE FROM passages WHERE id BETWEEN @low AND @high",
                ("@low", rowId * PassagesPerRecord), ("@high", (rowId + 1) * PassagesPerRecord - 1));
            Run(connection, "DELETE FROM records WHERE id = @id", ("@id", rowId));
        }
    }

    private void Transaction(SqliteConnection connection, Action body)
    {
        _passageCount = null;
        try
        {
            Run(connection, "BEGIN IMMEDIATE");
            try
            {
                body();
                Run(connection, "COMMIT");
            }
            catch
            {
                try
                {
                    Run(connection, "ROLLBACK");
                }
                catch (SqliteException)
                {
                    // SQLite already rolled back after the error that ended the transaction; the original error is the one to report.
                }

                throw;
            }
        }
        catch (SqliteException ex)
        {
            if (IsUnusable(ex))
            {
                DestroyDamagedFile();
            }

            throw Wrap(ex);
        }
    }

    private SqliteConnection? Open(bool creating)
    {
        if (_connection is not null)
        {
            return _connection;
        }

        var existed = File.Exists(FilePath);
        if (!creating && !existed)
        {
            return null;
        }

        try
        {
            return _connection = OpenFile();
        }
        catch (Exception ex) when (existed && IsUnusable(ex))
        {
            DestroyDamagedFile();
            return creating ? _connection = OpenFile() : null;
        }
    }

    private SqliteConnection OpenFile()
    {
        // The index holds History text, so its folder is owner-only from creation, like the recordings folder.
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory);
        }
        else
        {
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Without pooling, closing the connection closes the file, so the folder can be deleted right afterwards.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = FilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        try
        {
            connection.Open();
            // Deleted text is overwritten in the file, not only marked free.
            Run(connection,
                "PRAGMA secure_delete=ON; PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
            string? format;
            var hasMeta = true;
            try
            {
                format = Rows(connection, "SELECT value FROM index_meta WHERE key = 'format'", row => row.GetString(0))
                    .FirstOrDefault();
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) == SqliteError)
            {
                // No such table: a new file. Other errors, such as a locked file, pass.
                format = null;
                hasMeta = false;
            }

            if (hasMeta)
            {
                if (format != FormatVersion)
                {
                    throw new HistorySearchIndexException($"Index format {format ?? "?"}.", isUnusableFile: true);
                }
            }
            else
            {
                try
                {
                    Run(connection, Schema);
                }
                catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) == SqliteError)
                {
                    // A database with other tables in the way.
                    throw new HistorySearchIndexException("Not a search index.", isUnusableFile: true, ex);
                }
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void DestroyDamagedFile()
    {
        DestroyFiles();
        Damaged?.Invoke();
    }

    private bool DestroyFiles()
    {
        CloseConnection();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file still in use or protected stays; it is emptied below instead.
        }

        if (!Directory.Exists(_directory))
        {
            return true;
        }

        try
        {
            // Emptying a file needs no right to change its folder.
            var empty = true;
            foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    stream.SetLength(0);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    empty = false;
                }
            }

            return empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be listed may still hold the files.
            return false;
        }
    }

    private void CloseConnection()
    {
        _passageCount = null;
        var connection = _connection;
        _connection = null;
        connection?.Dispose();
    }

    private static bool IsUnusable(Exception ex) => ex switch
    {
        HistorySearchIndexException index => index.IsUnusableFile,
        SqliteException sqlite => (sqlite.SqliteErrorCode & 0xFF) is SqliteCorrupt or SqliteNotADatabase,
        _ => false,
    };

    private static HistorySearchIndexException Wrap(SqliteException ex) =>
        new($"SQLite error {ex.SqliteErrorCode}: {ex.Message}", IsUnusable(ex), ex);

    private static SqliteCommand Command(SqliteConnection connection, string sql, IEnumerable<(string Name, object? Value)> values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static void Run(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private static List<T> Rows<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> read,
        params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
