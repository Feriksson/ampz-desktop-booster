using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using AmpzDesktopBooster.Apps;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Persistence;
using AmpzDesktopBooster.Services;
using AmpzDesktopBooster.Services.Localization;

namespace AmpzDesktopBooster;

/// <summary>
/// Alta/edición de un servicio: los CUATRO campos en una sola pantalla.
///
/// A propósito no se resolvió encadenando <see cref="PromptDialog"/> (que es lo que hacía el alta de
/// puertos, con dos prompts seguidos): con cuatro campos, encadenar prompts te deja sin ver lo que ya
/// cargaste, sin poder corregir hacia atrás, y obliga a cancelar todo para arreglar un typo del primer
/// paso. Un formulario con los cuatro juntos es además el único lugar donde se ve la RELACIÓN entre
/// comando y puerto, que es lo que define si el servicio es un servidor o una tarea.
///
/// En un ALTA con catálogo (<see cref="ShowNew"/>) suma Espacio + Contexto arriba para elegir dónde
/// se guarda (<see cref="ScopePicker"/>, compartido con <see cref="VariableEditWindow"/>). En una
/// edición no: cambiarle el scope a un servicio existente es moverlo, y eso vive en la config.
/// </summary>
public partial class ServiceEditWindow : Window
{
    /// <summary>
    /// IP de LAN para el PREVIEW, resuelta UNA vez al abrir el diálogo. No se re-resuelve en cada
    /// tecla a propósito: <see cref="LocalIp.Get"/> recorre todas las interfaces de red, y en la vida
    /// del diálogo la IP no va a cambiar. Ojo: esto es sólo el preview — al LANZAR, la IP se resuelve
    /// de nuevo y de cero (ver ServiceLauncher), que es lo que hace al token siempre actual.
    /// </summary>
    private readonly string? _previewIp = LocalIp.Get();

    /// <summary>
    /// El registro de puertos de todo el catálogo. Nullable para no volver obligatorio el parámetro
    /// en un diálogo que también se puede abrir desde otro lado: sin registro el editor funciona
    /// igual, simplemente sin la validación (degradar, nunca romper).
    /// </summary>
    private readonly PortRegistry? _ports;

    /// <summary>
    /// La entrada que se está editando, o null en un alta. Se guarda para excluirla del registro:
    /// si no, guardar un servicio sin tocarle el puerto se chocaría CONSIGO MISMO.
    /// </summary>
    private readonly ServiceEntry? _editing;

    /// <summary>null = sin picker (edición, o alta sin catálogo): el scope es el que pasó el caller.</summary>
    private readonly ScopePicker? _picker;

    /// <summary>
    /// Catálogo + scope del servicio, para la RAÍZ DEL REPO de las plantillas por worktree. Null =
    /// diálogo abierto sin catálogo: la opción de plantilla se oculta (no habría dónde anotar la raíz).
    /// </summary>
    private readonly ProjectStore? _store;
    private readonly string? _scopeKey;

    /// <summary>
    /// Lo que la entrada traía de plantilla. Sin catálogo la opción no se muestra, y aceptar el
    /// diálogo NO puede convertir en silencio una plantilla en un servicio común con path relativo
    /// (quedaría rota): en ese caso se conserva tal cual venía.
    /// </summary>
    private readonly bool _initialPerWorktree;
    private readonly Dictionary<string, int>? _initialOverrides;

    private bool _perWorktreeTouched;

    private bool ScopeHasRepoRoot() => _store is not null && _store.GetRepoRoot(CurrentScopeKey) != "";

    /// <summary>Scope donde va a quedar el servicio: el elegido en el picker o, en una edición, el suyo.</summary>
    private string CurrentScopeKey => _picker?.ScopeKey ?? _scopeKey ?? ProjectStore.GlobalScope;

    private ServiceEditWindow(string header, string scope, ServiceEntry initial,
                              PortRegistry? ports, ServiceEntry? editing,
                              ProjectStore? store = null, string? scopeKey = null, bool pickScope = false)
    {
        InitializeComponent();
        _ports = ports;
        _editing = editing;
        _store = store;
        _scopeKey = scopeKey;
        _initialPerWorktree = initial.PerWorktree;
        _initialOverrides = initial.PortOverrides;
        HeaderText.Text = header;
        ScopeText.Text = scope;

        // El picker NO toca la validación de puertos: el registro es de TODO el catálogo (ver
        // PortRegistry), así que el choque es el mismo guardes donde guardes.
        if (pickScope && store is not null && scopeKey is not null)
        {
            ScopePickerPanel.Visibility = Visibility.Visible;
            _picker = new ScopePicker(store, SpaceCombo, ContextCombo, scopeKey, () =>
            {
                UpdateScopeText();
                // La raíz es DEL SCOPE: elegir otro destino muestra la de ése (o vacía para cargarla).
                RepoRootBox.Text = _store!.GetRepoRoot(CurrentScopeKey);
                if (!_perWorktreeTouched) PerWorktreeBox.IsChecked = ScopeHasRepoRoot();
                UpdateTemplateUi();
            });
            UpdateScopeText();
        }

        TitleBox.Text = initial.Title;
        WorkDirBox.Text = initial.WorkDir;
        CommandBox.Text = initial.Command;
        // Puerto 0 = "sin puerto" (es una tarea) → el campo se muestra VACÍO, no con un "0" que el
        // usuario tendría que borrar y que además se lee como un puerto real mal cargado.
        PortBox.Text = initial.Port > 0 ? initial.Port.ToString() : "";
        UrlBox.Text = initial.Url;
        AutoStartBox.IsChecked = initial.AutoStart; // null = indeterminado = "seguí el default"
        CloseOnExitBox.IsChecked = initial.CloseOnExit;
        RunElevatedBox.IsChecked = initial.RunElevated;

        // Plantilla por worktree. Sin catálogo no hay dónde anotar la raíz → la opción no aparece.
        PerWorktreeBox.IsChecked = initial.PerWorktree;
        PortOverridesBox.Text = FormatOverrides(initial.PortOverrides);
        if (store is null)
        {
            PerWorktreeBox.Visibility = Visibility.Collapsed;
            PerWorktreeHint.Visibility = Visibility.Collapsed;
        }
        else
        {
            RepoRootBox.Text = store.GetRepoRoot(CurrentScopeKey);
        }
        // Un ALTA en un scope que ya tiene raíz de repo nace PLANTILLA: ahí los comandos corren en
        // cada worktree, y uno nuevo que naciera común quedaba "pelado" (sin ×N) sin que nadie lo
        // pidiera. Si el usuario toca la casilla, su elección manda aunque cambie de scope.
        if (pickScope && editing is null && store is not null)
            PerWorktreeBox.IsChecked = ScopeHasRepoRoot();
        PerWorktreeBox.Click += (_, _) => _perWorktreeTouched = true;
        PerWorktreeBox.Checked += (_, _) => UpdateTemplateUi();
        PerWorktreeBox.Unchecked += (_, _) => UpdateTemplateUi();
        // La detección (git) corre al SALIR del campo y no en cada tecla: cada prefijo tipeado de un
        // path es otra raíz, y consultar git por cada una congelaría el diálogo mientras escribís.
        RepoRootBox.LostFocus += (_, _) => UpdateTemplateUi();
        PortOverridesBox.TextChanged += (_, _) => UpdateConflict();
        UpdateTemplateUi();

        // El hint tiene que decir qué haría el default HOY, y el default depende del puerto → se
        // recalcula mientras tipeás. Si no, el usuario lee "arranca solo" con el checkbox en gris
        // mientras vacía el puerto, y la frase pasa a ser mentira sin que nada se mueva.
        PortBox.TextChanged += (_, _) => UpdateAutoStartHint();
        // Comando y URL también mueven el default: vaciar el comando y cargar una URL convierte la
        // fila en "sólo URL", que arranca sola. Sin esto el hint quedaría diciendo lo contrario.
        CommandBox.TextChanged += (_, _) => UpdateAutoStartHint();
        UrlBox.TextChanged += (_, _) => UpdateAutoStartHint();
        AutoStartBox.Checked += (_, _) => UpdateAutoStartHint();
        AutoStartBox.Unchecked += (_, _) => UpdateAutoStartHint();
        AutoStartBox.Indeterminate += (_, _) => UpdateAutoStartHint();
        UpdateAutoStartHint();

        // Sólo aparecen si hay COMANDO: es lo único que abre una pestaña de terminal para cerrar o
        // elevar. Sin esto, una entrada de sólo puerto o sólo URL mostraría checkboxes que no
        // controlan nada.
        CommandBox.TextChanged += (_, _) => UpdateTerminalOptionsVisibility();
        UpdateTerminalOptionsVisibility();

        // Preview en vivo del comando ya expandido. Es el que convierte a los tokens de "confiá en mí"
        // a algo VERIFICABLE antes de guardar: ves con qué IP y con qué puerto va a salir de verdad,
        // y ves al toque el caso roto ({port} sin puerto cargado) sin tener que lanzarlo para enterarte.
        CommandBox.TextChanged += (_, _) => UpdatePreview();
        PortBox.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        PortBox.TextChanged += (_, _) => UpdateConflict();
        UpdateConflict();

        // La URL se previsualiza YA RESUELTA por el mismo motivo que el comando: con {port} adentro,
        // lo que tipeaste y lo que se va a abrir no son el mismo texto, y la única forma de verificar
        // que apunta a donde creés es verlo escrito.
        UrlBox.TextChanged += (_, _) => UpdateUrlHint();
        PortBox.TextChanged += (_, _) => UpdateUrlHint();
        UpdateUrlHint();

        OkBtn.Click += (_, _) => Accept();
        SuggestPortBtn.Click += (_, _) => SuggestPort();
        SuggestPortBtn.IsEnabled = _ports is not null;
        CancelBtn.Click += (_, _) => { DialogResult = false; };
        Loaded += (_, _) => { TitleBox.Focus(); TitleBox.SelectAll(); };
    }

    /// <summary>El renglón de scope deja de ser "dónde estás" y pasa a decir DÓNDE VA A QUEDAR.</summary>
    private void UpdateScopeText()
    {
        if (_picker is null) return;
        ScopeText.Text = string.Format(Loc.T("Scope.SavesIn"), _picker.Label);
    }

    /// <summary>Traduce el estado del checkbox a lo que REALMENTE va a pasar en "levantar todo".</summary>
    private void UpdateAutoStartHint()
    {
        bool hasPort = int.TryParse(PortBox.Text.Trim(), out int p) && p > 0;
        // Una entrada de SOLO URL arranca sola aunque no declare puerto (ver ServiceEntry): el hint
        // tiene que decir ESO y no "sin puerto no arranca", que para esta fila sería falso.
        bool urlOnly = CommandBox.Text.Trim() == "" && UrlBox.Text.Trim() != "";

        AutoStartHint.Text = AutoStartBox.IsChecked switch
        {
            true  => Loc.T("Services.AutoStartOn"),
            false => Loc.T("Services.AutoStartOff"),
            _ when urlOnly => Loc.T("Services.AutoStartAutoUrl"),
            _     => Loc.T(hasPort ? "Services.AutoStartAutoOn" : "Services.AutoStartAutoOff"),
        };
    }

    /// <summary>
    /// Oculta las opciones que son DE LA TERMINAL ("cerrar al terminar", "ejecutar como
    /// administrador") cuando no hay comando que lanzar: sin comando no se abre ninguna.
    /// </summary>
    private void UpdateTerminalOptionsVisibility()
    {
        bool hasCommand = CommandBox.Text.Trim() != "";
        var visibility = hasCommand ? Visibility.Visible : Visibility.Collapsed;
        CloseOnExitBox.Visibility = visibility;
        CloseOnExitHint.Visibility = visibility;
        RunElevatedBox.Visibility = visibility;
        RunElevatedHint.Visibility = visibility;
    }

    /// <summary>
    /// Qué se va a abrir de verdad con esta URL. Muestra el resultado de
    /// <see cref="ServiceUrlOpener.Resolve"/> —tokens expandidos y esquema puesto— y avisa cuando lo
    /// tipeado no parece una dirección: enterarte de eso al APRETAR "levantar todo", con las
    /// terminales ya arrancando, es enterarte en el peor momento posible.
    /// </summary>
    private void UpdateUrlHint()
    {
        string raw = UrlBox.Text.Trim();
        if (raw == "")
        {
            UrlHint.Text = Loc.T("Services.UrlHintEmpty");
            UrlHint.Foreground = MutedBrush;
            return;
        }

        int.TryParse(PortBox.Text.Trim(), out int port);
        string resolved = ServiceUrlOpener.Resolve(raw, port);

        if (!UrlHelper.IsUrl(resolved))
        {
            UrlHint.Text = string.Format(Loc.T("Services.UrlHintInvalid"), resolved);
            UrlHint.Foreground = WarnBrush;
            return;
        }

        // Se dice EXPLÍCITAMENTE a qué puerto le va a esperar: es la parte de la feature que el
        // usuario no puede deducir mirando el campo (el puerto puede salir de la URL y no de acá
        // arriba), y es justo la que decide si la pestaña abre a tiempo o contra un server booteando.
        int wait = ServiceUrlOpener.WaitPort(resolved, port);
        UrlHint.Text = "→ " + resolved + "\n"
                     + (wait > 0 ? string.Format(Loc.T("Services.UrlHintWaits"), wait)
                                 : Loc.T("Services.UrlHintNoWait"));
        UrlHint.Foreground = OkBrush;
    }

    private static readonly System.Windows.Media.Brush MutedBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6E, 0x6E, 0x78));
    private static readonly System.Windows.Media.Brush OkBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7F, 0xB8, 0xD4));
    private static readonly System.Windows.Media.Brush WarnBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5, 0xA0, 0xA0));

    /// <summary>
    /// Muestra el comando REAL que se va a ejecutar. Sólo aparece si el comando usa tokens: para el
    /// 90% de los servicios (un `npm run dev` pelado) una línea que repite lo que acabás de tipear es
    /// ruido, y el ruido constante es lo que hace que después no leas el cartel que sí importa.
    /// </summary>
    private void UpdatePreview()
    {
        string command = CommandBox.Text.Trim();
        if (!CommandTokens.HasTokens(command))
        {
            PreviewText.Visibility = Visibility.Collapsed;
            return;
        }

        int.TryParse(PortBox.Text.Trim(), out int port);
        var result = CommandTokens.Expand(command, port, _previewIp, out string expanded);

        PreviewText.Visibility = Visibility.Visible;
        PreviewText.Text = "→ " + expanded + result switch
        {
            TokenResult.NoNetwork => "\n" + Loc.T("Services.PreviewNoIp"),
            TokenResult.NoPort => "\n" + Loc.T("Services.PreviewNoPort"),
            _ => "",
        };
    }

    /// <summary>
    /// Aviso en vivo de puerto tomado. Sólo informa: quién lo tiene y cuál es el primero libre. El
    /// bloqueo real vive en <see cref="Accept"/> — que el cartel no te frene mientras tipeás es lo
    /// que te deja llegar hasta el 3000 y corregirlo sin pelearte con el campo tecla por tecla.
    /// </summary>
    private void UpdateConflict()
    {
        if (_ports is null || !int.TryParse(PortBox.Text.Trim(), out int port) || port <= 0)
        {
            PortConflictText.Visibility = Visibility.Collapsed;
            return;
        }

        if (IsTemplate)
        {
            // Una plantilla choca si CUALQUIERA de sus instancias choca: se avisa la primera.
            var overrides = ParseOverrides(PortOverridesBox.Text, out _);
            if (FirstTemplateConflict(port, overrides) is not { } hit)
            {
                PortConflictText.Visibility = Visibility.Collapsed;
                return;
            }
            int freeBase = SuggestFreeBase(port, overrides);
            PortConflictText.Visibility = Visibility.Visible;
            PortConflictText.Text =
                string.Format(Loc.T("Services.PortTakenInstance"), hit.Worktree, hit.Owner.Port,
                              hit.Owner.Title, hit.Owner.ScopeLabel)
                + (freeBase > 0 ? "  " + string.Format(Loc.T("Services.PortFreeBaseHint"), freeBase) : "");
            return;
        }

        if (_ports.FindOwner(port, _editing) is not { } owner)
        {
            PortConflictText.Visibility = Visibility.Collapsed;
            return;
        }

        int free = _ports.SuggestFree(port);
        PortConflictText.Visibility = Visibility.Visible;
        PortConflictText.Text =
            string.Format(Loc.T("Services.PortTakenInline"), owner.Port, owner.Title, owner.ScopeLabel)
            + (free > 0 ? "  " + string.Format(Loc.T("Services.PortFreeHint"), free) : "");
    }

    // ── Plantilla por worktree ─────────────────────────────────────────────────

    private bool IsTemplate => PerWorktreeBox.IsChecked == true && _store is not null;

    /// <summary>Raíz tipeada, normalizada como la compara la detección.</summary>
    private string RootText => WorktreeCatalog.Normalize(RepoRootBox.Text);

    /// <summary>
    /// Números de instancia contra los que se valida la plantilla: los worktrees que HOY detecta
    /// git para la raíz tipeada (al menos wt0). Es la misma fuente que usa la expansión, así que lo
    /// que valida el diálogo es lo que después se levanta.
    /// </summary>
    private IReadOnlyList<int> TemplateNumbers => ServiceExpansion.NumbersFor(RootText);

    /// <summary>
    /// Muestra/oculta lo propio de la plantilla y cambia lo que SIGNIFICAN directorio y puerto. Los
    /// rótulos cambian con el checkbox porque el mismo campo dice dos cosas distintas: un "platform"
    /// pelado en el modo común sería un path roto, y en el de plantilla es exactamente lo correcto.
    /// </summary>
    private void UpdateTemplateUi()
    {
        bool template = IsTemplate;
        var vis = template ? Visibility.Visible : Visibility.Collapsed;
        RepoRootPanel.Visibility = vis;
        PortOverridesPanel.Visibility = vis;
        PerWorktreeHint.Text = Loc.T(template ? "Services.PerWorktreeHintOn" : "Services.PerWorktreeHintOff");
        WorkDirLabel.Text = Loc.T(template ? "Services.FldWorkDirRelative" : "Services.FldWorkDir");
        PortLabel.Text = Loc.T(template ? "Services.FldPortBase" : "Services.FldPort");

        if (template)
        {
            string root = RootText;
            if (root == "")
                RepoRootHint.Text = Loc.T("Services.RepoRootEmpty");
            else if (!Directory.Exists(root))
                RepoRootHint.Text = Loc.T("Services.RepoRootMissing");
            else
                RepoRootHint.Text = string.Format(Loc.T("Services.RepoRootDetected"),
                    string.Join(", ", WorktreeCatalog.Get(root).Select(w => $"wt{w.Number}")));
        }
        UpdateConflict();
    }

    /// <summary>Primer choque de puerto entre las instancias de la plantilla y el resto del catálogo.</summary>
    private (int Worktree, PortOwner Owner)? FirstTemplateConflict(int basePort, Dictionary<string, int>? overrides)
    {
        if (_ports is null) return null;
        var probe = new ServiceEntry { Port = basePort, PerWorktree = true, PortOverrides = overrides };
        foreach (var (n, port) in ServiceExpansion.ClaimedPorts(probe, TemplateNumbers))
            if (_ports.FindOwner(port, _editing) is { } owner)
                return (n, owner);
        return null;
    }

    /// <summary>Base libre para TODAS las instancias sin excepción (las excepciones son números fijos).</summary>
    private int SuggestFreeBase(int from, Dictionary<string, int>? overrides)
    {
        if (_ports is null) return 0;
        var offsets = TemplateNumbers
            .Where(n => overrides is null || !overrides.ContainsKey(n.ToString(CultureInfo.InvariantCulture)))
            .ToList();
        return _ports.SuggestFree(from, offsets, _editing);
    }

    /// <summary>"0=5178, 2=5190" ⇄ diccionario. Vacío = ninguna excepción.</summary>
    private static string FormatOverrides(Dictionary<string, int>? o) =>
        o is null ? "" : string.Join(", ", o.OrderBy(kv => int.TryParse(kv.Key, out int n) ? n : int.MaxValue)
                                             .Select(kv => $"{kv.Key}={kv.Value}"));

    private static Dictionary<string, int>? ParseOverrides(string text, out bool valid)
    {
        valid = true;
        var result = new Dictionary<string, int>();
        foreach (var part in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=');
            if (kv.Length != 2
                || !int.TryParse(kv[0].Trim().TrimStart('w', 'W', 't', 'T'), NumberStyles.None,
                                 CultureInfo.InvariantCulture, out int n)
                || !int.TryParse(kv[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                || port < 1 || port > 65535)
            {
                valid = false;
                continue;
            }
            result[n.ToString(CultureInfo.InvariantCulture)] = port;
        }
        return result.Count == 0 ? null : result;
    }

    /// <summary>
    /// Carga el primer puerto libre del catálogo a partir del que está tipeado (o desde el inicio del
    /// registro si está vacío). En una plantilla es la primera BASE cuyo base + N queda libre en
    /// todos los worktrees, el mismo cálculo que ya ofrecía el aviso de choque.
    /// </summary>
    private void SuggestPort()
    {
        if (_ports is null) return;
        int from = int.TryParse(PortBox.Text.Trim(), out int typed) && typed is > 0 and <= 65535 ? typed : 0;
        int free = IsTemplate
            ? SuggestFreeBase(from, ParseOverrides(PortOverridesBox.Text, out _))
            : _ports.SuggestFree(from, null, _editing);
        if (free <= 0) return;
        PortBox.Text = free.ToString(CultureInfo.InvariantCulture);
        PortBox.Focus();
        PortBox.SelectAll();
    }

    private static bool DirLooksValid(string path)
    {
        try { return Directory.Exists(path); }
        catch { return false; } // un path con caracteres inválidos tampoco es un directorio
    }

    /// <summary>Lo que el usuario dejó cargado. Sólo se lee si <c>ShowDialog</c> devolvió true.</summary>
    private ServiceEntry Result { get; set; } = new();

    private void Accept()
    {
        string portText = PortBox.Text.Trim();
        int port = 0;
        if (portText != "" && (!int.TryParse(portText, out port) || port < 1 || port > 65535))
        {
            MessageBox.Show(Loc.T("Services.InvalidPort"), Loc.T("Services.WindowTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool template = IsTemplate;
        Dictionary<string, int>? overrides = null;
        string workDir = WorkDirBox.Text.Trim();
        string root = RootText;
        if (template)
        {
            if (!TryValidateTemplate(root, ref workDir, out overrides)) return;
            if (port > 0 && FirstTemplateConflict(port, overrides) is { } hit)
            {
                ReportTemplateConflict(port, overrides, hit);
                return;
            }
        }

        // Un directorio que no existe se AVISA antes de guardar (caso real: el comando pegado en el
        // campo de directorio, que queda arriba). Se pregunta en vez de bloquear porque puede ser un
        // worktree que todavía no se creó; en una plantilla se mira en el integrador (wt0 = la raíz).
        if (workDir != "" && !DirLooksValid(template ? Path.Combine(root, workDir) : workDir)
            && MessageBox.Show(string.Format(Loc.T("Services.WorkDirMissingConfirm"), workDir),
                   Loc.T("Services.WindowTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning)
               != MessageBoxResult.Yes)
        {
            WorkDirBox.Focus();
            WorkDirBox.SelectAll();
            return;
        }

        // ⛔ UN PUERTO, UN DUEÑO — en TODO el catálogo (ver PortRegistry para el porqué del alcance).
        // Se bloquea acá y no se ofrece "guardar igual": un override que se puede clickear es una
        // regla que en la práctica no existe, y el choque que evita no se manifiesta al guardar sino
        // media hora después, cuando un server sirve la app del otro y el 🟢 dice que está todo bien.
        // El "no" viene siempre con el primer puerto libre a un Sí de distancia, para que acatar la
        // regla cueste un click y no una búsqueda a mano por el catálogo.
        if (!template && port > 0 && _ports?.FindOwner(port, _editing) is { } owner)
        {
            string msg = string.Format(Loc.T("Services.PortTaken"), port, owner.Title, owner.ScopeLabel);
            int free = _ports.SuggestFree(port);
            if (free > 0)
            {
                var answer = MessageBox.Show(
                    msg + "\n\n" + string.Format(Loc.T("Services.PortTakenUseFree"), free),
                    Loc.T("Services.WindowTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer == MessageBoxResult.Yes)
                {
                    PortBox.Text = free.ToString();
                    PortBox.Focus();
                    PortBox.SelectAll();
                }
            }
            else
            {
                MessageBox.Show(msg, Loc.T("Services.WindowTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        string title = TitleBox.Text.Trim();
        string command = CommandBox.Text.Trim();
        string url = UrlBox.Text.Trim();

        // Se BLOQUEA lo que no parece una dirección (con los tokens ya expandidos, así que
        // "localhost:{port}/x" con puerto cargado pasa). No se bloquea si quedó un token sin
        // resolver — ese caso ya lo canta el hint en rojo y puede ser un borrador a medio cargar —,
        // pero un "asdf" guardado silenciosamente sería una URL que nunca abre nada y que nadie
        // relaciona con lo que tipeó tres semanas atrás.
        if (url != "" && !UrlHelper.IsUrl(ServiceUrlOpener.Resolve(url, port))
            && !CommandTokens.HasTokens(url))
        {
            MessageBox.Show(Loc.T("Services.InvalidUrl"), Loc.T("Services.WindowTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Sin título no se puede identificar la fila en la lista. Caemos al comando (que es lo que
        // el servicio HACE) y, si tampoco hay, al puerto — mismo criterio de "autocompletar el título"
        // que traía el catálogo de puertos, para que nunca quede una fila anónima.
        if (title == "")
            title = command != "" ? command
                  : url != "" ? url
                  : port > 0 ? string.Format(Loc.T("Services.AutoTitle"), port)
                  : "";
        if (title == "")
        {
            MessageBox.Show(Loc.T("Services.NeedSomething"), Loc.T("Services.WindowTitle"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Result = new ServiceEntry
        {
            Title = title,
            Command = command,
            WorkDir = workDir,
            Port = port,
            Url = url,
            AutoStart = AutoStartBox.IsChecked, // null si quedó indeterminado → default por puerto
            // Sin comando los dos checkboxes están ocultos (y por ende intrascendentes) — se guardan
            // igual tal cual quedaron, sin forzarlos a false, para no perder la preferencia si el
            // usuario vuelve a cargar un comando más tarde.
            CloseOnExit = CloseOnExitBox.IsChecked == true,
            RunElevated = RunElevatedBox.IsChecked == true,
            PerWorktree = template || (_store is null && _initialPerWorktree),
            PortOverrides = template ? overrides : _store is null ? _initialOverrides : null,
        };

        // La raíz es del SCOPE, no de la entrada (ver ProjectData.RepoRoots): se anota acá, al
        // aceptar, porque es el único momento en que el usuario confirmó lo que tipeó. Cancelar no
        // toca nada. Destildar la plantilla NO borra la raíz: otras plantillas del scope la usan.
        if (template) _store!.SetRepoRoot(CurrentScopeKey, root);
        DialogResult = true;
    }

    /// <summary>
    /// Reglas de una plantilla al aceptar: raíz cargada, excepciones legibles y directorio RELATIVO.
    /// Un absoluto que cae DENTRO de la raíz se convierte solo (es lo que el usuario pegaría desde el
    /// Explorer); uno de afuera se rechaza, porque no hay forma de resolverlo en los otros worktrees.
    /// </summary>
    private bool TryValidateTemplate(string root, ref string workDir, out Dictionary<string, int>? overrides)
    {
        overrides = ParseOverrides(PortOverridesBox.Text, out bool valid);
        if (root == "")
        {
            Warn(Loc.T("Services.ErrRepoRootRequired"));
            RepoRootBox.Focus();
            return false;
        }
        if (!valid)
        {
            Warn(Loc.T("Services.ErrPortOverrides"));
            PortOverridesBox.Focus();
            return false;
        }
        if (Path.IsPathRooted(workDir))
        {
            string full = WorktreeCatalog.Normalize(workDir);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) workDir = "";
            else if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                workDir = full[(root.Length + 1)..];
            else
            {
                Warn(string.Format(Loc.T("Services.ErrWorkDirOutsideRoot"), workDir));
                WorkDirBox.Focus();
                return false;
            }
            WorkDirBox.Text = workDir;
        }
        return true;
    }

    private void ReportTemplateConflict(int basePort, Dictionary<string, int>? overrides,
                                        (int Worktree, PortOwner Owner) hit)
    {
        string msg = string.Format(Loc.T("Services.PortTakenInstanceMsg"), hit.Owner.Port, hit.Worktree,
                                   hit.Owner.Title, hit.Owner.ScopeLabel);
        int free = SuggestFreeBase(basePort, overrides);
        if (free <= 0) { Warn(msg); return; }

        var answer = MessageBox.Show(
            msg + "\n\n" + string.Format(Loc.T("Services.PortTakenUseFreeBase"), free),
            Loc.T("Services.WindowTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        PortBox.Text = free.ToString();
        PortBox.Focus();
        PortBox.SelectAll();
    }

    private static void Warn(string text) =>
        MessageBox.Show(text, Loc.T("Services.WindowTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);

    /// <summary>
    /// Muestra el editor modal. Devuelve la entrada cargada, o null si se canceló.
    /// <paramref name="initial"/> null = alta; con valor = edición (los campos vienen pre-cargados).
    /// Ojo: <paramref name="initial"/> tiene que ser la entry VIVA de la pool, no una copia — el
    /// registro de puertos la excluye por referencia para que la edición no se choque consigo misma.
    /// </summary>
    /// <remarks>
    /// <paramref name="store"/> + <paramref name="scopeKey"/> habilitan la plantilla por worktree (la
    /// raíz del repo es del scope). <paramref name="instanceCount"/> &gt; 0 = se está editando una
    /// plantilla: el diálogo lo dice arriba, porque guardar cambia TODAS sus instancias a la vez.
    /// </remarks>
    public static ServiceEntry? Show(Window owner, string header, string scope,
                                     ServiceEntry? initial = null, PortRegistry? ports = null,
                                     ProjectStore? store = null, string? scopeKey = null)
    {
        var dlg = new ServiceEditWindow(header, scope, initial ?? new ServiceEntry(), ports, initial,
                                        store, scopeKey)
        {
            Owner = owner,
        };
        if (initial is { PerWorktree: true } && store is not null && scopeKey is not null)
        {
            var numbers = ServiceExpansion.NumbersFor(store.GetRepoRoot(scopeKey));
            dlg.ScopeText.Text = scope + "\n" + string.Format(Loc.T("Services.TemplateAppliesTo"),
                numbers.Count, string.Join(", ", numbers.Select(n => $"wt{n}")));
        }
        return dlg.ShowDialog() == true ? dlg.Result : null;
    }

    /// <summary>
    /// Alta con elección de scope (gemelo de <see cref="VariableEditWindow.ShowNew"/>). Devuelve el
    /// servicio y la key de scope ELEGIDA, o null si se canceló. Sin <paramref name="store"/> no hay
    /// combos y el scope devuelto es <paramref name="scopeKey"/> tal cual.
    /// </summary>
    public static (ServiceEntry Entry, string ScopeKey)? ShowNew(Window owner, string header,
        ProjectStore? store, string scopeKey, string scopeLabel, PortRegistry? ports = null)
    {
        var dlg = new ServiceEditWindow(header, scopeLabel, new ServiceEntry(), ports, editing: null,
                                        store, scopeKey, pickScope: true) { Owner = owner };
        if (dlg.ShowDialog() != true) return null;
        return (dlg.Result, dlg._picker?.ScopeKey ?? scopeKey);
    }
}
