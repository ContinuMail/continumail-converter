// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using Mail2Pst.Fuzz;
using Xunit;
using Fuzzing = Mail2Pst.Fuzz.Harness;

namespace Mail2Pst.Integration.Tests.Harness;

/// <summary>The targets of the fuzzer on their first inputs and on every saved case. No fuzzer is needed for it.</summary>
[Collection("Alone")]
public sealed class FuzzReplayTests
{
    public static TheoryData<string> Targets => [.. Fuzzing.Targets.Keys];
    public static TheoryData<string> Saved => [.. Cases.All.Select(c => c.Name)];

    /// <summary>The fuzzer as a program. Its damaged PSTs overflow the stack or never end when a repair is missing, and then only this process ends.</summary>
    internal static string Program { get; } = FindProgram();

    private static string FindProgram()
    {
        // .../tests/Mail2Pst.Integration.Tests/bin/<configuration>/<framework>/
        var own = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        return Path.Combine(own.Parent!.Parent!.Parent!.Parent!.Parent!.FullName, "tools", "Mail2Pst.Fuzz", "bin", own.Parent.Name, own.Name, "Mail2Pst.Core.Tests.dll");
    }

    private static readonly TimeSpan Most = TimeSpan.FromSeconds(90);

    private static string? InProcess(string mode, params string[] files)
    {
        var (code, output) = Guard.Run(["guard", "40", mode, .. files], Most, Program);
        return code == 0 ? null : output.Split('\n')[0].Trim() is { Length: > 0 } first && code == 1 ? first : $"{code}: {output[^Math.Min(400, output.Length)..]}";
    }

    private static string? InProcess(string target, byte[] input)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, input);
            return InProcess("signature", target, path);
        }
        finally { File.Delete(path); }
    }

    private static string? Finding(string target, byte[] input)
    {
        try { Fuzzing.RunAll(target, input); return null; }
        catch (Exception ex) when (ex is not FuzzSetupException) { return Fuzzing.Signature(target, ex); }
    }

    [Theory, MemberData(nameof(Targets))]
    public void FirstInputs_ShowNothing(string target)
    {
        byte[][] inputs = [.. Seeds.For(target)];
        Assert.NotEmpty(inputs);
        if (target == "clean")
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                for (int i = 0; i < inputs.Length; i++) File.WriteAllBytes(Path.Combine(folder.FullName, $"{i:000}"), inputs[i]);
                Assert.Null(InProcess("clean-replay", folder.FullName));
            }
            finally { folder.Delete(true); }
            return;
        }
        // What is open is known by its name. Anything else is new.
        string?[] open = [.. Cases.All.Select(c => c.Finding)];
        Assert.All(inputs, input => Assert.True(Finding(target, input) is not { } finding || open.Contains(finding), Finding(target, input)));
    }

    [Fact]
    public void FirstInputs_LookAtEveryProperty()
    {
        string[] all =
        [
            "calendar.all", "calendar.isolation", "categories.list", "charset.convert", "charset.isolation", "charset.length", "charset.pieces", "charset.reset", "charset.strict", "clean.left", "clean.same", "clean.sound", "clean.source", "contacts.all", "contacts.isolation", "ical.alarm", "ical.fold", "ical.parameters", "ical.people", "mail.exception", "mail.isolation", "mail.original", "mail.scan",
            "meeting.line", "meeting.seal", "meeting.silent", "meeting.values", "msf.name", "msf.rows", "msf.search", "pst.all", "pst.isolation", "roundtrip.false-alarm", "roundtrip.one", "roundtrip.original", "roundtrip.read",
            "roundtrip.same", "rtf.text", "rtf.wrapped", "search.agree", "search.definition", "search.keep", "search.list", "series.dates", "series.rule", "settings.agree", "settings.escape", "settings.isolation", "settings.quote",
            "tags.key", "text.false-alarm", "text.read", "text.same", "vcard.escape", "vcard.fold", "vcard.nothing-lost",
        ];
        Fuzzing.Looked = [];
        try
        {
            foreach (string target in Fuzzing.Targets.Keys)
                foreach (byte[] input in Seeds.For(target).Take(target == "clean" ? 1 : int.MaxValue)) Finding(target, input);     // its first one is a sound PST
            // A property that no first input reaches can be one that no input can reach.
            Assert.Empty(all.Except(Fuzzing.Looked));
        }
        finally { Fuzzing.Looked = null; }
    }

    [Theory, MemberData(nameof(Saved))]
    public void SavedCase_IsAsItIsWrittenDown(string name)
    {
        FuzzCase saved = Cases.All.Single(c => c.Name == name);
        byte[] input = Convert.FromBase64String(saved.Input);
        Assert.Equal(saved.Finding, saved.Target == "clean" ? InProcess(saved.Target, input) : Finding(saved.Target, input));
    }
}
