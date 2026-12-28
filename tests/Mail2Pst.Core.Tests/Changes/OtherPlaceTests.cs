// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Tests.Cli;
using PSTFileFormat;
using Xunit;
using Ics = Mail2Pst.Core.Tests.Reverse.Items.Ics;
using static Mail2Pst.Core.Tests.Faults.FaultSource;

namespace Mail2Pst.Core.Tests.Changes;

/// <summary>The whole way there and back in a process with the language and the time zone of another place. Nothing in the files may follow the language.</summary>
public sealed class OtherPlaceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-place-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Copenhagen = "Europe/Copenhagen", NewYork = "America/New_York";

    private string Config => Path.Combine(_dir, "config.json");

    private static MixedSource Source()
    {
        var source = new MixedSource();
        source.Items.AddRange([
            $"BEGIN:VEVENT\nUID:place\nSUMMARY:In t\u0130tle\nGEO:55.5;12.25\nPRIORITY:1\nDTSTART{MixedSource.Z}20270312T233000\nDTEND{MixedSource.Z}20270313T003000\nX-VALUE:1.5\nEND:VEVENT\n",
            "BEGIN:VEVENT\nUID:floating\nSUMMARY:Everywhere at nine\nDTSTART:20270312T090000\nDTEND:20270312T100000\nEND:VEVENT\n",
            // Outlook has no seconds, so the exact times and the dates of the values of one day are in fields with a text.
            $"BEGIN:VEVENT\nUID:seconds\nSUMMARY:To the second\nDTSTART{MixedSource.Z}20270312T093015\nDTEND{MixedSource.Z}20270312T101545\nEND:VEVENT\n",
            $"BEGIN:VEVENT\nUID:dates\nSUMMARY:With own values\nX-NOTE:all\nDTSTART{MixedSource.Z}20270304T090000\nDTEND{MixedSource.Z}20270304T100000\nRRULE:FREQ=WEEKLY;COUNT=5\nEND:VEVENT\n" +
                $"BEGIN:VEVENT\nUID:dates\nRECURRENCE-ID{MixedSource.Z}20270311T090000\nSUMMARY:With own values\nX-NOTE:one\nDTSTART{MixedSource.Z}20270311T110000\nDTEND{MixedSource.Z}20270311T120000\nEND:VEVENT\n",
            "BEGIN:VEVENT\nUID:utc\nSUMMARY:In UTC\nDTSTART:20270312T230000Z\nDTEND:20270312T233000Z\nEND:VEVENT\n",
            $"BEGIN:VTODO\nUID:half\nSUMMARY:Half\nPERCENT-COMPLETE:50\nSTATUS:IN-PROCESS\nDTSTART{MixedSource.Z}20270312T233000\nDUE{MixedSource.Z}20270313T003000\nEND:VTODO\n",
        ]);
        for (int i = 0; i < source.Items.Count; i++) source.Items[i] = Regex.Replace(source.Items[i], "(UID:.*\n)", "$1CREATED:20260101T080000Z\nLAST-MODIFIED:20260102T090000Z\n");
        return source;
    }

    private async Task Run(string culture, string zone, params string[] arguments)
    {
        string told = Path.Combine(_dir, $"told {culture} {arguments[0]}");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = CliE2EProcess.RepoRoot() };
        start.ArgumentList.Add(CliE2EProcess.CliDllPath());
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
        (start.Environment[StartupHook.Culture], start.Environment[StartupHook.Zone], start.Environment[StartupHook.Told]) = (culture, zone, told);
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await output + await error);
        // Else the test would say nothing.
        string year = culture switch { "th-TH" => "2570", "ar-SA" => new System.Globalization.CultureInfo("ar-SA").Calendar is System.Globalization.GregorianCalendar ? "2027" : "1448",     // Linux counts as in Europe there
            _ => "2027" };
        Assert.Equal($"{year} {(zone == NewYork ? "07" : "13")}|{(culture is "da-DK" or "tr-TR" or "fi-FI" or "sv-SE" ? "1,5" : culture == "ar-SA" ? "1\u066B5" : "1.5")}|{(culture == "tr-TR" ? "T\u0130TLE" : "TITLE")}", File.ReadAllText(told).Split('|', 2)[1]);
    }

    private async Task<(List<string> Pst, List<string> Export, string Root)> ThereAndBack(string culture, string zone)
    {
        string name = (culture.Length == 0 ? "plain" : culture) + zone.Length, pst = Path.Combine(_dir, name + "-pst"), output = Path.Combine(_dir, name + "-out");
        await Run(culture, zone, "convert", "--config", Config, "--output", pst);
        await Run(culture, zone, "export", "--input", Path.Combine(pst, "Mail.pst"), "--output", output);
        return (Stored(Path.Combine(pst, "Mail.pst")), Exported(output), output);
    }

    // All values of all items but the numbers and times that are new in every file. The checksum of a list is over the numbers of its members.
    private static List<string> Stored(string pst)
    {
        var all = new List<string>();
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PropertyID checksum = file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)0x804C, PropertySetGuid.PSETID_Address))!.Value;
            foreach (string[] path in new[] { new[] { "Inbox" }, ["Projects"], ["Projects", "Year"], ["Contacts"], ["Home"], ["Tasks"] })
            {
                PSTFolder folder = At(file, path);
                for (int i = 0; i < folder.MessageCount; i++)
                {
                    PropertyContext pc = folder.GetMessage(i).PC;
                    foreach (PropertyContextRecord v in pc.GetAllProperties().Where(v => v.wPropId is not ((PropertyID)0x3007 or (PropertyID)0x3008 or (PropertyID)0x300B or (PropertyID)0x0071) && v.wPropId != checksum))
                        all.Add($"{string.Join('/', path)} {i} {(int)v.wPropId:X4} " + (v.wPropType switch
                        {
                            PropertyTypeName.PtypString => pc.GetStringProperty(v.wPropId),
                            PropertyTypeName.PtypTime => pc.GetDateTimeProperty(v.wPropId)?.Ticks.ToString(),
                            PropertyTypeName.PtypBinary when v.wPropId == KeptSource.Property => Convert.ToHexString(KeptSource.WithoutSeal(pc.GetBytesProperty(v.wPropId))!),
                            PropertyTypeName.PtypBinary => Convert.ToHexString(pc.GetBytesProperty(v.wPropId)),
                            _ when PropertyContextRecord.IsPropertyStoredInternally(v.wPropType) => v.dwValueHnid.ToString(),
                            _ => v.wPropType.ToString(),       // else it is a place in the file; the export shows the tags
                        }));
                }
            }
        }
        finally { file.CloseFile(); }
        return all;
    }

    private static List<string> Exported(string root)
    {
        var all = new List<string>();
        string mail = Path.Combine(root, "Mail", "ContinuMail");
        foreach (string path in new[] { "Inbox", "Projects", "Projects.sbd/Year" }) all.Add(path + "\n" + File.ReadAllText(Path.Combine(mail, path)));
        return [.. all, .. Meaning.Contacts(root), .. Meaning.Items(root, exact: true)];
    }

    // Finland writes 09.30.15, and Sweden has another minus.
    [Theory]
    [InlineData(Copenhagen, "da-DK", "tr-TR", "ar-SA", "th-TH", "fi-FI")]
    [InlineData(NewYork, "da-DK", "tr-TR", "ar-SA", "th-TH", "sv-SE")]
    public async Task TheLanguageChangesNothing(string zone, params string[] cultures)
    {
        File.WriteAllText(Config, JsonSerializer.Serialize(Source().Write(Path.Combine(_dir, "in")), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        var plain = await ThereAndBack("", zone);
        foreach (var there in await Task.WhenAll(cultures.Select(c => ThereAndBack(c, zone))))
        {
            Same(plain.Pst, there.Pst);
            Same(plain.Export, there.Export);
        }

        // The calendars are what Thunderbird had, whatever the zone of the computer.
        List<string> wanted = [.. Ics.Read(string.Concat(Source().Items)).Parts.Select(i => i.Canon()).Order(StringComparer.Ordinal)];
        List<string> seen = [.. Directory.GetFiles(Path.Combine(plain.Root, "Calendars"), "*.ics").SelectMany(f => Ics.Read(File.ReadAllText(f)).Parts[0].Parts).Where(p => p.Kind is "VEVENT" or "VTODO").Select(i => i.Canon().Replace("TRANSP:OPAQUE\n", "")).Order(StringComparer.Ordinal)];
        Same(wanted, seen);
    }

    private static void Same(List<string> wanted, List<string> seen) =>
        Assert.True(wanted.SequenceEqual(seen), "lost:\n" + string.Join('\n', wanted.Except(seen).Select(l => l[..Math.Min(l.Length, 400)])) + "\nnew:\n" + string.Join('\n', seen.Except(wanted).Select(l => l[..Math.Min(l.Length, 400)])));
}
