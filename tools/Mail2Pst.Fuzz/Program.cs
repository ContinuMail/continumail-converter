// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Fuzz;
using SharpFuzz;

// <target>                        libFuzzer drives it (needs the instrumented assembly)
// <target>-replay <file or dir>   runs each file once. Exit 0 when every file was tested and nothing was found.
// signature <target> <file>       prints the name of the finding, or nothing. Exit 1 when there is one.
// shrink <target> <file> <out>    writes the smallest input with the same finding
// pst-file <file> <out>           writes the PST that an input of the target pst stands for
// seeds <target> <dir>            writes the inputs to begin with
// mutate <target> <seed> <seconds> changes the seeds by chance, without coverage. For a machine that has no libFuzzer.
// targets                         prints the names
// guard <seconds> <mode> ...      runs another mode with a time limit
// plant overflow|hang             proves that both are reported and show no box
Quiet.Begin();
// On Windows whatever runs an input runs in a guarded process, also when nobody asked for it.
const string Inside = "MAIL2PST_FUZZ_GUARDED";
bool runs = args is ["signature" or "shrink" or "mutate" or "plant" or "lengths", ..] || args.Length > 0 && args[0].EndsWith("-replay", StringComparison.Ordinal);
if (args is ["guard", _, ..] || OperatingSystem.IsWindows() && runs && Environment.GetEnvironmentVariable(Inside) is null)
{
    bool limited = args[0] == "guard";
    Environment.SetEnvironmentVariable(Inside, "1");
    var (code, output) = Guard.Run(limited ? args[2..] : args, limited ? TimeSpan.FromSeconds(int.Parse(args[1])) : TimeSpan.FromDays(1));
    // A deep stack repeats itself.
    Console.WriteLine(output.Length > 6000 ? output[..3000] + "\n...\n" + output[^3000..] : output);
    if (code is not (0 or 1 or 2)) Console.WriteLine($"ENDED 0x{code:X}{(code == Guard.TimeCode ? " time" : code == Quiet.HangCode ? " hang" : "")}");
    return code;
}
string[] known = [.. Harness.Targets.Keys];
if (args is ["targets"]) { Console.WriteLine(string.Join('\n', known)); return 0; }
if (args.Length == 0)
{
    Console.Error.WriteLine($"usage: mail2pst-fuzz <target>|<target>-replay <dir>|signature <target> <file>|shrink <target> <file> <out>|seeds <target> <dir>|mutate <target> <seed> <seconds>\ntargets: {string.Join(' ', known)}");
    return 2;
}
Harness.ReadKnown(Environment.GetEnvironmentVariable("MAIL2PST_FUZZ_KNOWN"));

if (args[0].EndsWith("-replay", StringComparison.Ordinal))
{
    string name = args[0][..^7];
    if (!known.Contains(name)) { Console.Error.WriteLine($"unknown mode '{args[0]}'"); return 2; }
    if (args.Length < 2) { Console.Error.WriteLine("replay needs a corpus directory"); return 2; }
    if (!Directory.Exists(args[1]) && !File.Exists(args[1])) { Console.Error.WriteLine($"corpus directory not found: '{args[1]}'"); return 2; }
    // Sorted for deterministic output across OSes/filesystems.
    return Replay.Run(File.Exists(args[1]) ? [args[1]] : Directory.EnumerateFiles(args[1]).OrderBy(p => p, StringComparer.Ordinal), bytes => Harness.Run(name, bytes), Console.Out, Console.Error);
}
if (args is ["signature", var asked, var input])
{
    try { Harness.RunAll(asked, File.ReadAllBytes(input)); return 0; }
    catch (FuzzSetupException) { throw; }
    catch (Exception ex) { Console.WriteLine(Harness.Signature(asked, ex)); Console.Error.WriteLine(ex); return 1; }
}
if (args is ["shrink", var small, var from, var to]) { File.WriteAllBytes(to, Harness.Shrink(small, File.ReadAllBytes(from), TimeSpan.FromSeconds(90))); return 0; }
if (args is ["pst-file", var changes, var pstPath]) { File.WriteAllBytes(pstPath, PstTarget.FileOf(File.ReadAllBytes(changes))); return 0; }
if (args is ["clean-file", var edits, var cleanPath]) { File.WriteAllBytes(cleanPath, CleanTarget.FileOf(File.ReadAllBytes(edits))); return 0; }
// Faults of the process itself, to prove that they are reported and show no box.
if (args is ["plant", "overflow"]) { return Deeper(1); }
if (args is ["lengths", var pstFile, var block]) return Lengths(pstFile, block);
if (args is ["plant", "hang"]) { Quiet.Run("planted", [1, 2, 3], TimeSpan.FromSeconds(3), _ => { for (long i = 0; ; i++) if (i < 0) return; }); return 0; }
if (args is ["seeds", var of, var dir])
{
    Directory.CreateDirectory(dir);
    foreach (var (seed, i) in Seeds.For(of).Select((s, i) => (s, i))) File.WriteAllBytes(Path.Combine(dir, $"seed-{i:00}"), seed);
    return 0;
}
if (args is ["mutate", var mutated, var number, var seconds]) return Mutate(mutated, int.Parse(number), double.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture));
if (args.Length > 1 || !known.Contains(args[0])) { Console.Error.WriteLine($"unknown mode '{args[0]}'"); return 2; }
// Nothing of the product may run before this: its counters have no memory until then.
Fuzzer.LibFuzzer.Run(data => Harness.Run(args[0], data.ToArray()));
return 0;

// For a test: what lies below a block may lead back to it. It is a method of its own, because the instrumented library must not be loaded before libFuzzer is there.
[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static int Lengths(string file, string block)
{
    var pst = new PSTFileFormat.PSTFile(file, FileAccess.Read);
    try { Console.WriteLine(new PSTFileFormat.SubnodeBTree(pst, pst.FindBlockByBlockID(new PSTFileFormat.BlockID(ulong.Parse(block)))).GetDataLengthOfAllSubnodes()); return 0; }
    catch (Exception ex) { Console.WriteLine(ex.GetType().Name); return 1; }
    finally { pst.CloseFile(); }
}

static int Mutate(string target, int number, double seconds)
{
    var random = new Random(number);
    List<byte[]> pool = Seeds.For(target).ToList();
    var found = new Dictionary<string, byte[]>();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    int runs = 0;
    for (; watch.Elapsed.TotalSeconds < seconds; runs++)
    {
        List<byte> data = [.. pool[random.Next(pool.Count)]];
        for (int edits = runs < pool.Count ? 0 : random.Next(1, 6); edits > 0; edits--)
        {
            int at = random.Next(data.Count + 1), length = Math.Min(random.Next(1, 12), data.Count - at);
            byte[] other = pool[random.Next(pool.Count)];
            int start = random.Next(other.Length);
            switch (random.Next(6))
            {
                case 0 when at < data.Count: data[at] = (byte)random.Next(256); break;
                case 1 when at < data.Count: data[at] ^= (byte)(1 << random.Next(8)); break;
                case 2: data.RemoveRange(at, length); break;
                case 3: data.InsertRange(at, other[start..Math.Min(other.Length, start + random.Next(1, 40))]); break;
                case 4: data.InsertRange(at, data.GetRange(at, length)); break;
                default: data.Insert(at, " \\\";:,=()<>\n\r\t$^&\u001E0"u8[random.Next(19)]); break;
            }
        }
        byte[] input = [.. data];
        // A stack overflow ends the process, and only this file says which input it was.
        if (Environment.GetEnvironmentVariable("MAIL2PST_FUZZ_LAST") is { } last) File.WriteAllBytes(last, input);
        try { Harness.Run(target, input); }
        catch (Exception ex) when (ex is not FuzzSetupException)
        {
            if (found.TryAdd(Harness.Signature(target, ex), input)) Console.WriteLine($"{Harness.Signature(target, ex)}\n    {ex.Message.ReplaceLineEndings(" ")}\n    {Convert.ToBase64String(input)}");
        }
    }
    Console.WriteLine($"{target}: {runs} runs, {found.Count} findings");
    return found.Count > 0 ? 1 : 0;
}

static int Deeper(int depth) => depth < 0 ? 0 : Deeper(depth + 1) + 1;
