// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Runtime.InteropServices;

namespace Mail2Pst.Fuzz;

/// <summary>A run that ends its process must not leave a box on the screen of the person at the computer. Only Windows has such boxes.</summary>
public static partial class Quiet
{
    /// <summary>What a process ends with after <see cref="Harness.MostTime"/> has passed five times.</summary>
    public const int HangCode = 70;

    // SEM_FAILCRITICALERRORS, SEM_NOGPFAULTERRORBOX, SEM_NOOPENFILEERRORBOX. The programs that this one starts inherit it. It is not
    // enough for a stack overflow: see Guard.
    private const uint NoBoxes = 0x0001 | 0x0002 | 0x8000;

    [LibraryImport("kernel32.dll")] private static partial uint SetErrorMode(uint mode);
    [LibraryImport("kernel32.dll")] private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateProcess(nint process, uint code);

    public static void Begin() { if (OperatingSystem.IsWindows()) SetErrorMode(NoBoxes); }

    /// <summary>Runs one input. A hang is written to the error output with the input and the place, and ends the process.</summary>
    internal static void Run(string target, byte[] data, TimeSpan most, Action<byte[]> run)
    {
        // libFuzzer keeps the input of a process that aborts, and the runner of the server reads this text.
        if (!OperatingSystem.IsWindows())
        {
            using var abort = new Timer(_ => Environment.FailFast($"HANG {target}"), null, most, Timeout.InfiniteTimeSpan);
            run(data);
            return;
        }
        Begin();
        // Environment.FailFast shows a box. An abort of the thread is the only way to learn where it is.
        using var stop = new CancellationTokenSource(most);
        using var kill = new Timer(_ => End(target, data, "(no place: it did not stop)"), null, most + TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
#pragma warning disable SYSLIB0046
        System.Runtime.ControlledExecution.Run(() =>
        {
            try { run(data); }
            catch (ThreadAbortException ex) { End(target, data, ex.StackTrace ?? ""); }
        }, stop.Token);
#pragma warning restore SYSLIB0046
    }

    private static void End(string target, byte[] data, string place)
    {
        Console.Error.WriteLine($"HANG {target}\ninput {Convert.ToBase64String(data)}\n{place}");
        Console.Error.Flush();
        TerminateProcess(GetCurrentProcess(), HangCode);
    }
}
