using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using WebGpuSharp;
using WebGpuSharp.FFI;

namespace Engine.Client.WebGpu;

/// <summary>What the process was using when the device was lost: most losses that aren't driver crashes are a limit.</summary>
internal static class GpuLossReport
{
    /// <summary>Makes no WebGPU calls, so it can run inside the device loss callback.</summary>
    public static string DescribeUsage()
    {
        var text = new StringBuilder();
        using (var process = Process.GetCurrentProcess())
        {
            text.Append($"Process: {Megabytes((u64)process.PrivateMemorySize64)} private, ")
                .Append($"{Megabytes((u64)process.WorkingSet64)} working set, {process.HandleCount} handles, ")
                .Append($"{process.Threads.Count} threads, up {DateTime.Now - process.StartTime:hh\\:mm\\:ss}")
                .AppendLine();
        }

        var gc = GC.GetGCMemoryInfo();
        text.Append($"Managed heap: {Megabytes((u64)GC.GetTotalMemory(false))} used, ")
            .Append($"{Megabytes((u64)gc.TotalCommittedBytes)} committed; machine at the last GC: ")
            .Append($"{Megabytes((u64)gc.MemoryLoadBytes)} of {Megabytes((u64)gc.TotalAvailableMemoryBytes)} in use")
            .AppendLine();

        if (OperatingSystem.IsWindows() && DxgiVideoMemory.TryQuery() is { } video)
        {
            text.Append($"Video memory: {Megabytes(video.Local.Usage)} of {Megabytes(video.Local.Budget)} budget, ")
                .Append($"shared {Megabytes(video.Shared.Usage)} of {Megabytes(video.Shared.Budget)} budget")
                .AppendLine();
        }

        text.Append($"WebGPU objects: {WebGpuSafeHandle.GetTotalActiveHandles()} live (")
            .Append($"{WebGpuSafeHandle.GetActiveHandles<BufferHandle>()} buffers, ")
            .Append($"{WebGpuSafeHandle.GetActiveHandles<TextureHandle>()} textures, ")
            .Append($"{WebGpuSafeHandle.GetActiveHandles<TextureViewHandle>()} views, ")
            .Append($"{WebGpuSafeHandle.GetActiveHandles<BindGroupHandle>()} bind groups, ")
            .Append($"{WebGpuSafeHandle.GetActiveHandles<SamplerHandle>()} samplers), ")
            .Append($"{WebGpuSafeHandle.LeakCount} leaked");
        return text.ToString();
    }

    private static string Megabytes(u64 bytes) => $"{bytes / (1024.0 * 1024.0):N0} MB";
}

/// <summary>This process's video memory as Windows counts it. WebGPU has no way to ask for it.</summary>
internal static unsafe class DxgiVideoMemory
{
    /// <param name="Budget">What Windows lets the process use now; past it, allocations get slow or fail.</param>
    public readonly record struct Segment(u64 Budget, u64 Usage);

    private struct QueryVideoMemoryInfo
    {
        public u64 Budget;
        public u64 CurrentUsage;
        public u64 AvailableForReservation;
        public u64 CurrentReservation;
    }

    private static readonly Guid FactoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid Adapter3Id = new("645967a4-1392-4310-a798-8053ce3e93fd");

    // Positions in the COM vtables of dxgi1_4.h, which never change.
    private const i32 QueryInterface = 0;
    private const i32 Release = 2;
    private const i32 FactoryEnumAdapters1 = 12;
    private const i32 Adapter3QueryVideoMemoryInfo = 14;

    /// <summary>The adapter this process uses most; null when DXGI reports none.</summary>
    public static (Segment Local, Segment Shared)? TryQuery()
    {
        if (!NativeLibrary.TryLoad("dxgi.dll", out var dxgi)) return null;
        void* factory = null;
        try
        {
            var createFactory = (delegate* unmanaged[Stdcall]<Guid*, void**, i32>)
                NativeLibrary.GetExport(dxgi, "CreateDXGIFactory1");
            var factoryId = FactoryId;
            if (createFactory(&factoryId, &factory) < 0) return null;

            (Segment Local, Segment Shared)? most = null;
            void* adapter;
            for (u32 index = 0;
                 ((delegate* unmanaged[Stdcall]<void*, u32, void**, i32>)Method(factory, FactoryEnumAdapters1))(
                     factory, index, &adapter) >= 0;
                 index++)
            {
                if (TryQueryAdapter(adapter) is { } usage && !(usage.Local.Usage <= most?.Local.Usage)) most = usage;
                ReleaseObject(adapter);
            }

            return most;
        }
        finally
        {
            if (factory != null) ReleaseObject(factory);
            NativeLibrary.Free(dxgi);
        }
    }

    private static (Segment Local, Segment Shared)? TryQueryAdapter(void* adapter)
    {
        void* adapter3;
        var id = Adapter3Id;
        if (((delegate* unmanaged[Stdcall]<void*, Guid*, void**, i32>)Method(adapter, QueryInterface))(
                adapter, &id, &adapter3) < 0)
            return null;
        try
        {
            return TryQuerySegment(adapter3, 0) is { } local && TryQuerySegment(adapter3, 1) is { } shared
                ? (local, shared)
                : null;
        }
        finally
        {
            ReleaseObject(adapter3);
        }
    }

    private static Segment? TryQuerySegment(void* adapter3, i32 segmentGroup)
    {
        QueryVideoMemoryInfo info;
        var query = (delegate* unmanaged[Stdcall]<void*, u32, i32, QueryVideoMemoryInfo*, i32>)
            Method(adapter3, Adapter3QueryVideoMemoryInfo);
        return query(adapter3, 0, segmentGroup, &info) >= 0 ? new Segment(info.Budget, info.CurrentUsage) : null;
    }

    private static void* Method(void* instance, i32 index) => (*(void***)instance)[index];

    private static void ReleaseObject(void* instance) =>
        ((delegate* unmanaged[Stdcall]<void*, u32>)Method(instance, Release))(instance);
}
