using System.Threading;
using System.Threading.Tasks;
using AmpzDesktopBooster.Interop;

namespace AmpzDesktopBooster.Services;

/// <summary>Memoria de video dedicada en un instante, en GB.</summary>
public readonly record struct VramSnapshot(double UsedGb, double TotalGb);

/// <summary>
/// VRAM usada / total de la placa con más memoria dedicada. No sabe nada de UI.
///
/// Usa los contadores de Windows y no NVML (nvidia-smi) por dos motivos: sirven para cualquier marca, y
/// NVML habla con el driver de la placa, lo que en una notebook híbrida puede mantenerla despierta.
///
/// ⚠ La lectura corre SIEMPRE fuera del thread que llama. La barra muestrea desde el thread de UI, que es
/// el del hook de teclado, y abrir PDH la primera vez carga las librerías de contadores del sistema:
/// hacerlo ahí congelaría las teclas. <see cref="Latest"/> devuelve lo último leído, sin esperar.
/// </summary>
public sealed class VramMonitor
{
    /// <summary>Espera entre intentos tras un fallo (sin placa, driver reiniciándose).</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private const double Gb = 1024d * 1024d * 1024d;

    private int _busy;                    // 1 = hay una lectura en curso: nunca se apilan
    private volatile object? _latest;     // VramSnapshot boxeado: el cambio de referencia es atómico

    // Sólo los toca la lectura en curso, que es una a la vez.
    private nint _query, _counter;
    private double _totalGb;
    private DateTime _retryAt = DateTime.MinValue;

    /// <summary>Última lectura, o null si todavía no hubo o no hay placa con memoria dedicada.</summary>
    public VramSnapshot? Latest => _latest is VramSnapshot s ? s : null;

    /// <summary>Pide una lectura nueva en segundo plano. Vuelve al instante.</summary>
    public void RequestRefresh()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try { Refresh(); }
            catch { Fail(); }             // un contador roto nunca voltea la barra
            finally { Volatile.Write(ref _busy, 0); }
        });
    }

    private void Refresh()
    {
        if (_query == 0 && (DateTime.UtcNow < _retryAt || !Open()))
            return;

        if (GpuMemoryNative.PdhCollectQueryData(_query) != 0 ||
            GpuMemoryNative.PdhGetFormattedCounterValue(_counter, GpuMemoryNative.PdhFmtLarge, 0, out var v) != 0)
        {
            // Si el driver se reinicia, la placa vuelve con OTRO LUID: se cierra y se busca de nuevo.
            Fail();
            return;
        }
        _latest = new VramSnapshot(v.Large / Gb, _totalGb);
    }

    private bool Open()
    {
        if (GpuMemoryNative.FindLargestAdapter() is not { } gpu ||
            GpuMemoryNative.PdhOpenQuery(null, 0, out _query) != 0)
        {
            Fail();
            return false;
        }

        string path = $@"\GPU Adapter Memory(luid_0x{gpu.LuidHigh:X8}_0x{gpu.LuidLow:X8}_phys_0)\Dedicated Usage";
        if (GpuMemoryNative.PdhAddEnglishCounter(_query, path, 0, out _counter) != 0)
        {
            Fail();
            return false;
        }
        _totalGb = gpu.DedicatedBytes / Gb;
        return true;
    }

    private void Fail()
    {
        if (_query != 0) GpuMemoryNative.PdhCloseQuery(_query);
        _query = _counter = 0;
        _latest = null;
        _retryAt = DateTime.UtcNow + RetryDelay;
    }
}
