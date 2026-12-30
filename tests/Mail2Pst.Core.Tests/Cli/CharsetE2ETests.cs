// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>Runs in its own process: in here another test may already have loaded the code pages.</summary>
public class CharsetE2ETests
{
    [Fact]
    public async Task LabelledCharsets_ComeThroughBothConversions()
    {
        // The bytes are written out, so that the test does not rely on the same decoder.
        (string Charset, string Bytes, string Text)[] cases =
        [
            ("windows-1252", "697492732080203520962096206F6B", "it’s € 5 – – ok"),
            ("windows-1251", "CFF0E8E2E5F2", "Привет"),
            ("koi8-r", "F0D2C9D7C5D4", "Привет"),
            ("iso-8859-2", "B3F364BC", "łódź"),
            ("iso-8859-15", "A4", "€"),
            ("shift_jis", "93FA967B", "日本"),
            ("iso-2022-jp", "1B2442467C4B5C1B2842", "日本"),
            ("gb2312", "D6D0CEC4", "中文"),
            ("big5", "A4A4A4E5", "中文"),
        ];
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using (var mbox = new MemoryStream())
            {
                foreach (var (charset, hex, _) in cases)
                {
                    byte[] bytes = Convert.FromHexString(hex);
                    string word = $"=?{charset}?B?{Convert.ToBase64String(bytes)}?=";
                    mbox.Write(Encoding.ASCII.GetBytes($"From - Tue Mar 05 10:41:00 2024\r\nFrom: {word} <anna@example.com>\r\nTo: bo@example.com\r\nSubject: {word}\r\n" +
                        $"Date: Tue, 5 Mar 2024 10:41:00 +0100\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: 8bit\r\n\r\n"));
                    mbox.Write(bytes);
                    mbox.Write("\r\n\r\n"u8);
                }
                File.WriteAllBytes(Path.Combine(dir.FullName, "in.mbox"), mbox.ToArray());
            }
            string config = Path.Combine(dir.FullName, "config.json"), output = Path.Combine(dir.FullName, "out");
            File.WriteAllText(config, JsonSerializer.Serialize(new { outputs = new[] { new { name = "Mail", sources = new[] { new { path = Path.Combine(dir.FullName, "in.mbox"), type = "mbox" } } } } }));
            var (code, events, _) = await ExportCommandE2ETests.RunCliAsync("convert", "--config", config, "--output", output);
            Assert.True(code == 0, events);
            (code, events, _) = await ExportCommandE2ETests.RunCliAsync("export", "--input", Path.Combine(output, "Mail.pst"), "--output", Path.Combine(dir.FullName, "back"));
            Assert.True(code == 0, events);

            string file = Directory.EnumerateFiles(Path.Combine(dir.FullName, "back", "Mail"), "*", SearchOption.AllDirectories).Single(f => new FileInfo(f).Length > 0);
            using var stream = File.OpenRead(file);
            var parser = new MimeParser(stream, MimeFormat.Mbox);
            foreach (var (charset, _, text) in cases)
            {
                using MimeMessage mail = parser.ParseMessage();
                Assert.Equal((charset, text, text, text), (charset, mail.TextBody?.TrimEnd(), mail.Subject, mail.From[0].Name));
            }
            Assert.True(parser.IsEndOfStream);
        }
        finally { dir.Delete(true); }
    }
}
