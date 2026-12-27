// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>From one folder with contacts of a PST to one address book of Thunderbird. This is what an export calls.</summary>
public static class ContactExport
{
    /// <param name="Cards">With those that only a group needs.</param>
    public sealed record Result(int Contacts, int Groups, int Cards);

    /// <param name="sqlitePath">A new file. It is not written when the folder has nothing to carry.</param>
    /// <param name="report">Gets a code, a text, the origin and the number of contacts and groups.</param>
    /// <param name="uids">One set for all folders of an export, so that no two cards get the same UID.</param>
    /// <param name="rows">The items of a mixed folder that are contacts or groups. Null for all.</param>
    /// <param name="inNotes">As in <see cref="ContactItemReader"/>.</param>
    /// <param name="groups">Those of all folders of the export. Null when this folder is all of it.</param>
    internal static Result Write(PSTFile file, PSTFolder folder, string sqlitePath, Action<string, string, IssueOrigin, int> report, Lazy<DirectoryAddresses>? directory, ISet<string> uids, IReadOnlySet<int>? rows = null, long mostFiles = ContactItemReader.MostFiles, GroupIndex? groups = null, bool inNotes = false)
    {
        List<ExportedContact> items = ContactItemReader.Read(file, folder, report, directory, uids, rows, mostFiles, groups, inNotes);
        if (items.Count > 0) AddressBookWriter.Write(sqlitePath, items);
        return new(items.Count(i => i.Contact is not null && i.NodeId != 0), items.Count(i => i.Group is not null), items.Count(i => i.Contact is not null));
    }

    /// <summary>The lines of prefs.js that make Thunderbird import the file as an address book.</summary>
    /// <param name="key">Letters and digits, one for each book. Thunderbird skips "pab" and "history".</param>
    internal static IEnumerable<string> Preferences(string key, string name, string fileName)
    {
        if (key is "pab" or "history" || key.Length == 0 || !key.All(char.IsAsciiLetterOrDigit)) throw new ArgumentException("Not a key for an address book.", nameof(key));
        if (!System.Text.RegularExpressions.Regex.IsMatch(fileName, @"^[A-Za-z0-9_.-]+\.[A-Za-z0-9_]+$")) throw new ArgumentException("Not a file name for an address book.", nameof(fileName));
        yield return $"user_pref(\"ldap_2.servers.{key}.description\", {PrefsJsEscape.Quote(name)});";
        yield return $"user_pref(\"ldap_2.servers.{key}.dirType\", 101);";
        yield return $"user_pref(\"ldap_2.servers.{key}.filename\", {PrefsJsEscape.Quote(fileName)});";
    }
}
