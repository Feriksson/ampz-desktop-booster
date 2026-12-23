using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AmpzDesktopBooster.Apps;
using AmpzDesktopBooster.Interop;
using AmpzDesktopBooster.Services;
using AmpzDesktopBooster.Services.Localization;

namespace AmpzDesktopBooster;

/// <summary>
/// Win+F6: pegar una URL, elegir carpeta y descargar con yt-dlp viendo su consola en vivo. El trabajo
/// lo hace <see cref="YtDlpRunner"/>; acá sólo hay UI.
///
/// Es una ventana de trabajo LARGO (se va y vuelve del navegador a copiar URLs): no es Topmost, se
/// minimiza y no se cierra al perder el foco. Con una descarga en curso, cerrar MINIMIZA: una
/// descarga sin ventana no se podría ver ni cancelar.
/// </summary>
public partial class YtDlpWindow : Window
{
    private const int MaxLines = 2000;

    /// <summary>
    /// Última carpeta usada. En memoria a propósito (pedido del usuario): cada arranque de la app
    /// vuelve a Descargas.
    /// </summary>
    private static string? _lastFolder;

    private static readonly Brush ErrorBrush = Frozen(0xFF, 0x7B, 0x72);
    private static readonly Brush WarningBrush = Frozen(0xFF, 0xB7, 0x4D);

    private readonly FlowDocument _doc = new() { PagePadding = new Thickness(0) };
    private Run? _progressRun;      // la última línea, si es de avance: la próxima la REEMPLAZA
    private bool _followTail = true;
    private bool _focusUrlOnActivate;

    private CancellationTokenSource? _cancel; // no null = hay una descarga en curso
    private Task<YtDlpResult>? _job;

    private bool _checkingFolder;             // evita que un doble Enter arranque dos veces

    private bool IsRunning => _cancel is not null;

    public YtDlpWindow()
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * 0.9);

        Output.Document = _doc;
        FolderBox.Text = _lastFolder ?? KnownFolders.Downloads;

        DownloadBtn.Click += async (_, _) => await StartAsync();
        CancelBtn.Click += (_, _) => CancelDownload();
        BrowseBtn.Click += async (_, _) => await BrowseAsync();
        OpenFolderBtn.Click += async (_, _) => await OpenFolderAsync();
        MinimizeBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        CloseBtn.Click += (_, _) => Close();
        UrlBox.TextChanged += (_, _) => SetError(UrlError, null);
        FolderBox.TextChanged += (_, _) => SetError(FolderError, null);

        HeaderBar.MouseLeftButtonDown += (_, _) =>
        {
            // DragMove tira si el botón ya se soltó (click muy corto).
            try { DragMove(); } catch (InvalidOperationException) { }
        };
        PreviewKeyDown += OnPreviewKeyDown;
        Output.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnOutputScroll));

        Loaded += (_, _) => FocusUrl();
        Activated += (_, _) =>
        {
            if (!_focusUrlOnActivate) return;
            _focusUrlOnActivate = false;
            FocusUrl();
        };
        Closing += (_, e) =>
        {
            // Al apagarse la app, WPF ignora este Cancel y la ventana se cierra igual: no la traba.
            if (!IsRunning) return;
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => { if (IsLoaded) WindowState = WindowState.Minimized; });
        };
        Closed += (_, _) => StopOnShutdown();

        UpdateRunningUi();
        if (YtDlpRunner.FindExecutable() is null) ShowNotInstalled();
        else SetStatus(Loc.T("YtDlp.StatusIdle"));
    }

    /// <summary>Foco en la URL con todo seleccionado: lo próximo que se pegue la reemplaza.</summary>
    public void FocusUrl()
    {
        UrlBox.Focus();
        UrlBox.SelectAll();
    }

    // ── Descarga ──────────────────────────────────────────────────────────────

    private async Task StartAsync()
    {
        if (IsRunning || _checkingFolder) return;

        string url = UrlBox.Text.Trim();
        // "Copiar como ruta de acceso" del Explorer trae comillas.
        string folder = FolderBox.Text.Trim().Trim('"');

        string? urlError = url == "" ? Loc.T("YtDlp.ErrUrlEmpty")
            : YtDlpRunner.IsValidUrl(url) ? null : Loc.T("YtDlp.ErrUrlInvalid");
        string? folderError;
        _checkingFolder = true;
        try { folderError = await CheckFolderAsync(folder); }
        finally { _checkingFolder = false; }
        SetError(UrlError, urlError);
        SetError(FolderError, folderError);
        if (urlError is not null) { FocusUrl(); return; }
        if (folderError is not null) { FolderBox.Focus(); FolderBox.SelectAll(); return; }

        string? exe = YtDlpRunner.FindExecutable();
        if (exe is null) { ShowNotInstalled(); return; }

        folder = Path.GetFullPath(folder);
        FolderBox.Text = folder;
        _lastFolder = folder;

        ClearOutput();
        _cancel = new CancellationTokenSource();
        Progress.IsIndeterminate = true;
        Progress.Visibility = Visibility.Visible;
        SetStatus(Loc.T("YtDlp.StatusStarting"));
        UpdateRunningUi();

        // Progress<T> captura el contexto de UI: las tandas y el final llegan en orden a este hilo.
        _job = YtDlpRunner.RunAsync(exe, url, folder, new Progress<IReadOnlyList<string>>(AppendLines),
            _cancel.Token);
        YtDlpResult result = await _job;

        _cancel.Dispose();
        _cancel = null;
        _job = null;
        Finish(result, url, folder);
    }

    private void Finish(YtDlpResult result, string url, string folder)
    {
        bool ok = result.Outcome == YtDlpOutcome.Succeeded;
        Progress.IsIndeterminate = false;
        Progress.Value = ok ? 100 : 0;
        Progress.Visibility = ok ? Visibility.Visible : Visibility.Hidden;
        SetStatus(result.Outcome switch
        {
            YtDlpOutcome.Succeeded => string.Format(Loc.T("YtDlp.StatusDone"), folder),
            YtDlpOutcome.Cancelled => Loc.T("YtDlp.StatusCancelled"),
            YtDlpOutcome.NotStarted => string.Format(Loc.T("YtDlp.StatusNotStarted"), result.Detail),
            _ => Loc.T("YtDlp.StatusFailed"),
        }, isError: result.Outcome is YtDlpOutcome.Failed or YtDlpOutcome.NotStarted);
        UpdateRunningUi();

        // Foreground REAL y no IsActive: WPF no siempre lo mantiene al día (ver CloseOnDeactivate).
        bool inFront = WindowMethods.GetForegroundWindow() == new WindowInteropHelper(this).Handle;

        // Si mientras tanto se escribió otra URL, no se toca: seleccionarla haría que la próxima tecla
        // la borre. Y sin ser la ventana activa el foco espera: pedirlo ahora se lo sacaría a otra
        // ventana nuestra (Notas, la config).
        if (ok && UrlBox.Text.Trim() == url)
        {
            if (inFront) FocusUrl();
            else _focusUrlOnActivate = true;
        }

        if (inFront || result.Outcome == YtDlpOutcome.Cancelled) return;
        if (ok) Toasts.Info(Loc.T("YtDlp.ToastDone"), folder);
        else Toasts.Error(Loc.T("YtDlp.ToastFailed"), url);
    }

    private void CancelDownload()
    {
        if (_cancel is null) return;
        _cancel.Cancel();
        CancelBtn.IsEnabled = false; // el estado dice por qué: está cancelando
        SetStatus(Loc.T("YtDlp.StatusCancelling"));
    }

    /// <summary>
    /// Con una descarga viva, la ventana sólo llega a cerrarse si se apaga la app. Se corta acá porque
    /// yt-dlp no es hijo nuestro: seguiría solo, sin nada desde donde verlo o pararlo. La espera tiene
    /// tope para no demorar la salida (OnExit termina matando este proceso, y al runner con él).
    /// </summary>
    private void StopOnShutdown()
    {
        if (_cancel is null) return;
        try
        {
            _cancel.Cancel();
            _job?.Wait(TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    // ── Carpeta ───────────────────────────────────────────────────────────────

    /// <summary>
    /// null = sirve. Se exige ruta completa (una relativa caería donde vive el exe) y que exista: crear
    /// una carpeta por un error de tipeo esconde la descarga.
    /// Fuera del hilo de UI y con tope: una carpeta de red caída tarda ~20s en contestar, y en este
    /// hilo vive el hook global de teclado.
    /// </summary>
    private static async Task<string?> CheckFolderAsync(string folder)
    {
        if (folder == "") return Loc.T("YtDlp.ErrFolderEmpty");
        if (!Path.IsPathFullyQualified(folder)) return Loc.T("YtDlp.ErrFolderRelative");
        var exists = Task.Run(() => Directory.Exists(folder));
        if (await Task.WhenAny(exists, Task.Delay(TimeSpan.FromSeconds(4))) != exists)
            return Loc.T("YtDlp.ErrFolderUnreachable");
        return await exists ? null : Loc.T("YtDlp.ErrFolderMissing");
    }

    private async Task BrowseAsync()
    {
        string current = FolderBox.Text.Trim().Trim('"');
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("YtDlp.BrowseTitle") };
        if (await CheckFolderAsync(current) is null) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    private async Task OpenFolderAsync()
    {
        string folder = FolderBox.Text.Trim().Trim('"');
        string? error = await CheckFolderAsync(folder);
        SetError(FolderError, error);
        if (error is not null) { FolderBox.Focus(); return; }
        try { UnelevatedLauncher.StartShellTarget(Path.GetFullPath(folder)); }
        catch (Exception ex) { SetError(FolderError, ex.Message); }
    }

    // ── Salida ────────────────────────────────────────────────────────────────

    private void AppendLines(IReadOnlyList<string> lines)
    {
        YtDlpProgress? latest = null;
        foreach (string line in lines)
        {
            if (YtDlpProgress.TryParse(line, out var progress))
            {
                latest = progress;
                if (_progressRun is not null) _progressRun.Text = line;
                else _progressRun = AppendLine(line);
            }
            else
            {
                _progressRun = null; // la línea de avance que quedó (el 100%) ya es historia
                AppendLine(line);
            }
        }
        if (latest is { } p && _cancel is { IsCancellationRequested: false }) ShowProgress(p);
    }

    private Run AppendLine(string text)
    {
        var run = new Run(text);
        if (text.StartsWith("ERROR", StringComparison.Ordinal)) run.Foreground = ErrorBrush;
        else if (text.StartsWith("WARNING", StringComparison.Ordinal)) run.Foreground = WarningBrush;
        _doc.Blocks.Add(new Paragraph(run) { Margin = new Thickness(0) });
        while (_doc.Blocks.Count > MaxLines) _doc.Blocks.Remove(_doc.Blocks.FirstBlock);
        return run;
    }

    private void ClearOutput()
    {
        _doc.Blocks.Clear();
        _progressRun = null;
        _followTail = true;
    }

    /// <summary>
    /// Sigue el final sólo si ya se estaba abajo. Que el contenido crezca no es un gesto del usuario;
    /// moverse sin que nada haya cambiado de tamaño, sí.
    /// </summary>
    private void OnOutputScroll(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            _followTail = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 4;
        else if (_followTail)
            Output.ScrollToEnd();
    }

    private void ShowProgress(YtDlpProgress p)
    {
        // Un video baja en varios archivos (imagen y sonido), así que se llega a 100% más de una vez:
        // sólo el final del proceso es "terminó".
        bool fileDone = p.Percent >= 100;
        Progress.IsIndeterminate = fileDone || p.Percent is null;
        Progress.Value = p.Percent ?? 0;
        if (fileDone) { SetStatus(Loc.T("YtDlp.StatusFileDone")); return; }

        string text = p.Percent is { } percent
            ? string.Format(Loc.T("YtDlp.StatusDownloading"), percent.ToString("0.0", CultureInfo.CurrentCulture))
            : string.Format(Loc.T("YtDlp.StatusDownloadingSize"), p.Downloaded);
        if (p.Speed != "") text += "  ·  " + p.Speed;
        if (p.Eta != "") text += "  ·  " + string.Format(Loc.T("YtDlp.StatusEta"), p.Eta);
        SetStatus(text);
    }

    private void ShowNotInstalled()
    {
        SetStatus(Loc.T("YtDlp.StatusNotInstalled"), isError: true);
        ClearOutput();
        AppendLine(YtDlpRunner.InstallCommand); // en la salida porque de ahí se puede copiar
    }

    // ── Estado ────────────────────────────────────────────────────────────────

    private void UpdateRunningUi()
    {
        bool cancelHadFocus = CancelBtn.IsKeyboardFocused;
        bool downloadHadFocus = DownloadBtn.IsKeyboardFocused;

        DownloadBtn.Visibility = IsRunning ? Visibility.Collapsed : Visibility.Visible;
        CancelBtn.Visibility = IsRunning ? Visibility.Visible : Visibility.Collapsed;
        CancelBtn.IsEnabled = true;
        // En curso no hay «Cerrar»: Esc y «Minimizar» son lo mismo, y el pie lo dice.
        CloseBtn.Visibility = IsRunning ? Visibility.Collapsed : Visibility.Visible;
        CloseBtn.IsCancel = !IsRunning;
        MinimizeBtn.IsCancel = IsRunning;
        HintText.Text = Loc.T(IsRunning ? "YtDlp.HintRunning" : "YtDlp.HintIdle");

        // El botón enfocado desaparece: el foco pasa al que ocupa su lugar en vez de perderse.
        if (downloadHadFocus && IsRunning) CancelBtn.Focus();
        else if (cancelHadFocus && !IsRunning) DownloadBtn.Focus();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // En curso no hay botón por defecto: sin esto, Enter en un campo no haría nada y parecería roto.
        if (e.Key != Key.Enter || !IsRunning || e.OriginalSource is not TextBox) return;
        e.Handled = true;
        SetError(UrlError, Loc.T("YtDlp.ErrBusy"));
    }

    private void SetStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = isError ? ErrorBrush : (Brush)FindResource("Fg");
    }

    private static void SetError(TextBlock target, string? message)
    {
        target.Text = message ?? "";
        target.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
