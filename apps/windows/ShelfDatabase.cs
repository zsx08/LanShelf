using System.IO;
using System.Runtime.InteropServices;

namespace LanShelf.Windows;

internal sealed class ShelfDatabase : IDisposable
{
    private IntPtr handle;

    internal ShelfDatabase(string path)
    {
        try
        {
            Check(sqlite3_open_v2(path, out handle, 6, IntPtr.Zero));
            Run("PRAGMA busy_timeout=3000");
            long version = long.Parse(Query("PRAGMA user_version")[0][0], System.Globalization.CultureInfo.InvariantCulture);
            if (version == 0)
            {
                Run("CREATE TABLE IF NOT EXISTS shelf (id TEXT PRIMARY KEY, record TEXT NOT NULL, hash TEXT NOT NULL, size INTEGER NOT NULL, created INTEGER NOT NULL, expires INTEGER NOT NULL, state INTEGER NOT NULL)");
                Run("CREATE INDEX IF NOT EXISTS shelf_blob ON shelf(hash, state)");
            }
            if (version <= 1)
            {
                Run("CREATE TABLE IF NOT EXISTS shelf_flags (id TEXT PRIMARY KEY, pinned INTEGER NOT NULL DEFAULT 0, hidden INTEGER NOT NULL DEFAULT 0)");
                Run("PRAGMA user_version=2");
            }
            else if (version != 2)
                throw new IOException("本地中转栏数据库版本不兼容。");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Run(string sql, params string[] args) => Query(sql, args);

    internal List<string[]> Query(string sql, params string[] args)
    {
        var result = new List<string[]>();
        var status = sqlite3_prepare_v2(handle, sql, -1, out var statement, IntPtr.Zero);
        try
        {
            Check(status);
            for (var index = 0; index < args.Length; index++)
                Check(sqlite3_bind_text(statement, index + 1, args[index], -1, new IntPtr(-1)));
            while ((status = sqlite3_step(statement)) == 100)
            {
                var row = new string[sqlite3_column_count(statement)];
                for (var column = 0; column < row.Length; column++)
                    row[column] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, column)) ?? "";
                result.Add(row);
            }
            if (status != 101)
                Check(status);
            return result;
        }
        finally
        {
            sqlite3_finalize(statement);
        }
    }

    private void Check(int code)
    {
        if (code != 0)
            throw new IOException($"无法访问中转栏数据库 (SQLite {code})。");
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero)
        {
            sqlite3_close(handle);
            handle = IntPtr.Zero;
        }
    }

    private const string Library = "winsqlite3.dll";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        out IntPtr database, int flags, IntPtr vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr database);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int bytes, out IntPtr statement, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, IntPtr destructor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
}
