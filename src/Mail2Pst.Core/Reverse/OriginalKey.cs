// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// The key with which the export seals the originals that it puts into mails (<see cref="OriginalFormat"/>). A mail can
/// come from anybody, but nobody can send a file that lies beside it. It is made from the number that every PST gets by
/// chance, so the same PST gives the same files.
/// </summary>
internal static class OriginalKey
{
    /// <summary>In the folder of the account. Thunderbird shows no folder for a name that begins with a full stop, and copies the file on import.</summary>
    internal const string FileName = ".continumail-original.json";

    /// <summary>
    /// The key of the export that a mail came from, beside the bytes that it sealed. Outlook gives a value of this range to
    /// nobody who gets the mail, and to no other store.
    /// </summary>
    internal const PSTFileFormat.PropertyID Property = (PSTFileFormat.PropertyID)0x6613;
    internal const int Length = 32;

    private const int MostBytes = 1 << 20;

    /// <param name="store">PidTagRecordKey of the PST, in hexadecimal digits.</param>
    internal static byte[] Of(string store) => SHA256.HashData(Encoding.ASCII.GetBytes("ContinuMail original " + store));

    /// <param name="keys">Of this PST, and of those that its unchanged mail came from.</param>
    internal static void Write(string path, IReadOnlyList<byte[]> keys)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        JsonSerializer.Serialize(file, new { schemaVersion = 1, key = Convert.ToHexString(keys[0]), others = keys.Skip(1).Select(Convert.ToHexString) }, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The keys that can belong to the mail in this file. The user can have moved it to any folder of the profile.</summary>
    internal static IReadOnlyList<byte[]> Near(string mailFile)
    {
        var found = new List<byte[]>();
        string? folder = Path.GetDirectoryName(Path.GetFullPath(mailFile));
        for (; folder is not null; folder = Path.GetDirectoryName(folder))
        {
            Add(Path.Combine(folder, FileName));
            if (!folder.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase)) break;
        }
        // Outside a profile the folder can be any on the disk, so nothing more is looked for.
        if (Path.GetDirectoryName(folder) is { } all && IsMail(all) && Path.GetDirectoryName(all) is { } profile)
            foreach (string kind in Kinds)
                if (Directory.Exists(Path.Combine(profile, kind)))
                    foreach (string path in Directory.EnumerateFiles(Path.Combine(profile, kind), FileName,
                        new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })) Add(path);
        return found;

        void Add(string path)
        {
            foreach (byte[] key in Read(path))
                if (!found.Exists(k => k.AsSpan().SequenceEqual(key))) found.Add(key);
        }
    }

    private static readonly string[] Kinds = ["Mail", "ImapMail"];
    private static bool IsMail(string folder) => Array.Exists(Kinds, k => k.Equals(Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<byte[]> Read(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MostBytes) return [];
            using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(path));
            if (json.RootElement.GetProperty("schemaVersion").GetInt32() != 1) return [];
            IEnumerable<JsonElement> all = [json.RootElement.GetProperty("key"), .. json.RootElement.TryGetProperty("others", out JsonElement others) ? others.EnumerateArray() : default];
            return all.Select(k => k.GetString()).Where(k => k is { Length: 2 * Length }).Select(k => Convert.FromHexString(k!)).ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException) { return []; }
    }
}
