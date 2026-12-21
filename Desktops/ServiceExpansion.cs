using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AmpzDesktopBooster.Persistence;

namespace AmpzDesktopBooster.Desktops;

/// <summary>
/// Un servicio CONCRETO, listo para lanzar / mirarle el puerto, y de dónde salió.
///   · <see cref="Service"/>  — lo que se lanza. Para un servicio común es la entrada VIVA de la
///     pool; para una instancia de plantilla es una copia en memoria (directorio y puerto resueltos,
///     <see cref="ServiceEntry.TabTitle"/> puesto) que nunca se persiste.
///   · <see cref="Source"/> / <see cref="SourceIndex"/> — la entrada del catálogo que la define (la
///     plantilla). Editar o borrar una instancia es editar o borrar ESO.
///   · <see cref="Worktree"/> — N de la instancia, o -1 si es un servicio común.
/// </summary>
public sealed record ServiceInstance(ServiceEntry Service, ServiceEntry Source, int SourceIndex, int Worktree)
{
    public bool IsTemplate => Worktree >= 0;
}

/// <summary>
/// La expansión <b>instancia × plantilla</b>, en UN solo lugar. La consumen el launcher, "levantar
/// todo", el estado vivo, el registro de puertos y las dos superficies de servicios: si cada uno
/// resolviera por su cuenta el directorio o el puerto de wt2, alcanzaría con que uno se olvide de una
/// excepción de puerto para que el 🟢 mire un puerto y la terminal levante otro.
///
/// Un servicio común (no plantilla) pasa TAL CUAL, como una sola instancia con Worktree -1: así los
/// consumidores tienen un solo camino y no dos ramas que divergen.
/// </summary>
public static class ServiceExpansion
{
    /// <summary>
    /// Expande una lista de entradas de UN scope. <paramref name="repoRoot"/> es la raíz del scope
    /// (vacía si no tiene); <paramref name="contextName"/> nombra la pestaña de terminal.
    /// </summary>
    public static List<ServiceInstance> Expand(IReadOnlyList<ServiceEntry> entries, string? repoRoot,
                                               string contextName)
    {
        var result = new List<ServiceInstance>();
        IReadOnlyList<WorktreeInstance>? instances = null; // git una sola vez por scope, y sólo si hay plantillas

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (!e.PerWorktree) { result.Add(new ServiceInstance(e, e, i, -1)); continue; }

            instances ??= WorktreeCatalog.Get(repoRoot);
            if (instances.Count == 0)
            {
                // Plantilla sin raíz de repo: una sola fila, marcada, para que se VEA y se pueda
                // arreglar (editarla y cargar la raíz). Desaparecerla sería perder el comando de vista.
                var orphan = Concrete(e, 0, "", contextName);
                orphan.MissingRepoRoot = true;
                result.Add(new ServiceInstance(orphan, e, i, 0));
                continue;
            }

            foreach (var inst in instances)
                result.Add(new ServiceInstance(Concrete(e, inst.Number, inst.Root, contextName), e, i, inst.Number));
        }

        return result;
    }

    /// <summary>Puerto de la instancia N: la excepción si hay, si no base + N (0 = sin puerto, siempre).</summary>
    public static int PortFor(ServiceEntry template, int n)
    {
        if (template.PortOverrides is { } o && o.TryGetValue(n.ToString(CultureInfo.InvariantCulture), out int fixedPort))
            return fixedPort;
        return template.Port > 0 ? template.Port + n : 0;
    }

    /// <summary>Directorio de la instancia: su raíz + el relativo de la plantilla ("" = la raíz).</summary>
    public static string DirFor(string instanceRoot, string relative)
    {
        string rel = relative.Trim().TrimStart('\\', '/');
        if (instanceRoot == "") return rel;
        return rel == "" ? instanceRoot : Path.Combine(instanceRoot, rel);
    }

    /// <summary>
    /// Nombre de la pestaña de terminal de una instancia: "Synxs Suite · wt2 · HTTPS server". El
    /// contexto va PRIMERO porque es lo que distingue dos repos con plantillas del mismo nombre
    /// ("HTTPS server" en Synxs Suite y en Shopbe), y el wtN en el medio es lo que el usuario busca.
    /// </summary>
    public static string TabTitle(string contextName, int n, string title)
    {
        string t = title.Trim();
        return contextName.Trim() == "" ? $"wt{n} · {t}" : $"{contextName.Trim()} · wt{n} · {t}";
    }

    /// <summary>
    /// Nombre de contexto para la pestaña a partir de la key cruda del scope: el CONTEXTO si lo hay,
    /// si no el espacio pelado. La key se parte por '/' (prohibido en los nombres, ver
    /// <see cref="ProjectStore.Sanitize"/>), igual que el resto de la app.
    /// </summary>
    public static string ContextNameOf(string scopeKey)
    {
        if (scopeKey == ProjectStore.GlobalScope) return "Global";
        int slash = scopeKey.IndexOf(ProjectStore.ScopeSeparator);
        return slash < 0 ? scopeKey : scopeKey[(slash + 1)..];
    }

    /// <summary>
    /// Puertos que una plantilla reclama para las instancias <paramref name="numbers"/>. Lo usa el
    /// editor para validar contra el registro: guardar una plantilla es guardar TODOS esos puertos.
    /// </summary>
    public static IEnumerable<(int Worktree, int Port)> ClaimedPorts(ServiceEntry template,
                                                                     IEnumerable<int> numbers) =>
        numbers.Select(n => (n, PortFor(template, n))).Where(t => t.Item2 > 0);

    /// <summary>Números de instancia de un scope para validar/sugerir puertos (al menos wt0).</summary>
    public static IReadOnlyList<int> NumbersFor(string? repoRoot)
    {
        var list = WorktreeCatalog.Get(repoRoot).Select(w => w.Number).ToList();
        return list.Count == 0 ? new[] { 0 } : list;
    }

    private static ServiceEntry Concrete(ServiceEntry template, int n, string instanceRoot, string contextName)
    {
        var c = template.Clone();
        c.PerWorktree = false;
        c.PortOverrides = null;
        c.WorkDir = DirFor(instanceRoot, template.WorkDir);
        c.Port = PortFor(template, n);
        c.TabTitle = TabTitle(contextName, n, template.Title);
        return c;
    }
}
