// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// What a finished PST must hold for one message: 16 bytes instead of the message itself. It is kept until the end, so the
/// place in the source, which only a report needs, is a number where it can be one: 32 bytes in all, and not 110.
/// </summary>
internal readonly struct ExpectedMail(UInt128 fingerprint, bool requiresIndex, SourceReference source)
{
    private const string Numbered = "message #";

    internal UInt128 Fingerprint { get; init; } = fingerprint;
    internal bool RequiresIndex { get; init; } = requiresIndex;

    // The path, when there is a number. Otherwise the reference as it is.
    private readonly object _source = NumberOf(source) > 0 ? source.SourcePath : source;
    private readonly int _number = NumberOf(source);

    internal SourceReference Source => _number > 0
        ? new() { SourcePath = (string)_source, Identifier = Numbered + _number.ToString(CultureInfo.InvariantCulture) } : (SourceReference)_source;

    // 0 when the number does not give exactly the same text again. Reading a number passes over a NUL at its end, for example.
    private static int NumberOf(SourceReference source)
    {
        if (source is not { SourcePath: not null, Identifier: { } id } || !id.StartsWith(Numbered, StringComparison.Ordinal)) return 0;
        ReadOnlySpan<char> text = id.AsSpan(Numbered.Length);
        Span<char> again = stackalloc char[11];
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number.TryFormat(again, out int length, default, CultureInfo.InvariantCulture)
            && text.SequenceEqual(again[..length]) ? number : 0;
    }
}

/// <summary>
/// Reopens the finished PST files and compares every message with what should have been written. The stored side is
/// read from the raw properties, not through the reader of the export, so both cannot share a mistake.
/// </summary>
internal static class PstReadback
{
    internal static void Compare(IReadOnlyList<string> files, IReadOnlyList<ExpectedMail> expected, ConversionReport report, CancellationToken token,
        IReadOnlyList<ExpectedCategories?>? categories = null, bool toDoBar = false, IReadOnlyList<IReadOnlySet<uint>>? views = null)
    {
        Pending withIndex = new(expected, true), withoutIndex = new(expected, false);
        int extra = 0;
        // The files are closed, so several readers can share the work. Each has its own handle.
        int readers = expected.Count < 200 ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        for (int part = 0; part < files.Count; part++)
        {
            var parts = new List<(UInt128 With, UInt128 Without)>[readers];
            var toDo = new List<ToDoBar.Hit>[readers];
            try { Parallel.For(0, readers, new ParallelOptions { CancellationToken = token }, n => parts[n] = Read(files[part], part, n, readers, expected.Count, token, out toDo[n])); }
            catch (AggregateException ex) { ExceptionDispatchInfo.Throw(ex.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) ?? ex.InnerExceptions[0]); }
            // One physical row pays for exactly one expectation. Match the more restrictive
            // conversation index first, leaving the remaining rows for index-free originals.
            foreach (var row in parts.SelectMany(p => p))
                if (!withIndex.Take(row.With) && !withoutIndex.Take(row.Without)) extra++;
            if (!HasToDoBar(files[part], [.. toDo.SelectMany(t => t)], toDoBar)) report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, 1);
            if (!HasViews(files[part], views?.ElementAtOrDefault(part))) report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, 1);
        }
        foreach (ExpectedMail mail in expected)
        {
            if (!(mail.RequiresIndex ? withIndex : withoutIndex).Take(mail.Fingerprint)) continue;
            report.RecordWarning(mail.Source, "This item in the finished PST differs from what was converted.", "readback-mismatch");
            if (extra > 0) extra--; // A changed row has already been reported once.
        }
        if (extra > 0) report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, extra);
        for (int part = 0; categories is not null && part < files.Count; part++)
            if (!HasCategories(files[part], categories.ElementAtOrDefault(part), token)) report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, 1);
    }

    // How often each fingerprint is still to be found. 20 bytes for each, where a dictionary takes 70 to 140.
    private sealed class Pending
    {
        private readonly UInt128[] _fingerprints;
        private readonly int[] _left;
        private readonly int _count;

        internal Pending(IReadOnlyList<ExpectedMail> expected, bool requiresIndex)
        {
            int all = 0;
            foreach (ExpectedMail mail in expected) if (mail.RequiresIndex == requiresIndex) all++;
            _fingerprints = new UInt128[all];
            _left = new int[all];
            all = 0;
            foreach (ExpectedMail mail in expected) if (mail.RequiresIndex == requiresIndex) _fingerprints[all++] = mail.Fingerprint;
            Array.Sort(_fingerprints);
            foreach (UInt128 fingerprint in _fingerprints)
            {
                if (_count == 0 || _fingerprints[_count - 1] != fingerprint) _fingerprints[_count++] = fingerprint;
                _left[_count - 1]++;
            }
        }

        /// <summary>False when it is not expected, or not once more.</summary>
        internal bool Take(UInt128 fingerprint)
        {
            int at = Array.BinarySearch(_fingerprints, 0, _count, fingerprint);
            if (at < 0 || _left[at] == 0) return false;
            _left[at]--;
            return true;
        }
    }

    // Outlook reads its list of categories from the calendar at the top, by class and subject. No other list may be there.
    private static bool HasCategories(string path, ExpectedCategories? expected, CancellationToken token)
    {
        PSTFile? pst = null;
        try
        {
            TransientFileRetry.Run(() => pst = new PSTFile(path, FileAccess.Read));
            ushort? originals = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, OriginalColours.PropertyName);
            var lists = new List<(bool Top, PropertyContext Item)>();
            byte[]? calendar = pst!.RootFolder.PC.GetBytesProperty(CategoryListFaiWriter.CalendarOfStore);
            void Visit(PSTFolder folder, int level)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < folder.AssociatedMessageCount; i++)
                    if (folder.GetAssociatedMessage(i).PC is var item && item.GetStringProperty(PropertyID.PidTagMessageClass) == "IPM.Configuration.CategoryList")
                        lists.Add((level == 1 && folder.DisplayName == "Calendar" && folder.ContainerClass == "IPF.Appointment" && calendar is not null && calendar.AsSpan().SequenceEqual(CategoryListFaiWriter.EntryId(pst!, folder)), item));
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child, level + 1);
            }
            Visit(pst!.TopOfPersonalFolders, 0);
            if (expected is null) return lists.Count == 0 && calendar is null;
            if (lists is not [(true, var list)] || list.GetStringProperty(PropertyID.PidTagSubject) != "IPM.Configuration.CategoryList" ||
                list.GetBytesProperty(PropertyID.PidTagRoamingXmlStream) is not { } xml) return false;

            using var stream = new MemoryStream(xml);
            var stored = XDocument.Load(stream).Root!.Elements().Select(c => ((string?)c.Attribute("name"), (string?)c.Attribute("color"))).ToList();
            if (stored.Count != expected.Colours.Count || !stored.ToHashSet().SetEquals(expected.Colours.Select(c => ((string?)c.Key, (string?)(c.Value - 1).ToString(CultureInfo.InvariantCulture))))) return false;

            string? text = originals is { } id ? list.GetStringProperty((PropertyID)id) : null;
            if (text is null) return expected.Originals.Count == 0;
            using JsonDocument json = JsonDocument.Parse(text);
            var kept = json.RootElement.EnumerateObject().Select(p => (p.Name, p.Value.GetString()!)).ToList();
            return kept.Count == expected.Originals.Count && kept.ToHashSet().SetEquals(expected.Originals.Select(c => (c.Key, c.Value)));
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or JsonException or InvalidOperationException) { return false; }
        finally { pst?.CloseFile(); }
    }

    private static bool HasToDoBar(string path, List<ToDoBar.Hit> hits, bool wanted)
    {
        PSTFile? pst = null;
        try
        {
            TransientFileRetry.Run(() => pst = new PSTFile(path, FileAccess.Read));
            return ToDoBar.IsRight(pst!, hits, wanted);
        }
        finally { pst?.CloseFile(); }
    }

    private static bool HasViews(string path, IReadOnlySet<uint>? folders)
    {
        PSTFile? pst = null;
        try
        {
            TransientFileRetry.Run(() => pst = new PSTFile(path, FileAccess.Read));
            return OutgoingViews.IsRight(pst!, folders ?? new HashSet<uint>());
        }
        finally { pst?.CloseFile(); }
    }

    // Reads every message whose number falls to this reader.
    /// <param name="most">No more are expected, so a damaged count does not ask for the memory of more.</param>
    private static List<(UInt128, UInt128)> Read(string path, int part, int reader, int readers, int most, CancellationToken token, out List<ToDoBar.Hit> toDo)
    {
        var found = new List<(UInt128, UInt128)>();
        PSTFile? pst = null;
        try
        {
            TransientFileRetry.Run(() => pst = new PSTFile(path, FileAccess.Read));
            ushort? keywords = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, "Keywords");
            ushort? forwarded = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, PstWriter.ForwardedMarker);
            ushort? reply = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, PstWriter.ReplyMarker);
            // Text, title, start, due, finished, start and due in UTC, reminder, its signal, whether it is on, status, finished, place in the list, times of day.
            PropertyID[]? flags = null;
            var ids = new[] { (0x8530, true), (0x85A4, true), (0x8104, false), (0x8105, false), (0x810F, false), (0x8516, true), (0x8517, true), (0x8502, true), (0x8560, true), (0x8503, true), (0x8101, false), (0x811C, false), (0x85A0, true), (0x85A1, true) }
                .Select(n => pst!.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)n.Item1, n.Item2 ? PropertySetGuid.PSETID_Common : PropertySetGuid.PSETID_Task))).Append((PropertyID?)PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, Reverse.FollowUpTime.PropertyName)).ToList();
            if (ids.Exists(id => id is not null)) flags = ids.ConvertAll(id => id ?? (PropertyID)0xFFFF).ToArray();
            ushort? priority = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, PstWriter.PriorityMarker);
            ushort? unknownRead = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, PstWriter.UnknownReadMarker);
            ushort? tags = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, TagIdentity.PropertyName);
            ushort? draft = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, PstWriter.DraftMarker);
            ushort? madeUpName = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, AttachmentWriter.MadeUpName);
            ushort? authors = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, AuthorsMark.PropertyName);
            ushort? replyIsAuthors = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, AuthorsMark.ReplyName);
            ushort? shortened = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, AuthorsMark.ShortenedName);
            Dictionary<ushort, string>? itemNames = null;
            byte[]? store = null;
            // The first address of a contact, or how it is listed when it has none.
            // What a member says of its contact is one of the texts in it, or its names together. One that got its values of Outlook back can have it in any place.
            string? TextsOf(uint contact)
            {
                if (pst!.GetNode(contact)?.PC is not { } pc) return null;
                string? Card(string? text) => Reverse.Items.ContactValues.Clean(text)?.Trim();
                string[] texts = [.. pc.GetAllProperties().Where(p => p.wPropType == PropertyTypeName.PtypString).Select(p => pc.GetStringProperty(p.wPropId)).OfType<string>()];
                if (Reverse.Items.ContactItemReader.IsGroupClass(pc.GetStringProperty(PropertyID.PidTagMessageClass) ?? ""))
                    texts = [ItemReadback.GroupMark, (itemNames ??= ItemReadback.Names(pst!)).Where(n => n.Value == "S:" + ContactWriter.UidName).Select(n => pc.GetStringProperty((PropertyID)n.Key)).FirstOrDefault() ?? "", .. texts];
                string names = string.Join(' ', new[] { 0x3A45, 0x3A06, 0x3A44, 0x3A11, 0x3A05 }.Select(n => Card(pc.GetStringProperty((PropertyID)n))).OfType<string>());
                return string.Join('\0', texts.Concat(texts.Select(Card)).Append(names));
            }
            var judge = new ToDoBar.Judge(pst!);
            toDo = judge.Hits;
            Visit(pst!.TopOfPersonalFolders);

            void Visit(PSTFolder folder)
            {
                int count = folder.MessageCount;
                found.EnsureCapacity(found.Count + Math.Clamp(count, 0, most) / readers + 1);
                for (int i = reader; i < count; i += readers)
                {
                    token.ThrowIfCancellationRequested();
                    MessageObject message = folder.GetMessage(i);
                    judge.Look(folder.NodeID.Value, message.NodeID.Value, message.PC);
                    if (message.PC.GetStringProperty(PropertyID.PidTagMessageClass) is var type && type?.StartsWith(Parsing.Mime.MeetingForm.Prefix, StringComparison.Ordinal) != true && type is not ("IPM.Note" or Parsing.Mime.ProtectedMail.Class or Parsing.Mime.ProtectedMail.SignedClass or Parsing.Mime.ReceiptForm.Read or Parsing.Mime.ReceiptForm.NotRead))
                    {
                        var fingerprint = ItemReadback.Hash(part, folder.NodeID.Value, ItemReadback.Stored(message, itemNames ??= ItemReadback.Names(pst!), store ??= StoreKey(pst!), TextsOf));
                        found.Add((fingerprint, fingerprint));
                        continue;
                    }
                    found.Add(OfStored(message, part, folder.NodeID.Value, keywords, forwarded, reply, draft, unknownRead, priority, tags, madeUpName, authors, replyIsAuthors, shortened, flags, itemNames ??= ItemReadback.Names(pst!)));
                }
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
            }
        }
        finally { pst?.CloseFile(); }
        return found;
    }

    private static byte[] StoreKey(PSTFile file) => PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey) ?? [];

    // A large file is read block by block, so that its size does not decide how much memory is used.
    private static byte[]? HashOf(PropertyContext attachment)
    {
        if (attachment.GetInt32Property(PropertyID.PidTagAttachMethod) != (int)AttachMethod.ByValue ||
            attachment.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not { wPropType: PropertyTypeName.PtypBinary })
            return null;
        if (attachment.GetInt32Property(PropertyID.PidTagAttachSize) is > 1024 * 1024
            && attachment.GetRecordByPropertyID(PropertyID.PidTagAttachData) is { IsExternal: true, wPropType: PropertyTypeName.PtypBinary } record)
        {
            using Stream content = attachment.OpenExternalRecordData(record);
            return SHA256.HashData(content);
        }
        return attachment.GetBytesProperty(PropertyID.PidTagAttachData) is { } bytes ? SHA256.HashData(bytes) : null;
    }

    internal static UInt128 Of(MailMessage m, int part, uint folder, string subject, string topic)
    {
        using var f = new Fields();
        f.Add(part);
        f.Add(folder);
        f.Add(m.MessageClass);
        f.Add(m.Receipt?.What); f.Add(m.Receipt?.How); f.Add(m.AskedApart);
        if (m.Meeting is { } meeting && m.MessageClass == meeting.MessageClass) { f.Add(MeetingValue.Text(MeetingWriter.All(meeting))); f.Add(true); f.Add($"{meeting.Asks}/{meeting.Asks}/{meeting.Owner}"); f.Add(MeetingWriter.RestOf(meeting, subject)); }
        f.Add(subject);
        f.Add(topic);
        if (m.Original?.Bodies is { } bodies)
        {
            f.Add(bodies.Text);
            f.Add(bodies.Html);
        }
        else
        {
            f.Add(m.TextBody ?? (m.HtmlBody is null ? "" : null));
            f.Add(m.HtmlBody is null || m.Original?.Rtf is not null ? null : Encoding.UTF8.GetBytes(m.HtmlBody));
        }
        f.Add(m.Original?.Rtf);
        // Which of the texts Outlook shows, and how it reads the letters of the HTML.
        f.Add((m.Original is { } o && (o.Rtf is not null || o.Bodies is not null) ? o.Native : m.HtmlBody is null ? null : 3) ?? -1);
        f.Add((m.Original?.Bodies is { } kept0 ? kept0.Page : 65001) ?? -1);
        Person(m.From);
        Person(m.Sender ?? m.From);
        f.Add(m.AdditionalFrom.Count > 0);
        f.Add(Ticks(m.IsDraft ? null : m.Date));
        f.Add(Ticks(m.IsDraft ? null : m.ReceivedDate ?? m.Date));
        foreach (var (list, kind) in new[] { (m.To, 1), (m.Cc, 2), (m.Bcc, 3) })
            foreach (MailAddress a in list) { f.Add(kind); f.Add(a.Name ?? a.Email); f.Add(a.Email); f.Add((kind == 3 ? m.Meeting?.AnsweredByRoom : m.Meeting?.Answered)?.GetValueOrDefault(a.Email) ?? 0); }
        f.Add("|");
        var (reply, authors, shortened) = ReplyRecipientEntries.Of(m);
        f.Add(reply.Count == 0 ? null : Convert.ToHexString(ReplyRecipientEntries.BuildFlatEntryList(reply)));
        f.Add(reply.Count == 0 ? null : ReplyRecipientEntries.BuildNames(reply));
        f.Add(reply.Count > 0 && !authors);
        f.Add(authors);
        f.Add(shortened && !authors && reply.Count > 0 && ReplyRecipientEntries.AreInHeaders(m));
        f.Add(m.MessageId);
        f.Add(m.Answered);
        f.Add(m.References);
        f.Add(m.TransportHeaders);
        f.Add((int)m.Importance);
        f.Add(m.Sensitivity);
        f.Add(State(m.ReadReceiptRequested));
        f.Add(m.DeliveryReceiptRequested || m.OutlookValues.Any(v => v.Set == Guid.Empty && v.Id == Reverse.OutlookOnlyValues.DeliveryReceipt));
        f.Add(Ticks(m.Expires));
        f.Add(m.IsRead);
        f.Add(m.IsDraft);
        f.Add(m.IsDraft); // Provenance survives clearing the unsent bit.
        f.Add(m.ReadStateSource == ReadStateSource.None);
        f.Add(m.Priority ?? 0);
        f.Add(m.IsReplied ? 102 : m.IsForwarded ? 104 : 0);
        f.Add(m.IsReplied ? 261 : m.IsForwarded ? 262 : -1);
        f.Add(m.IsReplied && m.IsForwarded);
        bool carried = m.OutlookValues.Any(Reverse.OutlookOnlyValues.IsFlag);     // compared with the other values
        if (!carried) f.Add(m.FollowUp?.Status ?? (m.IsFlagged ? 2 : 0));
        if (m.FollowUp is { } flag)
        {
            bool open = flag.Status == 2, done = flag.Status == 1;
            f.Add(flag.Colour); f.Add(flag.ToDo ? 1 : 0); f.Add(Day(flag.CompletedAt)); f.Add(flag.Text);
            f.Add(flag.Title ?? (flag.ToDo ? m.Subject ?? "" : null));
            f.Add(Day(flag.Start)); f.Add(Day(flag.Due)); f.Add(Day(flag.Completed));
            f.Add(Day(Local(flag.Start))); f.Add(Day(Local(flag.Due)));
            f.Add(Day(flag.Reminder)); f.Add(Day(flag.Snoozed ?? flag.Reminder)); f.Add(State(flag.Reminder is not null ? true : done ? false : null));
            f.Add(done ? 2 : 0); f.Add(State(open || done ? done : null)); f.Add(flag.Order ?? "0/");
            f.Add(flag.StartAt is null && flag.DueAt is null ? null : flag.StartAt + ";" + flag.DueAt);
        }
        else if (m.Meeting is { Reminder: { } before } about_ && m.MessageClass == about_.MessageClass)
        {
            f.Add(0); f.Add(0); f.Add(0L); f.Add((string?)null); f.Add((string?)null);
            for (int i = 0; i < 5; i++) f.Add(0L);
            f.Add(Day(about_.Start)); f.Add(Day(about_.Start.AddMinutes(-before))); f.Add(State(true)); f.Add(0); f.Add(State(null)); f.Add("0/"); f.Add((string?)null);
        }
        static long Day(DateTime? time) => time?.Ticks ?? 0;
        static DateTime? Local(DateTime? day) => day is { TimeOfDay.Ticks: 0 } date ? Reverse.FollowUpReturn.MidnightOf(date) : day;
        f.Add(m.Layout);
        f.Add(m.NullCharacters);
        foreach (string category in TagIdentity.Stored(m.Categories, m.Tags)) f.Add(category);
        f.Add(TagIdentity.Write(m.Tags));
        f.Add("|");
        foreach (var (a, kept) in m.StoredFiles)
        {
            f.Add(kept?.Position ?? -1);
            f.Add(kept?.Icon);
            f.Add(kept?.Hidden == true);
            if (a.Mail is { } inner)
            {
                f.Add(5);
                f.Add(kept is { Shown: { Length: > 0 } other } ? other : a.FileName);
                f.Add(a.NameMadeUp ? null : a.FileName);
                f.Add(kept is null || string.IsNullOrEmpty(kept.ContentId) ? null : kept.ContentId);
                var (title, about) = PstWriter.Titles(inner);
                f.Add(Of(inner, 0, 0, title, about).ToString(CultureInfo.InvariantCulture));
                continue;
            }
            if (kept?.Object is { } held)
            {
                f.Add(kept.Shown ?? "");
                f.File(null, null, kept.ContentId, null, null, false, SHA256.HashData(held));
                continue;
            }
            // Outlook opens a link to the web only with method 7, and shows every other one as a file without content.
            f.Add(a.Link is { } link && link.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? 7 : 1);
            f.Add(a.Link is null);
            f.Add(a.Link);
            f.Add((string?)null);
            f.Add(a.NameMadeUp ? a.FileName : null);
            f.Add(kept is { Shown: { Length: > 0 } listed } ? listed : a.IsMail ? null : a.FileName);
            if (a.Link is not null) { f.Add(a.Created?.Ticks ?? 0); f.Add(a.Modified?.Ticks ?? 0); f.File(a.FileName, a.MimeType, a.ContentId, a.ContentLocation, a.Charset, a.IsInline, null); continue; }
            if (a.Sha256 is null) { using Stream content = a.Content.OpenRead(); a.Sha256 = SHA256.HashData(content); }
            f.Add(a.Created?.Ticks ?? 0); f.Add(a.Modified?.Ticks ?? 0);
            f.File(a.IsMail ? null : a.FileName, a.MimeType, a.ContentId, a.ContentLocation, a.Charset, a.IsInline, a.Sha256);
        }
        f.Add(KeptSource.WithoutSeal(m.Kept?.ToBytes(new byte[KeptSource.SealSize])));
        f.Add(m.Kept is not null);   // its seal fits
        f.Add(m.Kept is null || m.OriginalKey is null ? null : Convert.ToHexString(m.OriginalKey));
        f.Add(Reverse.OutlookOnlyValues.Text(m.OutlookValues));
        f.Add((string?)null);        // nothing contradicts itself
        if (m.ThreadIndex is not null) f.Add(Convert.ToHexString(m.ThreadIndex));
        return f.Finish();

        void Person(MailAddress? a)
        {
            bool address = !string.IsNullOrWhiteSpace(a?.Email);
            f.Add(a?.Name ?? (address ? a!.Email : null));
            f.Add(address ? a!.Email : null);
        }
        static long Ticks(DateTimeOffset? time) => time is { } t ? Math.Max(t.UtcTicks, PstWriter.MinFileTime.Ticks) : 0;
    }

    // The library gives a message without a conversation index one of its own, and the file does not say which it is.
    // So there is a fingerprint with the index and one without. The original decides which of them must be there.
    private static (UInt128 With, UInt128 Without) OfStored(MessageObject m, int part, uint folder, ushort? keywords, ushort? forwarded, ushort? reply, ushort? draft, ushort? unknownRead, ushort? priority, ushort? tags, ushort? madeUpName, ushort? authors, ushort? replyIsAuthors, ushort? shortened, PropertyID[]? flags, Dictionary<ushort, string> names, bool attached = false)
    {
        PropertyContext pc = m.PC;
        string? Text(int id) => pc.GetStringProperty((PropertyID)id);
        string? Hex(int id) => pc.GetBytesProperty((PropertyID)id) is { } b ? Convert.ToHexString(b) : null;
        long Ticks(int id) => pc.GetDateTimeProperty((PropertyID)id)?.Ticks ?? 0;
        int Number(int id) => pc.GetInt32Property((PropertyID)id) ?? 0;

        using var f = new Fields();
        f.Add(part);
        f.Add(folder);
        f.Add(Text(0x001A));
        f.Add(Text(0x0080)); f.Add(Text(0x0081)); f.Add(Text(0x1046));
        if (Text(0x001A)?.StartsWith(Parsing.Mime.MeetingForm.Prefix, StringComparison.Ordinal) == true) { f.Add(MeetingValue.AllOf(m) is { } all ? MeetingValue.Text(all) : "?"); f.Add(MeetingWriter.Fits(m)); f.Add($"{pc.GetBooleanProperty((PropertyID)0x0063)}/{pc.GetBooleanProperty((PropertyID)0x0C17)}/{pc.GetInt32Property((PropertyID)0x0062)}"); f.Add(Text((int)MeetingWriter.Rest)); }
        string subject = Text(0x0037) ?? "";
        f.Add(subject.StartsWith('\u0001') && subject.Length > 1 ? subject[2..] : subject);
        f.Add(Text(0x0070));
        f.Add(Text(0x1000));
        f.Add(pc.GetBytesProperty(PropertyID.PidTagHtml));
        f.Add(pc.GetBytesProperty(PropertyID.PidTagRtfCompressed));
        f.Add(pc.GetInt32Property(PropertyID.PidTagNativeBody) ?? -1);
        f.Add(pc.GetInt32Property(PropertyID.PidTagInternetCodepage) ?? -1);
        f.Add(Text(0x0042));   // the author, then who sent it
        f.Add(Text(0x0065));
        f.Add(Text(0x0C1A));
        f.Add(Text(0x0C1F));
        f.Add(AuthorsMark.Fits(pc, authors));
        f.Add(Ticks(0x0039));
        f.Add(Ticks(0x0E06));
        if (m.RecipientCount > 0)
        {
            var table = m.RecipientsTable;
            foreach (int row in Enumerable.Range(0, m.RecipientCount).OrderBy(r => table.GetInt32Property(r, PropertyID.PidTagRecipientType)))
            {
                f.Add(table.GetInt32Property(row, PropertyID.PidTagRecipientType) ?? 0);
                f.Add(table.GetStringProperty(row, PropertyID.PidTagDisplayName));
                f.Add(table.GetStringProperty(row, PropertyID.PidTagEmailAddress));
                f.Add(table.GetInt32Property(row, PropertyID.PidTagRecipientTrackStatus) ?? -1);
            }
        }
        f.Add("|");
        f.Add(Hex(0x004F));
        f.Add(Text(0x0050));
        f.Add(reply is { } marker && pc.GetBooleanProperty((PropertyID)marker) == true);
        f.Add(AuthorsMark.IsReply(pc, replyIsAuthors));
        f.Add(AuthorsMark.IsShortened(pc, shortened));
        f.Add(Text(0x1035));
        f.Add(Text(0x1042));
        f.Add(Text(0x1039));
        f.Add(Text(0x007D));
        f.Add(Number(0x0017));
        f.Add(Number(0x0036));
        f.Add(State(pc.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested)));
        f.Add(pc.GetBooleanProperty((PropertyID)0x0023) == true);
        f.Add(Ticks(0x0015));
        int state = Number(0x0E07);
        f.Add((state & 1) != 0);
        f.Add((state & 8) != 0);
        f.Add(draft is { } original && pc.GetBooleanProperty((PropertyID)original) == true);
        f.Add(unknownRead is { } unknown && pc.GetBooleanProperty((PropertyID)unknown) == true);
        f.Add(priority is { } level ? Number(level) : 0);
        f.Add(Number(0x1081));
        f.Add(pc.GetInt32Property(PropertyID.PidTagIconIndex) ?? -1);
        f.Add(forwarded is { } mark && pc.GetBooleanProperty((PropertyID)mark) == true);
        var only = Reverse.OutlookOnlyValues.Of(m, (Number(0x0E07) & 8) != 0, attached).Values;
        bool carried = only.Any(Reverse.OutlookOnlyValues.IsFlag);
        if (!carried) f.Add(Number(0x1090));
        if (!carried && flags is { } places && (places.Any(n => pc.GetRecordByPropertyID(n) is not null) || pc.GetRecordByPropertyID((PropertyID)0x1095) is not null || pc.GetRecordByPropertyID((PropertyID)0x0E2B) is not null))
        {
            long Day(PropertyID id) => pc.GetDateTimeProperty(id)?.Ticks ?? 0;
            f.Add(Number(0x1095)); f.Add(Number(0x0E2B)); f.Add(Day((PropertyID)0x1091)); f.Add(pc.GetStringProperty(places[0]));
            f.Add(pc.GetStringProperty(places[1]));
            for (int i = 2; i < 9; i++) f.Add(Day(places[i]));
            f.Add(State(pc.GetBooleanProperty(places[9]))); f.Add(pc.GetInt32Property(places[10]) ?? 0); f.Add(State(pc.GetBooleanProperty(places[11])));
            f.Add($"{Day(places[12])}/{pc.GetStringProperty(places[13])}");
            f.Add(pc.GetStringProperty(places[14]));
        }
        f.Add(Text((int)BodyLayout.Property));
        f.Add(Text((int)NullCharacters.Property));
        if (keywords is { } id && pc.GetRecordByPropertyID((PropertyID)id) is { } record)
            foreach (string category in PropertyContext.DeserializeMultiString(pc.GetExternalRecordData(record))) f.Add(category);
        f.Add(tags is { } noted ? pc.GetStringProperty((PropertyID)noted) : null);
        f.Add("|");
        for (int i = 0; i < m.AttachmentCount; i++)
        {
            AttachmentObject attachment = m.GetAttachmentObject(i);
            PropertyContext a = attachment.PC;
            string? Part(int property) => a.GetStringProperty((PropertyID)property);
            f.Add(a.GetInt32Property(PropertyID.PidTagRenderingPosition) ?? 0);
            f.Add(a.GetBytesProperty(PropertyID.PidTagAttachRendering));
            f.Add(a.GetBooleanProperty(PropertyID.PidTagAttachmentHidden) == true);
            if (a.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage)
            {
                f.Add(5);
                f.Add(Part(0x3001));
                f.Add(Part(0x3707));
                f.Add(Part(0x3712));
                // Nothing makes up an index for an attached mail, so here the file does say which it is.
                MessageObject inner = attachment.OpenMessage();
                var (with, bare) = OfStored(inner, 0, 0, keywords, forwarded, reply, draft, unknownRead, priority, tags, madeUpName, authors, replyIsAuthors, shortened, flags, names, attached: true);
                f.Add((inner.PC.GetBytesProperty(PropertyID.PidTagConversationIndex) is null ? bare : with).ToString(CultureInfo.InvariantCulture));
                continue;
            }
            if (a.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.Storage)
            {
                using Stream held = attachment.AttachedNode.DataTree.OpenRead();
                f.Add(Part(0x3001));
                f.File(null, null, Part(0x3712), null, null, false, SHA256.HashData(held));
                continue;
            }
            f.Add(a.GetInt32Property(PropertyID.PidTagAttachMethod) ?? -1);
            f.Add(a.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not null);
            f.Add(Part(0x370D));
            f.Add(Part(0x3708));
            f.Add(madeUpName is { } made ? Part(made) : null);
            f.Add(Part(0x3001));
            f.Add(a.GetDateTimeProperty(PropertyID.PidTagCreationTime)?.Ticks ?? 0); f.Add(a.GetDateTimeProperty(PropertyID.PidTagLastModificationTime)?.Ticks ?? 0);
            f.File(Part(0x3707), Part(0x370E), Part(0x3712), Part(0x3713), Part(0x371B), a.GetInt32Property(PropertyID.PidTagAttachFlags) == 5,
                HashOf(a));
        }
        byte[]? keptValue = pc.GetBytesProperty(KeptSource.Property);
        // A seal that does not fit would look like an edit of the user, and the original would never be given back.
        bool sealedMail = KeptSource.Read(keptValue) is { } source && SourceSeal.Of(m, source, attached).AsSpan().SequenceEqual(source.Seal);
        f.Add(KeptSource.WithoutSeal(keptValue));
        f.Add(sealedMail);
        f.Add(Hex((int)Reverse.OriginalKey.Property));
        f.Add(Reverse.OutlookOnlyValues.Text(only));
        f.Add(DerivedValues.WrongInMail(m, names, only.Select(Reverse.OutlookOnlyValues.NameOf).ToHashSet()));
        UInt128 without = f.Current();
        f.Add(Hex(0x0071));
        return (f.Finish(), without);
    }

    private static int State(bool? value) => value switch { null => -1, false => 0, true => 1 };

    // Every value is written with its length, so that no two different messages give the same bytes.
    private sealed class Fields : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        internal void Add(string? value)
        {
            Add(value?.Length ?? -1);
            _hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan()));
        }
        internal void Add(byte[]? value)
        {
            Add(value?.Length ?? -1);
            _hash.AppendData(value ?? []);
        }
        internal void Add(long value) => _hash.AppendData(BitConverter.GetBytes(value));
        internal void Add(bool value) => Add(value ? 1 : 0);

        internal void File(string? name, string? type, string? id, string? location, string? charset, bool inline, byte[]? sha256)
        {
            // An empty field says no more than a missing one, and the PST does not get it.
            Add(name); Add(type); Add(Filled(id)); Add(Filled(location)); Add(Filled(charset)); Add(inline);
            static string? Filled(string? value) => string.IsNullOrEmpty(value) ? null : value;
            Add(sha256);
        }

        internal UInt128 Current() => System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(_hash.GetCurrentHash());
        internal UInt128 Finish() => System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(_hash.GetHashAndReset());
        public void Dispose() => _hash.Dispose();
    }
}
