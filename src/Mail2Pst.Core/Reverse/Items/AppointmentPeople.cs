// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

internal sealed partial class AppointmentItemReader
{
    /// <param name="Kind">1 has to come, 2 can come, 3 is a room or a thing.</param>
    /// <param name="Answer">As in PidTagRecipientTrackStatus.</param>
    private sealed record Guest(string Name, string? Address, int Kind, int Answer, bool Leads, bool Gone = false)
    {
        internal bool Is(Guest other) => Address is null && other.Address is null ? Name == other.Name : string.Equals(Address, other.Address, StringComparison.OrdinalIgnoreCase);
    }

    // Who wrote an item is shown only for a meeting, where it is the organizer.
    private static readonly string[] Author = ["0042", "0064", "0065", "0041", "003B", "0C1A", "0C1E", "0C1F", "0C19", "0C1D", "5D01", "5D02", "5D0A", "5D0B", "4038", "4039", "3FF8", "3FF9", "3FFA", "3FFB", "4022", "4023", "4024", "4025", "5909", "4034", "4035"];
    private static readonly string[] Reader = ["003F", "0040", "0075", "0076", "0051", "0043", "0044", "0077", "0078", "0052", "5D07", "5D08", "0C21", "3FFC"];

    /// <summary>The people of an item, or of one date of a series.</summary>
    private List<Guest> People(ExportedItem to, ItemValues v, List<Guest>? series, int state)
    {
        MessageObject note = v.Item;
        var rows = new List<Guest>(); bool damaged = false;
        for (int i = 0; i < note.RecipientCount; i++)
        {
            int row = i;
            TableContext table = note.RecipientsTable;
            int Number(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypInteger32) ? table.GetInt32Property(row, (PropertyID)id) ?? 0 : 0;
            string? Words(int id) => StoredText.Column(note, row, (PropertyID)id) is { Length: > 0 } text ? text : null;
            int flags = Number(0x5FFD), kind = Number(0x0C15) & 0xF;
            if (kind is < 1 or > 3 && (flags & 2) == 0) (kind, _) = (1, damaged = true);
            string? written = Words(0x39FE) ?? Words(0x3003), address = PstMailReader.IsMailbox(written) ? written
                : PstMailReader.IsMailbox(Words(0x3003)) ? Words(0x3003) : DirectoryAddresses.Resolve(Context.Directory, Words(0x3003), () => PstMailReader.EntryId(table, row), () => PstMailReader.SearchKey(table, row)).Address;
            rows.Add(new(Words(0x3001) ?? Words(0x5FF6) ?? address ?? "", address, kind, Number(0x5FFF), (flags & 2) != 0, (flags & 0x20) != 0));
        }
        if (damaged) to.Losses.Count("calendar-people-damaged");
        v.Tell(Author);
        v.Tell(Reader);
        if (series is not null)
        {
            // Outlook shows the people of the series on each date, unless a row of the date says otherwise.
            if (rows.Count == 0) return series;
            return [.. rows.Where(r => !r.Gone), .. series.Where(s => !rows.Exists(r => r.Is(s)) && !(s.Leads && rows.Exists(r => r.Leads)))];
        }
        if ((state & Meeting) != 0 && !rows.Exists(r => r.Leads))
        {
            string? name = v.Text("0042") ?? v.Text("0C1A"), written = v.Text("5D02") ?? v.Text("0065") ?? v.Text("5D01") ?? v.Text("0C1F");
            string? address = PstMailReader.IsMailbox(written) ? written : DirectoryAddresses.Resolve(Context.Directory, v.Text("0065"), () => v.Bytes("0041"), () => v.Bytes("003B")).Address;
            if (name is not null || address is not null) rows.Insert(0, new(name ?? address!, address, 1, 0, true));
        }
        return rows;
    }

    private void Guests(ExportedItem to, ItemValues v, KeptFields kept, List<Guest> people, int state)
    {
        // Outlook also has the times of an item that was never sent.
        if ((state & Received) == 0 || to.Mark is not null) v.Tell("0039", "0E06");
        if ((state & Meeting) == 0 && people.Count == 0)
        {
            v.NoGuests = true;
            Organizer(to, kept);
            foreach (KeptFields.Field line in kept.See("Attendee details").Where(f => to.Same && IsPerson(f.Value)).ToList()) { kept.Take(line); to.Lines.Add(line.Value); }
            return;
        }
        List<string> lines = [.. to.Mark?.People ?? [], .. kept.See("Attendee details").Select(f => f.Value)];
        lines = lines.Where(IsPerson).Distinct().ToList();
        List<ParsedAttendee> parsed = (ICalTextParser.ParseAttendees(lines).Value ?? []).ToList();
        var used = new HashSet<string>();
        int own = v.Number("P8218", see: true) ?? 0;
        bool asks = v.Flag("0063") == true, received = (state & Received) != 0, unnamed = false;
        Guest? user = !received ? null : people.FirstOrDefault(p => !p.Leads && p.Address is not null && (Context.User.Contains(p.Address) || IsReader(v, p.Address)));
        if (user is null && received && own is 2 or 3 or 4) user = Owner(people, own);
        if (user is not null && own is 2 or 3 or 4) people = people.Select(p => ReferenceEquals(p, user) ? p with { Answer = own } : p).ToList();
        // The state says it, or the people do. An import tells the answer only when one of them gave it.
        if (own is 0 or 5 || own == 1 && !received || user is not null || to.Mark is not null && people.Exists(p => p.Answer == own)) v.Tell("P8218");

        foreach (Guest p in people.OrderByDescending(p => p.Leads))
        {
            string address = p.Address ?? "";
            unnamed |= p.Address is null && !to.Same;
            if (p.Leads)
            {
                Add(parsed.Find(l => l.IsOrganizer && Fits(l, p)), "ORGANIZER" + Called(p) + ":mailto:" + address);
                // Thunderbird can have the organizer among the guests too.
                if (parsed.Find(l => !l.IsOrganizer && l.Email is not null && l.Email.Equals(p.Address, StringComparison.OrdinalIgnoreCase)) is { } guest && !people.Exists(o => !o.Leads && o.Is(p))) Add(guest, "");
                continue;
            }
            string role = p.Kind switch { 2 => ";ROLE=OPT-PARTICIPANT", 3 => ";CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT", _ => ";ROLE=REQ-PARTICIPANT" };
            string answer = p.Answer switch { 2 => "TENTATIVE", 3 => "ACCEPTED", 4 => "DECLINED", _ => "NEEDS-ACTION" };
            Add(parsed.Find(l => !l.IsOrganizer && !used.Contains(l.Line) && Fits(l, p) && KindOf(l) == p.Kind && AnswerOf(l) == (p.Answer is 2 or 3 or 4 ? p.Answer : 0)), "ATTENDEE" + Called(p) + role + ";PARTSTAT=" + answer + (asks ? ";RSVP=TRUE" : "") + ":mailto:" + address, twice: true);
        }
        if (to.Same) foreach (string line in lines.Where(l => !used.Contains(l))) Add(null, line);       // somebody twice, or a line that nobody can read
        foreach (KeptFields.Field field in kept.See("Attendee details").Where(f => used.Contains(f.Value))) kept.Take(field);
        if (unnamed) to.Losses.Count("calendar-person-without-address");
        if ((state & Meeting) != 0 && !people.Exists(p => p.Leads) && !to.Same) to.Losses.Count("calendar-organizer-missing");
        // Marks of Thunderbird about the invitation.
        string[] marks = ["X-MOZ-SEND-INVITATIONS", "X-MOZ-SEND-INVITATIONS-UNDISCLOSED", "X-MOZ-INVITED-ATTENDEE", "X-MOZ-RECEIVED-SEQUENCE", "X-MOZ-RECEIVED-DTSTAMP"];
        foreach (string line in to.Mark?.Said ?? []) if (marks.Contains(line[..line.IndexOf(':')]) && IsLine(line)) to.Lines.Add(line);
        if (to.Mark is not null) v.Tell("P8229");

        void Add(ParsedAttendee? kept, string line, bool twice = false) { string text = kept?.Line ?? line; if (used.Add(text) || twice) to.Lines.Add(text); }
        string Called(Guest p) => MeetingCalendar.Name(p.Name, p.Address ?? "");
    }

    /// <summary>The guest who is the user, by what the rest of the PST says. The row of the guest must not say another answer.</summary>
    private Guest? Owner(List<Guest> people, int answer)
    {
        if (Context.User.Count > 0 || Context.Directory.Value.Owner is not { } owner) return null;
        return people.FindAll(p => owner.Equals(p.Address, StringComparison.OrdinalIgnoreCase)) is [{ Leads: false } one] && (one.Answer is not (2 or 3 or 4) || one.Answer == answer) ? one : null;
    }

    private static bool IsPerson(string line) => IsLine(line) && IcalLine.Parse(line) is { Name: "ATTENDEE" or "ORGANIZER" };
    private static bool Fits(ParsedAttendee line, Guest p) => string.Equals(line.Email ?? "", p.Address ?? "", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrWhiteSpace(line.CommonName) ? line.Email ?? "" : line.CommonName.Trim()) == p.Name;
    private static bool IsReader(ItemValues v, string address) => new[] { "5D07", "0076" }.Any(k => string.Equals(v.Text(k, see: true), address, StringComparison.OrdinalIgnoreCase));

    private static int KindOf(ParsedAttendee p) => p.CuType?.Trim().ToUpperInvariant() is "ROOM" or "RESOURCE" ? 3 : p.Role?.Trim().ToUpperInvariant() is "OPT-PARTICIPANT" or "NON-PARTICIPANT" ? 2 : 1;
    private static int AnswerOf(ParsedAttendee p) => p.ParticipationStatus?.Trim().ToUpperInvariant() switch { "TENTATIVE" => 2, "ACCEPTED" => 3, "DECLINED" => 4, _ => 0 };

    /// <summary>Outlook shows an organizer only with guests, so the import kept the name in a field.</summary>
    private static void Organizer(ExportedItem to, KeptFields kept)
    {
        if (kept.See("Organizer") is not [var field, ..]) return;
        if (to.Mark?.People.FirstOrDefault(l => l.StartsWith("ORGANIZER", StringComparison.OrdinalIgnoreCase) && IsPerson(l)) is { } line) { kept.Take(field); to.Lines.Add(line); return; }
        string text = field.Value;
        int at = text.LastIndexOf(" <", StringComparison.Ordinal);
        string? address = at > 0 && text.EndsWith('>') ? text[(at + 2)..^1] : PstMailReader.IsMailbox(text) ? text : null;
        if (!PstMailReader.IsMailbox(address)) return;
        kept.Take(field);
        to.Lines.Add("ORGANIZER" + MeetingCalendar.Name(at > 0 ? text[..at] : text, address!) + ":mailto:" + address);
    }
}
