using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AmpzDesktopBooster.Interop;

namespace AmpzDesktopBooster.Apps;

public enum YtDlpOutcome
{
    Succeeded,
    /// <summary>yt-dlp corrió y terminó mal (el motivo está en su salida), o murió sin avisar.</summary>
    Failed,
    Cancelled,
    /// <summary>No llegó a arrancar: el motivo va en <see cref="YtDlpResult.Detail"/>.</summary>
    NotStarted,
}

public readonly record struct YtDlpResult(YtDlpOutcome Outcome, string Detail = "");

/// <summary>
/// Una línea de avance de yt-dlp. Speed / Eta van vacíos cuando todavía no los sabe. Percent es null
/// si el servidor no informa el tamaño total: ahí sólo se conoce lo ya bajado (<c>Downloaded</c>).
/// </summary>
public readonly partial record struct YtDlpProgress(double? Percent, string Downloaded, string Speed, string Eta)
{
    [GeneratedRegex(@"^\[download\]\s+(?<pct>\d+(?:\.\d+)?)%\s+of\b(?:.*?\bat\s+(?<speed>Unknown B/s|\S+))?(?:.*?\bETA\s+(?<eta>\S+))?")]
    private static partial Regex LineRegex();

    // Sin tamaño total: «[download]   15.00KiB at  120.00KiB/s (00:00:01)».
    [GeneratedRegex(@"^\[download\]\s+(?<size>\d+(?:\.\d+)?[KMGTPEZY]?i?B)\s+at\s+(?<speed>Unknown B/s|\S+)")]
    private static partial Regex UnknownTotalRegex();

    public static bool TryParse(string line, out YtDlpProgress progress)
    {
        progress = default;
        var u = UnknownTotalRegex().Match(line);
        if (u.Success)
        {
            progress = new YtDlpProgress(null, u.Groups["size"].Value, Known(u.Groups["speed"].Value), "");
            return true;
        }
        var m = LineRegex().Match(line);
        if (!m.Success || !double.TryParse(m.Groups["pct"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double pct)) return false;
        progress = new YtDlpProgress(pct, "", Known(m.Groups["speed"].Value), Known(m.Groups["eta"].Value));
        return true;

        static string Known(string v) => v.StartsWith("Unknown", StringComparison.Ordinal) ? "" : v;
    }
}

/// <summary>
/// Corre UNA descarga de yt-dlp y entrega su consola en vivo. No conoce WPF.
///
/// POR QUÉ UN LOG Y NO UN PIPE: la app corre elevada y yt-dlp tiene que nacer DE-elevado (ver
/// <see cref="UnelevatedLauncher"/>), así que su padre declarado es explorer.exe y no puede heredar
/// pipes nuestros. En vez de RedirectStandardOutput, un cmd redirige la salida a un archivo temporal
/// que se va leyendo a medida que crece, y al terminar deja <c>done.txt</c> con el resultado (el
/// Process devuelto sale de GetProcessById: su ExitCode no está disponible).
///
/// LA URL Y LA CARPETA NUNCA VAN EN LA LÍNEA DE COMANDOS: son texto pegado por el usuario y pasarían
/// por el parser de cmd (un <c>&amp;</c> parte el comando) y por el de opciones de yt-dlp. Viajan en
/// archivos: <c>url.txt</c> (lista de URLs) y <c>job.conf</c> (opciones).
/// </summary>
public static partial class YtDlpRunner
{
    public const string InstallCommand = "winget install yt-dlp.yt-dlp";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(120);
    private static readonly UTF8Encoding Utf8NoBom = new(false); // con BOM, yt-dlp lee la 1ra línea mal

    private static string JobsRoot => Path.Combine(Path.GetTempPath(), "AmpzDesktopBooster-ytdlp");

    /// <summary>
    /// Primero el enlace de winget: el PATH de este proceso es el de cuando arrancó, así que recién
    /// instalado yt-dlp todavía no figura ahí. null = no está instalado.
    /// </summary>
    public static string? FindExecutable() =>
        AppDetector.FirstExisting(@"%LOCALAPPDATA%\Microsoft\WinGet\Links\yt-dlp.exe")
        ?? AppDetector.InPath("yt-dlp.exe");

    /// <summary>
    /// Sólo http/https absolutas y de UNA pieza. Un espacio adentro se rechaza además de los
    /// caracteres de control: suelen ser dos URLs pegadas juntas, y en url.txt «algo #resto» se corta.
    /// </summary>
    public static bool IsValidUrl(string url) =>
        !url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host != "";

    /// <summary>
    /// Descarga <paramref name="url"/> en <paramref name="folder"/>. Las líneas llegan por
    /// <paramref name="lines"/> en tandas. Nunca tira: toda falla vuelve como resultado.
    /// </summary>
    public static Task<YtDlpResult> RunAsync(string exe, string url, string folder,
        IProgress<IReadOnlyList<string>> lines, CancellationToken cancel) =>
        Task.Run(async () =>
        {
            string job = Path.Combine(JobsRoot, Guid.NewGuid().ToString("N"));
            try
            {
                SweepStaleJobs();
                return await RunJobAsync(job, exe, url, folder, lines, cancel).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new YtDlpResult(YtDlpOutcome.NotStarted, ex.Message);
            }
            finally
            {
                _ = DeleteJobAsync(job);
            }
        });

    private static async Task<YtDlpResult> RunJobAsync(string job, string exe, string url, string folder,
        IProgress<IReadOnlyList<string>> lines, CancellationToken cancel)
    {
        // La UI ya validó; se repite acá porque de esto depende que el archivo de opciones sea seguro.
        if (!IsValidUrl(url) || folder.Any(c => c == '"' || char.IsControl(c)))
            return new YtDlpResult(YtDlpOutcome.NotStarted, "URL / folder");

        Directory.CreateDirectory(job);
        string urlFile = Path.Combine(job, "url.txt"), conf = Path.Combine(job, "job.conf");
        string log = Path.Combine(job, "log.txt"), done = Path.Combine(job, "done.txt");
        File.WriteAllText(urlFile, url + "\n", Utf8NoBom);
        // Barras normales: yt-dlp parsea el archivo como un shell y la invertida sería un escape.
        File.WriteAllText(conf, $"-P \"{EscapeVars(Forward(folder))}\"\n-a \"{Forward(urlFile)}\"\n", Utf8NoBom);

        if (cancel.IsCancellationRequested) return new YtDlpResult(YtDlpOutcome.Cancelled);

        // --no-playlist: una URL de video con «&list=» baja ESE video; una de playlist pura baja todo.
        // <nul: si algo preguntara por consola, nadie podría contestarle y quedaría colgado.
        string command =
            $"\"{exe}\" --config-locations \"{conf}\" --newline --no-colors --encoding utf-8 --no-playlist " +
            $"<nul >\"{log}\" 2>&1 && (echo ok>\"{done}\") || (echo fail>\"{done}\")";
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            // Arguments crudo y no ArgumentList: con /s, cmd saca SÓLO la primera y la última comilla.
            Arguments = $"/d /s /c \"{command}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        // El yt-dlp.exe se desempaqueta en TEMP (~30 MB) y al cancelar muere sin borrarlo. Dentro de
        // la carpeta del trabajo, se va con ella.
        psi.Environment["TEMP"] = job;
        psi.Environment["TMP"] = job;

        using Process? process = UnelevatedLauncher.Start(psi);
        // Retener el handle fija el PID: sin esto, un PID reciclado se leería como "sigue vivo".
        try { _ = process?.Handle; } catch { /* ya terminó: lo dice done.txt */ }

        // null = terminó antes de poder abrirlo (done.txt aparece enseguida) o no arrancó nunca.
        var noProcessLimit = Stopwatch.StartNew();
        var sinceKill = new Stopwatch();

        using var tail = new LogTail(log);
        while (true)
        {
            if (cancel.IsCancellationRequested && process is not null
                && (!sinceKill.IsRunning || sinceKill.ElapsedMilliseconds > 1000))
            {
                // Se reintenta hasta que muera de verdad: decir "cancelada" con yt-dlp vivo sería mentir.
                try { process.Kill(entireProcessTree: true); } catch { }
                sinceKill.Restart();
            }

            // El fin se mira ANTES de leer: así la última lectura incluye todo lo escrito.
            bool ended = File.Exists(done)
                || (process is null ? noProcessLimit.ElapsedMilliseconds > 5000 : HasExited(process));
            var batch = tail.ReadNew(flush: ended);
            if (batch.Count > 0) lines.Report(batch);
            if (ended) break;

            try
            {
                // Ya cancelado, el token cortaría la espera al instante y esto giraría en vacío.
                await Task.Delay(PollInterval, sinceKill.IsRunning ? CancellationToken.None : cancel)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        string? verdict = await ReadVerdictAsync(done).ConfigureAwait(false);
        if (verdict == "ok") return new YtDlpResult(YtDlpOutcome.Succeeded); // terminó antes que la cancelación
        if (cancel.IsCancellationRequested) return new YtDlpResult(YtDlpOutcome.Cancelled);
        if (process is null && verdict is null && !File.Exists(log))
            return new YtDlpResult(YtDlpOutcome.NotStarted, "cmd.exe");
        return new YtDlpResult(YtDlpOutcome.Failed);
    }

    private static string Forward(string path) => path.Replace('\\', '/');

    /// <summary>
    /// yt-dlp expande %VAR% y $VAR en la ruta (os.path.expandvars de Python): una carpeta llamada
    /// «%OS%» terminaba siendo OTRA. Se escapan duplicándolos, salvo entre comillas simples, donde
    /// esa función no expande nada y el doble quedaría literal.
    /// </summary>
    private static string EscapeVars(string path)
    {
        var sb = new StringBuilder(path.Length);
        bool quoted = false;
        foreach (char c in path)
        {
            if (c == '\'') quoted = !quoted;
            sb.Append(c);
            if (!quoted && c is ('%' or '$')) sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch { return true; }
    }

    /// <summary>done.txt existe un instante antes de tener contenido (cmd lo crea y después escribe).</summary>
    private static async Task<string?> ReadVerdictAsync(string done)
    {
        for (int i = 0; i < 20 && File.Exists(done); i++)
        {
            try
            {
                string text = File.ReadAllText(done).Trim();
                if (text != "") return text;
            }
            catch { /* cmd todavía lo tiene tomado */ }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return null;
    }

    // ── Temporales ────────────────────────────────────────────────────────────

    private static async Task DeleteJobAsync(string job)
    {
        // El hijo puede soltar el log un momento después de terminar.
        for (int i = 0; i < 10; i++)
        {
            try
            {
                if (Directory.Exists(job)) Directory.Delete(job, recursive: true);
                return;
            }
            catch { await Task.Delay(300).ConfigureAwait(false); }
        }
    }

    /// <summary>Barre lo que dejó una sesión que murió a mitad de una descarga.</summary>
    private static void SweepStaleJobs()
    {
        try
        {
            if (!Directory.Exists(JobsRoot)) return;
            foreach (string dir in Directory.EnumerateDirectories(JobsRoot))
            {
                // Sólo carpetas con NUESTRO formato de nombre: esto borra recursivo.
                if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) continue;
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < TimeSpan.FromDays(1)) continue;
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch { /* limpieza de cortesía: nunca frena una descarga */ }
    }

    // ── Lectura del log ───────────────────────────────────────────────────────

    // --no-colors no alcanza a los programas que yt-dlp llama (deno emite escapes igual).
    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex AnsiRegex();

    /// <summary>Lee lo nuevo de un archivo que otro proceso está escribiendo y lo parte en líneas.</summary>
    private sealed class LogTail(string path) : IDisposable
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder(); // guarda un carácter partido entre lecturas
        private readonly byte[] _bytes = new byte[16 * 1024];
        private readonly char[] _chars = new char[16 * 1024 + 1];
        private readonly StringBuilder _partial = new();
        private FileStream? _stream;
        private bool _lastWasCr;

        public List<string> ReadNew(bool flush)
        {
            var result = new List<string>();
            try
            {
                if (_stream is null && File.Exists(path))
                    _stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);

                int read;
                while (_stream is not null && (read = _stream.Read(_bytes, 0, _bytes.Length)) > 0)
                    Split(_decoder.GetChars(_bytes, 0, read, _chars, 0), result);
            }
            catch (IOException) { /* recién creado y tomado: la próxima vuelta lo lee */ }

            if (flush && _partial.Length > 0) Emit(result);
            return result;
        }

        private void Split(int count, List<string> result)
        {
            for (int i = 0; i < count; i++)
            {
                char c = _chars[i];
                // \r, \n y \r\n cierran línea; el \n de un \r\n no agrega una vacía (pueden llegar
                // en lecturas distintas, por eso el estado).
                if (c == '\n' && _lastWasCr) { _lastWasCr = false; continue; }
                _lastWasCr = c == '\r';
                if (c is '\r' or '\n') Emit(result);
                else _partial.Append(c);
            }
        }

        private void Emit(List<string> result)
        {
            result.Add(AnsiRegex().Replace(_partial.ToString(), ""));
            _partial.Clear();
        }

        public void Dispose() => _stream?.Dispose();
    }
}
