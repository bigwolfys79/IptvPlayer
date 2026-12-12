using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace IptvPlayer.Services;

// Breadcrumbs of the UI thread: the hang watchdog reports the last phases
internal static class UiTrace
{
    private const int Capacity = 16;
    private static readonly string?[] _names = new string?[Capacity];
    private static readonly int[] _threads = new int[Capacity];
    private static readonly long[] _stamps = new long[Capacity];
    private static int _next;

    public static void Mark(string phase)
    {
        var index = Interlocked.Increment(ref _next) & (Capacity - 1);
        Volatile.Write(ref _threads[index], Environment.CurrentManagedThreadId);
        Volatile.Write(ref _stamps[index], Stopwatch.GetTimestamp());
        Volatile.Write(ref _names[index], phase);
    }

    // Last phases of the thread, oldest first (+ms since the previous one)
    public static string Recent(int threadId)
    {
        var items = new List<(long Stamp, string Text)>();
        for (var i = 0; i < Capacity; i++)
        {
            if (Volatile.Read(ref _names[i]) is { } name
                && Volatile.Read(ref _threads[i]) == threadId)
            {
                items.Add((Volatile.Read(ref _stamps[i]), name));
            }
        }

        if (items.Count == 0)
        {
            return "нет";
        }

        items.Sort((a, b) => a.Stamp.CompareTo(b.Stamp));
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < items.Count; i++)
        {
            sb.Append(i == 0
                ? items[i].Text
                : $" → {items[i].Text} (+{Stopwatch.GetElapsedTime(items[i - 1].Stamp).TotalMilliseconds:F0} мс)");
        }

        return sb.ToString();
    }
}

// Native view of the stalled UI thread: wait reason and the module chain of
// its stack (managed frames show as [jit] — method names stay unknown)
internal static class UiHangProbe
{
    private const uint ContextControlInteger = 0x00000003;
    private const uint ThreadSuspendResume = 0x0002;
    private const uint ThreadGetContext = 0x0008;
    private const int MaxStackSlots = 8192;
    private const int MaxFrames = 40;
    private const uint MemCommit = 0x1000;
    // PAGE_EXECUTE_* flags of MEMORY_BASIC_INFORMATION.Protect
    private const uint ExecuteProtectMask = 0xF0;

    private static readonly byte[] _page = new byte[4096];
    private static readonly long[] _slots = new long[MaxStackSlots];
    private static IntPtr _thread;
    private static uint _threadId;
    private static IntPtr _context;
    private static int _stackPointerOffset;
    private static int _instructionPointerOffset;

    // Called once on the UI thread
    public static void Capture()
    {
        int contextSize, flagsOffset, stackPointerOffset, instructionPointerOffset;
        uint contextArch;
        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.X64:
                (contextSize, flagsOffset, stackPointerOffset, instructionPointerOffset, contextArch) =
                    (1232, 48, 152, 248, 0x00100000u);
                break;
            case Architecture.Arm64:
                (contextSize, flagsOffset, stackPointerOffset, instructionPointerOffset, contextArch) =
                    (912, 0, 256, 264, 0x00400000u);
                break;
            default:
                return;
        }

        unsafe
        {
            // CONTEXT must be 16-byte aligned
            _context = (IntPtr)NativeMemory.AlignedAlloc((nuint)contextSize, 16);
        }

        Marshal.WriteInt32(_context, flagsOffset, (int)(contextArch | ContextControlInteger));
        _stackPointerOffset = stackPointerOffset;
        _instructionPointerOffset = instructionPointerOffset;
        _threadId = GetCurrentThreadId();
        _thread = OpenThread(ThreadSuspendResume | ThreadGetContext, false, _threadId);
    }

    // Wait reason of the thread + native frames of its stack, top first
    public static string Describe()
    {
        var thread = _thread;
        if (thread == IntPtr.Zero || _context == IntPtr.Zero)
        {
            return "недоступно";
        }

        try
        {
            // Module list first: it takes the loader lock
            using var process = Process.GetCurrentProcess();
            var modules = process.Modules
                .Cast<ProcessModule>()
                .Select(m => (Base: m.BaseAddress.ToInt64(), m.ModuleMemorySize,
                    Name: Path.GetFileName(m.ModuleName)))
                .OrderBy(m => m.Base)
                .ToArray();
            var wait = ReadThreadState(process);

            var slotCount = 0;
            var instructionPointer = 0L;
            var stackPointer = 0L;
            if (SuspendThread(thread) == uint.MaxValue)
            {
                return $"{wait}; поток не приостанавливается";
            }

            try
            {
                // Raw stack copy only: nothing allocates while the thread is held
                if (!GetThreadContext(thread, _context))
                {
                    return wait + "; контекст недоступен";
                }

                instructionPointer = Marshal.ReadInt64(_context, _instructionPointerOffset);
                stackPointer = Marshal.ReadInt64(_context, _stackPointerOffset);
                // Whole pages from the one holding SP: a partial page may touch the
                // unreadable end of the stack and fail the read as a whole
                var firstSlotOffset = (int)(stackPointer & (_page.Length - 1));
                var pageAddress = stackPointer - firstSlotOffset;
                var firstPage = true;
                while (slotCount < _slots.Length
                       && ReadProcessMemory(GetCurrentProcess(), (IntPtr)pageAddress,
                           _page, (IntPtr)_page.Length, out var read)
                       && read.ToInt64() > 0)
                {
                    for (var i = firstPage ? firstSlotOffset : 0; i < read.ToInt64() && slotCount < _slots.Length; i += 8)
                    {
                        _slots[slotCount++] = BitConverter.ToInt64(_page, i);
                    }

                    firstPage = false;
                    pageAddress += _page.Length;
                }
            }
            finally
            {
                ResumeThread(thread);
            }

            var frames = new List<string>();
            for (var i = 0; i < slotCount && frames.Count < MaxFrames; i++)
            {
                if (Classify(_slots[i], modules) is { } frame
                    && (frames.Count == 0 || frames[^1] != frame))
                {
                    frames.Add(frame);
                }
            }

            var ipModule = Classify(instructionPointer, modules) ?? "[jit]";
            return frames.Count == 0
                ? $"{wait}; IP={ipModule}; стек не прочитан (SP=0x{stackPointer:X}, слотов {slotCount})"
                : $"{wait}; IP={ipModule}; стек: {string.Join(" <- ", frames)}";
        }
        catch (Exception ex)
        {
            return "ошибка: " + ex.Message;
        }
    }

    private static string ReadThreadState(Process process)
    {
        foreach (ProcessThread item in process.Threads)
        {
            using var thread = item;
            if (thread.Id == _threadId)
            {
                return thread.ThreadState == System.Diagnostics.ThreadState.Wait
                    ? $"Wait/{thread.WaitReason}"
                    : thread.ThreadState.ToString();
            }
        }

        return "состояние неизвестно";
    }

    // Module of a code address, [jit] for executable heap, null for data
    private static string? Classify(long value, (long Base, int Size, string Name)[] modules)
    {
        if (value < 0x10000)
        {
            return null;
        }

        var low = 0;
        var high = modules.Length - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var (baseAddress, size, name) = modules[middle];
            if (value < baseAddress)
            {
                high = middle - 1;
            }
            else if (value >= baseAddress + size)
            {
                low = middle + 1;
            }
            else
            {
                return name;
            }
        }

        // Managed code lives in executable heap pages
        return VirtualQuery((IntPtr)value, out var info,
                   (IntPtr)Marshal.SizeOf<MemoryBasicInformation>()) != IntPtr.Zero
               && info.State == MemCommit
               && (info.Protect & ExecuteProtectMask) != 0
            ? "[jit]"
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public uint PartitionId;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint Alignment;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SuspendThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadContext(IntPtr thread, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr baseAddress,
        [Out] byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation buffer, IntPtr length);
}
