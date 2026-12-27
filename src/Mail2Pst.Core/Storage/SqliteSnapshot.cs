// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Mail2Pst.Core.Storage;

/// <summary>
/// Opens an SQLite database of Thunderbird for reading, without writing anything beside it. A database with a write-ahead
/// log or an unfinished change is read from a copy with that log, because SQLite would write files into the profile even
/// for a read-only connection. The copy is deleted on Dispose, also after a failure.
/// Callers must fully materialize results before disposing (no lazy enumeration past Dispose).
/// </summary>
public sealed class SqliteSnapshot : IDisposable
{
    public SqliteConnection Connection { get; private set; }
    public string? ScratchDirectory { get; private set; }

    private SqliteSnapshot(SqliteConnection connection, string? scratchDir)
    {
        Connection = connection;
        ScratchDirectory = scratchDir;
    }

    public static SqliteSnapshot Open(string dbPath)
    {
        if (!HasLog(dbPath))
        {
            try { return new SqliteSnapshot(Connect(dbPath, SqliteOpenMode.ReadOnly), null); }
            catch (SqliteException) { }     // another program has locked it
        }
        string scratch = Path.Combine(Path.GetTempPath(), $"m2p-abk-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(scratch);
            string copy = Path.Combine(scratch, Path.GetFileName(dbPath));
            for (int i = 0; !Copied(dbPath, copy); i++)
            {
                if (i == 4) throw new SqliteException("The database is being changed by another program.", 5);
                Thread.Sleep(250 << i);
            }
            // SQLite finishes or takes back the last change by the log, and has to write for that.
            return new SqliteSnapshot(Connect(copy, SqliteOpenMode.ReadWrite), scratch);
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDir(scratch);
            throw;
        }
    }

    private static readonly string[] Logs = ["-wal", "-journal"];

    // The file says in its bytes 18 and 19 whether it has a write-ahead log.
    private static bool HasLog(string path)
    {
        if (Array.Exists(Logs, log => File.Exists(path + log))) return true;
        using FileStream file = Read(path);
        var head = new byte[20];
        return file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && (head[18] == 2 || head[19] == 2);
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode }.ToString());
        try
        {
            connection.Open();
            using SqliteCommand first = connection.CreateCommand();
            first.CommandTimeout = 2;
            first.CommandText = "SELECT count(*) FROM sqlite_master";      // a lock shows only when something is read
            first.ExecuteScalar();
            return connection;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26) { return connection; }     // damaged, or no database: the reader reports what it cannot read
        catch { connection.Dispose(); throw; }
    }

    // False when the database was changed meanwhile: a part of the old one with a part of the new one is neither.
    private static bool Copied(string from, string to)
    {
        string[] parts = ["", .. Logs];
        bool[] there = Array.ConvertAll(parts, part => File.Exists(from + part));
        for (int i = 0; i < parts.Length; i++)
        {
            File.Delete(to + parts[i]);
            if (!there[i]) continue;
            try
            {
                using FileStream source = Read(from + parts[i]), target = File.Create(to + parts[i]);
                source.CopyTo(target);
            }
            catch (FileNotFoundException) when (i > 0) { return false; }
        }
        for (int i = 0; i < parts.Length; i++)
            if (File.Exists(from + parts[i]) != there[i] || there[i] && !Same(from + parts[i], to + parts[i])) return false;
        return true;
    }

    private static bool Same(string a, string b)
    {
        try
        {
            using FileStream one = Read(a), two = Read(b);
            return one.Length == two.Length && SHA256.HashData(one).AsSpan().SequenceEqual(SHA256.HashData(two));
        }
        catch (FileNotFoundException) { return false; }
    }

    internal static FileStream Read(string path)
    {
        // On macOS .NET locks each file that it opens, and that fails for a database that is in use: there the locks of SQLite are of the same kind.
        if (OperatingSystem.IsMacOS() && Open(path, 0x1000000 /* O_RDONLY | O_CLOEXEC */) is >= 0 and var file) return new(new SafeFileHandle(file, ownsHandle: true), FileAccess.Read);
        return new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);     // it also says why a file cannot be opened
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    public void Dispose()
    {
        try { Connection.Dispose(); } catch { /* ignore */ }
        SqliteConnection.ClearAllPools();
        if (ScratchDirectory != null) TryDeleteDir(ScratchDirectory);
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
