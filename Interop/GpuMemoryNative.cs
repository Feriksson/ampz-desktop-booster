using System.Runtime.InteropServices;

namespace AmpzDesktopBooster.Interop;

/// <summary>
/// P/Invoke para la memoria de video: DXGI dice qué placas hay y cuánta VRAM tienen; PDH (los
/// contadores de rendimiento de Windows, los mismos del Administrador de tareas) dice cuánta se usa.
/// </summary>
internal static unsafe partial class GpuMemoryNative
{
    /// <summary>Una placa: su LUID (la clave con que PDH la nombra) y su VRAM dedicada en bytes.</summary>
    internal readonly record struct Adapter(uint LuidLow, int LuidHigh, ulong DedicatedBytes);

    // ───────────── DXGI ─────────────

    private static readonly Guid IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    private const uint DxgiAdapterFlagSoftware = 2;

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(in Guid riid, out nint factory);

    /// <summary>
    /// La placa física con MÁS memoria dedicada, o null. En una notebook híbrida es la discreta: la
    /// integrada sólo reserva un pedacito de la RAM. Se llama por vtable (IDXGIFactory1::EnumAdapters1
    /// = 12, IDXGIAdapter1::GetDesc1 = 10) para no sumar un paquete de DirectX por dos métodos.
    /// </summary>
    internal static Adapter? FindLargestAdapter()
    {
        if (CreateDXGIFactory1(in IidFactory1, out nint factory) < 0) return null;

        Adapter? best = null;
        try
        {
            var enumAdapters = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(void***)factory)[12];
            for (uint i = 0; ; i++)
            {
                nint adapter;
                if (enumAdapters(factory, i, &adapter) < 0) break;   // DXGI_ERROR_NOT_FOUND = no hay más
                try
                {
                    DxgiAdapterDesc1 desc;
                    var getDesc = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)(*(void***)adapter)[10];
                    if (getDesc(adapter, &desc) < 0 || (desc.Flags & DxgiAdapterFlagSoftware) != 0) continue;

                    ulong bytes = desc.DedicatedVideoMemory;
                    if (bytes > (best?.DedicatedBytes ?? 0))
                        best = new Adapter(desc.LuidLow, desc.LuidHigh, bytes);
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return best;
    }

    // ───────────── PDH ─────────────

    internal const uint PdhFmtLarge = 0x00000400;

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct PdhCounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public long Large;
    }

    [LibraryImport("pdh.dll", EntryPoint = "PdhOpenQueryW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint PdhOpenQuery(string? dataSource, nint userData, out nint query);

    // "English": los nombres de los contadores están TRADUCIDOS en un Windows en español.
    [LibraryImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint PdhAddEnglishCounter(nint query, string path, nint userData, out nint counter);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhCollectQueryData(nint query);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out PdhCounterValue value);

    [LibraryImport("pdh.dll")]
    internal static partial uint PdhCloseQuery(nint query);
}
