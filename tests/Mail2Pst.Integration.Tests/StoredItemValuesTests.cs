// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>
/// Values of contacts and appointments as the independent reader finds them. The other tests of this kind only count the
/// items, and the readback of the converter leaves these values out or takes a wrong one for the right one.
/// Requires MAIL2PST_PST_VALIDATOR.
/// </summary>
[Trait("Category", "IndependentValidation")]
public class StoredItemValuesTests
{
    private const string Address = "{00062004-0000-0000-c000-000000000046}:";

    private static JsonElement Stored(ContactRecord[] contacts, AppointmentRecord[] visits)
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, "Set MAIL2PST_PST_VALIDATOR to the built pst-validate exe.");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [],
                contacts.Select(c => new PlannedContact { Contact = c, TargetFolderPath = ["People"] }).ToList(), [], [], [],
                visits.Select(v => new PlannedAppointment { Appointment = v, TargetFolderPath = ["Plan"] }).ToList(), [], dir.FullName, new ConversionReport()));
            var start = new ProcessStartInfo(PstValidatorRunner.ValidatorPath!) { RedirectStandardOutput = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
            start.ArgumentList.Add("--dump");
            start.ArgumentList.Add(pst);
            using var process = Process.Start(start)!;
            string text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            JsonElement dump = JsonDocument.Parse(text).RootElement;
            Assert.Equal(0, dump.GetProperty("unverified").GetInt32());
            return Assert.Single(dump.GetProperty("messages").EnumerateArray()).GetProperty("props");
        }
        finally { dir.Delete(true); }
    }

    private static DateTime Time(JsonElement value) => DateTime.FromFileTimeUtc(long.Parse(value.GetString()!));

    /// <summary>
    /// Outlook shows 0x3A42 in the time of the computer. Midnight in UTC is the day before everywhere west of Greenwich.
    /// This sees nothing on a computer whose own time is UTC, so CI must set another one.
    /// </summary>
    [SkippableFact]
    public void Birthday_IsMidnightOfThisComputer_AndThePlainDayBesideIt()
    {
        var day = new DateTime(1975, 7, 1);
        JsonElement props = Stored([new() { DisplayName = "Ann", Birthday = new DateTimeOffset(day, TimeSpan.Zero) }], []);
        Assert.Equal(TimeZoneInfo.ConvertTimeToUtc(day, TimeZoneInfo.Local), Time(props.GetProperty("0x3A42")));
        Assert.Equal(day, Time(props.GetProperty(Address + "0x80DE")));
    }

    /// <summary>The library starts every appointment with 1255 (Hebrew), and the HTML is written as UTF-8.</summary>
    [SkippableFact]
    public void Appointment_NamesTheCodePageOfItsText()
    {
        JsonElement props = Stored([], [new() { Subject = "Møde", BodyHtml = "<p>æ</p>", StartUtc = new(2027, 6, 10, 8, 0, 0, DateTimeKind.Utc), EndUtc = new(2027, 6, 10, 9, 0, 0, DateTimeKind.Utc) }]);
        Assert.Equal(65001, props.GetProperty("0x3FDE").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("<p>æ</p>"))), props.GetProperty("0x1013").GetProperty("sha256").GetString(), ignoreCase: true);
    }
}
