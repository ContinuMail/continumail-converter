// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>A calendar that is an .ics file goes the same way as one in the profile, and nothing of it is lost without a word.</summary>
public sealed class IcsCalendarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Event(string id, string title, string more = "") => $"BEGIN:VEVENT\r\n{(id.Length > 0 ? $"UID:{id}\r\n" : "")}SUMMARY:{title}\r\n{(more.Contains("DTSTART") ? "" : "DTSTART:20270310T090000Z\r\nDTEND:20270310T100000Z\r\n")}{more}END:VEVENT\r\n";

    /// <summary>The items of the PST with their folders, and the codes of the report.</summary>
    private (string[] Items, string[] Codes, ConversionReport Report) Convert(string items, Action<string>? file = null)
    {
        string profile = Directory.CreateDirectory(Path.Combine(_dir, "profile")).FullName, path = Path.Combine(_dir, "family.ics");
        File.WriteAllText(path, "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + items + "END:VCALENDAR\r\n", new UTF8Encoding(false));
        Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders"));
        const string Key = "user_pref(\"calendar.registry.c1.";
        File.WriteAllText(Path.Combine(profile, "prefs.js"), $"{Key}name\", \"Family\");\n{Key}type\", \"ics\");\n{Key}uri\", \"{new Uri(path).AbsoluteUri}\");\n");
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(profile), new() { ProfilePath = profile });
        file?.Invoke(path);
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
        var found = new List<string>();
        foreach (string pst in report.WrittenFiles())
        {
            var open = new PSTFile(pst, FileAccess.Read);
            try { Visit(open.TopOfPersonalFolders, ""); }
            finally { open.CloseFile(); }
        }
        return ([.. found.Order(StringComparer.Ordinal)], [.. report.Issues.Select(i => i.Code).Distinct().Order(StringComparer.Ordinal)], report);

        void Visit(PSTFolder folder, string path)
        {
            for (int i = 0; i < folder.MessageCount; i++) found.Add($"{path}/{folder.GetMessage(i).Subject}");
            foreach (PSTFolder child in folder.GetChildFolders()) Visit(child, $"{path}/{child.DisplayName}");
        }
    }

    [Fact]
    public void TheItemsAreInAFolderWithTheNameOfTheCalendar()
    {
        var (items, codes, report) = Convert(Event("a", "Dentist") + "BEGIN:VTODO\r\nUID:b\r\nSUMMARY:Shopping\r\nEND:VTODO\r\n");
        Assert.Equal(["/Calendars/Family/Dentist", "/Tasks/Family/Shopping"], items);
        Assert.Empty(codes);
        Assert.Equal((1, 1), (report.AppointmentsConverted, report.TasksConverted));
    }

    /// <summary>Thunderbird gives each of them an ID of its own when it reads the file.</summary>
    [Fact]
    public void ItemsWithoutAnIdAreAllThere()
    {
        var (items, codes, _) = Convert(Event("", "One") + Event("", "Two") + "BEGIN:VTODO\r\nSUMMARY:Three\r\nEND:VTODO\r\n");
        Assert.Equal(["/Calendars/Family/One", "/Calendars/Family/Two", "/Tasks/Family/Three"], items);
        Assert.Empty(codes);
    }

    /// <summary>Thunderbird shows only the last one, and the report says that there was another.</summary>
    [Fact]
    public void OfTwoItemsWithOneIdTheOtherOneIsReported()
    {
        var (items, codes, _) = Convert(Event("a", "Old") + Event("a", "New"));
        Assert.Equal(["/Calendars/Family/New"], items);
        Assert.NotEmpty(codes);
    }

    [Fact]
    public void WhatThunderbirdDoesNotShowIsReported()
    {
        var (items, codes, _) = Convert(Event("a", "Dentist", "DTSTART;TZID=Nowhere:20270310T090000\r\n") + "BEGIN:VJOURNAL\r\nUID:j\r\nEND:VJOURNAL\r\n");
        Assert.Equal(["/Calendars/Family/Dentist"], items);
        Assert.Equal(["calendar-part-not-shown", "calendar-zone-unknown", "event-floating-time"], codes);
    }

    /// <summary>A date of a series whose first item is not in the file.</summary>
    [Fact]
    public void ADateWithoutItsSeriesIsThere() =>
        Assert.Equal(["/Calendars/Family/Moved"], Convert(Event("a", "Moved", "RECURRENCE-ID:20270310T090000Z\r\n")).Items);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileThatWasDamagedAfterItWasFoundIsReported(bool letters)
    {
        var (items, codes, report) = Convert(Event("a", "Blåbær"), path =>
        {
            if (letters) File.WriteAllText(path, File.ReadAllText(path), Encoding.Latin1);
            else File.WriteAllText(path, File.ReadAllText(path)[..^30]);
        });
        Assert.Empty(items);
        Assert.Contains("calendar-store-read-failed", codes);
    }
}
