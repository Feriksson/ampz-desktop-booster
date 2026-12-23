using System.Runtime.InteropServices;

namespace AmpzDesktopBooster.Interop;

/// <summary>
/// Carpetas conocidas que <see cref="Environment.SpecialFolder"/> no trae. Descargas es la que falta:
/// se le pregunta al shell porque el usuario puede haberla movido a otra unidad, y
/// <c>%USERPROFILE%\Downloads</c> a secas apuntaría a una carpeta que ya no usa.
/// </summary>
internal static partial class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, IntPtr hToken, out string? ppszPath);

    public static string Downloads
    {
        get
        {
            try
            {
                if (SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out string? path) == 0
                    && !string.IsNullOrEmpty(path)) return path;
            }
            catch { /* el shell no respondió → el lugar por defecto */ }
            return System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }
}
