using System.IO;
using System.Text.Json;
using AmpzDesktopBooster.Persistence;

namespace AmpzDesktopBooster.Services;

/// <summary>Cada widget que la barra sabe mostrar. El enum es el contrato modular.</summary>
public enum WidgetKind
{
    Clock,
    Date,
    Cpu,
    Ram,
    Network,
    Battery,
    Ip,
    Vram,
}

/// <summary>
/// Qué widgets están activos. Se PERSISTE en %APPDATA%\AmpzDesktopBooster\widgets.json.
/// Un toggle que no se recuerda no sirve para nada — por eso persistimos.
/// Defaults: solo hora y RAM (lo que el usuario dijo que realmente importa).
/// </summary>
public sealed class WidgetSettings
{
    public bool Clock { get; set; } = true;
    public bool Date { get; set; } = false;
    public bool Cpu { get; set; } = false;
    public bool Ram { get; set; } = true;
    public bool Vram { get; set; } = true;   // sin placa dedicada la barra no lo muestra igual
    public bool Network { get; set; } = false;
    public bool Battery { get; set; } = false;

    // IPs (LAN + pública). Default ON: es info que se consulta a menudo y que hoy obliga a abrir una
    // terminal o una web. Un widget que hay que ir a descubrir en el tray no resuelve ese problema.
    public bool Ip { get; set; } = true;

    /// <summary>
    /// true = la barra se acopla ARRIBA de la pantalla; false (default) = abajo, como siempre fue.
    /// No es un widget (por eso no entra al enum ni a Get/Set), pero vive acá porque widgets.json ES
    /// el archivo de "cómo se ve la barra" y la única dueña que lo escribe es la propia BarWindow —
    /// abrir un segundo archivo para un solo bool habría sido una fuente de verdad más sin ganar nada.
    /// Un bool y no un enum de 4 bordes: lateral (izq/der) no tiene sentido con una barra horizontal
    /// de widgets. Un widgets.json viejo sin el campo deserializa false → abajo, sin migración.
    /// ⚠ Lo escribe SÓLO la barra (BarWindow.SetDockTop): la config le avisa, no guarda su copia —
    /// si no, el próximo toggle de widget desde el tray pisaría el valor con su instancia vieja.
    /// </summary>
    public bool DockTop { get; set; }

    // ---- Acceso genérico por enum: permite que el tray sea agnóstico del orden ----

    public bool Get(WidgetKind kind) => kind switch
    {
        WidgetKind.Clock => Clock,
        WidgetKind.Date => Date,
        WidgetKind.Cpu => Cpu,
        WidgetKind.Ram => Ram,
        WidgetKind.Vram => Vram,
        WidgetKind.Network => Network,
        WidgetKind.Battery => Battery,
        WidgetKind.Ip => Ip,
        _ => false,
    };

    public void Set(WidgetKind kind, bool value)
    {
        switch (kind)
        {
            case WidgetKind.Clock: Clock = value; break;
            case WidgetKind.Date: Date = value; break;
            case WidgetKind.Cpu: Cpu = value; break;
            case WidgetKind.Ram: Ram = value; break;
            case WidgetKind.Vram: Vram = value; break;
            case WidgetKind.Network: Network = value; break;
            case WidgetKind.Battery: Battery = value; break;
            case WidgetKind.Ip: Ip = value; break;
        }
    }

    // ---- Persistencia ----

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static string SettingsPath
    {
        get
        {
            // Config de usuario va en AppData, NO junto al exe. Es lo correcto.
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AmpzDesktopBooster");
            return Path.Combine(dir, "widgets.json");
        }
    }

    public static WidgetSettings Load()
    {
        try
        {
            // Lectura a prueba de archivo roto (.bak / aparta el dañado) — ver SafeFile.
            var loaded = SafeFile.LoadJson(SettingsPath, json => JsonSerializer.Deserialize<WidgetSettings>(json));
            if (loaded is not null) return loaded;
        }
        catch
        {
            // settings corrupto o ilegible → arrancamos con defaults, no crasheamos
        }
        return new WidgetSettings();
    }

    public void Save()
    {
        try
        {
            SafeFile.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch
        {
            // si no podemos guardar (permisos, disco), seguimos en memoria igual
        }
    }
}
