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
using MimeKit;
using MimeKit.Tnef;
using MimeKit.Utils;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Compares one mail in a PST, read from its raw properties, with the mail in the finished mbox file.
/// A value that is damaged in the PST is unverified unless the export already reported it.
/// </summary>
/// <param name="reported">Codes of the issues that the export recorded for this mail.</param>
internal sealed class MailComparison(MessageObject message, MimeMessage mime, MailComparison.Names names, IReadOnlyCollection<string> reported,
    CancellationToken token, bool attached = false)
{
    internal sealed record Names(ushort? Keywords, ushort? Layout, ushort? Forwarded)
    {
        internal static Names Of(PSTFile pst)
        {
            ushort? Id(string name)
            {
                try { return PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, name); }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
            }
            return new(Id("Keywords"), Id(BodyLayout.PropertyName), Id(Writing.PstWriter.ForwardedMarker));
        }
    }

    private readonly PropertyContext _pc = message.PC;
    private readonly HashSet<string> _found = new();
    private List<(string Name, string Value)> _stored = [];

    internal IReadOnlyCollection<string> Run()
    {
        _stored = Split(Text(0x007D));
        Fields();
        if (!attached) State();
        People();
        StoredFields();
        // Crafted content that is shared many times. The mail is incomplete already, and reading on could take forever.
        if (reported.Contains("shared-content-limit")) return _found;
        if (!SecureBody()) Parts();
        return _found;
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
    private byte[]? Bytes(int id) => Read(() => _pc.GetBytesProperty((PropertyID)id));

    private static string Collapse(string? value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The fields of a block of internet headers, unfolded. It ends at the first blank line.</summary>
    internal static List<(string Name, string Value)> Split(string? block)
    {
        var fields = new List<(string Name, StringBuilder Value)>();
        foreach (string line in Regex.Split((block ?? "").TrimStart('\r', '\n'), "\r\n|\r|\n"))
        {
            if (line.Length == 0)
            {
                if (fields.Count > 0) break;
                continue;
            }
            if (line[0] is ' ' or '\t') { if (fields.Count > 0) fields[^1].Value.Append(' ').Append(line); continue; }
            Match m = Regex.Match(line, @"^([!-9;-~]+)[ \t]*:");
            // A line that is no field ends the one before it, so what follows is not its continuation.
            fields.Add(m.Success ? (m.Groups[1].Value, new StringBuilder(line, m.Length, line.Length - m.Length, 0)) : ("", new StringBuilder()));
        }
        fields.RemoveAll(f => f.Name.Length == 0);
        return fields.ConvertAll(f => (f.Name, Collapse(f.Value.ToString())));
    }

    private string? Stored(string name) => _stored.FirstOrDefault(f => Same(f.Name, name)).Value;
    private static string RawValue(Header header) => Collapse(Encoding.UTF8.GetString(header.RawValue));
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
        string written = field is null ? "" : Rfc2047.DecodeText(Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(field.RawValue), "\r?\n", "").Trim(' ', '\t')));
        if (written != subject) Lost(MboxReadback.Changed, "subject-encoding-inferred");
        
        Ids(0x1035, "Message-ID");
        Ids(0x1042, "In-Reply-To");
        Ids(0x1039, "References");

        DateTimeOffset? sent = Time(0x0039);
        Date("Date", sent);
        if (Time(0x0E06) is { } delivered && !IsAt("Delivery-Date", delivered))
        {
            // The import takes the time of the last server, and only without one that of this field.
            if (Received() is { } hop ? (delivered - hop).Duration() > TimeSpan.FromMinutes(1)
                : Written("Delivery-Date") is not null || delivered.ToUnixTimeSeconds() != sent?.ToUnixTimeSeconds()) Lost(MboxReadback.Changed, "stored-value-unverified");
        }
        if (Time(0x0015) is { } expires && !IsAt("Expires", expires) && !IsAt("Expiry-Date", expires)) Differs(MboxReadback.Changed);

        if (Number(0x0017) is { } importance)
        {
            int main = Level("Importance", "X-Priority"), all = Level("Importance", "X-Priority", "Priority", "X-MSMail-Priority");
            if (importance != main && (main != 1 || importance != all)) Differs(MboxReadback.Changed);
        }
        if (Number(0x0036) is >= 1 and <= 3 and var sensitivity && !Same(Written("Sensitivity"), sensitivity switch { 1 => "Personal", 2 => "Private", _ => "Company-Confidential" }))
            Differs(MboxReadback.Changed);
        if (Read(() => _pc.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested)) == true && Written("Disposition-Notification-To") is null) Differs(MboxReadback.Changed);
    }

    private void Ids(int property, string field)
    {
        string? value = Text(property);
        if (string.IsNullOrWhiteSpace(value)) value = Stored(field);
        string stored = Collapse(value?.Replace("><", "> <")), written = Collapse(Written(field)?.Replace("><", "> <"));
        // Some programs store the IDs without brackets.
        if (stored != written && (stored.Contains('<') || string.Join(' ', stored.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(id => $"<{id}>")) != written)) Differs(MboxReadback.Changed);
    }

    private void Date(string field, DateTimeOffset? value)
    {
        if (value is { } time ? !IsAt(field, time) : Written(field) != Stored(field)) Differs(MboxReadback.Changed);
    }

    // The last server that wrote a time that can be read.
    private DateTimeOffset? Received()
    {
        foreach (string value in mime.Headers.Where(h => h.Id == HeaderId.Received).Select(h => h.Value))
            if (value.LastIndexOf(';') is >= 0 and var at && DateUtils.TryParse(value[(at + 1)..], out DateTimeOffset time) && time != DateTimeOffset.MinValue) return time;
        return null;
    }

    private bool IsAt(string field, DateTimeOffset time) =>
        DateUtils.TryParse(Written(field) ?? "", out DateTimeOffset written) && written.ToUnixTimeSeconds() == time.ToUnixTimeSeconds();

    // 0 low, 1 normal, 2 high. The first field that says something else than normal counts.
    private int Level(params string[] fields) => mime.Headers.Where(h => fields.Contains(h.Field, StringComparer.OrdinalIgnoreCase)).Select(h => RawValue(h).ToLowerInvariant() switch
    {
        ['1' or '2', ..] or ['h', 'i', 'g', 'h', ..] or "urgent" => 2,
        ['4' or '5', ..] or ['l', 'o', 'w', ..] or "non-urgent" => 0,
        _ => 1,
    }).FirstOrDefault(level => level != 1, 1);

    private void State()
    {
        int flags = Number(0x0E07) ?? 0, verb = Number(0x1081) ?? 0;
        bool replied = verb is 102 or 103;
        bool forwarded = verb == 104 || (replied && names.Forwarded is { } mark && Read(() => _pc.GetBooleanProperty((PropertyID)mark)) == true);
        int expected = (flags & 1) | (replied ? 2 : 0) | (Number(0x1090) == 2 ? 4 : 0) | (forwarded ? 0x1000 : 0);
        if (!int.TryParse(Written("X-Mozilla-Status"), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int status) || status != expected ||
            !int.TryParse(Written("X-Mozilla-Status2"), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int more) || more != 0) Differs(MboxReadback.Changed);
        if ((flags & 8) != 0 && Written("X-Mozilla-Draft-Info") is null) Differs(MboxReadback.Changed);

        string[] keys = (Written("X-Mozilla-Keys") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<string> categories = Categories().Distinct().ToList();
        // The keyword is all that the file has, so another spelling is another name.
        if (!keys.SequenceEqual(categories)) Lost(MboxReadback.Changed, "category-");
    }

    private List<string> Categories() => names.Keywords is not { } id ? [] :
        Read(() => _pc.GetRecordByPropertyID((PropertyID)id) is { } record ? PropertyContext.DeserializeMultiString(_pc.GetExternalRecordData(record)) : null) ?? [];

    // Every other stored field must be there, in its order and with its text. Nothing else may be.
    private void StoredFields()
    {
        // The body describes itself, the state is in the file format, and hidden recipients are never taken from here.
        string[] own = ["From", "Sender", "Reply-To", "To", "Cc", "Bcc", "Subject", "Date", "Message-ID", "In-Reply-To", "References", "Resent-Bcc",
            "MIME-Version", "Content-Type", "Content-Transfer-Encoding", "Content-Disposition", "Content-Length", "Content-MD5"];
        string[] marks = ["Importance", "X-Priority", "Priority", "X-MSMail-Priority", "Sensitivity"];
        string[] made = ["Disposition-Notification-To", "Expires", "X-Mozilla-Draft-Info", "Delivery-Date"];
        bool IsOwn(string name) => own.Contains(name, StringComparer.OrdinalIgnoreCase) || (name.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase) && !Same(name, "X-Mozilla-Draft-Info"));
        bool IsMark(string name) => marks.Contains(name, StringComparer.OrdinalIgnoreCase);
        bool IsContent(string name) => name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase);

        // The PST has another delivery time than its stored fields, and the current one counts.
        bool replaced = Stored("Delivery-Date") is { } old && Written("Delivery-Date") != old && Time(0x0E06) is { } delivered && IsAt("Delivery-Date", delivered);
        if (replaced) Lost(MboxReadback.Changed, "stored-value-unverified");

        // The parser hands over the Content fields with the body, away from their place among the others.
        InOrder(_stored.Where(f => !IsContent(f.Name)), mime.Headers);
        // A signed or encrypted body brings its own.
        if (!IsSecure) InOrder(_stored.Where(f => IsContent(f.Name)), mime.Body?.Headers ?? new HeaderList());

        void InOrder(IEnumerable<(string Name, string Value)> stored, IEnumerable<Header> written)
        {
            var expected = stored.Where(f => !IsOwn(f.Name) && !IsMark(f.Name) && !(replaced && Same(f.Name, "Delivery-Date"))).ToList();
            int at = 0;
            foreach (Header header in written)
            {
                if (IsOwn(header.Field) || IsMark(header.Field) || (replaced && Same(header.Field, "Delivery-Date"))) continue;
                if (at < expected.Count && Same(expected[at].Name, header.Field) && expected[at].Value == RawValue(header)) { at++; continue; }
                if (IsContent(header.Field) || (made.Contains(header.Field, StringComparer.OrdinalIgnoreCase) && Stored(header.Field) is null)) continue;
                Differs(expected.Any(f => Same(f.Name, header.Field)) ? MboxReadback.Changed : MboxReadback.Added);
            }
            if (at < expected.Count) Differs(MboxReadback.Changed);
        }
    }

    // ---- people ----------------------------------------------------------------------------------------

    private sealed record Person(string Address, string Name);

    private static bool HasDomain(string? address) => address?.Contains('@') == true && !address.StartsWith('/') && !address.Any(char.IsWhiteSpace);

    // The address on the internet, from the values the PST has for one person. An Exchange or fax address is none.
    private static string? AddressOf(string? address, string? type, params string?[] others) =>
        HasDomain(address) ? address : others.FirstOrDefault(HasDomain) ??
        (string.IsNullOrWhiteSpace(address) || address.Contains('/') || address.Contains(':') || address.Any(char.IsWhiteSpace) || !(string.IsNullOrWhiteSpace(type) || Same(type, "SMTP")) ? null : address);

    private void People()
    {
        string? authorName = Text(0x0042), senderName = Text(0x0C1A);
        string? author = AddressOf(Text(0x0065), Text(0x0064), Text(0x5D02));
        string? sender = AddressOf(Text(0x0C1F), Text(0x0C1E), Text(0x5D01));
        bool nobody = string.IsNullOrWhiteSpace(authorName) && string.IsNullOrWhiteSpace(Text(0x0065));

        List<Person> from = author is not null ? [new(author, authorName ?? "")] : FromStored("From");
        if (from.Count == 0 && nobody && sender is not null) from = [new(sender, senderName ?? "")];
        if (from.Count == 0 && !nobody) Lost(MboxReadback.Address, "address-reconstruction-failed", "sender-omitted");
        else if (author is null && from.Count > 0 && !string.IsNullOrWhiteSpace(authorName) && !from.Any(p => Same(p.Name, authorName) || Same(p.Address, authorName)))
            Lost(MboxReadback.Address, "stored-value-unverified");
        Check(mime.From, from);

        bool same = Same(OnWire(sender), OnWire(from.FirstOrDefault()?.Address));
        List<Person> written = mime.Sender is null ? [] : PeopleOf(new InternetAddressList { mime.Sender });
        if (sender is null)
        {
            if (written.Count == 0 && !string.IsNullOrWhiteSpace(senderName) && !Same(senderName, authorName) && !(nobody && from.Count > 0)) Lost(MboxReadback.Address, "sender-omitted");
            // Only the stored fields can have given this sender. The PST must not name someone else.
            if (written.Count > 0 && !(string.IsNullOrWhiteSpace(senderName) && string.IsNullOrWhiteSpace(Text(0x0C1F))) &&
                (string.IsNullOrWhiteSpace(senderName) || (!Same(written[0].Name, senderName) && !Same(written[0].Address, senderName)))) Differs(MboxReadback.Address);
        }
        else if (!same || written.Count > 0) Compare(written, [new(sender, senderName ?? "")]);

        var rows = new List<(int Kind, Person? Who)>();
        for (int i = 0, count = Read(() => (int?)message.RecipientCount) ?? 0; i < count; i++)
        {
            int row = i;
            var table = message.RecipientsTable;
            string? Column(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypString) ? table.GetStringProperty(row, (PropertyID)id) : null;
            if (Read(() =>
            {
                string? address = Column(0x3003), type = Column(0x3002), name = Column(0x3001), smtp = Column(0x39FE);
                string? who = AddressOf(address, type, smtp);
                // Outlook keeps an address that was typed but never looked up as the name.
                if (who is null && string.IsNullOrWhiteSpace(address) && string.IsNullOrWhiteSpace(type) && HasDomain(name)) who = name;
                int kind = table.ContainsPropertyColumn(PropertyID.PidTagRecipientType, PropertyTypeName.PtypInteger32) ? (table.GetInt32Property(row, PropertyID.PidTagRecipientType) ?? 0) & 0xFF : -1;
                return Tuple.Create(kind, who is null ? null : new Person(who, name ?? ""));
            }) is { } found) rows.Add((found.Item1, found.Item2));
        }
        if (rows.Any(r => r.Kind is < 0 or > 3 || (r.Kind > 0 && r.Who is null))) Lost(MboxReadback.Address, "address-reconstruction-failed", "recipient-");
        foreach (var (kind, field, list) in new[] { (1, "To", mime.To), (2, "Cc", mime.Cc), (3, "Bcc", mime.Bcc) })
        {
            List<Person> people = rows.Where(r => r.Kind == kind).Select(r => r.Who).OfType<Person>().ToList();
            // Only a PST without this information leaves it to the stored fields, and never for hidden recipients.
            if (people.Count == 0 && kind != 3 && (rows.Count == 0 || rows.Any(r => r.Kind == kind))) people = FromStored(field);
            if (rows.Count == 0 && people.Count > 0) Lost(MboxReadback.Address, "stored-value-unverified");
            Check(list, people);
        }

        List<Person>? reply = Bytes(0x004F) is { Length: > 0 } entries ? ReplyTo(entries) : null;
        Check(mime.ReplyTo, reply ?? FromStored("Reply-To"));
    }

    private List<Person> FromStored(string field) =>
        Stored(field) is { } value && InternetAddressList.TryParse(Encoding.UTF8.GetBytes(value), out var list)
            ? PeopleOf(list).Where(p => AddressOf(p.Address, null) is not null).ToList() : [];

    private static List<Person> PeopleOf(InternetAddressList list) => list.Mailboxes.Select(m => new Person(m.Address, m.Name ?? "")).ToList();

    private void Check(InternetAddressList written, List<Person> expected) => Compare(PeopleOf(written), expected);

    // The import stores the address as the name when there is none, as Outlook does.
    private void Compare(List<Person> written, List<Person> expected)
    {
        static string Name(Person p) => Same(OnWire(p.Name), OnWire(p.Address)) ? "" : Collapse(p.Name);
        if (!written.Select(p => (OnWire(p.Address), Name(p))).SequenceEqual(expected.Select(p => (OnWire(p.Address), Name(p))))) Differs(MboxReadback.Address);
    }

    private static readonly IdnMapping Idn = new() { AllowUnassigned = true };

    // Mail writes a domain with letters outside ASCII in its other spelling (RFC 5890). Both are the same domain.
    private static string OnWire(string? address)
    {
        int at = address?.LastIndexOf('@') ?? -1;
        if (at < 0 || Ascii.IsValid(address.AsSpan(at))) return address ?? "";
        try { return address![..(at + 1)] + Idn.GetAscii(address[(at + 1)..]); }
        catch (ArgumentException) { return address!; }
    }

    // FLATENTRYLIST ([MS-OXCDATA] 2.3.3) of one-off entries (2.2.5.1). Null when it holds anything else.
    private static List<Person>? ReplyTo(byte[] list)
    {
        var people = new List<Person>();
        for (int at = 8; at < list.Length;)
        {
            if (at + 28 > list.Length) return null;
            int size = BinaryPrimitives.ReadInt32LittleEndian(list.AsSpan(at)), start = at + 4;
            if (size < 24 || size > list.Length - start) return null;
            bool unicode = (list[start + 23] & 0x80) != 0;
            string[] parts = (unicode ? Encoding.Unicode : Encoding.Latin1).GetString(list, start + 24, size - 24).Split('\0');
            if (parts.Length < 3 || !Same(parts[1], "SMTP")) return null;
            // Without Unicode the code page of the name is not certain.
            people.Add(new(parts[2], unicode || parts[0].All(char.IsAscii) ? parts[0] : null!));
            at = start + (size + 3) / 4 * 4;
        }
        return people.Count == 0 || people.Any(p => p.Name is null) ? null : people;
    }

    // ---- parts -----------------------------------------------------------------------------------------

    private sealed record Piece(string Kind, string Text, string Name = "");
    private sealed record Leaf(MimeEntity Part, byte[]? Hash)
    {
        internal bool Used { get; set; }
        internal bool Marked => Part.ContentDisposition?.FileName is { Length: > 0 } || Part.ContentType.Name is { Length: > 0 } ||
            Same(Part.ContentDisposition?.Disposition, ContentDisposition.Attachment) || Part is not TextPart;
    }

    private static IEnumerable<MimeEntity> Leaves(MimeEntity? entity) => entity switch
    {
        null => [],
        Multipart group => group.SelectMany(Leaves),
        _ => [entity],
    };

    private void Parts()
    {
        string? layout = names.Layout is { } id ? Text(id) : null;
        List<Leaf> leaves = Leaves(mime.Body).Select(p => new Leaf(p, p is MimePart part && (layout is not null || p is not TextPart text || new Leaf(text, null).Marked) ? Hash(part) : null)).ToList();
        var fileNames = Files(leaves, layout is not null);
        Bodies(leaves.Where(l => !l.Used).Select(l => l.Part), layout, fileNames);
    }

    private byte[] Hash(MimePart part)
    {
        using var hash = SHA256.Create();
        using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write)) part.Content?.DecodeTo(stream, token);
        return hash.Hash!;
    }

    // Returns the names of the files as the PST has them.
    private List<string> Files(List<Leaf> leaves, bool arranged)
    {
        var fileNames = new List<string>();
        int lastInline = -1, lastOther = -1;
        for (int i = 0, count = Read(() => (int?)message.AttachmentCount) ?? 0; i < count; i++)
        {
            int index = i;
            if (Read(() => message.GetAttachmentObject(index)?.PC) is not { } pc)
            {
                Lost(MboxReadback.Omitted, "attachment-", "shared-content-limit", "property-unreadable");
                continue;
            }
            string? Part(int property) => Read(() => pc.GetStringProperty((PropertyID)property));
            var data = Read(() => pc.GetRecordByPropertyID(PropertyID.PidTagAttachData));
            string name = Part(0x3707) ?? Part(0x3704) ?? Part(0x3001) ?? "";
            if (data?.wPropType == PropertyTypeName.PtypObject && Read(() => pc.GetInt32Property(PropertyID.PidTagAttachMethod)) is null or 5)
            {
                AttachedMail(index, leaves);
                fileNames.Add(Part(0x3001) ?? name);
                continue;
            }
            if (data?.wPropType != PropertyTypeName.PtypBinary) { Lost(MboxReadback.Omitted, "attachment-"); continue; }
            fileNames.Add(name);
            string? type = Part(0x370E);
            if (Read(() => HashOf(pc, data)) is not { } hash) continue;
            bool mail = ContentType.TryParse(type ?? "", out ContentType? stated) && stated.IsMimeType("message", "rfc822");
            // Several files may be the same. The one with the right name is the one that is meant.
            Leaf? found = leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Part is MimePart p && l.Hash.AsSpan().SequenceEqual(hash) && p.FileName == name) ??
                leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Hash is not null && l.Hash.AsSpan().SequenceEqual(hash)) ??
                leaves.FirstOrDefault(l => !l.Used && l.Hash is not null && l.Hash.AsSpan().SequenceEqual(hash));
            if (found is null && mail)
            {
                byte[]? lines = Read(() => { using Stream s = pc.OpenExternalRecordData(data); return HashLines(s); });
                found = leaves.FirstOrDefault(l => !l.Used && l.Part is MessagePart { Message: { } m } && LinesOf(m).AsSpan().SequenceEqual(lines));
                if (found is not null) { found.Used = true; continue; }
            }
            if (found is null)
            {
                // A file of the same name is the same file with other bytes.
                found = leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Part is MimePart p && p.FileName == name && name.Length > 0);
                if (found is null) { Lost(MboxReadback.Omitted, "attachment-", "shared-content-limit"); continue; }
                found.Used = true;
                Differs(MboxReadback.Changed);
                continue;
            }
            found.Used = true;
            if (mail) continue;   // an incomplete mail kept as a file, which has its own warning
            Describe(pc, (MimePart)found.Part, name, stated, arranged);
            if (arranged) continue;
            int at = leaves.IndexOf(found);
            bool shown = Same(found.Part.ContentDisposition?.Disposition, ContentDisposition.Inline);
            if (at < (shown ? lastInline : lastOther)) Differs(MboxReadback.Changed);
            if (shown) lastInline = at; else lastOther = at;
        }
        return fileNames;
    }

    private void Describe(PropertyContext pc, MimePart part, string name, ContentType? type, bool arranged)
    {
        string? Part(int property) => Read(() => pc.GetStringProperty((PropertyID)property));
        string? id = Part(0x3712), place = Part(0x3713), charset = Part(0x371B);
        bool madeUp = arranged && id?.EndsWith(BodyLayout.GeneratedId, StringComparison.Ordinal) == true;
        bool hidden = Read(() => pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)) == true || ((Read(() => pc.GetInt32Property(PropertyID.PidTagAttachFlags)) ?? 0) & 4) != 0;
        // The arrangement says when a mail had no name for a file. The one in the PST was made up.
        if ((part.FileName ?? "") != name && !(arranged && string.IsNullOrEmpty(part.FileName))) Differs(MboxReadback.Changed);
        if (type is not null && !type.IsMimeType(part.ContentType.MediaType, part.ContentType.MediaSubtype)) Differs(MboxReadback.Changed);
        if (!string.IsNullOrWhiteSpace(charset) && type?.IsMimeType("text", "*") == true && !Same(part.ContentType.Charset, type.Charset ?? charset)) Differs(MboxReadback.Changed);
        if (!madeUp && (id ?? "").Trim().Trim('<', '>') != (part.ContentId ?? "")) Lost(MboxReadback.Changed, "content-id-omitted");
        if (Collapse(place) != Collapse(part.ContentLocation?.OriginalString)) Lost(MboxReadback.Changed, "content-location-omitted");
        bool attachment = Same(part.ContentDisposition?.Disposition, ContentDisposition.Attachment);
        if (!arranged && (hidden ? attachment : !attachment && string.IsNullOrWhiteSpace(id))) Differs(MboxReadback.Changed);
    }

    private void AttachedMail(int index, List<Leaf> leaves)
    {
        var inner = Read(() => message.GetAttachmentObject(index).AttachedNode is { } node
            ? new MessageObject(new PSTNode(message.File, node.SubnodeID, node.DataTree, node.SubnodeBTree)) : throw new InvalidDataException("missing node"));
        string? type = inner is null ? null : Read(() => inner.PC.GetStringProperty(PropertyID.PidTagMessageClass));
        // The changed days of a repeated meeting are stored this way. They are no attached mails.
        if (Same(type, ModifiedAppointmentInstance.RecurringAppointmentExceptionMessageClass)) return;
        Leaf? found = leaves.FirstOrDefault(l => !l.Used && l.Part is MessagePart);
        if (inner is null || found is null) { Lost(MboxReadback.Omitted, "embedded-", "attached-email-fallback", "shared-content-limit", "attachment-"); return; }
        found.Used = true;
        var comparison = new MailComparison(inner, ((MessagePart)found.Part).Message, names, reported, token, attached: true);
        _found.UnionWith(comparison.Run());
        // An attached mail has no place for these.
        if (comparison.Categories().Count > 0 || comparison.Number(0x1090) is > 0 || comparison.Number(0x1081) is >= 102 and <= 104) Lost(MboxReadback.Omitted, "attached-state-omitted");
    }

    private void Bodies(IEnumerable<MimeEntity> rest, string? layout, List<string> fileNames)
    {
        string? plain = Text(0x1000), html = null;
        if (Read(() => _pc.GetRecordByPropertyID(PropertyID.PidTagHtml)) is { } record)
            html = record.wPropType == PropertyTypeName.PtypString ? Text(0x1013) : Decode(Bytes(0x1013) ?? [], Number(0x3FDE));
        bool shared = false;
        if (Read(() => _pc.GetRecordByPropertyID(PropertyID.PidTagRtfCompressed)) is not null && string.IsNullOrEmpty(html) && Bytes(0x1009) is { } rtf)
        {
            if (string.IsNullOrWhiteSpace(plain))
            {
                // Only here the same conversion as in the export is used: nothing else says what the text must be.
                if (RtfBodyConverter.Convert(rtf, null, token) is not { } body) Lost(MboxReadback.Omitted, "rtf-");
                else if (string.IsNullOrEmpty(plain) || RtfBodyConverter.HasContent(body)) (plain, html, shared) = (body.Plain, body.Html, true);
            }
            else if (!IsPlainRtf(rtf)) Lost(MboxReadback.Omitted, "rtf-");   // the formatting (FID-018)
        }

        List<Piece> written = [];
        foreach (MimeEntity part in rest)
        {
            if (part is TextPart text) written.Add(new(part.ContentType.MimeType.ToLowerInvariant(), Unify(text.Text), text.FileName ?? ""));
            else Differs(MboxReadback.Added);
        }
        var pieces = new List<Piece>();
        if (plain is not null) pieces.Add(new("text/plain", Unify(plain)));
        if (html is not null) pieces.Add(new("text/html", Unify(html)));
        // Empty bodies show nothing, but an empty HTML mail is still an HTML mail.
        if (written.All(p => p.Text.Length == 0) && pieces.All(p => p.Text.Length == 0))
        {
            if (written.Count == 0 ? leavesNothing() : (written.Any(p => p.Kind == "text/html") != (html is not null))) Differs(MboxReadback.Changed);
            return;
        }
        List<Piece>? arranged = layout is null ? null : Arranged(layout, plain, html, fileNames);
        if (arranged is not null && Equal(written, arranged)) return;
        // The usual arrangement will do, unless the note holds something that the bodies do not have.
        bool more = layout is not null && (BodyLayout.MayHaveRaw(layout) || arranged?.Any(p => p.Name.Length > 0) == true);
        if (Equal(written, pieces) && !more) return;

        // Say whether text is missing, added or other.
        var wanted = more ? arranged ?? pieces : pieces;
        var left = Filled(wanted).ToList();
        int extra = Filled(written).Count(p => !left.Remove(p));
        string code = extra == 0 ? MboxReadback.Omitted : left.Count == 0 ? MboxReadback.Added : MboxReadback.Changed;
        Lost(code, shared ? "rtf-" : "alternative-omitted", "html-decoding-fallback", "html-codepage-unsupported");

        bool leavesNothing() => layout is null && mime.Body is null;
        static IEnumerable<Piece> Filled(IEnumerable<Piece> all) => all.Where(p => p.Text.Length > 0);
        static bool Equal(IEnumerable<Piece> a, IEnumerable<Piece> b) => Filled(a).SequenceEqual(Filled(b));
    }

    // The last line of an mbox part always ends, also when the text did not.
    private static string Unify(string text)
    {
        text = text.Replace("\r\n", "\n");
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    // The pieces that the note of the import lists. Text between them was made for Outlook. Null when the note no longer applies.
    private static List<Piece>? Arranged(string layout, string? plain, string? html, List<string> fileNames)
    {
        if (BodyLayout.Read(layout, BodyLayout.Digest(plain, html, fileNames)) is not { } root) return null;
        var pieces = new List<Piece>();
        try { Add(root); }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or FormatException) { return null; }
        return pieces;

        void Add(BodyLayout.Node node)
        {
            if (node is BodyLayout.Group group) foreach (BodyLayout.Node part in group.Parts) Add(part);
            if (node is BodyLayout.Text text)
            {
                string body = (text.Html ? html : plain) ?? "";
                pieces.Add(new(text.Html ? "text/html" : "text/plain", Unify(text.Length is { } length ? body.Substring(text.Start, length) : body), text.Name ?? ""));
            }
            if (node is BodyLayout.Raw raw)
                pieces.Add(MimeEntity.Load(new MemoryStream(Encoding.Latin1.GetBytes(raw.Content))) is TextPart copy
                    ? new(copy.ContentType.MimeType.ToLowerInvariant(), Unify(copy.Text), copy.FileName ?? "") : new("", raw.Content));
        }
    }

    private static string Decode(byte[] html, int? page)
    {
        try { return (page is null or 65001 ? new UTF8Encoding(false, true) : Encoding.GetEncoding(page.Value, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)).GetString(html); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Encoding.UTF8.GetString(html); }
    }

    // [MS-OXRTFEX] 2.1.3.1: \fromtext marks RTF that was made from plain text.
    private static bool IsPlainRtf(byte[] compressed)
    {
        try
        {
            byte[] start = new RtfCompressedToRtf().Flush(compressed, 0, Math.Min(compressed.Length, 4096), out int index, out int length);
            return Encoding.Latin1.GetString(start, index, length).Contains(@"\fromtext", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or FormatException) { return false; }
    }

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
        mime.Body.WriteTo(written, token);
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

    private byte[] LinesOf(MimeMessage mail)
    {
        using var hash = new LineHash(false);
        mail.WriteTo(hash, token);
        return hash.Finish();
    }

    private static byte[] HashLines(Stream source, bool skipHeaders = false)
    {
        using var hash = new LineHash(skipHeaders);
        source.CopyTo(hash);
        return hash.Finish();
    }

    // A hash of text lines. The kind of line break does not count, nor do line breaks at the very end.
    private sealed class LineHash(bool skipHeaders) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private bool _skip = skipHeaders, _lineEmpty = true, _return;
        private long _breaks;

        public override void Write(ReadOnlySpan<byte> data)
        {
            Span<byte> output = stackalloc byte[1024];
            int used = 0;
            foreach (byte b in data)
            {
                if (_return && b != '\n') Put((byte)'\r', output, ref used);
                _return = false;
                if (b == '\r') { _return = true; continue; }
                if (b != '\n') { Put(b, output, ref used); continue; }
                if (_skip) { if (_lineEmpty) _skip = false; }
                else _breaks++;
                _lineEmpty = true;
            }
            _hash.AppendData(output[..used]);
        }

        private void Put(byte b, Span<byte> output, ref int used)
        {
            _lineEmpty = false;
            if (_skip) return;
            for (; _breaks > 0; _breaks--) Append((byte)'\n', output, ref used);
            Append(b, output, ref used);
        }

        private void Append(byte b, Span<byte> output, ref int used)
        {
            if (used == output.Length) { _hash.AppendData(output); used = 0; }
            output[used++] = b;
        }

        internal byte[] Finish() => _hash.GetHashAndReset();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
