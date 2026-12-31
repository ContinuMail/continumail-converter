// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace Mail2Pst.Core.Reverse;

/// <summary>Pictures whose link is written in another way than their Content-ID, such as <c>cid:x%40y</c> for
/// <c>x@y</c>. Thunderbird compares both as they are written, and compares a Content-Location with the link too. So
/// the part gets the link as its location, with a mark that proves later that the location is ours.</summary>
internal static partial class EscapedLinks
{
    internal const string Mark = "X-ContinuMail-Added";
    private const string Location = "Content-Location", Scheme = "cid:";

    // The value as it stands in the HTML source, because that is what Thunderbird compares.
    [GeneratedRegex("""\b(?:src|background|poster|data|href)\s*=\s*(?:"(?<u>[^"]*)"|'(?<u>[^']*)'|(?<u>[^\s"'>]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    /// <summary>Makes Thunderbird show the pictures that Outlook shows. The first link of a picture without a location
    /// becomes its location. Any other needs a copy of the picture: Thunderbird does not list it, and takes the last part
    /// that fits, where Outlook takes the first.</summary>
    /// <param name="later">Gets the copies, for when the mail is sealed. Without it they are added at once.</param>
    /// <param name="exact">The mail came from Thunderbird and is as it was there. What it shows already stays so.</param>
    /// <returns>How many linked files still cannot be found.</returns>
    internal static int Add(MimeEntity? entity, List<Action>? later = null, bool exact = false)
    {
        // Not one byte of protected content may change.
        if (entity is not Multipart parts || IsProtected(entity)) return 0;
        int missing = 0;
        foreach (MimeEntity child in parts.ToList()) missing += Add(child, later, exact);
        if (!parts.ContentType.IsMimeType("multipart", "related")) return missing;   // a rebuilt one need not be a MultipartRelated

        var files = new Files(parts);
        // Each other spelling of a link needs a copy, and a stranger can write thousands of them.
        long room = 4 * files.Size + (64 << 10);
        foreach (string place in LinksTo(parts, files))
        {
            MimePart? shown = files.InThunderbird(place), wanted = files.InOutlook(place) ?? (shown is null ? files.Meant(place) : null);
            if (wanted is null || shown is not null && (exact || files.IsSame(shown, wanted))) continue;
            if (place.Any(char.IsControl) || place != place.Trim()) { missing++; continue; }
            if (shown is null && LocationOf(wanted) is null)
            {
                wanted.Headers.Add(Raw(Mark, "content-location; sha256=" + Hash(wanted, place)));
                wanted.Headers.Add(Raw(Location, place));
                files.Place(wanted, place);
                continue;
            }
            if ((room -= Files.SizeOf(wanted)) < 0) { missing++; continue; }
            void Copy()
            {
                var copy = new MimePart(wanted.ContentType.MediaType, wanted.ContentType.MediaSubtype) { Content = wanted.Content, ContentTransferEncoding = wanted.ContentTransferEncoding, ContentDisposition = new(ContentDisposition.Inline) };
                copy.Headers.Add(Raw(Mark, "copy; sha256=" + Hash(copy, place)));
                copy.Headers.Add(Raw(Location, place));
                parts.Add(copy);
            }
            if (later is null) Copy(); else later.Add(Copy);
        }
        return missing;
    }

    /// <summary>Takes out the copies that <see cref="Add"/> made, when the picture itself is still there.</summary>
    internal static void RemoveCopies(MimeEntity? entity)
    {
        if (entity is not Multipart parts || IsProtected(entity)) return;
        foreach (MimeEntity child in parts.ToList()) RemoveCopies(child);
        var copies = parts.OfType<MimePart>().Where(p => p.Headers[Mark]?.StartsWith("copy;", StringComparison.Ordinal) == true && IsMarked(p, "copy") && IdOf(p) is null).ToHashSet();
        if (copies.Count == 0) return;
        // Anybody can write the mark. What it stands for has to be shown without it, by the same rule that made it.
        var files = new Files(parts, copies);
        copies.RemoveWhere(c => LocationOf(c) is not { } place || (files.InOutlook(place) ?? files.Meant(place)) is not { } picture || !files.IsSame(picture, c));
        foreach (MimePart copy in copies) parts.Remove(copy);
    }

    /// <summary>How many links show a picture in Thunderbird, and in Outlook none or another one.</summary>
    /// <param name="swaps">Gets the pairs of parts that change places in the PST, so that Outlook, which takes the first one, shows the picture that Thunderbird shows. The links that they put right do not count.</param>
    internal static int OtherInOutlook(MimeEntity? entity, List<(MimePart Shown, MimePart First)>? swaps = null)
    {
        if (entity is not Multipart parts || IsProtected(entity)) return 0;
        int count = parts.Sum(p => OtherInOutlook(p, swaps));
        if (!parts.ContentType.IsMimeType("multipart", "related")) return count;
        var files = new Files(parts);
        List<string> wrong = LinksTo(parts, files).Where(place => IsOther(place, files)).ToList();
        if (swaps is null || wrong.Count == 0) return count + wrong.Count;
        List<MimePart> order = parts.OfType<MimePart>().ToList();
        var places = order.Select((part, i) => (part, i)).ToDictionary(p => p.part, p => p.i);
        var pairs = new List<(MimePart Shown, MimePart First)>();
        var used = new HashSet<MimePart>();
        foreach (string place in wrong)
        {
            if (files.InThunderbird(place) is not { } shown || files.InOutlook(place) is not { } first || !shown.ContentType.IsMimeType("image", "*") || IsOurs(first) || used.Contains(shown) || used.Contains(first)) continue;
            used.UnionWith([shown, first]);
            pairs.Add((shown, first));
            (order[places[shown]], order[places[first]]) = (first, shown);
        }
        var after = new Files(order);
        int left = LinksTo(parts, files).Count(place => IsOther(place, after));
        if (pairs.Count == 0 || left >= wrong.Count) return count + wrong.Count;
        swaps.AddRange(pairs);
        return count + left;

        bool IsOther(string place, Files inPst) => files.InThunderbird(place) is { } shown && !IsOurs(shown) && (inPst.InOutlook(place) is not { } other || !files.IsSame(shown, other));
    }

    private static bool IsCid(string link) => link.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    /// <summary>The parts by their names, so that many links and many parts stay quick.</summary>
    private sealed class Files
    {
        private readonly Dictionary<string, (MimePart First, MimePart Last, int Count)> _ids = new(StringComparer.Ordinal), _anyCase = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MimePart> _firstAt = new(StringComparer.Ordinal), _lastNamed = new(StringComparer.Ordinal);
        private readonly Dictionary<MimePart, string> _hashes = [];

        internal Files(IEnumerable<MimeEntity> parts, IReadOnlySet<MimePart>? except = null)
        {
            foreach (MimePart part in parts.OfType<MimePart>())
            {
                if (except?.Contains(part) == true) continue;
                string? id = IdOf(part), location = LocationOf(part);
                if (id is null && part.Headers[Location] is null) continue;
                Count++;
                Size += SizeOf(part);
                if (id is not null)
                {
                    foreach (var ids in new[] { _ids, _anyCase }) ids[id] = ids.TryGetValue(id, out var known) ? (known.First, part, known.Count + 1) : (part, part, 1);
                    _lastNamed[Scheme + id] = part;
                }
                if (location is not null) Place(part, location);
            }
        }

        internal int Count { get; }
        internal long Size { get; }

        internal static long SizeOf(MimePart part) => part.Content?.Stream is { CanSeek: true } stream ? stream.Length : 0;

        internal void Place(MimePart part, string location) { _firstAt.TryAdd(location, part); _lastNamed[location] = part; }

        internal bool IsPlace(string link) => _firstAt.ContainsKey(link);

        internal MimePart? InThunderbird(string place) => _lastNamed.GetValueOrDefault(place);

        // It does not find a cid with a space, not even when the ID is spelled the same.
        internal MimePart? InOutlook(string place) => WebUtility.HtmlDecode(place) is var link && !IsCid(link) ? _firstAt.GetValueOrDefault(link)
            : !link.Contains(' ') && _anyCase.TryGetValue(link[Scheme.Length..], out var found) ? found.First : null;

        /// <summary>The picture of a link that Outlook does not find either, when it is clear which one it is.</summary>
        internal MimePart? Meant(string place)
        {
            if (!IsCid(place) || WebUtility.HtmlDecode(place) is not { } link || !IsCid(link)) return null;
            string id = Uri.UnescapeDataString(link[Scheme.Length..]);
            return (_ids.TryGetValue(id, out var fits) || _anyCase.TryGetValue(id, out fits)) && fits.Count == 1 ? fits.First : null;
        }

        internal bool IsSame(MimePart one, MimePart other) => one == other || ContentOf(one) == ContentOf(other);

        private string ContentOf(MimePart part) => _hashes.TryGetValue(part, out string? known) ? known : _hashes[part] = Hash(part, "", "");
    }

    // The links as Thunderbird looks for them. One that is no cid matters only when a file has it as its location.
    private static List<string> LinksTo(Multipart parts, Files files) => files.Count == 0 ? [] :
        Html(parts).SelectMany(Links).Select(l => IsCid(l) ? Scheme + l[Scheme.Length..] : l).Distinct(StringComparer.Ordinal)
            .Where(l => IsCid(l) || files.IsPlace(l)).ToList();

    /// <summary>True when the mark proves that the location of this part was added on export and nothing changed since.</summary>
    internal static bool IsOurs(MimePart part) =>
        IsMarked(part, "content-location");

    private static bool IsMarked(MimePart part, string kind) => part.Headers[Mark] is { } mark && LocationOf(part) is { } place &&
        part.Headers.Count(h => h.Field.Equals(Location, StringComparison.OrdinalIgnoreCase)) == 1 &&
        mark.Trim() == kind + "; sha256=" + Hash(part, place);

    /// <summary>The ID as it is written. MimeKit leaves out the spaces in it, and does not decode it.</summary>
    internal static string? IdOf(MimeEntity part)
    {
        if (string.IsNullOrEmpty(part.ContentId) || part.Headers.FirstOrDefault(h => h.Id == HeaderId.ContentId) is not { } header) return null;
        string raw = Encoding.Latin1.GetString(header.RawValue);
        if (raw.AsSpan().Trim() is var held && !held.ContainsAny(' ', '\t') && !held.Contains("=?", StringComparison.Ordinal) && Ascii.IsValid(held)) return part.ContentId;
        string value = Rfc2047.DecodeText(Encoding.Latin1.GetBytes(Fold().Replace(raw, " "))).Trim();
        return value.StartsWith('<') && value.IndexOf('>') == value.Length - 1 && value.Length > 2 && value.LastIndexOf('<') == 0 ? value[1..^1] : part.ContentId;
    }

    /// <summary>Writes the ID as it is, where MimeKit refuses a space and encodes other letters.</summary>
    internal static void SetId(MimeEntity part, string id)
    {
        if (id.Contains(' ') || !Ascii.IsValid(id))
        {
            if (id.Length == 0 || id != id.Trim() || id.Any(c => char.IsControl(c) || c is '<' or '>')) throw new FormatException();
            part.Headers.Remove(HeaderId.ContentId);
            part.Headers.Add(Raw("Content-ID", "<" + id + ">"));
        }
        else part.ContentId = id;
    }

    /// <summary>The location as it is written. MimeKit has none when it does not find the address well formed. Line
    /// breaks inside an address do not belong to it (RFC 2557, 4.4.2).</summary>
    internal static string? LocationOf(MimeEntity part)
    {
        if (part.Headers.FirstOrDefault(h => h.Id == HeaderId.ContentLocation) is not { } header) return null;
        string value = Rfc2047.DecodeText(Encoding.Latin1.GetBytes(Fold().Replace(Encoding.Latin1.GetString(header.RawValue), ""))).Trim();
        return value.Length == 0 ? null : value;
    }

    [GeneratedRegex(@"\r?\n[ \t]*")]
    private static partial Regex Fold();

    /// <summary>A field on one line and without encoding. Thunderbird does not find a location that is folded.</summary>
    internal static Header Raw(string name, string value)
    {
        var header = new Header(name, string.Empty);
        header.SetRawValue(Encoding.UTF8.GetBytes(" " + value + "\r\n"));
        return header;
    }

    private static IEnumerable<string> Links(TextPart html)
    {
        string text;
        try { text = html.Text; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or DecoderFallbackException) { text = html.GetText(Encoding.Latin1); }
        return Link().Matches(text).Select(m => m.Groups["u"].Value);
    }

    private static bool IsProtected(MimeEntity entity) => entity.ContentType.IsMimeType("multipart", "signed") || entity.ContentType.IsMimeType("multipart", "encrypted");

    private static IEnumerable<TextPart> Html(MimeEntity entity) => entity switch
    {
        _ when IsProtected(entity) => [],
        Multipart parts => parts.SelectMany(Html),
        TextPart { IsHtml: true, IsAttachment: false } html => [html],
        _ => [],
    };

    // Over the decoded content: a program may encode the same picture anew.
    private static string Hash(MimePart part, string place, string? id = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{id ?? IdOf(part)}\n{place}\n"));
        using (var sink = new HashStream(hash)) part.Content?.DecodeTo(sink);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private sealed class HashStream(IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
    }
}
