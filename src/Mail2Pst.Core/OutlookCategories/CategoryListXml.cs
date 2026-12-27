// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace Mail2Pst.Core.OutlookCategories;

/// <summary>
/// Pure string transforms over the Outlook master category list XML — the CategoryList FAI's
/// <c>PidTagRoamingXmlStream</c> (MS-OXOCFG §2.2.5.1.1). No COM/Outlook types, so it is fully unit-testable;
/// the CLI's late-bound COM shim handles only the binary read/write of that stream.
/// </summary>
public static class CategoryListXml
{
    private const string DefaultNamespace = "CategoryList.xsd";
    private const char Bom = '﻿';

    /// <summary>XML has no place for most control characters, not even as a code. Outlook's list is XML.</summary>
    internal static bool CanHold(string name)
    {
        for (int i = 0; i < name.Length; i++)
            if (!XmlConvert.IsXmlChar(name[i]) && !(i + 1 < name.Length && XmlConvert.IsXmlSurrogatePair(name[i + 1], name[i]) && ++i > 0)) return false;
        return true;
    }

    /// <summary>Category names present in the list, compared OrdinalIgnoreCase. Empty/whitespace input
    /// yields an empty set. Throws <see cref="FormatException"/> on malformed (non-empty) XML.</summary>
    public static IReadOnlySet<string> ReadNames(string xml)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        XmlElement? root = Load(xml).DocumentElement;
        if (root is null) return names;
        foreach (XmlNode node in root.ChildNodes)
            if (node is XmlElement el && el.LocalName == "category")
            {
                string name = el.GetAttribute("name");
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
        return names;
    }

    /// <summary>Name → OlCategoryColor (1-25) for every &lt;category&gt; carrying a valid 0-based
    /// <c>color</c> attribute (value = xml color + 1, inverting <see cref="Append"/>). Names compared
    /// OrdinalIgnoreCase, last-wins on duplicates. Categories with a missing/unparseable color are
    /// skipped. Empty input → empty map. Throws <see cref="FormatException"/> on malformed XML.</summary>
    /// <param name="withoutColour">Gives the categories that have no colour too, with 0. Outlook writes -1 for them.</param>
    public static IReadOnlyDictionary<string, int> ReadNameToColourIndex(string xml, bool withoutColour = false)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        XmlElement? root = Load(xml).DocumentElement;
        if (root is null) return map;
        foreach (XmlNode node in root.ChildNodes)
            if (node is XmlElement el && el.LocalName == "category")
            {
                string name = el.GetAttribute("name");
                if (string.IsNullOrEmpty(name)) continue;
                // Only accept a valid 0-based index (0..24 → OlCategoryColor 1..25); skip missing/invalid/out-of-range.
                if (int.TryParse(el.GetAttribute("color"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int zeroBased)
                    && zeroBased >= 0 && zeroBased <= 24)
                    map[name] = zeroBased + 1;
                else if (withoutColour) map[name] = 0;
            }
        return map;
    }

    /// <summary>Appends one &lt;category&gt; node per addition (name + OlCategoryColor 1-25) and returns the
    /// new XML as a string with a BOM-free <c>&lt;?xml version="1.0"?&gt;</c> declaration (the format Outlook
    /// expects). Empty/whitespace input starts a fresh list. Refreshes <c>lastSavedTime</c>. Throws
    /// <see cref="FormatException"/> on malformed (non-empty) XML.</summary>
    public static string Append(string xml, IReadOnlyList<(string Name, int OutlookColor)> additions)
    {
        ArgumentNullException.ThrowIfNull(additions);
        XmlDocument doc = Load(xml);
        XmlElement root = doc.DocumentElement!;
        string ns = root.NamespaceURI;

        foreach ((string name, int outlookColor) in additions)
        {
            XmlElement cat = doc.CreateElement("category", ns);
            cat.SetAttribute("name", name); // SetAttribute escapes &, <, ", and any unicode safely
            // The XML 'color' is the 0-based MS-OXOCFG index; OlCategoryColor (1-25) is that index + 1.
            cat.SetAttribute("color", (outlookColor - 1).ToString(CultureInfo.InvariantCulture));
            cat.SetAttribute("keyboardShortcut", "0");
            cat.SetAttribute("usageCount", "0"); // present on Outlook-written nodes; new categories start unused
            cat.SetAttribute("guid", Guid.NewGuid().ToString("B").ToUpperInvariant()); // {XXXXXXXX-....}
            root.AppendChild(cat);
        }
        // Refresh lastSavedTime; lastSavedSession is intentionally left untouched — it (with lastSavedTime)
        // lets a *running* Outlook decide its cached list is stale, which only matters if we ever support
        // applying against an open Outlook. Today --apply requires Outlook closed, so there is no cache.
        root.SetAttribute("lastSavedTime",
            DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture));
        return Serialize(doc);
    }

    // Loads the XML, tolerating a leading UTF-8 BOM / surrounding whitespace, and synthesizing a fresh
    // <categories> root for empty input. Wraps parse failures in FormatException so callers report a clear,
    // actionable error rather than a raw XmlException.
    private static XmlDocument Load(string xml)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        string trimmed = (xml ?? string.Empty).Trim(Bom, ' ', '\t', '\r', '\n');
        if (trimmed.Length == 0)
        {
            doc.AppendChild(doc.CreateXmlDeclaration("1.0", null, null));
            doc.AppendChild(doc.CreateElement("categories", DefaultNamespace));
            return doc;
        }
        try { doc.LoadXml(trimmed); }
        catch (Exception ex) when (ex is XmlException or ArgumentException) { throw new FormatException("The Outlook category list XML is malformed.", ex); }
        if (doc.DocumentElement is null)
            throw new FormatException("The Outlook category list XML has no root element.");
        return doc;
    }

    private static string Serialize(XmlDocument doc)
    {
        // The writer reports UTF-8, so the declaration is emitted as <?xml version="1.0" encoding="utf-8"?> —
        // which AGREES with the UTF-8 bytes the caller writes to the stream. The StringWriter default reports
        // UTF-16, which would emit encoding="utf-16" and contradict those bytes (Outlook's reader then fails);
        // overriding Encoding is what avoids that trap.
        var settings = new XmlWriterSettings { OmitXmlDeclaration = false };
        var sw = new Utf8StringWriter();
        using (XmlWriter w = XmlWriter.Create(sw, settings)) doc.Save(w);
        return sw.ToString();
    }

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
