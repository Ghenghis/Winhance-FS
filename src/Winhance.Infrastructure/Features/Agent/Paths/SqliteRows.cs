using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>A table with a text key and a text value, as Unity Hub and VS Code keep their lists.</summary>
/// <param name="Key">Only the row with this key; null for every row.</param>
internal sealed record SqliteTable(string Name, string KeyColumn, string ValueColumn, string? Key = null);

/// <summary>
/// Reads and changes single rows of an app's SQLite database with the SQLite that is part of Windows
/// (<c>winsqlite3.dll</c>). Reading never touches the database or the files beside it.
/// </summary>
internal static class SqliteRows
{
    private const int Row = 100;
    private const int Done = 101;
    private const int Text = 3;
    private const int ReadOnly = 0x1;
    private const int ReadWrite = 0x2;
    private const int Uri = 0x40;
    private const int LimitLength = 0;
    private const int MaxValue = 16 * 1024 * 1024;

    /// <summary>The rows whose key and value are both text. Throws <see cref="IOException"/> when it cannot be read.</summary>
    public static IReadOnlyList<(string Key, string Value)> Read(string file, SqliteTable table)
    {
        var log = new FileInfo(file + "-wal");
        if (!log.Exists || log.Length == 0)
        {
            // Nothing waits beside it: opened as a file that does not change, so SQLite writes and locks nothing.
            return Read("file:///" + System.Uri.EscapeDataString(file.Replace('\\', '/')).Replace("%2F", "/", StringComparison.Ordinal).Replace("%3A", ":", StringComparison.Ordinal) + "?immutable=1", ReadOnly | Uri, table);
        }

        // Its latest changes are still in the log beside it. SQLite would tidy that up when it opens it, so a copy is read.
        var copy = Directory.CreateTempSubdirectory("winhance-paths-").FullName;
        try
        {
            var name = Path.Combine(copy, "copy.db");
            Copy(file, name);
            Copy(log.FullName, name + "-wal");
            return Read(name, ReadWrite, table);
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    /// <summary>Replaces one row in one transaction, only when it still holds what is expected. Its other columns stay.</summary>
    /// <returns>Null when done, else why not.</returns>
    public static string? Replace(string file, SqliteTable table, (string Key, string Value) expected, (string Key, string Value) next)
    {
        // Closing the database without COMMIT takes everything back.
        using var database = new Database(file, ReadWrite);
        database.Run("BEGIN IMMEDIATE");
        if (next.Key != expected.Key)
        {
            using var taken = database.Prepare($"SELECT 1 FROM {table.Name} WHERE {table.KeyColumn} = ?1");
            taken.Bind(1, next.Key);
            if (taken.Step())
            {
                return "The new place is already in the list.";
            }
        }

        using (var update = database.Prepare(
            $"UPDATE {table.Name} SET {table.KeyColumn} = ?1, {table.ValueColumn} = ?2 WHERE {table.KeyColumn} = ?3 AND {table.ValueColumn} = ?4 AND typeof({table.ValueColumn}) = 'text'"))
        {
            update.Bind(1, next.Key);
            update.Bind(2, next.Value);
            update.Bind(3, expected.Key);
            update.Bind(4, expected.Value);
            update.Step();
        }

        if (database.Changes != 1)
        {
            return "The row changed since it was read.";
        }

        database.Run("COMMIT");
        return null;
    }

    private static List<(string Key, string Value)> Read(string name, int flags, SqliteTable table)
    {
        using var database = new Database(name, flags);
        using (var kind = database.Prepare("SELECT 1 FROM sqlite_master WHERE name = ?1 AND type = 'table'"))
        {
            kind.Bind(1, table.Name);
            if (!kind.Step())
            {
                throw new IOException("It does not have the list it should have."); // a view can compute rows without end
            }
        }

        var where = table.Key == null ? string.Empty : $" WHERE {table.KeyColumn} = ?1";
        using var select = database.Prepare($"SELECT {table.KeyColumn}, {table.ValueColumn} FROM {table.Name}{where} ORDER BY {table.KeyColumn}");
        if (table.Key != null)
        {
            select.Bind(1, table.Key);
        }

        var rows = new List<(string, string)>();
        while (select.Step())
        {
            if (select.TextAt(0) is { } key && select.TextAt(1) is { } value)
            {
                rows.Add((key, value));
            }
        }

        return rows;
    }

    private static void Copy(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.CreateNew);
        source.CopyTo(target);
    }

    /// <summary>One open database.</summary>
    internal sealed class Database : IDisposable
    {
        private IntPtr _handle;

        public Database(string file, int flags)
        {
            var result = sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out _handle, flags, IntPtr.Zero);
            if (result != 0)
            {
                var problem = Problem();
                Dispose();
                throw new IOException(problem);
            }

            sqlite3_busy_timeout(_handle, 1000);
            sqlite3_limit(_handle, LimitLength, MaxValue);
        }

        public int Changes => sqlite3_changes(_handle);

        public void Run(string sql)
        {
            using var statement = Prepare(sql);
            statement.Step();
        }

        public Statement Prepare(string sql) =>
            sqlite3_prepare16_v2(_handle, sql, -1, out var statement, IntPtr.Zero) == 0 ? new Statement(this, statement) : throw new IOException(Problem());

        public string Problem() => Marshal.PtrToStringUni(sqlite3_errmsg16(_handle)) ?? "The database cannot be read.";

        public void Dispose()
        {
            sqlite3_close_v2(_handle);
            _handle = IntPtr.Zero;
        }
    }

    internal sealed class Statement(Database database, IntPtr handle) : IDisposable
    {
        public void Bind(int index, string value)
        {
            // -1 as the last argument: SQLite makes its own copy.
            if (sqlite3_bind_text16(handle, index, value, value.Length * 2, new IntPtr(-1)) != 0)
            {
                throw new IOException(database.Problem());
            }
        }

        /// <summary>True when there is a row; false at the end.</summary>
        public bool Step() => sqlite3_step(handle) switch
        {
            Row => true,
            Done => false,
            _ => throw new IOException(database.Problem()),
        };

        public string? TextAt(int column) => sqlite3_column_type(handle, column) != Text
            ? null
            : Marshal.PtrToStringUni(sqlite3_column_text16(handle, column), sqlite3_column_bytes16(handle, column) / 2);

        public void Dispose() => sqlite3_finalize(handle);
    }

#pragma warning disable SA1300, IDE1006 // SQLite's own names
    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_open_v2(byte[] file, out IntPtr database, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_close_v2(IntPtr database);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_busy_timeout(IntPtr database, int milliseconds);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_limit(IntPtr database, int kind, int most);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_changes(IntPtr database);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_errmsg16(IntPtr database);

    [DllImport("winsqlite3.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_prepare16_v2(IntPtr database, string sql, int bytes, out IntPtr statement, IntPtr rest);

    [DllImport("winsqlite3.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_text16(IntPtr statement, int index, string value, int bytes, IntPtr destructor);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_step(IntPtr statement);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_type(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_column_text16(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_bytes16(IntPtr statement, int column);

    [DllImport("winsqlite3.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_finalize(IntPtr statement);
#pragma warning restore SA1300, IDE1006
}
