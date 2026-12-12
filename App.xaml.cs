using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AmpzDesktopBooster.Desktops;
using AmpzDesktopBooster.Hotkeys;
using AmpzDesktopBooster.Persistence;
using AmpzDesktopBooster.Services.Browser;
using AmpzDesktopBooster.Services.Tasks;
using AmpzDesktopBooster.Services.Usage;

namespace AmpzDesktopBooster;

/// <summary>
/// Punto de arranque. Levanta la barra (AppBar + tray + widget de desktop), el overlay central,
/// el hook de teclado para navegar virtual desktops por nombre, y el listener que dispara el
/// feedback visual ante CUALQUIER cambio de desktop.
///
/// El hook se instala en el thread de UI a propósito: WPF bombea mensajes en ese thread, que es
/// justo lo que un WH_KEYBOARD_LL (y el PostMessage de VirtualDesktopAccessor) necesitan.
/// </summary>
public partial class App : Application
{
    private HotkeyService? _hotkeys;
    private HotkeyRouter? _router;
    // El overlay pinta desde un snapshot; quien cambia nombres/asignaciones lo refresca por acá.
    private OverlayWindow? _overlay;
    private DesktopChangeListener? _vdListener;
    // Para cerrar los escritorios dinámicos (temporales) en OnExit.
    private DesktopService? _desktops;
    private DynamicDeskStore? _dynamicDesks;
    private Desktops.DeskWatchdog? _watchdog;
    private WindowGovernor? _governor;
    private UsageService? _usage;
    private Services.Attention.AttentionService? _attention;
    private Services.Attention.AttentionPipeServer? _attentionPipe;
    private AttentionArrowWindow? _attentionArrow;
    private BrowserPipeServer? _browserPipe;
    // Biblioteca de conocimiento (tarjetas + vocabulario + repasos). Campo y no local: las ventanas
    // que la usan (quiz, pestaña de la config) se abren mucho después del arranque.
    private Knowledge.KnowledgeStore? _knowledge;
    private DispatcherTimer? _overlayDebounce;
    private bool _overlayNeedsShow; // el snapshot no conocía el desk: mostrar tras el refresco

    // Guard de instancia única. El nombre "Global\" lo hace válido entre sesiones del usuario.
    // Si dos instancias corren a la vez tendríamos dos hooks de teclado y dos listeners
    // peleándose — exactamente el lío que viste con los procesos 15616 y 16396.
    private const string SingleInstanceMutexName = "Global\\AmpzDesktopBooster_SingleInstance";
    private Mutex? _instanceMutex;

    private DesktopConfig _desktopConfig = new();
    private Apps.AppsConfig _appsConfig = new();
    private ConfigWindow? _configWindow;
    // El playbooker abierto (Win+Shift+Numpad+). Instancia única, como la config: ver ShowPlaybook.
    private PlaybookWindow? _playbookWindow;
    // El buscador de conceptos abierto (Win+Numpad+). Instancia única y TOGGLE: ver ToggleConceptLookup.
    private ConceptLookupWindow? _conceptLookupWindow;

    // La barra. Se guarda porque la config le avisa cambios (la marca) DESPUÉS del arranque, y
    // ShowConfig no la recibe por parámetro.
    private BarWindow? _bar;

    // Una app que vive en tu escritorio NUNCA crashea en silencio.
    private static readonly string LogPath =
        Path.Combine(AppContext.BaseDirectory, "ampz-crash.log");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // i18n: cargar el idioma persistido ANTES de montar cualquier ventana o mostrar mensajes.
        // El modelo es por reinicio: con el idioma fijado acá, cada ventana se construye ya traducida.
        Services.Localization.Loc.Init();

        // ¿Nos lanzaron con una URL? (Windows hace esto cuando somos el navegador elegido y clickeás
        // un link.) La detectamos ANTES del mutex: define cómo se comporta la segunda instancia.
        string? urlArg = TryGetUrlArg(e.Args);

        // Single-instance: si ya hay una corriendo, NO montamos otra app.
        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool isNew);
        if (!isNew)
        {
            if (urlArg is not null)
            {
                // Shim de navegador: le pasamos la URL a la instancia primaria (que la abrirá en SU
                // desk = el del usuario) y salimos EN SILENCIO. Si el pipe no responde, la abrimos
                // nosotros antes de morir para no perder el link.
                if (!BrowserPipeServer.SendUrl(urlArg))
                    BrowserShim.OpenInBrave(urlArg, BrowserSettings.Load().RealBrowserPath);
            }
            else
            {
                // Arranque manual con la app ya corriendo → el aviso de siempre.
                MessageBox.Show(
                    Services.Localization.Loc.T("App.AlreadyRunning"),
                    "Ampz Desktop Booster",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrash("Dispatcher", args.Exception);
            args.Handled = true; // no dejamos que el crash se lleve la app puesta
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrash("AppDomain", args.ExceptionObject as Exception);

        var desktops = new DesktopService();
        var projects = new ProjectStore();
        // El viejo catálogo GLOBAL de puertos pasa a ser servicios del scope global (sin comando: son
        // de sólo monitoreo). Corre ANTES de que nadie lea servicios, y una sola vez — la idempotencia
        // la da el renombre del archivo en disco. Ver ServiceMigration.
        ServiceMigration.MigratePortsIfNeeded(projects);
        _appsConfig = Apps.AppsConfig.Load();
        var pins = new PinStore();
        var restrictions = new RestrictionStore();
        var taskSession = new TaskSessionStore(); // tarea activa por desk (efímera, igual que la sesión de espacios)
        // Abre (o crea y siembra con el ejemplo) knowledge.db. El constructor NUNCA tira: si la base
        // está dañada o tomada, el store queda degradado y el aviso espera en cola hasta que se
        // conecte el notificador, más abajo, con la UI ya montada.
        _knowledge = new Knowledge.KnowledgeStore();
        desktops.ProjectLookup = projects.GetDeskProject;     // el espacio activo sale de la sesión
        desktops.ModuleLookup = projects.GetDeskModuleInfo;   // y su contexto (sub-scope) + color, igual
        Apps.Shell.Desktops = desktops; // ventaneo de terminal POR ESCRITORIO (Win+`, "Abrir con")

        // Cheatsheets de atajos per-app para el Shortcuts Helper (Win+/). Precarga los defaults
        // una sola vez (flag persistente) sin pisar lo que el usuario ya tenga cargado.
        var appShortcuts = Apps.AppShortcutStore.Load();
        appShortcuts.PreloadDefaults();

        // Bootstrap de escritorios: crea/renombra el set gestionado si está activado.
        // Corre ANTES de instalar el hook y de cablear el listener → sin overlay-spam.
        _desktopConfig = DesktopConfig.Load();
        // El catálogo pasa a ser la fuente de verdad del ROL de cada desk (¿de espacio? ¿el refugio?
        // ¿protegible?) y de su color. Se inyecta ACÁ, antes de la barra y de los hooks, porque desde
        // este punto en adelante CUALQUIERA puede preguntar. Antes cada capa deducía el rol del nombre
        // por su cuenta y un renombre las desincronizaba a todas en silencio. Ver DeskCatalog.
        DeskCatalog.Config = _desktopConfig;

        // Registro de escritorios DINÁMICOS (espacio+contexto del launcher Win+NumpadEnter). Se
        // carga ANTES del bootstrap a propósito — orden invertido respecto de como era antes de la
        // reforma del bootstrapper por nombre. DynamicDeskStore.Load ya PODA los GUID que Windows
        // cerró; el bootstrapper necesita ese registro ya reconciliado para poder (a) nunca adoptar
        // un desk que sea de verdad un espacio vivo, y (b) resolver el conflicto de nombre "un
        // dinámico terminó llamándose igual que un fijo" ANTES de que la barra o el router lean nada.
        var dynamicDesks = DynamicDeskStore.Load(desktops);
        DeskCatalog.DynamicIndexProbe = dynamicDesks.IsDynamicIndex;
        projects.Dynamic = dynamicDesks; // las reorganizaciones de espacios/contextos remapean acá también

        if (_desktopConfig.AutoCreate)
        {
            try { DesktopBootstrapper.Ensure(_desktopConfig, desktops, dynamicDesks); }
            catch (Exception ex) { WriteCrash("Bootstrap", ex); }
        }

        // Los dinámicos son TEMPORALES: App.OnExit los cierra todos. Si al arrancar queda alguno vivo
        // es porque la sesión anterior terminó MAL (crash, kill, apagado sin cerrar la app) → se
        // barren acá, avisando, para que no se acumulen huérfanos reteniendo teclas del numpad.
        // Va DESPUÉS del bootstrap: el cierre necesita el desk Main (fallback de RemoveDesktop), y el
        // bootstrap además puede soltar registros en conflicto con un fijo.
        int leftovers = 0;
        try { leftovers = DeskLauncher.CloseAll(desktops, dynamicDesks); }
        catch (Exception ex) { WriteCrash("CloseLeftoverDesks", ex); }
        if (leftovers > 0)
            Services.Toasts.Info(string.Format(Services.Localization.Loc.T("Toast.TempDesksClosed"), leftovers),
                Services.Localization.Loc.T("Toast.TempDesksClosedHint"));

        // Red: si alguno NO se pudo cerrar (p.ej. no hay desk Main), sigue vivo y registrado → se
        // re-hidrata su sesión para que variables/notas/servicios y la barra sigan viendo su scope.
        foreach (var (idx, entry) in dynamicDesks.LiveEntries())
            projects.AssignDeskSession(idx, entry.Project, entry.Module);
        _desktops = desktops;
        _dynamicDesks = dynamicDesks;

        // Re-alinea la sesión índice-keyed (espacio/contexto y tarea por desk, ambas EFÍMERAS) cada
        // vez que se borra un desktop por ESTE camino (DeskLauncher.Close, al re-press del launcher).
        // El watchdog de más abajo hace lo mismo para lo que Windows cierra POR FUERA de la app.
        desktops.DesktopRemoved += idx =>
        {
            projects.ShiftSessionAfterRemoval(idx);
            taskSession.ShiftAfterRemoval(idx);
        };

        // Uso de tokens de IA: el servicio es dueño del polling. Arranca ACÁ, en el core, ANTES de
        // la barra → el primer "tiro" está garantizado aunque la BarWindow tarde, falle o no exista.
        _usage = new UsageService();
        _usage.Start();

        // Atención por desk: un integrador externo (hoy los hooks de Claude, mañana lo que sea) postea
        // al Named Pipe que algo en SU proceso reclama tu atención. El servicio resuelve el desk por el
        // PID y mantiene el estado (futuro widget); por ahora dispara un Toast. Se construye en UI
        // (capturamos el Dispatcher para marshalear las señales) y vive en el core, como UsageService.
        _attention = new Services.Attention.AttentionService(desktops);
        _attentionPipe = new Services.Attention.AttentionPipeServer();
        _attentionPipe.Received += sig => _attention.OnSignal(sig);
        _attentionPipe.Start();

        // Shim de navegador: la instancia primaria escucha las URLs que le pasan las secundarias
        // (lanzadas por Windows al clickear un link) y las abre en el navegador real con --new-window,
        // en ESTE proceso → la ventana nace en el escritorio actual del usuario, sin catapulteo.
        // Releemos browser.json en cada URL (esporádicas) para tomar el path que el usuario tenga.
        _browserPipe = new BrowserPipeServer();
        _browserPipe.UrlReceived += url => BrowserShim.OpenInBrave(url, BrowserSettings.Load().RealBrowserPath);
        _browserPipe.Start();

        // Auto-cura del registro: si el shim está activado, re-registramos en CADA arranque. Así el
        // `command` del registro apunta SIEMPRE al exe actual — si la app se movió o se reinstaló, el
        // path viejo quedaría roto (handler huérfano, justo el fantasma que dejaba el AHK legacy). No
        // toca el default del SO (no se puede); solo mantiene sana nuestra entrada de candidato.
        if (BrowserSettings.Load().Enabled)
            BrowserShim.Register();

        // Ahora arranca lo que necesita el SHELL vivo (la AppBar de la barra reserva su franja de
        // pantalla con SHAppBarMessage, que sólo tiene sentido si ya existe una taskbar contra la que
        // acomodarse). Con la migración a tarea programada (ver AutoStartService), el LogonTrigger
        // puede dispararnos ANTES de que explorer arme Shell_TrayWnd — a diferencia del acceso
        // directo viejo en Startup, que Windows sólo procesa DESPUÉS de que el shell está listo.
        // Esperamos con un poll ASÍNCRONO (no bloquea el hilo de UI: el message pump sigue vivo, por
        // eso el hook de teclado puede instalarse después sin drama) con techo de 60s — pasado eso
        // seguimos igual: mejor una AppBar que se acomoda tarde que una app que nunca arranca si el
        // shell no aparece (perfil roto, modo seguro, lo que sea).
        await WaitForShellReadyAsync(TimeSpan.FromSeconds(60));

        // La barra: AppBar real + tray + widget de desktop a la derecha.
        var bar = new BarWindow();
        _bar = bar;   // la config necesita avisarle cuando cambia la marca (ver ShowConfig)
        bar.OpenConfig = () => ShowConfig(desktops, projects, restrictions, pins, () =>
        {
            int c = desktops.Current;
            bar.UpdateDesk(desktops.GetName(c), desktops.GetProject(c), desktops.GetModule(c), c);
            _overlay?.RefreshSnapshot(desktops); // el overlay pinta desde snapshot: mantenerlo al día
        });
        bar.AttachUsage(_usage); // la barra se suscribe y pinta el snapshot apenas llega
        bar.Show();

        // Gobierno de ventanas: enforcement de pins + restricciones (hook EVENT_OBJECT_SHOW).
        _governor = new WindowGovernor(desktops, pins, restrictions);

        // Hook global de teclado + ruteo (navegación, espacios, paneles, pins, restricciones).
        _hotkeys = new HotkeyService();
        _router = new HotkeyRouter(_hotkeys, desktops, _desktopConfig, dynamicDesks, projects, _appsConfig, pins, restrictions,
            appShortcuts, () =>
        {
            int c = desktops.Current;
            bar.UpdateDesk(desktops.GetName(c), desktops.GetProject(c), desktops.GetModule(c), c);
            _overlay?.RefreshSnapshot(desktops); // el overlay pinta desde snapshot: mantenerlo al día
        },
            taskSession,
            // Refresca el widget de tarea del desk ACTUAL (tras pickear o desanclar).
            () => bar.UpdateDeskTask(taskSession.GetDeskTask(desktops.Current)));

        // Click en el widget de tarea → el detalle (lo orquesta el router, que tiene la sesión).
        bar.OnTaskWidgetClicked = () => _router.ShowTaskDetail();
        // Win+NumpadDel abre la MISMA config que el tray (instancia única; si ya está, la trae al frente).
        _router.OpenConfig = () => bar.OpenConfig?.Invoke();
        // Win+Shift+Numpad+: el playbooker (jugar la biblioteca de conocimiento).
        _router.ShowPlaybook = ShowPlaybook;
        // Win+Numpad+: el buscador de conceptos (consulta rápida sobre la misma biblioteca).
        _router.ToggleConceptLookup = ToggleConceptLookup;

        // Widget de atención (dots por desk que reclama). App es el TRADUCTOR: convierte el estado del
        // servicio (Pending: desk→nivel) en lo que la barra pinta (idx + nombre + urgencia + espacio).
        // El servicio no conoce la UI; la barra no conoce el dominio. Click en un dot → saltás al desk.
        bar.OnAttentionDeskClicked = idx => desktops.GoTo(idx);
        _attention.Changed += () =>
        {
            var items = _attention.Pending
                .OrderBy(kv => kv.Key)
                .Select(kv => (
                    Index: kv.Key,
                    DeskName: desktops.GetName(kv.Key),
                    Urgent: kv.Value == Services.Attention.AttentionLevel.ActionNeeded,
                    Project: desktops.GetProject(kv.Key)))
                .ToList();
            bar.UpdateAttention(items);
        };

        // Destello direccional en el lateral. Se cuelga de Raised (el HECHO "llegó un aviso") y no de
        // Changed (el ESTADO pendiente): colgarlo de Changed lo haría destellar también al ENTRAR al
        // desk, cuando el aviso se limpia — justo cuando ya no hay nada hacia dónde señalar.
        // Igual que con el widget, App es el traductor: el servicio da el desk, App le suma el desk
        // ACTUAL (de dónde se mide la dirección) y la ventana sólo dibuja.
        _attentionArrow = new AttentionArrowWindow();
        _attention.Raised += (desk, level) => _attentionArrow?.Flash(desk, desktops.Current, level);

        // Watchdog del hook: cuando la barra cambia su z-order (ocultarse/reaparecer en pantalla
        // completa), Windows corta la entrega de teclas al hook global hasta el próximo cambio de
        // foco. Re-armamos el hook justo después de ese cambio de z-order → el "click que lo
        // arregla", automático. Sin esto, las hotkeys se cuelgan al salir de un video fullscreen.
        bar.OnBarZOrderChanged = () => _hotkeys?.ReinstallHook();

        // Al CERRAR una ventana utilitaria (Esc) en un desk SIN más ventanas, el foreground queda
        // HUÉRFANO y el hook se cuelga. Reinstalar el hook NO alcanza si el foco sigue en el aire:
        // hay que DEVOLVER el foco a algo real (la ventana del frente, o el escritorio — como las
        // versiones viejas). Diferimos un toque para que el cierre se complete y Windows intente (y
        // falle) resolver el foreground; recién ahí lo corregimos. El ReinstallHook va de RED, por
        // si el ForceForeground tocó la entrega del hook.
        //
        // ⚠ EXCEPCIÓN OBLIGATORIA — ventanas ENCADENADAS (una utilitaria abre a la siguiente y se
        // cierra: el setter de espacio → el picker de contexto). RestoreForegroundOrDesktop considera
        // inválido CUALQUIER foreground de nuestro propio proceso (así cubre el caso de que sólo
        // quede la barra) → sin este guard le arrancaba el foco al picker recién abierto y se lo daba
        // a otra app: la ventana quedaba al frente (es Topmost) pero MUERTA de teclado, había que
        // clickearla. No es un problema del picker: era un bug latente que aparece con la PRIMERA
        // ventana que encadena a otra. Si ya tenemos una utilitaria enfocada, el foco NO está
        // huérfano y no hay nada que restaurar. El ReinstallHook igual va SIEMPRE: es idempotente y
        // es la red que cubre el caso en que el foco sí quedó en el aire.
        WindowActivation.OnUtilityWindowClosed = () =>
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                if (!HasFocusedUtilityWindow())
                    Interop.WindowMethods.RestoreForegroundOrDesktop("AmpzDesktopBooster.exe");
                _hotkeys?.ReinstallHook();
            };
            t.Start();
        };

        // Win+D ("Mostrar escritorio"): lo intercepta el hook (el shell NUNCA lo ve) y en su lugar
        // minimizamos TODO menos lo nuestro → la barra queda firme. La barra no puede ganarle la
        // guerra de z-order al Show Desktop nativo (es una AppBar de terceros, no la taskbar del
        // shell), así que reemplazamos el comportamiento entero. Diferido al Dispatcher: el callback
        // del hook no se puede bloquear. Tras minimizar todo, el foreground puede quedar HUÉRFANO
        // (mismo mecanismo que cerrar la última ventana de un desk) → aplicamos la MISMA red de
        // OnUtilityWindowClosed: ~80ms a que se asiente, foco al escritorio y ReinstallHook.
        //
        // "Todo menos lo nuestro" era cierto mientras lo nuestro eran la barra y popups efímeros. Las
        // ventanas de trabajo largo (playbooker, Notas, Config) son ventanas NORMALES: si quedaran a
        // la vista, el foco se iría al escritorio 80ms después y estarían visibles pero muertas de
        // teclado. Se minimizan PRIMERO, por su camino normal (ver MinimizeLongLivedWindows); la red
        // de abajo no lleva el guard de HasFocusedUtilityWindow a propósito: después de un "mostrar
        // escritorio" no tiene que quedar ninguna ventana nuestra con el foco.
        _hotkeys.ShowDesktopRequested += () => Dispatcher.BeginInvoke(() =>
        {
            WindowActivation.MinimizeLongLivedWindows();
            Interop.WindowMethods.MinimizeForeignTopLevel("AmpzDesktopBooster.exe");
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                Interop.WindowMethods.RestoreForegroundOrDesktop("AmpzDesktopBooster.exe");
                _hotkeys?.ReinstallHook();
            };
            t.Start();
        });

        // El overlay central — persistente, oculto hasta el primer cambio de desktop.
        var overlay = new OverlayWindow();
        _overlay = overlay;
        overlay.RefreshSnapshot(desktops); // semilla: el primer cambio externo ya pinta sin consultar al shell

        // Refresco del snapshot del overlay, cuando el cambio de desk ya se ASENTÓ (400ms después del
        // último). Acá vivía un debounce de 40ms que además REPINTABA el cartel con el índice que
        // había quedado pendiente — y con el trabajo de cada cambio diferido, ese repintado podía
        // correr después de un cambio MÁS NUEVO y pintar el desk anterior encima del actual (visto
        // por el usuario: CONSOLES → MAIN → CONSOLES; confirmado en el log). El cartel ya se pinta
        // antes (Switching / ShowCached), así que esto sólo relee nombres con el shell libre. La
        // única vez que muestra algo es si el snapshot no conocía el desk (creado por fuera).
        _overlayDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _overlayDebounce.Tick += (_, _) =>
        {
            _overlayDebounce!.Stop();
            overlay.RefreshSnapshot(desktops);
            if (_overlayNeedsShow)
            {
                _overlayNeedsShow = false;
                overlay.ShowCached(_vdListener?.LastIndex ?? -1);
            }
        };

        // Una sola fuente de verdad para el feedback: el cambio de desktop (venga de donde venga)
        // actualiza el widget de la barra (inmediato) y dispara el overlay (debounced).

        // Watchdog en caliente: self-heal de fijos cerrados por fuera + poda de dinámicos cerrados
        // por fuera. Ver Desktops/DeskWatchdog.cs para el porqué de los dos caminos de detección.
        _watchdog = new DeskWatchdog(desktops, _desktopConfig, dynamicDesks, projects, taskSession, () =>
        {
            int c = desktops.Current;
            bar.UpdateDesk(desktops.GetName(c), desktops.GetProject(c), desktops.GetModule(c), c);
            _overlay?.RefreshSnapshot(desktops); // el overlay pinta desde snapshot: mantenerlo al día
        });

        _vdListener = new DesktopChangeListener();
        _vdListener.DesktopChanged += idx =>
        {
            // PRIMERO el cartel, desde el snapshot y sin tocar el shell; el resto (barra, governor,
            // watchdog) se difiere a Background, o sea DESPUÉS del pase de render. Medido: todo lo de
            // abajo le consulta al shell, que durante la transición no contesta, y con el cartel
            // encolado detrás llegaba 65–200ms tarde en los cambios hechos por fuera de la app.
            if (!overlay.ShowCached(idx)) _overlayNeedsShow = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                // Trabajo diferido que quedó VIEJO (ya hubo otro cambio de desk): se descarta. El del
                // cambio más nuevo viene atrás en la cola y es el único que tiene que aplicarse.
                if (_vdListener?.LastIndex != idx) return;

                bar.EnsurePinned(); // insurance: re-pin por si el del arranque no prendió
                bar.UpdateDesk(desktops.GetName(idx), desktops.GetProject(idx), desktops.GetModule(idx), idx);
                bar.UpdateDeskTask(taskSession.GetDeskTask(idx)); // tarea activa de ESTE desk (o se oculta)
                _overlayDebounce!.Stop();
                _overlayDebounce.Start();
                _governor!.OnDesktopEntered(idx); // aplicar restricciones del desk entrante
                _attention?.ClearDesk(idx);       // "lo viste, listo": apaga el aviso de atención de este desk
                // El destello lateral se mata en CUALQUIER cambio de desk, no sólo al llegar al que
                // reclamaba: apunta "desde donde estás", así que apenas te movés queda desactualizado y
                // te seguiría empujando al costado cuando ya llegaste (se sentía como "falta uno más").
                _attentionArrow?.Cancel();

                // Reacción rápida del watchdog: cualquier cambio de desk es una oportunidad barata de
                // notar que uno desapareció (ver DeskWatchdog — el timer de abajo cubre lo que NO pasa
                // por un cambio de desk activo, p.ej. cerrar uno desde Task View sin pararte encima).
                _watchdog?.CheckNow();
            }));
        };

        // Los cambios de desk que hace la app se anuncian YA, sin esperar al shell (ver el summary
        // del listener: el aviso llega siempre, pero a veces tarde — eso era el delay del popup).
        desktops.Switched += idx => _vdListener?.NotifyLocalChange(idx);

        // El overlay se pinta ANTES de pedirle el salto a Windows (ver DesktopService.Switching: con
        // el shell en plena transición el thread de UI se bloquea y el popup llegaba tarde). El
        // Invoke vacío a prioridad Render fuerza el pase de layout+render ahora, así el cuadro ya
        // está entregado al compositor cuando GoToDesktopNumber nos frena. El show "oficial" que
        // dispara después el listener (debounced) repinta lo mismo y sólo reinicia el auto-hide.
        desktops.Switching += idx =>
        {
            overlay.ShowOverlay(idx, desktops);
            Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
        };

        _hotkeys.Start();
        _governor.Start();

        // Estado inicial del widget (sin overlay — no hubo "cambio"). El widget de tarea arranca
        // oculto: la sesión es efímera, no hay tarea activa hasta que el usuario pickee una.
        int current = desktops.Current;
        bar.UpdateDesk(desktops.GetName(current), desktops.GetProject(current), desktops.GetModule(current), current);
        bar.UpdateDeskTask(taskSession.GetDeskTask(current));

        // Archivos de datos que se encontraron dañados al cargar (ver SafeFile): los avisamos RECIÉN
        // ahora, con todo montado, y quedamos escuchando los de stores que cargan más tarde. Degradar
        // a defaults en silencio fue justamente lo que borraba el catálogo sin que nadie se enterara.
        Persistence.SafeFile.AttachNotifier(i => Dispatcher.BeginInvoke(() =>
        {
            string detail = i.MovedAsideTo is not null
                ? string.Format(Services.Localization.Loc.T("Toast.DataFileMovedAside"), i.MovedAsideTo)
                : i.Recovered ? "" : Services.Localization.Loc.T("Toast.DataFileNotMoved");
            if (i.Recovered)
                Services.Toasts.Info(string.Format(Services.Localization.Loc.T("Toast.DataFileRecovered"), i.FileName), detail);
            else
                Services.Toasts.Error(string.Format(Services.Localization.Loc.T("Toast.DataFileLost"), i.FileName), detail);
        }));

        // Lo mismo para la biblioteca de conocimiento: entrega lo que haya pasado al abrir la base en
        // el arranque y queda escuchando. El store avisa sólo el PRIMER fallo de cada racha (con la
        // base caída fallan todas las operaciones; un toast por tecla del quiz sería peor) y vuelve
        // a avisar si, después de recuperarse, se cae de nuevo.
        _knowledge.Notify = i => Dispatcher.BeginInvoke(() =>
        {
            switch (i.Kind)
            {
                case Knowledge.KnowledgeIncidentKind.CorruptMovedAside:
                    Services.Toasts.Error(Services.Localization.Loc.T("Toast.KnowledgeCorrupt"),
                        string.Format(Services.Localization.Loc.T("Toast.DataFileMovedAside"), i.Detail));
                    break;
                case Knowledge.KnowledgeIncidentKind.CorruptNotMoved:
                    Services.Toasts.Error(Services.Localization.Loc.T("Toast.KnowledgeCorruptStuck"),
                        Services.Localization.Loc.T("Toast.DataFileNotMoved"));
                    break;
                default:
                    Services.Toasts.Error(Services.Localization.Loc.T("Toast.KnowledgeUnavailable"), i.Detail);
                    break;
            }
        });

        // Caso "app cerrada + click en link": Windows nos lanzó CON la URL y somos la primaria.
        // Ya está todo montado → la abrimos en el navegador real, en el desk actual.
        if (urlArg is not null)
            BrowserShim.OpenInBrave(urlArg, BrowserSettings.Load().RealBrowserPath);
    }

    /// <summary>
    /// Poll asíncrono (DispatcherTimer, cada 250ms) a que exista <c>Shell_TrayWnd</c>, con techo
    /// <paramref name="timeout"/>. NO usa <c>Thread.Sleep</c> ni bloquea el Dispatcher — es justo el
    /// motivo de existir: si bloqueáramos acá, ni el propio timer podría tickear (viven en el mismo
    /// hilo de UI) y nunca saldríamos del loop. Devuelve apenas aparece el shell, o al agotar el
    /// techo, lo que pase primero.
    /// </summary>
    private static Task WaitForShellReadyAsync(TimeSpan timeout)
    {
        if (Interop.WindowMethods.FindShellTray() != IntPtr.Zero)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource();
        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (Interop.WindowMethods.FindShellTray() != IntPtr.Zero || sw.Elapsed >= timeout)
            {
                timer.Stop();
                tcs.TrySetResult();
            }
        };
        timer.Start();
        return tcs.Task;
    }

    /// <summary>
    /// ¿El foreground actual es una ventana UTILITARIA nuestra (y por lo tanto el foco NO está
    /// huérfano)? Se excluyen la barra y el overlay a propósito: ninguna de las dos toma foco de
    /// teclado (la AppBar es no-activable y el overlay es WS_EX_NOACTIVATE), así que si el foreground
    /// fuera una de ellas el foco SÍ estaría efectivamente perdido y la restauración debe correr.
    ///
    /// Una ventana MINIMIZADA tampoco cuenta, aunque Windows la siga informando como foreground (pasa
    /// cuando se minimiza la única ventana del desk y no hay otra a la que activar): no tiene el
    /// teclado, así que el foco está tan huérfano como si se hubiera cerrado. El playbooker y Notas se
    /// minimizan, y su red (<see cref="WindowActivation.RearmHookOnMinimize"/>) depende de esto.
    /// </summary>
    private static bool HasFocusedUtilityWindow()
    {
        IntPtr fg = Interop.WindowMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        foreach (Window w in Current.Windows)
        {
            if (w is BarWindow or OverlayWindow) continue;
            if (w.WindowState == WindowState.Minimized) continue;
            if (new System.Windows.Interop.WindowInteropHelper(w).Handle == fg) return true;
        }
        return false;
    }

    /// <summary>
    /// Primera arg que sea una URL http/https (lo que Windows nos pasa al ser el navegador elegido).
    /// null si no vino ninguna (arranque normal). Reusa <see cref="UrlHelper.IsUrl"/> para el criterio.
    /// </summary>
    private static string? TryGetUrlArg(string[] args) =>
        args.FirstOrDefault(a => UrlHelper.IsUrl(a) &&
            a.StartsWith("http", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Win+Shift+Numpad+: MUESTRA el playbooker. Instancia única; si ya existe —minimizado, tapado
    /// por otra ventana o en otro escritorio— lo trae acá, al frente y con foco. El atajo ya NO lo
    /// cierra nunca (antes lo cerraba desde la búsqueda): desde que la ventana se puede minimizar y
    /// vive detrás de las demás, apretar la tecla significa "mostrame el playbook", y una tecla suelta
    /// del medio del numpad no puede destruir una sesión. Se cierra desde adentro, con su confirmación.
    ///
    /// OTRO ESCRITORIO: una ventana normal (no Topmost) vive en el desk donde se abrió. En vez de
    /// saltar a ese desk —que es lo que hace Windows al activar una ventana de otro escritorio, y lo
    /// que le pasa hoy a la Config— la ventana se MUDA al desk actual: el playbook no pertenece a
    /// ningún espacio, y pedirlo no debería sacarte de donde estás.
    ///
    /// Corre en el hilo de UI: el router ya difirió al Dispatcher antes de invocar esto.
    /// </summary>
    private void ShowPlaybook()
    {
        if (_playbookWindow is not null)
        {
            if (_desktops is not null)
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(_playbookWindow).Handle;
                int current = _desktops.Current;
                int home = _desktops.GetWindowDesktop(hwnd);
                if (home >= 0 && home != current) _desktops.SendWindowTo(hwnd, current, follow: false);
            }
            WindowActivation.CloseEphemeralWindows(_playbookWindow);
            _playbookWindow.BringToFront(); // también la restaura si estaba minimizada
            return;
        }
        if (_knowledge is null) return; // sólo antes de terminar de arrancar: no hay hotkeys todavía

        _playbookWindow = new PlaybookWindow(_knowledge);
        _playbookWindow.Closed += (_, _) => _playbookWindow = null;
        // NO se cierra al perder el foco: una sesión de estudio tiene que sobrevivir a un Alt+Tab o
        // a un cambio de escritorio (mismo criterio que la config). Al no estar "armada", tampoco
        // la cierra el abrir otro modal utilitario encima (ver CloseOtherUtilityWindows). Para la
        // red anti-foco-huérfano es una utilitaria más: HasFocusedUtilityWindow la cuenta sola
        // (excluye barra, overlay y lo minimizado), su Closed pasa por OnUtilityWindowClosed y
        // minimizarla dispara esa misma red (RearmHookOnMinimize).
        _playbookWindow.RearmHookOnMinimize();
        _playbookWindow.ShowFocused(closeOnDeactivate: false);
        // No es Topmost: un modal efímero que hubiera quedado abierto (Variables, un picker) la
        // taparía. Ver CloseEphemeralWindows.
        WindowActivation.CloseEphemeralWindows(_playbookWindow);
    }

    /// <summary>
    /// Win+Numpad+: abre el buscador de conceptos o, si ya está abierto, lo CIERRA (toggle, como el
    /// Shortcuts Helper). A diferencia del playbooker es un popup EFÍMERO de consulta: Topmost y con
    /// el ShowFocused por defecto, que lo cierra al perder el foco — se abre, se lee y se va. Vive acá
    /// y no en el router por lo mismo que el playbooker: la base de conocimiento es de App.
    ///
    /// Corre en el hilo de UI: el router ya difirió al Dispatcher antes de invocar esto.
    /// </summary>
    private void ToggleConceptLookup()
    {
        if (_conceptLookupWindow is not null)
        {
            _conceptLookupWindow.Close(); // su Closing limpia la referencia
            return;
        }
        if (_knowledge is null) return; // sólo antes de terminar de arrancar: no hay hotkeys todavía

        var opened = new ConceptLookupWindow(_knowledge);
        _conceptLookupWindow = opened;
        // Se suelta en Closing y no en Closed: entre uno y otro la ventana "se está cerrando" (p. ej. la
        // cerró perder el foco) y un Close() del re-press en ese tramo tira InvalidOperationException.
        opened.Closing += (_, _) => { if (ReferenceEquals(_conceptLookupWindow, opened)) _conceptLookupWindow = null; };
        opened.ShowFocused();
    }

    /// <summary>Abre la ventana de configuración (instancia única — si ya está, la trae al frente).</summary>
    private void ShowConfig(DesktopService desktops, ProjectStore projects, RestrictionStore restrictions, PinStore pins, Action onApplied)
    {
        if (_configWindow is not null)
        {
            _configWindow.BringToFront();
            return;
        }

        // La pestaña Conocimiento administra la MISMA base que juega el playbooker. El store se crea
        // en OnStartup, antes de que exista cualquier forma de llegar acá; el ??= es sólo para que
        // el compilador (y un orden de arranque futuro) no dependan de eso.
        _knowledge ??= new Knowledge.KnowledgeStore();
        _configWindow = new ConfigWindow(_desktopConfig, _appsConfig, desktops, projects, restrictions, pins,
            _knowledge, onApplied);
        // La marca (PNG + rótulo del extremo izquierdo) se guarda sola desde su pestaña, así que no
        // pasa por onApplied —que es el "Guardar" de Escritorios—: la barra la recarga cuando avisa.
        _configWindow.OnBrandChanged = () => _bar?.ReloadBrand();
        // Arriba/abajo: se aplica en caliente y lo persiste la barra (dueña única de widgets.json).
        _configWindow.OnBarDockChanged = top => _bar?.SetDockTop(top);
        _configWindow.Closed += (_, _) => _configWindow = null;
        // Config NO se cierra al perder el foco: es la superficie de trabajo largo (ir y volver de
        // otra app, drag & drop), a diferencia de los modales de un atajo. Ver ShowFocused.
        _configWindow.ShowFocused(closeOnDeactivate: false);
    }

    /// <summary>
    /// Relanza la app desde cero y cierra la actual. Lo usa el "Restablecer todo" de la config.
    ///
    /// El nudo está en el mutex de instancia única: si lanzáramos la instancia nueva ya mismo, vería
    /// el mutex TOMADO por este proceso y se cerraría sola. Por eso delegamos a un relauncher externo
    /// (PowerShell oculto) que: (1) ESPERA a que este proceso muera —ahí OnExit libera el mutex—,
    /// (2) re-borra la config (cierra cualquier carrera si un servicio reescribió un archivo al
    /// cerrar), y (3) recién entonces abre la instancia nueva, que ya encuentra el mutex libre.
    /// </summary>
    public void RestartApplication()
    {
        string? exe = Environment.ProcessPath;
        if (exe is not null)
        {
            string dataDir = Persistence.AppPaths.DataDir;
            string ps =
                $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; " +
                $"Remove-Item -Path '{dataDir}\\*' -Recurse -Force -ErrorAction SilentlyContinue; " +
                $"Start-Process -FilePath '{exe}'";
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{ps}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            try { System.Diagnostics.Process.Start(psi); }
            catch { /* si el relauncher no arranca, igual cerramos: el usuario reabre a mano y arranca limpio */ }
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _governor?.Dispose();
        _vdListener?.Dispose();

        // Cerrar los escritorios dinámicos (TEMPORALES: viven lo que vive la app). DESPUÉS de soltar
        // governor y listener a propósito: cada RemoveDesktop mueve ventanas y cambia de desk, y no
        // queremos pins reaccionando ni overlays parpadeando mientras la app se apaga.
        if (_desktops is not null && _dynamicDesks is not null)
        {
            try { DeskLauncher.CloseAll(_desktops, _dynamicDesks); }
            catch (Exception ex) { WriteCrash("CloseTempDesksOnExit", ex); }
        }

        _hotkeys?.Dispose();
        _usage?.Dispose();
        _attentionPipe?.Dispose();
        _browserPipe?.Dispose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);

        // Salida DURA a propósito. Con todo lo nuestro ya liberado (hooks, pipes, mutex), dejar que el
        // proceso termine "normal" cuelga para siempre: en LdrShutdownProcess, el detach de
        // VirtualDesktopAccessor.dll libera un objeto COM del shell (cross-apartment hacia explorer) y se
        // queda en CoWaitForMultipleHandles esperando una respuesta que en pleno shutdown nunca llega.
        // Cazado con cdb sobre el proceso zombie: 1 solo thread, runtime .NET ya desmontado, clavado en
        // ntdll!LdrShutdownProcess → VirtualDesktopAccessor → combase. Síntoma: "Salir" del tray deja el
        // proceso vivo (sin ventanas) y el relanzado choca con el single-instance. Terminar acá saltea el
        // detach de las DLLs; no perdemos nada porque todas las configs se persisten sincrónicas al cambiar.
        System.Diagnostics.Process.GetCurrentProcess().Kill(); // TerminateProcess: sin DLL_PROCESS_DETACH
    }

    private static void WriteCrash(string source, Exception? ex)
    {
        try
        {
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ({source}) {ex}\n\n");
        }
        catch { /* si ni siquiera podemos loguear, no hay nada que hacer */ }
    }
}
