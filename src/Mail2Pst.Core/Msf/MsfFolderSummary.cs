// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Parsing;

namespace Mail2Pst.Core.Msf;

/// <summary>What an index says about a folder whose mail file is empty or missing.</summary>
/// <param name="Mails">The mails that Thunderbird shows in the folder.</param>
/// <param name="IsSearch">The folder is a saved search. It shows mail of other folders and has none of its own.</param>
/// <param name="NeverOpened">A folder on the mail server that Thunderbird knows only by its name. The index is empty, whatever the folder has.</param>
/// <param name="OnServer">A folder of a mail server. Thunderbird makes its file with the first mail, so a missing file is no loss in itself.</param>
internal sealed record MsfFolderSummary(int Mails, bool IsSearch, bool NeverOpened, bool OnServer)
{
    // nsMsgFolderFlags. Thunderbird sets ImapBox on every folder that the server lists, and ImapNoselect on one that only holds others.
    /// <summary>Its rows and its own number both say that there is no mail. A new or repaired index can lack the number.</summary>
    public bool SaysEmpty { get; private init; }
    /// <summary>The mails that Thunderbird had stored on this computer, by its own marks.</summary>
    public int Stored { get; private init; }

    private const long ImapBox = 0x2000, ImapNoselect = 0x1000000;

    /// <summary>What Thunderbird uses the folder for (nsMsgFolderFlags). Null when the index does not say it.</summary>
    public static long? Flags(string msfPath)
    {
        try
        {
            return MorkReader.ParseSharedReadWrite(msfPath).TryGetSingleTable("ns:msg:db:row:scope:dbfolderinfo:all", "ns:msg:db:table:kind:dbfolderinfo", out MorkTable info)
                && info.Rows.TryGetValue("1", out MorkRow? row) && row.TryGetCell("flags", out string value)
                && long.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long flags) ? flags : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException) { return null; }
    }

    /// <summary>Null when the index cannot be read, so nothing is known.</summary>
    public static MsfFolderSummary? Read(string msfPath)
    {
        try
        {
            MorkDocument document = MorkReader.ParseSharedReadWrite(msfPath);
            if (!document.TryGetSingleTable("ns:msg:db:row:scope:dbfolderinfo:all", "ns:msg:db:table:kind:dbfolderinfo", out MorkTable info)
                || !info.Rows.TryGetValue("1", out MorkRow? row)) return null;      // cut off, or not an index
            string? Cell(string name) => row.TryGetCell(name, out string value) && value.Length > 0 ? value : null;
            var listedMails = MsfMessageReader.Read(document).Messages.Where(m => !m.IsExpunged).ToList();
            int mails = listedMails.Count;
            // Without readable flags, only the place says whether it is a folder of a server.
            bool known = long.TryParse(Cell("flags"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long flags);
            bool place = FolderWithoutMail.IsInServerStore(msfPath), listed = known ? (flags & ImapBox) != 0 : place;
            // Opening a folder brings its UIDValidity.
            bool neverOpened = mails == 0 && listed && (flags & ImapNoselect) == 0 && Cell("UIDValidity") is null;
            return new(mails, Cell("searchStr") is not null, neverOpened, listed || place)
            {
                SaysEmpty = mails == 0 && (Cell("numMsgs") is not { } number || number.All(c => c == '0')),
                Stored = listedMails.Count(m => (m.RawFlags & MsfMessageFlags.Offline) != 0),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException) { return null; }
    }
}
