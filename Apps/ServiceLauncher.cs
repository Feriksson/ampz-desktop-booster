using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Interop;
using AmpzDesktopBooster.Persistence;

namespace AmpzDesktopBooster.Apps;

/// <summary>Por qué no se pudo lanzar un servicio — la ventana traduce el motivo a un mensaje que orienta.</summary>
public enum LaunchResult
{
    Ok,
    /// <summary>La entrada no tiene comando: es de SOLO MONITOREO (típicamente migrada del viejo ports.json).</summary>
    NoCommand,
    /// <summary>No tiene directorio de trabajo — un comando sin dónde correr no se puede lanzar.</summary>
    NoWorkDir,
    /// <summary>El directorio configurado ya no existe en disco (repo movido o worktree borrado).</summary>
    WorkDirMissing,
    /// <summary>El comando usa <c>{ip}</c> pero no hay IP de LAN para poner en su lugar.</summary>
    NoNetwork,
    /// <summary>El comando usa <c>{port}</c> pero el servicio no declara puerto.</summary>
    NoPortToken,
    /// <summary>
    /// Es una instancia de plantilla por worktree y su scope no tiene raíz de repo: el directorio
    /// relativo no tiene contra qué resolverse. Motivo propio para no decir "el directorio no
    /// existe", que mandaría a buscar una carpeta que nunca hubo.
    /// </summary>
    NoRepoRoot,
}

/// <summary>
/// Lanza un <see cref="ServiceEntry"/>. Es deliberadamente FLACO: todo el trabajo pesado ya lo hace
/// <see cref="Shell.RunInDir"/> —resolver un pwsh LANZABLE (no el del paquete MSIX, que muere en
/// hostfxr), pasar el comando por -EncodedCommand para que las comillas no las destroce wt.exe, y
/// decidir ventana nueva vs pestaña según el escritorio virtual actual—. Escribir un launcher propio
/// habría sido re-pelear las tres cosas.
///
/// El servicio corre en una TERMINAL VISIBLE a propósito, no oculto: los logs de un dev server son
/// justo lo que querés mirar cuando algo no levanta. Por eso tampoco capturamos su salida ni
/// guardamos su PID — ver el comentario de "estado" en ServicesWindow para el porqué de que el PID
/// no sirva acá (wt.exe delega en su proceso monarca: el PID que volvería NO es el del dev server).
/// </summary>
public static class ServiceLauncher
{
    /// <summary>
    /// <paramref name="elevated"/> (acá y en <see cref="LaunchMany"/> / <see cref="LaunchGroupMissing"/>)
    /// es un FORZADO de la lanzada, no la elevación efectiva: la terminal nace con token de
    /// administrador si el servicio lo pide (<see cref="ServiceEntry.RunElevated"/>, el flag
    /// persistido) O si esta lanzada lo fuerza (Ctrl+Shift+Enter en la ventana). Se resuelve POR
    /// SERVICIO en <see cref="Resolve"/>, así que un lote puede salir mixto — "levantar todo" lanza
    /// elevados los marcados y normal el resto en la misma pasada (<see cref="Shell.RunMany"/> lo parte).
    /// Default false: la app corre elevada y lo que lanza NO debe heredarlo salvo pedido explícito.
    /// </summary>
    public static LaunchResult Launch(ServiceEntry service, bool elevated = false)
    {
        var result = Resolve(service, elevated, out var job);
        if (result != LaunchResult.Ok) return result;

        Shell.RunInDir(job.WorkingDir, job.Command, job.CloseOnExit, job.Elevated, job.Title);
        return LaunchResult.Ok;
    }

    /// <summary>
    /// Lanza VARIOS servicios de una, todos en la MISMA ventana de terminal (una pestaña cada uno).
    /// Devuelve cuántos se pudieron resolver — los que no (directorio inexistente, {ip} sin red)
    /// quedan afuera en silencio, igual que antes: en un arranque grupal el que falla no puede
    /// frenar a los demás ni tapar la pantalla con un modal por cada uno.
    ///
    /// POR QUÉ EXISTE Y NO ES UN <c>foreach</c> DE <see cref="Launch"/> — que es lo que era, y estaba
    /// MAL: <see cref="Shell"/> decide "ventana nueva vs pestaña" preguntando si YA hay una ventana de
    /// Windows Terminal en el escritorio actual, y wt.exe crea sus ventanas de forma ASÍNCRONA (vía su
    /// proceso monarca). En un lazo sincrónico las N preguntas se hacen antes de que NINGUNA de las
    /// ventanas exista, así que las N contestaban "no hay" y abrían N ventanas. Lanzando uno por uno a
    /// mano el bug no aparece porque entre clic y clic la ventana alcanza a nacer.
    ///
    /// La cura NO es esperar entre lanzadas —eso sería arreglar una carrera con timing, que en este
    /// repo ya sabemos que no se sostiene— sino que deje de haber N decisiones independientes: se arma
    /// UN solo comando de terminal con todas las pestañas. Ver <see cref="Shell.RunMany"/>.
    ///
    /// <paramref name="failures"/> es para la lanzada de una SELECCIÓN explícita (multi-selección en
    /// el popup): ahí las filas las eligió el usuario una por una, y que una no arranque en silencio
    /// se leería como "el botón ignoró la mitad". El arranque grupal no lo pasa y sigue mudo.
    /// </summary>
    public static int LaunchMany(IEnumerable<ServiceEntry> services,
                                 ICollection<(ServiceEntry Service, LaunchResult Result)>? failures = null,
                                 bool elevated = false)
    {
        var jobs = new List<ShellJob>();
        foreach (var s in services)
        {
            var result = Resolve(s, elevated, out var job);
            if (result == LaunchResult.Ok) jobs.Add(job);
            else failures?.Add((s, result));
        }

        if (jobs.Count == 0) return 0;
        Shell.RunMany(jobs);
        return jobs.Count;
    }

    /// <summary>
    /// Valida el servicio y expande sus tokens, SIN lanzar nada. Separado de <see cref="Launch"/>
    /// para que el arranque grupal pueda resolver todo primero y recién después disparar una sola vez.
    /// </summary>
    private static LaunchResult Resolve(ServiceEntry service, bool elevated, out ShellJob job)
    {
        job = default;

        string command = service.Command.Trim();
        if (command == "") return LaunchResult.NoCommand;
        if (service.MissingRepoRoot) return LaunchResult.NoRepoRoot;

        string dir = service.WorkDir.Trim();
        if (dir == "") return LaunchResult.NoWorkDir;
        if (!Directory.Exists(dir)) return LaunchResult.WorkDirMissing;

        // Los tokens se resuelven ACÁ, en cada lanzada, y nunca se persiste el valor: ese es todo el
        // punto de {ip} —la IP de LAN la rota el DHCP y cambia al saltar de WiFi a cable—. Ver
        // CommandTokens. Sólo escaneamos las interfaces de red si el comando de verdad los usa.
        string? ip = CommandTokens.HasTokens(command) ? Services.LocalIp.Get() : null;
        var token = CommandTokens.Expand(command, service.Port, ip, out string expanded);
        if (token == TokenResult.NoNetwork) return LaunchResult.NoNetwork;
        if (token == TokenResult.NoPort) return LaunchResult.NoPortToken;

        // El flag del servicio y el forzado de la lanzada se SUMAN: ninguno de los dos puede bajarle
        // la elevación al otro (forzar nunca des-eleva, y sin forzar manda lo que el servicio declara).
        // El título del servicio nombra su pestaña: con decenas abiertas es lo único que las distingue.
        // Una instancia de plantilla trae el suyo armado ("Contexto · wt2 · título", ver
        // ServiceExpansion.TabTitle): cuatro pestañas con el mismo título serían otra vez iguales.
        job = new ShellJob(dir, expanded, service.CloseOnExit, service.RunElevated || elevated,
                           service.TabTitle ?? service.Title);
        return LaunchResult.Ok;
    }

    /// <summary>
    /// ¿Este servicio entra en el arranque grupal ("levantar lo básico")? Lo decide
    /// <see cref="ServiceEntry.AutoStartEffective"/> —NO el puerto— más lo obvio: que haya ALGO que
    /// hacer con la entrada. Ver <see cref="ServiceEntry.AutoStart"/> para por qué el puerto no
    /// alcanzaba (los workers de Laravel corren para siempre sin escuchar nada).
    ///
    /// "Algo que hacer" ya no es sólo un comando: una entrada de SOLO URL no levanta ningún proceso
    /// pero SÍ tiene una acción de arranque grupal (abrirla). Si acá se siguiera exigiendo comando,
    /// la URL quedaría cargada y muda — que es justo lo contrario de para qué se carga.
    /// </summary>
    public static bool IsGroupLaunchable(ServiceEntry s) =>
        s.AutoStartEffective && (s.Command.Trim() != "" || s.Url.Trim() != "");

    /// <summary>
    /// Arranca todo lo AUTO-START y todavía no arriba de un conjunto de pools (scope propio + los
    /// heredados), en una sola tanda: procesos primero, URLs después. Es el corazón de "levantar lo
    /// básico" — lo usa <c>ServicesWindow.LaunchMissing</c> (Win+Shift+Numpad* re-press, Ctrl+Enter). El
    /// launcher de escritorios dinámicos (Win+NumpadEnter) también lo disparaba al crear el desk; eso
    /// se RETIRÓ a pedido del usuario (abrir un escritorio ya no lanza nada por su cuenta).
    ///
    /// <paramref name="groupLaunchedPortless"/> es la marca anti-duplicado de tareas SIN puerto (un
    /// puerto vivo ya se detecta solo vía <see cref="TcpPortInfo.ListeningPorts"/>); null crea una
    /// bolsa descartable — el launcher de desks dinámicos dispara una sola vez por desk nuevo, así
    /// que no necesita recordar nada entre llamadas.
    /// </summary>
    /// <remarks>
    /// Recorre las entradas EXPANDIDAS de cada pool (<see cref="ServicePool.Expanded"/>): una
    /// plantilla entra una vez por worktree, con su directorio y su puerto ya resueltos. Así el
    /// dedupe por puerto vivo y la marca de las tareas sin puerto valen por instancia — el
    /// `queue:listen` de wt1 no se confunde con el de wt2, porque su directorio es otro.
    /// </remarks>
    public static int LaunchGroupMissing(IEnumerable<ServicePool?> scopedPools,
                                         HashSet<string>? groupLaunchedPortless = null,
                                         bool elevated = false) =>
        LaunchGroupMissing(scopedPools.Where(p => p is not null)
                                      .SelectMany(p => p!.Expanded.Select(i => i.Service)),
                           groupLaunchedPortless, elevated);

    /// <summary>
    /// El mismo arranque grupal sobre un conjunto YA expandido de servicios concretos. Lo usa
    /// "levantar este worktree" (la ventana de Servicios pasa sólo las instancias de un N): mismas
    /// reglas de auto-start y de dedupe que "levantar todo", sin re-implementarlas.
    /// </summary>
    public static int LaunchGroupMissing(IEnumerable<ServiceEntry> services,
                                         HashSet<string>? groupLaunchedPortless = null,
                                         bool elevated = false)
    {
        var listening = TcpPortInfo.ListeningPorts();
        var pending = new List<ServiceEntry>();
        var urls = new List<(string Url, int Port)>();
        var portless = groupLaunchedPortless ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in services)
        {
            if (!IsGroupLaunchable(s)) continue;

            if (s.Port > 0)
            {
                if (listening.Contains(s.Port)) continue; // ya está arriba, no lo re-disparamos
            }
            else
            {
                // Sin puerto no hay forma de "ver" si ya corre → la marca por comando+directorio+url
                // es lo único que evita apilar el mismo worker en re-presiones/relanzadas. La URL
                // entra en la huella porque una entrada de SOLO URL no tiene comando ni directorio,
                // y sin ella todas compartirían la MISMA key (sólo se abriría la primera).
                string key = string.Join("\n", s.Command.Trim(), s.WorkDir.Trim(), s.Url.Trim());
                if (!portless.Add(key)) continue;
            }

            if (s.Command.Trim() != "") pending.Add(s);
            if (s.Url.Trim() != "") urls.Add((s.Url.Trim(), s.Port));
        }

        int launched = LaunchMany(pending, elevated: elevated);
        ServiceUrlOpener.OpenAll(urls);
        return launched + urls.Count;
    }
}
