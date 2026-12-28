// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System.Collections.Generic;
using Mail2Pst.Core.Msf;

namespace Mail2Pst.Core.Discovery;

public sealed record DiscoveredSource(
    string Path, string Type, IReadOnlyList<string> TargetFolderPath, string DisplayName, long SourceBytes,
    string? MsfPath, string? AccountId = null)
{
    public FolderState State { get; init; }
    /// <summary>Whether there is mail to read, in one file or in many. Otherwise the run only makes the folder and says why.</summary>
    public bool IsReadable => !Parsing.FolderWithoutMail.Is(Type);
    /// <summary>How many mails Thunderbird lists here, where that is worth saying: the file has none, or cannot be read. Null when it is not known.</summary>
    public int? ListedMessages { get; init; }
    /// <summary>For a link that was not followed: where it leads.</summary>
    public string? Place { get; init; }
}

/// <summary>Why a folder or an account shows the mail that it shows. Only <see cref="Empty"/> means that there is none.</summary>
public enum FolderState
{
    Ok,
    /// <summary>The file was read and has no mail, and Thunderbird lists none either.</summary>
    Empty,
    /// <summary>There is an index, but its mail is not on this computer.</summary>
    IndexOnly,
    /// <summary>It has files, but not where mail belongs, so they are not read.</summary>
    NotRead,
    /// <summary>A folder on the mail server that Thunderbird has never opened, so nothing here says what is in it.</summary>
    NotOpened,
    /// <summary>The mail is in another place, which was not read.</summary>
    Moved,
    /// <summary>New mail goes to another account.</summary>
    DeliversElsewhere,
    Unreadable,
    Unsupported,
    /// <summary>Thunderbird has the account, but there is no folder with mail for it.</summary>
    NoFolder,
}

/// <summary>Something to know about an account that its folders do not show.</summary>
/// <param name="AccountId">The account in this profile that it is about. Null when none of its folders was found.</param>
/// <param name="Place">Where the mail is: a folder on this computer, or the name of another account.</param>
public sealed record AccountNote(FolderState State, string Name, string? AccountId, string? Place)
{
    /// <summary>For moved mail. It is read by itself. The note then says so, for the old folder that is still there.</summary>
    public PlaceResult Result { get; init; }
}

public enum PlaceResult
{
    /// <summary>The settings do not say it in a way that can be followed.</summary>
    Unknown,
    Read,
    /// <summary>The place is not there, such as a drive that is not connected, or it has no mail.</summary>
    NotFound,
    Unreadable,
}

public sealed record DiscoveryWarning(
    string Code, string Path, IReadOnlyList<string>? TargetFolderPath,
    string? Segment, int? SegmentIndex, IReadOnlyList<string>? RelatedPaths, string Message);

public sealed record DiscoverySkipped(string Code, string Path, string Reason);

public sealed record DiscoveryPairingSummary(int PairedMsfCount, int UnpairedMboxCount, int OrphanMsfCount);

public sealed record Account(
    string Id, string FolderSegment, string AccountPath, string? Store,
    string? Email, string? Host, AddressResolution AddressResolution);

public sealed class DiscoveredAddressBook
{
    public string DisplayName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty; // "thunderbird-sqlite" | "thunderbird-mab"
    public IReadOnlyList<string> DefaultFolderPath { get; set; } = System.Array.Empty<string>();
    public int? ContactCount { get; set; }              // null = unknown/count-failed
    public string? AccountId { get; set; }               // null = local / unmatched
}

public sealed class DiscoveredCalendarSource
{
    public string CalId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string StoreKind { get; init; } = string.Empty; // "local" | "cache" | "file"
    public string StorePath { get; init; } = string.Empty;
    public string CalendarType { get; init; } = string.Empty; // "calendar" | "task" | "both"
    public bool IsVisibleInThunderbird { get; init; }
    public int EventCount { get; init; }
    public int TaskCount { get; init; }
    public IReadOnlyList<string> DefaultCalendarFolderPath { get; init; } = System.Array.Empty<string>();
    public IReadOnlyList<string> DefaultTaskFolderPath { get; init; } = System.Array.Empty<string>();
    public string? AccountId { get; init; }              // null = local / unmatched
}

public sealed class CalendarDiscoveryResult
{
    public List<DiscoveredCalendarSource> Calendars { get; init; } = new();
    public List<DiscoveryWarning> Warnings { get; init; } = new();
}

public sealed record DiscoveryResult(
    string Root, string Layout,
    IReadOnlyList<DiscoveredSource> Sources,
    IReadOnlyList<DiscoveryWarning> Warnings,
    IReadOnlyList<DiscoverySkipped> Skipped,
    DiscoveryPairingSummary Pairing)
{
    public IReadOnlyList<Account> Accounts { get; init; } = System.Array.Empty<Account>();
    /// <summary>The profiles below the chosen folder, when there is no mail in the folder itself and it is not clear which one is meant.</summary>
    public IReadOnlyList<string> Profiles { get; init; } = System.Array.Empty<string>();
    public IReadOnlyList<AccountNote> AccountNotes { get; init; } = System.Array.Empty<AccountNote>();
    public List<DiscoveredAddressBook> AddressBooks { get; init; } = new();
    public List<DiscoveredCalendarSource> Calendars { get; init; } = new();
}
