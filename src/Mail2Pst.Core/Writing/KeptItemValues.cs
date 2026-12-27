// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// The values of Outlook that the export of a calendar kept in a line of the item, on their way back. A value goes to its place
/// in Outlook when it still agrees with the item. When Thunderbird changed what the value was about, that change counts and the
/// value is over. The rest stays in a user-defined field as text.
/// </summary>
internal static class KeptItemValues
{
    internal const string Key = "X-CONTINUMAIL-VALUE";
    internal enum Fit { Yes, Over, No }

    // They stand for themselves, whatever else the item says.
    private static readonly HashSet<string> Free =
    [
        "C8534", "C8535", "C8539", "C853A", "C8584", "C8585", "C8586", "P8214", "C851C", "C851E", "C851F", "P8209", "P8240", "P8242", "P8243", "P8244", "P8246", "P8247", "P8248", "P8249", "3FF8", "3FF9", "0039", "0E06",
        "003B", "0C1D", "0042", "0C1A", "0C17", "002B", "1090", "1091", "C8530", "C85A4", "C85A0", "C85A1", "T8123", "T8127", "T8110", "T8111", "T811F",
        "P8245", "6E01",       // no document has them. Outlook 16 writes zero
    ];
    // Who changed the item last and how its text begins. After a change in Thunderbird they would be wrong.
    private static readonly HashSet<string> OfLastChange = ["3FFA", "3FFB", "3FD9", "6619", "T8122", "T8102", "P8218"];
    // An address and its kind, which mean nothing without each other.
    private static readonly Dictionary<string, string> Pairs = new() { ["0064"] = "0065", ["0065"] = "0064", ["0041"] = "0065", ["0C1E"] = "0C1F", ["0C1F"] = "0C1E", ["0C19"] = "0C1F" };
    private const string Changed = "3008";

    /// <summary>The name that <see cref="ItemReadback.Names"/> gives it. Null for one that has no fixed place.</summary>
    internal static string? NameOf(MeetingValue v) => v.Name is { } name ? v.Set == Guid.Empty ? null : "S:" + name : v.Set == Guid.Empty ? v.Id < 0x8000 ? $"{v.Id:X4}" : null
        : ItemReadback.PrefixOf(v.Set) + $"{v.Id:X4}";

    /// <param name="Values">Those that go to their places.</param>
    /// <param name="Rest">Those that do not, as they stood in the line.</param>
    internal sealed record Result(IReadOnlyList<MeetingValue> Values, string? Rest);

    /// <param name="modified">When the source says that the item was changed last.</param>
    /// <param name="series">Of a changed date: the properties of its series. A value that both have is not repeated in the file.</param>
    /// <param name="own">For a value about something that Thunderbird has too. Null leaves the answer to this class.</param>
    internal static Result Of(IEnumerable<RawProperty> item, long? modified, IEnumerable<RawProperty>? series, Func<string, MeetingValue, bool, Fit?> own)
    {
        string? line = LineOf(item), above = series is null ? null : LineOf(series);
        var parts = Parts(line).ToList();
        if (above is not null && above != line)
        {
            var there = parts.Select(p => p.Key).ToHashSet();
            parts.AddRange(Parts(above).Where(p => p.Key is not null && p.Key != Changed && !IsAboutItem(p.Key) && !there.Contains(p.Key)));
        }
        if (parts.Count == 0) return new([], null);
        // Thunderbird gives an item a new time with every change.
        bool same = parts.FirstOrDefault(p => p.Key == Changed).Value is { Type: PropertyTypeName.PtypTime } stamp && PrTime.FromMicros(modified)?.UtcDateTime is { } last && BitConverter.ToInt64(stamp.Data) is >= 0 and < 2_650_467_743_999_999_999 and var ticks
            && DateTime.FromFileTimeUtc(ticks).Ticks / TimeSpan.TicksPerSecond == last.Ticks / TimeSpan.TicksPerSecond;
        var keys = parts.Select(p => p.Key).ToHashSet();
        var values = new List<MeetingValue>(); var rest = new List<string>(); var seen = new HashSet<string>();
        foreach (var (key, value, text) in parts)
        {
            if (key is null || value is null) { rest.Add(text); continue; }
            if (!seen.Add(key) || key == Changed) continue;     // the first one is the newest
            Fit fit = !CanWrite(value) ? Fit.No : own(key, value, same) ?? (Free.Contains(key) || IsForeign(key, value) ? Fit.Yes : OfLastChange.Contains(key) ? same ? Fit.Yes : Fit.Over
                : Pairs.TryGetValue(key, out string? other) && keys.Contains(other) ? Fit.Yes : key == "C8540" && value.Type == PropertyTypeName.PtypBinary && IsForeignList(value.Data) ? Fit.Yes : Fit.No);
            if (fit == Fit.Yes) values.Add(value); else if (fit == Fit.No) rest.Add(text);
        }
        return new(values, rest.Count > 0 ? string.Join('|', rest) : null);
    }

    private static string? LineOf(IEnumerable<RawProperty> properties) => properties.FirstOrDefault(p => p.Key.Equals(Key, StringComparison.OrdinalIgnoreCase))?.Value is { Length: > 0 } value ? Encoding.UTF8.GetString(value).Trim() : null;

    private static IEnumerable<(string? Key, MeetingValue? Value, string Text)> Parts(string? line) => (line ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries)
        .Select(text => MeetingValue.Parse(MeetingValue.Line + text) is { } value ? (NameOf(value), value, text) : ((string?)null, (MeetingValue?)null, text));

    /// <summary>Of values that the import often writes itself: those that are not from it.</summary>
    internal static List<string> Marked(IEnumerable<MeetingValue> values) => values.Select(v => NameOf(v)!).Where(n => n is "P8229" or "P8218" or "0039" or "0E06").ToList();

    private static bool IsAboutItem(string key) => OfLastChange.Contains(key) || key is "P8205" or "T8101" or "0036";

    // The readback has a text for these.
    private static bool CanWrite(MeetingValue v) => v.Type is PropertyTypeName.PtypString or PropertyTypeName.PtypTime or PropertyTypeName.PtypBinary or PropertyTypeName.PtypBoolean or PropertyTypeName.PtypInteger16 or PropertyTypeName.PtypInteger32
        or PropertyTypeName.PtypFloating64 or PropertyTypeName.PtypInteger64 or PropertyTypeName.PtypGuid or PropertyTypeName.PtypMultiString && (v.Type != PropertyTypeName.PtypTime || BitConverter.ToInt64(v.Data) is >= 0 and < 2_650_467_743_999_999_999);

    /// <summary>
    /// A value of the user or of another program, which nothing in the item depends on. A field of an earlier import is not one: the next
    /// export would take it for one of this import, and its text for told.
    /// </summary>
    private static bool IsForeign(string key, MeetingValue v) => v.Name is { Length: > 0 and < 255 } name ? !name.StartsWith("ContinuMail", StringComparison.OrdinalIgnoreCase) && !name.StartsWith(UserFieldWriter.Prefix, StringComparison.OrdinalIgnoreCase)
        && !name.Equals("Keywords", StringComparison.OrdinalIgnoreCase) && !name.Any(char.IsControl) : key.Contains(':');

    /// <summary>Whether a list of fields has only the user's own ones. That of the import is made anew.</summary>
    internal static bool IsForeignList(byte[] data)
    {
        try { return data is [3, 1, ..] && ItemReadback.FieldNames(data).ToList() is { Count: > 0 } names && !names.Exists(n => n.StartsWith(UserFieldWriter.Prefix, StringComparison.Ordinal)); }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { return false; }
    }

    // A finished task has 100 %, also when it is one of several that were made of the source task.
    private static IEnumerable<MeetingValue> On(object item) => item switch
    {
        TaskRecord t => t.Kept.Where(v => NameOf(v) != "T8102" || t.Status != TaskStatusKind.Complete),
        AppointmentRecord a => a.Kept,
        AppointmentException x => x.Kept,
        _ => [],
    };

    internal static void Write(PSTFile file, PropertyContext pc, object item)
    {
        foreach (MeetingValue value in On(item))
        {
            PropertyID list = file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8540, PropertySetGuid.PSETID_Common));
            // Two lists are one after the other, with both numbers of fields together.
            if (NameOf(value) == "C8540" && pc.GetBytesProperty(list) is { } ours) pc.SetBytesProperty(list, [.. ours[..2], .. BitConverter.GetBytes(BitConverter.ToInt32(ours, 2) + BitConverter.ToInt32(value.Data, 2)), .. ours[6..], .. value.Data[6..]]);
            else value.Write(file, pc);
        }
    }

    /// <summary>What the readback must find for them, in place of what the item alone would have.</summary>
    internal static void Expect(object item, List<string> lines, string date = "")
    {
        foreach (MeetingValue value in On(item))
        {
            string key = date + (NameOf(value) == "C8540" ? "fields" : NameOf(value)) + "=", text = ItemReadback.TextOf(value);
            if (NameOf(value) == "C8540" && lines.Find(l => l.StartsWith(key, StringComparison.Ordinal)) is { } ours) text = ours[key.Length..] + "\0" + text;
            lines.RemoveAll(l => l.StartsWith(key, StringComparison.Ordinal));
            lines.Add(key + text);
        }
    }

    // ---- What Thunderbird has too ----

    /// <summary>Those of an event. Also sets how the time is shown.</summary>
    internal static void Take(AppointmentRecord a, RawEvent row, RawEvent? series, string? shown, string? privacy, List<UserField> fields)
    {
        Result all = Of(row.Properties, row.LastModified, series?.Properties, (key, value, same) => key switch
        {
            // Out of office and working elsewhere, which take up the time too.
            "P8205" => Number(value) is not { } busy || !(busy is 3 or 4 || busy == 1 && a.IsCancelled) ? Fit.No : a.BusyStatus == 2 && (shown ?? "OPAQUE").Equals("OPAQUE", StringComparison.OrdinalIgnoreCase) ? Show(busy) : same ? Fit.No : Fit.Over,
            "0036" => Personal(value, privacy),
            // Whether the invitation was sent. Without guests there is none.
            "P8229" => a.Attendees.Count > 0 || same ? Fit.Yes : Fit.Over,
            // Of a changed date these are in one place with others, or belong to the series.
            "P8218" or "P8214" or "C8540" or "0036" when series is not null => Fit.No,
            "T8102" => Fit.No,
            _ => null,
        });
        a.Kept = all.Values;
        if (all.Rest is { } rest) fields.Add(new(CalendarExtras.NameOf(Key), rest));

        Fit Show(int busy) { a.BusyStatus = busy; return Fit.Over; }     // the item itself says it now
    }

    /// <summary>Those of a task. Also sets its state.</summary>
    internal static void Take(TaskRecord t, RawTodo row, RawTodo? series, string? status, string? privacy, List<UserField> fields)
    {
        Result all = Of(row.Properties, row.LastModified, series?.Properties, (key, value, same) => key switch
        {
            // Waiting for somebody and put off, for which the file has no state.
            "T8101" => Number(value) is not (3 or 4) ? Fit.No : string.IsNullOrWhiteSpace(status) && t.Status != TaskStatusKind.Complete ? Show(Number(value)!.Value) : same ? Fit.No : Fit.Over,
            "T8102" => value.Type == PropertyTypeName.PtypFloating64 && BitConverter.ToDouble(value.Data) is > 0 and < 1 && t.Status != TaskStatusKind.Complete ? same && t.PercentComplete == 0 ? Fit.Yes : Fit.Over : same ? Fit.No : Fit.Over,
            "0036" => Personal(value, privacy),
            "P8218" => Fit.No,
            _ => null,
        });
        t.Kept = all.Values;
        if (all.Rest is { } rest) fields.Add(new(CalendarExtras.NameOf(Key), rest));

        Fit Show(int state) { t.Status = (TaskStatusKind)state; return Fit.Over; }
    }

    private static int? Number(MeetingValue value) => value.Type == PropertyTypeName.PtypInteger32 ? BitConverter.ToInt32(value.Data) : null;

    private static Fit Personal(MeetingValue value, string? privacy) => Number(value) != 1 ? Fit.No : string.IsNullOrWhiteSpace(privacy) ? Fit.Yes : Fit.Over;
}
