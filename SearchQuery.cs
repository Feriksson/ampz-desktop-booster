using System;
using System.Collections.Generic;

namespace AmpzDesktopBooster;

/// <summary>
/// EL criterio de los buscadores de las ventanas: lo tipeado se parte en PALABRAS (por espacios) y
/// cada una tiene que aparecer —como fragmento, sin distinguir mayúsculas— en ALGUNO de los campos
/// de la fila. Las palabras pueden caer en campos distintos y en cualquier orden: "obj conc" encuentra
/// la fila cuyo título dice "objetivo" y cuya descripción dice "concepto". Antes cada ventana hacía un
/// único <c>Contains</c> con el texto crudo, y dos conceptos a medias sólo coincidían si aparecían
/// pegados y en ese orden — justo lo que nadie recuerda de una variable o una nota.
///
/// Vive en UN lugar para que todas las ventanas opinen lo mismo; si cada una partiera a su modo, un
/// buscador encontraría lo que el de al lado no. Buscador vacío (o sólo espacios) = todo, como siempre.
///
/// La comparación por defecto es <see cref="StringComparison.OrdinalIgnoreCase"/>, la que ya usaba casi
/// todo; las ventanas que comparaban con la cultura (credenciales) se lo siguen pidiendo explícito. No se
/// unificó a propósito: cambiar de criterio en silencio es justo "cambiar otra cosa". Las tildes cuentan
/// igual que antes; el buscador del playbooker, la config de Conocimiento y el Shortcuts Helper ya
/// partían en palabras con su propio pliegue sin tildes (<c>TextFold</c>) y no pasan por acá.
/// </summary>
public static class SearchQuery
{
    /// <summary>Las palabras de lo tipeado, sin vacías. Para los bucles, partir UNA vez y reusar.</summary>
    public static string[] Terms(string? query) =>
        (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>¿Cada palabra de <paramref name="query"/> aparece en alguno de los campos?</summary>
    public static bool Matches(string? query, params string?[] fields) =>
        Matches(Terms(query), StringComparison.OrdinalIgnoreCase, fields);

    /// <summary>Igual, con las palabras ya partidas (bucles: no re-partir por cada fila).</summary>
    public static bool Matches(string[] terms, params string?[] fields) =>
        Matches(terms, StringComparison.OrdinalIgnoreCase, fields);

    /// <summary>
    /// Igual, con la comparación que la ventana venía usando. Sin palabras = coincide (buscador vacío).
    /// Un campo null cuenta como vacío: varias filas tienen datos opcionales (proyecto, etapa).
    /// </summary>
    public static bool Matches(string[] terms, StringComparison comparison, IReadOnlyList<string?> fields)
    {
        foreach (var term in terms)
        {
            bool found = false;
            for (int i = 0; i < fields.Count && !found; i++)
                found = fields[i] is { } f && f.Contains(term, comparison);
            if (!found) return false;
        }
        return true;
    }
}
