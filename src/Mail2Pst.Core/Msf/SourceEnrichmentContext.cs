// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core.Msf;

/// <summary>What happens to a mail, as far as its deletion mark and the index are concerned.</summary>
internal enum OrphanVerdict { Keep, DropDeleted, KeepUnindexed }

/// <summary>
/// Per-source .msf enrichment for the streaming conversion path. TryCreate builds the join index +
/// mbox-duplicate set, recording the source-level outcome (attempted/enriched/degraded) and any
/// degradation warning on the report. Optional metadata: ANY .msf failure degrades (warns, no abort);
/// an mbox pre-pass I/O failure drops the context silently so the parse path reports the source skip
/// exactly once (no double-report).
/// </summary>
internal sealed class SourceEnrichmentContext
{
    private readonly bool _covers;
    private readonly MsfJoinIndex _index;
    private readonly MsfEnrichmentOptions _options;
    private readonly LiveOffsetFilterResult _filter;
    // Where every mail has a file of its own, its name says which row is meant. Each name gets a number, and that is its place.
    private IReadOnlyDictionary<string, long>? _names;

    public MsfEnrichmentResult Result { get; } = new();

    private SourceEnrichmentContext(MsfJoinIndex index, MsfEnrichmentOptions options, LiveOffsetFilterResult filter, bool covers)
    {
        _covers = covers;
        _index = index;
        _options = options;
        _filter = filter;
    }

    // The mails that the index lists and that were not found in the file yet: how many with each ID, and how many without one.
    private readonly Dictionary<string, int> _missing = new(StringComparer.Ordinal);
    private int _missingWithoutId;
    private readonly Dictionary<long, string?> _idAt = [];

    /// <summary>After the whole file was read: the mails that Thunderbird shows in this folder and that are not in its file.
    /// Thunderbird may never have downloaded them, or the file was cut off. The index does not prove which.</summary>
    public int NotInFile => Missing(0);

    /// <param name="notRead">So many mails are there and could not be read. They are not missing.</param>
    public int Missing(int notRead)
    {
        int byId = Math.Max(0, _missingWithoutId) + _missing.Values.Sum();
        // A file that the index names is there or not. Only one that it does not name can be a mail that it knows in another way.
        return _names is null ? Math.Max(0, byId - notRead) : _filesGone + Math.Max(0, byId - Math.Min(notRead, _unlistedFiles));
    }

    // Where every mail has a file of its own: the names in the index that no file has, and the files that no row names.
    private int _filesGone, _unlistedFiles;
    private readonly HashSet<string> _idsWithoutFile = new(StringComparer.Ordinal);

    private static bool NamesAFile(MsfMessage row) => row.StoreName is not null && !long.TryParse(row.StoreName, out _);

    private void ExpectAll(MsfReadResult msf)
    {
        foreach (MsfMessage row in msf.Messages)
        {
            if (row.IsExpunged || _names is not null && NamesAFile(row)) continue;
            string? id = IdOf(row.MessageId);
            if (_names is not null && id is not null) _idsWithoutFile.Add(id);
            // Two rows with one place in the file are one mail that Thunderbird lists twice.
            if (row.LiveOffset is { } place && !_idAt.TryAdd(place, id) && _idAt[place] == id) continue;
            if (id is not null) _missing[id] = _missing.GetValueOrDefault(id) + 1;
            else _missingWithoutId++;
            if (id is not null) _listed.Add((id, row));
        }
    }

    private readonly List<(string Id, MsfMessage Row)> _listed = [];

    /// <summary>After the whole file was read: the rows of which it is certain that the file has no mail for them. Where the file has
    /// some of the mails with one Message-ID, the mark for stored mail must say which.</summary>
    public IReadOnlyList<MsfMessage> RowsWithoutMail()
    {
        if (_missing.Count == 0) return [];
        var rows = new List<MsfMessage>();
        foreach (var group in _listed.Where(l => _missing.ContainsKey(l.Id)).GroupBy(l => l.Id, l => l.Row))
        {
            int missing = _missing[group.Key];
            var notStored = group.Where(r => (r.RawFlags & MsfMessageFlags.Offline) == 0).ToList();
            if (group.Count() == missing) rows.AddRange(group);
            else if (notStored.Count == missing) rows.AddRange(notStored);
        }
        return rows;
    }

    /// <summary>Whether a missing mail was on this computer once, by the marks of Thunderbird. Where a mark cannot be tied to one mail, the answer is yes.</summary>
    public bool LostStoredMail() => _missingWithoutId > 0 || _filesGone > 0 || _listed.Any(l => _missing.GetValueOrDefault(l.Id) > 0 && (l.Row.RawFlags & MsfMessageFlags.Offline) != 0);

    /// <summary>How many of the missing mails have a Message-ID for which this is true.</summary>
    public int CountMissing(Func<string, bool> of) => _missing.Where(m => of(m.Key)).Sum(m => m.Value);

    private long? PlaceOf(MailMessage message) =>
        _names is null ? message.MboxOffset : message.StoreName is { } name && _names.TryGetValue(name, out long place) ? place : NoRow;

    private const long NoRow = -1;

    /// <summary>To be called for every mail in the file, also for one that is left out.</summary>
    public void Found(MailMessage message)
    {
        foreach (string inside in message.IdsInside)     // the file has it, but not as a mail of its own
            if (IdOf(inside) is { } other) Take(other);
        if (IsNamed(message)) return;
        if (message.ListedBy is { } row) { Take(IdOf(row.MessageId)!); return; }
        _unlistedFiles--;
        string? id = IdOf(message.MessageId);
        if (id is not null && Take(id)) return;
        // The index can have another ID for a mail, or none. The place in the file tells which row it is.
        if (_missing.Count > 0 && PlaceOf(message) is { } offset && _idAt.TryGetValue(offset, out string? listed) && (id is null || listed is null || _covers))
        {
            if (listed is null) _missingWithoutId--; else Take(listed);
        }
        else if (id is null || _covers) _missingWithoutId--;
    }

    private bool Take(string id)
    {
        if (!_missing.TryGetValue(id, out int left)) return false;
        if (left == 1) _missing.Remove(id); else _missing[id] = left - 1;
        return true;
    }

    // Thunderbird writes a checksum of the header where a mail has no ID.
    private static string? IdOf(string? value) => value?.TrimStart('<', ' ').StartsWith("md5:", StringComparison.Ordinal) == true ? null : MessageIdNormalizer.NormalizeForJoin(value);

    public bool Apply(MailMessage message) =>
        message.ListedBy is { } row ? MsfEnricher.ApplyRow(message, row, atPlace: true, placesProven: true, _options, Result) : Enrich(message);

    private bool Enrich(MailMessage message) => MsfEnricher.TryApply(message, PlaceOf(message), _filter.Active || IsNamed(message), _index, _options, Result);

    /// <summary>Whether the index has a mail at this place. An index can be older than the file, so "no" needs
    /// proof that it knows the whole file. Without that the answer is null.</summary>
    public bool? Lists(long offset) => _filter.Live.Contains(offset) ? true : _covers ? false : null;

    /// <summary>A mail that the index does not list is new, or an old copy. Neither is a reason to leave it out.</summary>
    public OrphanVerdict Judge(MailMessage message)
    {
        // Thunderbird does not write its marks into a file. The index is what counts, and it removes the file of a deleted mail.
        if (IsNamed(message)) message.IsExpunged = false;
        if (message.ListedBy is not null) { message.IsExpunged = false; return OrphanVerdict.Keep; }     // the mark is for the other folder
        return JudgeByPlace(message);
    }

    private bool IsNamed(MailMessage message) => _names is not null && PlaceOf(message) is not NoRow;

    private OrphanVerdict JudgeByPlace(MailMessage message) =>
        Judge(message, _options.DropExpunged) is var verdict && verdict == OrphanVerdict.Keep
        && (_filter.Active || _names is { Count: > 0 }) && PlaceOf(message) is { } offset && !_filter.Live.Contains(offset)
        && !(IdOf(message.MessageId) is { } id && _idsWithoutFile.Contains(id)) ? OrphanVerdict.KeepUnindexed : verdict;

    /// <summary>The same without an index. Only the mark in the mail itself, and the user's wish, leave it out.</summary>
    public static OrphanVerdict Judge(MailMessage message, bool dropDeleted) =>
        message.IsExpunged && dropDeleted ? OrphanVerdict.DropDeleted : OrphanVerdict.Keep;

    public static SourceEnrichmentContext? TryCreate(
        SourceConfig source, MsfEnrichmentOptions options, ConversionReport report,
        Action<ConversionProgressEvent>? onProgress = null)
    {
        string? msfPath = source.MsfPath;
        if (string.IsNullOrWhiteSpace(msfPath))
        {
            report.RecordEnrichmentSource(attempted: false, enriched: false, degraded: false);
            return null;
        }

        var sourceRef = new SourceReference { SourcePath = source.Path, Identifier = "(.msf)" };

        if (!File.Exists(msfPath))
        {
            Degrade(report, onProgress, sourceRef, "msf-missing", $"Paired .msf not found; message flags/tags not applied: {msfPath}");
            return null;
        }

        MsfJoinIndex index;
        MsfReadResult msf;
        Dictionary<string, long>? names = null;
        int files = 0;
        try
        {
            MorkDocument doc = MorkReader.ParseSharedReadWrite(msfPath);
            if (doc.Tables.Count == 0 && !HasDictionary(msfPath)) throw new MorkFormatException("The index has no content.");
            msf = MsfMessageReader.Read(doc);
            if (source.Type.Equals(MaildirStore.Type, StringComparison.OrdinalIgnoreCase)) (msf, names, files) = ByName(msf, source.Path);
            // The state of a mail whose file has a name in the index is that of no other file, whatever its ID.
            index = MsfJoinIndex.Build(msf, names is null ? null : NamesAFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException)
        {
            Degrade(report, onProgress, sourceRef, "msf-read-failed", $"Could not read paired .msf; message flags/tags not applied: {ex.Message}");
            return null;
        }

        LiveOffsetFilterResult filter;
        bool covers;
        if (names is not null)
        {
            // A row without a file is mail that is not here. A row that names no file at all can be meant for any.
            covers = msf.Messages.All(NamesAFile);
            var live = msf.Messages.Where(m => m.LiveOffset is not null).Select(m => m.LiveOffset!.Value).ToHashSet();
            filter = new(covers && live.Count > 0, live, msf.Messages.Count, 0, null);
        }
        else try
        {
            using FileStream mbox = File.OpenRead(source.Path);
            filter = LiveOffsetFilter.Evaluate(msf.Messages.Select(m => m.LiveOffset).ToList(), offset => IsFromLine(mbox, offset), mbox.Length);
            // Deleted mail leaves the index before it leaves the file, and the size still fits.
            covers = filter.Active && msf.FolderSize == mbox.Length && msf.DeletedBytes is null or 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // mbox missing/unreadable — not an .msf degradation; the parse path reports the source skip once.
            report.RecordEnrichmentSource(attempted: true, enriched: false, degraded: false);
            return null;
        }

        report.RecordEnrichmentSource(attempted: true, enriched: true, degraded: false);
        var context = new SourceEnrichmentContext(index, options, filter, covers);
        context._names = names;
        if (names is not null)
        {
            context._filesGone = msf.Messages.Where(m => !m.IsExpunged && NamesAFile(m) && !names.ContainsKey(m.StoreName!)).Select(m => m.StoreName).Distinct(StringComparer.Ordinal).Count();
            context._unlistedFiles = files - names.Count;
        }
        context.ExpectAll(msf);

        // Per-source filter counters live on context.Result; they reach the summary via the EXISTING
        // RecordEnrichmentCounts(context.Result) call in ConversionRunner's finally (NOT set on the summary
        // here — EnrichmentSummary is a computed getter).
        context.Result.DuplicateLiveOffsets = filter.DuplicateLiveOffsets;
        if (filter.Active)
        {
            context.Result.LiveOffsetFilterEnabledSources = 1;
        }
        else if (filter.LiveRows > 0)   // HAD a live set but refused to filter -> count it (keep all)
        {
            // A disabled filter is an internal optimisation declining to run (the common, expected case
            // for IMAP-derived .msf, which usually lacks usable per-row offsets), NOT a user-actionable
            // problem. The .msf is NOT degraded and the source stays enriched:true. We keep the aggregate
            // count on the enrichment summary for diagnostics but DO NOT surface a per-source warning or
            // WarningEvent — doing so produced one alarming warning per IMAP folder for no user benefit.
            context.Result.LiveOffsetFilterDisabledSources = 1;
        }
        // filter.LiveRows == 0 (empty live set): keep all, NO warning, NOT counted disabled — nothing to filter.
        return context;
    }

    /// <summary>For a folder that has only its index. Null when that cannot be read.</summary>
    public static SourceEnrichmentContext? ForIndex(string msfPath, MsfEnrichmentOptions options)
    {
        try
        {
            MsfReadResult msf = MsfMessageReader.Read(MorkReader.ParseSharedReadWrite(msfPath));
            var context = new SourceEnrichmentContext(MsfJoinIndex.Build(msf), options, new(false, new HashSet<long>(), 0, 0, null), covers: false);
            context.ExpectAll(msf);
            return context;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException) { return null; }
    }

    private static (MsfReadResult, Dictionary<string, long>, int Files) ByName(MsfReadResult msf, string folder)
    {
        List<MaildirStore.MailFile> all = MaildirStore.Files(folder);
        var files = all.Where(f => f.Listed is not null).Select(f => f.Listed!).ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (MsfMessage row in msf.Messages)
            if (row.StoreName is { } name && files.Contains(name)) names.TryAdd(name, names.Count);
        return (new(msf.Messages.Select(m => m.At(m.StoreName is { } name && names.TryGetValue(name, out long place) ? place : null)).ToList(), msf.Diagnostics), names, all.Count);
    }

    // Without one the file is no index: empty, full of zeros after a power cut, or something else.
    private static bool HasDictionary(string msfPath)
    {
        using var reader = new StreamReader(new FileStream(msfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return reader.ReadToEnd().Contains("<(", StringComparison.Ordinal);
    }

    internal static bool IsFromLine(FileStream mbox, long offset)
    {
        Span<byte> bytes = stackalloc byte[6];
        int before = offset == 0 ? 0 : 1;   // the end of the line before it
        mbox.Seek(offset - before, SeekOrigin.Begin);
        bytes = bytes[..mbox.ReadAtLeast(bytes[..(5 + before)], 5 + before, throwOnEndOfStream: false)];
        return bytes.Length == 5 + before && bytes[before..].SequenceEqual("From "u8)
            && (offset == 0 || bytes[0] is (byte)'\n' or (byte)'\r' || offset == 3);   // 3: after a byte order mark
    }

    // An .msf-specific degradation: record on the report AND emit the live WarningEvent so streaming
    // consumers (CLI/GUI) see it, mirroring how parse warnings are surfaced in ConversionRunner.
    private static void Degrade(
        ConversionReport report, Action<ConversionProgressEvent>? onProgress, SourceReference sourceRef, string code, string warning)
    {
        report.RecordWarning(sourceRef, warning, code);
        onProgress?.Invoke(new WarningEvent(sourceRef.SourcePath, sourceRef.Identifier, warning, code));
        report.RecordEnrichmentSource(attempted: true, enriched: false, degraded: true);
    }
}
