// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Microsoft.Data.Sqlite;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>A contact, an appointment or a task that is attached to a mail, as the file that other programs send for it.</summary>
/// <param name="Issues">What the export says about such an item in a folder: a text, a code, the origin and a number.</param>
internal sealed record AttachedItem(string Type, string Ending, byte[] File, IReadOnlyList<(string Text, string Code, IssueOrigin Origin, int Count)> Issues)
{
    // The second check makes the file again, so the time of a run must not differ between the two.
    private static readonly DateTime Now = DateTime.UtcNow;

    // Each one is read twice, once for the check, so every step doubles the work. Deeper ones keep their title, text and files.
    private const int MostInside = 3;
    [ThreadStatic] private static int _depth;

    /// <summary>For tests: called before the file is written.</summary>
    internal static AsyncLocal<Action?> BeforeWriting { get; } = new();

    internal static bool IsKind(string? kind) => Is(kind, "IPM.Contact") || IsCalendar(kind);
    private static bool IsCalendar(string? kind) => Is(kind, "IPM.Appointment") || Is(kind, "IPM.Task");
    private static bool Is(string? kind, string of) => kind is not null && (kind.Equals(of, StringComparison.OrdinalIgnoreCase) || kind.StartsWith(of + ".", StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when the item has no place in such a file.</summary>
    /// <param name="holds">Whether the file has everything of the item that no issue names. Looked at only when <paramref name="check"/> is set.</param>
    internal static AttachedItem? Of(MessageObject item, PSTFolder around, Lazy<DirectoryAddresses>? directory, bool check, out bool holds, CancellationToken token)
    {
        holds = false;
        string? kind = item.PC.GetStringProperty(PropertyID.PidTagMessageClass);
        if (!IsKind(kind) || _depth >= MostInside) return null;
        string? dir = null;
        _depth++;
        try
        {
            dir = Directory.CreateTempSubdirectory("cm-item-").FullName;
            var folder = new OneItem(around, OfItsOwn(item));
            var issues = new List<(string, string, IssueOrigin, int)>();
            directory ??= new(() => new DirectoryAddresses());
            BeforeWriting.Value?.Invoke();
            if (IsCalendar(kind))
            {
                string path = Path.Combine(dir, "item.ics");
                CalendarExport made = CalendarItems.Export(item.File, folder, path, (text, code, origin, count) => issues.Add((text, code, origin, count)), directory, now: Now, token: token);
                if (made.Omitted > 0 || !System.IO.File.Exists(path)) return null;
                holds = check && CalendarReadback.Holds(item.File, folder, null, path, made.Said, token, directory);
                return new("text/calendar", ".ics", System.IO.File.ReadAllBytes(path), issues);
            }
            string book = Path.Combine(dir, "item.sqlite");
            ContactExport.Result cards = ContactExport.Write(item.File, folder, book, (code, text, origin, count) => issues.Add((text, code, origin, count)), directory, new HashSet<string>(StringComparer.Ordinal), inNotes: true);
            if (cards.Contacts != 1 || CardIn(book) is not { } card) return null;
            holds = check && ContactReadback.Holds(item.File, folder, null, book, directory, token, inNotes: true);
            return new("text/vcard", ".vcf", new UTF8Encoding(false).GetBytes(card), issues);
        }
        // Until there is a folder, nothing here reads the PST. After that, other errors can come from reading it.
        catch (Exception ex) when (dir is null && ex is IOException || ex is AddressBookException or UnauthorizedAccessException || UserMessage.IsFull(ex) || ex is SqliteException error && AddressBookException.IsOfTheDisk(error))
        { throw new RawMessageSpillException("Failed to write the temp file of an attached item.", ex); }
        finally { _depth--; if (dir is not null) Directory.Delete(dir, recursive: true); }
    }

    // An item without an ID gets one of its number, and in every mail the attached items are numbered anew. So the number comes from what is in it.
    private static MessageObject OfItsOwn(MessageObject item)
    {
        using Stream data = item.DataTree.OpenRead();
        return new(new PSTNode(item.File, new NodeID(BitConverter.ToUInt32(SHA256.HashData(data))), item.DataTree, item.SubnodeBTree));
    }

    private static string? CardIn(string book)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = book, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = "SELECT value FROM properties WHERE name = '_vCard'";
        return command.ExecuteScalar() as string;
    }

    /// <summary>Shows one item as a folder, so that it is written and checked as any other of its kind. The folder of the mail gives the character set.</summary>
    private sealed class OneItem(PSTFolder around, MessageObject item) : PSTFolder(around)
    {
        public override MessageObject GetMessage(int index) => index == 0 ? item : null!;
        public override int ItemCount => 1;
        // The name of the folder with the mail is not part of what somebody attached.
        public override string DisplayName { get => ""; set => throw new NotSupportedException(); }
    }
}
