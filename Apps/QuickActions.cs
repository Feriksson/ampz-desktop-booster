using System;
using System.Collections.Generic;
using System.Diagnostics;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Interop;
using AmpzDesktopBooster.Services;
using AmpzDesktopBooster.Services.Localization;

namespace AmpzDesktopBooster.Apps;

/// <summary>
/// Acciones sin ventana propia: abrir Descargas (desktop-aware) y abrir Windows Terminal en la
/// carpeta del Explorer activo. Las dispara el router directo desde un hotkey.
/// </summary>
public static class QuickActions
{
    private static readonly string[] DownloadTitles = { "Descargas", "Downloads" };

    /// <summary>
    /// Win+F11: si ya hay una ventana de Descargas en ESTE virtual desktop, la activa; si no,
    /// abre una nueva. Evita duplicar ventanas de Descargas por desktop (como el legacy).
    /// </summary>
    public static void OpenDownloads(DesktopService desktops)
    {
        int current = desktops.Current;

        IntPtr found = WindowMethods.FindVisible(hwnd => IsDownloadsOn(hwnd, current));
        if (found != IntPtr.Zero)
        {
            // Ya hay una en este desk → traerla al frente con el mismo ForceForeground confiable que
            // el resto (preserveMaximized: si está maximizada no la achicamos, sólo des-minimizamos).
            // Antes era Show(SW_RESTORE)+SetForegroundWindow a secas, que no vence el anti-robo de
            // foco cuando venimos de un hotkey global y encima des-maximizaba.
            WindowMethods.ForceForeground(found);
            return;
        }

        // No había en este desk → abrir nueva (explorer la lanza en el desktop actual) y, como la
        // crea explorer.exe (no nosotros), forzarle el foreground cuando aparezca.
        try { UnelevatedLauncher.Start(new ProcessStartInfo("explorer.exe") { Arguments = "shell:Downloads", UseShellExecute = true }); }
        catch { return; }
        WindowFocuser.FocusWhenReady(hwnd => IsDownloadsOn(hwnd, current));
    }

    /// <summary>¿Es <paramref name="hwnd"/> la ventana de Descargas en el escritorio virtual dado?</summary>
    private static bool IsDownloadsOn(IntPtr hwnd, int desktop)
    {
        if (WindowMethods.ClassOf(hwnd) != "CabinetWClass") return false;
        string title = WindowMethods.TextOf(hwnd);
        bool isDownloads = false;
        foreach (var t in DownloadTitles)
            if (title.Equals(t, StringComparison.OrdinalIgnoreCase)) { isDownloads = true; break; }
        return isDownloads && VirtualDesktopAccessor.GetWindowDesktopNumber(hwnd) == desktop;
    }

    /// <summary>
    /// Win+`: abre el shell preferido (pwsh → powershell) parado en la RUTA ACTUAL del Explorer.
    /// A propósito ignora las carpetas seleccionadas (usa <see cref="ExplorerContext.GetCurrentTargetPath"/>,
    /// no <c>GetTargetPaths</c>): con varias carpetas marcadas abría una terminal por cada una, que
    /// es justo lo que no se quiere. Una selección múltiple solo tiene sentido en "Abrir con" (Win+F2).
    /// </summary>
    public static void OpenTerminalInExplorerPath()
    {
        try { Shell.OpenInDir(ExplorerContext.GetCurrentTargetPath()); }
        catch { }
    }

    /// <summary>
    /// Win+F1: abre MediaTagger con la RUTA ACTUAL del Explorer (<c>--open "&lt;carpeta&gt;"</c>,
    /// el contrato de línea de comandos de MediaTagger). Mismo criterio que Win+` y Win+F2: una sola
    /// carpeta, la que se está mirando, sin importar lo seleccionado. Sale DE-elevado como todo lo
    /// que lanza la app, y como la ventana la crea otro proceso, se le fuerza el foreground al
    /// aparecer en este escritorio. La ruta es la del instalador (Velopack, por usuario).
    /// </summary>
    public static void OpenMediaTaggerInExplorerPath()
    {
        string? exe = AppDetector.FirstExisting(@"%LOCALAPPDATA%\MediaTagger\MediaTagger.exe");
        if (exe is null)
        {
            Toasts.Error("MediaTagger", Loc.T("Router.MediaTaggerMissing"));
            return;
        }

        string folder = ExplorerContext.GetCurrentTargetPath();
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = folder };
        psi.ArgumentList.Add("--open");
        psi.ArgumentList.Add(folder);
        // MediaTagger es multi-instancia: cada lanzamiento abre una ventana NUEVA. Si ya había una en
        // este escritorio, esperar "la primera de MediaTagger" la encontraba al instante (~130ms) y le
        // daba el foco a la VIEJA; la nueva nacía ~600ms después, sin foco. Medido con log a archivo.
        // Por eso se fotografían las existentes ANTES de lanzar y sólo se espera una que no esté ahí.
        var existing = new HashSet<IntPtr>();
        WindowMethods.FindVisible(hwnd =>
        {
            if (IsMediaTagger(hwnd)) existing.Add(hwnd);
            return false; // recorre todas
        });

        try { UnelevatedLauncher.Start(psi); }
        catch { return; }

        if (Shell.Desktops is null) return;
        int current = Shell.Desktops.Current;
        WindowFocuser.FocusWhenReady(hwnd =>
            !existing.Contains(hwnd) && IsMediaTagger(hwnd)
            && VirtualDesktopAccessor.GetWindowDesktopNumber(hwnd) == current,
            retries: 60); // ~7s: un arranque en frío de MediaTagger (stub + WPF) pasa los 3s del default
    }

    /// <summary>
    /// Ventana de MediaTagger. El stub de Velopack relanza current\MediaTagger.exe: mismo nombre de
    /// proceso, así que alcanza con el nombre.
    /// </summary>
    private static bool IsMediaTagger(IntPtr hwnd) =>
        WindowMethods.ProcessNameOf(hwnd).Equals("MediaTagger.exe", StringComparison.OrdinalIgnoreCase);
}
