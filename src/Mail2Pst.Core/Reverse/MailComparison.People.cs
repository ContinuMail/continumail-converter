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

internal sealed partial class MailComparison
{
    // ---- reports ---------------------------------------------------------------------------------------

    // What the PST says about one person of a report, as the fields that the mail must have for it.
    private readonly List<List<(string Name, string Value)>> _people = [];
    private MimePart? _details;

    // Whether the property is one of the IDs that the stored In-Reply-To field has.
    private bool Answers => Text(0x1042) is { } id && !string.IsNullOrWhiteSpace(id) && Stored("In-Reply-To")?.Contains(id.Trim(' ', '<', '>'), StringComparison.Ordinal) == true;
    private bool AskedOnly => !Answers && (string.IsNullOrWhiteSpace(Text(0x1046)) || string.IsNullOrWhiteSpace(Text(0x1042)) || Collapse(Text(0x1046)) == Collapse(Text(0x1042)));

    // The rows of a delivery report are the people it is about. With a class that nobody knows, only their numbers show it.
    private bool IsDelivery()
    {
        if (!_report || _receipt) return false;
        if (DeliveryReport.OfClass(Text(0x001A)) is not null) return true;
        for (int i = 0, count = Read(() => (int?)message.RecipientCount) ?? 0; i < count; i++)
        {
            int row = i;
            var table = message.RecipientsTable;
            if (Read(() => (bool?)(new[] { 0x0C04, 0x0C05, 0x0C20, 0x0C06 }.Any(id => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypInteger32) && table.GetInt32Property(row, (PropertyID)id) is not null) ||
                new[] { 0x0C1B, 0x0C21, 0x1001 }.Any(id => !string.IsNullOrWhiteSpace(StoredText.Column(message, row, (PropertyID)id))) ||
                new[] { 0x0010, 0x0032 }.Any(id => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypTime) && table.GetDateTimeProperty(row, (PropertyID)id) is { } t && (id == 0x0010 || t != Time(0x0039)?.UtcDateTime)))) == true) return true;
        }
        return false;
    }

    // Every number and text of the row, whatever it means.
    private void Told(TableContext table, int row, Func<int, string?> column, string? who, string? name, int kind)
    {
        int? Code(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypInteger32) ? table.GetInt32Property(row, (PropertyID)id) : null;
        DateTimeOffset? When(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypTime) && table.GetDateTimeProperty(row, (PropertyID)id) is { } t ? new(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
        int? reason = Code(0x0C04), diagnostic = Code(0x0C05), status = Code(0x0C20);
        var said = new List<(string Name, string Value)>();
        void Say(string field, string? value) { if (!string.IsNullOrWhiteSpace(value)) said.Add((field, Collapse(value))); }
        Say("X-Supplementary-Info", column(0x0C1B));
        Say("X-Report-Text", column(0x1001));
        if (column(0x0C21) is { } server && !string.IsNullOrWhiteSpace(server)) Say("Remote-MTA", "dns; " + server);
        if (When(0x0010) is { } attempt) Say("Last-Attempt-Date", DateUtils.FormatDate(attempt));
        DateTimeOffset? reported = When(0x0032);
        int? ndr = Code(0x0C06);
        // A row that says nothing can be a receiver, and the stored fields tell which ones there are.
        if (said.Count == 0 && reason is null && diagnostic is null && status is null && ndr is null && reported is null)
        {
            if (Listed("To").Concat(Listed("Cc")).Any(p => p.Address.Length > 0 && Same(p.Address, who))) return;
            Lost(MboxReadback.Changed, "special-item-partial");
        }
        if (ndr is not null) Say("X-Outlook-NDR-Status-Code", ndr.Value.ToString(CultureInfo.InvariantCulture));
        if (kind is 2 or 3) Say("X-Recipient-Type", kind == 2 ? "cc" : "bcc");
        if (reported is not null && reported != Time(0x0039)) Say("X-Report-Date", DateUtils.FormatDate(reported.Value));
        if (status is not null) said.Add(("#status", status.Value.ToString(CultureInfo.InvariantCulture)));
        if (reason is not null) said.Add(("#reason", reason.Value.ToString(CultureInfo.InvariantCulture)));
        if (diagnostic is not null) said.Add(("#diagnostic", diagnostic.Value.ToString(CultureInfo.InvariantCulture)));
        if (who is { Length: > 0 }) Say("Final-Recipient", "rfc822; " + who);
        if (!Same(name, who)) Say("X-Display-Name", name);
        _people.Add(said);
    }

    private void Report()
    {
        bool known = _receipt || _delivery;
        // The library has another idea of what is behind the note, so its bytes are compared.
        var noted = _receipt ? BodyLayout.Raws(BodyLayout.TreeOf(Text((int)BodyLayout.Property))).Select(r => Convert.ToHexString(HashLines(new MemoryStream(Encoding.Latin1.GetBytes(r.Content))))).ToHashSet() : [];
        string kind = _receipt ? "disposition-notification" : "delivery-status";
        if (mime.Body is Multipart whole && whole.ContentType.IsMimeType("multipart", "report") && (Same(whole.ContentType.Parameters["report-type"], kind) || noted.Count > 0 && whole.ContentType.Parameters["report-type"] is null))
            _details = whole.OfType<MimePart>().FirstOrDefault(p => p.ContentType.IsMimeType("message", kind));
        // Outlook knows a receipt by its part, also when the mail names another kind of report.
        if (_receipt && Proven) _details ??= ReceiptForm.Of(mime)?.Part as MimePart;
        if (_details?.Content is null) { if (known) Differs(MboxReadback.Omitted); return; }
        using var bytes = new MemoryStream();
        _details.Content.DecodeTo(bytes, token);
        var blocks = Regex.Split(Encoding.UTF8.GetString(bytes.ToArray()).ReplaceLineEndings("\n").Trim('\n'), "\n\n+")
            .Select(b => Split(b).ConvertAll(f => (f.Name, Value: Collapse(DeliveryReport.Decode(f.Value))))).ToList();
        string? Said(int block, string field) => block < blocks.Count ? blocks[block].FirstOrDefault(f => Same(f.Name, field)).Value : null;
        // Every field that is there must come from the PST as well, or it is made up.
        var allowed = new HashSet<(int, string)>();
        void May(int block, string field) => allowed.Add((block, field.ToUpperInvariant()));
        void Must(int block, string field, string? value) { if (string.IsNullOrWhiteSpace(value)) return; May(block, field); if (Said(block, field) != Collapse(value)) Differs(MboxReadback.Changed); }
        void NothingElse() { for (int i = 0; i < blocks.Count; i++) if (blocks[i].Any(f => !allowed.Contains((i, f.Name.ToUpperInvariant()))) || blocks[i].DistinctBy(f => f.Name.ToUpperInvariant()).Count() < blocks[i].Count) Differs(MboxReadback.Added); }
        // Between the word REPORT and the kind of report stands what it is about.
        if (Regex.Match(Text(0x001A) ?? "", @"(?i)^REPORT\.(?!IPM\.Note\.[^.]+$|IPM\.Note\.[^.]+\.DR$)(?!DR$|NDR$|IPNRN$|IPNNRN$)(.+?)(\.(Expanded|Relayed|Delayed))?\.(DR|NDR|IPNRN|IPNNRN)$") is { Success: true } about) Must(0, "X-Original-Message-Class", about.Groups[1].Value);
        if (_receipt)
        {
            string done = string.IsNullOrWhiteSpace(Text(0x0080)) ? DeliveryReport.OfClass(Text(0x001A))!.Disposition! : Text(0x0080)!;
            string? asked = !string.IsNullOrWhiteSpace(Text(0x1046)) ? Text(0x1046) : Answers ? null : Text(0x1042);
            if (noted.Contains(Convert.ToHexString(LinesOf(_details))))
            {
                // The part of the source itself. It must still say what Outlook says.
                if (Said(0, "Disposition") is not { } what || Collapse(what.Split(';')[^1]) != Collapse(done) || Collapse(what.Split(';')[0]) != Collapse(Text(0x0081)) ||
                    asked is not null && Said(0, "Original-Message-ID") != Collapse(DeliveryReport.Decode(asked))) Differs(MboxReadback.Changed);
                _fromNote = true;
                return;
            }
            if (string.IsNullOrWhiteSpace(Text(0x0081))) Must(0, "X-Disposition-Type", done);
            else Must(0, "Disposition", $"{Text(0x0081)}; {done}");
            Must(0, "Original-Message-ID", asked);
            // The one who sent it. An address and a name must be of the same person.
            string? bySender = AddressOf(Text(0x0C1F), Text(0x0C1E), Text(0x5D01)) ?? InDirectory(Text(0x0C1F), () => Bytes(0x0C19), () => Bytes(0x0C1D));
            string? byAuthor = AddressOf(Text(0x0065), Text(0x0064), Text(0x5D02)) ?? InDirectory(Text(0x0065), () => Bytes(0x0041), () => Bytes(0x003B));
            if (bySender is not null || byAuthor is not null)
            {
                Must(0, "Final-Recipient", "rfc822; " + (bySender ?? byAuthor));
                string? named = Text(bySender is not null ? 0x0C1A : 0x0042);
                if (!Same(named, bySender ?? byAuthor)) Must(0, "X-Display-Name", named);
            }
            else May(0, "X-Display-Name");
        }
        if (Text(0x6820) is { Length: > 0 } server) Must(0, "Reporting-MTA", "dns; " + server);
        // What the mail that came back has itself does not have to be here too.
        MimeMessage? returned = ((Multipart)mime.Body!).OfType<MessagePart>().FirstOrDefault()?.Message;
        void Known(int id, string field, string? there) { if (Text(id) is not { } value) return; May(0, field); if (Collapse(value) != Collapse(there)) Must(0, field, value); }
        string Shown(InternetAddressList? list) => list is null ? "" : string.Join("; ", list.Mailboxes.Select(m => string.IsNullOrEmpty(m.Name) ? m.Address : m.Name));
        Known(0x0049, "X-Original-Subject", returned?.Subject);
        if (!_receipt) Known(0x1046, "X-Original-Message-ID", returned?.Headers[HeaderId.MessageId]);
        Known(0x0074, "X-Original-To", Shown(returned?.To));
        Known(0x0073, "X-Original-Cc", Shown(returned?.Cc));
        Known(0x0072, "X-Original-Bcc", Shown(returned?.Bcc));
        foreach (var (field, id) in new[] { ("X-Report-Date", 0x0032), ("X-Receipt-Date", 0x002A), ("X-Original-Delivery-Date", 0x0055) })
            if (Time(id) is { } moment && moment != Time(0x0039)) Must(0, field, DateUtils.FormatDate(moment));
        Known(0x003A, "X-Report-Name", null);
        Known(0x005A, "X-Original-Sender", null);
        Known(0x004D, "X-Original-From", null);
        if (Bytes(0x0025) is { Length: > 0 } key) Must(0, "X-MSExch-Correlation-Key", Convert.ToBase64String(key));
        if (Text(0x1001) is { } summary && !string.IsNullOrWhiteSpace(summary) && summary != Text(0x1000)?.Trim())
        {
            // Without another text it is the text of the mail.
            if (!string.IsNullOrWhiteSpace(Text(0x1000)) || Bytes(0x1013) is { Length: > 0 }) Must(0, "X-Report-Text", summary);
            else if (Bytes(0x1009) is { Length: > 0 }) May(0, "X-Report-Text");
        }
        if (Time(0x004E) is not null) May(0, "X-Original-Date");
        if (_receipt) { NothingElse(); return; }
        if (Time(0x004E) is { } first && (returned is null || !MailDate.Says(returned.Headers[HeaderId.Date], first))) Must(0, "X-Original-Date", DateUtils.FormatDate(first));
        int skip = blocks.Count - _people.Count;
        if (skip is < 0 or > 1) { Differs(MboxReadback.Changed); return; }
        string? action = DeliveryReport.OfClass(Text(0x001A))?.Action;
        for (int i = 0; i < _people.Count; i++)
        {
            Must(i + skip, "Action", action);
            foreach (var (field, value) in _people[i])
                if (field[0] != '#') Must(i + skip, field, value);
            foreach (string field in new[] { "Status", "X-Outlook-Status-Code", "X-Outlook-Reason-Code", "X-Outlook-Diagnostic-Code" }) May(i + skip, field);
            string? Number(string field) => _people[i].FirstOrDefault(f => f.Name == field).Value;
            string? status = Said(i + skip, "Status");
            // Only a failure has a status that nobody stored.
            if (status is not null && Number("#status") is null && (action != "failed" || !_people[i].Any(f => f.Name[0] == '#'))) Differs(MboxReadback.Added);
            // The numbers are there as they are, or they are the ones that belong to the status.
            if (Said(i + skip, "X-Outlook-Status-Code") is not null || Said(i + skip, "X-Outlook-Reason-Code") is not null || Said(i + skip, "X-Outlook-Diagnostic-Code") is not null)
            {
                Must(i + skip, "X-Outlook-Status-Code", Number("#status"));
                Must(i + skip, "X-Outlook-Reason-Code", Number("#reason"));
                Must(i + skip, "X-Outlook-Diagnostic-Code", Number("#diagnostic"));
            }
            else if (_people[i].Any(f => f.Name[0] == '#') && (status is null || Number("#status") is { } digits && StatusCodes.Short(status).ToString(CultureInfo.InvariantCulture) != digits)) Differs(MboxReadback.Changed);
        }
        NothingElse();
    }

    private static readonly string[] NoAddress = ["address-not-in-source", "address-conflict", "address-reconstruction-failed"];

    // Compare() is strict about the address of everybody, so this only says that the PST has none.
    private void NoAddressFor()
    {
        if (!Proven) Lost(MboxReadback.Address, NoAddress);
    }

    private void People()
    {
        string? authorName = Text(0x0042), senderName = Text(0x0C1A);
        string? author = AddressOf(Text(0x0065), Text(0x0064), Text(0x5D02)) ?? InDirectory(Text(0x0065), () => Bytes(0x0041), () => Bytes(0x003B));
        string? sender = AddressOf(Text(0x0C1F), Text(0x0C1E), Text(0x5D01)) ?? InDirectory(Text(0x0C1F), () => Bytes(0x0C19), () => Bytes(0x0C1D));
        authorName = Writing.LongName.Whole(authorName, author, () => _block); senderName = Writing.LongName.Whole(senderName, sender, () => _block);
        bool nobody = string.IsNullOrWhiteSpace(authorName) && string.IsNullOrWhiteSpace(Text(0x0065));

        // Somebody whom the PST names has no other address than the one in the PST.
        List<Person> from = author is not null || !string.IsNullOrWhiteSpace(authorName) ? [new(author ?? "", authorName ?? "")] : FromStored("From");
        // An original without an author names only the sender.
        if (from.Count == 0 && nobody && Proven && AddressField.Mailboxes(mime, HeaderId.From).Count == 0) { }
        else if (from.Count == 0 && nobody && (sender is not null || !string.IsNullOrWhiteSpace(senderName))) from = [new(sender ?? "", senderName ?? "")];
        else if (from.Count == 0 && nobody && Text(0x0C1F) is { } place && place.StartsWith("/o=", StringComparison.OrdinalIgnoreCase)) from = [new("", place)];
        if (from.Count == 0 && !nobody) Lost(MboxReadback.Address, "address-reconstruction-failed", "sender-omitted");
        else if (from.Any(p => p.Address.Length == 0)) NoAddressFor();
        else if (author is null && !nobody) Lost(MboxReadback.Address, "address-reconstruction-failed");
        // A PST names one author. The stored field has all of them, as long as it still belongs to the mail.
        if (Read(() => (bool?)Writing.AuthorsMark.IsProof(_pc, names.Authors)) == true)
        {
            // The stored text has a damaged encoded name as it was sent. Only the first author has values of his own.
            if (Listed("From") is { Count: > 1 } all) from = Proven && from.Count == 1 && PeopleOf(AddressField.Mailboxes(mime, HeaderId.From)) is var there && there.Count == all.Count ? [from[0], .. there.Skip(1)] : all;
            else Lost(MboxReadback.Address, "stored-value-unverified");
        }
        Check(HeaderId.From, from);

        bool same = Same(AddressField.OnWire(sender), AddressField.OnWire(from.FirstOrDefault()?.Address));
        List<Person> written = PeopleOf(AddressField.Mailboxes(mime, HeaderId.Sender));
        // The import takes the first, and says when there are more. The others are right only in the stored field.
        if (Proven || written.Count > 1 && Written("Sender") == Stored("Sender")) written = written.Take(1).ToList();
        if (sender is null)
        {
            string? stored = Text(0x0C1F);
            bool known = !string.IsNullOrWhiteSpace(stored), named = !string.IsNullOrWhiteSpace(senderName);
            // The stored field counts only when the PST does not say anything.
            if (!known && !named) Compare(written, FromStored("Sender").Take(1).ToList());
            else if ((known && Same(stored, nobody ? stored : Text(0x0065))) ||
                (named && Same(senderName, nobody ? senderName : authorName) && (nobody || !known || string.IsNullOrWhiteSpace(Text(0x0065))))) Compare(written, []);
            else if (named)
            {
                NoAddressFor();
                Compare(written, [new("", senderName!)]);
            }
            else
            {
                Lost(MboxReadback.Address, "sender-omitted");
                Compare(written, []);
            }
        }
        else if (!same || written.Count > 0) Compare(written, [new(sender, senderName ?? "")]);

        var rows = new List<(int Kind, Person? Who)>();
        var callers = new List<bool>();
        for (int i = 0, count = Read(() => (int?)message.RecipientCount) ?? 0; i < count; i++)
        {
            int row = i;
            var table = message.RecipientsTable;
            string? Column(int id) => StoredText.Column(message, row, (PropertyID)id);
            if (Read(() =>
            {
                string? address = Column(0x3003), type = Column(0x3002), name = Column(0x3001), smtp = Column(0x39FE);
                string? who = AddressOf(address, type, smtp);
                // Outlook keeps an address that was typed but never looked up as the name.
                if (who is null && string.IsNullOrWhiteSpace(address) && string.IsNullOrWhiteSpace(type) && string.IsNullOrWhiteSpace(smtp) && HasDomain(name)) who = name;
                who ??= InDirectory(address, () => PstMailReader.EntryId(table, row), () => PstMailReader.SearchKey(table, row));
                if (who is null && AddressField.IsEmptyGroup(name)) return null;
                if (who is null && !string.IsNullOrWhiteSpace(name)) who = "";
                int kind = table.ContainsPropertyColumn(PropertyID.PidTagRecipientType, PropertyTypeName.PtypInteger32) ? (table.GetInt32Property(row, PropertyID.PidTagRecipientType) & 0x6FFFFFFF) ?? -1 : -1;
                if (_delivery) { Told(table, row, Column, who, name, kind); if (kind is >= 0 and < 4) return null; }
                if (who is not null) _before[$"{kind} {who}"] = _meeting && table.ContainsPropertyColumn((PropertyID)0x5FFF, PropertyTypeName.PtypInteger32) ? table.GetInt32Property(row, (PropertyID)0x5FFF) : null;
                return Tuple.Create(kind, who is null ? null : new Person(who, Writing.LongName.Whole(name, who, () => _block) ?? ""));
            }) is { } found) { rows.Add((found.Item1, found.Item2)); callers.Add(_meeting && IsOrganiser(i)); }
        }
        // Outlook also lists who called the meeting. That says nothing about where the mail went: the stored fields do.
        if (callers.Contains(true))
        {
            string?[] marked = rows.Where((_, i) => callers[i]).Select(r => r.Who?.Address).ToArray();
            _caller = marked[0];
            _callerName = rows.Where((_, i) => callers[i]).First().Who?.Name;
            if (marked.Any(a => !Same(a, _caller))) _caller = "";   // nobody can say who
            List<Person> stored = [.. Listed("To"), .. Listed("Cc")];
            bool answer = (Text(0x001A) ?? "").ToUpperInvariant().Contains(".RESP."), alone = rows.Count == 1;
            var kept = new List<(int Kind, Person? Who)>();
            for (int i = 0; i < rows.Count; i++)
            {
                Person? who = rows[i].Who;
                if (!callers[i]) { kept.Add(rows[i]); continue; }
                if (rows.Where((_, j) => !callers[j]).Any(o => Same(o.Who?.Address, who?.Address))) continue;
                bool listed = stored.Any(l => Same(l.Address, who?.Address) || l.Name.Length > 0 && Same(l.Name, who?.Name));
                if (stored.Count > 0 ? !listed && HasDomain(who?.Address) : !answer) continue;
                if (!listed && (stored.Count > 0 || !alone)) Lost(MboxReadback.Changed, "special-item-partial");
                kept.Add(rows[i]);
            }
            rows = kept;
        }
        _guests = rows.Where(r => r.Kind is > 0 and < 4).ToList();
        if (rows.Any(r => r.Kind != 0 && r.Who is null)) Lost(MboxReadback.Address, "address-reconstruction-failed", "recipient-");
        Others(rows.Where(r => r.Kind is < 0 or > 3 && r.Who is not null).Select(r => (r.Kind, r.Who!)));
        if (rows.Any(r => r.Kind != 0 && r.Who?.Address == "")) NoAddressFor();
        foreach (var (kind, field, list) in new[] { (1, "To", HeaderId.To), (2, "Cc", HeaderId.Cc), (3, "Bcc", HeaderId.Bcc) })
        {
            List<Person> people = rows.Where(r => r.Kind == kind).Select(r => r.Who).OfType<Person>().ToList();
            // Only a PST without this information leaves it to the stored fields, and never for hidden recipients.
            if (_delivery) people = kind == 3 ? [] : Listed(field);
            else if (rows.Count == 0 && kind != 3) people = FromStored(field);
            if (rows.Count == 0 && people.Count > 0 && !_delivery) Lost(MboxReadback.Address, "stored-value-unverified");
            Check(list, people);
        }

        // The import let Outlook answer all authors. That is no field of the mail.
        // Or it wrote only the first people to answer there, and the stored fields have them all.
        bool shortened = Read(() => (bool?)Writing.AuthorsMark.IsShortened(_pc, names.ReplyIsShortened)) == true;
        var entries = shortened || Read(() => (bool?)Writing.AuthorsMark.IsReply(_pc, names.ReplyIsAuthors)) == true ? null : Bytes(0x004F);
        List<Person>? reply = entries is { Length: > 0 } ? ReplyTo(entries) : null;
        if (entries is { Length: 0 } || (entries is null && !shortened && names.Reply is ushort marker &&
            Read(() => _pc.GetBooleanProperty((PropertyID)marker)) == true)) reply = [];
        if (reply?.Any(p => p.Address.Length == 0) == true) NoAddressFor();
        Check(HeaderId.ReplyTo, reply ?? FromStored("Reply-To"));
    }

    // Somebody of another kind has a field of the header: the address, and the number in a comment.
    private void Others(IEnumerable<(int Kind, Person Who)> people)
    {
        static (string, string, string)? Said(string value)
        {
            Match m = Regex.Match(value, @"^(.*) \((?:type (\d+)|no type)\)$", RegexOptions.Singleline);
            var field = new Header(HeaderId.To, "");
            field.SetRawValue(Encoding.UTF8.GetBytes(" " + m.Groups[1].Value + "\r\n"));
            // One that is no number for Outlook is compared as it is written.
            string kind = !m.Groups[2].Success ? "-1" : int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number.ToString(CultureInfo.InvariantCulture) : m.Groups[2].Value;
            return m.Success && PeopleOf(AddressField.Mailboxes([field], HeaderId.To)) is [var one]
                ? (kind, AddressField.OnWire(one.Address), Label(one)) : null;
        }
        var before = _stored.Where(f => Same(f.Name, "X-Outlook-Other-Recipient")).Select(f => Said(f.Value.Trim())).ToList();
        var written = mime.Headers.Where(h => Same(h.Field, "X-Outlook-Other-Recipient")).Select(h => Said(Encoding.UTF8.GetString(h.RawValue).ReplaceLineEndings("").Trim())).ToList();
        if (!written.SequenceEqual(before.Concat(people.Select(p => ((string, string, string)?)(p.Kind.ToString(CultureInfo.InvariantCulture), AddressField.OnWire(p.Who.Address), Label(p.Who))).Where(p => !before.Contains(p))))) Differs(MboxReadback.Address);
    }

    // The same directory name with an address elsewhere in the PST.
    private string? InDirectory(string? address, Func<byte[]?> entryId, Func<byte[]?> searchKey) => names.Directory is { } directory
        ? DirectoryAddresses.Resolve(directory, address, entryId, searchKey).Address : null;

    private List<Person> FromStored(string field) =>
        Stored(field) is { } value && AddressField.TryParse(Encoding.UTF8.GetBytes(value), out var list)
            ? PeopleOf(list).Where(p => AddressOf(p.Address, null) is not null).ToList() : [];

    // Everybody in the stored fields, also somebody without an address.
    private List<Person> Listed(string field)
    {
        var fields = new List<Header>();
        foreach (var (_, value) in _stored.Where(f => Same(f.Name, field)))
        {
            var header = new Header(field, "");
            header.SetRawValue(Encoding.UTF8.GetBytes(" " + value.Trim() + "\r\n"));
            fields.Add(header);
        }
        return PeopleOf(AddressField.Mailboxes(fields, field == "From" ? HeaderId.From : Same(field, "Sender") ? HeaderId.Sender : field == "To" ? HeaderId.To : HeaderId.Cc));
    }

    private static List<Person> PeopleOf(InternetAddressList list) => PeopleOf(list.Mailboxes);
    private static List<Person> PeopleOf(IEnumerable<MailboxAddress> list) => list.Select(m => new Person(m.Address, m.Name ?? "")).ToList();

    private void Check(HeaderId field, List<Person> expected)
    {
        List<Person> written = PeopleOf(AddressField.Mailboxes(mime, field));
        // An address without a domain can stand in the PST as a name.
        if (Proven && Same(written.ConvertAll(Named), expected.ConvertAll(Named))) return;
        static Person Named(Person p) => Label(p).Length == 0 && !p.Address.Contains('@') ? new("", p.Address.Length > 0 ? p.Address : p.Name) : p;
        // Outlook has no groups. The mail has them again when the stored field says so.
        if (Stored(field.ToHeaderName()) is not null && mime.Headers.Where(h => h.Id == field).ToList() is [var one] && AddressField.TryParse(one.RawValue, out var people) && people.OfType<GroupAddress>().Any())
        {
            List<Person> flat = AddressField.WithoutGroups(people).Select(p => new Person(p.Address, p.Name)).ToList();
            if (Same(flat, expected)) return;
        }
        Compare(written, expected);
    }

    // The import stores the address as the name when there is none, as Outlook does.
    private static string Label(Person p) => Same(AddressField.OnWire(p.Name), AddressField.OnWire(p.Address)) ? "" : Collapse(p.Name);
    private void Compare(List<Person> written, List<Person> expected)
    {
        if (!Same(written, expected)) Differs(MboxReadback.Address);
    }
    private static bool Same(List<Person> written, List<Person> expected) => written.Select(p => (AddressField.OnWire(p.Address), Label(p))).SequenceEqual(expected.Select(p => (AddressField.OnWire(p.Address), Label(p))));

    // FLATENTRYLIST ([MS-OXCDATA] 2.3.3) of one-off entries (2.2.5.1) and those of a directory. Null when it holds anything else.
    private List<Person>? ReplyTo(byte[] list)
    {
        var people = new List<Person>();
        int count = BinaryPrimitives.ReadInt32LittleEndian(list);
        string all = Text(0x0050) ?? "";
        string[] shown = count == 1 ? [all] : all.Split(';');
        for (int at = 8; at < list.Length;)
        {
            if (at + 28 > list.Length) return null;
            int size = BinaryPrimitives.ReadInt32LittleEndian(list.AsSpan(at)), start = at + 4;
            if (size < 24 || size > list.Length - start) return null;
            if (DirectoryAddresses.NameIn(list.AsSpan(start, size)) is { } directoryName)
            {
                string name = shown.Length == count ? shown[people.Count].Trim() : "";
                string? found = names.Directory?.Value.Find(directoryName);
                if (found is null && name.Length == 0) return null;
                people.Add(new(found ?? "", name));
                at = start + (size + 3) / 4 * 4;
                continue;
            }
            bool unicode = (list[start + 23] & 0x80) != 0;
            string[] parts = (unicode ? Encoding.Unicode : Encoding.Latin1).GetString(list, start + 24, size - 24).Split('\0');
            if (parts.Length < 3 || !Same(parts[1], "SMTP")) return null;
            // Without Unicode the code page of the name is not certain.
            if (_pc.Restore is { } restore) (parts[0], parts[2]) = (restore(Writing.NullCharacters.OfReceiver, parts[0]), restore(Writing.NullCharacters.OfReceiver, parts[2]));
            people.Add(new(parts[2], unicode || parts[0].All(char.IsAscii) ? parts[0] : null!));
            at = start + (size + 3) / 4 * 4;
        }
        return people.Count == 0 || people.Any(p => p.Name is null) ? null : people;
    }
}
