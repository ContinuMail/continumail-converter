// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>The disk or the folder did not take an address book. SQLite has its own kind of error for that, which would pass for damage of the PST.</summary>
internal sealed class AddressBookException : IOException
{
    private const int DiskFull = 13;

    internal AddressBookException(SqliteException error) : base("The address book could not be written.", error)
    {
        // The number that any other file gives for a full disk.
        if (IsFull = error.SqliteErrorCode == DiskFull) HResult = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;
    }

    internal bool IsFull { get; }

    /// <summary>No permission (3), only for reading (8), an error of the disk (10), full (13), cannot be opened (14).</summary>
    internal static bool IsOfTheDisk(SqliteException error) => error.SqliteErrorCode is 3 or 8 or 10 or DiskFull or 14;
}
