using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using AmpzDesktopBooster.Apps;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Interop;
using AmpzDesktopBooster.Persistence;
using AmpzDesktopBooster.Services;
using AmpzDesktopBooster.Services.Localization;
using AmpzDesktopBooster.Services.Tasks;

namespace AmpzDesktopBooster.Hotkeys;

/// <summary>
/// Conecta los hotkeys del hook con sus acciones. Navegación de virtual desktops POR NOMBRE
/// (Numpad físico con NumLock OFF), espacios por desk, y el playbooker.
///
/// Mapeo (igual que el legacy ampzWinTunner.ahk líneas 1289-1314, 3760, 3905-3906):
///   Win+Numpad 1..9  → el desk que TENGA esa tecla asignada, sea del catálogo FIJO (Escritorios) o
///                      uno DINÁMICO abierto por el launcher (ver DeskLauncher). Defaults: 1/2/3 →
///                      MAIN / CONSOLES / MISCS · 4..9 quedan libres para los desks dinámicos.
///   Win+Shift+(nav)  → mandar ventana activa ahí + seguir
///   Win+NumpadEnter  → LAUNCHER: crea/reutiliza el desk de un espacio+contexto (o lo cierra, en re-press)
///   Win+NumpadMult   → Variables del espacio/global (Paths Manager) — re-press dispara el predeterminado
///   Win+Shift+NumpadMult → Servicios del espacio/contexto/global — re-press levanta lo que falte
///   Win+NumpadAdd    → Buscador de conceptos de la biblioteca de conocimiento (ConceptLookupWindow)
///   Win+Shift+NumpadAdd → Playbooker (jugar una biblioteca de conocimiento; ver PlaybookWindow)
///   Win+NumpadDiv    → Notes
///   Win+Shift+NumpadDiv → Credenciales del espacio/contexto/global (CredentialsWindow)
///   Win+NumpadSub    → Send-window picker (mandar la ventana activa a un desk elegido; con Shift, igual)
///
/// Corre headless: el feedback visual lo dispara el DesktopChangeListener, no este router.
/// </summary>
public sealed class HotkeyRouter
{
    private readonly DesktopService _desktops;
    // El catálogo de escritorios: de acá sale el mapa tecla → desk. Es la MISMA instancia que edita
    // la ventana de config, así que reasignar un atajo tiene efecto al instante, sin reiniciar.
    private readonly DesktopConfig _deskConfig;
    // Registro de escritorios DINÁMICOS (espacio+contexto del launcher). Ver DeskLauncher/DynamicDeskStore.
    private readonly DynamicDeskStore _dynamicDesks;
    private readonly ProjectStore _projects;
    private readonly AppsConfig _apps;
    private readonly PinStore _pins;
    private readonly RestrictionStore _restrictions;
    private readonly AppShortcutStore _shortcuts;
    private readonly Action _refreshCurrentDesk;
    private readonly TaskSessionStore _taskSession;
    private readonly Action _refreshTaskWidget;

    // Ventana de variables actualmente abierta (para el "re-press dispara el predeterminado").
    // Guardamos también el desk con el que se abrió: el re-press solo dispara el predeterminado si
    // seguís en ESE desk. Si navegaste de desk con Variables abierta, el contexto (pool de espacio
    // o global) cambió → cerramos la vieja y abrimos la del desk actual, en vez de disparar el path
    // del desk viejo. Mismo criterio desk-aware que _taskWindow/_taskWindowDeskIdx (ver abajo).
    //
    // ⚠ "El desk con el que se abrió" es su GUID, no su ÍNDICE (ver SameDesk): los índices se
    // corren cuando se borra un escritorio dinámico, y otro desk hereda el número. Con el índice
    // solo, el re-press en ESE otro desk tomaba la ventana vieja por propia. El índice se guarda
    // igual, de respaldo para cuando el shell no da un GUID.
    private ProjectPathsWindow? _pathsWindow;
    private int _pathsWindowDeskIdx;
    private Guid _pathsWindowDeskId;
    // Ventana de notas abierta (instancia única — re-press la trae al frente).
    private ProjectNotesWindow? _notesWindow;
    private int _notesWindowDeskIdx = -1; // el desk para el que se abrió: sus notas son las de ESE scope
    private Guid _notesWindowDeskId;
    // Gestor de credenciales abierto (Win+Shift+Numpad /). Instancia única y DESK-AWARE como
    // Variables: su contenido es el scope del desk donde se abrió, así que el re-press en ESE desk
    // la trae al frente y desde otro la reemplaza por la de ahí (mismo GUID + índice de respaldo).
    private CredentialsWindow? _credentialsWindow;
    private int _credentialsWindowDeskIdx = -1;
    private Guid _credentialsWindowDeskId;
    // Picker de tareas abierto (instancia única — re-press DESASIGNA la tarea del desk y cierra).
    // Guardamos también el desk con el que se abrió: el re-press desasigna ESE, no el current (por si
    // navegaste de desk con el picker abierto — la tarea visible es la del desk donde lo abriste).
    private TaskPickerWindow? _taskWindow;
    private int _taskWindowDeskIdx;
    // Shortcuts Helper abierto (instancia única — re-press de Win+/ la cierra).
    private ShortcutsHelperWindow? _shortcutsWindow;
    // Picker de Hz abierto (Win+F12). Instancia única: re-press cicla; soltar Win aplica.
    private HzWindow? _hzWindow;
    // Launcher de Win+NumpadEnter: paso 1 (espacio) y/o paso 2 (contexto), nunca los dos a la vez —
    // el setter se cierra apenas encadena el picker (ver ProjectSetterWindow.StageChanged). El
    // re-press con CUALQUIERA de los dos abierto cierra el launcher (y el desk actual, si es dinámico).
    private ProjectSetterWindow? _setterWindow;
    private ModulePickerWindow? _moduleWindow;
    // Popup de SERVICIOS abierto (Win+Shift+Numpad*). Instancia única y DESK-AWARE, igual que Variables: el
    // re-press sólo "levanta lo que falta" si seguís en el MISMO desk con el que se abrió — si
    // navegaste, el scope cambió y disparar los servicios del desk viejo sería justo el bug.
    // (Antes era scope GLOBAL y no dependía del desk: eso era el catálogo de puertos, no los servicios.)
    private ServicesWindow? _servicesWindow;
    private int _servicesWindowDeskIdx;

    /// <summary>
    /// Marca de "este Close lo pedí YO después de lanzar", para distinguirlo del cierre del usuario.
    /// El re-press lanza y CIERRA (la ventana ya cumplió: no hay nada que mirar mientras arrancan las
    /// terminales), y ese cierre automático NO debe borrar la memoria del arranque grupal.
    /// </summary>
    private bool _servicesAutoClosing;

    /// <summary>
    /// Servicios SIN puerto que el arranque grupal ya disparó. Vive ACÁ y no en la ventana porque la
    /// ventana ahora muere en cada re-press: un set por-ventana no recordaría nada y machacar el
    /// atajo te apilaría un `queue:work` por pulsación. Se limpia cuando el cierre lo pedís VOS o
    /// cuando cambiás de desk (otro scope) — ver <see cref="ShowServices"/>.
    /// </summary>
    private readonly HashSet<string> _servicesGroupLaunched = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Abre la Config (Win+NumpadDel). Lo inyecta <c>App</c> —mismo patrón que <c>BarWindow.OpenConfig</c>—
    /// porque la instancia única de la ventana vive allá: el router no la crea ni la conoce.
    /// </summary>
    public Action? OpenConfig { get; set; }

    /// <summary>
    /// Abre o trae al frente el playbooker (Win+Shift+Numpad+; nunca lo cierra). Lo inyecta <c>App</c>, igual
    /// que <see cref="OpenConfig"/>: la instancia única y la biblioteca de conocimiento viven allá, y
    /// el router no tiene por qué conocer ese dominio para rutear una tecla.
    /// </summary>
    public Action? ShowPlaybook { get; set; }

    /// <summary>
    /// Abre el buscador de conceptos (Win+Numpad+) o, si ya está abierto, lo CIERRA (toggle, como el
    /// Shortcuts Helper). Lo inyecta <c>App</c> por lo mismo que <see cref="ShowPlaybook"/>: la base de
    /// conocimiento vive allá y el router sólo rutea la tecla.
    /// </summary>
    public Action? ToggleConceptLookup { get; set; }

    // Virtual-keys de las F que ruteamos (F1..F12 = 0x70..0x7B; backtick = 0xC0; barra /? = 0xBF).
    // F7 (Pin Manager) y F8 (Restricciones) SE QUITARON: eran popups de gestión compleja que hoy
    // viven mejor en la Config (pestañas Anclajes y Protecciones). Esas teclas quedan libres.
    private const int VK_F1 = 0x70, VK_F2 = 0x71, VK_F3 = 0x72, VK_F5 = 0x74, VK_F6 = 0x75,
                      VK_F9 = 0x78, VK_F11 = 0x7A, VK_F12 = 0x7B,
                      VK_OEM_3 = 0xC0, VK_OEM_2 = 0xBF;

    public HotkeyRouter(HotkeyService hotkeys, DesktopService desktops, DesktopConfig deskConfig,
        DynamicDeskStore dynamicDesks, ProjectStore projects,
        AppsConfig apps, PinStore pins, RestrictionStore restrictions, AppShortcutStore shortcuts,
        Action refreshCurrentDesk, TaskSessionStore taskSession, Action refreshTaskWidget)
    {
        _desktops = desktops;
        _deskConfig = deskConfig;
        _dynamicDesks = dynamicDesks;
        _projects = projects;
        // Notas vive abierta mientras se reorganiza el catálogo desde la Config. Si un scope está por
        // moverse o desaparecer, se CIERRA antes: guarda sola en Closing, así lo tipeado queda bajo
        // la key que todavía existe y viaja con ella (ver ProjectStore.ScopeKeysChanging). Dejarla
        // abierta era escribir después bajo la key vieja — la nota partida en dos y un scope
        // borrado que resucita. Es además lo que pasaba siempre: antes se cerraba al perder el foco.
        // Credenciales, por lo mismo: sus filas apuntan a keys de scope que están por moverse, y un
        // editar/borrar después actuaría sobre una key que ya no existe (el store diría "no está").
        _projects.ScopeKeysChanging += () =>
        {
            _notesWindow?.Close();
            _credentialsWindow?.Close();
        };
        _apps = apps;
        _pins = pins;
        _restrictions = restrictions;
        _shortcuts = shortcuts;
        _refreshCurrentDesk = refreshCurrentDesk;
        _taskSession = taskSession;
        _refreshTaskWidget = refreshTaskWidget;
        hotkeys.HotkeyFired += OnHotkeyFired;
        hotkeys.WinFunctionKey += OnWinFunctionKey;
        hotkeys.WinReleased += OnWinReleased;
    }

    /// <summary>
    /// Se soltó la Win. Si el picker de Hz está abierto, aplica la opción seleccionada (flujo
    /// Alt+Tab: mantener Win, ciclar con F12, soltar para aplicar). Diferido al Dispatcher porque
    /// corre dentro del callback del hook, que no se puede bloquear.
    /// </summary>
    private void OnWinReleased()
    {
        if (_hzWindow is null) return; // nada que aplicar → no agendamos trabajo de UI en cada tap de Win
        Application.Current.Dispatcher.BeginInvoke(() => _hzWindow?.ApplySelected());
    }

    private void OnWinFunctionKey(int vk, bool shift)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            switch (vk)
            {
                case VK_F1:    QuickActions.OpenMediaTaggerInExplorerPath(); break;
                case VK_F2:    ShowAbrirCon();                          break;
                case VK_F3:    new EnvVarsWindow().ShowFocused();       break;
                case VK_F5:    new DockerWindow().ShowFocused();        break;
                case VK_F6:    TogglePinCurrent();                      break;
                case VK_F9:    ShowWhitelistPicker();                   break;
                case VK_F11:   QuickActions.OpenDownloads(_desktops);   break;
                case VK_F12:   ShowOrCycleHz();                         break;
                case VK_OEM_3: QuickActions.OpenTerminalInExplorerPath(); break;
                case VK_OEM_2: ToggleShortcutsHelper();                 break;
            }
        });
    }

    // ── Pins (Win+F6 toggle; la gestión completa vive en Config → Anclajes) ──────

    private void TogglePinCurrent()
    {
        IntPtr hwnd = WindowMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return;
        string proc = WindowMethods.ProcessNameOf(hwnd);
        if (proc == "") return;

        if (_pins.IsBlocked(proc))
        {
            MessageBox.Show(string.Format(Loc.T("Router.CannotPin"), proc), Loc.T("Router.PinTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_pins.TryGet(proc, out string pinnedTo))
        {
            // pinnedTo YA es el nombre del desk anclado (el store es por nombre).
            if (MessageBox.Show(string.Format(Loc.T("Router.UnpinConfirm"), proc, pinnedTo), Loc.T("Router.UnpinTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _pins.Unpin(proc);
                Toasts.Unpinned(proc, pinnedTo);
            }
        }
        else
        {
            // Anclamos por NOMBRE del desk actual, no por su índice (que cambia al reordenar).
            string deskName = _desktops.GetName(_desktops.Current);
            if (MessageBox.Show(string.Format(Loc.T("Router.PinConfirm"), proc, deskName), Loc.T("Router.PinTitle"),
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _pins.Pin(proc, deskName);
                Toasts.Pinned(proc, deskName);
            }
        }
    }

    // ── Restricciones (Win+F9 permitir app; proteger/whitelist viven en Config → Protecciones) ──

    private void ShowWhitelistPicker()
    {
        // Capturar la app activa ANTES de abrir la ventana (si no, el foreground pasa a ser ésta).
        IntPtr hwnd = WindowMethods.GetForegroundWindow();
        string proc = WindowMethods.ProcessNameOf(hwnd);
        if (proc == "")
        {
            MessageBox.Show(Loc.T("Router.CannotIdentifyApp"), Loc.T("Router.AllowAppTitle"),
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var w = new WhitelistPickerWindow(_restrictions, _desktops, proc, hwnd);
        w.ShowFocused();
    }

    private void ShowSendWindowPicker()
    {
        // Capturar la ventana activa ANTES de abrir el picker.
        IntPtr hwnd = WindowMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return;
        string title = WindowMethods.GetActiveWindowTitle();
        var w = new SendWindowPickerWindow(_desktops, _taskSession, hwnd, title);
        w.ShowFocused();
    }

    /// <summary>
    /// Win+F12: picker de Hz estilo Alt+Tab. Primera pulsación abre el diálogo con la selección ya
    /// puesta en la frecuencia SIGUIENTE a la actual; re-presionar (sin soltar Win) cicla entre las
    /// opciones. El "aplicar al soltar Win" lo dispara OnWinReleased. Instancia única.
    /// </summary>
    private void ShowOrCycleHz()
    {
        if (_hzWindow is not null)
        {
            _hzWindow.CycleNext();
            return;
        }
        _hzWindow = new HzWindow();
        _hzWindow.Closed += (_, _) => _hzWindow = null;
        _hzWindow.ShowFocused();
    }

    private void ShowAbrirCon()
    {
        // Igual que Win+`: ignora las carpetas seleccionadas y trabaja sobre la RUTA ACTUAL del
        // Explorer (una sola). Antes usaba GetTargetPaths (una entrada por carpeta marcada).
        var targets = new[] { ExplorerContext.GetCurrentTargetPath() };
        var w = new AbrirConWindow(targets, _apps);
        w.ShowFocused();
    }

    // ── Shortcuts Helper (Win+/) ─────────────────────────────────────────────────

    private void ToggleShortcutsHelper()
    {
        // Re-press con el panel abierto → cerrar (toggle), igual que el legacy.
        if (_shortcutsWindow is not null)
        {
            _shortcutsWindow.Close();
            return;
        }

        // Capturar la app activa ANTES de abrir: una vez abierto, el foreground pasa a ser el panel.
        IntPtr hwnd = WindowMethods.GetForegroundWindow();
        string proc = WindowMethods.ProcessNameOf(hwnd);
        string title = WindowMethods.GetActiveWindowTitle();
        if (proc == "AmpzDesktopBooster.exe") { proc = ""; title = ""; } // no nos mostramos a nosotros mismos

        _shortcutsWindow = new ShortcutsHelperWindow(_shortcuts, proc, title);
        _shortcutsWindow.Closed += (_, _) => _shortcutsWindow = null;
        _shortcutsWindow.ShowFocused();
    }

    private void OnHotkeyFired(object? sender, HotkeyEventArgs e)
    {
        // El callback del hook no se puede bloquear y abrir ventanas/cambiar desktop mueve el foco:
        // diferimos al Dispatcher para correr cuando el callback ya retornó.
        Application.Current.Dispatcher.BeginInvoke(() => Route(e));
    }

    private void Route(HotkeyEventArgs e)
    {
        // Sin Win no hay atajos de numpad (HotkeyService ya no los emite; el guard queda por si vuelve).
        if (!e.WinDown)
            return;

        // ── Win + … ──
        switch (e.Key)
        {
            // Win+(Shift+)Numpad− → send-window picker. El playbooker vivió un tiempo en Win+Shift+Numpad−
            // y se mudó a Win+Shift+Numpad+ (2026-12, a pedido del usuario): sin guard de Shift, el
            // combo con Shift vuelve a caer acá, como antes de esa mudanza.
            case NumpadKey.Subtract: ShowSendWindowPicker();  return; // Win+NumpadSub (antes Win+NumpadDel)
            case NumpadKey.Enter:    ShowProjectSetter();     return; // launcher: abre/cierra desks dinámicos
            // Win+NumpadDot (contexto en el desk actual) SE RETIRÓ con los escritorios dinámicos: el
            // contexto ahora se elige UNA vez, en el paso 2 del launcher, al crear el desk — no hay
            // "el mismo desk, otro contexto" porque cada par espacio+contexto ES su propio desk.
            // La tecla quedó libre y hoy abre la CONFIG (o la trae al frente si ya está abierta):
            // era la única superficie grande de la app a la que sólo se llegaba con el mouse (tray).
            case NumpadKey.Decimal:  OpenConfig?.Invoke();    return; // Win+NumpadDel/Dot
            // Shift ANTES que el case pelado (mismo motivo que el Divide de abajo). Servicios vivía en
            // Win+Numpad+ y se mudó acá para dejarle esa tecla —la más cómoda del lado derecho— al
            // buscador de conceptos, que se usa mucho más seguido.
            case NumpadKey.Multiply when e.Shift: ShowServices(); return; // Win+Shift+Numpad*
            case NumpadKey.Multiply: ShowProjectPaths();      return;
            // Shift ANTES que el case pelado: el switch no miraba Shift, así que Win+Shift+/ abría Notas
            // por duplicado. Win+Shift+(dígito) sigue siendo "mandar ventana", eso es navegación abajo.
            case NumpadKey.Divide when e.Shift: ShowCredentials(); return;
            case NumpadKey.Divide:   ShowProjectNotes();      return;
            // Win+Shift+Numpad+ → playbooker (antes Win+Shift+Numpad−, y antes NumpadClear pelado).
            case NumpadKey.Add when e.Shift: ShowPlaybook?.Invoke(); return;
            case NumpadKey.Add:      ToggleConceptLookup?.Invoke(); return; // Win+Numpad+ (buscador de conceptos)
            case NumpadKey.D0:       ShowTaskPicker();        return; // Win+NumpadInsert (scancode 0x52)
        }

        // ── Navegación: la tecla resuelve un desk del catálogo ──
        int target = ResolveTargetDesk(e.Key);
        if (target < 0)
            return;

        if (e.Shift)
        {
            // Guard de protección: si el desk destino está restringido y la app activa no está en su
            // whitelist, NEGAMOS el envío y avisamos por toast. Sin esto, el WindowGovernor rebotaría
            // la ventana al refugio al entrar igual — pero rebotar DESPUÉS (verla saltar y volver) es
            // confuso; mejor prevenir de entrada y explicar el motivo.
            if (!CanSendForegroundTo(target, out string proc, out string deskName))
            {
                Toasts.SendBlockedByRestriction(proc, deskName);
                return;
            }
            IntPtr hwnd = WindowMethods.GetForegroundWindow();
            if (hwnd != IntPtr.Zero && _desktops.Current != target)
                _desktops.SendWindowTo(hwnd, target, follow: true);
        }
        else
        {
            // Apretar la tecla del desk donde YA estás no hace nada (GoTo es no-op ahí). Acá vivió
            // un "re-press → volver al desk anterior" (ping-pong tipo Alt+Tab) que se RETIRÓ a
            // pedido del usuario: una tecla que a veces te lleva a SU desk y a veces a otro termina
            // sacándote de donde querías estar cuando la apretás de más. No lo reintroduzcas.
            _desktops.GoTo(target);
        }
    }

    /// <summary>
    /// Tecla del numpad → ÍNDICE del escritorio destino. -1 si esa tecla no tiene desk asignado.
    ///
    /// ⚠ ESTE ERA EL BUG (no lo vuelvas a un switch de literales). Antes acá había un
    /// <c>switch { D1 => "MAIN", D2 => "CONSOLES", ... }</c> hardcodeado: el atajo apuntaba a un
    /// STRING escrito en el código, no a un escritorio. Renombrabas el desk desde la config, el
    /// rename funcionaba perfecto… y la tecla quedaba buscando un nombre que ya no existía →
    /// FindByNameFragment devolvía -1 y la tecla no hacía NADA, sin un solo aviso.
    ///
    /// Ahora la tecla la posee la ENTRADA del catálogo y sobrevive al renombre. Se resuelve primero
    /// por nombre (la identidad del desk sigue siendo su nombre, igual que pins y protecciones) y,
    /// si ese nombre no aparece en el sistema —lo renombraron por FUERA de la app, desde Windows—,
    /// caemos a la POSICIÓN en el catálogo, que es el índice real del desktop garantizado por el
    /// bootstrapper. Así el atajo aguanta las dos formas de renombrar.
    /// </summary>
    private int ResolveTargetDesk(NumpadKey key)
    {
        // Primero los desks DINÁMICOS: sus teclas se reparten en caliente (ver DeskLauncher.Open) y
        // nunca pisan a las del catálogo fijo, pero SÍ pueden ser las únicas dueñas de un 4..9 hoy —
        // sin este chequeo, la tecla de un espacio abierto no navegaría a ningún lado.
        var dyn = _dynamicDesks.ByKey(key);
        if (dyn is { } d) return d.Index;

        var entry = _deskConfig.ByKey(key);
        if (entry is null) return -1;

        int byName = _desktops.FindByNameFragment(entry.Name);
        if (byName >= 0) return byName;

        int byPosition = _deskConfig.Managed.IndexOf(entry);
        return byPosition >= 0 && byPosition < _desktops.Count ? byPosition : -1;
    }

    /// <summary>
    /// ¿Se puede mandar la ventana activa a ese desk? Si está PROTEGIDO chequea la whitelist. Las
    /// exentas (sistema + la propia app) y las whitelisteadas pasan; mismo criterio que WindowGovernor.
    /// true = se puede enviar; si devuelve false, <paramref name="proc"/> y <paramref name="deskName"/>
    /// traen el motivo para el toast.
    /// </summary>
    private bool CanSendForegroundTo(int idx, out string proc, out string deskName)
    {
        proc = ""; deskName = "";
        if (idx < 0) return true;

        deskName = _desktops.GetName(idx);
        if (!_restrictions.IsRestricted(deskName)) return true; // desk libre → sin restricción

        IntPtr hwnd = WindowMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return true; // sin ventana real, no hay nada que negar
        proc = WindowMethods.ProcessNameOf(hwnd);

        // Exentas y whitelisteadas pasan; cualquier otra cosa se niega.
        return proc == "" || _restrictions.IsExempt(proc) || _restrictions.IsWhitelisted(deskName, proc);
    }

    /// <summary>
    /// Win+NumpadEnter, ahora un LAUNCHER usable desde CUALQUIER desk (ya no exige rol Espacio: los
    /// desks de espacio ya no son un set fijo — este atajo es lo único que los crea). Primera
    /// pulsación abre el picker de espacio (que encadena el de contexto); re-press con cualquiera de
    /// los dos abierto CIERRA el launcher y, si el desk donde estás parado es uno DINÁMICO, lo borra
    /// (fallback = el refugio). En un desk fijo el re-press sólo cierra el launcher, con un toast.
    /// </summary>
    private void ShowProjectSetter()
    {
        if (_setterWindow is not null || _moduleWindow is not null)
        {
            _setterWindow?.Close();
            _moduleWindow?.Close();
            _setterWindow = null;
            _moduleWindow = null;

            int idx = _desktops.Current;
            if (!DeskCatalog.IsSpace(_desktops.GetName(idx), idx) || !DeskLauncher.Close(_desktops, _dynamicDesks, idx))
            {
                Toasts.NotHere(Loc.T("Launcher.CloseNotDynamic"), Loc.T("Launcher.CloseNotDynamicHint"));
                return;
            }
            _refreshCurrentDesk();
            return;
        }

        _setterWindow = new ProjectSetterWindow(_projects, _dynamicDesks, CompleteLauncher);
        // Cuando el setter encadena el picker de contexto, la ventana "activa" del launcher pasa a
        // ser ESA — hay que seguir sabiendo cuál cerrar ante un re-press.
        _setterWindow.StageChanged += w =>
        {
            _setterWindow = null;
            _moduleWindow = w as ModulePickerWindow;
            if (_moduleWindow is not null)
                _moduleWindow.Closed += (_, _) => _moduleWindow = null;
        };
        _setterWindow.Closed += (_, _) => _setterWindow = null;
        _setterWindow.ShowFocused();
    }

    /// <summary>
    /// Espacio+contexto ya elegidos (paso 1 + paso 2 del launcher) → le pasa la posta a
    /// <see cref="DeskLauncher"/>: dedupe, reparto de tecla, creación del desk, sesión y salto (ya
    /// sin auto-arranque de servicios, ver DeskLauncher.Open). Sin tecla libre no crea nada y avisa por qué.
    /// </summary>
    private void CompleteLauncher(string project, string module)
    {
        _setterWindow = null;
        _moduleWindow = null;

        var result = DeskLauncher.Open(_desktops, _projects, _deskConfig, _dynamicDesks, project, module, out _);
        if (result == LauncherOpenResult.NoFreeKey)
        {
            Toasts.NotHere(Loc.T("Launcher.NoFreeKey"), Loc.T("Launcher.NoFreeKeyHint"));
            return;
        }
        _refreshCurrentDesk();
    }

    /// <summary>
    /// ¿El escritorio de ahora es el MISMO para el que se abrió la ventana? Por GUID, que es la
    /// identidad que sobrevive a que los índices se corran. Sólo si falta alguno de los dos GUID (el
    /// shell no lo dio) cae al índice, que es lo que se comparaba antes. Pura, para poder probarla.
    /// </summary>
    internal static bool SameDesk(Guid openedId, int openedIdx, Guid currentId, int currentIdx) =>
        openedId != Guid.Empty && currentId != Guid.Empty ? openedId == currentId : openedIdx == currentIdx;

    private void ShowProjectPaths()
    {
        int idx = _desktops.Current;

        // Re-press con la ventana abierta → dispara el predeterminado (no abre otra). Como el legacy.
        // PERO solo si seguís en el desk donde se abrió: el predeterminado pertenece al CONTEXTO de
        // ese desk (pool de espacio vs global). Si cambiaste de desk con Variables abierta, disparar
        // el path del desk viejo es justo el bug (FireDefault del contexto equivocado) → en ese caso
        // cerramos la vieja y reabrimos para el desk actual más abajo.
        if (_pathsWindow is not null && SameDesk(_pathsWindowDeskId, _pathsWindowDeskIdx, _desktops.IdOf(idx), idx))
        {
            _pathsWindow.FireDefault();
            return;
        }
        // Quedó abierta en OTRO desk → descartarla (Close dispara el handler que limpia _pathsWindow).
        _pathsWindow?.Close();

        string name = _desktops.GetName(idx);
        // Herencia de tres niveles: pool primaria (contexto, espacio o global) + las HEREDADAS de
        // solo-lectura que se anexan debajo — el espacio padre (sólo si estás en un contexto) y la
        // global. Ambas salen null en scope global: ahí la global YA es la primaria.
        var pool = _projects.ResolvePoolWithGlobal(name, idx, out var globalPool, out var parentPool);

        // Toggle "todos los espacios" (F4 / botón): todas las pools de espacio MENOS la primaria
        // actual (ya se ve arriba) — la global tampoco, que se anexa por su cuenta. Read-only en la
        // ventana. En scope global pool.Label == "Global" (no es key de espacio) → se ven todos.
        // También excluimos el PADRE: ya se ve anexado arriba como sección heredada, listarlo otra vez
        // en "todos los espacios" sería la misma variable dos veces en la misma pantalla.
        var others = _projects.GetAllProjectPools()
            .Where(p => !string.Equals(p.Label, pool.Label, StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(p.Label, parentPool?.Label, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // El scope (y el del padre) viajan aparte de las pools: el PREDETERMINADO ya no vive en la
        // entrada sino en el scope, así que la ventana necesita saber DÓNDE anotar el que marques.
        _pathsWindow = new ProjectPathsWindow(pool, name, globalPool: globalPool,
                                              otherProjectPools: others, parentPool: parentPool,
                                              store: _projects,
                                              scopeKey: _projects.ResolveScopeKey(name, idx),
                                              parentScopeKey: _projects.ResolveParentScopeKey(name, idx));
        _pathsWindowDeskIdx = idx; // recordamos el desk: el re-press solo cuenta si seguís acá
        _pathsWindowDeskId = _desktops.IdOf(idx);
        _pathsWindow.Closed += (_, _) => _pathsWindow = null;
        _pathsWindow.ShowFocused();
    }

    /// <summary>
    /// Win+Shift+Numpad / → credenciales del scope del desk (contexto, espacio o global) con lo
    /// heredado debajo. Re-press en el MISMO desk la trae al frente (no hay "acción por defecto" que
    /// disparar: copiar una contraseña sin mirarla sería el atajo más peligroso de la app). Desde OTRO
    /// desk cierra la vieja y abre la de éste: mostrar las credenciales del desk anterior como si
    /// fueran las tuyas es justo el error de contexto que el scope por desk vino a evitar.
    /// Mismo trato que Notas en el re-press: la restaura si estaba minimizada y, si quedó en otro
    /// escritorio, la muda a éste en vez de dejar que activarla te haga saltar.
    /// </summary>
    private void ShowCredentials()
    {
        int idx = _desktops.Current;
        if (_credentialsWindow is not null
            && SameDesk(_credentialsWindowDeskId, _credentialsWindowDeskIdx, _desktops.IdOf(idx), idx))
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(_credentialsWindow).Handle;
            int home = _desktops.GetWindowDesktop(hwnd);
            if (home >= 0 && home != idx) _desktops.SendWindowTo(hwnd, idx, follow: false);
            WindowActivation.CloseEphemeralWindows(_credentialsWindow);
            _credentialsWindow.BringToFront();
            return;
        }
        _credentialsWindow?.Close();

        string name = _desktops.GetName(idx);
        _credentialsWindow = new CredentialsWindow(_projects, name,
                                                   _projects.ResolveScopeKey(name, idx),
                                                   _projects.ResolveParentScopeKey(name, idx));
        _credentialsWindowDeskIdx = idx;
        _credentialsWindowDeskId = _desktops.IdOf(idx);
        // Captura LOCAL: el Close de la vieja (arriba) corre su Closed DESPUÉS de que ya asignamos la
        // nueva; sin comparar por referencia, ese handler pondría en null a la recién abierta.
        var opened = _credentialsWindow;
        opened.Closed += (_, _) => { if (ReferenceEquals(_credentialsWindow, opened)) _credentialsWindow = null; };
        // Ventana de trabajo largo como Notas (pedido del usuario: se consulta mientras se trabaja en
        // otra cosa): no Topmost, minimizable, NO se cierra al perder el foco. Minimizarla corre la
        // red anti-foco-huérfano (RearmHookOnMinimize) y al mostrarla se cierran los modales
        // efímeros que, por ser Topmost, la taparían. Ver la ⚠ de "ventanas utilitarias NO Topmost".
        opened.RearmHookOnMinimize();
        opened.ShowFocused(closeOnDeactivate: false);
        WindowActivation.CloseEphemeralWindows(opened);
    }

    private void ShowProjectNotes()
    {
        int idx = _desktops.Current;

        // Re-press con la ventana abierta EN ESTE escritorio → traerla al frente (no abrir otra). La
        // restaura si estaba minimizada; y si alguien la mandó a otro escritorio (Win+Shift+Numpad)
        // la trae de vuelta acá, en vez de dejar que activarla te saque de donde estás.
        if (_notesWindow is not null && SameDesk(_notesWindowDeskId, _notesWindowDeskIdx, _desktops.IdOf(idx), idx))
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(_notesWindow).Handle;
            int home = _desktops.GetWindowDesktop(hwnd);
            if (home >= 0 && home != idx) _desktops.SendWindowTo(hwnd, idx, follow: false);
            WindowActivation.CloseEphemeralWindows(_notesWindow);
            _notesWindow.BringToFront();
            return;
        }
        // Quedó abierta para OTRO escritorio → se cierra (guarda sola en Closing; su handler limpia
        // _notesWindow) y se abre la de éste. Es lo mismo que pasaba cuando la ventana se cerraba al
        // perder el foco —cambiar de desk la cerraba, y el atajo abría SIEMPRE las notas de donde
        // estás— y el mismo criterio que Variables: la nota "de este escritorio" es la de ESTE scope,
        // y traer la ventana vieja mostraría como tuya la del escritorio anterior.
        _notesWindow?.Close();

        string name = _desktops.GetName(idx);

        // Capturamos la carpeta del Explorer AHORA, antes de crear la ventana: en este punto el
        // Explorer sigue en foreground (la ventana de notas todavía no robó el foco). Mismo timing
        // que "Abrir con" (Win+F2). "" si no había un Explorer con carpeta → el panel se colapsa.
        string folder = ExplorerContext.GetActiveFolder();

        _notesWindow = new ProjectNotesWindow(_projects, name, idx, folder);
        _notesWindowDeskIdx = idx;
        _notesWindowDeskId = _desktops.IdOf(idx);
        _notesWindow.Closed += (_, _) => _notesWindow = null;
        // Ventana de trabajo largo (no Topmost, minimizable): NO se cierra al perder el foco, y por
        // lo tanto tampoco la cierra el abrir otro modal utilitario. Minimizarla corre la misma red
        // anti-foco-huérfano que cerrarla (RearmHookOnMinimize); y al mostrarla se cierran los
        // modales efímeros que hubiera, que al ser Topmost la taparían (CloseEphemeralWindows).
        _notesWindow.RearmHookOnMinimize();
        _notesWindow.ShowFocused(closeOnDeactivate: false);
        WindowActivation.CloseEphemeralWindows(_notesWindow);
    }

    private void ShowServices()
    {
        int idx = _desktops.Current;

        // Re-press en el MISMO desk → "levantar lo básico": dispara los servidores que no estén
        // escuchando ya, y CIERRA. Mismo idioma que Variables (re-press dispara el predeterminado y
        // se va): la segunda pulsación ejecuta la acción principal del scope y saca la ventana del
        // medio — ya cumplió, y lo que sigue son las terminales arrancando, no esta lista.
        if (_servicesWindow is not null && _servicesWindowDeskIdx == idx)
        {
            _servicesWindow.LaunchMissing();
            _servicesAutoClosing = true; // el Closed de abajo NO tiene que borrar la memoria del grupo
            _servicesWindow.Close();
            return;
        }
        // Quedó abierta en OTRO desk → descartarla (Close dispara el handler que limpia la referencia).
        _servicesWindow?.Close();

        string name = _desktops.GetName(idx);
        // Herencia de tres niveles, la MISMA que las variables: pool primaria (contexto, espacio o
        // global) + las heredadas de solo-lectura. La regla vive en el store, no acá.
        var pool = _projects.ResolveServicePoolWithGlobal(name, idx, out var globalPool, out var parentPool);

        // El registro de puertos abarca TODO el catálogo, no sólo las tres pools de arriba: un puerto
        // tiene un solo dueño en toda la app, así que el alta tiene que poder chocar contra un scope
        // que ni siquiera está en pantalla. Ver PortRegistry.
        // "Otros espacios" (Ctrl+P / botón, y la ampliación automática desde la global): mismo recorte
        // que Variables — todas las pools de servicios MENOS la primaria y el padre, que ya se ven
        // arriba (listarlas otra vez sería el mismo servicio dos veces en pantalla). Se compara por
        // key CRUDA y no por Label: la key es la identidad del scope, el Label es texto de UI.
        // Las VACÍAS quedan afuera: GetServicePool materializa una lista vacía por cada scope que
        // alguna vez se abrió, y con sólo ésas el botón aparecería sin nada que mostrar.
        var others = _projects.GetAllServicePools()
            .Where(p => !string.Equals(p.Key, pool.Key, StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(p.Key, parentPool?.Key, StringComparison.OrdinalIgnoreCase)
                     && p.Entries.Count > 0)
            .ToList(); // ya vienen ordenadas espacio → contexto (ProjectStore.ScopeOrder)

        _servicesWindow = new ServicesWindow(pool, name, parentPool: parentPool, globalPool: globalPool,
                                             ports: _projects.Ports,
                                             groupLaunchedPortless: _servicesGroupLaunched,
                                             otherPools: others, store: _projects);
        _servicesWindowDeskIdx = idx; // recordamos el desk: el re-press sólo cuenta si seguís acá
        _servicesWindow.Closed += (_, _) =>
        {
            _servicesWindow = null;
            // Cierre del USUARIO (Esc, botón) o descarte por cambio de desk → olvidamos lo que ya
            // disparamos: cerraste a propósito, y "volver a levantar" es exactamente lo que querés
            // la próxima vez. Sólo el cierre automático del re-press conserva la memoria.
            if (!_servicesAutoClosing) _servicesGroupLaunched.Clear();
            _servicesAutoClosing = false;
        };
        _servicesWindow.ShowFocused();
    }

    /// <summary>
    /// El DeskPicker (saltar a un espacio de la sesión). PERDIÓ SU ATAJO por decisión del usuario el
    /// 2026-10-10: NumpadClear pelado pasó al playbooker (<see cref="ShowPlaybook"/>). La ventana y
    /// este método se conservan enteros a propósito — hoy no los llama ninguna tecla, pero se pueden
    /// volver a enlazar con una línea en <see cref="Route"/> cuando haya una tecla libre para darle.
    /// </summary>
    private void ShowDeskPicker()
    {
        var w = new DeskPickerWindow(_desktops, _projects, jumpIdx => _desktops.GoTo(jumpIdx),
            closeIdx => DeskLauncher.Close(_desktops, _dynamicDesks, closeIdx));
        w.ShowFocused();
    }

    // ── Tareas (Win+NumpadInsert pickear · click en el widget abre el detalle) ────────
    // NOTA: el atajo MIGRÓ de Win+NumLock a Win+NumpadInsert (=NumpadKey.D0, scancode 0x52). Razón:
    // Shift/Alt+NumLock togglea NumLock por un path por debajo de WH_KEYBOARD_LL que no podemos
    // neutralizar. El NumpadInsert se decodifica por scancode → a prueba de NumLock → sin pelea.

    /// <summary>
    /// Abre el picker INSTANTÁNEAMENTE (con loader) y dispara el fetch en background. Cuando el
    /// fetch termina, popula la lista vía Dispatcher (UI thread). Razón: con N cuentas activas y
    /// Vikunja haciendo fetches anidados, esperar al fetch ANTES de mostrar la ventana se sentía
    /// como freeze de la app (Win+NumpadInsert no respondía visualmente por 1-3 seg).
    ///
    /// Aislamiento por cuenta: una cuenta que falla NO bloquea las demás; se acumula su error y se
    /// reporta por toast al final, pero el picker muestra lo que sí vino.
    /// </summary>
    private void ShowTaskPicker()
    {
        // Re-press con el picker abierto → DESASIGNAR la tarea del desk donde se abrió y cerrar (toggle).
        // Es el mismo "quitar" que ya hace el detalle de la tarea (onUnpin), pero al alcance del gesto.
        // Sin tarea previa, RemoveDeskTask es no-op y sólo cerramos (no mostramos toast de gusto).
        if (_taskWindow is not null)
        {
            int openIdx = _taskWindowDeskIdx;
            var existing = _taskSession.GetDeskTask(openIdx);
            if (existing is not null)
            {
                _taskSession.RemoveDeskTask(openIdx);
                _refreshTaskWidget();
                Toasts.TaskUnassigned(existing.Title, _desktops.GetName(openIdx));
            }
            _taskWindow.Close();
            return;
        }

        int idx = _desktops.Current;
        _taskWindowDeskIdx = idx;
        var w = new TaskPickerWindow(_desktops.GetName(idx), picked =>
        {
            _taskSession.SetDeskTask(idx, picked);
            _refreshTaskWidget();
        });
        _taskWindow = w;
        w.Closed += (_, _) => _taskWindow = null;
        w.ShowFocused(); // YA aparece — con su loader

        // Fetch en background; cuando termina, marshaleamos al UI thread para popular.
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var settings = TasksSettings.Load();
                var results = await TasksService.FetchAllAsync(settings);
                _ = Application.Current.Dispatcher.BeginInvoke(() => OnFetchCompleted(w, results));
            }
            catch (Exception ex)
            {
                _ = Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (w.IsLoaded) w.SetError(Loc.T("Router.FetchFailed") + ex.Message);
                });
            }
        });
    }

    private void OnFetchCompleted(TaskPickerWindow w, System.Collections.Generic.IReadOnlyList<AccountFetchResult> results)
    {
        // Si el usuario cerró el picker mientras fetcheaba, salimos sin tocar nada (la ventana ya no existe).
        if (!w.IsLoaded) return;

        if (results.Count == 0)
        {
            w.SetEmpty(Loc.T("Router.NoActiveAccounts"),
                Loc.T("Router.NoActiveAccountsHint"));
            return;
        }

        var allItems = new System.Collections.Generic.List<TaskItem>();
        var failed = new System.Collections.Generic.List<string>();
        foreach (var r in results)
        {
            if (r.Result.Ok)
                allItems.AddRange(r.Result.Items);
            else
                failed.Add($"{r.Account.DisplayName}: {r.Result.Error}");
        }

        if (failed.Count > 0)
            Toasts.Error(string.Format(Loc.T("Router.SomeAccountsFailed"), failed.Count), string.Join("\n", failed));

        if (allItems.Count == 0)
        {
            w.SetEmpty(
                failed.Count == 0 ? Loc.T("Router.NoOpenTasks") : Loc.T("Router.NoAccountBroughtTasks"),
                failed.Count == 0 ? Loc.T("Router.NoTasksHint") : Loc.T("Router.CheckFailedAccounts"));
            return;
        }

        w.SetItems(allItems);
    }

    // Ventana de detalle actualmente abierta (o null). Sirve para que un 2do click en el widget
    // TOGGLE (cierre) en vez de abrir una nueva encima. CloseOnDeactivate por sí solo no alcanza
    // porque la BarWindow no roba foco al clickearla (es AppBar sin activación) → la detail no se
    // desactiva → no se autocierra.
    private TaskDetailWindow? _openTaskDetail;

    /// <summary>
    /// Click en el widget de tarea → toggle del mini-panel de detalle. Si ya está abierto, lo
    /// cierra. Si no, lo abre. Si el desk no tiene tarea activa (no debería: el widget está oculto
    /// sin tarea) no hacemos nada. "Elegir otra" reabre el picker; "Desanclar" la saca de la sesión.
    /// </summary>
    public void ShowTaskDetail()
    {
        // Toggle: si hay una abierta y aún cargada, cerrar y salir.
        if (_openTaskDetail is { IsLoaded: true } existing)
        {
            existing.Close();
            _openTaskDetail = null;
            return;
        }

        int idx = _desktops.Current;
        var task = _taskSession.GetDeskTask(idx);
        if (task is null)
            return;

        var w = new TaskDetailWindow(task,
            onPickAnother: () => Application.Current.Dispatcher.BeginInvoke(() => ShowTaskPicker()),
            onUnpin: () => { _taskSession.RemoveDeskTask(idx); _refreshTaskWidget(); });
        _openTaskDetail = w;
        // Cuando se cierra (por Esc, botón, CloseOnDeactivate, lo que sea), liberamos la referencia.
        w.Closed += (_, _) => { if (ReferenceEquals(_openTaskDetail, w)) _openTaskDetail = null; };
        w.ShowFocused();
    }

    // El layout por defecto (editable desde Config → Escritorios) sigue siendo el que pidió el
    // usuario: MAIN/CONSOLES/MISCS en la fila INFERIOR (1-2-3), la más cómoda al alcance del pulgar;
    // los de espacio ocupan las filas media (4-5-6) y superior (7-8-9). Ver DesktopConfig.DefaultManaged.
    //
    // OJO: D5 (Numpad5/Clear) con Win es navegación. El playbooker, que antes vivía en el Numpad5
    // PELADO, pasó a Win+Shift+Numpad− (2026-11-06) y después a Win+Shift+Numpad+ (2026-12): el
    // numpad pelado ya no dispara nada.
}
