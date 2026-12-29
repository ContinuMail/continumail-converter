// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using MimeKit.Tnef;
using MimeKit.Utils;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Compares one mail in a PST, read from its raw properties, with the mail in the finished mbox file.
/// A value that is damaged in the PST is unverified unless the export already reported it.
/// </summary>
/// <param name="exact">The file has the bytes that the mail had before the PST. Then it says itself who has no address.</param>
/// <param name="reported">Codes of the issues that the export recorded for this mail.</param>
internal sealed partial class MailComparison(MessageObject message, PSTFolder folder, MimeMessage mime, MailComparison.Names names, IReadOnlyCollection<string> reported,
    CancellationToken token, bool attached = false, MetafileDrawing.Limits? looks = null, bool asSource = false, bool exact = false)
{
    internal sealed record Names(ushort? Keywords, ushort? Forwarded)
    {
        internal byte[]? Key { get; init; }
        internal ushort? Reply { get; init; }
        internal ushort? Draft { get; init; }
        internal ushort? Tags { get; init; }
        internal ushort? Authors { get; init; }
        internal ushort? ReplyIsAuthors { get; init; }
        internal ushort? ReplyIsShortened { get; init; }
        internal ushort? MadeUpName { get; init; }
        internal ushort? UnknownRead { get; init; }
        internal ushort? Priority { get; init; }
        internal Lazy<DirectoryAddresses>? Directory { get; init; }
        internal static Names Of(PSTFile pst)
        {
            ushort? Id(string name)
            {
                try { return PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, name); }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
            }
            return new(Id("Keywords"), Id(Writing.PstWriter.ForwardedMarker))
                { Key = PstMailReader.StoreOf(pst) is { } store ? OriginalKey.Of(store) : null, Reply = Id(Writing.PstWriter.ReplyMarker), Draft = Id(Writing.PstWriter.DraftMarker), Priority = Id(Writing.PstWriter.PriorityMarker), Authors = Id(Writing.AuthorsMark.PropertyName), ReplyIsAuthors = Id(Writing.AuthorsMark.ReplyName), ReplyIsShortened = Id(Writing.AuthorsMark.ShortenedName), Tags = Id(OutlookCategories.TagIdentity.PropertyName), MadeUpName = Id(Writing.AttachmentWriter.MadeUpName), UnknownRead = Id(Writing.PstWriter.UnknownReadMarker) };
        }
    }

    private readonly PropertyContext _pc = message.PC;
    private readonly HashSet<string> _found = new();
    private List<(string Name, string Value)> _stored = [];
    private string? _block;

    internal IReadOnlyCollection<string> Run()
    {
        StoredText.Prepare(message, folder);
        OutlookValues();     // the seal is for the mail as it is in the file
        EscapedLinks.RemoveCopies(mime.Body);   // each has proved that it is a copy
        _block = StoredHeaders.AsSent(Text(0x007D), Text(0x0065), Text(0x0042), Text(0x0037), () =>
        {
            try { return _pc.GetStringProperty((PropertyID)0x0070); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }      // nothing of it is in the mail
        });
        _stored = Split(_block);
        if (Proven) ReadAsImport();
        else MalformedType.Repair(mime);
        string kind = (Text(0x001A) ?? "").ToUpperInvariant();
        _report = kind.StartsWith("REPORT.", StringComparison.Ordinal);
        _receipt = _report && (kind.EndsWith(".IPNRN", StringComparison.Ordinal) || kind.EndsWith(".IPNNRN", StringComparison.Ordinal));
        _delivery = IsDelivery();
        _meeting = kind.StartsWith("IPM.SCHEDULE", StringComparison.Ordinal);
        Fields();
        if (!asSource) State();
        People();
        StoredFields();
        // Crafted content that is shared many times. The mail is incomplete already, and reading on could take forever.
        if (reported.Contains("shared-content-limit")) return _found;
        if (_report) Report();
        if (!SecureBody()) Parts();
        if (!attached) Original();
        return _found;
    }

    private readonly MetafileDrawing.Limits _looks = looks ?? new();
    private byte[]? _rtf;
    private bool _report, _receipt, _delivery, _fromNote, _meeting;
    private TextPart? _calendar;
    private string? _caller, _callerName;   // marked by Outlook as the one who called the meeting
    private List<(int Kind, Person? Who)> _guests = [];
    private readonly Dictionary<string, int?> _before = new(StringComparer.OrdinalIgnoreCase);     // by kind and address: what a guest answered to an earlier version
    private StoredBodies? _bodies;
    private readonly List<byte[]> _objects = [];

    private Header? _values;

    private void OutlookValues()
    {
        var written = OutlookValueField.Read(mime, () => Keys);
        _values = written?.Field;
        if (Read(() => OutlookOnlyValues.Of(message, ((Number(0x0E07) ?? 0) & 8) != 0, attached)) is not { } own) return;
        if (own.Omitted.Count > 0 || OutlookOnlyValues.Text(own.Values) != OutlookOnlyValues.Text(written?.Values)) Lost(MboxReadback.Changed, "outlook-values-omitted");
    }

    private byte[][] Keys => [.. names.Key is { } key ? [key] : Array.Empty<byte[]>(), .. Bytes((int)OriginalKey.Property) is { Length: OriginalKey.Length } before ? [before] : Array.Empty<byte[]>()];

    // The way back needs the original as it is, and nothing in the mail shows whether it is there.
    private void Original()
    {
        if (_rtf is null && _bodies is null && _objects.Count == 0) return;
        OriginalFormat? kept = OriginalFormat.Read(mime.Body, Keys);
        var objects = kept?.Files.Where(f => f.Object is not null).Select(f => Convert.ToHexString(SHA256.HashData(f.Object!))).ToList() ?? [];
        if (kept is null || !(kept.Rtf ?? []).AsSpan().SequenceEqual(_rtf ?? []) || _bodies?.Same(kept.Bodies) == false || !_objects.TrueForAll(o => objects.Remove(Convert.ToHexString(o))))
            Lost(MboxReadback.Changed, "original-format-omitted", "attachment-", "shared-content-limit");
    }

    // ---- reading ---------------------------------------------------------------------------------------

    private void Differs(string code) => _found.Add(code);

    // Something the PST has and the mail cannot show. When the export already said so, once is enough.
    private void Lost(string code, params string[] sayings)
    {
        if (!reported.Any(r => sayings.Any(s => r.StartsWith(s, StringComparison.Ordinal)))) _found.Add(code);
    }

    private T? Read<T>(Func<T?> read)
    {
        try { return read(); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            Lost(MboxReadback.Unverified, "property-unreadable", "attachment-", "embedded-", "recipient-row-omitted", "delivery-time-invalid", "reply-entries-invalid", "message-codepage-invalid", "smime-");
            return default;
        }
    }

    private string? Text(int id) => Read(() => _pc.GetStringProperty((PropertyID)id));
    private int? Number(int id) => Read(() => _pc.GetInt32Property((PropertyID)id));
    private DateTimeOffset? Time(int id) => Read(() => _pc.GetDateTimeProperty((PropertyID)id)) is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
    private byte[]? Bytes(int id) => Read(() => id == 0x1013 ? Writing.NullCharacters.Html(_pc) : _pc.GetBytesProperty((PropertyID)id));

    // Regex.Replace(value, @"\s+", " ").Trim(), which was a tenth of the comparison.
    internal static string Collapse(string? value)
    {
        ReadOnlySpan<char> text = (value ?? "").AsSpan().Trim();
        return value is not null && text.Length == value.Length && Fits(text) ? value : Collapse(text);
    }
    private static bool Fits(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++) if (char.IsWhiteSpace(text[i]) && (text[i] != ' ' || char.IsWhiteSpace(text[i + 1]))) return false;
        return true;
    }
    private static string Collapse(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        if (Fits(text)) return text.ToString();
        var result = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
            if (!char.IsWhiteSpace(text[i])) result.Append(text[i]);
            else if (!char.IsWhiteSpace(text[i - 1])) result.Append(' ');
        return result.ToString();
    }
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The fields of a block of internet headers, unfolded. It ends at the first blank line.</summary>
    /// <param name="odd">Only the lines that are no fields, each with an empty name.</param>
    /// <param name="only">Only the fields with this name.</param>
    internal static List<(string Name, string Value)> Split(string? block, bool odd = false, string? only = null)
    {
        // Exchange writes 30 KB for a mail, and this is asked several times for each. So nothing is copied that is not wanted.
        var fields = new List<(string Name, string Value)>();
        string text = block ?? "";
        ReadOnlySpan<char> rest = text.AsSpan().TrimStart("\r\n");
        string? name = null;                            // of the field that is being read; null: not one that is wanted
        int from = 0, length = 0;                       // its first line in the block
        StringBuilder? more = null;                     // the whole value when it has more than one line
        bool any = false;
        while (rest.Length > 0)
        {
            int end = rest.IndexOfAny('\r', '\n'), start = text.Length - rest.Length;
            ReadOnlySpan<char> line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + (rest[end] == '\r' && end + 1 < rest.Length && rest[end + 1] == '\n' ? 2 : 1))..];
            if (line.Length == 0)
            {
                if (any) break;
                continue;
            }
            if (line[0] is ' ' or '\t')
            {
                if (name is not null) (more ??= new StringBuilder().Append(text, from, length)).Append(' ').Append(line);
                continue;
            }
            if (odd && !any && StoredHeaders.IsPreamble(line)) continue;
            Finish();
            any = true;
            // A line that is no field ends the one before it, so what follows is not its continuation.
            int named = line.IndexOfAnyExceptInRange('!', '~') is >= 0 and var other ? other : line.Length;
            if (line[..named].IndexOf(':') is >= 0 and var colon) named = colon;
            int at = named;
            while (at < line.Length && line[at] is ' ' or '\t') at++;
            bool isField = named > 0 && at < line.Length && line[at] == ':';
            if (isField == odd || only is not null && !line[..named].Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            name = isField ? line[..named].ToString() : "";
            (from, length) = isField ? (start + at + 1, line.Length - at - 1) : (start, line.Length);
        }
        Finish();
        return fields;

        void Finish()
        {
            if (name is not null) fields.Add((name, Collapse(more is null ? text.AsSpan(from, length) : more.ToString())));
            (name, more) = (null, null);
        }
    }

    private string? Stored(string name) => _stored.FirstOrDefault(f => Same(f.Name, name)).Value;
    private string RawValue(Header header) => Collapse(_asWritten.GetValueOrDefault(header) ?? Encoding.UTF8.GetString(header.RawValue));

    // The original is in the character sets of its writer, some without a name or with a wrong one. The mail in Outlook
    // must have the text that the import finds in them. What we write ourselves needs none of this.
    private void ReadAsImport()
    {
        MalformedType.Repair(mime);
        foreach (Header header in mime.Headers.Concat(mime.Body?.Headers ?? Enumerable.Empty<Header>())) _asWritten[header] = MimeMessageMapper.DecodeHeaderBytes(header.RawValue);
        HeaderText.Repair(mime);
    }
    // Then the bytes in the file are proven already, and an odd field counts as the import reads it, not only as we would.
    private bool Proven => exact || asSource;
    private readonly Dictionary<Header, string> _asWritten = new(ReferenceEqualityComparer.Instance);
    private string TextOf(TextPart part) => Proven ? BodyMapper.Decode(part) : LineEnds.TextOf(part);
    private string? Written(string name) => mime.Headers.FirstOrDefault(h => Same(h.Field, name)) is { } header ? RawValue(header) : null;

    // ---- fields ----------------------------------------------------------------------------------------

    private void Fields()
    {
        string subject = Text(0x0037) ?? "";
        if (subject.StartsWith('\u0001') && subject.Length > 1) subject = subject[2..];
        // A header field is one line.
        subject = subject.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        // The library trims the decoded value, and spaces inside encoded words belong to the subject.
        Header? field = mime.Headers.FirstOrDefault(h => h.Id == HeaderId.Subject);
        // The space or tab at the start of the next line stands for one space, for the import too.
        string line = field is null ? "" : Regex.Replace(Regex.Replace(Encoding.UTF8.GetString(field.RawValue), "\r?\n[ \t]", " "), "\r?\n", "");
        string written = Decoded(line.Trim(' ', '\t'));
        static string Decoded(string value) => Rfc2047.DecodeText(Encoding.UTF8.GetBytes(value));
        // An original can have more spaces around the text than the one after the colon, and the PST has them too.
        written = Regex.Replace(written, "\r\n|\r|\n", " ");
        string whole = Decoded(line.StartsWith(' ') ? line[1..] : line);
        if (written != subject && whole != subject && !(Stored("Subject") is not null && StoredHeaders.IsSubject(whole, subject, _meeting && Read(() => (bool?)Writing.MeetingWriter.IsImported(message)) != true ? Text(0x0070) : null, _pc.GetBooleanProperty((PropertyID)0x3016) == true))) Lost(MboxReadback.Changed, "subject-encoding-inferred");
        
        Ids(0x1035, "Message-ID", MimeMessageMapper.ParseMessageId);
        // Outlook keeps the mail that asked for a receipt here, and the receipt has another field for it.
        if (_receipt && AskedOnly) { if (Collapse(Written("In-Reply-To")) != Collapse(Stored("In-Reply-To"))) Differs(MboxReadback.Changed); }
        else Ids(0x1042, "In-Reply-To", MimeMessageMapper.ParseInReplyTo);
        Ids(0x1039, "References", MimeMessageMapper.ParseReferences);

        DateTimeOffset? sent = Time(0x0039);
        if (!(Proven && sent is not null && MimeMessageMapper.ParseDate(mime) == sent)) Date("Date", sent);
        if (Time(0x0E06) is { } delivered && !IsAt("Delivery-Date", delivered) && !(Proven && (MimeMessageMapper.ParseReceivedDate(mime) ?? MimeMessageMapper.ParseDate(mime)) == delivered))
        {
            // The import takes the time of the last server, and only without one that of this field.
            if (!Received().Any(hop => (delivered - hop).Duration() <= TimeSpan.FromMinutes(1)) &&
                (MimeMessageMapper.HadHop(mime) || Written("Delivery-Date") is not null || delivered.ToUnixTimeSeconds() != sent?.ToUnixTimeSeconds())) Lost(MboxReadback.Changed, "stored-value-unverified");
        }
        var expiry = Time(0x0015);
        var dates = mime.Headers.Where(h => Same(h.Field, "Expires") || Same(h.Field, "Expiry-Date")).ToList();
        // The import takes the first one that is a date, and a PST can hold none before 1601.
        DateTimeOffset? until = null;
        foreach (Header h in dates.DistinctBy(h => Same(h.Field, "Expires")).OrderBy(h => Same(h.Field, "Expiry-Date")))
            if (until is null && MailDate.Read(h.Value)?.Time is { } date) until = date.Year < 1601 ? new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero) : date;
        if (until?.ToUnixTimeSeconds() != expiry?.ToUnixTimeSeconds() && expiry is not null && dates.Exists(h => MailDate.Says(h.Value, expiry.Value))) until = expiry;
        if (expiry is null && dates.Count > 0 && StoredHeaders.HasOnlyNewExpiry(dates)) until = null;      // the export has said so
        if (until?.ToUnixTimeSeconds() != expiry?.ToUnixTimeSeconds() || (dates.Count > 0 && expiry is null && Stored("Expires") is null && Stored("Expiry-Date") is null)) Differs(MboxReadback.Changed);

        if (Number(0x0017) is { } importance)
        {
            if (importance != Level() && !(Proven && importance == StoredHeaders.ImportanceOf(mime.Headers.ToList()))) Differs(MboxReadback.Changed);
            if (names.Priority is { } mark && Number(mark) is { } priority && Writing.PstWriter.Agrees(priority, importance) && (StoredHeaders.PriorityOf(mime.Headers) ?? 3) != priority) Differs(MboxReadback.Changed);
        }
        if (Number(0x0036) is >= 1 and <= 3 and var sensitivity && !Same(Written("Sensitivity"), sensitivity switch { 1 => "Personal", 2 => "Private", _ => "Company-Confidential" }))
            Differs(MboxReadback.Changed);
        bool unknown = AsksForReceipt() is null && Stored("Disposition-Notification-To") is not null;
        if (unknown) Lost(MboxReadback.Changed, "receipt-state-unknown");
        bool draft = ((Number(0x0E07) ?? 0) & 8) != 0, inSettings = draft && Stored("Disposition-Notification-To") is null && Setting(Stored("X-Mozilla-Draft-Info"), "receipt") > 0;
        if ((AsksForReceipt() == true && !inSettings || unknown || ReceiptHandled()) != (Written("Disposition-Notification-To") is not null)) Differs(MboxReadback.Changed);
        // A draft of Thunderbird asks for these only with its settings.
        if (draft)
            foreach (var (name, id) in new[] { ("receipt", 0x0029), ("DSN", 0x0023) })
                if (Setting(Written("X-Mozilla-Draft-Info"), name) > 0 != (Read(() => _pc.GetBooleanProperty((PropertyID)id)) ?? Setting(Stored("X-Mozilla-Draft-Info"), name) > 0)) Differs(MboxReadback.Changed);
    }

    private static int Setting(string? info, string name) => (info ?? "").Split(';').Select(p => p.Trim().Split('=')).FirstOrDefault(p => p.Length == 2 && Same(p[0], name)) is { } said && int.TryParse(said[1], out int number) ? number : 0;
    private static string OtherSettings(string? info) => string.Join(';', (info ?? "").Split(';').Select(p => p.Trim()).Where(p => !p.StartsWith("receipt=", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("DSN=", StringComparison.OrdinalIgnoreCase)));

    private bool MarkedAsDraft() => names.Draft is ushort draft && Read(() => _pc.GetBooleanProperty((PropertyID)draft)) == true;
    private bool? AsksForReceipt() => Read(() => _pc.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested));
    private bool ReceiptHandled() => AsksForReceipt() == false && ((Number(0x0E07) ?? 0) & 8) == 0 && Stored("Received") is not null && Stored("Disposition-Notification-To") is not null;

    private void Ids(int property, string field, Func<MimeMessage, string?> import)
    {
        string? value = Text(property);
        if (Proven && (value ?? "") == (import(mime) ?? "")) return;
        if (string.IsNullOrWhiteSpace(value)) value = Stored(field);
        string stored = Collapse(value?.Replace("><", "> <")), written = Collapse(Written(field)?.Replace("><", "> <"));
        // Some programs store the IDs without brackets.
        if (stored != written && (stored.Contains('<') || string.Join(' ', stored.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(id => $"<{id}>")) != written)) Differs(MboxReadback.Changed);
    }

    private void Date(string field, DateTimeOffset? value)
    {
        if (value is { } time ? !IsAt(field, time) : Written(field) != Stored(field)) Differs(MboxReadback.Changed);
    }

    // The last server that wrote a time that can be read, now and by the versions before.
    private IEnumerable<DateTimeOffset> Received()
    {
        var fields = mime.Headers.Where(h => h.Id == HeaderId.Received).Select(h => h.Value).ToList();
        if (fields.Select(MailDate.OfHop).Select(d => MailDate.Read(d)?.Time).FirstOrDefault(d => d is not null) is { } hop) yield return hop;
        if (fields.Where(f => f.Contains(';')).Select(f => MailDate.Earlier(f[(f.LastIndexOf(';') + 1)..])).FirstOrDefault(d => d is not null) is { } earlier) yield return earlier;
    }

    private bool IsAt(string field, DateTimeOffset time) =>
        MailDate.Says(Written(field), time);

    // 0 low, 1 normal, 2 high. The first field that says something else than normal counts.
    // Thunderbird takes the last of the first two, and does not know the others.
    private int Level()
    {
        string[] own = mime.Headers.Where(h => Same(h.Field, "X-Priority") || Same(h.Field, "Priority")).Select(h => RawValue(h).ToLowerInvariant()).ToArray();
        int digit = own.Length == 0 ? -1 : own[^1].Where(c => c is >= '1' and <= '5').Order().FirstOrDefault('0') - '0';
        if (digit > 0) return digit < 3 ? 2 : digit > 3 ? 0 : 1;
        string word = own.Length > 0 && Regex.Match(own[^1], "non-urgent|urgent|high|normal|low") is { Success: true } said ? said.Value
            : Written("Importance") ?? Written("X-MSMail-Priority") ?? "";
        return word.Trim().ToLowerInvariant() switch { ['h', 'i', 'g', 'h', ..] or "urgent" => 2, ['l', 'o', 'w', ..] or "non-urgent" => 0, _ => 1 };
    }

    private void State()
    {
        int flags = Number(0x0E07) ?? 0, verb = Number(0x1081) ?? 0;
        bool replied = verb is 102 or 103;
        bool forwarded = verb == 104 || (replied && names.Forwarded is { } mark && Read(() => _pc.GetBooleanProperty((PropertyID)mark)) == true);
        int expected = (flags & 1) | (replied ? 2 : 0) | (Number(0x1090) == 2 ? 4 : 0) | (forwarded ? 0x1000 : 0);
        // An attached mail that had no state has none now, unless somebody gave it one.
        bool none = attached && (expected & ~1) == 0 && Written("X-Mozilla-Status") is null && Written("X-Mozilla-Status2") is null && Written("X-Mozilla-Keys") is null &&
            names.UnknownRead is { } unknown && Read(() => _pc.GetBooleanProperty((PropertyID)unknown)) == true;
        if (!none && (!int.TryParse(Written("X-Mozilla-Status"), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int status) || status != expected ||
            !int.TryParse(Written("X-Mozilla-Status2"), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int more) || more != (ReceiptHandled() ? 0x00800000 : 0))) Differs(MboxReadback.Changed);
        bool legacyDraft = Stored("X-Mozilla-Draft-Info") is not null && !MarkedAsDraft();
        if (((flags & 8) != 0 || legacyDraft) != (Written("X-Mozilla-Draft-Info") is not null)) Differs(MboxReadback.Changed);

        string[] keys = (Written("X-Mozilla-Keys") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // The name must be in the keyword itself, because the mail can be moved away from the table.
        var noted = OutlookCategories.TagIdentity.Read(names.Tags is { } note ? Text(note) : null);
        List<string> categories = OutlookCategories.TagIdentity.Exact(Categories(), noted).Distinct().ToList();
        var expectedKeys = categories.SelectMany(c => noted.Where(t => t.Name == c).Select(t => (c, t.Id)).Distinct().DefaultIfEmpty((c, null)));
        if (!keys.Select(k => (TagTable.NameOf(k), TagTable.IdOf(k))).SequenceEqual(expectedKeys)) Lost(MboxReadback.Changed, "category-");
    }

    private List<string> Categories() => names.Keywords is not { } id ? [] :
        Read(() => _pc.GetRecordByPropertyID((PropertyID)id) is { } record ? StoredText.Names(_pc, record, _pc.GetExternalRecordData(record)) : null) ?? [];

    // Every other stored field must be there, in its order and with its text. Nothing else may be.
    private void StoredFields()
    {
        // The body describes itself, the state is in the file format, and hidden recipients are never taken from here.
        string[] own = ["From", "Sender", "Reply-To", "To", "Cc", "Bcc", "Subject", "Date", "Message-ID", "In-Reply-To", "References", "Resent-Bcc",
            "MIME-Version", "Content-Type", "Content-Transfer-Encoding", "Content-Disposition", "Content-Length", "Content-MD5"];
        string[] marks = ["Importance", "X-Priority", "Priority", "X-MSMail-Priority", "Sensitivity"];
        if (mime.Headers[GmailLabels.Field] is { } labels)
        {
            if (mime.Headers[GmailLabels.History] != GmailLabels.Stamp(labels)) Differs(MboxReadback.Changed);
            marks = [.. marks, GmailLabels.History];
        }
        foreach (string field in new[] { "Expires", "Expiry-Date", "Disposition-Notification-To", "X-Mozilla-Draft-Info" })
            if (Stored(field) is not null && Stored(field) != Written(field))
            {
                // Our own mark proves that this is no draft any more. State() checks the current one.
                bool noDraft = Same(field, "X-Mozilla-Draft-Info") && Written(field) is null && MarkedAsDraft();
                // The requests of a draft can be other ones by now. Fields() looks at these.
                bool settings = Same(field, "X-Mozilla-Draft-Info") && ((Number(0x0E07) ?? 0) & 8) != 0 && OtherSettings(Stored(field)) == OtherSettings(Written(field));
                if (!noDraft && !settings) Lost(MboxReadback.Changed, "stored-value-unverified");
                if (settings || Written(field) is null || Same(field, "Expires") || Same(field, "Expiry-Date")) marks = [.. marks, field];
            }
        // A stored sender that is not the one of now stands under another name.
        var senders = AddressField.Mailboxes(mime, HeaderId.Sender).Select(a => a.Address).ToList();
        var lines = mime.Headers.Where(h => h.Id == HeaderId.Sender).Select(RawValue).ToList();
        var aside = _stored.Where(f => Same(f.Name, StoredHeaders.OtherSender) || Same(f.Name, "Sender") && f.Value.Trim().Length > 0 && !lines.Contains(f.Value) && !(senders.Exists(a => a.Length > 0 && f.Value.Contains(a, StringComparison.OrdinalIgnoreCase)) && Listed(f.Name).Count < 2)).Select(f => f.Value).ToList();
        if (!mime.Headers.Where(h => Same(h.Field, StoredHeaders.OtherSender)).Select(RawValue).SequenceEqual(aside)) Differs(MboxReadback.Changed);
        marks = [.. marks, StoredHeaders.OtherSender];
        // Of these a mail has one, and a program reads the first. What the others say must still be there.
        foreach (string field in new[] { "Subject", "Date", "Message-ID", "In-Reply-To", "References" })
        {
            var more = _stored.Where(f => Same(f.Name, field)).Skip(1).Select(f => f.Value).ToList();
            var there = mime.Headers.Where(h => Same(h.Field, field)).Skip(1).Select(RawValue).ToList();
            if (there.Count > 0 ? !there.SequenceEqual(more) : more.Count > 0 && !reported.Contains("stored-value-unverified")) Differs(MboxReadback.Changed);
        }
        string[] made = ["Disposition-Notification-To", "Expires", "X-Mozilla-Draft-Info", "Delivery-Date"];
        bool IsOwn(string name) => own.Contains(name, StringComparer.OrdinalIgnoreCase) || (name.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase) && !Same(name, "X-Mozilla-Draft-Info"));
        bool IsMark(string name) => marks.Contains(name, StringComparer.OrdinalIgnoreCase);
        bool IsContent(string name) => name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase);

        // The PST has another delivery time than its stored fields, and the current one counts.
        bool replaced = Stored("Delivery-Date") is { } old && Written("Delivery-Date") != old && Time(0x0E06) is { } delivered && IsAt("Delivery-Date", delivered);
        if (replaced) Lost(MboxReadback.Changed, "stored-value-unverified");

        // The parser hands over the Content fields with the body, away from their place among the others.
        InOrder(_stored.Where(f => !IsContent(f.Name)), mime.Headers);
        // Lines that are no fields. Outlook has them among its header fields as text.
        var odd = Split(_block, odd: true).Select(f => f.Value).Where(l => l != ":").ToList();
        var kept = MimeMessageMapper.InOriginalOrder(mime).Where(IsOdd).Select(h => Collapse(MimeMessageMapper.DecodeHeaderBytes(h.RawField) + (h.Field.Length == 0 ? ":" + MimeMessageMapper.DecodeHeaderBytes(h.RawValue) : "")))
            .Where(l => l != ":" && !l.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase)).ToList();
        // Before 0.4.0 the import left out the line of an mbox file in front of the fields. The original has it.
        if (!kept.SequenceEqual(odd) && !kept.SkipWhile(l => l.TrimStart('>').StartsWith("From ", StringComparison.Ordinal)).SequenceEqual(odd) && !(reported.Contains("transport-headers-omitted") && kept.TrueForAll(odd.Contains))) Differs(kept.Count > odd.Count ? MboxReadback.Added : MboxReadback.Changed);
        static bool IsOdd(Header header) => header.Field.Length == 0 || PartFields.IsNoField(header);
        // A signed or encrypted body brings its own.
        if (!IsSecure) InOrder(_stored.Where(f => IsContent(f.Name)), mime.Body?.Headers ?? new HeaderList());

        void InOrder(IEnumerable<(string Name, string Value)> stored, IEnumerable<Header> written)
        {
            var expected = stored.Where(f => !IsOwn(f.Name) && !IsMark(f.Name) && !(replaced && Same(f.Name, "Delivery-Date"))).ToList();
            int at = 0;
            foreach (Header header in written)
            {
                if (ReferenceEquals(header, _values)) continue;
                if (IsOdd(header)) continue;
                if (IsOwn(header.Field) || IsMark(header.Field) || (replaced && Same(header.Field, "Delivery-Date"))) continue;
                if (at < expected.Count && Same(expected[at].Name, header.Field) && expected[at].Value == RawValue(header)) { at++; continue; }
                if (IsContent(header.Field) || (made.Contains(header.Field, StringComparer.OrdinalIgnoreCase) && Stored(header.Field) is null)) continue;
                if (Same(header.Field, "X-Outlook-Other-Recipient")) continue;   // People() looks at these
                Differs(expected.Any(f => Same(f.Name, header.Field)) ? MboxReadback.Changed : MboxReadback.Added);
            }
            if (at < expected.Count) Differs(MboxReadback.Changed);
        }
    }

    // ---- people ----------------------------------------------------------------------------------------

    private sealed record Person(string Address, string Name);

    // Only a quoted name before the @ can have a space.
    private static bool HasDomain(string? address) => address?.Contains('@') == true && !address.StartsWith('/') &&
        !Regex.Replace(address, """^"([^"\\]|\\.)*"(?=@)""", "").Any(char.IsWhiteSpace);

    // The address on the internet, from the values the PST has for one person. An Exchange or fax address is none.
    private static string? AddressOf(string? address, string? type, params string?[] others) =>
        HasDomain(address) ? address : others.FirstOrDefault(HasDomain) ??
        (string.IsNullOrWhiteSpace(address) || address.Contains('/') || address.Contains(':') || address.Any(char.IsWhiteSpace) || !(string.IsNullOrWhiteSpace(type) || Same(type, "SMTP")) ? null : address);

    // ---- bytes -----------------------------------------------------------------------------------------

    // Outlook keeps signed or encrypted mail as one file. The mail is that file, and its bytes must be the same.
    private bool IsSecure => Text(0x001A)?.StartsWith("IPM.Note.SMIME", StringComparison.OrdinalIgnoreCase) == true;
    private bool SecureBody()
    {
        if (!IsSecure || reported.Any(r => r.StartsWith("smime-", StringComparison.Ordinal) && r != "smime-headers-ignored")) return false;
        if (Read(() => message.GetAttachmentObject(0)?.PC) is not { } pc || Read(() => pc.GetRecordByPropertyID(PropertyID.PidTagAttachData)) is not { } data) return false;
        if (mime.Body is MimePart encrypted)
        {
            if (Read(() => HashOf(pc, data)) is not { } hash || !Hash(encrypted).AsSpan().SequenceEqual(hash)) Differs(MboxReadback.Changed);
            return true;
        }
        if (mime.Body is null) { Differs(MboxReadback.Omitted); return true; }
        using var written = new LineHash(skipHeaders: true);
        mime.Body.WriteTo(LineEnds.CrLf, written, token);
        byte[]? original = Read(() =>
        {
            using Stream s = pc.OpenExternalRecordData(data);
            return HashLines(s, skipHeaders: true);
        });
        if (!written.Finish().AsSpan().SequenceEqual(original)) Differs(MboxReadback.Changed);
        return true;
    }

    private static byte[] HashOf(PropertyContext pc, PropertyContextRecord data)
    {
        using Stream s = pc.OpenExternalRecordData(data);
        return SHA256.HashData(s);
    }

    private byte[] LinesOf(MimeEntity part)
    {
        using var hash = new LineHash(false);
        part.WriteTo(LineEnds.CrLf, hash, token);
        return hash.Finish();
    }

    private byte[] LinesOf(IMimeContent content)
    {
        using var hash = new LineHash(false);
        content.DecodeTo(hash, token);
        return hash.Finish();
    }

    private byte[] LinesOfFile(MessagePart mail)
    {
        using var hash = new LineHash(false);
        SourceParser.WriteTo(mail, hash);
        return hash.Finish();
    }

    private static byte[] HashLines(Stream source, bool skipHeaders = false)
    {
        using var hash = new LineHash(skipHeaders);
        source.CopyTo(hash);
        return hash.Finish();
    }
}
