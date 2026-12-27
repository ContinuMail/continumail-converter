// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>Reads the texts of a PST that are not simply Unicode. The export and its check share these rules.</summary>
internal static class StoredText
{
    internal const PropertyID MessagePage = (PropertyID)0x3FFD, NativeBody = (PropertyID)0x1016;
    private const uint Store = 0x21;

    /// <summary>Lets every text of a message be read as it was: with the characters that a PST cannot hold, and from 8 bits.</summary>
    internal static void Prepare(MessageObject note, PSTFolder folder)
    {
        AllowEightBit(note, folder);
        try { note.PC.Restore = Writing.NullCharacters.ReaderOf(note.PC); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
    }

    /// <summary>Its code page counts, then that of the folder and of the store.</summary>
    private static void AllowEightBit(MessageObject note, PSTFolder folder) => note.PC.DecodeString8 = bytes =>
    {
        foreach (Func<PropertyContext> source in new Func<PropertyContext>[] { () => note.PC, () => folder.PC, () => PSTNode.GetPSTNode(folder.File, new NodeID(Store)).PC })
            if (Page(source) is { } page && TextDecoder.StrictPage(bytes, page) is { } text) return text;
        return bytes.All(b => b is > 0 and < 0x80) ? System.Text.Encoding.ASCII.GetString(bytes)
            : throw new InvalidDataException("8-bit text without a fitting code page");
    };

    private static int? Page(Func<PropertyContext> source)
    {
        try { return source()?.GetInt32Property(MessagePage) is { } page and not 0 ? page : null; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }

    /// <summary>A list of texts, which can be 8-bit like any other text.</summary>
    internal static List<string> Names(PropertyContext pc, PropertyContextRecord record, byte[] data) =>
        PropertyContext.DeserializeMultiString(data, record.wPropType == PropertyTypeName.PtypMultiString8 ? pc.DecodeString8 : null);

    internal static string? Column(MessageObject note, int row, PropertyID id)
    {
        TableContext table = note.RecipientsTable;
        string? text = table.ContainsPropertyColumn(id, PropertyTypeName.PtypString) ? table.GetStringProperty(row, id) : null;
        if (text is not null) return note.PC.Restore?.Invoke(Writing.NullCharacters.OfReceiver, text) ?? text;
        int narrow = table.FindColumnIndexByPropertyTag(id, PropertyTypeName.PtypString8);
        return narrow >= 0 && table.GetPropertyValue(row, narrow) is { } bytes ? note.PC.DecodeString8(bytes) : null;
    }

    /// <param name="Html">The HTML that was made of the RTF. Null when there is none.</param>
    /// <param name="Rtf">What the texts were made of. Null when the RTF is not used.</param>
    /// <param name="Web">The stored HTML is used.</param>
    /// <param name="Differ">The mail holds another text or another look than the one that is used, or Outlook shows none.</param>
    /// <param name="Keep">All texts have to be kept as they are, for the way back.</param>
    internal sealed record Body(string? Plain, string? Html, RtfBody? Rtf, bool Web = false, bool Differ = false)
    {
        internal bool Keep { get; init; } = Differ;
    }

    /// <summary>
    /// The text that Outlook 16 shows, for a mail that has more than one. PidTagNativeBody can name the plain text or the
    /// HTML, and otherwise the RTF is shown when there is one. Outlook does so whatever PidTagRtfInSync says, unlike
    /// [MS-OXBBODY] 2.1.3.1. A stored plain text stays beside the text that is shown. When the texts say the same, the
    /// HTML is used, because nothing has to be converted then.
    /// </summary>
    /// <param name="web">The stored HTML; null when there is none.</param>
    /// <param name="rtf">Null when there is none or nobody can read it.</param>
    internal static Body Choose(string? plain, string? web, RtfBody? rtf, int? native)
    {
        const int plainText = 1, formatted = 2, html = 3;
        bool noPlain = string.IsNullOrWhiteSpace(plain);
        // Outlook shows nothing when the plain text is named and blank. A reader would miss the text that is there.
        bool blank = native == plainText && noPlain && plain is not null;
        if (web is not null)
        {
            var page = new RtfBody(web, null, true);
            bool differ = rtf is not null && !SameText(RtfBodyConverter.TextIn(page), rtf);
            if (native == plainText && !noPlain)
                return SameText(plain!, page) ? new(plain, null, null, Web: true, Differ: differ) : new(plain, null, null, Differ: true);
            // An RTF without any text hides the HTML in Outlook. A reader would miss the text that is there.
            if (native == html || rtf is null || !RtfBodyConverter.HasContent(rtf) || !differ && (rtf.Encapsulated || rtf.Html is null))
                return new(plain, null, null, Web: true, Differ: differ || blank);
            return new(noPlain || rtf.Html is null ? rtf.Plain : plain, rtf.Html, rtf, Differ: true);
        }
        if (rtf is null) return new(plain, null, null);
        if (noPlain)
            // A blank text next to blank RTF is simply an empty message.
            return !string.IsNullOrEmpty(plain) && !RtfBodyConverter.HasContent(rtf) ? new(plain, null, null) : new(rtf.Plain, rtf.Html, rtf, Differ: blank) { Keep = blank || native == plainText };
        bool same = SameText(plain!, rtf);
        if (rtf.Html is null) return !same && native != plainText && RtfBodyConverter.HasContent(rtf) ? new(rtf.Plain, null, rtf, Differ: true) : new(plain, null, null, Differ: !same);
        bool used = native != plainText && (native == formatted || rtf.Encapsulated || rtf.Formatted || !same);
        return used ? new(plain, rtf.Html, rtf) : new(plain, null, null, Differ: !same);
    }

    /// <summary>Spaces and ends of lines are not compared, because the two formats have their own.</summary>
    internal static bool SameText(string plain, RtfBody rtf)
    {
        return Signs(RtfBodyConverter.TextIn(rtf)).SequenceEqual(Signs(plain));
        static IEnumerable<char> Signs(string text) => text.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c));
    }
}
