// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Mail2Pst.Core.Reverse;

/// <param name="File">Relative to the mail folder, with "/".</param>
/// <param name="FirstMail">SHA-256 of the first mail, see <see cref="FolderNameTable.FirstMailOf"/>. Null when the folder is empty.</param>
/// <param name="Parent">The file of the folder that this one was in, when it had to be put beside it.</param>
/// <param name="IsTop">Its mail lay at the top of the PST, outside every folder.</param>
public sealed record FolderNameEntry(string File, string Name, string? FirstMail, string? Parent = null, bool IsTop = false);

/// <summary>
/// The exact names of the folders whose file has another name, for when their index is lost, and the places of those that
/// are not where they were in the PST. A name from here is only
/// right while the file is still the one that we wrote: the user may have made a new folder with the same file name.
/// The report cannot be used for this, because it hides addresses in names.
/// </summary>
internal static class FolderNameTable
{
    /// <summary>Thunderbird would show the file as a mail folder without the full stop in front.</summary>
    internal const string FileName = ".continumail-folders.json";
    private const int MaxFileSize = 64 << 20, MaxMail = 1 << 20, MaxChanged = 1 << 18;      // the last for lines that are left out

    public static void Write(string path, IEnumerable<FolderNameEntry> entries)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        JsonSerializer.Serialize(file, new { schemaVersion = 1, folders = entries.Select(e => new { file = e.File, name = e.Name, firstMail = e.FirstMail, parent = e.Parent, top = e.IsTop }) },
            new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.Default });
    }

    /// <summary>Null when the file is damaged or of another version.</summary>
    public static IReadOnlyDictionary<string, FolderNameEntry>? Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileSize) return null;
            using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(path));
            if (json.RootElement.GetProperty("schemaVersion").GetInt32() != 1) return null;
            var found = new Dictionary<string, FolderNameEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement folder in json.RootElement.GetProperty("folders").EnumerateArray())
                if (folder.GetProperty("file").GetString() is not { } file || folder.GetProperty("name").GetString() is not { } name ||
                    !found.TryAdd(file, new(file, name, folder.GetProperty("firstMail").GetString(),
                        folder.TryGetProperty("parent", out JsonElement parent) ? parent.GetString() : null, folder.TryGetProperty("top", out JsonElement top) && top.GetBoolean()))) return null;
            return found;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The first mail without the line that begins it and without the lines that Thunderbird changes, so that reading,
    /// marking and compacting leave it equal. Null for an empty file.
    /// </summary>
    public static string? FirstMailOf(string mboxFile)
    {
        using var file = new FileStream(mboxFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] data = new byte[(int)Math.Min(file.Length, MaxMail + MaxChanged)];
        ReadOnlySpan<byte> rest = data.AsSpan(0, file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false));
        if (rest.IsEmpty) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool header = true;
        int room = MaxMail;
        for (bool first = true; !rest.IsEmpty; first = false)
        {
            int end = rest.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            if (line is [.. var text, (byte)'\r']) line = text;
            if (line.StartsWith("From "u8)) { if (first) continue; break; }
            header &= !line.IsEmpty;
            if (header && line.StartsWith("X-Mozilla-"u8)) continue;
            if (line.Length >= room) { hash.AppendData(line[..room]); break; }
            hash.AppendData(line);
            hash.AppendData("\n"u8);
            room -= line.Length + 1;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
