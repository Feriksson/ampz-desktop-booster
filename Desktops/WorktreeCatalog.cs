using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AmpzDesktopBooster.Desktops;

/// <summary>
/// Un checkout donde corre una plantilla: <see cref="Number"/> = N (0 = la raíz del repo, el
/// integrador) y <see cref="Root"/> = su carpeta. Un worktree es una INSTANCIA del repo, no un
/// espacio ni un contexto: no tiene scope propio, vive dentro del scope que conoce la raíz.
/// </summary>
public readonly record struct WorktreeInstance(int Number, string Root);

/// <summary>
/// Qué worktrees tiene un repo, según <c>git worktree list --porcelain</c> corrido en su raíz.
///
/// POR QUÉ GIT Y NO MIRAR LA CARPETA "worktrees\": git es la fuente de verdad de qué worktrees
/// existen (un worktree puede vivir en cualquier lado, y una carpeta suelta en "worktrees\" puede ser
/// un resto de uno que ya se borró). Que los worktrees aparezcan SOLOS al crearlos es la mitad de la
/// feature: si hubiera que anotarlos a mano, volveríamos a las copias por worktree.
///
/// Reglas de N: la raíz configurada es SIEMPRE wt0; el resto toma el número final del nombre de su
/// carpeta ("wt-desk-02" → 2), y uno sin número —o con uno que ya está tomado— toma el primero libre.
/// Así N es estable aunque git cambie el orden en que lista, y coincide con el nombre que el usuario
/// ya usa para hablar de cada worktree.
///
/// Degradar SIEMPRE, nunca romper: git ausente, la raíz que no es un repo, un timeout o cualquier
/// error → sólo wt0. El resultado se CACHEA por raíz (la consulta corre en el thread de UI: una vez
/// por raíz y por apertura de la ventana de Servicios, no en cada tecla ni en cada refresco de estado).
/// </summary>
public static class WorktreeCatalog
{
    /// <summary>
    /// Tope de espera a git. Corre en el thread de UI, así que el peor caso tiene que ser corto: un
    /// repo sano contesta en decenas de ms; si git se cuelga (credenciales, un disco de red dormido),
    /// preferimos ver sólo wt0 a congelar la barra.
    /// </summary>
    private const int GitTimeoutMs = 2000;

    private static readonly Dictionary<string, IReadOnlyList<WorktreeInstance>> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Número final del nombre de carpeta: "wt-desk-02" → "02".</summary>
    private static readonly Regex TrailingDigits = new(@"(\d+)$", RegexOptions.Compiled);

    /// <summary>
    /// Instancias del repo de <paramref name="repoRoot"/>, ordenadas por N (wt0 primero). Usa el
    /// caché; la primera vez por raíz consulta a git. Raíz vacía → lista vacía (no hay repo).
    /// </summary>
    public static IReadOnlyList<WorktreeInstance> Get(string? repoRoot)
    {
        string root = Normalize(repoRoot);
        if (root == "") return Array.Empty<WorktreeInstance>();

        if (_cache.TryGetValue(root, out var cached)) return cached;
        var detected = Detect(root);
        _cache[root] = detected;
        return detected;
    }

    /// <summary>
    /// Olvida lo cacheado: la próxima consulta vuelve a preguntarle a git. Lo llama la ventana de
    /// Servicios al abrirse — es el momento en que querés ver el worktree que creaste recién.
    /// </summary>
    public static void Invalidate() => _cache.Clear();

    /// <summary>
    /// Path comparable: absoluto, con '\' y sin barra final. git en Windows devuelve "C:/…", y sin
    /// normalizar la raíz configurada no coincidiría nunca con la que lista git como principal.
    /// </summary>
    public static string Normalize(string? path)
    {
        string p = (path ?? "").Trim().Trim('"');
        if (p == "") return "";
        try { p = Path.GetFullPath(p.Replace('/', '\\')); }
        catch { return p; } // path inválido: se devuelve tal cual y no va a existir en disco
        return p.Length > 3 ? p.TrimEnd('\\') : p; // "C:\" se queda con su barra
    }

    private static IReadOnlyList<WorktreeInstance> Detect(string root)
    {
        var result = new List<WorktreeInstance> { new(0, root) };

        foreach (var path in ListWorktreePaths(root))
        {
            string wt = Normalize(path);
            if (wt == "" || string.Equals(wt, root, StringComparison.OrdinalIgnoreCase)) continue;
            // Un worktree cuya carpeta ya no existe (borrada a mano, sin `git worktree prune`) no es
            // una instancia: lanzarle comandos sólo daría pestañas con error.
            if (!Directory.Exists(wt)) continue;

            // El número sale de la carpeta del worktree y, si no tiene, de su carpeta PADRE: hay repos
            // que anidan el checkout ("worktrees\wt-desk-01\laravel-shopbe -dev"), y ahí el número
            // que el usuario usa para nombrarlo está un nivel arriba.
            int n = TrailingNumber(Path.GetFileName(wt));
            if (n <= 0) n = TrailingNumber(Path.GetFileName(Path.GetDirectoryName(wt) ?? ""));
            if (n <= 0 || result.Any(r => r.Number == n))
            {
                n = 1;
                while (result.Any(r => r.Number == n)) n++;
            }
            result.Add(new WorktreeInstance(n, wt));
        }

        return result.OrderBy(r => r.Number).ToList();
    }

    /// <summary>Número final de un nombre de carpeta ("wt-desk-02" → 2), o 0 si no termina en dígitos.</summary>
    public static int TrailingNumber(string name)
    {
        var m = TrailingDigits.Match(name);
        return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
    }

    /// <summary>
    /// Los paths que lista git (incluye el checkout principal), o ninguno si algo falla.
    ///
    /// <c>-c safe.directory=*</c> NO es un descuido de seguridad sino lo que hace que esto funcione
    /// con la app ELEVADA (corre así siempre, ver la tarea programada): el repo es del usuario normal
    /// y git, visto desde un token de administrador, lo rechaza por "dubious ownership" — sin esto el
    /// resultado sería siempre "sólo wt0" sin ningún error a la vista. El comando es de SÓLO LECTURA
    /// (listar worktrees) y no ejecuta hooks, que es lo que safe.directory protege.
    /// </summary>
    private static IEnumerable<string> ListWorktreePaths(string root)
    {
        if (!Directory.Exists(root)) return Array.Empty<string>();

        try
        {
            var psi = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = root,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("safe.directory=*");
            psi.ArgumentList.Add("worktree");
            psi.ArgumentList.Add("list");
            psi.ArgumentList.Add("--porcelain");

            using var proc = Process.Start(psi);
            if (proc is null) return Array.Empty<string>();

            // Lectura ASÍNCRONA de las dos salidas: leyendo una sincrónicamente, un stderr que llena
            // su buffer bloquea a git y el WaitForExit termina en timeout aunque git haya contestado.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(GitTimeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ya terminó o no se puede: da igual */ }
                return Array.Empty<string>();
            }
            if (proc.ExitCode != 0 || !stdout.Wait(500)) return Array.Empty<string>();
            _ = stderr;

            // Porcelain: un bloque por worktree, la primera línea es "worktree <path>". Los "bare" no
            // tienen checkout donde correr nada.
            var paths = new List<string>();
            string? current = null;
            bool bare = false;
            foreach (var raw in stdout.Result.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    if (current is not null && !bare) paths.Add(current);
                    current = line["worktree ".Length..];
                    bare = false;
                }
                else if (line == "bare") bare = true;
            }
            if (current is not null && !bare) paths.Add(current);
            return paths;
        }
        catch
        {
            // git no instalado (Win32Exception), sin permisos, lo que sea: sólo wt0.
            return Array.Empty<string>();
        }
    }
}
