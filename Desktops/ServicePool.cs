using System;
using System.Collections.Generic;
using AmpzDesktopBooster.Persistence;

namespace AmpzDesktopBooster.Desktops;

/// <summary>
/// Una "pool" de servicios sobre una lista concreta de <see cref="ServiceEntry"/>. Mismo patrón
/// exacto que <see cref="PathPool"/> — abstrae de DÓNDE viven los datos: la misma clase envuelve la
/// pool de un scope (<c>_data.Services["Espacio/Contexto"]</c>) o la GLOBAL (<c>_data.SharedServices</c>),
/// y toda mutación persiste de inmediato llamando al callback de guardado.
///
/// Se copia la forma de PathPool a propósito y no se "generaliza" las dos en una clase con genéricos:
/// las entradas no comparten campos (una tiene Path, la otra Command/WorkDir/Port/Url) y el molde común
/// terminaría siendo una lista con un save() — o sea, nada. Dos clases chatas y legibles le ganan a
/// una abstracción que no abstrae.
/// </summary>
public sealed class ServicePool
{
    private readonly List<ServiceEntry> _entries;
    private readonly Action _save;

    /// <summary>Etiqueta para el header y los rótulos de sección: el scope bonito, o "Global".</summary>
    public string Label { get; }

    /// <summary>
    /// Key CRUDA del scope ("" = global, "Espacio", o "Espacio/Contexto"). Gemela de
    /// <see cref="PathPool.Key"/> y por el mismo motivo: la ventana de Servicios parte ESTA key para
    /// llenar las columnas Espacio/Contexto, nunca el <see cref="Label"/> ya "pretty" (partirlo sería
    /// una segunda clasificación paralela a <see cref="ProjectStore.ScopeKey"/>).
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Raíz del repo del scope, leída EN VIVO (un delegado y no un string copiado): el editor puede
    /// cambiarla con la ventana abierta, y una pool con la raíz de cuando se armó expandiría las
    /// plantillas contra la carpeta vieja. Null = sin raíz (pools armadas fuera del store).
    /// </summary>
    private readonly Func<string>? _repoRoot;

    public ServicePool(List<ServiceEntry> entries, Action save, string key, string label,
                       Func<string>? repoRoot = null)
    {
        _entries = entries;
        _save = save;
        Key = key;
        Label = label;
        _repoRoot = repoRoot;
    }

    /// <summary>Raíz del repo del scope ("" = no tiene). Ver <see cref="ProjectData.RepoRoots"/>.</summary>
    public string RepoRoot => _repoRoot?.Invoke() ?? "";

    /// <summary>
    /// Las entradas EXPANDIDAS (instancia × plantilla, ver <see cref="ServiceExpansion"/>): lo que
    /// de verdad se lanza y a lo que se le mira el puerto. <see cref="Entries"/> sigue siendo el
    /// catálogo crudo — lo que se edita, se mueve y se borra.
    /// </summary>
    public List<ServiceInstance> Expanded =>
        ServiceExpansion.Expand(_entries, RepoRoot, ServiceExpansion.ContextNameOf(Key));

    public IReadOnlyList<ServiceEntry> Entries => _entries;

    public void Add(string title, string command, string workDir, int port, string url,
                    bool? autoStart = null, bool closeOnExit = false, bool runElevated = false)
    {
        _entries.Add(new ServiceEntry
        {
            Title = title.Trim(),
            Command = command.Trim(),
            WorkDir = workDir.Trim(),
            Port = port,
            Url = url.Trim(),
            AutoStart = autoStart,
            CloseOnExit = closeOnExit,
            RunElevated = runElevated,
        });
        _save();
    }

    /// <summary>
    /// Alta con TODOS los campos (plantilla incluida). La forma de arriba se conserva para quien
    /// sólo arma servicios comunes; ésta es la que usan los editores, que también cargan la plantilla.
    /// </summary>
    public void Add(ServiceEntry values)
    {
        _entries.Add(values.Clone());
        _save();
    }

    public void Delete(int index)
    {
        if (index < 0 || index >= _entries.Count) return;
        _entries.RemoveAt(index);
        _save();
    }

    /// <summary>Reescribe una entrada completa (la edición es de todos los campos a la vez, en un diálogo).</summary>
    public void Update(int index, ServiceEntry values)
    {
        if (index < 0 || index >= _entries.Count) return;
        _entries[index].CopyFrom(values);
        _save();
    }
}
