using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AmpzDesktopBooster.Apps;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Interop;
using AmpzDesktopBooster.Persistence;
using AmpzDesktopBooster.Services;
using AmpzDesktopBooster.Services.Localization;

namespace AmpzDesktopBooster;

/// <summary>
/// Servicios del espacio/contexto — la Win+Shift+Numpad* (antes Win+Numpad+). Qué hay que levantar para laburar acá, y
/// qué está levantado AHORA.
///
/// Sucede al viejo popup de Puertos, que modelaba el PUERTO (la consecuencia) en vez del SERVICIO, y
/// que sabía decirte si algo corría pero no hacerlo correr. Hoy:
///   Enter        → acción primaria: LANZAR (o abrir en el browser si la entrada no tiene comando)
///   Ctrl+Shift+Enter → la misma acción primaria, pero con la terminal ELEVADA sólo esta vez
///   Shift+Enter  → abrir http://localhost:PUERTO en el browser
///   Ctrl+Enter   → LEVANTAR TODO lo que falta (los que declaran puerto y no están escuchando)
///   Ctrl+N       → alta   ·   F2 → editar los cuatro campos   ·   Supr → borrar
///   Ctrl+C       → copiar la URL con localhost   ·   Ctrl+Shift+C → con la IP de red
///   Ctrl+Q       → QR de la URL-de-red (escaneás con el celu y entrás)
///   Ctrl+P       → ver/ocultar los servicios de OTROS espacios y contextos (mismo toggle que Variables)
/// Todos están IMPRESOS en su botón (keycap) y responden desde cualquier foco de la ventana — ver
/// <see cref="OnWindowKeyDown"/>. Antes vivían sólo en la línea de hints del pie: existían pero no
/// se veían, que para una app que se maneja sin mouse es casi lo mismo que no existir.
///
/// HERENCIA: igual que Variables — contexto → espacio → global. Las heredadas se ven atenuadas y SE
/// PUEDEN LANZAR (heredar un servicio es justamente poder levantarlo desde el contexto), pero no se
/// editan ni se borran desde acá: se tocan parándote en el scope donde viven, para que no puedas
/// romperle el servicio a otro contexto sin darte cuenta.
///
/// ⚠ EXCEPCIÓN — parado en la GLOBAL se edita y se borra TODO, también las filas de otros espacios
/// y contextos. La regla de arriba protege "lo tuyo" de un cambio hecho desde el scope de al lado;
/// la global no tiene un scope propio que proteger ni nadie de quien hereda: es la vista de
/// administración del catálogo ("desde global puedo editar cualquier cosa"). La edición escribe en
/// la pool DUEÑA de la fila (<see cref="Row.Pool"/>), así que la entrada no cambia de scope: editar
/// no es mover. Ver <see cref="IsGlobalPrimary"/>.
///
/// COLUMNAS Y BÚSQUEDA: el mismo rediseño que Variables. Cada fila dice su Espacio ("GLOBAL" o el
/// nombre) y su Contexto (con su color), así que los viejos rótulos "Heredados de X" se fueron: la
/// columna ya dice de quién es cada fila. Queda UN solo divisor, el de "otros espacios", que aparece
/// con el toggle Ctrl+P o SOLO al tipear un filtro. Parado en la GLOBAL el toggle ya arranca ON (desde
/// ahí "¿dónde tenía el comando del worker?" no tiene un scope propio donde buscar). Las filas de otros espacios son de
/// solo-lectura con la MISMA regla que las heredadas: se lanzan/visitan/copian, no se editan —
/// salvo parado en la GLOBAL, donde son tan operables como las propias (ver la excepción de arriba).
///
/// ELEVACIÓN: por defecto todo se lanza SIN elevar, aunque la app corra elevada. Hay dos formas de
/// pedir lo contrario y conviven: el flag persistido del comando (<c>ServiceEntry.RunElevated</c>, 🛡
/// en su columna — vale en toda lanzada, "levantar todo" incluido) y Ctrl+Shift+Enter, que eleva UNA
/// lanzada de cualquier fila lanzable —también heredadas y de otros espacios— sin tocar el flag.
///
/// URLs: una entrada puede declarar además una URL (<c>ServiceEntry.Url</c>) que se abre cuando el
/// servicio se lanza y en "levantar todo". Con comando vacío la entrada es SÓLO eso —un enlace que
/// entra en el arranque grupal—, que es el caso de "abrime /platform cuando levante el front". La
/// espera al puerto la maneja <see cref="ServiceUrlOpener"/>, no esta ventana: el re-press del atajo
/// la CIERRA, y una espera colgada de acá moriría con ella.
///
/// POR QUÉ EL ESTADO ES EL PUERTO Y NO EL PID (limitación asumida, no la re-pelees): guardar el PID
/// que lanzamos sería exacto en teoría e inútil acá — se lanza vía wt.exe, que delega en el proceso
/// MONARCA de Windows Terminal, así que el PID que devuelve Process.Start NO es el del dev server; y
/// además moriría al reiniciar la app. El puerto es barato, sobrevive a que cierres la app, y es
/// AMBIGUO a propósito: te dice "hay algo escuchando en ese puerto", no "es el tuyo". Con un puerto
/// por servicio alcanza; el caso que no desambigua (Expo/Metro clava 8081) se resuelve fijando el
/// puerto en el comando.
/// </summary>
public partial class ServicesWindow : Window
{
    /// <summary>De qué pool viene la fila: define si se puede editar y cómo se pinta.</summary>
    /// <remarks>
    /// Own = operable (editás/borrás). Parent, Global y Other = SOLO-LECTURA (lanzás/visitás/copiás,
    /// no editás): Parent y Global son la herencia; Other es OTRO espacio/contexto traído por el
    /// toggle Ctrl+P o por la ampliación automática desde la global. Separator = divisor, no seleccionable.
    /// El scope dice DE DÓNDE viene la fila; si se puede editar lo dice <see cref="Row.Editable"/>,
    /// que no es lo mismo: parado en la global, las Other también se editan.
    /// </remarks>
    private enum RowScope { Own, Parent, Global, Other, Separator }

    /// <summary>Fila visible. Observable: el timer de estado actualiza el puntito en el lugar.</summary>
    private sealed class Row : INotifyPropertyChanged
    {
        public required RowScope Scope { get; init; }
        /// <summary>
        /// Índice a la entry real en SU pool (-1 en separadores). En una instancia de plantilla es el
        /// índice de la PLANTILLA: editar o borrar la fila de wt2 es editar o borrar la plantilla.
        /// </summary>
        public required int PoolIndex { get; init; }
        /// <summary>
        /// El servicio CONCRETO que se lanza y al que se le mira el puerto (ver
        /// <see cref="ServiceInstance.Service"/>): la entry viva para uno común, la instancia ya
        /// resuelta (directorio, puerto, pestaña) para una plantilla. Null en separadores.
        /// </summary>
        public ServiceEntry? Service { get; init; }
        /// <summary>N del worktree si la fila es una instancia de plantilla, -1 si es un servicio común.</summary>
        public int Worktree { get; init; } = -1;
        public bool IsTemplate => Worktree >= 0;
        /// <summary>
        /// La pool dueña de la fila (null en separadores). Viaja EN la fila y no se deduce del scope:
        /// con "otros espacios" hay N pools de scope Other, y el scope solo ya no dice cuál es.
        /// </summary>
        public required ServicePool? Pool { get; init; }
        /// <summary>
        /// Se puede editar y borrar desde ESTA ventana. Las propias siempre; las de otros espacios
        /// sólo parado en la global. Se resuelve al armar la fila (no se deduce del scope) porque
        /// depende de dónde está parada la ventana, que la fila no conoce.
        /// </summary>
        public required bool Editable { get; init; }
        /// <summary>Columna Espacio: "GLOBAL" (localizado) o el espacio dueño — ver <see cref="ProjectPathsWindow.ResolveScopeColumns"/>.</summary>
        public required string Project { get; init; }
        /// <summary>Columna Contexto: el contexto dueño, o "" si la fila es del espacio pelado o global.</summary>
        public required string Module { get; init; }
        /// <summary>Color del contexto (nunca null: bindear null a Foreground rompe el binding).</summary>
        public required System.Windows.Media.Brush ModuleBrush { get; init; }
        public required string Title { get; init; }
        public required string Command { get; init; }
        public required string WorkDir { get; init; }
        public required int Port { get; init; }
        /// <summary>URL que abre esta entrada al lanzarse, o "" si no abre ninguna.</summary>
        public required string Url { get; init; }
        public required bool IsBroken { get; init; }
        /// <summary>Su puerto lo declara además OTRA entrada del catálogo (choque preexistente).</summary>
        public required bool IsPortDuplicated { get; init; }
        /// <summary>Entra en "levantar todo". Se pinta en la fila para que se lea sin abrir el editor.</summary>
        public required bool AutoStarts { get; init; }
        /// <summary>
        /// Su terminal nace ELEVADA en toda lanzada (flag persistido). Ya viene filtrado por "tiene
        /// comando": sin comando no hay terminal, y pintar el escudo en una fila de sólo URL mentiría.
        /// </summary>
        public required bool RunsElevated { get; init; }

        private bool _isListening;
        public bool IsListening
        {
            get => _isListening;
            set
            {
                if (_isListening == value) return;
                _isListening = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsListening)));
            }
        }

        public bool IsSeparator => Scope == RowScope.Separator;
        public bool IsOwn => Scope == RowScope.Own;
        /// <summary>
        /// Fila de SOLO-LECTURA (se pinta atenuada): heredada (espacio padre, global) o de otro
        /// espacio — salvo las de otro espacio vistas desde la global, que son editables y por eso
        /// NO se atenúan: el gris significa "acá no se toca", y ahí sería mentira.
        /// </summary>
        public bool IsReadOnlyRef => !IsSeparator && !Editable;

        /// <summary>Declara puerto → es un SERVIDOR y tiene estado que mostrar. Ver ServiceEntry.</summary>
        public bool HasPort => Port > 0;
        public bool HasCommand => Command.Trim() != "";

        public bool HasUrl => Url.Trim() != "";

        public string PortText => Port > 0 ? Port.ToString() : "";

        /// <summary>
        /// La URL que abre el botón Visitar / Shift+Enter. La CARGADA gana sobre la derivada del
        /// puerto: si el usuario se tomó el trabajo de escribir "localhost:6080/platform" es porque
        /// la raíz del server no es el lugar al que quiere ir, y mandarlo igual a "/" sería ignorar
        /// el único dato que agregó a mano.
        /// </summary>
        public string VisitUrl =>
            HasUrl ? ServiceUrlOpener.Resolve(Url, Port)
          : Port > 0 ? $"http://localhost:{Port}"
          : "";

        /// <summary>
        /// ⚠ delante cuando el directorio ya no existe (la señal más importante de la fila). El ⏩ de
        /// "levantar todo" vivía acá y se mudó a su propia columna (<see cref="AutoIcon"/>).
        ///
        /// 🌐 atrás cuando la entrada abre una URL al lanzarse — se ve en la fila y no sólo en su
        /// columna porque una URL larga se corta, y lo que importa de un vistazo no es CUÁL es sino
        /// que ESTA fila además te va a abrir el browser.
        ///
        /// ⛔ atrás cuando el puerto está duplicado en el catálogo. Va acá y no en un cartel aparte
        /// porque el choque es INVISIBLE por naturaleza: la otra entrada vive en un scope que no
        /// estás mirando, y el 🟢 se pone verde igual (mira el puerto, no el proceso) — o sea que sin
        /// esta marca el estado te MIENTE con cara de éxito. El registro impide los nuevos; esta
        /// marca es para los que ya estaban guardados cuando la regla llegó.
        /// </summary>
        public string Display
        {
            get
            {
                // El ⏩ de auto-start ya NO va acá: tiene su propia columna (ver AutoIcon).
                // El wtN va DELANTE del título: es lo que distingue cuatro filas del mismo comando, y
                // leído primero agrupa la lista de un vistazo (ya viene ordenada por instancia).
                string t = IsTemplate ? $"wt{Worktree} · {Title}" : Title;
                if (HasUrl) t += " 🌐";
                if (IsPortDuplicated) t += " ⛔";
                return IsBroken ? "⚠ " + t : t;
            }
        }

        /// <summary>Celda de la columna Auto: ⏩ si entra en "Levantar todo", vacía si no.</summary>
        public string AutoIcon => AutoStarts ? "⏩" : "";

        /// <summary>Celda de la columna Admin: 🛡 si el comando se lanza elevado, vacía si no.</summary>
        public string ElevatedIcon => RunsElevated ? "🛡" : "";

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ServicePool _pool;          // scope primario: el único EDITABLE desde acá
    private readonly ServicePool? _parentPool;   // el espacio, si estás parado en un contexto
    private readonly ServicePool? _globalPool;
    private readonly IReadOnlyList<ServicePool> _otherPools; // los demás espacios/contextos (Ctrl+P); read-only salvo desde la global

    /// <summary>
    /// La pool primaria ES la global (<c>_globalPool</c> null — misma convención que
    /// <see cref="LaunchMissing"/> y que el arranque de <see cref="_showAllProjects"/>). Es lo que
    /// levanta el solo-lectura de las filas de otros espacios: ver la excepción en el doc de la clase.
    /// </summary>
    private bool IsGlobalPrimary => _globalPool is null;
    private readonly ProjectStore? _store;                   // color del contexto + scope a elegir en el alta
    /// <summary>
    /// Toggle "otros espacios". OFF por default en un espacio/contexto (arrancás en TU scope y te abrís
    /// al resto a pedido); ON de entrada parado en la GLOBAL — ver el constructor.
    /// </summary>
    private bool _showAllProjects;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly DispatcherTimer _statusTimer;
    private string? _networkIp;

    /// <summary>
    /// Registro de puertos de TODO el catálogo (no sólo de las tres pools visibles acá): es lo que
    /// hace que el alta pueda avisar de un choque contra un scope que ni siquiera está en pantalla.
    /// </summary>
    private readonly PortRegistry? _ports;

    /// <summary>
    /// Servicios SIN puerto que este arranque grupal ya disparó (key = comando + directorio). Existe
    /// sólo para que el re-press no te apile workers duplicados — ver <see cref="LaunchMissing"/>.
    ///
    /// El dueño del set es el ROUTER, no la ventana: desde que el re-press LANZA Y CIERRA, machacar
    /// el atajo abre una ventana NUEVA en cada pulsación, y un set por-ventana no recordaría nada —
    /// justo el escenario para el que existe la marca. El router lo limpia cuando cerrás vos (o
    /// cuando cambiás de desk), que es cuando "quiero relevantar" vuelve a ser lo esperable.
    /// </summary>
    private readonly HashSet<string> _groupLaunchedPortless;

    public ServicesWindow(ServicePool pool, string deskName, ServicePool? parentPool = null,
                          ServicePool? globalPool = null, PortRegistry? ports = null,
                          HashSet<string>? groupLaunchedPortless = null,
                          IReadOnlyList<ServicePool>? otherPools = null, ProjectStore? store = null)
    {
        InitializeComponent();
        _pool = pool;
        _parentPool = parentPool;
        _globalPool = globalPool;
        _otherPools = otherPools ?? Array.Empty<ServicePool>();
        _store = store;
        _ports = ports;
        _groupLaunchedPortless = groupLaunchedPortless ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Icon = AppIcon.TryLoadForWindow();

        // 94% x 80% del área de trabajo. Antes era 1020 fijo, y con eso el comando —que es lo que más
        // se necesita leer de un vistazo, porque ahí están los parámetros— entraba en 230px y se
        // cortaba SIEMPRE. Del 90% (como Notas) pasó a 94% cuando la columna Contexto se ensanchó:
        // ese margen extra es lo que la paga sin achicar tanto el resto. Va antes de RefreshList
        // para que el reparto de columnas se calcule sobre el ancho definitivo.
        this.SizeToWorkArea(widthRatio: 0.94);
        LayoutColumns();

        _networkIp = LocalIp.Get();
        HeaderText.Text = $"{pool.Label} — {Loc.T("Services.HeaderSuffix")}";
        SubHeaderText.Text = _networkIp is null
            ? $"{deskName}    ·    {Loc.T("Services.NoNetwork")}"
            : $"{deskName}    ·    {string.Format(Loc.T("Services.NetworkIp"), _networkIp)}";

        // Parado en la GLOBAL arrancás con "otros espacios" ya ON: ahí no hay un scope propio que
        // proteger del ruido, y lo que venís a buscar ("¿dónde tenía el comando del worker?") casi
        // siempre vive en algún espacio. _globalPool null = la pool primaria ES la global (misma
        // convención que LaunchMissing). En un espacio/contexto sigue OFF: arrancás en lo tuyo.
        _showAllProjects = _globalPool is null && _otherPools.Count > 0;

        // Sin otros espacios con servicios no hay nada que togglear → ocultamos el botón (como Variables).
        AllProjectsBtn.Visibility = _otherPools.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllProjectsBtn();

        // La cola del hint depende de dónde estás parado: en un espacio/contexto explica las filas
        // grises (se lanzan, no se editan); en la global no hay grises —todo se edita— y repetir esa
        // frase ahí describiría una restricción que no existe.
        HintsText.Text = Loc.T("Services.Hints") + " · "
                       + Loc.T(IsGlobalPrimary ? "Services.HintsGlobal" : "Services.HintsScoped")
                       + " · " + Loc.T("Services.HintsWorktree");

        // Abrir la ventana es el momento de ver el worktree que creaste recién: se olvida lo que la
        // detección tenía cacheado y cada raíz se vuelve a preguntar a git (una vez, en el primer
        // armado de la lista). Ver WorktreeCatalog.
        WorktreeCatalog.Invalidate();

        ServiceList.ItemsSource = _rows;
        RefreshList();

        FilterBox.TextChanged += (_, _) => RefreshList();
        PreviewKeyDown += OnWindowKeyDown;
        ServiceList.MouseDoubleClick += (_, _) => PrimaryAction();

        LaunchBtn.Click += (_, _) => PrimaryAction();
        LaunchElevatedBtn.Click += (_, _) => PrimaryAction(forceElevated: true);
        VisitBtn.Click += (_, _) => OpenInBrowser();
        LaunchAllBtn.Click += (_, _) => LaunchMissingWithFeedback();
        LaunchWorktreeBtn.Click += (_, _) => LaunchSelectedWorktree();
        AddBtn.Click += (_, _) => AddNew();
        EditBtn.Click += (_, _) => EditSelected();
        DeleteBtn.Click += (_, _) => DeleteSelected();
        KillBtn.Click += (_, _) => KillSelected();
        CopyLocalBtn.Click += (_, _) => CopyLocalhost();
        CopyNetBtn.Click += (_, _) => CopyNetwork();
        QrBtn.Click += (_, _) => ShowQr();
        AllProjectsBtn.Click += (_, _) => ToggleAllProjects();
        CloseBtn.Click += (_, _) => Close();

        // Estado vivo: cada 2.5s recomputamos qué puertos escuchan y actualizamos los puntitos.
        // GetActiveTcpListeners es barato y no toca red → corre en el UI thread sin drama. NO
        // rebuildeamos la lista (pisaría selección y filtro): sólo tocamos IsListening de cada fila.
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();

        Closed += (_, _) => _statusTimer.Stop();
        Loaded += (_, _) => FilterBox.Focus();
    }

    /// <summary>
    /// Reparte el ancho disponible entre Título, Comando y Directorio. Existe porque un
    /// <c>GridViewColumn</c> con <c>Width</c> fijo NO crece con la ventana y GridView no tiene
    /// star-sizing: sin esto, agrandar la ventana sólo agregaba un hueco a la derecha y el comando
    /// se seguía cortando exactamente igual que antes.
    ///
    /// Estado, Auto, Admin y Puerto quedan FIJOS a propósito: son un puntito, dos íconos y cuatro dígitos: darles
    /// ancho proporcional sería regalarle a un círculo el espacio que necesita un comando. Espacio
    /// (120) y Contexto también fijas. CONTEXTO va en 240 —el doble, igual que en Variables— por
    /// pedido del usuario: es la columna que se lee para no errarle de contexto (la razón de ser de
    /// los contextos con color), y en 120 se cortaba.
    ///
    /// El DIRECTORIO antes se llevaba la tajada más grande (un path absoluto de Windows con repos
    /// anidados es más largo que un comando típico). Se la achicó a propósito cuando Contexto se
    /// ensanchó: el usuario la marcó como la MENOS importante de la fila — el directorio se escribe
    /// una vez en el editor y casi nunca se relee acá, mientras que el comando y el contexto sí.
    ///
    /// El TÍTULO es el que mejor tolera quedarse corto: lo escribiste vos y lo reconocés por el
    /// principio, mientras que en un comando y en un path lo que se necesita leer está al FINAL.
    /// </summary>
    private void LayoutColumns()
    {
        const double fixedCols = 60 + 50 + 50 + 80 + 120 + 240;   // Estado + Auto + Admin + Puerto + Espacio + Contexto (ver los Width del XAML)
        const double chrome = 34 + 4 + 24;  // borde+padding de la ventana, padding del panel, scrollbar

        double free = Width - fixedCols - chrome;
        if (free <= 0) return; // pantalla absurdamente chica: dejamos los anchos de arranque del XAML

        TitleCol.Width   = free * 0.23;
        CommandCol.Width = free * 0.31;
        WorkDirCol.Width = free * 0.26;
        // La URL se lleva la tajada más chica de las cuatro y no por descuido: es la ÚNICA que se
        // lee de izquierda a derecha y cuya parte identificatoria está al principio (el host y el
        // path), así que es la que menos sufre quedarse corta. Un comando y un path, al revés,
        // esconden al FINAL lo que se necesita ver.
        UrlCol.Width     = free * 0.20;
    }

    // ── Lista ───────────────────────────────────────────────────────────────────

    /// <summary>Alterna la vista "otros espacios" y repinta. Lo disparan el botón y Ctrl+P.</summary>
    private void ToggleAllProjects()
    {
        if (_otherPools.Count == 0) return; // nada que mostrar
        _showAllProjects = !_showAllProjects;
        UpdateAllProjectsBtn();
        RefreshList();
    }

    private void UpdateAllProjectsBtn() =>
        AllProjectsBtn.Content = Loc.T(_showAllProjects ? "Paths.BtnAllProjectsOn" : "Paths.BtnAllProjectsOff");

    private void RefreshList()
    {
        string filter = FilterBox.Text.Trim();
        var listening = TcpPortInfo.ListeningPorts();
        // Se recalcula en cada rebuild y no una vez al abrir: si arreglás un duplicado desde acá, el
        // ⛔ tiene que irse de las DOS filas — también de la que no tocaste.
        var duplicated = _ports?.Duplicates() ?? new HashSet<int>();

        _rows.Clear();
        // El orden de las secciones ES el orden de cercanía (contexto → espacio → global), igual que
        // en Variables: lo primero que ves es lo tuyo. Ya NO llevan rótulo "Heredados de X": la
        // columna Espacio (y Contexto) dice de quién es cada fila, sin gastar una línea en eso.
        AddSection(_pool, RowScope.Own, filter, listening, duplicated);
        AddSection(_parentPool, RowScope.Parent, filter, listening, duplicated);
        AddSection(_globalPool, RowScope.Global, filter, listening, duplicated);

        // Toggle "otros espacios" (Ctrl+P/botón) o AMPLIACIÓN AUTOMÁTICA con filtro escrito, en
        // CUALQUIER scope — la misma regla que Variables. Antes sólo se ampliaba parado en la global
        // ("en un espacio el filtro es para acotar lo tuyo"), y el uso real lo desmintió: desde un
        // contexto también se busca "¿dónde estaba ese comando?", y tener que acordarse del Ctrl+P
        // era el mismo corto circuito. No ensucia lo tuyo: los ajenos van DEBAJO del divisor, y
        // lo propio + heredado sigue arriba, primero. UN solo divisor para ambos modos, y se saca si
        // abajo no matcheó nada.
        bool autoWiden = !_showAllProjects && filter != "" && _otherPools.Count > 0;
        if (_showAllProjects || autoWiden)
        {
            int headerAt = _rows.Count;
            _rows.Add(SeparatorRow(Loc.T("Paths.SepAutoWiden")));

            foreach (var other in _otherPools)
                AddSection(other, RowScope.Other, filter, listening, duplicated);

            // Nada matcheó afuera → sacamos el divisor: colgando sin filas debajo se lee como "hay
            // algo más abajo". Lo de arriba (propio + heredado + global) queda intacto.
            if (_rows.Count == headerAt + 1)
                _rows.RemoveAt(headerAt);
        }

        SelectFirstSelectable();
    }

    /// <summary>Agrega las filas de una pool que matchean el filtro, ordenadas por título.</summary>
    private void AddSection(ServicePool? pool, RowScope scope, string filter,
                            HashSet<int> listening, HashSet<int> duplicated)
    {
        if (pool is null) return;

        // Espacio/Contexto de ESTA pool: constante para todas sus filas, se resuelve una sola vez y
        // con el MISMO criterio que Variables (parte la key CRUDA, no el Label "pretty").
        ProjectPathsWindow.ResolveScopeColumns(pool.Key, scope == RowScope.Global, _store,
                                               out string project, out string module, out var moduleBrush);

        // Se recorren las entradas EXPANDIDAS: una plantilla da una fila por worktree. Orden: los
        // servicios comunes primero y después cada instancia junta (wt0, wt1…), por título adentro
        // — así "lo de wt2" se lee como un bloque, que es como se piensa al trabajar en un worktree.
        var matches = pool.Expanded
            .Where(inst => Matches(inst.Service, filter, project, module, inst.Worktree))
            .OrderBy(inst => inst.Worktree)
            .ThenBy(inst => inst.Service.Title, StringComparer.CurrentCultureIgnoreCase);

        foreach (var inst in matches)
        {
            var e = inst.Service;
            _rows.Add(new Row
            {
                Scope = scope,
                PoolIndex = inst.SourceIndex,
                Service = e,
                Worktree = inst.Worktree,
                Pool = pool,
                Editable = scope == RowScope.Own || (scope == RowScope.Other && IsGlobalPrimary),
                Title = e.Title,
                Command = e.Command,
                WorkDir = e.WorkDir,
                Port = e.Port,
                Url = e.Url,
                IsBroken = IsBrokenDir(e),
                IsPortDuplicated = e.Port > 0 && duplicated.Contains(e.Port),
                AutoStarts = ServiceLauncher.IsGroupLaunchable(e),
                RunsElevated = e.RunElevated && e.Command.Trim() != "",
                IsListening = e.Port > 0 && listening.Contains(e.Port),
                Project = project,
                Module = module,
                ModuleBrush = moduleBrush,
            });
        }
    }

    /// <summary>
    /// El filtro matchea cualquiera de los campos de la entrada (título, comando, directorio, URL,
    /// puerto) O el Espacio/Contexto dueño de la fila — igual que Variables: con la búsqueda en otros
    /// espacios, "geo" tiene que traer TODO lo de Geocontrol aunque ningún comando lo diga. Son los
    /// mismos textos que muestran las columnas, así que lo que matchea se ve. Palabra por palabra
    /// (<see cref="SearchQuery"/>): cada una en alguno de esos campos.
    /// </summary>
    private static bool Matches(ServiceEntry e, string filter, string project, string module, int worktree) =>
        filter == ""
        || SearchQuery.Matches(filter, e.Title, e.Command, e.WorkDir, e.Url, e.Port.ToString(), project, module,
                               worktree >= 0 ? $"wt{worktree}" : "");

    /// <summary>Fila-rótulo (divisor de "otros espacios"). No es operable (ver estilo en el XAML).</summary>
    private static Row SeparatorRow(string text) => new()
    {
        Scope = RowScope.Separator, PoolIndex = -1, Pool = null, Editable = false, Title = text,
        Command = "", WorkDir = "", Port = 0, Url = "", IsBroken = false, AutoStarts = false,
        RunsElevated = false, IsPortDuplicated = false, Project = "", Module = "",
        ModuleBrush = System.Windows.Media.Brushes.Transparent,
    };

    /// <summary>
    /// El directorio configurado ya no existe. Sólo aplica a entradas CON comando: una de sólo
    /// monitoreo (migrada del viejo ports.json) no tiene directorio y no está rota por eso.
    /// Público porque la pestaña Comandos de la config pinta el mismo ⚠: el criterio de "roto" vive
    /// acá y no duplicado, o las dos superficies terminarían discrepando sobre la misma fila
    /// (mismo precedente que <see cref="ProjectPathsWindow.IsBrokenPath"/>).
    /// </summary>
    public static bool IsBrokenDir(ServiceEntry e)
    {
        if (e.Command.Trim() == "") return false;  // sólo monitoreo o sólo URL: no corre nada
        if (e.MissingRepoRoot) return true;        // plantilla sin raíz de repo: no hay dónde correr
        string dir = e.WorkDir.Trim();
        return dir == "" || !Directory.Exists(dir);
    }

    /// <summary>Sólo actualiza los puntitos en el lugar — NO rebuildea (no pisa selección/filtro).</summary>
    private void RefreshStatus()
    {
        var listening = TcpPortInfo.ListeningPorts();
        foreach (var row in _rows)
            row.IsListening = row.Port > 0 && listening.Contains(row.Port);
    }

    private void SelectFirstSelectable()
    {
        var first = _rows.FirstOrDefault(r => !r.IsSeparator);
        if (first is not null) ServiceList.SelectedItem = first;
    }

    private Row? Selected => ServiceList.SelectedItem as Row;

    /// <summary>
    /// TODAS las filas seleccionadas (el ListView es multi-selección: Ctrl/Shift+clic, Shift+flechas),
    /// en el orden de la LISTA y no en el que las fuiste clickeando. Lanzar y Matar actúan sobre esto;
    /// antes leían <see cref="Selected"/>, que devuelve UNA sola fila, y el resto de la selección se
    /// ignoraba en silencio — la lista te dejaba marcar diez y el botón actuaba sobre una.
    /// Editar/QR/Copiar siguen sobre <see cref="Selected"/>: son acciones de UNA fila por naturaleza.
    /// </summary>
    private List<Row> SelectedRows =>
        ServiceList.SelectedItems.OfType<Row>()
            .Where(r => !r.IsSeparator)
            .OrderBy(r => _rows.IndexOf(r))
            .ToList();

    /// <summary>La pool a la que pertenece una fila (para lanzar sobre la correcta, incluida la de otro espacio).</summary>
    private static ServicePool? PoolOf(Row row) => row.Pool;

    // ── Teclado ─────────────────────────────────────────────────────────────────

    private static bool Shift => (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
    private static bool Ctrl => (Keyboard.Modifiers & ModifierKeys.Control) != 0;

    /// <summary>
    /// Atajos de TODA la ventana (PreviewKeyDown del Window), no del filtro y la lista por separado
    /// como antes. El cambio es consecuencia directa de que ahora cada botón muestre su atajo: si el
    /// atajo dejara de responder al tabular a un botón, el keycap del botón MENTIRÍA — y un cartel
    /// que miente es peor que no tener cartel.
    ///
    /// El precio son dos contextos donde una tecla ya significa otra cosa, y hay que respetarlos:
    ///   · foco en el FILTRO → Supr borra TEXTO y Ctrl+C copia lo seleccionado del textbox. Robarle
    ///     esas dos teclas al campo de búsqueda haría que no se pueda ni editar el filtro.
    ///     ⚠ Pero la cesión se decide por lo que el filtro TIENE PARA HACER, no por dónde está el
    ///     foco (mismo fix que ProjectPathsWindow, donde se cazó): la ventana ABRE con el foco en el
    ///     filtro, así que con `IsKeyboardFocused` solo, el Ctrl+C del caso más común — entrar y
    ///     copiar la fila que YA viene seleccionada — se lo comía el TextBox sin nada seleccionado y
    ///     no pasaba NADA, obligando a clickear con el mouse. Hoy Ctrl+C es del filtro sólo si hay
    ///     TEXTO SELECCIONADO adentro, y Supr sólo si el filtro tiene texto.
    ///   · foco en un BOTÓN → Enter es "apretar ESTE botón". Si lo interceptáramos, tabular hasta
    ///     Borrar y hacer Enter lanzaría el servicio: lo contrario de lo que dice la pantalla.
    /// Ctrl+Enter, Ctrl+Shift+Enter y Ctrl+Shift+C sí valen en todos lados: son combos explícitos,
    /// no colisionan.
    ///
    /// ⚠ ORDEN de los casos de Enter: Ctrl+Shift+Enter va ARRIBA de Ctrl+Enter. El switch toma el
    /// primer caso que matchea y <c>when Ctrl</c> también es verdadero con Shift apretado — al revés,
    /// "lanzar elevado" dispararía "levantar todo".
    /// </summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        bool inFilter = FilterBox.IsKeyboardFocused;
        bool onButton = Keyboard.FocusedElement is System.Windows.Controls.Button;

        // Cesión POR TAREA, no por foco (ver el doc del método): el filtro sólo se queda la tecla si
        // de verdad tiene algo que hacer con ella. Si no, es de la fila.
        bool filterCopies = inFilter && FilterBox.SelectionLength > 0;
        bool filterDeletes = inFilter && FilterBox.Text.Length > 0;

        switch (e.Key)
        {
            case Key.Enter when Ctrl && Shift:      PrimaryAction(forceElevated: true); break;
            case Key.Enter when Ctrl:               LaunchMissingWithFeedback(); break;
            case Key.Enter when Shift && !onButton: OpenInBrowser();             break;
            case Key.Enter when !onButton:          PrimaryAction();             break;
            case Key.Escape:                        Close();                     break;
            case Key.F2:                            EditSelected();              break;
            case Key.N when Ctrl:                   AddNew();                    break;
            case Key.Q when Ctrl:                   ShowQr();                    break;
            case Key.C when Ctrl && Shift:          CopyNetwork();               break;
            case Key.C when Ctrl && !filterCopies:  CopyLocalhost();             break;
            case Key.Delete when !filterDeletes:    DeleteSelected();            break;
            case Key.K when Ctrl:                   KillSelected();              break;
            case Key.P when Ctrl:                   ToggleAllProjects();         break;
            case Key.I when Ctrl:                   LaunchSelectedWorktree();    break;

            case Key.Down when inFilter && _rows.Count > 0:
                SelectFirstSelectable();
                ServiceList.Focus();
                break;

            default: return;  // no es nuestra → que siga su curso normal
        }

        e.Handled = true;
    }

    // ── Acciones ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Acción primaria del servicio. NO depende del estado volátil (si está escuchando o no) sino de
    /// su DEFINICIÓN, que es estable: si sabe cómo levantarse, lo levanta; si no tiene comando —una
    /// entrada de sólo monitoreo— lo único que puede hacer es abrirte el browser. Que dependa de la
    /// definición y no del estado es lo que la hace predecible: la misma fila hace siempre lo mismo.
    ///
    /// <paramref name="forceElevated"/> (Ctrl+Shift+Enter / su botón) es el MISMO camino con la
    /// terminal elevada sólo por esta vez, tenga o no el flag la fila. No es una acción aparte a
    /// propósito: así vale sobre cualquier fila lanzable (propia, heredada, de otro espacio) y sobre
    /// la multi-selección sin duplicar una regla. En una fila SIN comando no hay terminal que elevar
    /// → hace lo de siempre (abrir el browser), que es mejor que un atajo mudo.
    /// </summary>
    private void PrimaryAction(bool forceElevated = false)
    {
        var rows = SelectedRows;
        if (rows.Count > 1) { LaunchRows(rows, forceElevated); return; }

        if (rows.FirstOrDefault() is not { } row) return;

        if (row.HasCommand)
        {
            LaunchRow(row, forceElevated);
            // La URL de la entrada sale junto con su comando, esperando al puerto igual que en el
            // arranque grupal: lanzar el front y abrirle la pantalla es UN gesto, no dos.
            if (row.HasUrl) ServiceUrlOpener.Open(row.Url, row.Port);
            return;
        }

        if (row.HasUrl || row.HasPort) OpenInBrowser();
    }

    private void LaunchRow(Row row, bool forceElevated = false)
    {
        if (row.Service is not { } service) return;

        // El flag persistido de la entry lo suma el launcher: acá sólo viaja el forzado. Se lanza el
        // servicio CONCRETO de la fila (en una plantilla, la instancia de ESE worktree).
        var result = ServiceLauncher.Launch(service, forceElevated);
        if (result == LaunchResult.Ok) return;

        MessageBox.Show(LaunchErrorText(result, row), Loc.T("Services.WindowTitle"),
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// Lanzar sobre una SELECCIÓN de varias filas. Misma semántica por fila que la acción primaria
    /// (comando → se lanza y su URL sale detrás; sin comando → se abre en el browser), pero todo de
    /// UNA: los comandos van por <see cref="ServiceLauncher.LaunchMany"/> —una ventana de terminal con
    /// una pestaña por servicio, no N ventanas (el porqué está ahí)— y las URLs por
    /// <see cref="ServiceUrlOpener.OpenAll"/>, que respeta el orden y espera a cada puerto.
    /// A diferencia del arranque grupal, acá lo que no pudo arrancar SE AVISA, todo junto en un
    /// solo mensaje: estas filas las elegiste vos.
    /// </summary>
    private void LaunchRows(List<Row> rows, bool forceElevated = false)
    {
        var entries = new List<ServiceEntry>();
        var owner = new Dictionary<ServiceEntry, Row>();
        var urls = new List<(string Url, int Port)>();

        foreach (var row in rows)
        {
            if (row.HasCommand)
            {
                if (row.Service is { } entry)
                {
                    entries.Add(entry);
                    owner[entry] = row;
                }
                if (row.HasUrl) urls.Add((row.Url.Trim(), row.Port));
            }
            else if (row.VisitUrl != "")
            {
                urls.Add((row.HasUrl ? row.Url.Trim() : row.VisitUrl, row.Port));
            }
        }

        var failures = new List<(ServiceEntry Service, LaunchResult Result)>();
        ServiceLauncher.LaunchMany(entries, failures, forceElevated);
        ServiceUrlOpener.OpenAll(urls);

        if (failures.Count == 0) return;
        string list = string.Join("\n", failures.Select(f =>
            $"• {owner[f.Service].Title}: {LaunchErrorText(f.Result, owner[f.Service])}"));
        MessageBox.Show(string.Format(Loc.T("Services.LaunchManyFailed"), list),
            Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static string LaunchErrorText(LaunchResult result, Row row) => result switch
    {
        LaunchResult.NoCommand => Loc.T("Services.ErrNoCommand"),
        LaunchResult.NoWorkDir => Loc.T("Services.ErrNoWorkDir"),
        LaunchResult.WorkDirMissing => string.Format(Loc.T("Services.ErrWorkDirMissing"), row.WorkDir),
        LaunchResult.NoNetwork => Loc.T("Services.ErrTokenNoIp"),
        LaunchResult.NoPortToken => Loc.T("Services.ErrTokenNoPort"),
        LaunchResult.NoRepoRoot => Loc.T("Services.ErrNoRepoRoot"),
        _ => Loc.T("Services.ErrNoCommand"),
    };

    /// <summary>
    /// "Levantar lo básico": dispara los SERVIDORES (los que declaran puerto) que no estén escuchando
    /// ya. Las tareas sueltas (sin puerto) quedan afuera a propósito — ver ServiceEntry: un `npm ci`
    /// no tiene que salir disparado porque re-presionaste el atajo.
    /// Incluye las HEREDADAS del ESPACIO: si el espacio define el docker compartido, "levantar lo
    /// básico" del contexto tiene que levantarlo — para eso se hereda.
    ///
    /// ⚠ Pero NO incluye la GLOBAL cuando estás parado en un espacio/contexto, y esto no es un
    /// olvido: la global la ven TODOS los scopes a la vez. Con varios espacios abiertos en varios
    /// desks, cada "levantar todo" intentaba arrancar además todo el bloque global — o sea, N desks
    /// peleándose por los MISMOS servicios compartidos, cada uno creyendo que los levanta él.
    /// Estando en un scope de espacio, "todo" significa "todo LO MÍO" (contexto + espacio padre).
    /// La global se sigue levantando en grupo desde el scope GLOBAL, que es donde es "lo tuyo" —
    /// y una fila global suelta se puede seguir lanzando a mano con Enter desde acá.
    /// Devuelve cuántos lanzó (0 = ya estaba todo arriba, o no hay nada que levantar). Las URLs
    /// cuentan: para el usuario "abrió tres pestañas" es tan "hizo algo" como "arrancó tres servers".
    ///
    /// Se juntan TODOS primero y se lanzan de UNA (<see cref="ServiceLauncher.LaunchMany"/>), no de a
    /// uno adentro del lazo. No es un detalle de estilo: uno por uno abría una VENTANA de terminal por
    /// servicio en vez de una ventana con una pestaña por servicio — el porqué (la creación asíncrona
    /// de ventanas de wt.exe) está en LaunchMany.
    /// </summary>
    public int LaunchMissing()
    {
        // En scope de espacio/contexto (_globalPool no-null ⇒ la primaria NO es la global) el arranque
        // grupal se limita a lo propio + lo del espacio padre. Ver el comentario del summary.
        // La mecánica de fondo (auto-start, dedupe por puerto vivo / marca portless, procesos+URLs de
        // una sola tanda) vive en ServiceLauncher.LaunchGroupMissing — la comparte el launcher de
        // escritorios dinámicos (Win+NumpadEnter), que dispara lo mismo sin abrir esta ventana.
        ServicePool?[] scoped = _globalPool is not null
            ? new ServicePool?[] { _pool, _parentPool }
            : new ServicePool?[] { _pool, _parentPool, _globalPool };

        return ServiceLauncher.LaunchGroupMissing(scoped, _groupLaunchedPortless);
    }

    /// <summary>
    /// "Levantar ESTE worktree" (Ctrl+I / su botón): el arranque grupal recortado a la instancia de
    /// la fila elegida — todas las plantillas de su pool en ese N. Es el gesto de "me pongo a
    /// trabajar en wt2": sin él había que elegir sus seis filas a mano, que es justo la tarea
    /// repetitiva que las plantillas vinieron a sacar.
    ///
    /// Mismas reglas que <see cref="LaunchMissing"/> (sólo lo que entra en «levantar todo», salteando
    /// lo que ya escucha y lo sin-puerto ya disparado), y por el MISMO código
    /// (<see cref="ServiceLauncher.LaunchGroupMissing(IEnumerable{ServiceEntry}, HashSet{string}?, bool)"/>):
    /// un worktree es un recorte de "todo", no una regla nueva. Lo que NO entra en «levantar todo» se
    /// sigue lanzando a mano con Enter.
    /// </summary>
    private void LaunchSelectedWorktree()
    {
        if (Selected is not { IsSeparator: false } row) return;
        if (!row.IsTemplate || row.Pool is not { } pool)
        {
            MessageBox.Show(Loc.T("Services.NotAWorktreeRow"), Loc.T("Services.WindowTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var services = pool.Expanded.Where(i => i.Worktree == row.Worktree).Select(i => i.Service);
        if (ServiceLauncher.LaunchGroupMissing(services, _groupLaunchedPortless) == 0)
            MessageBox.Show(string.Format(Loc.T("Services.NothingToLaunchWorktree"), row.Worktree),
                Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void LaunchMissingWithFeedback()
    {
        int n = LaunchMissing();
        // Silencio cuando SÍ hizo algo: las terminales que aparecen ya son el feedback. El aviso es
        // sólo para el caso mudo — si no, "no pasó nada" se lee igual que "está roto".
        if (n == 0)
            MessageBox.Show(Loc.T("Services.NothingToLaunch"), Loc.T("Services.WindowTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// VISIT: abre http://localhost:PUERTO en el browser (botón, Shift+Enter, y el Enter de una
    /// entrada sin comando).
    ///
    /// Se abre SIN chequear que el puerto esté escuchando, a propósito. El caso más común de "visit"
    /// es justo después de lanzar, cuando el server TODAVÍA está booteando: bloquear ahí con un
    /// "no está escuchando" sería un falso negativo cada vez. Y si de verdad no levantó, el error del
    /// browser lo dice mejor que un MessageBox nuestro.
    /// </summary>
    private void OpenInBrowser()
    {
        if (Selected is not { } row || row.IsSeparator) return;
        if (row.VisitUrl == "") { NeedsPort(); return; }

        IntPtr monitor = WindowMethods.MonitorOf(new WindowInteropHelper(this).Handle);
        PathOpener.Open(row.VisitUrl, monitor);
        Close();
    }

    /// <summary>Sin puerto no hay URL que abrir — se explica en vez de dejar el botón mudo.</summary>
    private void NeedsPort() =>
        MessageBox.Show(Loc.T("Services.NeedsPort"), Loc.T("Services.WindowTitle"),
            MessageBoxButton.OK, MessageBoxImage.Information);

    private void CopyLocalhost()
    {
        if (Selected is not { } row || row.VisitUrl == "") return;
        TryCopy(row.VisitUrl);
    }

    private void CopyNetwork()
    {
        if (Selected is not { } row) return;
        if (_networkIp is null) { NoNetwork(); return; }
        if (NetworkUrl(row) is { } url) TryCopy(url);
    }

    private void ShowQr()
    {
        if (Selected is not { } row) return;
        if (_networkIp is null) { NoNetwork(); return; }
        if (NetworkUrl(row) is not { } url) return;
        new QrWindow(url, $"{row.Title} — {url}") { Owner = this }.ShowDialog();
    }

    private void NoNetwork() =>
        MessageBox.Show(Loc.T("Services.NoNetworkMsg"), Loc.T("Services.WindowTitle"),
            MessageBoxButton.OK, MessageBoxImage.Warning);

    /// <summary>
    /// URL del servicio con la IP de red (para entrar desde otro dispositivo de la LAN), o null si
    /// la fila no tiene ninguna URL que traducir.
    ///
    /// Con URL cargada NO se arma "http://IP:PUERTO" y listo: se le cambia el HOST a la URL real,
    /// conservando puerto y path. Si no, el QR del celu te llevaría a la raíz del server y no a la
    /// pantalla que cargaste — que es justo la razón por la que cargaste la URL.
    /// Una URL que ya apunta a otro host (un Jira, un staging) se devuelve tal cual: no hay nada
    /// "local" que reemplazar, y el QR sigue sirviendo para abrirla en el celu.
    /// </summary>
    private string? NetworkUrl(Row row)
    {
        if (!row.HasUrl)
            return row.HasPort ? $"http://{_networkIp}:{row.Port}" : null;

        if (!Uri.TryCreate(row.VisitUrl, UriKind.Absolute, out var uri)) return null;
        bool local = uri.Host is "localhost" or "127.0.0.1" or "0.0.0.0";
        if (!local) return uri.ToString();

        return new UriBuilder(uri) { Host = _networkIp }.Uri.ToString();
    }

    private static void TryCopy(string text)
    {
        try { Clipboard.SetText(text); } catch { /* el portapapeles a veces está tomado por otro proceso */ }
    }

    // ── Matar el proceso que tiene el puerto ──────────────────────────────────

    /// <summary>
    /// Cierra el proceso que HOY tiene tomado el puerto de la fila. Nace de un caso real y repetido:
    /// cerrás la terminal, el punto queda VERDE, y no es que el estado mienta ni que refresque tarde
    /// (se recalcula al abrir y cada 2.5s) — es que el server SIGUE VIVO. `artisan serve`, `npm run
    /// dev` y compañía no escuchan ellos mismos: lanzan un NIETO a través de un cmd.exe, y al matar la
    /// consola ese nieto queda HUÉRFANO con el socket abierto. Hasta hoy la única salida era irse al
    /// Administrador de tareas a buscar un php.exe entre quince — o esperar, que fue lo que pasó.
    ///
    /// Se mata el ÁRBOL (<c>entireProcessTree</c>) y no sólo al dueño del socket: si el que escucha
    /// resulta ser un supervisor con un worker colgando, matar al padre dejaría al hijo vivo tomando
    /// el puerto y el punto seguiría verde — o sea, el mismo problema que vinimos a resolver.
    ///
    /// Va CONFIRMADO siempre: es irreversible y cae sobre un proceso que puede tener trabajo a medio
    /// hacer. El diálogo nombra proceso y PID porque matar "el puerto 5175" a ciegas no le dice a
    /// nadie qué se está por llevar puesto.
    /// </summary>
    private void KillSelected()
    {
        var rows = SelectedRows;
        if (rows.Count > 1) { KillRows(rows); return; }

        if (rows.FirstOrDefault() is not { } row) return;

        // Sin puerto declarado no hay a quién buscar: una tarea suelta (npm ci, un worker sin puerto)
        // no tiene socket que la identifique. Se explica en vez de dejar el botón mudo.
        if (!row.HasPort) { MessageBox.Show(Loc.T("Services.KillNoPort"), Loc.T("Services.WindowTitle"),
                                            MessageBoxButton.OK, MessageBoxImage.Information); return; }

        int pid = TcpPortInfo.PidForPort(row.Port);
        if (pid <= 0)
        {
            // O ya está apagado, o el dueño corre elevado y no podemos verlo. Refrescamos primero:
            // si estaba apagado, el punto se apaga en el mismo gesto y el mensaje deja de sorprender.
            RefreshStatus();
            MessageBox.Show(string.Format(Loc.T("Services.KillNoOwner"), row.Port),
                Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string name;
        try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
        catch { name = "?"; }  // murió entre que leímos la tabla y ahora: el confirm igual sirve

        var answer = MessageBox.Show(
            string.Format(Loc.T("Services.KillConfirm"), row.Port, name, pid, row.Title),
            Loc.T("Services.WindowTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);  // default NO: la tecla Enter de reflejo no puede matarte un server
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
            // Esperamos a que muera de verdad antes de repintar: sin esto, el refresh corre con el
            // socket todavía abierto y el punto se queda verde 2.5s más — justo la sensación de
            // "no hizo nada" que el botón viene a sacar.
            proc.WaitForExit(3000);
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(Loc.T("Services.KillFailed"), name, pid, ex.Message),
                Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        RefreshStatus();
    }

    /// <summary>
    /// Matar sobre una SELECCIÓN de varias filas. Mismo criterio por fila que <see cref="KillSelected"/>
    /// (árbol entero, confirmado, nombrando proceso y PID), pero con UN solo diálogo que lista todo lo
    /// que se va a llevar puesto — diez confirms seguidos entrenan el reflejo de apretar "Sí" sin leer,
    /// que es justo lo que el confirm vino a evitar.
    ///
    /// Las filas que no tienen a quién matar (sin puerto, o puerto libre) NO frenan al resto: se
    /// informan en el mismo diálogo y se saltean. Dos filas con el MISMO dueño (un server que atiende
    /// dos puertos) se matan una sola vez.
    /// </summary>
    private void KillRows(List<Row> rows)
    {
        var targets = new List<(int Pid, string Name, List<Row> Rows)>();
        var skipped = new List<string>();

        foreach (var row in rows)
        {
            if (!row.HasPort) { skipped.Add($"• {row.Title}: {Loc.T("Services.KillManyNoPort")}"); continue; }

            int pid = TcpPortInfo.PidForPort(row.Port);
            if (pid <= 0)
            {
                skipped.Add($"• {row.Title} (:{row.Port}): {Loc.T("Services.KillManyNoOwner")}");
                continue;
            }

            int existing = targets.FindIndex(t => t.Pid == pid);
            if (existing >= 0) { targets[existing].Rows.Add(row); continue; }

            string name;
            try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
            catch { name = "?"; }
            targets.Add((pid, name, new List<Row> { row }));
        }

        string skippedText = skipped.Count == 0 ? ""
            : "\n\n" + Loc.T("Services.KillManySkipped") + "\n" + string.Join("\n", skipped);

        if (targets.Count == 0)
        {
            RefreshStatus();
            MessageBox.Show(Loc.T("Services.KillManyNothing") + skippedText,
                Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string list = string.Join("\n", targets.Select(t =>
            $"• «{t.Name}» (PID {t.Pid}) — {string.Join(", ", t.Rows.Select(r => $"{r.Title} :{r.Port}"))}"));

        var answer = MessageBox.Show(
            string.Format(Loc.T("Services.KillManyConfirm"), targets.Count, list) + skippedText,
            Loc.T("Services.WindowTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
            MessageBoxResult.No);  // default NO, igual que el de una fila
        if (answer != MessageBoxResult.Yes) return;

        // Primero se disparan TODOS los Kill y después se espera: esperar adentro del lazo sumaría
        // hasta 3s POR proceso antes de siquiera tocar el siguiente.
        var dying = new List<Process>();
        var failed = new List<string>();
        foreach (var t in targets)
        {
            try
            {
                var proc = Process.GetProcessById(t.Pid);
                proc.Kill(entireProcessTree: true);
                dying.Add(proc);
            }
            catch (Exception ex) { failed.Add($"• «{t.Name}» (PID {t.Pid}): {ex.Message}"); }
        }

        var deadline = Stopwatch.StartNew();
        foreach (var proc in dying)
        {
            using (proc)
            {
                int left = Math.Max(0, 3000 - (int)deadline.ElapsedMilliseconds);
                try { proc.WaitForExit(left); } catch { /* ya murió o no es nuestro: da igual */ }
            }
        }

        RefreshStatus();

        if (failed.Count > 0)
            MessageBox.Show(string.Format(Loc.T("Services.KillManyFailed"), string.Join("\n", failed)),
                Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ── Alta / edición / borrado ───────────────────────────────────────────────
    // Editar y borrar valen sobre las filas `Editable`: el scope primario siempre, y parado en la
    // GLOBAL también las de otros espacios. Siempre escriben en la pool DUEÑA de la fila.

    /// <summary>
    /// Alta con elección de DÓNDE se guarda (default = el scope primario de esta ventana). Mismo
    /// criterio que el alta del Paths Manager: mismo scope → pool viva; otro → la del catálogo.
    /// </summary>
    private void AddNew()
    {
        var added = ServiceEditWindow.ShowNew(this, Loc.T("Services.DlgNewTitle"), _store, _pool.Key,
                                              _pool.Label, _ports);
        if (added is not { } a) return;

        var e = a.Entry;
        bool here = _store is null || string.Equals(a.ScopeKey, _pool.Key, StringComparison.OrdinalIgnoreCase);
        var target = here ? _pool : _store!.GetServicePoolFor(a.ScopeKey);
        target.Add(e);
        RefreshList();

        // En otro espacio/contexto la fila no aparece en esta lista (salvo que sea el padre o la
        // global): sin el aviso, el alta parece perdida.
        if (!here)
            Toasts.Info($"✓  {string.Format(Loc.T("Scope.SavedIn"), ScopePicker.LabelOf(a.ScopeKey))}", e.Title);
    }

    private void EditSelected()
    {
        if (Selected is not { } row || row.IsSeparator) return;
        if (!row.Editable) { ReadOnlyRow(row); return; }

        // La pool DUEÑA de la fila, no `_pool`: desde la global se editan filas de otros espacios, y
        // escribirlas en la primaria las pisaría sobre la entrada global que comparte índice. Con la
        // dueña la entrada se queda en su scope (editar no es mover) y persiste por el mismo camino
        // que una edición hecha parado ahí (ServicePool.Update → save del store).
        if (PoolOf(row) is not { } pool) return;
        if (row.PoolIndex < 0 || row.PoolIndex >= pool.Entries.Count) return;

        // Se pasa la entry VIVA de la pool (no una copia): el registro de puertos la excluye por
        // referencia para que re-guardar sin tocar el puerto no se choque consigo mismo. El rótulo
        // de scope es el de la dueña: el diálogo tiene que decir dónde VIVE lo que estás tocando.
        // Con el catálogo y la key de la dueña el diálogo ofrece la plantilla por worktree (la raíz del
        // repo es del scope). En una fila de plantilla se edita la PLANTILLA y el diálogo lo dice:
        // guardar cambia todos sus worktrees, no sólo el de la fila.
        var entry = ServiceEditWindow.Show(this, Loc.T("Services.DlgEditTitle"), pool.Label,
                                           pool.Entries[row.PoolIndex], _ports, _store, pool.Key);
        if (entry is null) return;
        pool.Update(row.PoolIndex, entry);
        RefreshList();
    }

    private void DeleteSelected()
    {
        if (Selected is not { } row || row.IsSeparator) return;
        if (!row.Editable) { ReadOnlyRow(row); return; }
        // Borrar la fila de una plantilla borra la PLANTILLA (todos sus worktrees): se confirma,
        // porque el gesto se hace sobre UNA fila y se lleva varias. Un servicio común sigue sin
        // confirmación, como siempre.
        if (row.IsTemplate && PoolOf(row) is { } owner)
        {
            int count = owner.Expanded.Count(i => i.SourceIndex == row.PoolIndex);
            if (MessageBox.Show(string.Format(Loc.T("Services.DeleteTemplateConfirm"), row.Title, count),
                    Loc.T("Services.WindowTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        // Misma razón que en EditSelected: se borra de la pool dueña de la fila.
        PoolOf(row)?.Delete(row.PoolIndex);
        RefreshList();
    }

    /// <summary>
    /// Editar/borrar una heredada desde acá le cambiaría el servicio a TODOS los contextos que la ven
    /// — la misma trampa que el predeterminado por entrada que ya se sacó del modelo. Se explica en
    /// vez de dejar el botón mudo: un botón que no hace nada se lee igual que un botón roto.
    /// </summary>
    /// <remarks>
    /// Una fila de OTRO espacio lleva su propio mensaje: decirle "heredado" a algo que no hereda de
    /// nada sería mentirle sobre por qué no se puede, y la salida es otra (ir a ESE espacio).
    /// </remarks>
    private void ReadOnlyRow(Row row) =>
        MessageBox.Show(Loc.T(row.Scope == RowScope.Other ? "Services.OtherSpaceReadOnly" : "Services.InheritedReadOnly"),
            Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
}
