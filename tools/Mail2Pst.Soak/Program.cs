// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;
using Mail2Pst.Core.Parsing;

if (args is ["case", var value] && int.TryParse(value, out int seed))
{
    var timer = Stopwatch.StartNew();
    bool trace = Environment.GetEnvironmentVariable("CM_SOAK_TRACE") == "1";
    void Phase(string name)
    {
        if (trace) Console.WriteLine($"{name} {timer.ElapsedMilliseconds}");
    }
    Phase("setup");
    var scratch = Directory.CreateTempSubdirectory($"cm-case-{seed}-");
    try
    {
        int count = SyntheticCase.Run(seed, scratch.FullName, Phase);
        Console.WriteLine(count);
        return 0;
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    finally
    {
        Phase("cleanup");
        scratch.Delete(true);
    }
}

if (args is not ["run", var start, var end] || !int.TryParse(start, out int first) ||
    first < 0 || first > int.MaxValue - 10000 || !DateTimeOffset.TryParse(end, out var deadline) ||
    deadline > DateTimeOffset.UtcNow.AddDays(4))
{
    Console.Error.WriteLine("Use case <seed> or run <first-seed> <UTC-deadline> (published executable).");
    return 2;
}

string root = Path.GetFullPath($"soak-{first}");
var id = new CampaignId($"{typeof(Campaign).Module.ModuleVersionId}/{typeof(MboxParser).Module.ModuleVersionId}",
    first, deadline.ToUniversalTime());
if (Campaign.Refusal(root, id, DateTimeOffset.UtcNow) is { } refusal)
{
    Console.Error.WriteLine(refusal);
    return 2;
}
Directory.CreateDirectory(root);
string FileAt(string name) => Path.Combine(root, name);
using var guard = File.Open(FileAt("lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
if (File.Exists(FileAt("finished.json")))
{
    using var result = JsonDocument.Parse(File.ReadAllText(FileAt("finished.json")));
    return Campaign.ExitCode(result.RootElement.GetProperty("passed").GetInt32(),
        result.RootElement.GetProperty("failed").GetInt32(), result.RootElement.GetProperty("reason").GetString()!);
}
Campaign.Register(root, id);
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
    // Keep shared single-file runtime extraction separate from disposable case files.
    var sandbox = temp.CreateSubdirectory($"worker-{next}-{Guid.NewGuid():N}");
    psi.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root, "runtime");
    foreach (var key in new[] { "TEMP", "TMP", "TMPDIR" }) psi.Environment[key] = sandbox.FullName;
    psi.Environment["DOTNET_GCHeapHardLimit"] = "10000000"; // 256 MiB, hexadecimal
    psi.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
    psi.Environment["CM_SOAK_TRACE"] = "1";
    File.AppendAllText(FileAt("starts.jsonl"),
        JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, seed = next }) + "\n");
    using var worker = Process.Start(psi)!;
    var output = worker.StandardOutput.ReadToEndAsync();
    var errors = worker.StandardError.ReadToEndAsync();
    string? stop = null;
    while (!worker.WaitForExit(250))
    {
        worker.Refresh();
        if (worker.HasExited) break;
        if (sw.Elapsed.TotalSeconds >= 25) stop = "timeout";
        else if (worker.WorkingSet64 > 512L << 20) stop = "memory";
        if (stop == null) continue;
        worker.Kill(entireProcessTree: true);
        worker.WaitForExit();
        break;
    }
    string detail = await errors;
    // A terminated child cannot execute its finally block. Only remove the unique
    // directory created for this run, after the process has exited.
    try { sandbox.Delete(recursive: true); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        stop ??= "cleanup";
        detail = $"Could not clean {sandbox.Name}: {ex.Message}\n" + detail;
    }
    if (detail.Length > 3000) detail = detail[..3000];
    // The child flushes phase boundaries to the pipe so a killed process leaves a trace.
    var phaseStartsMs = new Dictionary<string, long>();
    int written = 0;
    foreach (string line in (await output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
    {
        int space = line.IndexOf(' ');
        if (space > 0 && long.TryParse(line[(space + 1)..], out long offset))
            phaseStartsMs[line[..space]] = offset;
        else if (int.TryParse(line, out int count))
            written = count;
    }
    string status = stop ?? (worker.ExitCode == 0 && written > 0 ? "pass" : "failure");
    if (status == "pass") { passed++; consecutive = 0; messages += written; }
    else { failed++; consecutive++; written = 0; }
    string record = JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, seed = next,
        status, messages = written, ms = sw.ElapsedMilliseconds, exit = worker.ExitCode, phaseStartsMs, detail });
    File.AppendAllText(log, record + "\n");
    next++;
    Snapshot("running");
    if (consecutive >= 5 || failed >= 50) continue;
    var until = DateTimeOffset.UtcNow.AddSeconds(30);
    while (DateTimeOffset.UtcNow < until && DateTimeOffset.UtcNow < deadline && !File.Exists(FileAt("STOP")))
        await Task.Delay(1000);
}
Snapshot(reason);
Console.WriteLine($"{passed} passed, {failed} failed, stopped by: {reason}");
return Campaign.ExitCode(passed, failed, reason);
