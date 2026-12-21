using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AmpzDesktopBooster.Persistence;

/// <summary>Una entrada de path/URL de un espacio.</summary>
public sealed class PathEntry
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("path")]  public string Path { get; set; } = "";

    /// <summary>
    /// LEGACY — el predeterminado ya NO vive en la entrada, vive en el SCOPE (ver
    /// <see cref="ProjectData.Defaults"/>). Se conserva SÓLO para poder migrar los archivos viejos
    /// una vez; después de migrar queda en false y no se vuelve a escribir.
    ///
    /// Por qué se movió: con contextos, una misma entrada del espacio la ven TODOS sus contextos. Con
    /// el flag en la entrada, marcarla como predeterminada desde un contexto se la cambiaba a todos —
    /// no era propagación, era literalmente el mismo objeto. El predeterminado es una decisión DEL
    /// CONTEXTO en el que estás parado, no una propiedad de la variable.
    /// </summary>
    [JsonPropertyName("default")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Default { get; set; }

    /// <summary>
    /// Cuántas veces se abrió o copió: ordena los resultados del buscador de Variables. Vive en la
    /// entrada (y no en un mapa aparte por path) para que la acompañe sola al renombrarla, corregirle
    /// el path o moverla de scope, y muera con ella al borrarla.
    /// </summary>
    [JsonPropertyName("uses")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Uses { get; set; }

    /// <summary>Último uso (UTC): desempata entre variables con la misma cantidad de <see cref="Uses"/>.</summary>
    [JsonPropertyName("last_used")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public System.DateTime LastUsed { get; set; }
}

/// <summary>
/// Un CONTEXTO (sub-scope) de un espacio: "Plataforma" y "App Mobile" dentro de "Geocontrol".
/// Nace del problema real de tener varios desks del MISMO cliente y confundirlos al cambiar de
/// pantalla — por eso cada contexto lleva su propio <see cref="Color"/>: la señal de identificación
/// es CROMÁTICA (se percibe sin leer), no textual.
///
/// OJO: un contexto NO es un espacio hermano. Sus variables/notas viven bajo la key compuesta
/// "Espacio/Contexto" (ver <c>ProjectStore.ScopeKey</c>) y HEREDAN de las del espacio — así lo
/// que es del cliente (repo raíz, Jira) se carga UNA vez y se ve desde todos sus contextos.
/// </summary>
public sealed class ModuleEntry
{
    [JsonPropertyName("name")]  public string Name { get; set; } = "";

    /// <summary>Color de identificación en "#RRGGBB". Vacío → la UI cae al dorado de DESK +N.</summary>
    [JsonPropertyName("color")] public string Color { get; set; } = "";
}

/// <summary>
/// Un SERVICIO de un scope: CÓMO se levanta algo para laburar en este espacio/contexto
/// ("npm run dev" en el repo de Plataforma, "php -S" con su puerto, "npm start" del Expo).
///
/// Nace de que el catálogo anterior (ports.json) modelaba el PUERTO — que es la CONSECUENCIA — y no
/// el servicio, que es la cosa. Y le faltaba la mitad del ciclo: sabía decirte si algo corría, pero
/// no sabía hacerlo correr. Por eso vive acá, con scope y herencia, y no en un catálogo global suelto.
///
/// EL PUERTO da el ESTADO (🟢/⚪): es lo único que podemos observar de afuera sin mentir.
///
/// OJO — el puerto NO alcanza para decidir qué entra en "levantar todo", y esto se aprendió a los
/// golpes. La regla original era "Port &gt; 0 = servidor, Port == 0 = tarea", y es FALSA en cuanto
/// aparece un worker: `php artisan queue:work`, `schedule:work`, un watcher de assets — corren para
/// siempre y NO escuchan ningún puerto. Clasificarlos como tarea los dejaba afuera del arranque
/// grupal en silencio: levantabas el 80% del stack creyendo que habías levantado todo, que es el peor
/// tipo de bug porque se lee como éxito. Por eso el arranque tiene su propio campo,
/// <see cref="AutoStart"/>. Son dos preguntas distintas y ahora tienen dos campos distintos.
/// </summary>
public sealed class ServiceEntry
{
    [JsonPropertyName("title")]   public string Title { get; set; } = "";

    /// <summary>
    /// Comando a correr en <see cref="WorkDir"/> (ej. "npm run dev"). VACÍO = entrada de SOLO
    /// MONITOREO: sabemos mirarle el puerto pero no sabemos levantarla. Ése es exactamente el caso
    /// de las entradas migradas del viejo ports.json — el caso DEGENERADO del modelo nuevo.
    /// </summary>
    [JsonPropertyName("command")] public string Command { get; set; } = "";

    /// <summary>
    /// Directorio donde corre el comando. Hoy es un path TIPEADO, literal.
    /// Convención reservada para la fase 2: si arranca con "{" es una REFERENCIA a una variable del
    /// scope (ej. "{Repo}"), que se resuelve al lanzar. Se deja el campo como string plano
    /// justamente para que ese día la migración sea CERO — el campo no cambia de forma.
    /// Precedente del mismo idioma en el repo: <c>AppsConfig.Args</c> con "{path}".
    /// </summary>
    [JsonPropertyName("workDir")] public string WorkDir { get; set; } = "";

    /// <summary>Puerto que escucha, o 0 si no escucha ninguno. Da el estado 🟢/⚪ y nada más.</summary>
    [JsonPropertyName("port")]    public int Port { get; set; }

    /// <summary>
    /// URL que se abre en el browser cuando el servicio se lanza (y en "levantar todo"). VACÍA = el
    /// servicio no abre nada.
    ///
    /// Es un CAMPO de la entrada y no un tipo de entrada aparte, y eso no es un ahorro de código: la
    /// URL de un dev server no es una cosa suelta, es PARTE del servicio — "levantá el front y abrime
    /// /platform" es UN gesto. Modelándola como fila propia habría que mantener a mano dos filas
    /// acopladas (mismo puerto, mismo scope, mismo autoStart) que nada obliga a moverse juntas.
    /// Como el resto de los campos son opcionales, la entrada de SOLO URL (sin comando ni puerto)
    /// sale gratis: es el mismo caso degenerado que ya existía para el sólo-monitoreo.
    ///
    /// Se guarda TAL CUAL la tipeó el usuario; el esquema lo antepone <see cref="Desktops.UrlHelper"/>
    /// al abrir, igual que en las variables — así "localhost:6080/platform" también vale.
    /// </summary>
    [JsonPropertyName("url")]     public string Url { get; set; } = "";

    /// <summary>
    /// ¿Entra en "levantar todo"? NULLABLE a propósito: <c>null</c> = "no lo decidí, usá el default
    /// inteligente" (<see cref="AutoStartEffective"/>).
    ///
    /// Es nullable y no un bool pelado porque un bool se deserializa en <c>false</c> cuando la key no
    /// está en el JSON — y eso habría apagado EN SILENCIO el arranque grupal de todos los servicios
    /// ya cargados al actualizar la app. Con nullable, "campo ausente" y "el usuario lo destildó" son
    /// dos cosas distintas, que es exactamente la diferencia que importa acá. Migración: CERO.
    /// </summary>
    [JsonPropertyName("autoStart")] public bool? AutoStart { get; set; }

    /// <summary>
    /// Si entra o no en el arranque grupal. Default cuando el usuario no se pronunció: lo dicta el
    /// puerto (con puerto = servidor = arranca; sin puerto = tarea suelta = no). Cubre el 95% sin que
    /// tengas que tocar nada, y deja el worker sin puerto a un solo clic.
    ///
    /// La entrada de SOLO URL (sin comando) es la excepción y arranca por default: cargar una URL
    /// suelta en esta lista no tiene otro propósito que abrirla con el resto — si no arrancara sola,
    /// la feature nacería apagada y habría que ir a tildarla entrada por entrada.
    /// </summary>
    [JsonIgnore]
    public bool AutoStartEffective => AutoStart ?? (Port > 0 || IsUrlOnly);

    /// <summary>Entrada de SOLO URL: no sabe levantar nada, sólo abrir el browser.</summary>
    [JsonIgnore]
    public bool IsUrlOnly => Command.Trim() == "" && Url.Trim() != "";

    /// <summary>
    /// ¿Cerrar la pestaña de terminal al terminar el comando? Pensado para comandos LANZADORES
    /// (ej. "code .") cuyo único trabajo es abrir OTRA app: una vez hecho eso, la pestaña queda
    /// abierta y vacía sin ningún propósito. Default OFF (bool no-nullable: falta en el JSON viejo
    /// = false, que es justo el comportamiento de siempre — no tocamos servicios ya cargados).
    ///
    /// Cuando está ON, <see cref="Apps.Shell"/> arma la pestaña SIN <c>-NoExit</c>, así pwsh sale
    /// solo al terminar el comando. Windows Terminal cierra la pestaña sólo si el exit code fue 0
    /// (su default <c>closeOnExit: graceful</c>) — un lanzador que FALLA deja la pestaña abierta
    /// mostrando el error, y eso es intencional: no queremos tragarnos un fallo en silencio.
    /// </summary>
    [JsonPropertyName("closeOnExit")] public bool CloseOnExit { get; set; }

    /// <summary>
    /// "Ejecutar como administrador": la terminal de ESTE comando nace con token elevado en toda
    /// lanzada — a mano y también en "levantar todo". Default OFF, y es el default que importa: la
    /// app corre elevada (tarea programada) y lo que lanza NO debe heredarlo salvo pedido explícito;
    /// un `npm run dev` elevado deja archivos que después tu usuario normal no puede tocar.
    ///
    /// Bool no-nullable por el mismo motivo que <see cref="CloseOnExit"/>: falta en el JSON viejo =
    /// false = el comportamiento por defecto, así que no hay nada que migrar.
    ///
    /// Es la mitad PERSISTIDA de la elección. La otra es por lanzada (Ctrl+Shift+Enter en la ventana
    /// de Servicios), que eleva una vez sin tocar este flag — ver <see cref="Apps.ServiceLauncher"/>.
    /// </summary>
    [JsonPropertyName("runElevated")] public bool RunElevated { get; set; }

    // ── PLANTILLA POR WORKTREE ──────────────────────────────────────────────────────────────────
    // Nace de un catálogo real: 6 comandos × 4 worktrees = 24 entradas casi idénticas, que entre
    // copia y copia sólo cambiaban el directorio, el puerto (base + N) y un prefijo de título escrito
    // a mano — y que ya habían empezado a divergir ("… copy", títulos distintos para lo mismo). Una
    // plantilla define el comando UNA vez y corre en cada worktree del repo del scope
    // (instancia × plantilla, ver Desktops.ServiceExpansion). Las tres propiedades son opcionales y
    // se omiten del JSON en su valor por defecto: un archivo viejo carga sin cambios, como servicios
    // comunes, y uno nuevo no se ensucia con "false" en cada entrada.

    /// <summary>
    /// ¿Es una PLANTILLA que corre en cada worktree? Con true, <see cref="WorkDir"/> es RELATIVO a la
    /// raíz de cada worktree ("" = la raíz misma) y <see cref="Port"/> es el puerto BASE: la instancia
    /// N escucha en base + N (salvo excepción en <see cref="PortOverrides"/>). La raíz del repo NO
    /// vive acá: es del SCOPE (<see cref="ProjectData.RepoRoots"/>), porque todas sus plantillas
    /// corren sobre el mismo repo y repetirla en cada una sería volver a las copias que divergen.
    /// </summary>
    [JsonPropertyName("perWorktree")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PerWorktree { get; set; }

    /// <summary>
    /// Excepciones de puerto por instancia: key = N ("0", "2"…), value = puerto. Existe por un caso
    /// real: el NPM del integrador (wt0) quedó en 5178 mientras wt1..3 usan 5181..5183 — forzarlo a
    /// base + 0 rompería un puerto que ya está anotado en configs y bookmarks. Null = ninguna.
    /// Keys string y no int porque un diccionario de JSON siempre tiene keys string, y así lo que se
    /// lee en el archivo es literalmente lo que hay.
    /// </summary>
    [JsonPropertyName("portOverrides")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? PortOverrides { get; set; }

    /// <summary>
    /// Nombre FIJO de la pestaña de terminal, sólo en memoria. Lo pone la expansión en cada instancia
    /// concreta ("Synxs Suite · wt2 · HTTPS server"): el título del servicio solo no alcanza para
    /// distinguir cuatro pestañas del mismo comando. Null = se usa <see cref="Title"/>.
    /// </summary>
    [JsonIgnore] public string? TabTitle { get; set; }

    /// <summary>
    /// Instancia concreta de una plantilla cuyo scope NO tiene raíz de repo: su directorio relativo
    /// no se puede resolver contra nada. Sólo en memoria; el launcher lo traduce a un motivo propio en
    /// vez de un "el directorio no existe" que mandaría a buscar una carpeta que nunca hubo.
    /// </summary>
    [JsonIgnore] public bool MissingRepoRoot { get; set; }

    /// <summary>
    /// Copia TODOS los campos persistidos desde <paramref name="v"/>. Existe para que agregar un campo
    /// no obligue a recordar los cinco lugares que copiaban a mano (alta, edición, mover, copiar,
    /// duplicar scope): el día que se sumó la plantilla, ése era exactamente el olvido esperable.
    /// </summary>
    public void CopyFrom(ServiceEntry v)
    {
        Title = v.Title.Trim();
        Command = v.Command.Trim();
        WorkDir = v.WorkDir.Trim();
        Port = v.Port;
        Url = v.Url.Trim();
        AutoStart = v.AutoStart;
        CloseOnExit = v.CloseOnExit;
        RunElevated = v.RunElevated;
        PerWorktree = v.PerWorktree;
        PortOverrides = v.PortOverrides is { Count: > 0 } o ? new Dictionary<string, int>(o) : null;
    }

    /// <summary>Copia independiente de los campos persistidos (los de memoria no viajan).</summary>
    public ServiceEntry Clone()
    {
        var c = new ServiceEntry();
        c.CopyFrom(this);
        return c;
    }
}

/// <summary>
/// El catálogo persistente de espacios — mismo shape que el desk_project_data.json del legacy:
///   history       — todos los espacios conocidos (para autocompletar el setter)
///   notes         — pizarra de texto por espacio (o por contexto, con key "Espacio/Contexto")
///   paths         — paths/URLs por espacio (idem: la key puede ser compuesta)
///   shared_notes  — pizarra GLOBAL (desks sin espacio)
///   shared_paths  — pool de paths GLOBAL (desks sin espacio)
///   folder_notes  — pizarra ligada a una CARPETA del disco (independiente de desk/espacio)
///   modules       — sub-scopes por espacio (key = nombre del espacio)
///
/// OJO: este catálogo NO es lo mismo que "qué espacio está en qué desk HOY" — eso es la sesión
/// (efímera, en memoria, en <see cref="Desktops.ProjectStore"/>). Acá vive sólo el catálogo durable.
/// </summary>
public sealed class ProjectData
{
    [JsonPropertyName("history")]      public List<string> History { get; set; } = new();
    [JsonPropertyName("notes")]        public Dictionary<string, string> Notes { get; set; } = new();
    [JsonPropertyName("paths")]        public Dictionary<string, List<PathEntry>> Paths { get; set; } = new();
    [JsonPropertyName("shared_notes")] public string SharedNotes { get; set; } = "";
    [JsonPropertyName("shared_paths")] public List<PathEntry> SharedPaths { get; set; } = new();

    // Notas ligadas a una carpeta del disco. La key es el NOMBRE de la carpeta (hoja) en minúsculas,
    // NO el path completo: así mover/renombrar el path base (Desktop → D:\) no pierde las notas.
    // Ver ProjectStore.FolderKey para el criterio y el porqué de la decisión.
    [JsonPropertyName("folder_notes")] public Dictionary<string, string> FolderNotes { get; set; } = new();

    // Contextos (sub-scopes) por espacio. Key = nombre del espacio tal cual está en History.
    // Sus variables/notas NO viven acá: viven en Paths/Notes bajo la key compuesta "Espacio/Contexto".
    // Acá vive sólo el CATÁLOGO del contexto (su nombre y su color de identificación).
    [JsonPropertyName("modules")] public Dictionary<string, List<ModuleEntry>> Modules { get; set; } = new();

    /// <summary>
    /// Predeterminado POR SCOPE: key = scope ("Espacio" o "Espacio/Contexto"), value = el PATH de la
    /// variable elegida. El path puede apuntar a una entrada del PROPIO scope o a una HEREDADA del
    /// espacio padre / de la global — de eso se trata: cada scope ELIGE del pool que ve, sin
    /// duplicar la variable. Así "Geocontrol/App Mobile" y "Geocontrol/Plataforma" pueden tener
    /// predeterminados distintos apuntando a dos entradas del MISMO pool de "Geocontrol".
    ///
    /// Se guarda el path y no el índice porque el índice se corre al borrar/reordenar entradas.
    /// </summary>
    [JsonPropertyName("defaults")] public Dictionary<string, string> Defaults { get; set; } = new();

    /// <summary>Predeterminado del scope GLOBAL (desks sin espacio). Aparte porque no tiene key de scope.</summary>
    [JsonPropertyName("shared_default")] public string SharedDefault { get; set; } = "";

    /// <summary>
    /// Servicios por scope: key = "Espacio" o "Espacio/Contexto", igual que <see cref="Paths"/>.
    ///
    /// POR QUÉ VIVEN ACÁ Y NO EN UN services.json APARTE — no es comodidad, es la única forma de no
    /// romper la disciplina del repo: <c>ProjectStore.MoveScope</c> mueve una key de scope en TODOS
    /// los diccionarios de un saque. Estando acá, renombrar/mover/promover/degradar un espacio arrastra
    /// los servicios con UNA línea. En un archivo aparte habría que re-implementar ese barrido, y media
    /// migración deja servicios huérfanos colgando de un scope que ya no existe: invisibles desde la UI
    /// e imposibles de borrar.
    /// </summary>
    [JsonPropertyName("services")] public Dictionary<string, List<ServiceEntry>> Services { get; set; } = new();

    /// <summary>
    /// Servicios del scope GLOBAL (desks sin espacio). Aparte de <see cref="Services"/> por el mismo
    /// motivo que <see cref="SharedPaths"/>: la global no tiene key de scope. Acá aterrizan las
    /// entradas migradas del viejo ports.json (puerto sin comando).
    /// </summary>
    [JsonPropertyName("shared_services")] public List<ServiceEntry> SharedServices { get; set; } = new();

    /// <summary>
    /// Raíz del repo POR SCOPE (key = "Espacio" o "Espacio/Contexto"; "" = la global): el checkout
    /// integrador, wt0. Es contra la que corren las plantillas por worktree del scope
    /// (<see cref="ServiceEntry.PerWorktree"/>) y donde se pregunta `git worktree list`.
    ///
    /// Vive acá y no en cada plantilla por la misma disciplina que <see cref="Services"/>: es dato
    /// keyed por scope, así que <c>ProjectStore.MoveScope</c> y compañía la arrastran con el resto. En
    /// otro lado, renombrar un contexto dejaría sus plantillas sin repo, en silencio.
    /// </summary>
    [JsonPropertyName("repo_roots")] public Dictionary<string, string> RepoRoots { get; set; } = new();

    /// <summary>
    /// La migración de servicios duplicados por worktree a plantillas ya corrió (ver
    /// <c>ProjectStore.MigrateWorktreeTemplates</c>). Se marca aunque no haya encontrado nada: sin la
    /// marca, un juego de copias armado a mano mañana se fusionaría solo al reiniciar, que es una
    /// sorpresa — la migración existe para el catálogo de HOY, no para vigilar el de mañana.
    /// </summary>
    [JsonPropertyName("worktree_templates_migrated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WorktreeTemplatesMigrated { get; set; }
}
