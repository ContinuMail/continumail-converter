// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Discovery;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

/// <summary>A calendar of Thunderbird that is a file on this computer.</summary>
public sealed class DiscoverIcsCalendarsTests : IDisposable
{
    private const string Event = "BEGIN:VEVENT\r\nUID:a\r\nSUMMARY:x\r\nDTSTART:20270310T090000Z\r\nBEGIN:VALARM\r\nTRIGGER:-PT5M\r\nEND:VALARM\r\nEND:VEVENT\r\n", Task = "BEGIN:VTODO\r\nUID:b\r\nSUMMARY:y\r\nEND:VTODO\r\n";
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName, _profile;

    public DiscoverIcsCalendarsTests() => Directory.CreateDirectory(_profile = Path.Combine(_dir, "profile"));
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private string Ics(string path, string items = Event + Task)
    {
        path = Path.GetFullPath(Path.Combine(_dir, path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + items + "END:VCALENDAR\r\n");
        return path;
    }

    private CalendarDiscoveryResult Discover(string uri, string more = "")
    {
        const string Key = "user_pref(\"calendar.registry.c1.";
        File.WriteAllText(Path.Combine(_profile, "prefs.js"), $"{Key}name\", \"Family\");\n{Key}type\", \"ics\");\n{Key}uri\", \"{uri}\");\n{more}");
        return MailProfileDiscovery.DiscoverCalendars(_profile);
    }
    private static string Address(string path) => new Uri(path).AbsoluteUri;

    [Theory]
    [InlineData("elsewhere/family.ics")]
    [InlineData("profile/Calendars/family.ics")]
    [InlineData("else where/Fødselsdage 100% #1.ics")]
    [InlineData("elsewhere/family")]
    public void AFileOnThisComputerIsACalendar(string path)
    {
        path = Ics(path);
        CalendarDiscoveryResult found = Discover(Address(path));
        DiscoveredCalendarSource calendar = Assert.Single(found.Calendars);
        Assert.Equal(("c1", "Family", "file", "ics", 1, 1), (calendar.CalId, calendar.DisplayName, calendar.StoreKind, calendar.CalendarType, calendar.EventCount, calendar.TaskCount));
        Assert.Equal(Path.GetFullPath(path), calendar.StorePath);
        Assert.Equal(["Calendars", "Family"], calendar.DefaultCalendarFolderPath);
        Assert.Empty(found.Warnings);
    }

    /// <summary>A profile can have a calendar or an address book only. Without a folder for mail nothing of it was found.</summary>
    [Fact]
    public void AProfileWithoutMailHasItsCalendars()
    {
        Discover(Address(Ics("elsewhere/family.ics")));
        DiscoveryResult found = MailProfileDiscovery.Discover(_profile);
        Assert.Equal(("thunderbird-profile", "Family"), (found.Layout, Assert.Single(found.Calendars).DisplayName));
    }

    /// <summary>The profile was copied to another place, with the calendars that the export put into it.</summary>
    [Fact]
    public void AFileThatIsNotThereIsLookedForInTheProfile()
    {
        string path = Ics("profile/Calendars/family.ics");
        Ics("profile/other.ics");
        CalendarDiscoveryResult moved = Discover("file:///C:/no/such/folder/family.ics");
        Assert.Equal((path, "calendar-file-moved"), (Assert.Single(moved.Calendars).StorePath, Assert.Single(moved.Warnings).Code));
        Assert.Equal("calendar-file-not-read", Assert.Single(Discover("file:///C:/no/such/folder/other.ics").Warnings).Code);
        Assert.Equal("calendar-file-not-read", Assert.Single(Discover("file:///C:/no/such/folder/..%5Cother.ics").Warnings).Code);
    }

    /// <summary>Two calendars can have files of one name in different folders. Nobody knows whose file is in the profile.</summary>
    [Theory]
    [InlineData("C:/another/folder/Family.ics", 0)]
    [InlineData("{profile}/Calendars/family.ics", 1)]     // the other calendar uses that file
    [InlineData("C:/another/folder/other.ics", 1)]
    public void AFileInTheProfileIsNotTakenForTheWrongCalendar(string other, int calendars)
    {
        string path = Ics("profile/Calendars/family.ics");
        const string Key = "user_pref(\"calendar.registry.c2.";
        CalendarDiscoveryResult found = Discover("file:///C:/no/such/folder/family.ics", $"{Key}name\", \"Work\");\n{Key}type\", \"ics\");\n{Key}uri\", \"{Address(other.Replace("{profile}", _profile))}\");\n");
        Assert.Equal(calendars, found.Calendars.Count);
        Assert.All(found.Calendars, c => Assert.Equal((path, other.Contains("other") ? "c1" : "c2"), (c.StorePath, c.CalId)));
        Assert.Equal(2 - calendars, found.Warnings.Count(w => w.Code == "calendar-file-not-read"));
    }

    /// <summary>Thunderbird shows both calendars then, each with everything in the file.</summary>
    [Fact]
    public void TwoCalendarsWithOneFileAreTwoCalendars()
    {
        string path = Ics("elsewhere/family.ics");
        const string Key = "user_pref(\"calendar.registry.c2.";
        CalendarDiscoveryResult found = Discover(Address(path), $"{Key}name\", \"Work\");\n{Key}type\", \"ics\");\n{Key}uri\", \"{Address(path)}\");\n");
        Assert.Equal(["Family", "Work"], found.Calendars.Select(c => c.DisplayName).Order());
        Assert.All(found.Calendars, c => Assert.Equal((path, 1, 1), (c.StorePath, c.EventCount, c.TaskCount)));
        Assert.Empty(found.Warnings);
    }

    /// <summary>The program does not use the network, so such a calendar is reported, whatever is in the profile.</summary>
    [Theory]
    [InlineData("https://example.com/family.ics")]
    [InlineData("webcal://example.com/family.ics")]
    [InlineData("file://server/share/family.ics")]
    [InlineData("file://///server/share/family.ics")]
    [InlineData("file:////server/share/family.ics")]
    [InlineData("file:///%5C%5Cserver/share/family.ics")]
    [InlineData("\\\\\\\\server\\\\share\\\\family.ics")]
    [InlineData("file://%3F/C:/family.ics")]
    [InlineData("moz-storage-calendar://")]
    [InlineData("family.ics")]
    [InlineData("")]
    public void AnAddressOnTheNetworkIsOnlyReported(string uri)
    {
        Ics("profile/Calendars/family.ics");
        CalendarDiscoveryResult found = Discover(uri);
        Assert.Empty(found.Calendars);
        // Only a calendar that is certainly online is a known limitation. A file that was not read can have entries that nobody else has.
        Assert.Equal(uri.StartsWith("http") || uri.StartsWith("webcal") ? "calendar-not-in-profile" : "calendar-file-not-read", Assert.Single(found.Warnings).Code);
    }

    [Fact]
    public void AFileThatCannotBeReadIsReported()
    {
        string path = Ics("elsewhere/family.ics");
        File.AppendAllText(path, "BEGIN:VCALENDAR\r\n");
        CalendarDiscoveryResult found = Discover(Address(path));
        Assert.Empty(found.Calendars);
        Assert.Equal((MailProfileDiscovery.StoreReadFailed, path), (Assert.Single(found.Warnings).Code, found.Warnings[0].Path));
    }

    [Fact]
    public void AnEmptyOneIsAnEmptyCalendarAndOneThatDoesNotRemindSaysSo()
    {
        Assert.Equal(0, Assert.Single(Discover(Address(Ics("elsewhere/family.ics", ""))).Calendars).EventCount);
        CalendarDiscoveryResult found = Discover(Address(Ics("elsewhere/family.ics")), "user_pref(\"calendar.registry.c1.disabled\", true);\n");
        Assert.Equal("calendar-reminders-off", Assert.Single(found.Warnings).Code);
        Assert.Single(found.Calendars);
    }

    /// <summary>With offline support Thunderbird shows its own copy, so that one counts. Before the first copy only the file has the items.</summary>
    [Fact]
    public void TheCopyInTheProfileCountsWhenThereIsOne()
    {
        const string Cached = "user_pref(\"calendar.registry.c1.cache.enabled\", true);\n";
        string path = Ics("elsewhere/family.ics"), data = Path.Combine(_profile, "calendar-data");
        CalendarDiscoveryResult without = Discover(Address(path), Cached);
        Assert.Equal((path, 0), (Assert.Single(without.Calendars).StorePath, without.Warnings.Count));
        Directory.CreateDirectory(data);
        DiscoverCalendarsTests.MakeCalStore(Path.Combine(data, "cache.sqlite"), "c1");
        Assert.Equal("cache", Assert.Single(Discover(Address(path), Cached).Calendars).StoreKind);
    }


    [Fact]
    public void TheFileStaysAsItIs()
    {
        string path = Ics("elsewhere/family.ics");
        byte[] before = File.ReadAllBytes(path); DateTime time = File.GetLastWriteTimeUtc(path);
        Discover(Address(path));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(time, File.GetLastWriteTimeUtc(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }
}
