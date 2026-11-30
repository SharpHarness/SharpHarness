// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SharpHarness.Abstractions;

namespace SharpHarness.Infrastructure;

public sealed class SqliteSessionStore : ISqliteSessionStore
{
    private readonly SqliteSessionStoreOptions _options;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private readonly int _timeout;
    private FileStream? _ownership;
    private SqliteConnection? _connection;
    private bool _disposed;


    public SqliteSessionStore(SqliteSessionStoreOptions options, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clock);
        if (string.IsNullOrWhiteSpace(options.DatabasePath) ||
            options.BusyTimeout <= TimeSpan.Zero ||
            options.BusyTimeout.TotalSeconds > int.MaxValue ||
            options.DatabasePath.Contains("://", StringComparison.Ordinal) ||
            options.DatabasePath.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            options.DatabasePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            options.DatabasePath == ":memory:")
            throw new ArgumentException("A local database path and positive finite timeout are required.", nameof(options));
        _path = CanonicalDatabasePath(Path.GetFullPath(options.DatabasePath), 0);
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(_path)!).DriveType == DriveType.Network)
            throw new ArgumentException("Network drives are not supported.", nameof(options));
        _options = options;
        _clock = clock;
        _timeout = Math.Max(1, (int)Math.Ceiling(options.BusyTimeout.TotalSeconds));
    }

    private static string CanonicalDatabasePath(string path, int depth)
    {
        if (depth > 40)
            throw new ArgumentException("Unresolvable database path.");
        var root = Path.GetPathRoot(path) ?? throw new ArgumentException("Database root is required.");
        var current = root;
        foreach (var part in path[root.Length..].Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            string? link;
            try { link = info.LinkTarget; }
            catch (FileNotFoundException) { link = null; }
            catch (DirectoryNotFoundException) { link = null; }
            if (link is not null)
                current = CanonicalDatabasePath(Path.GetFullPath(link, Path.GetDirectoryName(current)!), depth + 1);
            else
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new ArgumentException("Unresolved database reparse point.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    public SqliteStoreSchemaVersion StoreSchemaVersion => new(1);

    private static AgentRuntimeException Incompatible() =>
        new(new(ErrorCode.IncompatibleSchema, RecoveryGuidance.RequiresCompatibleVersion));

    private static AgentRuntimeException Unavailable() =>
        new(new(ErrorCode.StorageUnavailable, RecoveryGuidance.RequiresReconciliation));

    private async ValueTask<T> ExecuteAsync<T>(Func<SqliteConnection, T> operation, CancellationToken token)
    {
        if (!await _gate.WaitAsync(_options.BusyTimeout, token).ConfigureAwait(false))
            throw Unavailable();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // The provider's async methods execute synchronous native I/O.
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var connection = Open();
                Verify(connection);
                CheckSchema(connection);
                return operation(connection);
            }, token).ConfigureAwait(false);
        }
        catch (AgentRuntimeException) { throw; }
        catch (JsonException) { throw Incompatible(); }
        catch (FormatException) { throw Incompatible(); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or
            DllNotFoundException or TypeInitializationException)
        {
            throw Unavailable();
        }
        finally { _gate.Release(); }
    }

    private SqliteConnection Open()
    {
        if (_connection is not null)
            return _connection;
        if (!_options.CreateIfMissing && !File.Exists(_path))
            throw Unavailable();

        FileStream? ownership = null;
        SqliteConnection? connection = null;
        try
        {
            // A persistent lock file is never unlinked while the store can be opened.
            // FileShare.None provides a cooperative single-store lease among local hosts.
            // SQLite transactions separately protect against unexpected writers.
            ownership = new FileStream(_path + ".writer.lock", FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _path,
                Mode = _options.CreateIfMissing ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = _timeout
            }.ToString());
            connection.Open();
            if (!string.Equals(Scalar(connection, null, "PRAGMA locking_mode=EXCLUSIVE;") as string,
                "exclusive", StringComparison.OrdinalIgnoreCase))
                throw Unavailable();
            Execute(connection, null, "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
            Verify(connection);
            Initialize(connection);
            _ownership = ownership;
            _connection = connection;
            return connection;
        }
        catch
        {
            connection?.Dispose();
            ownership?.Dispose();
            throw;
        }
    }

    private DurableStoreVerification Verify(SqliteConnection connection)
    {
        var wal = string.Equals(Scalar(connection, null, "PRAGMA journal_mode=WAL;") as string,
            "wal", StringComparison.OrdinalIgnoreCase);
        var full = Convert.ToInt64(Scalar(connection, null, "PRAGMA synchronous;"), CultureInfo.InvariantCulture) == 2;
        var foreign = Convert.ToInt64(Scalar(connection, null, "PRAGMA foreign_keys;"), CultureInfo.InvariantCulture) == 1;
        if (!wal || !full || !foreign)
            throw Unavailable();
        var provider = "Microsoft.Data.Sqlite / SQLite " + Scalar(connection, null, "SELECT sqlite_version();");
        return new(wal, full, foreign, _path, provider);
    }

    private void Initialize(SqliteConnection connection)
    {
        var count = Convert.ToInt64(Scalar(connection, null,
            "SELECT count(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';"), CultureInfo.InvariantCulture);
        if (count != 0)
        {
            CheckSchema(connection);
            // Take the SQLite writer lock on this long-lived exclusive WAL
            // connection, in addition to the local cooperative lease file.
            using var leaseTransaction = connection.BeginTransaction();
            Execute(connection, leaseTransaction,
                "UPDATE store_meta SET value=value WHERE key='store_schema_version';");
            leaseTransaction.Commit();
            return;
        }
        if (!_options.CreateIfMissing)
            throw Incompatible();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            CREATE TABLE store_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO store_meta VALUES('store_schema_version','1');
            CREATE TABLE sessions(session_id TEXT PRIMARY KEY, version INTEGER NOT NULL, last_sequence INTEGER NOT NULL, created_utc TEXT NOT NULL);
            CREATE TABLE journal(session_id TEXT NOT NULL, sequence INTEGER NOT NULL, event_id TEXT NOT NULL, schema_major INTEGER NOT NULL, schema_minor INTEGER NOT NULL, turn_id TEXT NULL, correlation_id TEXT NULL, timestamp_utc TEXT NOT NULL, payload_json TEXT NOT NULL, PRIMARY KEY(session_id, sequence), UNIQUE(session_id,event_id), FOREIGN KEY(session_id) REFERENCES sessions(session_id));
            CREATE TABLE commands(session_id TEXT NOT NULL, command_id TEXT NOT NULL, payload_fingerprint TEXT NOT NULL, receipt_json TEXT NOT NULL, PRIMARY KEY(session_id,command_id), FOREIGN KEY(session_id) REFERENCES sessions(session_id));
            CREATE TABLE commits(session_id TEXT NOT NULL, commit_id TEXT NOT NULL, status TEXT NOT NULL, version INTEGER NULL, last_sequence INTEGER NULL, canonical_fingerprint TEXT NOT NULL, result_json TEXT NOT NULL, PRIMARY KEY(session_id,commit_id), FOREIGN KEY(session_id) REFERENCES sessions(session_id));
            CREATE TABLE snapshots(session_id TEXT NOT NULL, applied_sequence INTEGER NOT NULL, applied_version INTEGER NOT NULL, event_schema_major INTEGER NOT NULL, event_schema_minor INTEGER NOT NULL, store_schema_version INTEGER NOT NULL, journal_prefix_digest TEXT NOT NULL, payload_json TEXT NOT NULL, created_utc TEXT NOT NULL, PRIMARY KEY(session_id,applied_sequence), FOREIGN KEY(session_id) REFERENCES sessions(session_id));
            """);
        transaction.Commit();
    }

    private static void CheckSchema(SqliteConnection connection)
    {
        if (Convert.ToInt64(Scalar(connection, null,
            "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='store_meta';"), CultureInfo.InvariantCulture) != 1 ||
            !string.Equals(Scalar(connection, null,
                "SELECT value FROM store_meta WHERE key='store_schema_version';") as string, "1", StringComparison.Ordinal))
            throw Incompatible();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? tx,
        string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Command(connection, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? tx,
        string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Command(connection, tx, sql, parameters);
        return cmd.ExecuteScalar();
    }

    private static string Id(Guid id) => id != Guid.Empty ? id.ToString("D") : throw new ArgumentException("Empty identifier.");
    private static string Utc(DateTimeOffset timestamp) => timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string Json<T>(T value) => Encoding.UTF8.GetString(WireCodec.Encode(value));
    private static T Decode<T>(string value) => WireCodec.Decode<T>(Encoding.UTF8.GetBytes(value));

    public ValueTask<DurableStoreVerification> VerifyDurabilityAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(Verify, cancellationToken);

    private static (long Version, long Sequence)? Position(SqliteConnection connection, SqliteTransaction tx, Guid sessionId)
    {
        using var cmd = Command(connection, tx, "SELECT version,last_sequence FROM sessions WHERE session_id=$s;", ("$s", Id(sessionId)));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : null;
    }

    private static (string Fingerprint, CommitResult Result)? Prior(SqliteConnection connection, SqliteTransaction tx, Guid sessionId, Guid commitId)
    {
        using var cmd = Command(connection, tx, "SELECT canonical_fingerprint,result_json,status,version,last_sequence FROM commits WHERE session_id=$s AND commit_id=$c;",
            ("$s", Id(sessionId)), ("$c", Id(commitId)));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        var result = Decode<CommitResult>(reader.GetString(1));
        if (result.SessionId != sessionId || result.CommitId != commitId || result.Status.ToString() != reader.GetString(2) ||
            result.Version != (reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3)) ||
            result.LastSequence != (reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4)))
            throw Incompatible();
        return (reader.GetString(0), result);
    }

    private static CommitResult Failure(Guid session, Guid commit, CommitStatus status, ErrorCode code) =>
        new(session, commit, status, null, null, new(code, RecoveryGuidance.RequiresReconciliation));

    public async ValueTask<CommitResult> CommitAsync(SessionCommit commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commit);
        // Do not return a false NotCommitted acknowledgement after a native commit error.
        try
        {
            return await ExecuteAsync(connection => Commit(connection, commit), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (AgentRuntimeException ex) when (ex.Error.Code == ErrorCode.StorageUnavailable)
        {
            return Failure(commit.SessionId, commit.CommitId, CommitStatus.Unknown, ErrorCode.StorageUncertain);
        }
    }

    private static void InsertOutcome(SqliteConnection connection, SqliteTransaction tx,
        string fingerprint, CommitResult result)
    {
        Execute(connection, tx, "INSERT INTO commits VALUES($s,$c,$st,$v,$q,$f,$r);",
            ("$s", Id(result.SessionId)), ("$c", Id(result.CommitId)), ("$st", result.Status.ToString()),
            ("$v", result.Version), ("$q", result.LastSequence), ("$f", fingerprint), ("$r", Json(result)));
    }

    private CommitResult Commit(SqliteConnection connection, SessionCommit commit)
    {
        var fingerprint = WireCodec.Fingerprint(commit);
        using var tx = connection.BeginTransaction();
        var prior = Prior(connection, tx, commit.SessionId, commit.CommitId);
        if (prior is { } previous)
            return previous.Fingerprint == fingerprint ? previous.Result :
                Failure(commit.SessionId, commit.CommitId, CommitStatus.Conflict, ErrorCode.StorageConflict);

        var position = Position(connection, tx, commit.SessionId);
        var (version, sequence) = position ?? (-1L, 0L);
        var session = Id(commit.SessionId);
        var conflict = Failure(commit.SessionId, commit.CommitId, CommitStatus.Conflict, ErrorCode.StorageConflict);

        CommitResult Record(CommitResult result)
        {
            // The original fingerprint and definitive outcome are immutable.
            // If this insert or COMMIT fails, the outer layer reports Unknown,
            // never a definitive result that was not durably recorded.
            // The reviewed schema requires an existing session FK: a failed
            // creation has no parent row, so cannot be recorded as definitive.
            if (position is null && result.Status != CommitStatus.Committed)
                return Failure(commit.SessionId, commit.CommitId, CommitStatus.Unknown, ErrorCode.StorageUncertain);
            InsertOutcome(connection, tx, fingerprint, result);
            tx.Commit();
            return result;
        }

        if (version != commit.ExpectedVersion || sequence != commit.ExpectedSequence ||
            commit.Events.IsDefault || commit.Events.Where((e, i) => e.SessionId != commit.SessionId ||
                e.SchemaVersion != WireCodec.Schema || e.Sequence != sequence + i + 1).Any() ||
            (position is null && (commit.Events.Length != 1 || commit.Events[0].Payload is not SessionCreated)) ||
            (commit.Command is { } record && (record.CommandId != record.Receipt.CommandId ||
                record.Receipt.SessionId != commit.SessionId || record.Receipt.ProtocolVersion != WireCodec.Protocol ||
                Scalar(connection, tx, "SELECT 1 FROM commands WHERE session_id=$s AND command_id=$c;",
                    ("$s", session), ("$c", Id(record.CommandId))) is not null)))
            return Record(conflict);

        var nextVersion = checked(version + 1);
        var nextSequence = checked(sequence + commit.Events.Length);
        // Keep the writer transaction while rolling back only the state changes.
        // No gap in which another writer can reuse the original CommitId.
        Execute(connection, tx, "SAVEPOINT commit_body;");
        CommitResult result;
        try
        {
            if (position is null)
                Execute(connection, tx, "INSERT INTO sessions VALUES($s,$v,$q,$t);",
                    ("$s", session), ("$v", nextVersion), ("$q", nextSequence), ("$t", Utc(_clock.GetUtcNow())));
            else if (Execute(connection, tx, "UPDATE sessions SET version=$v,last_sequence=$q WHERE session_id=$s AND version=$oldv AND last_sequence=$oldq;",
                ("$s", session), ("$v", nextVersion), ("$q", nextSequence), ("$oldv", version), ("$oldq", sequence)) != 1)
            {
                result = conflict;
                goto FinishBody;
            }
            foreach (var e in commit.Events)
                Execute(connection, tx, """
                    INSERT INTO journal(session_id,sequence,event_id,schema_major,schema_minor,turn_id,correlation_id,timestamp_utc,payload_json)
                    VALUES($s,$q,$e,$major,$minor,$t,$c,$utc,$json);
                    """, ("$s", session), ("$q", e.Sequence), ("$e", Id(e.EventId)),
                    ("$major", e.SchemaVersion.Major), ("$minor", e.SchemaVersion.Minor),
                    ("$t", e.TurnId?.ToString("D")), ("$c", e.CorrelationId?.ToString("D")),
                    ("$utc", Utc(e.Timestamp)), ("$json", Json(e.Payload)));
            if (commit.Command is { } command)
                Execute(connection, tx, "INSERT INTO commands VALUES($s,$c,$f,$r);", ("$s", session),
                    ("$c", Id(command.CommandId)), ("$f", command.PayloadFingerprint), ("$r", Json(command.Receipt)));
            result = new(commit.SessionId, commit.CommitId, CommitStatus.Committed, nextVersion, nextSequence, null);
        }
        catch (SqliteException)
        {
            // If SQLite has rolled back the whole transaction or rollback
            // itself fails, this throws and the result remains Unknown.
            Execute(connection, tx, "ROLLBACK TO commit_body; RELEASE commit_body;");
            return Record(Failure(commit.SessionId, commit.CommitId, CommitStatus.NotCommitted, ErrorCode.StorageNotCommitted));
        }
    FinishBody:
        if (result.Status == CommitStatus.Conflict)
            Execute(connection, tx, "ROLLBACK TO commit_body;");
        Execute(connection, tx, "RELEASE commit_body;");
        return Record(result);
    }

    public ValueTask<CommitResult> ResolveCommitAsync(Guid sessionId, Guid commitId, CancellationToken cancellationToken) =>
        ExecuteAsync(connection =>
        {
            using var tx = connection.BeginTransaction();
            // Serialized through the same lease as Commit: an earlier operation
            // has returned before this observation. Absent evidence is conservative.
            return Prior(connection, tx, sessionId, commitId)?.Result ??
                Failure(sessionId, commitId, CommitStatus.Unknown, ErrorCode.StorageUncertain);
        }, cancellationToken);

    private static Guid ParseId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && Id(id) == value ? id : throw Incompatible();
    private static Guid? NullableId(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : ParseId(reader.GetString(index));

    private static SessionRead? ReadFull(SqliteConnection connection, SqliteTransaction tx, Guid sessionId)
    {
        var position = Position(connection, tx, sessionId);
        if (position is null)
            return null;
        var journal = ImmutableArray.CreateBuilder<AgentEventEnvelope>();
        using (var cmd = Command(connection, tx, """
            SELECT sequence,event_id,schema_major,schema_minor,turn_id,correlation_id,timestamp_utc,payload_json
            FROM journal WHERE session_id=$s ORDER BY sequence;
            """, ("$s", Id(sessionId))))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                var schema = new SchemaVersion(reader.GetInt32(2), reader.GetInt32(3));
                var timestamp = DateTimeOffset.ParseExact(reader.GetString(6), "O", CultureInfo.InvariantCulture);
                if (schema != WireCodec.Schema || reader.GetInt64(0) != journal.Count + 1 || Utc(timestamp) != reader.GetString(6))
                    throw Incompatible();
                journal.Add(new(schema, sessionId, NullableId(reader, 4), reader.GetInt64(0),
                    ParseId(reader.GetString(1)), NullableId(reader, 5), timestamp, Decode<AgentEvent>(reader.GetString(7))));
            }
        if (position.Value.Sequence != journal.Count || position.Value.Version < 0 ||
            journal.Count == 0 || journal[0].Payload is not SessionCreated)
            throw Incompatible();
        var commands = ImmutableArray.CreateBuilder<CommandRecord>();
        using (var cmd = Command(connection, tx, "SELECT command_id,payload_fingerprint,receipt_json FROM commands WHERE session_id=$s ORDER BY command_id;", ("$s", Id(sessionId))))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                var id = ParseId(reader.GetString(0));
                var receipt = Decode<CommandReceipt>(reader.GetString(2));
                if (receipt.CommandId != id || receipt.SessionId != sessionId)
                    throw Incompatible();
                commands.Add(new(id, reader.GetString(1), receipt));
            }
        return new(sessionId, position.Value.Version, position.Value.Sequence, journal.ToImmutable(), commands.ToImmutable());
    }

    private static SessionSnapshot? CompatibleSnapshot(SqliteConnection connection, SqliteTransaction tx, SessionRead full)
    {
        using var cmd = Command(connection, tx, """
            SELECT applied_sequence,applied_version,event_schema_major,event_schema_minor,store_schema_version,journal_prefix_digest,payload_json,created_utc
            FROM snapshots WHERE session_id=$s ORDER BY applied_sequence DESC;
            """, ("$s", Id(full.SessionId)));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            try
            {
                var snapshot = Decode<SessionSnapshot>(reader.GetString(6));
                if (snapshot.SessionId != full.SessionId || snapshot.EventSchemaVersion != WireCodec.Schema ||
                    snapshot.StoreSchemaVersion.Value != 1 || snapshot.AppliedSequence != reader.GetInt64(0) ||
                    snapshot.AppliedVersion != reader.GetInt64(1) || reader.GetInt32(2) != WireCodec.Schema.Major ||
                    reader.GetInt32(3) != WireCodec.Schema.Minor || reader.GetInt32(4) != 1 ||
                    snapshot.JournalPrefixDigest != reader.GetString(5) || Utc(snapshot.CreatedAt) != reader.GetString(7) ||
                    snapshot.AppliedSequence < 1 || snapshot.AppliedSequence > full.LastSequence ||
                    snapshot.AppliedVersion < 0 || snapshot.AppliedVersion > full.Version ||
                    snapshot.AppliedSequence != snapshot.JournalPrefix.Length ||
                    WireCodec.Fingerprint(snapshot.JournalPrefix) != snapshot.JournalPrefixDigest ||
                    WireCodec.Fingerprint(full.Journal.Take((int)snapshot.AppliedSequence).ToImmutableArray()) != snapshot.JournalPrefixDigest ||
                    snapshot.Commands.Any(c => !full.Commands.Any(f => f.CommandId == c.CommandId && WireCodec.Fingerprint(f) == WireCodec.Fingerprint(c))))
                    continue;
                return snapshot;
            }
            catch (Exception ex) when (ex is JsonException or AgentRuntimeException or FormatException or ArgumentException)
            {
                // A cache is never authoritative; the complete compatible journal is.
            }
        }
        return null;
    }

    public ValueTask<SessionRead?> ReadAsync(Guid sessionId, CancellationToken cancellationToken) =>
        ExecuteAsync<SessionRead?>(connection =>
        {
            using var tx = connection.BeginTransaction();
            var full = ReadFull(connection, tx, sessionId);
            if (full is null)
                return null;
            var snapshot = CompatibleSnapshot(connection, tx, full);
            return snapshot is null ? full : full with
            {
                Journal = snapshot.JournalPrefix.AddRange(full.Journal.Skip((int)snapshot.AppliedSequence))
            };
        }, cancellationToken);

    public ValueTask<SessionSnapshot> WriteSnapshotAsync(Guid sessionId, CancellationToken cancellationToken) =>
        ExecuteAsync(connection =>
        {
            using var tx = connection.BeginTransaction();
            var full = ReadFull(connection, tx, sessionId) ??
                throw new AgentRuntimeException(new(ErrorCode.SessionNotFound, RecoveryGuidance.None));
            var snapshot = new SessionSnapshot(WireCodec.Schema, StoreSchemaVersion, sessionId,
                full.Version, full.LastSequence, WireCodec.Fingerprint(full.Journal),
                full.Journal, full.Commands, _clock.GetUtcNow());
            Execute(connection, tx, """
                INSERT INTO snapshots VALUES($s,$q,$v,$major,$minor,$store,$digest,$json,$utc)
                ON CONFLICT(session_id,applied_sequence) DO UPDATE SET applied_version=excluded.applied_version,
                event_schema_major=excluded.event_schema_major,event_schema_minor=excluded.event_schema_minor,
                store_schema_version=excluded.store_schema_version,journal_prefix_digest=excluded.journal_prefix_digest,
                payload_json=excluded.payload_json,created_utc=excluded.created_utc;
                """, ("$s", Id(sessionId)), ("$q", full.LastSequence), ("$v", full.Version),
                ("$major", WireCodec.Schema.Major), ("$minor", WireCodec.Schema.Minor), ("$store", StoreSchemaVersion.Value),
                ("$digest", snapshot.JournalPrefixDigest), ("$json", Json(snapshot)), ("$utc", Utc(snapshot.CreatedAt)));
            tx.Commit();
            return snapshot;
        }, cancellationToken);

    public ValueTask<SessionSnapshot?> ReadLatestCompatibleSnapshotAsync(Guid sessionId, CancellationToken cancellationToken) =>
        ExecuteAsync<SessionSnapshot?>(connection =>
        {
            using var tx = connection.BeginTransaction();
            var full = ReadFull(connection, tx, sessionId);
            return full is null ? null : CompatibleSnapshot(connection, tx, full);
        }, cancellationToken);

    public async ValueTask BackupAsync(string destinationDatabasePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDatabasePath);
        var destination = CanonicalDatabasePath(Path.GetFullPath(destinationDatabasePath), 0);
        if (File.Exists(destination) || destinationDatabasePath.Contains("://", StringComparison.Ordinal) ||
            destination.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Backup requires a new local destination.", nameof(destinationDatabasePath));
        await ExecuteAsync(connection =>
        {
            Execute(connection, null, "VACUUM INTO $path;", ("$path", destination));
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _connection?.Dispose(); }
            finally { _ownership?.Dispose(); }
        }
        finally { _gate.Release(); }
    }
}
