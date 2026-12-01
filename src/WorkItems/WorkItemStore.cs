using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;

namespace WorkItems;

/// <summary>
/// Local project boards. Thread-safe; each call opens its own short-lived SQLite connection, so
/// ai-stage, ai-frame and the MCP server can share one database. Writes are last-write-wins.
/// </summary>
public sealed partial class WorkItemStore
{
    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions Json = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ai-stage", "work-items", "projects.db");

    public string DatabasePath { get; }

    public WorkItemStore(string? databasePath = null)
    {
        DatabasePath = Path.GetFullPath(databasePath ?? DefaultDatabasePath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
            using var connection = Open();
            using (var wal = Command(connection, null, "PRAGMA journal_mode=WAL;"))
                wal.ExecuteScalar();
            using var transaction = connection.BeginTransaction(deferred: false);
            var version = Scalar<long>(connection, transaction, "PRAGMA user_version;");
            if (version > SchemaVersion || version < 0)
                throw Error(WorkItemErrorCode.UnsupportedSchema,
                    $"The project database uses schema version {version}; this build supports {SchemaVersion}. Update ai-stage.");
            if (version == 0)
            {
                if (Scalar<long>(connection, transaction,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';") != 0)
                    throw Error(WorkItemErrorCode.UnsupportedSchema, $"{DatabasePath} is not a project database.");
                Execute(connection, transaction, """
                    CREATE TABLE Meta (Key TEXT PRIMARY KEY, Value INTEGER NOT NULL);
                    INSERT INTO Meta(Key, Value) VALUES ('Revision', 0);
                    CREATE TABLE Projects (
                        Id TEXT PRIMARY KEY, Archived INTEGER NOT NULL DEFAULT 0,
                        NextNumber INTEGER NOT NULL DEFAULT 1, Payload TEXT NOT NULL);
                    CREATE TABLE Items (
                        ProjectId TEXT NOT NULL REFERENCES Projects(Id), Number INTEGER NOT NULL,
                        State TEXT NOT NULL, Payload TEXT NOT NULL, PRIMARY KEY(ProjectId, Number));
                    CREATE TABLE History (
                        Sequence INTEGER PRIMARY KEY AUTOINCREMENT, ProjectId TEXT NOT NULL, Number INTEGER NOT NULL,
                        Timestamp INTEGER NOT NULL, Actor TEXT NOT NULL, Text TEXT NOT NULL);
                    CREATE INDEX ItemHistory ON History(ProjectId, Number, Sequence);
                    PRAGMA user_version=1;
                    """);
            }
            transaction.Commit();
        }
        catch (SqliteException ex) { throw StorageError(ex); }
        catch (IOException ex) { throw StorageError(ex); }
        catch (UnauthorizedAccessException ex) { throw StorageError(ex); }
    }

    /// <summary>Increments on every committed change to any project or item. Poll it to detect changes cheaply.</summary>
    public long GetRevision() => Read((c, t) => Scalar<long>(c, t, "SELECT Value FROM Meta WHERE Key='Revision';"));

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private T Read<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            var result = action(connection, transaction);
            transaction.Commit();
            return result;
        }
        catch (SqliteException ex) { throw StorageError(ex); }
        catch (JsonException ex) { throw StorageError(ex); }
    }

    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> action) =>
        WriteIfChanged((c, t) => (action(c, t), true));

    /// <summary>Like Write, but only bumps the revision (and wakes pollers) when the action reports a change.</summary>
    private T WriteIfChanged<T>(Func<SqliteConnection, SqliteTransaction, (T Value, bool Changed)> action)
    {
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var (result, changed) = action(connection, transaction);
            if (changed)
                Execute(connection, transaction, "UPDATE Meta SET Value=Value+1 WHERE Key='Revision';");
            transaction.Commit();
            return result;
        }
        catch (SqliteException ex) { throw StorageError(ex); }
        catch (JsonException ex) { throw StorageError(ex); }
    }

    private static WorkItemException StorageError(Exception ex) =>
        new(WorkItemErrorCode.StorageFailure, $"Project storage failed: {ex.Message}", ex);
    private static WorkItemException Error(WorkItemErrorCode code, string message) => new(code, message);
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T Deserialize<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw Error(WorkItemErrorCode.StorageFailure, "Stored project data is unexpectedly empty.");

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string text, params (string Key, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, value switch
            {
                Guid guid => guid.ToString("D"),
                null => DBNull.Value,
                _ => value,
            });
        return command;
    }

    private static int Execute(SqliteConnection c, SqliteTransaction? t, string text,
        params (string Key, object? Value)[] parameters)
    {
        using var command = Command(c, t, text, parameters);
        return command.ExecuteNonQuery();
    }

    private static T Scalar<T>(SqliteConnection c, SqliteTransaction? t, string text,
        params (string Key, object? Value)[] parameters)
    {
        using var command = Command(c, t, text, parameters);
        return (T)Convert.ChangeType(command.ExecuteScalar()!, typeof(T));
    }

    private static string RequireText(string? value, string message) =>
        string.IsNullOrWhiteSpace(value) ? throw Error(WorkItemErrorCode.InvalidArgument, message) : value.Trim();

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Actor(string? actor) => Optional(actor) ?? "unknown";
}
