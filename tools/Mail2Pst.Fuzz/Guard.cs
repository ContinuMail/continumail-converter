// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mail2Pst.Fuzz;

/// <summary>
/// Starts a program, mostly this one once more, for inputs that can end the process. Windows shows a box when a stack overflows, and no error mode
/// prevents it when its service for error reports is off. So this process is the debugger of the other: it hears of the fault before
/// Windows does, after .NET has written the stack, and ends the process.
/// </summary>
public static unsafe partial class Guard
{
    public const int TimeCode = 71;

    /// <returns>The exit code, <see cref="TimeCode"/> after <paramref name="most"/>, and what it wrote.</returns>
    /// <param name="assembly">Another program than this one.</param>
    public static (int Code, string Output) Run(IReadOnlyList<string> args, TimeSpan most, string? assembly = null)
    {
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet");
        string[] all = ["exec", assembly ?? typeof(Guard).Assembly.Location, .. args];
        return OperatingSystem.IsWindows() ? Debugged(string.Join(' ', all.Prepend(dotnet).Select(Quoted)), most) : Plain(dotnet, all, most);
    }

    private static string Quoted(string arg) => arg.Contains('"') ? throw new ArgumentException("A quote cannot be passed on.") : $"\"{arg.TrimEnd('\\')}\"";

    private static (int, string) Plain(string program, string[] args, TimeSpan most)
    {
        using var process = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
        bool ended = process.WaitForExit(most);
        if (!ended) process.Kill(true);
        return (ended ? process.ExitCode : TimeCode, output.Result + error.Result);
    }

    private static (int, string) Debugged(string command, TimeSpan most)
    {
        string path = Path.GetTempFileName();
        try
        {
            int code;
            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Inheritable))
            {
                nint handle = output.SafeFileHandle.DangerousGetHandle();
                var start = new StartupInfo { Size = sizeof(StartupInfo), Flags = 0x100 /* STARTF_USESTDHANDLES */, Output = handle, Error = handle };
                ProcessInfo made;
                fixed (char* line = command + "\0")
                    // DEBUG_ONLY_THIS_PROCESS and CREATE_NO_WINDOW. If this process ends, the other one does too.
                    if (CreateProcessW(null, line, 0, 0, 1, 0x2 | 0x08000000, 0, null, &start, &made) == 0) throw new Win32Exception();
                using SafeProcessHandle process = new(made.Process, true);
                CloseHandle(made.Thread);
                code = Watch(made.Process, most);
                _ = WaitForSingleObject(made.Process, 10_000);           // its files are closed only then
            }
            return (code, File.ReadAllText(path, Encoding.UTF8));
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    private static int Watch(nint process, TimeSpan most)
    {
        var watch = Stopwatch.StartNew();
        int? fault = null;
        while (true)
        {
            if (fault is null && watch.Elapsed > most) { fault = TimeCode; TerminateProcess(process, TimeCode); }
            DebugEvent e;
            if (WaitForDebugEvent(&e, 100) == 0) continue;
            uint answer = 0x00010002;                                    // DBG_CONTINUE
            switch (e.Kind)
            {
                case 1 when e.FirstChance == 0:                          // nobody took it: here Windows would show the box
                    fault ??= (int)e.Code;
                    TerminateProcess(process, e.Code);
                    break;
                case 1 when e.Code != 0x80000003: answer = 0x80010001; break;   // DBG_EXCEPTION_NOT_HANDLED: the program itself looks at it
                case 3 or 6 when e.File is not (0 or -1): CloseHandle(e.File); break;
                case 5: ContinueDebugEvent(e.Process, e.Thread, answer); return fault ?? (int)e.Code;
            }
            ContinueDebugEvent(e.Process, e.Thread, answer);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 176)]
    private struct DebugEvent
    {
        [FieldOffset(0)] public uint Kind;
        [FieldOffset(4)] public uint Process;
        [FieldOffset(8)] public uint Thread;
        [FieldOffset(16)] public uint Code;          // of an exception or of the end
        [FieldOffset(16)] public nint File;          // of the program or a library
        [FieldOffset(168)] public uint FirstChance;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size; public nint Reserved, Desktop, Title; public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int CreateProcessW(char* program, char* command, nint a, nint b, int inherit, uint flags, nint environment, char* folder, StartupInfo* start, ProcessInfo* made);
    [LibraryImport("kernel32.dll")] private static partial int WaitForDebugEvent(DebugEvent* e, uint milliseconds);
    [LibraryImport("kernel32.dll")] private static partial int ContinueDebugEvent(uint process, uint thread, uint answer);
    [LibraryImport("kernel32.dll")] private static partial int TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32.dll")] private static partial uint WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32.dll")] private static partial int CloseHandle(nint handle);
}
