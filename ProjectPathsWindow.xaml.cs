using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Interop;
using AmpzDesktopBooster.Persistence;
using AmpzDesktopBooster.Services;
using AmpzDesktopBooster.Services.Localization;

namespace AmpzDesktopBooster;

/// <summary>
/// Variables del espacio / globales — la Win+Numpad* del legacy (Paths Manager).
/// Lista de paths/URLs con título, filtrable. Acciones:
///   Enter / doble-clic → abrir (URL al browser, path al explorer)
///   Shift+Enter        → abrir el directorio en Claude CLI
///   Ctrl+C             → copiar el path al portapapeles
///   F2 / ✎             → renombrar el título
///   F3 / ⭐            → marcar/desmarcar predeterminado (1 por pool)
///   Supr               → borrar la variable
///   re-presionar Win+* con la ventana abierta → dispara el predeterminado (lo maneja el router)
///
/// El dual-scope (espacio vs global) ya viene resuelto: el caller pasa la PathPool correcta.
/// </summary>
public partial class ProjectPathsWindow : Window
{
    /// <summary>De qué pool viene la fila — define si es operable o sólo referencia, y cómo se pinta.</summary>
    /// <remarks>
    /// Project = operable (mutás). Global y Other = SOLO-LECTURA (abrís/copiás, no mutás): Global es la
    /// pool compartida anexada en scope de espacio; Other es OTRO espacio traído por el toggle "ver
    /// todos los espacios". Separator = rótulo de sección, no seleccionable.
    /// </remarks>
    private enum RowScope { Project, Parent, Global, Other, Separator }

    /// <summary>Fila visible. Indexa a la entry real de SU pool por <see cref="PoolIndex"/>.</summary>
    private sealed class Row
    {
        public required RowScope Scope { get; init; }
        public required int PoolIndex { get; init; }

        /// <summary>Pool de origen: el uso se anota en la entrada real, venga de la sección que venga. null = separador.</summary>
        public PathPool? Pool { get; init; }

        /// <summary>Usos acumulados de la entrada (ver <see cref="PromoteMostUsed"/>).</summary>
        public int Uses { get; init; }
        public System.DateTime LastUsed { get; init; }

        public required string Title { get; init; }
        public required string Path { get; init; }
        public required bool IsDefault { get; init; }

        /// <summary>
        /// Columna Espacio: "GLOBAL" (localizado) para filas globales/compartidas, o el nombre del
        /// espacio dueño de la fila. Sale de la key CRUDA del scope (<see cref="PathPool.Key"/>), no
        /// de parsear el Label ya "pretty" — ver el comentario de <see cref="PathPool.Key"/>.
        /// </summary>
        public required string Project { get; init; }

        /// <summary>
        /// Columna Contexto: nombre del contexto si la fila pertenece a un scope "Espacio/Contexto",
        /// "" si es del espacio pelado o global (esas no tienen contexto — ver "Column espacio").
        /// </summary>
        public required string Module { get; init; }

        /// <summary>Color del contexto (mismo criterio que la barra/DeskPicker: <see cref="ProjectStore.GetModuleColor"/> + <see cref="ModulePalette.Parse"/>). Null si <see cref="Module"/> está vacío.</summary>
        public System.Windows.Media.Brush? ModuleBrush { get; init; }

        /// <summary>Ícono de tipo: 📁 carpeta/path local, 🌐 URL. Mismo criterio que <see cref="AddGroupedByType"/> (<see cref="UrlHelper.IsUrl"/>) — no hay una segunda clasificación.</summary>
        public string TypeIcon => UrlHelper.IsUrl(Path) ? "🌐" : "📁";

        /// <summary>
        /// El path apunta a algo que ya NO existe en disco (carpeta/archivo borrado o movido). Solo
        /// aplica a paths de filesystem — una URL nunca se considera "rota" acá (chequear existencia
        /// de una URL exigiría un request HTTP por fila al listar, absurdo). Se usa para pintar la
        /// fila en rojo con ⚠ y para que "purgar rotos" sepa qué borrar.
        /// </summary>
        public required bool IsBroken { get; init; }

        /// <summary>
        /// El predeterminado de esta fila existe pero está TAPADO por uno más cercano (caso único:
        /// estás en un contexto, la fila es del espacio padre y el contexto ya tiene su propio
        /// predeterminado). Se pinta con estrella HUECA: sigue siendo el predeterminado del espacio
        /// — y va a volver a mandar si borrás el del contexto — pero hoy no es el que dispara.
        /// </summary>
        public bool IsShadowed { get; init; }

        public bool IsProject   => Scope == RowScope.Project;
        public bool IsSeparator => Scope == RowScope.Separator; // rótulo de sección, no seleccionable

        /// <summary>Fila de SOLO-LECTURA (heredada del espacio padre, global u otro espacio).</summary>
        public bool IsReadOnlyRef => Scope is RowScope.Parent or RowScope.Global or RowScope.Other;

        /// <summary>
        /// ¿Se le puede marcar/desmarcar el predeterminado? CUALQUIER fila que veas en tu contexto:
        /// la del scope primario, la heredada del espacio padre y la global. Con el predeterminado
        /// guardado POR SCOPE, marcar una heredada NO toca al padre — sólo anota, en TU scope, cuál
        /// de las que ves es la tuya. Por eso ya no hay motivo para prohibirlo.
        ///
        /// Se excluyen sólo las de OTROS espacios (el toggle F4): eso es un modo de exploración
        /// para encontrar algo suelto, no tu contexto de trabajo.
        /// </summary>
        public bool IsDefaultable => Scope is RowScope.Project or RowScope.Parent or RowScope.Global;

        /// <summary>
        /// Columna Título. ⭐ = es el predeterminado de TU scope (el que dispara con el re-press).
        /// ☆ hueco = es el del espacio padre pero está tapado por el tuyo (ver <see cref="IsShadowed"/>).
        /// Va al FINAL del nombre (pedido del usuario): así los títulos quedan alineados a la
        /// izquierda y la marca no desplaza el texto de la fila predeterminada respecto de las demás.
        /// El ⚠ de "roto" se antepone a todo: es la señal más importante de la fila.
        /// </summary>
        public string Display
        {
            get
            {
                string t = Title;
                if (IsDefaultable && IsDefault)
                    t += IsShadowed ? " ☆" : " ⭐";
                return IsBroken ? "⚠ " + t : t;
            }
        }
    }

    /// <summary>
    /// Normaliza un título a "sentence case": primera letra en MAYÚSCULA, el resto en minúscula
    /// (pedido del usuario para que las variables se vean SIEMPRE parejas sin importar cómo se
    /// tipearon). Es SÓLO de presentación — el título real de la pool no se toca, así la regla de
    /// normalización es reversible y nunca perdemos el dato original que escribió el usuario.
    /// </summary>
    private static string NormalizeTitle(string title)
    {
        title = title.Trim();
        if (title.Length == 0) return title;
        return char.ToUpper(title[0]) + title[1..].ToLower();
    }

    /// <summary>
    /// true si <paramref name="path"/> es un path de filesystem que ya no existe (ni carpeta ni
    /// archivo). Las URLs y los strings vacíos NO se consideran rotos. Mismo criterio de "qué es URL"
    /// que <see cref="PathOpener.Open"/> para no clasificar distinto de cómo se abre.
    ///
    /// Es <c>internal</c> (y no privado) para que la pestaña Variables de la config marque la fila
    /// rota EXACTAMENTE con la misma regla. Una segunda implementación del criterio se desincroniza
    /// sola: dos ventanas mostrando el mismo dato con distinto ⚠ es peor que no mostrarlo.
    /// </summary>
    internal static bool IsBrokenPath(string path)
    {
        path = path.Trim();
        if (path == "" || UrlHelper.IsUrl(path)) return false;
        return !System.IO.Directory.Exists(path) && !System.IO.File.Exists(path);
    }

    private readonly PathPool _pool;
    private readonly PathPool? _globalPool; // no-null en scope de espacio: se anexa de solo-lectura
    private readonly PathPool? _parentPool; // no-null en scope de CONTEXTO: el espacio del que hereda
    private readonly IReadOnlyList<PathPool> _otherProjectPools; // los demás espacios (toggle F4), read-only
    private readonly string _deskName;
    private readonly string _explorerSeed;

    // Predeterminado POR SCOPE. El store es el dueño; la ventana sólo lee/escribe el de SU scope
    // (y lee el del padre, para la herencia). null en ambos = no hay ninguno elegido.
    private readonly ProjectStore? _store;
    private readonly string _scopeKey;        // "" global, "Espacio", o "Espacio/Contexto"
    private readonly string? _parentScopeKey; // el espacio, cuando estás en un contexto

    private string? OwnDefault => _store?.GetScopeDefault(_scopeKey);
    private string? ParentDefault => _parentScopeKey is null ? null : _store?.GetScopeDefault(_parentScopeKey);

    /// <summary>El que realmente dispara: el de tu scope y, si no elegiste, el heredado del padre.</summary>
    private string? EffectiveDefault => OwnDefault ?? ParentDefault;

    /// <summary>Toggle "ver todos los espacios". OFF por default: arrancás en TU contexto y te abrís al resto a pedido.</summary>
    private bool _showAllProjects;

    public ProjectPathsWindow(PathPool pool, string deskName, string explorerSeed = "",
                              PathPool? globalPool = null, IReadOnlyList<PathPool>? otherProjectPools = null,
                              PathPool? parentPool = null, ProjectStore? store = null,
                              string scopeKey = "", string? parentScopeKey = null)
    {
        InitializeComponent();

        _pool = pool;
        _globalPool = globalPool;
        _parentPool = parentPool;
        _store = store;
        _scopeKey = scopeKey;
        _parentScopeKey = parentScopeKey;
        _otherProjectPools = otherProjectPools ?? System.Array.Empty<PathPool>();
        _deskName = deskName;
        _explorerSeed = explorerSeed;

        Icon = AppIcon.TryLoadForWindow();
        HeaderText.Text = $"{pool.Label} — {Loc.T("Paths.HeaderSuffix")}";
        SubHeaderText.Text = deskName;

        // Sin otros espacios en el catálogo no hay nada que togglear → ocultamos el botón.
        AllProjectsBtn.Visibility = _otherProjectPools.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllProjectsBtn();

        RefreshList();

        FilterBox.TextChanged += (_, _) => RefreshList();
        PreviewKeyDown += OnWindowKeyDown;
        PathList.MouseDoubleClick += (_, _) => OpenSelected(claude: false);

        OpenBtn.Click += (_, _) => OpenSelected(claude: Shift);
        CopyBtn.Click += (_, _) => CopySelected();
        AddBtn.Click += (_, _) => AddNew();
        EditBtn.Click += (_, _) => RenameSelected();
        DefaultBtn.Click += (_, _) => ToggleDefaultSelected();
        DeleteBtn.Click += (_, _) => DeleteSelected();
        PurgeBtn.Click += (_, _) => PurgeBroken();
        AllProjectsBtn.Click += (_, _) => ToggleAllProjects();
        CloseBtn.Click += (_, _) => Close();

        Loaded += (_, _) => FilterBox.Focus();
    }

    /// <summary>Alterna la vista "todos los espacios" y repinta. Lo dispara el botón y F4.</summary>
    private void ToggleAllProjects()
    {
        if (_otherProjectPools.Count == 0) return; // nada que mostrar
        _showAllProjects = !_showAllProjects;
        UpdateAllProjectsBtn();
        RefreshList();
    }

    private void UpdateAllProjectsBtn() =>
        AllProjectsBtn.Content = Loc.T(_showAllProjects ? "Paths.BtnAllProjectsOn" : "Paths.BtnAllProjectsOff");

    /// <summary>
    /// Dispara el predeterminado (lo llama el router al re-presionar Win+*). Respeta la herencia:
    /// el predeterminado del scope PRIMARIO gana, y si el contexto no tiene uno propio cae al del
    /// ESPACIO padre. Así un contexto recién creado ya te abre lo del cliente sin configurar nada,
    /// y en cuanto le marcás su propio predeterminado (su localhost) el suyo pisa al heredado.
    /// </summary>
    public bool FireDefault()
    {
        if (EffectiveDefault is not { } path)
            return false;

        if (OpenValue(path, claude: false))
            RegisterDefaultUse(path);
        Close();
        return true;
    }

    private void RefreshList()
    {
        string filter = FilterBox.Text.Trim();
        PathList.Items.Clear();

        // 1) Las del espacio (operables), agrupadas por tipo (carpetas / URLs). Ya no hay rótulo de
        //    tipo (SepFolders/SepUrls): la columna Ícono lo reemplaza fila por fila.
        AddGroupedByType(PoolRows(_pool, RowScope.Project, filter).ToList());

        // 2) En scope de CONTEXTO anexamos las del ESPACIO PADRE, de solo-lectura. Es la herencia:
        //    lo que es del cliente (repo raíz, Jira, VPN) se carga UNA vez en el espacio y se ve
        //    desde todos sus contextos, sin duplicarlo en cada uno. Va antes que las globales porque
        //    está más cerca de tu scope: el orden de la lista ES el orden de cercanía.
        //    Ya NO lleva separador propio: la columna Espacio ya dice de quién es cada fila.
        if (_parentPool is not null)
            AddGroupedByType(PoolRows(_parentPool, RowScope.Parent, filter).ToList());

        // 3) En scope de espacio anexamos las GLOBALES de solo-lectura, para no quedar ciegos a las
        //    compartidas. Tampoco lleva separador propio: la columna Espacio muestra "GLOBAL".
        if (_globalPool is not null)
            AddGroupedByType(PoolRows(_globalPool, RowScope.Global, filter).ToList());

        // 4) Toggle "todos los espacios" (Ctrl+P/botón) o AMPLIACIÓN AUTOMÁTICA con filtro escrito,
        //    en CUALQUIER scope: buscamos además en TODOS los demás espacios y contextos, sin
        //    obligarte a apretar el toggle. Antes sólo se ampliaba en la GLOBAL; desde un espacio o
        //    contexto también se busca "¿dónde estaba esto?", y exigir el toggle ahí era el mismo
        //    corto circuito. Lo tuyo no se ensucia: los ajenos van DEBAJO del divisor. Antes cada
        //    espacio ajeno llevaba su propio separador (su nombre) — ya no hace falta: la columna
        //    Espacio (y Contexto) identifica cada fila. Se mantiene UN SOLO divisor
        //    ("Paths.SepAutoWiden") para AMBOS modos — y se saca si abajo no quedó nada.
        bool autoWiden = !_showAllProjects && filter != "" && _otherProjectPools.Count > 0;
        if (_showAllProjects || autoWiden)
        {
            PathList.Items.Add(SeparatorRow(Loc.T("Paths.SepAutoWiden")));

            foreach (var other in _otherProjectPools)
                AddGroupedByType(PoolRows(other, RowScope.Other, filter).ToList());
        }

        // 5) Buscando, las más usadas van arriba de todo, sean del scope que sean. Sin filtro la lista
        //    conserva su orden por cercanía: ahí se recorre con la vista y conviene que no se mueva.
        if (filter != "")
            PromoteMostUsed();

        // Nada quedó debajo del divisor (no matcheó nada afuera, o lo que matcheó subió por uso) → lo
        // sacamos: colgando sin filas debajo se lee como "hay algo más abajo".
        if (PathList.Items.Count > 0 && PathList.Items[^1] is Row { IsSeparator: true })
            PathList.Items.RemoveAt(PathList.Items.Count - 1);

        SelectFirstSelectable(preferDefault: filter == "");
    }

    /// <summary>
    /// Sube al tope las filas con algún uso, de la más usada a la menos; a igual cantidad, la de uso
    /// más reciente primero. Las nunca usadas no se mueven: siguen debajo, por cercanía.
    /// </summary>
    private void PromoteMostUsed()
    {
        var used = PathList.Items.OfType<Row>().Where(r => r.Uses > 0)
            .OrderByDescending(r => r.Uses).ThenByDescending(r => r.LastUsed).ToList();
        foreach (var row in used) PathList.Items.Remove(row);
        for (int i = 0; i < used.Count; i++) PathList.Items.Insert(i, used[i]);
    }

    /// <summary>
    /// Agrega las filas de UN scope a la lista, ordenadas por TIPO: carpetas/paths primero, URLs
    /// después (lo que más usa un dev arriba). El criterio de "qué es URL" es el MISMO que usa
    /// <see cref="PathOpener.Open"/> (<see cref="UrlHelper.IsUrl"/>): así el orden coincide exacto con
    /// cómo se abre — no hay una clasificación paralela que se pueda desincronizar. Ya NO hay rótulo
    /// de sección por tipo (SepFolders/SepUrls): la columna Ícono (<see cref="Row.TypeIcon"/>) lo
    /// reemplaza fila por fila, sin gastar una línea entera en un divisor. Dentro de cada grupo las
    /// filas van ORDENADAS ALFABÉTICAMENTE por título (pedido del usuario) — se ordena por el título
    /// YA normalizado (<see cref="Row.Title"/>), así el orden que ves coincide con el texto que ves;
    /// ordenar por el crudo se vería "desordenado".
    /// </summary>
    private void AddGroupedByType(List<Row> rows)
    {
        var folders = rows.Where(r => !UrlHelper.IsUrl(r.Path)).OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase);
        var urls    = rows.Where(r =>  UrlHelper.IsUrl(r.Path)).OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase);

        foreach (var r in folders) PathList.Items.Add(r);
        foreach (var r in urls) PathList.Items.Add(r);
    }

    /// <summary>
    /// Filas de una pool que matchean el filtro: busca en el título y en el Espacio/Contexto dueño
    /// (el legacy buscaba sólo en el título; con la búsqueda en todos los espacios eso no alcanzaba).
    ///
    /// La marca de predeterminado NO sale de la entrada (ya no vive ahí): se resuelve comparando el
    /// PATH de la fila contra el predeterminado de TU scope y el del padre. Por eso la ⭐ puede caer
    /// en CUALQUIER sección — incluida la heredada: elegir una variable del espacio como tu
    /// predeterminado no la mueve ni la duplica, sólo la apunta desde tu scope.
    /// </summary>
    private IEnumerable<Row> PoolRows(PathPool pool, RowScope scope, string filter)
    {
        var terms = SearchQuery.Terms(filter);
        string? own = OwnDefault;
        string? parent = ParentDefault;

        // Espacio/Contexto de ESTA pool: constante para todas sus filas, se resuelve una sola vez
        // (ver ResolveScopeColumns — parte la key CRUDA, no el Label "pretty").
        ResolveScopeColumns(pool.Key, scope == RowScope.Global, _store,
                            out string project, out string module, out var moduleBrush);

        var entries = pool.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            // El filtro matchea el título O el Espacio/Contexto dueño de la fila: con la búsqueda en
            // todos los espacios, "geo" tiene que traer TODO lo de Geocontrol aunque ningún título lo
            // diga. Son los mismos textos que muestran las columnas, así que lo que matchea se ve. Palabra
            // por palabra (SearchQuery): "geo jira" trae el Jira de Geocontrol, una por el espacio y la
            // otra por el título.
            if (!SearchQuery.Matches(terms, e.Title, project, module))
                continue;

            bool isOwn = own is not null && e.Path == own;
            bool isParent = parent is not null && e.Path == parent;

            yield return new Row
            {
                Scope = scope,
                PoolIndex = i,
                Pool = pool,
                Uses = e.Uses,
                LastUsed = e.LastUsed,
                Title = NormalizeTitle(e.Title),
                Path = e.Path,
                IsDefault = isOwn || isParent,
                // Hueco sólo si es el del PADRE y el tuyo (otro) lo está tapando.
                IsShadowed = !isOwn && isParent && own is not null,
                IsBroken = IsBrokenPath(e.Path),
                Project = project,
                Module = module,
                ModuleBrush = moduleBrush,
            };
        }
    }

    /// <summary>
    /// Espacio/Contexto dueños de una pool, para las columnas nuevas. Global es un caso aparte (su
    /// key cruda es <see cref="ProjectStore.GlobalScope"/> = "" y no tiene nada que partir). Para el
    /// resto se parte la key CRUDA (<see cref="PathPool.Key"/>) en el primer '/' — NUNCA el Label ya
    /// "pretty" (ver el comentario de <see cref="PathPool.Key"/>): es el mismo formato que
    /// <see cref="ProjectStore.ScopeKey"/> arma, "Espacio" o "Espacio/Contexto".
    ///
    /// Es <c>internal static</c> (y recibe la key, no la pool) porque la ventana de Servicios pinta
    /// las MISMAS columnas con este mismo criterio — mismo precedente que <see cref="IsBrokenPath"/>:
    /// dos copias de "cómo se lee un scope" terminan discrepando sobre la misma key.
    /// </summary>
    internal static void ResolveScopeColumns(string key, bool isGlobal, ProjectStore? store,
                                             out string project, out string module,
                                             out System.Windows.Media.Brush moduleBrush)
    {
        if (isGlobal)
        {
            project = Loc.T("Paths.ScopeGlobal");
            module = "";
            // Nunca null: bindear null a Foreground rompe el binding. Sin contexto el texto de la
            // columna es "", así que el color es irrelevante — Transparent alcanza.
            moduleBrush = System.Windows.Media.Brushes.Transparent;
            return;
        }

        int sep = key.IndexOf(ProjectStore.ScopeSeparator);
        if (sep >= 0)
        {
            project = key[..sep];
            module = key[(sep + 1)..];
        }
        else
        {
            project = key;
            module = "";
        }

        if (module == "")
        {
            moduleBrush = System.Windows.Media.Brushes.Transparent; // sin contexto: texto "", color irrelevante
            return;
        }
        string color = store?.GetModuleColor(project, module) ?? "";
        moduleBrush = new System.Windows.Media.SolidColorBrush(ModulePalette.Parse(color));
    }

    /// <summary>Fila-rótulo (divisor de "otros espacios"). No es operable (ver estilo en el XAML).</summary>
    private static Row SeparatorRow(string text) => new()
    {
        Scope = RowScope.Separator, PoolIndex = -1, IsDefault = false, IsBroken = false, Path = "",
        Title = text, Project = "", Module = "", ModuleBrush = System.Windows.Media.Brushes.Transparent,
    };

    /// <summary>
    /// Deja la selección donde el Enter tiene más sentido: sobre el PREDETERMINADO si está visible,
    /// y si no, sobre la primera fila operable (saltea el separador). Lista vacía → sin selección.
    ///
    /// El predeterminado gana porque es, por definición, la variable que más vas a abrir de ese
    /// scope: al abrir la ventana, Enter ya dispara lo mismo que el re-press del atajo, sin tener
    /// que bajar con las flechas ni filtrar.
    ///
    /// BUSCANDO no gana (<paramref name="preferDefault"/> en false): manda la primera, que es la más
    /// usada de lo que coincide. Si no, Enter abriría una fila de más abajo que la que se priorizó.
    ///
    /// Ojo con el ☆ TAPADO: buscamos el que REALMENTE dispara (<see cref="EffectiveDefault"/>) y
    /// descartamos la fila sombreada del padre — seleccionar la que muestra la estrella hueca sería
    /// apuntar justo a la que hoy NO manda.
    ///
    /// El foco de teclado se queda en el FILTRO a propósito (ver el Loaded del constructor): en esta
    /// ventana se escribe para buscar, y Enter/flechas ya funcionan igual porque los atajos están en
    /// el PreviewKeyDown de la VENTANA, no de la lista.
    /// </summary>
    private void SelectFirstSelectable(bool preferDefault)
    {
        string? fire = preferDefault ? EffectiveDefault : null;
        Row? first = null;

        foreach (var item in PathList.Items)
        {
            if (item is not Row { IsSeparator: false } row) continue;
            first ??= row;

            if (fire is not null && !row.IsShadowed && row.Path == fire)
            {
                PathList.SelectedItem = row;
                PathList.ScrollIntoView(row);
                return;
            }
        }

        if (first is null) return;
        PathList.SelectedItem = first;
        PathList.ScrollIntoView(first);
    }

    /// <summary>Fila seleccionada operable (el separador nunca cuenta). Fallback: única fila si hay una sola.</summary>
    private Row? Selected
    {
        get
        {
            if (PathList.SelectedItem is Row { IsSeparator: false } row)
                return row;
            var rows = PathList.Items.OfType<Row>().Where(r => !r.IsSeparator).ToList();
            return rows.Count == 1 ? rows[0] : null;
        }
    }

    /// <summary>Fila del ESPACIO seleccionada. Las globales son de solo-lectura acá → null (no mutan).</summary>
    private Row? SelectedProject => Selected is { IsProject: true } row ? row : null;

    /// <summary>Fila a la que SÍ se le puede togglear el predeterminado (ver <see cref="Row.IsDefaultable"/>).</summary>
    private Row? SelectedDefaultable => Selected is { IsDefaultable: true } row ? row : null;

    // ── Teclado ─────────────────────────────────────────────────────────────────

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
    ///     foco. La ventana ABRE con el foco en el filtro (ver el Loaded), así que preguntar sólo
    ///     `IsKeyboardFocused` dejaba MUDO el Ctrl+C del caso más común: entrar, ver la variable ya
    ///     seleccionada y querer copiarla — el TextBox se comía la tecla sin texto seleccionado y no
    ///     pasaba NADA. Había que clickear la fila con el mouse para que copiara, justo lo que esta
    ///     app existe para evitar. Hoy: Ctrl+C sólo es del filtro si hay TEXTO SELECCIONADO adentro,
    ///     y Supr sólo si el filtro tiene texto — si no, van a la fila, como dice el keycap del botón.
    ///   · foco en un BOTÓN → Enter es "apretar ESTE botón". Si lo interceptáramos, tabular hasta
    ///     Borrar y hacer Enter abriría la variable: lo contrario de lo que dice la pantalla.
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
            case Key.Enter when !onButton:     OpenSelected(claude: Shift); break;
            case Key.Escape:                   Close();                     break;
            case Key.F2:                       RenameSelected();            break;
            case Key.F3:                       ToggleDefaultSelected();     break;
            case Key.N when Ctrl:              AddNew();                    break;
            case Key.K when Ctrl:              PurgeBroken();               break;
            case Key.P when Ctrl:              ToggleAllProjects();         break;
            case Key.C when Ctrl && !filterCopies:  CopySelected();         break;
            case Key.Delete when !filterDeletes:    DeleteSelected();       break;

            case Key.Down when inFilter && PathList.Items.Count > 0:
                PathList.SelectedIndex = 0;
                PathList.Focus();
                break;

            default: return;  // no es nuestra → que siga su curso normal
        }

        e.Handled = true;
    }

    private static bool Shift => (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
    private static bool Ctrl  => (Keyboard.Modifiers & ModifierKeys.Control) != 0;

    // ── Acciones ──────────────────────────────────────────────────────────────

    private void OpenSelected(bool claude)
    {
        if (Selected is not { } row) return;
        if (OpenValue(row.Path, claude))
            row.Pool?.RegisterUse(row.PoolIndex);
        Close();
    }

    /// <summary>
    /// Uso del predeterminado: se guarda como PATH, así que hay que ubicar su entrada, en el mismo orden
    /// de cercanía de la lista. Un predeterminado que ya no está en ninguna pool no anota nada.
    /// </summary>
    private void RegisterDefaultUse(string path)
    {
        foreach (var pool in new[] { _pool, _parentPool, _globalPool })
        {
            if (pool is null) continue;
            for (int i = 0; i < pool.Entries.Count; i++)
            {
                if (pool.Entries[i].Path != path) continue;
                pool.RegisterUse(i);
                return;
            }
        }
    }

    /// <summary>Abre el valor. false = no se pudo abrir: un intento fallido no cuenta como uso.</summary>
    private bool OpenValue(string value, bool claude)
    {
        // El monitor de ESTA ventana (la que el usuario está mirando) es "mi pantalla": la carpeta
        // debe aparecer acá, no saltar a otro monitor donde quedó abierta antes. Se captura ANTES del
        // Close() del caller, con la ventana aún viva, y viaja como valor (no dependemos de que siga
        // abierta cuando el foco diferido se resuelva).
        IntPtr monitor = WindowMethods.MonitorOf(new WindowInteropHelper(this).Handle);
        var result = claude ? PathOpener.OpenInClaude(value) : PathOpener.Open(value, monitor);
        if (result == PathOpener.Result.NotFound)
            MessageBox.Show(
                claude ? Loc.T("Paths.ClaudeOnlyDir") : $"{Loc.T("Paths.NotFound")}\n{value}",
                Loc.T("Paths.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        return result == PathOpener.Result.Opened;
    }

    private void CopySelected()
    {
        if (Selected is not { } row) return;
        // El toast se dispara SOLO si la copia salió bien: Clipboard.SetText puede tirar si otro
        // proceso tiene el portapapeles tomado, y mentirle al usuario con un "Copiado" que no pasó
        // es peor que no darle feedback (que era el estado anterior).
        try { Clipboard.SetText(row.Path); } catch { return; }
        // Copiar también es usar. La lista NO se reordena acá: la fila se movería bajo el cursor.
        row.Pool?.RegisterUse(row.PoolIndex);
        ShowCopyToast(row.Path);
    }

    /// <summary>
    /// Flash de "Copiado: &lt;valor&gt;" arriba de la lista. Mostramos el VALOR y no un genérico
    /// "copiado" porque en esta ventana conviven filas propias, heredadas y globales: ver el texto
    /// exacto que quedó en el portapapeles confirma que copiaste la fila que creías.
    /// </summary>
    private void ShowCopyToast(string value) => ShowFlash($"{Loc.T("Paths.Copied")}: {value}");

    /// <summary>
    /// El mismo flash de arriba de la lista con un texto cualquiera. Lo reusa el alta en OTRO scope:
    /// el aviso tiene que aparecer donde estás mirando, no en un toast en la esquina de la pantalla.
    /// </summary>
    private void ShowFlash(string text)
    {
        CopyToastText.Text = text;
        if (TryFindResource("CopyToastAnim") is Storyboard sb)
            sb.Begin(this);
    }

    private void DeleteSelected()
    {
        if (SelectedProject is not { } row) return; // globales: solo-lectura, no se borran desde acá
        _pool.Delete(row.PoolIndex);
        RefreshList();
    }

    /// <summary>
    /// Marca/desmarca el predeterminado DE TU SCOPE apuntando a la fila seleccionada, venga de donde
    /// venga (propia, heredada del espacio o global). NO toca la entrada ni el scope de origen: por
    /// eso dos contextos del mismo espacio pueden elegir dos variables distintas del MISMO pool
    /// heredado sin pisarse. Re-marcar la que ya era la tuya la desmarca; si había una heredada del
    /// padre, vuelve a mandar sola.
    /// </summary>
    private void ToggleDefaultSelected()
    {
        if (SelectedDefaultable is not { } row || _store is null) return;

        bool alreadyMine = OwnDefault == row.Path;
        _store.SetScopeDefault(_scopeKey, alreadyMine ? null : row.Path);
        RefreshList();

        // RefreshList reconstruye las filas y SelectFirstSelectable manda la selección al tope. Sin
        // esto, marcar en la sección heredada te devolvía arriba y el siguiente F3 caía sobre OTRA
        // fila — pisabas un predeterminado sin querer. Re-seleccionamos por (scope, índice de pool),
        // que es la identidad estable de la fila (el título se re-normaliza, el orden se re-ordena).
        PathList.SelectedItem = PathList.Items.OfType<Row>()
            .FirstOrDefault(r => r.Scope == row.Scope && r.PoolIndex == row.PoolIndex);
    }

    private void RenameSelected()
    {
        if (SelectedProject is not { } row) return; // globales: solo-lectura
        string? title = PromptDialog.Show(this, Loc.T("Paths.DlgRenameTitle"), Loc.T("Paths.DlgRenameLabel"), row.Title);
        if (title is null) return;
        _pool.UpdateTitle(row.PoolIndex, title);
        RefreshList();
    }

    /// <summary>
    /// Borra de un saque todos los paths ROTOS del pool OPERABLE (<see cref="_pool"/>). Las globales
    /// en la vista de espacio son solo-lectura (igual que Delete/Rename) → no se purgan desde acá:
    /// para limpiarlas hay que pararse en un desk global, donde el pool global ES el operable.
    /// Pide confirmación con el conteo: borrar variables es destructivo y no hay undo.
    /// </summary>
    private void PurgeBroken()
    {
        var broken = new List<int>();
        var entries = _pool.Entries;
        for (int i = 0; i < entries.Count; i++)
            if (IsBrokenPath(entries[i].Path))
                broken.Add(i);

        if (broken.Count == 0)
        {
            MessageBox.Show(Loc.T("Paths.PurgeNone"), Loc.T("Paths.WindowTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            string.Format(Loc.T("Paths.PurgeConfirm"), broken.Count), Loc.T("Paths.WindowTitle"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        _pool.DeleteMany(broken);
        RefreshList();
    }

    /// <summary>
    /// Alta en UN formulario (título + path + dónde se guarda), con el path pre-cargado con el del
    /// Explorer activo (si lo capturamos al abrir), como el legacy. Antes eran dos prompts encadenados.
    /// </summary>
    private void AddNew()
    {
        var added = VariableEditWindow.ShowNew(this, Loc.T("Paths.DlgNewTitle"), _store, _scopeKey,
                                               _pool.Label, _explorerSeed);
        if (added is not { } a) return;

        // Mismo scope que el de la ventana → a la pool VIVA (la que pinta la lista). Otro scope → a la
        // del catálogo: si el destino es el padre o la global, igual aparece en su sección al refrescar
        // (las pools envuelven la MISMA lista del store); si es otro espacio, no se ve acá — por eso
        // se avisa dónde quedó, o el usuario creería que el alta se perdió.
        bool here = _store is null || string.Equals(a.ScopeKey, _scopeKey, System.StringComparison.OrdinalIgnoreCase);
        if (here)
            _pool.Add(a.Entry.Title, a.Entry.Path);
        else
            _store!.GetPoolFor(a.ScopeKey).Add(a.Entry.Title, a.Entry.Path);

        RefreshList();
        if (!here)
            ShowFlash(string.Format(Loc.T("Scope.SavedIn"), ScopePicker.LabelOf(a.ScopeKey)));
    }
}
