// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Diagnostics;
using System.Text;

namespace Mail2Pst.Fuzz;

/// <summary>A stated property that did not hold.</summary>
/// <param name="property">Its name, as it stands beside the check. Findings are told apart by it.</param>
/// <param name="kind">Which of several values it was, when one property is about many.</param>
public sealed class FuzzFinding(string property, string detail, string kind = "") : Exception($"[{property}] {detail}")
{
    public string Property { get; } = kind.Length > 0 ? $"{property}/{kind}" : property;
}

/// <summary>What every target has in common: its limits, the names of its findings, and leaving out those that are known.</summary>
public static class Harness
{
    public static readonly IReadOnlyDictionary<string, Action<byte[]>> Targets = new SortedDictionary<string, Action<byte[]>>(StringComparer.Ordinal)
    {
        ["mork"] = data => FuzzTargets.RunMork(data),
        ["mbox"] = data => NoFault(FuzzTargets.RunMbox(data)),
        ["settings"] = TextTargets.Settings,
        ["msf"] = TextTargets.Index,
        ["vcard"] = TextTargets.Card,
        ["search"] = TextTargets.Search,
        ["charset"] = CharsetTarget.Run,
        ["ical"] = CalendarTargets.Calendar,
        ["series"] = CalendarTargets.Series,
        ["meeting"] = CalendarTargets.Meeting,
        ["mail"] = MailTargets.Mail,
        ["text"] = MailTargets.Values,
        ["rtf"] = MailTargets.Rtf,
        ["contacts-db"] = StoreTargets.Contacts,
        ["calendar-db"] = StoreTargets.Calendar,
        ["pst"] = PstTarget.Run,
        ["clean"] = CleanTarget.Run,
        ["roundtrip"] = RoundTripTarget.Run,
        ["planted"] = Planted,
    };

    /// <summary>A fault that is always there. A fuzzer that does not find it, or that sees no counters in the parser, is no use.</summary>
    private static void Planted(byte[] data)
    {
        try { if (Mail2Pst.Core.Mork.MorkReader.Parse(new MemoryStream(data)).Tables.Any(t => t.Rows.Count > 0)) throw new FuzzFinding("planted", "a table with a row"); }
        catch (Mail2Pst.Core.Mork.MorkFormatException) { }
    }

    /// <summary>One input may take this long. The server is shared, so it is far above what any input needs.</summary>
    public static TimeSpan MostTime { get; set; } = TimeSpan.FromSeconds(12);
    /// <summary>All that one input may allocate, and so much more for each of its bytes.</summary>
    public const long MostBytes = 768L << 20, MostBytesForEach = 20_000;

    private static readonly HashSet<string> Known = [];
    private static readonly HashSet<string> Seen = [];

    /// <summary>Findings that are written down already. An input that shows one is no news, and the run goes on.</summary>
    public static void ReadKnown(string? path)
    {
        if (path is null || !File.Exists(path)) return;
        foreach (string line in File.ReadAllLines(path)) if (line.Trim() is { Length: > 0 } name && name[0] != '#') Known.Add(name);
    }

    public static void Run(string name, byte[] data)
    {
        try { RunAll(name, data); }
        catch (Exception ex) when (ex is not FuzzSetupException && Known.Contains(Signature(name, ex)))
        {
            if (Seen.Add(Signature(name, ex))) Console.Error.WriteLine($"KNOWN {Signature(name, ex)}");
        }
    }

    /// <summary>The same, and a known finding escapes too.</summary>
    public static void RunAll(string name, byte[] data)
    {
        Mail2Pst.Core.CodePages.Register();
        long before = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        Quiet.Run(name, data, MostTime * 5, Targets[name]);
        // Property "time": one input is done within the limit.
        if (watch.Elapsed > MostTime) throw new FuzzFinding("time", $"{data.Length} bytes took {watch.Elapsed.TotalSeconds:0.0} s");
        // Property "memory": what is allocated is in proportion to the input.
        long used = GC.GetTotalAllocatedBytes() - before;
        if (used > MostBytes + MostBytesForEach * data.Length) throw new FuzzFinding("memory", $"{data.Length} bytes allocated {used >> 20} MB");
    }

    /// <summary>Names a finding by the property, or by the exception and the place in the product where it began.</summary>
    public static string Signature(string target, Exception ex)
    {
        if (ex is FuzzFinding finding) return $"{target} {finding.Property}";
        if (ex is AggregateException { InnerException: { } inner }) ex = inner;
        var product = new StackTrace(ex).GetFrames().Select(f => f.GetMethod()).Where(m => m?.DeclaringType is { } type && (IsOurs(type) || type.FullName!.StartsWith("PSTFileFormat.", StringComparison.Ordinal))).ToList();
        // Damage in a PST shows in a hundred places of its library. What counts is who asked for it.
        bool inLibrary = product.Count > 0 && !IsOurs(product[0]!.DeclaringType!) && product.Exists(m => IsOurs(m!.DeclaringType!));
        if (inLibrary)
        {
            Type asked = product.First(m => IsOurs(m!.DeclaringType!))!.DeclaringType!;
            while (asked.DeclaringType is { } outer) asked = outer;
            return $"{target} damage {asked.Name}";
        }
        return $"{target} {ex.GetType().Name} {string.Join("<", product.Select(m => Clean($"{m!.DeclaringType!.Name}.{m.Name}")).Distinct().Take(2))}".TrimEnd();
        static bool IsOurs(Type type) => type.FullName!.StartsWith("Mail2Pst.Core.", StringComparison.Ordinal);
        // The names that the compiler makes up have numbers that change with every edit.
        static string Clean(string name) => System.Text.RegularExpressions.Regex.Replace(name, @"[|_]*\d+(_\d+)*", "");
    }

    /// <summary>The smallest input that shows the same finding, by taking out pieces and then making bytes plain.</summary>
    public static byte[] Shrink(string target, byte[] data, TimeSpan most)
    {
        string? Shown(byte[] input)
        {
            try { RunAll(target, input); return null; }
            catch (FuzzSetupException) { return null; }
            catch (Exception ex) { return Signature(target, ex); }
        }
        if (Shown(data) is not { } wanted) return data;
        var watch = Stopwatch.StartNew();
        for (int size = Math.Max(1, data.Length / 2); ; size = Math.Max(1, size / 2))
        {
            bool smaller = false;
            for (int at = 0; at + size <= data.Length && watch.Elapsed < most;)
            {
                byte[] less = [.. data[..at], .. data[(at + size)..]];
                if (Shown(less) == wanted) { data = less; smaller = true; } else at += size;
            }
            if (watch.Elapsed >= most || size == 1 && !smaller) break;
        }
        for (int i = 0; i < data.Length && watch.Elapsed < most; i++)
        {
            byte own = data[i];
            if (own is (byte)'a' or (byte)'0' or 0) continue;
            foreach (byte plain in "a0"u8) { data[i] = plain; if (Shown(data) == wanted) break; data[i] = own; }
        }
        return data;
    }

    // ---- for the targets --------------------------------------------------------------------------------

    internal static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>The parser takes a fault of its own for a mail that cannot be converted, and goes on. Here it is still a fault.</summary>
    internal static void NoFault(IEnumerable<Mail2Pst.Core.Parsing.ParseResult> results)
    {
        // Property "mail.exception": no mail is lost to an exception of ours.
        foreach (var result in results)
            if (System.Text.RegularExpressions.Regex.Match(result.Error ?? "", @"could not be converted \((\w+)\)") is var fault) Check(!fault.Success, "mail.exception", result.Error ?? "", fault.Groups[1].Value);
    }

    /// <summary>Always whole Unicode: a byte that is no text becomes the replacement character.</summary>
    internal static string Text(ReadOnlySpan<byte> data) => Utf8.GetString(data);

    /// <summary>The properties that were looked at, when somebody asks for them. An input that is refused early looks at none.</summary>
    internal static HashSet<string>? Looked { get; set; }

    internal static void Check(bool holds, string property, string detail, string kind = "")
    {
        Looked?.Add(property);
        if (!holds) throw new FuzzFinding(property, detail, kind);
    }

    internal static string Short(string? text) => text is null ? "(none)" : System.Text.Json.JsonSerializer.Serialize(text.Length > 160 ? text[..160] + "..." : text);

    /// <summary>The input as fields with a byte 0x1E between them. libFuzzer moves and copies such fields as a whole.</summary>
    internal sealed class Fields(byte[] data)
    {
        private int _at;
        public bool AtEnd => _at >= data.Length;
        public byte Byte() => _at < data.Length ? data[_at++] : (byte)0;
        public int Number(int below) => below < 1 ? 0 : (Byte() | Byte() << 8) % below;
        public byte[] Bytes()
        {
            int end = Array.IndexOf(data, (byte)0x1E, Math.Min(_at, data.Length));
            if (end < 0) end = data.Length;
            byte[] field = data[Math.Min(_at, data.Length)..end];
            _at = end + 1;
            return field;
        }
        public string Text() => Harness.Text(Bytes());
        /// <summary>Text that a mail or a calendar can have: no control characters but tab and line ends.</summary>
        public string Plain() => string.Concat(Text().Where(c => c is '\n' or '\t' || !char.IsControl(c)));
        public string Line() => string.Concat(Text().Where(c => !char.IsControl(c) && c is not ('\u2028' or '\u2029')));
        public byte[] Rest() { byte[] rest = data[Math.Min(_at, data.Length)..]; _at = data.Length; return rest; }
    }

    /// <summary>A folder for the files of one input. On the server it is in memory.</summary>
    internal sealed class Scratch : IDisposable
    {
        private static int s_count;
        public string Path { get; }
        public Scratch()
        {
            try { Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mail2pst-fuzz-{Environment.ProcessId}", $"{Interlocked.Increment(ref s_count)}")).FullName; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new FuzzSetupException("The scratch folder could not be made: " + ex.Message, ex); }
        }
        public string File(string name, byte[] content)
        {
            string path = System.IO.Path.Combine(Path, name);
            try { System.IO.File.WriteAllBytes(path, content); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new FuzzSetupException("The scratch file could not be written: " + ex.Message, ex); }
            return path;
        }
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
