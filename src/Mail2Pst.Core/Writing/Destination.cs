// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Looks at the place for the result before the work starts. A long run must not end with an error that was certain from
/// the beginning. Where nobody can tell, the run goes on.
/// </summary>
internal static class Destination
{
    /// <summary>FAT32 cannot hold a file of 4 GB. A PST grows in steps, so it stops well before.</summary>
    internal const long FatPartMB = 3800;

    internal sealed record Disk(string Format, long Free);

    /// <summary>For tests: another disk than the real one.</summary>
    internal static AsyncLocal<Func<string, Disk?>?> Look { get; } = new();

    /// <summary>The full path. Windows drops a space or a dot at the end of a name, and then every later step must do so too.</summary>
    /// <param name="atLeast">Bytes that the result needs in any case, or 0 when that is not known.</param>
    /// <param name="profile">The profile that the mail comes from, when that is known.</param>
    internal static string Check(string path, long atLeast, string? profile = null)
    {
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && Path.GetPathRoot(full) is { Length: > 0 } root && !IsThere(root))
            throw new IOException($"The drive or network folder of “{full}” cannot be reached. Connect it, or choose another folder.").Shown();
        if (MailOf(profile, full) is { } moved)
            throw new IOException((Path.TrimEndingDirectorySeparator(full).Equals(Path.TrimEndingDirectorySeparator(moved), StringComparison.OrdinalIgnoreCase)
                ? $"Thunderbird keeps mail in “{full}”. " : $"“{full}” is inside “{moved}”, where Thunderbird keeps mail. ") + "Choose a folder outside it, so that nothing is added to your mail data.").Shown();
        if (ProfileAround(full) is { } around)
            throw new IOException($"“{full}” is inside the Thunderbird profile “{around}”. Choose a folder outside it, so that nothing is added to your mail data.").Shown();
        if (atLeast > 0 && DiskOf(full) is { } disk && disk.Free < atLeast)
            throw new IOException($"There is not enough space for the result: {Size(disk.Free)} free, and at least {Size(atLeast)} needed. Make space, or choose another drive.").Shown();
        return full;
    }

    internal static bool IsFat(string path) => DiskOf(Path.GetFullPath(path)) is { Format: "FAT32" or "FAT" or "msdos" or "vfat" };

    /// <summary>The text for an error while writing there. FAT32 reports a file that is too large in the same way as a full disk.</summary>
    internal static string Explain(Exception error, string path, string fallback)
    {
        string text = UserMessage.ForError(error, fallback);
        try
        {
            if (error is UnauthorizedAccessException && !error.Data.Contains("ShowToUser") && ClosedFolder(path) is { } closed)
                return $"{fallback} There is no permission to write in “{closed}”. Choose another folder.";
            return text.EndsWith("The disk is full.", StringComparison.Ordinal) && IsFat(path)
                ? $"{fallback} The disk is full, or a file reached 4 GB. This drive has the format FAT32, which cannot hold larger files. Choose another drive." : text;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException) { return text; }
    }

    /// <summary>The folder for the result, or the nearest one above it that is there, when nothing can be written in it.</summary>
    private static string? ClosedFolder(string path)
    {
        string? folder = Path.GetFullPath(path);
        while (folder is not null && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder);
        if (folder is null) return null;
        try
        {
            using var trial = new FileStream(Path.Combine(folder, $".continumail-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return null;
        }
        catch (UnauthorizedAccessException) { return folder; }
    }

    private static bool IsThere(string root)
    {
        var look = System.Threading.Tasks.Task.Run(() => Directory.Exists(root));
        return look.Wait(TimeSpan.FromSeconds(15)) && look.Result;
    }

    private static string? ProfileAround(string full)
    {
        // The folder itself is often new, so only what is there can be a link.
        for (string? at = Links.Physical(Path.TrimEndingDirectorySeparator(full), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)); at is not null; at = Path.GetDirectoryName(at))
            if (IsProfile(at)) return at;
        return null;
    }

    // Other programs have a file with this name too.
    private static bool IsProfile(string folder)
    {
        string settings = Path.Combine(folder, "prefs.js");
        try
        {
            return File.Exists(settings) && (new[] { "Mail", "ImapMail" }.Select(s => Path.Combine(folder, s)).Any(s => Directory.Exists(s) && Directory.EnumerateDirectories(s).Any())
                || PrefsAccountReader.Read(settings, out SettingsState state).Count > 0 || state == SettingsState.Unreadable
                || state == SettingsState.Damaged && File.ReadAllText(settings) is var text && (text.Contains("user_pref") || text.Contains('\0')));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>The folder with mail of this profile that the result would be in, or null.</summary>
    private static string? MailOf(string? profile, string full)
    {
        if (profile is null || !File.Exists(Path.Combine(profile, "prefs.js"))) return null;
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string result = Links.Physical(Path.TrimEndingDirectorySeparator(full), links);
        foreach (string place in PrefsAccountReader.Read(Path.Combine(profile, "prefs.js")).Values.Where(a => !a.IsRemoved).Select(MailProfileDiscovery.FullPlace).OfType<string>().Concat(IsProfile(profile) ? [Path.GetFullPath(profile)] : []))
        {
            string at = Path.TrimEndingDirectorySeparator(Links.Physical(Path.TrimEndingDirectorySeparator(place), links));
            if (result.Equals(at, StringComparison.OrdinalIgnoreCase)
                || !IsForEverything(at) && result.StartsWith(at + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return place;
        }
        return null;
    }

    // Somebody can keep mail straight in "Documents" or on a drive of its own. A folder in there is not a part of the mail.
    private static bool IsForEverything(string folder)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.GetDirectoryName(folder) is null || (home + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(home, "Downloads") }.Contains(folder, StringComparer.OrdinalIgnoreCase);
    }

    private static Disk? DiskOf(string full)
    {
        string? at = full;
        while (at is not null && !Directory.Exists(at)) at = Path.GetDirectoryName(at);
        if (at is null) return null;
        if (Look.Value is { } look) return look(at);
        if (!OperatingSystem.IsWindows())
            try { return new DriveInfo(at) is var drive ? new(drive.DriveFormat, drive.AvailableFreeSpace) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        // A drive can be connected as a folder, and a network folder has no letter. DriveInfo knows neither.
        if (!Path.EndsInDirectorySeparator(at)) at += Path.DirectorySeparatorChar;
        if (!GetDiskFreeSpaceExW(at, out ulong free, out _, out _)) return null;
        var volume = new StringBuilder(at.Length + 261);
        var format = new StringBuilder(261);
        bool known = GetVolumePathNameW(at, volume, volume.Capacity) && GetVolumeInformationW(volume.ToString(), null, 0, 0, 0, 0, format, format.Capacity);
        return new(known ? format.ToString() : "", (long)Math.Min(free, long.MaxValue));
    }

    private static string Size(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB"
        : (bytes / (1L << 20)).ToString(CultureInfo.InvariantCulture) + " MB";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong free, out ulong total, out ulong totalFree);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder volume, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string volume, StringBuilder? name, int nameLength, nint serial, nint longest, nint flags, StringBuilder format, int formatLength);
}
