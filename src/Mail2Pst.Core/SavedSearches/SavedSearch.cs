// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mork;

namespace Mail2Pst.Core.SavedSearches;

/// <summary>A saved search of Thunderbird. It shows mail of other folders and has none of its own.</summary>
/// <param name="Terms">The criteria as Thunderbird wrote them.</param>
/// <param name="Folders">The addresses of the folders that it looks in.</param>
/// <param name="Online">Whether the mail server does the search.</param>
internal sealed record SavedSearch(string Terms, IReadOnlyList<string> Folders, bool Online)
{
    /// <summary>The address of the search itself. Only the list of the profile has it.</summary>
    public string? Address { get; init; }

    public const string ListName = "virtualFolders.dat";
    private const int MostBytes = 16 << 20;

    /// <summary>From the index of the search. Null when it has no definition that can be read.</summary>
    public static SavedSearch? Read(string msfPath)
    {
        try
        {
            MorkDocument document = MorkReader.ParseSharedReadWrite(msfPath);
            if (!document.TryGetSingleTable("ns:msg:db:row:scope:dbfolderinfo:all", "ns:msg:db:table:kind:dbfolderinfo", out MorkTable info)
                || !info.Rows.TryGetValue("1", out MorkRow? row)) return null;
            string? Cell(string name) => row.TryGetCell(name, out string value) && value.Length > 0 ? value : null;
            return Cell("searchStr") is { } terms && Cell("searchFolderUri") is { } folders ? new(terms, Split(folders), Cell("searchOnline") is "1") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException) { return null; }
    }

    /// <summary>The list of all saved searches of a profile. When it differs from an index, Thunderbird goes by the list.</summary>
    public static IReadOnlyList<SavedSearch> ReadList(string path) => ReadList(path, out _);

    internal static IReadOnlyList<SavedSearch> ReadList(string path, out bool valid)
    {
        valid = false;
        var found = new List<SavedSearch>();
        string? address = null, folders = null, terms = null;
        bool online = false;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (input.Length > MostBytes) return [];
            byte[] bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) return [];
            string text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            if (text.Contains('\0') || text.Split('\n', 2)[0].TrimEnd('\r') != "version=1") return [];
            foreach (string line in text.Split('\n').Select(l => l.TrimEnd('\r')).Append("uri="))
            {
                string Value(int length) => line[length..];
                if (line.StartsWith("uri=", StringComparison.Ordinal))
                {
                    if (address is "") return [];
                    if (address is { Length: > 0 }) found.Add(new(terms ?? "", Split(folders ?? ""), online) { Address = address });
                    (address, folders, terms, online) = (Value(4), null, null, false);
                }
                else if (line.StartsWith("scope=", StringComparison.Ordinal)) folders = Value(6);
                else if (line.StartsWith("terms=", StringComparison.Ordinal)) terms = Value(6);
                else if (line.StartsWith("searchOnline=", StringComparison.Ordinal)) online = Value(13) == "true";
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { valid = true; return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return []; }
        valid = true;
        return found;
    }

    private static string[] Split(string folders) => folders.Split('|', StringSplitOptions.RemoveEmptyEntries);
}
