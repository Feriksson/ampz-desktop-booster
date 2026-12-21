using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AmpzDesktopBooster.Persistence;

namespace AmpzDesktopBooster.Desktops;

/// <summary>Qué hizo la migración en un scope: cuántas entradas fusionó en cuántas plantillas, y la raíz.</summary>
public readonly record struct WorktreeMigrationScope(string ScopeKey, string Root, int Entries, int Templates);

/// <summary>
/// Convierte los servicios DUPLICADOS por worktree que ya había en el catálogo en plantillas
/// (<see cref="ServiceEntry.PerWorktree"/>). Nace del catálogo real que motivó la feature: Synxs Suite
/// con 6 comandos × 4 worktrees = 24 entradas a mano.
///
/// ⚠ CONSERVADORA A PROPÓSITO: la regla es "ante la duda, no tocar". Fusionar mal pierde datos que
/// el usuario no sabe que tenía (un flag distinto, un directorio que no seguía el patrón), mientras
/// que NO fusionar sólo deja las cosas como estaban — que funcionaban. Por eso, dentro de UN scope:
///   · Se agrupa sólo lo IDÉNTICO en comando, URL y los tres flags. Dos copias con autoStart distinto
///     NO son la misma plantilla: fusionarlas tiraría la diferencia a la basura.
///   · Los directorios tienen que ser exactamente "&lt;raíz&gt;\&lt;rel&gt;" (wt0) y
///     "&lt;raíz&gt;\worktrees\&lt;nombre-con-número&gt;\&lt;rel&gt;" (wtN), con UNA raíz y UN rel para
///     todo el grupo, N distintos y al menos dos instancias. Un miembro que no encaja descarta el
///     grupo ENTERO (no se fusiona "lo que se pueda"): una plantilla que cubre wt1..3 y deja wt0 suelto
///     al lado sería una tercera forma de tener el mismo comando.
///   · Todas las plantillas de un scope comparten la raíz del scope: si dos grupos apuntan a raíces
///     distintas, o el scope ya tenía otra, el scope entero queda como está.
///   · Puerto 0 en todos → plantilla sin puerto; mezcla de 0 y no-0 → no se fusiona.
/// Lo que no encaja queda EXACTAMENTE como estaba.
///
/// Es pura (no toca disco): <see cref="ProjectStore"/> hace el backup antes de llamarla y persiste
/// después. Así la regla se puede leer entera acá sin la mecánica de archivos en el medio.
/// </summary>
public static class WorktreeTemplateMigration
{
    private const string WorktreesSegment = @"\worktrees\";

    /// <summary>Migra lo que encaje en <paramref name="data"/> (in situ). Devuelve un informe por scope tocado.</summary>
    public static List<WorktreeMigrationScope> Apply(ProjectData data)
    {
        var report = new List<WorktreeMigrationScope>();

        foreach (var key in data.Services.Keys.ToList())
        {
            var list = data.Services[key];
            string existingRoot = data.RepoRoots.FirstOrDefault(
                kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value ?? "";

            var groups = PlanScope(key, list);
            if (groups.Count == 0) continue;

            var roots = groups.Select(g => g.Root).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (roots.Count != 1) continue; // dos repos en un scope: no hay UNA raíz que anotarle
            string root = roots[0];
            if (existingRoot != "" &&
                !string.Equals(WorktreeCatalog.Normalize(existingRoot), root, StringComparison.OrdinalIgnoreCase))
                continue;

            // Se reconstruye la lista en el MISMO orden: la plantilla ocupa el lugar del primer
            // miembro de su grupo y el resto de los miembros desaparece.
            var memberOf = new Dictionary<ServiceEntry, Group>(ReferenceEqualityComparer.Instance);
            foreach (var g in groups)
                foreach (var m in g.Members)
                    memberOf[m.Entry] = g;

            var rebuilt = new List<ServiceEntry>();
            var emitted = new HashSet<Group>();
            foreach (var e in list)
            {
                if (!memberOf.TryGetValue(e, out var g)) { rebuilt.Add(e); continue; }
                if (emitted.Add(g)) rebuilt.Add(g.Template);
            }

            data.Services[key] = rebuilt;
            if (existingRoot == "") data.RepoRoots[key] = root;
            report.Add(new WorktreeMigrationScope(key, root, groups.Sum(g => g.Members.Count), groups.Count));
        }

        return report;
    }

    private sealed record Member(ServiceEntry Entry, int Number);

    private sealed class Group
    {
        public required string Root { get; init; }
        public required List<Member> Members { get; init; }
        public required ServiceEntry Template { get; init; }
    }

    /// <summary>Dónde cae un directorio respecto del patrón de worktrees.</summary>
    private readonly record struct DirShape(bool IsWorktree, string Root, string Rel, int Number, string Full);

    private static List<Group> PlanScope(string scopeKey, List<ServiceEntry> entries)
    {
        var result = new List<Group>();
        string context = ContextName(scopeKey);

        var candidates = entries.Where(e => !e.PerWorktree && e.Command.Trim() != "" && e.WorkDir.Trim() != "");
        foreach (var group in candidates.GroupBy(GroupKey))
        {
            var members = group.ToList();
            if (members.Count < 2) continue;
            if (TryBuild(members, context) is { } g) result.Add(g);
        }
        return result;
    }

    /// <summary>Huella de "es el mismo comando": comando, URL y los TRES flags (ver el doc de la clase).</summary>
    private static string GroupKey(ServiceEntry e) => string.Join("\u001F",
        e.Command.Trim(), e.Url.Trim(), e.AutoStart?.ToString() ?? "null",
        e.CloseOnExit.ToString(), e.RunElevated.ToString());

    private static Group? TryBuild(List<ServiceEntry> entries, string context)
    {
        var shapes = entries.Select(e => (Entry: e, Shape: Shape(e.WorkDir))).ToList();

        // La raíz y el rel salen de los miembros que ESTÁN en worktrees\: sin ninguno no hay patrón
        // del que derivarlos (dos copias en wt0 son un duplicado común, no un juego de worktrees).
        var wts = shapes.Where(s => s.Shape.IsWorktree).ToList();
        if (wts.Count == 0) return null;
        if (wts.Any(s => s.Shape.Number <= 0)) return null; // un "worktrees\algo" sin número: no encaja

        string root = wts[0].Shape.Root, rel = wts[0].Shape.Rel;
        if (wts.Any(s => !Same(s.Shape.Root, root) || !Same(s.Shape.Rel, rel))) return null;

        string wt0Dir = rel == "" ? root : Path.Combine(root, rel);
        var members = new List<Member>();
        foreach (var (e, shape) in shapes)
        {
            if (shape.IsWorktree) { members.Add(new Member(e, shape.Number)); continue; }
            // wt0: tiene que ser EXACTAMENTE la raíz + el mismo rel. Shopbe es el caso que esto
            // protege: su wt0 vive en otro repo hermano, y forzarlo lo mandaría a correr en otra carpeta.
            if (!Same(shape.Full, wt0Dir)) return null;
            members.Add(new Member(e, 0));
        }

        if (members.Select(m => m.Number).Distinct().Count() != members.Count) return null; // dos copias del mismo N
        members = members.OrderBy(m => m.Number).ToList();

        if (!TryBasePort(members, out int basePort, out var overrides)) return null;

        var first = members[0].Entry;
        var template = first.Clone();
        template.Title = PickTitle(members, context);
        template.WorkDir = rel;
        template.Port = basePort;
        template.PerWorktree = true;
        template.PortOverrides = overrides;

        return new Group { Root = root, Members = members, Template = template };
    }

    /// <summary>
    /// Base = la que hace coincidir a la MAYORÍA de las instancias con base + N; las que no, quedan
    /// como excepción con su puerto de siempre (el NPM del integrador en 5178 con wt1..3 en 5181..5183
    /// da base 5180 y la excepción wt0 = 5178). Empate → la base de la instancia más baja.
    /// </summary>
    private static bool TryBasePort(List<Member> members, out int basePort, out Dictionary<string, int>? overrides)
    {
        basePort = 0;
        overrides = null;

        int zeros = members.Count(m => m.Entry.Port <= 0);
        if (zeros == members.Count) return true;  // todas sin puerto: plantilla de tarea/worker
        if (zeros > 0) return false;              // mezcla: no hay una regla que la describa sin inventar

        basePort = members
            .GroupBy(m => m.Entry.Port - m.Number)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Min(m => m.Number))
            .First().Key;
        if (basePort <= 0) return false;

        foreach (var m in members)
        {
            if (m.Entry.Port == basePort + m.Number) continue;
            overrides ??= new Dictionary<string, int>();
            overrides[m.Number.ToString(CultureInfo.InvariantCulture)] = m.Entry.Port;
        }
        return true;
    }

    private static DirShape Shape(string workDir)
    {
        string full = WorktreeCatalog.Normalize(workDir);
        int at = full.IndexOf(WorktreesSegment, StringComparison.OrdinalIgnoreCase);
        if (at <= 0) return new DirShape(false, "", "", 0, full);

        string root = full[..at];
        string rest = full[(at + WorktreesSegment.Length)..];
        int slash = rest.IndexOf('\\');
        string name = slash < 0 ? rest : rest[..slash];
        string rel = slash < 0 ? "" : rest[(slash + 1)..];
        return new DirShape(true, root, rel, WorktreeCatalog.TrailingNumber(name), full);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Contexto del scope (o el espacio pelado): el nombre que se repetía al principio de los títulos.</summary>
    private static string ContextName(string scopeKey)
    {
        int slash = scopeKey.IndexOf('/');
        return slash < 0 ? scopeKey : scopeKey[(slash + 1)..];
    }

    // ── Títulos ──────────────────────────────────────────────────────────────────────────────────
    // Los títulos de las copias llevaban a mano lo que ahora pone la pestaña sola (el wtN y el
    // contexto): "W0 Integrador - Synxs suite HTTPS SERVER". Se limpia eso y queda lo que el comando ES.

    /// <summary>Prefijo de instancia escrito a mano: "W0 Integrador -", "W1 -", "wt1 -", "W3 -".</summary>
    private static readonly Regex InstancePrefix =
        new(@"^\s*w(?:t)?\s*\d+(?:\s+integrador)?\s*[-–—:·|]*\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Sufijo de instancia: " wt1", " (WT 1)", " (WT1)".</summary>
    private static readonly Regex InstanceSuffix =
        new(@"\s*\(?\s*wt\s*\d+\s*\)?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>El " copy" (o " copy 2") que deja Duplicar.</summary>
    private static readonly Regex CopySuffix = new(@"\s+copy(\s+\d+)?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string Separators = " -–—:·|";

    /// <summary>Título limpio de una copia, o el original si la limpieza lo deja vacío.</summary>
    public static string CleanTitle(string title, string context)
    {
        string t = InstancePrefix.Replace(title, "");
        t = CopySuffix.Replace(t, "");
        t = InstanceSuffix.Replace(t, "");
        t = t.Trim(Separators.ToCharArray());

        // El contexto repetido al principio ("Synxs suite - Artisan Schulder"): sólo si es una palabra
        // entera (no se le come media palabra a "Synxs suites") y si queda algo después.
        string ctx = context.Trim();
        if (ctx != "" && t.StartsWith(ctx, StringComparison.OrdinalIgnoreCase)
            && (t.Length == ctx.Length || Separators.Contains(t[ctx.Length])))
        {
            string rest = t[ctx.Length..].Trim(Separators.ToCharArray());
            if (rest != "") t = rest;
        }

        t = t.Trim(Separators.ToCharArray());
        return t == "" ? title.Trim() : t;
    }

    /// <summary>El título limpio que más se repite entre las copias; empate → el de la instancia más baja.</summary>
    private static string PickTitle(List<Member> members, string context) =>
        members.Select(m => (Clean: CleanTitle(m.Entry.Title, context), m.Number))
               .GroupBy(t => t.Clean, StringComparer.OrdinalIgnoreCase)
               .OrderByDescending(g => g.Count())
               .ThenBy(g => g.Min(t => t.Number))
               .First().First().Clean;
}
