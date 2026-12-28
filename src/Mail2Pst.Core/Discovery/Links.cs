// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Mail2Pst.Core.Discovery;

/// <summary>
/// Tells a link to another place from a file that only is stored in another way. Windows marks both with the attribute
/// ReparsePoint, also the files of OneDrive and those that a server stores once for many. Those are read like any file.
/// </summary>
internal static class Links
{
    private const uint StandsForAnotherPlace = 0x20000000;      // IsReparseTagNameSurrogate of Windows

    public static bool Is(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && IsMarked(entry.FullName);
    public static bool Is(string path, FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0 && IsMarked(path);

    private static bool IsMarked(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        nint search = FindFirstFileW(full, out FindData found);
        if (search == -1) return true;       // when nobody can tell, it is not followed
        FindClose(search);
        return (found.Tag & StandsForAnotherPlace) != 0;
    }

    /// <summary>Where the link leads, or null.</summary>
    public static string? Target(string link)
    {
        try { return (Directory.Exists(link) ? Directory.ResolveLinkTarget(link, true) : File.ResolveLinkTarget(link, true) ?? Directory.ResolveLinkTarget(link, false))?.FullName; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A drive that is not connected. The link still says which one.
            try { return new FileInfo(link).LinkTarget; }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>The path without the links in it, so that one file has one path. Folders that were seen are kept in <paramref name="known"/>.</summary>
    public static string Physical(string path, System.Collections.Generic.Dictionary<string, string> known)
    {
        if (known.TryGetValue(path, out string? real)) return real;
        if (Path.GetDirectoryName(path) is not { Length: > 0 } above) return known[path] = path;
        real = Path.Combine(Physical(above, known), Path.GetFileName(path));
        try
        {
            if (Is(real, File.GetAttributes(real)) && Target(real) is { } target)
            {
                known[path] = real;      // so that links in a circle end here
                real = Physical(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)), known);      // the way to it can have links too
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return known[path] = real;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, ReadLow, ReadHigh, WrittenLow, WrittenHigh;      // no long, which would move them
        public uint SizeHigh, SizeLow, Tag, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstFileW(string path, out FindData found);

    [DllImport("kernel32.dll")]
    private static extern bool FindClose(nint search);
}
