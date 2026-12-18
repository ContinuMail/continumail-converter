// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;

if (args is ["case", var value] && int.TryParse(value, out int seed))
{
    var scratch = Directory.CreateTempSubdirectory("cm-case-");
    try { SyntheticCase.Run(seed, scratch.FullName); return 0; }
    catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    finally { scratch.Delete(true); }
}

if (args is not ["run", var start, var end] || !int.TryParse(start, out int first) ||
    first < 0 || first > int.MaxValue - 10000 || !DateTimeOffset.TryParse(end, out var deadline) ||
    deadline > DateTimeOffset.UtcNow.AddDays(4))
{
    Console.Error.WriteLine("Use case <seed> or run <first-seed> <UTC-deadline> (published executable).");
    return 2;
}

string root = Directory.CreateDirectory($"soak-{first}").FullName;
string FileAt(string name) => Path.Combine(root, name);
using var guard = File.Open(FileAt("lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
if (File.Exists(FileAt("finished.json"))) return 0;
string log = FileAt("events.jsonl");
int next = first, passed = 0, failed = 0, consecutive = 0, messages = 0;
if (File.Exists(log))
{
    foreach (var line in File.ReadLines(log))
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        try
        {
            using var json = JsonDocument.Parse(line);
            var entry = json.RootElement;
            next = entry.GetProperty("seed").GetInt32() + 1;
            messages += entry.GetProperty("messages").GetInt32();
            if (entry.GetProperty("status").GetString() == "pass") { passed++; consecutive = 0; }
            else { failed++; consecutive++; }
        }
        catch (JsonException) { /* interrupted final append */ }
    }
    if (!File.ReadAllText(log).EndsWith('\n')) File.AppendAllText(log, "\n");
}

void Snapshot(string reason)
{
    string data = JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, deadline, reason,
        first, next, passed, failed, messages, mutationsInPassingCases = passed * SyntheticCase.Mutations });
    File.WriteAllText(FileAt("status.tmp"), data);
    File.Move(FileAt("status.tmp"), FileAt("status.json"), true);
    if (reason != "running") File.WriteAllText(FileAt("finished.json"), data);
}

var drive = new DriveInfo(Path.GetPathRoot(root)!);
var temp = Directory.CreateDirectory(FileAt("tmp"));
string reason = "deadline";
while (DateTimeOffset.UtcNow < deadline)
{
    if (File.Exists(FileAt("STOP"))) { reason = "operator"; break; }
    if (next >= first + 10000) { reason = "case limit"; break; }
    if (consecutive >= 5 || failed >= 50) { reason = "failure limit"; break; }
    if (drive.AvailableFreeSpace < 5L << 30 ||
        temp.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) > 128L << 20)
    { reason = "disk guard"; break; }

    var sw = Stopwatch.StartNew();
    var psi = new ProcessStartInfo(Environment.ProcessPath!) {
        UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
        CreateNoWindow = true, WorkingDirectory = root
    };
    psi.ArgumentList.Add("case");
    psi.ArgumentList.Add(next.ToString());
    foreach (var key in new[] { "TEMP", "TMP", "TMPDIR" }) psi.Environment[key] = temp.FullName;
    psi.Environment["DOTNET_GCHeapHardLimit"] = "10000000"; // 256 MiB, hexadecimal
    psi.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
    using var worker = Process.Start(psi)!;
    var output = worker.StandardOutput.ReadToEndAsync();
    var errors = worker.StandardError.ReadToEndAsync();
    string? stop = null;
    while (!worker.WaitForExit(250))
    {
        if (sw.Elapsed.TotalSeconds >= 25) stop = "timeout";
        else if (worker.WorkingSet64 > 512L << 20) stop = "memory";
        if (stop == null) continue;
        worker.Kill(entireProcessTree: true);
        worker.WaitForExit();
        break;
    }
    string detail = await errors;
    if (detail.Length > 3000) detail = detail[..3000];
    bool valid = int.TryParse((await output).Trim(), out var written);
    string status = stop ?? (worker.ExitCode == 0 && valid && written > 0 ? "pass" : "failure");
    if (status == "pass") { passed++; consecutive = 0; messages += written; }
    else { failed++; consecutive++; written = 0; }
    string record = JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, seed = next,
        status, messages = written, ms = sw.ElapsedMilliseconds, exit = worker.ExitCode, detail });
    File.AppendAllText(log, record + "\n");
    next++;
    Snapshot("running");
    if (consecutive >= 5 || failed >= 50) continue;
    var until = DateTimeOffset.UtcNow.AddSeconds(30);
    while (DateTimeOffset.UtcNow < until && DateTimeOffset.UtcNow < deadline && !File.Exists(FileAt("STOP")))
        await Task.Delay(1000);
}
Snapshot(reason);
return failed == 0 ? 0 : 1;
