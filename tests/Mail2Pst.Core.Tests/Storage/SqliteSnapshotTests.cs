// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mail2Pst.Core.Tests.Storage;

public class SqliteSnapshotTests
{
    [Fact]
    public void Open_ReadsRows_AndCleansUpScratchOnDispose()
    {
        string db = Path.Combine(Path.GetTempPath(), $"m2p-sql-{Guid.NewGuid():N}.sqlite");
        using (var conn = new SqliteConnection($"Data Source={db}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE t(x TEXT); INSERT INTO t VALUES('hi');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        try
        {
            string? scratch;
            using (SqliteSnapshot snap = SqliteSnapshot.Open(db))
            {
                scratch = snap.ScratchDirectory;
                using var cmd = snap.Connection.CreateCommand();
                cmd.CommandText = "SELECT x FROM t";
                Assert.Equal("hi", (string)cmd.ExecuteScalar()!);
            }
            // If a scratch copy was made, it must be gone after dispose.
            if (scratch != null) Assert.False(Directory.Exists(scratch));
        }
        finally { File.Delete(db); }
    }

    /// <summary>The profile belongs to the user: nothing in it changes, no file comes to it, and what only the log has is read.</summary>
    [Theory]
    [InlineData("closed")]
    [InlineData("crashed")]
    [InlineData("in use")]
    [InlineData("unfinished change")]
    [InlineData("locked")]
    public void Open_LeavesTheFolderAsItIs(string how)
    {
        string dir = Directory.CreateTempSubdirectory("m2p-sql-").FullName, live = Path.Combine(dir, "live"), profile = Path.Combine(dir, "profile"), db = Path.Combine(profile, "a.sqlite");
        try
        {
            Directory.CreateDirectory(live);
            Directory.CreateDirectory(profile);
            using var writer = new SqliteConnection($"Data Source={Path.Combine(how is "in use" or "locked" ? profile : live, "a.sqlite")};Pooling=False");
            writer.Open();
            void Run(string sql) { using var cmd = writer.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            bool wal = how is "closed" or "crashed" or "in use";
            Run((wal ? "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;" : "PRAGMA cache_size=1; PRAGMA cache_spill=1;") + "CREATE TABLE t(x TEXT); INSERT INTO t VALUES('hi');");
            if (how == "closed") writer.Dispose();
            if (how == "unfinished change") { for (int i = 0; i < 200; i++) Run($"INSERT INTO t VALUES('{new string('b', 900)}')"); Run("BEGIN; UPDATE t SET x = 'half ' || x;"); }
            if (how == "locked") Run("BEGIN EXCLUSIVE");
            if (how is not ("in use" or "locked"))
                foreach (string file in Directory.GetFiles(live).Where(f => !f.EndsWith("-shm")))
                    using (var from = SqliteSnapshot.Read(file)) using (var to = File.Create(Path.Combine(profile, Path.GetFileName(file)))) from.CopyTo(to);
            if (how is "crashed" or "in use") Assert.True(new FileInfo(db + "-wal").Length > 0);
            if (how == "unfinished change") Assert.True(new FileInfo(db + "-journal").Length > 0);
            string[] before = Files();

            string? scratch;
            using (SqliteSnapshot snap = SqliteSnapshot.Open(db))
            {
                scratch = snap.ScratchDirectory;
                using var cmd = snap.Connection.CreateCommand();
                cmd.CommandText = "SELECT x FROM t ORDER BY rowid LIMIT 1";
                Assert.Equal("hi", (string)cmd.ExecuteScalar()!);
                Assert.Equal(before, Files());
            }
            Assert.Equal(before, Files());
            Assert.False(Directory.Exists(Assert.IsType<string>(scratch)));

            string[] Files() => Directory.GetFiles(profile).Order(StringComparer.Ordinal).Select(f =>
            {
                using var file = SqliteSnapshot.Read(f);
                return Path.GetFileName(f) + (f.EndsWith("-shm") ? "" : " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)));
            }).ToArray();
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(dir, true); }
    }
}
