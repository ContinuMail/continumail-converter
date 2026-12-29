// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>A picture in the text of an appointment or a task, and what ties it to its place.</summary>
public class CalendarPicturesTests
{
    private const string Event = "BEGIN:VEVENT\nUID:x\nSUMMARY:Pictures\nDTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\nEND:VEVENT\n";
    private const string Todo = "BEGIN:VTODO\nUID:x\nSUMMARY:Pictures\nEND:VTODO\n";
    private const string Name = "X-CONTINUMAIL-PICTURE";
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private sealed record Stored(string? Id, string? Location, int? Flags, bool? Hidden, string Data);

    private static void Page(MessageObject item, string html)
    {
        item.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.UTF8.GetBytes(html));
        item.PC.SetInt32Property(PropertyID.PidTagInternetCodepage, 65001);
        item.PC.SetInt32Property(PropertyID.PidTagNativeBody, 3);
    }

    private static void Add(PSTFile file, MessageObject item, string? id, string? location = null, int? flags = null, bool? hidden = null, byte[]? data = null)
    {
        item.CreateSubnodeBTreeIfNotExist();
        AttachmentObject at = AttachmentObject.CreateNewAttachmentObject(file, item.SubnodeBTree);
        foreach (PropertyID p in new[] { PropertyID.PidTagAttachLongFilename, PropertyID.PidTagAttachFilename, PropertyID.PidTagDisplayName }) at.PC.SetStringProperty(p, "image001.png");
        at.PC.SetStringProperty(PropertyID.PidTagAttachExtension, ".png");
        at.PC.SetStringProperty(PropertyID.PidTagAttachMimeTag, "image/png");
        at.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 1);
        at.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, -1);
        if (id is not null) at.PC.SetStringProperty(PropertyID.PidTagAttachContentId, id);
        if (location is not null) at.PC.SetStringProperty(PropertyID.PidTagAttachContentLocation, location);
        if (flags is { } f) at.PC.SetInt32Property(PropertyID.PidTagAttachFlags, f);
        if (hidden is { } h) at.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, h);
        at.PC.SetBytesProperty(PropertyID.PidTagAttachData, data ?? Png);
        at.PC.SetInt32Property(PropertyID.PidTagAttachSize, 500);
        at.SaveChanges(item.SubnodeBTree);
        item.AddAttachment(at);
    }

    private static CalendarLoop.Result Out(Action<PSTFile, MessageObject> edit, string source = Event) => CalendarLoop.Run(source, edit: (file, folder) =>
    {
        MessageObject item = folder.GetMessage(0);
        edit(file, item);
        item.SaveChanges();
        folder.SaveChanges();
    });

    /// <summary>What an import of this calendar puts into the PST.</summary>
    private static (List<Stored> Files, CalendarLoop.Result Back) In(string calendar)
    {
        var all = new List<Stored>();
        string items = string.Join("\n", calendar.Replace("\r\n ", "").Replace("\r\n", "\n").Split('\n').SkipWhile(l => l is not ("BEGIN:VEVENT" or "BEGIN:VTODO")).TakeWhile(l => l != "END:VCALENDAR")) + "\n";
        CalendarLoop.Result back = CalendarLoop.Run(items, inspect: pst =>
        {
            var file = new PSTFile(pst, FileAccess.Read);
            try
            {
                MessageObject item = file.TopOfPersonalFolders.FindChildFolder("Calendars").FindChildFolder("Home").GetMessage(0);
                Read(item);
                void Read(MessageObject of)
                {
                    for (int i = 0; i < of.AttachmentCount; i++)
                    {
                        AttachmentObject at = of.GetAttachmentObject(i);
                        if (at.OpenMailNode() is { } inside) { Read(inside); continue; }
                        all.Add(new(at.PC.GetStringProperty((PropertyID)0x3712), at.PC.GetStringProperty((PropertyID)0x3713), at.PC.GetInt32Property((PropertyID)0x3714), at.PC.GetBooleanProperty((PropertyID)0x7FFE), Convert.ToHexString(at.PC.GetBytesProperty((PropertyID)0x3701))));
                    }
                }
            }
            finally { file.CloseFile(); }
        });
        return (all, back);
    }

    private static string[] Attached(CalendarLoop.Result back) => back.Events.SelectMany(e => e.Lines).Where(l => Ics.NameOf(l) == "ATTACH").ToArray();
    private static string? Link(string line) => Ics.Parameters(line).Find(p => p.Key == Name).Value;

    [Theory]
    [InlineData("image001.png@01DC0000.00000000", "cid:image001.png@01DC0000.00000000", null, 4, true, false)]
    [InlineData("image001.png@01DC0000.00000000", "cid:image001.png%4001DC0000.00000000", null, null, true, false)]
    [InlineData("\u00E6;\":,/%41^n b", "cid:&#xE6;;&quot;:,/%2541^n%20b", null, 5, null, true)]
    [InlineData(null, "pictures/a b.png", "pictures/a b.png", 4, null, false)]
    public void APictureKeepsItsPlace(string? id, string link, string? location, int? flags, bool? hidden, bool task)
    {
        var back = Out((f, n) => { Page(n, $"<html><body><p>Before</p><img src=\"{link}\"><p>After</p></body></html>"); Add(f, n, id, location, flags, hidden); }, task ? Todo : Event);
        Assert.Equal(["calendar-picture-hidden"], back.Codes);
        Assert.Equal(IssueOrigin.Destination, ItemIssues.OriginOf("calendar-picture-hidden"));
        Assert.NotNull(Link(Assert.Single(Attached(back))));

        var (files, again) = In(back.Text);
        Assert.Equal(new(id, location, flags, hidden, Convert.ToHexString(Png)), Assert.Single(files));
        Assert.Equal(Attached(back), Attached(again));
        Assert.Equal(["calendar-picture-hidden"], again.Codes);
        Assert.Equal(back.Events[0].Lines.Single(l => l.StartsWith("DESCRIPTION")), again.Events[0].Lines.Single(l => l.StartsWith("DESCRIPTION")));
    }

    [Theory]
    [InlineData("cid:gone")]
    [InlineData("cid:")]
    public void APictureWithoutAFileIsMissing(string link)
    {
        var back = Out((f, n) => { Page(n, $"<img src='{link}'><div style=\"background:url(cid:there)\">x</div>"); Add(f, n, "there"); });
        Assert.Equal(["calendar-picture-hidden", "calendar-picture-omitted"], back.Codes.Order());
        Assert.Equal(IssueOrigin.Converter, ItemIssues.OriginOf("calendar-picture-omitted"));
    }

    [Fact]
    public void AWordInTheTextIsNoPicture() => Assert.Empty(Out((_, n) => Page(n, "<p>The link cid:x is written like this</p>")).Codes);

    /// <summary>Outlook writes appointments in RTF, with the pictures inside.</summary>
    [Theory]
    [InlineData("Before after", "calendar-text-converted")]
    [InlineData("Before", "calendar-text-uncompared")]
    public void APictureInsideRtfIsAFileOfTheCalendar(string plain, string code)
    {
        byte[] body = Encoding.ASCII.GetBytes(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Calibri;}}\f0 Before {\pict\pngblip\picw26\pich26\picwgoal300\pichgoal300 " + Convert.ToHexString(Png).ToLowerInvariant() + @"} after\par}");
        byte[] data = [.. BitConverter.GetBytes(body.Length + 12), .. BitConverter.GetBytes(body.Length), .. BitConverter.GetBytes(0x414C454D), 0, 0, 0, 0, .. body];
        var back = Out((_, n) => { n.PC.SetBytesProperty((PropertyID)0x1009, data); n.PC.SetStringProperty((PropertyID)0x1000, plain); });
        Assert.Equal(["calendar-picture-hidden", code], back.Codes.Order());
        string line = Assert.Single(Attached(back)), page = Uri.UnescapeDataString(Ics.Parameters(back.Events[0].Lines.Single(l => l.StartsWith("DESCRIPTION")))[0].Value);
        Assert.Equal(Png, Convert.FromBase64String(Ics.ValueOf(line)));

        var (files, again) = In(back.Text);
        Stored file = Assert.Single(files);
        Assert.Contains($"src=\"cid:{file.Id}\"", page);
        Assert.Equal((5, Convert.ToHexString(Png)), (file.Flags, file.Data));
        Assert.Equal(["calendar-picture-hidden"], again.Codes);
    }

    /// <summary>The user took the picture out of the text, but not the file. It must not be out of sight.</summary>
    [Fact]
    public void AnEditCountsMoreThanTheLink()
    {
        var back = Out((f, n) => { Page(n, "<p>Text</p><img src=\"cid:one\">"); Add(f, n, "one", flags: 4, hidden: true); });
        string edited = back.Text.Replace("\r\n ", "").Replace(Uri.EscapeDataString("<img src=\"cid:one\">"), "");
        Assert.NotEqual(back.Text.Replace("\r\n ", ""), edited);
        var (files, again) = In(edited);
        Assert.Equal(new("one", null, null, null, Convert.ToHexString(Png)), Assert.Single(files));
        Assert.Equal(["calendar-attachment-inside"], again.Codes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("one")]
    [InlineData("one//4")]
    [InlineData("one//4/2")]
    [InlineData("one//-1/1")]
    [InlineData("one//99999999999/1")]
    [InlineData("one//8/1")]
    [InlineData("%zz//4/1")]
    [InlineData("%C3//4/1")]
    [InlineData("%00one//4/1")]
    [InlineData("one//4/1/1")]
    [InlineData("\"one;x\"")]
    public void ADamagedLinkSaysNothing(string value)
    {
        string page = Uri.EscapeDataString("<p>Text</p><img src=\"cid:one\">");
        string source = Event.Replace("END:VEVENT", $"DESCRIPTION;ALTREP=\"data:text/html,{page}\":Text\nATTACH;FMTTYPE=image/png;ENCODING=BASE64;VALUE=BINARY;{Name}={value}:{Convert.ToBase64String(Png)}\nEND:VEVENT");
        var (files, back) = In(source);
        Assert.Equal(new(null, null, null, null, Convert.ToHexString(Png)), Assert.Single(files));
        Assert.Contains("calendar-picture-omitted", back.Codes);
    }

    [Fact]
    public void TwoPicturesKeepTheirOwnPlaces()
    {
        byte[] other = [.. Png, 0];
        var back = Out((f, n) => { Page(n, "<img src=\"cid:b\"><img src=\"cid:a\">"); Add(f, n, "a"); Add(f, n, "b", data: other); });
        Assert.Equal([("a", Convert.ToHexString(Png)), ("b", Convert.ToHexString(other))], In(back.Text).Files.Select(f => (f.Id!, f.Data)));
    }

    /// <summary>A date of a series with a text and a picture of its own.</summary>
    [Fact]
    public void AChangedDateKeepsItsPicture()
    {
        string Line(string id, byte[] data) => $"DESCRIPTION;ALTREP=\"data:text/html,{Uri.EscapeDataString($"<p>Text</p><img src=\"cid:{id}\">")}\":Text\nATTACH;FMTTYPE=image/png;ENCODING=BASE64;VALUE=BINARY;FILENAME={id}.png;{Name}={id}//4/1:{Convert.ToBase64String(data)}\nEND:VEVENT";
        string series = Event.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=3\n" + Line("whole", Png)), date = Event.Replace("END:VEVENT", "RECURRENCE-ID;TZID=Europe/Paris:20270311T090000\n" + Line("day", [.. Png, 0])).Replace("20270310T", "20270311T");
        var (files, back) = In(series + date);
        Assert.Equal([("day", 4, true), ("whole", 4, true)], files.Select(f => (f.Id!, f.Flags ?? 0, f.Hidden == true)).Order());
        Assert.Equal(["day//4/1", "whole//4/1"], Attached(back).Select(Link).Order());
        Assert.DoesNotContain("calendar-picture-omitted", back.Codes);
    }

    [Theory]
    [InlineData("one//4/1", "two//4/1")]
    [InlineData("one//4/1", "one//4/0")]
    [InlineData(";" + Name + "=one//4/1", "")]
    public void TheCheckOfTheFileSeesAnotherLink(string was, string now)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            bool? holds = null;
            CalendarLoop.Run(Event, edit: (f, folder) => { MessageObject n = folder.GetMessage(0); Page(n, "<img src=\"cid:one\">"); Add(f, n, "one", flags: 4, hidden: true); n.SaveChanges(); folder.SaveChanges(); }, inspect: pst =>
            {
                var file = new PSTFile(pst, FileAccess.Read);
                try
                {
                    PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Calendars").FindChildFolder("Home");
                    string path = Path.Combine(dir, "a.ics");
                    CalendarExport count = CalendarItems.Export(file, folder, path, (_, _, _, _) => { }, new(() => DirectoryAddresses.Of(pst, default)));
                    string text = File.ReadAllText(path).Replace("\r\n ", "");
                    Assert.Contains(was, text);
                    File.WriteAllText(path, text.Replace(was, now));
                    holds = CalendarReadback.Holds(file, folder, null, path, count.Said, default);
                }
                finally { file.CloseFile(); }
            });
            Assert.False(holds);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Outlook 16 shows a picture in the text of an appointment. Of a task it has the file in the list only.</summary>
    [Theory]
    [InlineData(true, "cid:red@example.com", true)]
    [InlineData(true, "cid:other@example.com", false)]
    [InlineData(false, "cid:red@example.com", false)]
    public void APictureInTheTextOfATaskIsTold(bool task, string link, bool told)
    {
        string page = $"<p>Red: <img src=\"{link}\"></p>"; var codes = new List<string>();
        RawSideText[] files = [new($"ATTACH;FMTTYPE=image/png;ENCODING=BASE64;VALUE=BINARY;FILENAME=\"red.png\";{Name}=red%40example.com//4/0:{Convert.ToBase64String(Png)}")];
        var resolver = new CalendarAttachmentResolver(null);
        if (task) ConversionRunner.ApplyCalendarAttachments(new TaskRecord { Subject = "x", BodyHtml = page }, files, resolver, (ForwardWarning w) => codes.Add($"{w.Code} {w.Origin}"));
        else ConversionRunner.ApplyCalendarAttachments(new AppointmentRecord { Subject = "x", BodyHtml = page }, files, resolver, (ForwardWarning w) => codes.Add($"{w.Code} {w.Origin}"));
        Assert.Equal(told ? ["task-picture-not-shown Destination"] : [], codes);
    }
}
