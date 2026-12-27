// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Mork;

namespace Mail2Pst.Core.Msf;

/// <summary>
/// The name that Thunderbird shows for a folder. It is in the index when the file has another name, because a file
/// cannot have the real one.
/// </summary>
internal static partial class MsfFolderName
{
    /// <param name="readable">False when the file is no index, or a damaged one.</param>
    /// <returns>Null when the index names no folder.</returns>
    public static string? Read(string msfPath, string fileName, out bool readable)
    {
        readable = false;
        try
        {
            byte[] index;
            using (var file = new FileStream(msfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                index = new byte[file.Length];
                file.ReadExactly(index);
            }
            // The index of a large folder takes seconds to read in full. That is only needed when the name differs.
            if (OnlyNameIs(index, fileName)) { readable = true; return fileName; }
            MorkDocument document = MorkReader.Parse(new MemoryStream(index));
            if (!document.TryGetSingleTable("ns:msg:db:row:scope:dbfolderinfo:all", "ns:msg:db:table:kind:dbfolderinfo", out MorkTable info)) return null;
            readable = true;
            return info.Rows.TryGetValue("1", out MorkRow? row) && row.TryGetCell("folderName", out string name) && name.Length > 0 ? name : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException or OutOfMemoryException) { return null; }
    }

    /// <summary>Whether every value that the index gives for the name of the folder is the file name. False also when that is not certain.</summary>
    private static bool OnlyNameIs(ReadOnlySpan<byte> index, string fileName)
    {
        int column = index.IndexOf("=folderName)"u8);
        if (column < 1) return false;
        int open = index[..column].LastIndexOf((byte)'(');
        if (open < 0) return false;
        ReadOnlySpan<byte> id = index[(open + 1)..column];
        byte[] cell = [(byte)'(', (byte)'^', .. id, (byte)'^'], mention = [(byte)'^', .. id];
        // Every place with this column must be of the plain kind that is read below.
        for (int at = index.IndexOf(mention); at >= 0;)
        {
            int after = at + mention.Length;
            if (after >= index.Length) return false;
            if (!char.IsAsciiHexDigit((char)index[after]) && (at == 0 || !index[(at - 1)..].StartsWith(cell))) return false;
            int next = index[after..].IndexOf(mention);
            at = next < 0 ? -1 : after + next;
        }
        bool found = false;
        for (ReadOnlySpan<byte> rest = index; rest.IndexOf(cell) is >= 0 and var at;)
        {
            rest = rest[(at + cell.Length)..];
            int end = rest.IndexOf((byte)')');
            if (end < 1) return false;
            byte[] atom = [(byte)'(', .. rest[..end], (byte)'=', .. Encoding.ASCII.GetBytes(fileName), (byte)')'], start = [(byte)'(', .. rest[..end], (byte)'='];
            // Exactly one value may have this number. Column names have numbers of their own, so two is not certain.
            int first = index.IndexOf(start);
            if (first < 0 || index[first..].StartsWith(atom) is false || index[(first + 1)..].IndexOf(start) >= 0) return false;
            found = true;
        }
        return found && fileName.All(c => c is >= ' ' and < (char)0x7F and not ('\\' or ')' or '$'));
    }

    /// <summary>Whether Thunderbird may have made this file name from another one: it ends in eight hexadecimal digits that are no date.
    /// With only letters or only digits it can as well be a word or a number of the user.</summary>
    public static bool MayBeHashed(string fileName) => fileName.Length <= 55 && Hash().IsMatch(fileName) && !Date().IsMatch(fileName);

    public static bool IsLikelyHashed(string fileName) => MayBeHashed(fileName) && fileName[^8..].Any(char.IsAsciiDigit) && fileName[^8..].Any(char.IsAsciiLetter);

    [GeneratedRegex(".[0-9a-f]{8}$|^[0-9a-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hash();

    [GeneratedRegex(@"(?<!\d)((19|20)\d\d(0[1-9]|1[0-2])([0-2]\d|3[01])|([0-2]\d|3[01])(0[1-9]|1[0-2])(19|20)\d\d)$", RegexOptions.CultureInvariant)]
    private static partial Regex Date();
}
