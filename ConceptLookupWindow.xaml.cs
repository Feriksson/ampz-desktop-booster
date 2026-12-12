using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AmpzDesktopBooster.Knowledge;
using AmpzDesktopBooster.Services.Localization;

namespace AmpzDesktopBooster;

/// <summary>
/// BUSCADOR DE CONCEPTOS (Win+Numpad+): tipear una palabra —o un pedazo— y ver al instante qué es y
/// todo lo que la biblioteca de conocimiento tiene sobre ella. Nació de un pedido concreto: "poner
/// RAG y que me traiga RAG y qué es; y si pongo retrieval, todo lo que lo mencione". El playbooker
/// también busca, pero para JUGAR: su búsqueda mezcla bibliotecas, naturalezas y entradas, y leer una
/// es entrar a una ficha de pantalla casi completa. Esto es la consulta rápida en medio de otra cosa:
/// un popup efímero (Topmost, se cierra al perder el foco), sólo-lectura, que se abre y se va con la
/// misma tecla.
///
/// Tres decisiones:
///   1. Los datos se leen UNA vez al abrir (entradas, bibliotecas, naturalezas, idiomas, traducciones,
///      glosarios e historial: una consulta por tabla) y cada tecla filtra en memoria. La base se usa
///      desde el thread de UI: una consulta por tecla congelaría la barra con una base tomada.
///   2. El criterio de coincidencia es el de los buscadores de la app (<see cref="SearchQuery"/>:
///      palabras sueltas, todas tienen que aparecer, cada una en cualquier campo, como fragmento) sobre
///      textos plegados con <see cref="TextFold"/> — sin mayúsculas NI tildes, igual que el buscador del
///      playbooker y la config de Conocimiento: en este dominio "busqueda" ya encuentra "búsqueda", y
///      un buscador que opinara distinto que su vecino sería el bug.
///   3. El orden premia al NOMBRE: igual al frente, después empieza por lo tipeado, después lo
///      contiene, y recién al final lo que sólo coincide en otros campos (la definición, una
///      traducción, el glosario). Así "RAG" trae RAG primero y "retrieval" lista todo lo que lo nombre.
///
/// Sin vocabulario de deuda (ver la sección 6 del CLAUDE.md): la solidez se muestra como un estado,
/// y lo nunca jugado dice "sin jugar", no 0%.
/// </summary>
public partial class ConceptLookupWindow : Window
{
    // Tamaño: casi toda la pantalla (pedido del usuario). Con 60%×70% casi todo concepto pedía
    // scroll en el detalle; una definición con glosario y traducciones tiene que verse de una.
    private const double WidthRatio = 0.88;
    private const double HeightRatio = 0.88;

    // Cuántos resultados se PINTAN. La lista virtualiza, pero con una base grande una palabra corta
    // ("a") coincide con casi todo y ordenar/pintar decenas de miles de filas por tecla se nota. Si
    // se pasa, se dice cuántos hay de verdad y se pide afinar: nada queda escondido en silencio.
    private const int MaxShown = 300;
    private const int SnippetLength = 160;
    private const int PageStep = 8;
    private const string PathSeparator = " › ";

    private readonly KnowledgeStore _store;

    // ── Foto de la base tomada al abrir ──
    private IReadOnlyDictionary<long, Library> _libraries = new Dictionary<long, Library>();
    private Dictionary<long, string> _natureNames = new();
    private Dictionary<long, string> _languageNames = new();
    private IReadOnlyDictionary<long, IReadOnlyList<Translation>> _translations =
        new Dictionary<long, IReadOnlyList<Translation>>();
    private IReadOnlyDictionary<long, IReadOnlyList<GlossaryItem>> _glossaries =
        new Dictionary<long, IReadOnlyList<GlossaryItem>>();
    private IReadOnlyDictionary<(long EntryId, string Side), SolidityState> _states =
        new Dictionary<(long, string), SolidityState>();
    private List<Hit> _all = new();

    // Las cards entran sólo si se piden (F2). Arranca apagado en cada apertura a propósito: el uso
    // normal es "¿qué significa esta palabra?", y las cards son la excepción de una búsqueda puntual.
    private bool _includeCards;

    /// <summary>
    /// Una entrada lista para buscar y pintar. <see cref="Fields"/> son sus textos YA plegados (uno
    /// por campo: así cada palabra tipeada puede caer en uno distinto, que es lo que dice SearchQuery).
    /// Las propiedades públicas son las que bindea la fila de la lista.
    /// </summary>
    private sealed class Hit
    {
        public required Entry Entry { get; init; }
        public required string Front { get; init; }
        public required string Snippet { get; init; }
        public required string Meta { get; init; }
        public required string AccessibleName { get; init; }
        public required string FrontFold { get; init; }
        public required string[] Fields { get; init; }
        public int Rank { get; set; }
    }

    public ConceptLookupWindow(KnowledgeStore store)
    {
        InitializeComponent();
        _store = store;

        // Centrada en el área de trabajo del primario, con la implementación compartida (misma
        // convención que el resto de las utilitarias).
        this.SizeToWorkArea(WidthRatio, HeightRatio);

        CloseBtn.Click += (_, _) => Close();
        HeaderBar.MouseLeftButtonDown += (_, _) =>
        {
            // DragMove tira si el botón ya se soltó (click muy corto): no hubo arrastre, nada más.
            try { DragMove(); } catch (InvalidOperationException) { }
        };
        SearchBox.TextChanged += (_, _) => ApplyFilter();
        CardsBtn.Click += (_, _) => ToggleCards();
        UpdateCardsButton();
        ResultsList.SelectionChanged += (_, _) => RenderDetail();
        // Un click en un resultado lo elige, pero el teclado sigue siendo del buscador: si el foco se
        // quedara en la lista, lo siguiente que se tipea no filtraría nada.
        ResultsList.PreviewMouseLeftButtonUp += (_, _) =>
            Dispatcher.BeginInvoke(() => { SearchBox.Focus(); Keyboard.Focus(SearchBox); });
        PreviewKeyDown += OnPreviewKeyDown;

        LoadData();
        ApplyFilter();

        // ShowFocused machaca el foreground con reintentos; el foco de TECLADO al buscador se fuerza
        // acá, con el árbol ya armado (mismo motivo que en el Shortcuts Helper).
        Loaded += (_, _) => { SearchBox.Focus(); Keyboard.Focus(SearchBox); };
    }

    // ──────────────────────────── Datos ────────────────────────────

    /// <summary>
    /// Todo lo que el buscador necesita, en una consulta por tabla, y de ahí en más memoria. Con la
    /// base caída cada lectura degrada a vacío (el store ya avisó por su cuenta): la ventana muestra
    /// "no hay nada cargado" en vez de romperse.
    /// </summary>
    private void LoadData()
    {
        _libraries = _store.GetLibraries().ToDictionary(l => l.Id);
        var entries = _store.GetAllEntries();
        _natureNames = _store.GetNatures().ToDictionary(n => n.Id, n => n.Name);
        _languageNames = _store.GetLanguages().ToDictionary(l => l.Id, l => l.Name);
        _glossaries = _store.GetAllGlossaries();
        // Las traducciones sólo las llevan los términos: se piden las de todos ellos JUNTAS (los ids
        // viajan como un único parámetro JSON), no una por entrada.
        var termIds = entries.Where(e => e.Kind == EntryKind.Term).Select(e => e.Id).ToList();
        _translations = termIds.Count > 0
            ? _store.GetTranslations(termIds)
            : new Dictionary<long, IReadOnlyList<Translation>>();
        _states = Solidity.ComputeAll(_store.GetAllReviews(), DateTime.UtcNow);

        _all = entries.Select(BuildHit).ToList();
    }

    private Hit BuildHit(Entry entry)
    {
        bool term = entry.Kind == EntryKind.Term;
        string path = PathText(entry.LibraryId);
        string kind = KindLabel(entry);

        // Todo el texto de la entrada, cada campo por separado. Incluye dónde vive (el camino de la
        // biblioteca) y su naturaleza efectiva: "derecho contrato" tiene que poder encontrar el
        // término "rescisión" de la biblioteca Derecho aunque la palabra no lo diga.
        var fields = new List<string?>
        {
            entry.Front, entry.Back, entry.WordType, entry.UsageContext, entry.Origin, path, NatureName(entry),
        };
        if (term && _translations.TryGetValue(entry.Id, out var translations))
            fields.AddRange(translations.Select(t => t.Text));
        if (_glossaries.TryGetValue(entry.Id, out var glossary))
            foreach (var item in glossary) { fields.Add(item.Term); fields.Add(item.Definition); }

        string front = OneLine(entry.Front);
        return new Hit
        {
            Entry = entry,
            Front = front,
            Snippet = Shorten(OneLine(entry.Back), SnippetLength),
            Meta = path == "" ? kind : kind + " · " + path,
            AccessibleName = string.Format(Loc.T("Lookup.RowAccessible"), front, kind, path),
            FrontFold = TextFold.Fold(entry.Front).Trim(),
            Fields = fields.Select(TextFold.Fold).ToArray(),
        };
    }

    // ──────────────────────────── Filtro ────────────────────────────

    private void ApplyFilter()
    {
        string typed = SearchBox.Text;
        SearchPlaceholder.Visibility = typed == "" ? Visibility.Visible : Visibility.Collapsed;

        // Las palabras se pliegan igual que los campos: así la comparación ordinal ya es "sin
        // mayúsculas ni tildes" y SearchQuery decide el resto (todas, cada una en algún campo).
        var terms = SearchQuery.Terms(TextFold.Fold(typed));

        if (_all.Count == 0)
        {
            ShowEmpty(Loc.T("Lookup.EmptyBase"), Loc.T("Lookup.EmptyBaseHint"));
            return;
        }
        if (terms.Length == 0)
        {
            // Buscador vacío = una invitación, no la biblioteca entera: esto es para ir a algo
            // puntual, y para recorrerla está el playbooker.
            int searchable = _all.Count(InScope);
            ShowEmpty(Loc.T("Lookup.EmptyQuery"), string.Format(
                Loc.T(_includeCards ? "Lookup.EmptyQueryHintAll" : "Lookup.EmptyQueryHintTerms"), searchable));
            return;
        }

        string whole = string.Join(" ", terms);
        var hits = new List<Hit>();
        foreach (var hit in _all)
        {
            if (!InScope(hit)) continue;
            if (!SearchQuery.Matches(terms, StringComparison.Ordinal, hit.Fields)) continue;
            hit.Rank = RankOf(hit.FrontFold, whole);
            hits.Add(hit);
        }

        if (hits.Count == 0)
        {
            // Con las cards afuera, el "no hay nada" tiene que decir que hay más dónde buscar: si no,
            // una card que sí coincide parece no existir.
            ShowEmpty(string.Format(Loc.T("Lookup.NoResults"), typed.Trim()),
                Loc.T(_includeCards ? "Lookup.NoResultsHint" : "Lookup.NoResultsHintTerms"));
            return;
        }

        var shown = hits.OrderBy(h => h.Rank)
            .ThenBy(h => h.Front, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(h => h.Entry.Id)
            .Take(MaxShown)
            .ToList();

        EmptyPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Visible;
        DetailBorder.Visibility = Visibility.Visible;
        CountText.Text = hits.Count > MaxShown
            ? string.Format(Loc.T("Lookup.CountCapped"), hits.Count, MaxShown)
            : hits.Count == 1 ? Loc.T("Lookup.CountOne") : string.Format(Loc.T("Lookup.CountMany"), hits.Count);

        ResultsList.ItemsSource = shown;
        ResultsList.SelectedIndex = 0; // el mejor resultado queda elegido: su detalle ya está a la vista
        ResultsList.ScrollIntoView(shown[0]);
    }

    /// <summary>
    /// Cuán cerca está el NOMBRE de la entrada de lo tipeado (menor = antes): igual, empieza por,
    /// contiene, o la coincidencia está sólo en otros campos. Pura, para poder probarla.
    /// </summary>
    internal static int RankOf(string frontFold, string queryFold)
    {
        if (frontFold == queryFold) return 0;
        if (frontFold.StartsWith(queryFold, StringComparison.Ordinal)) return 1;
        if (frontFold.Contains(queryFold, StringComparison.Ordinal)) return 2;
        return 3;
    }

    private bool InScope(Hit hit) => _includeCards || hit.Entry.Kind == EntryKind.Term;

    private void ToggleCards()
    {
        _includeCards = !_includeCards;
        UpdateCardsButton();
        ApplyFilter();
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
    }

    private void UpdateCardsButton()
    {
        CardsBtnText.Text = Loc.T(_includeCards ? "Lookup.CardsOn" : "Lookup.CardsOff");
        CardsBtn.BorderBrush = _includeCards
            ? (Brush)FindResource("Accent")
            : new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
    }

    private void ShowEmpty(string title, string hint)
    {
        ResultsList.ItemsSource = null;
        ResultsList.Visibility = Visibility.Collapsed;
        DetailBorder.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Visible;
        EmptyTitle.Text = title;
        EmptyHint.Text = hint;
        EmptyHint.Visibility = hint == "" ? Visibility.Collapsed : Visibility.Visible;
        CountText.Text = "";
        DetailPanel.Children.Clear();
    }

    // ──────────────────────────── Teclado ────────────────────────────

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            // Esc en dos tiempos, como el Shortcuts Helper: primero limpia la búsqueda y recién con el
            // buscador vacío cierra — cerrar de una con algo tipeado se siente como perderlo.
            case Key.Escape:
                e.Handled = true;
                if (SearchBox.Text != "") { SearchBox.Clear(); SearchBox.Focus(); }
                else Close();
                break;

            // Las flechas eligen sin sacar el foco del buscador: se sigue tipeando para afinar.
            case Key.F2: e.Handled = true; ToggleCards(); break;

            case Key.Down: e.Handled = true; MoveSelection(1); break;
            case Key.Up: e.Handled = true; MoveSelection(-1); break;
            case Key.PageDown: e.Handled = true; MoveSelection(PageStep); break;
            case Key.PageUp: e.Handled = true; MoveSelection(-PageStep); break;

            // Ctrl+C sin nada marcado en el buscador copia el concepto elegido ("RAG — Retrieval…").
            // Con texto marcado es el Ctrl+C de siempre: no se le roba al campo lo que es suyo.
            case Key.C when ctrl && SearchBox.SelectionLength == 0 && ResultsList.SelectedItem is Hit hit:
                e.Handled = true;
                CopyHit(hit);
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        int count = ResultsList.Items.Count;
        if (count == 0) return;
        int next = Math.Clamp(Math.Max(ResultsList.SelectedIndex, 0) + delta, 0, count - 1);
        ResultsList.SelectedIndex = next;
        ResultsList.ScrollIntoView(ResultsList.Items[next]);
    }

    private void CopyHit(Hit hit)
    {
        string text = hit.Entry.Back.Trim() == "" ? hit.Entry.Front.Trim() : hit.Entry.Front.Trim() + " — " + hit.Entry.Back.Trim();
        try
        {
            Clipboard.SetText(text);
            CountText.Text = Loc.T("Lookup.Copied");
        }
        catch (ExternalException)
        {
            // Otro proceso tiene tomado el portapapeles: se dice en vez de fingir que se copió.
            CountText.Text = Loc.T("Lookup.CopyFailed");
        }
    }

    // ──────────────────────────── Detalle ────────────────────────────

    /// <summary>
    /// TODO lo que hay sobre la entrada elegida: los dos lados, la ficha de un término (tipo,
    /// traducciones, contexto de uso, origen) o el glosario de una card, dónde vive, su naturaleza
    /// efectiva, el problema anotado si tiene, y cuán firme está. Sólo se pinta lo que tiene algo.
    /// </summary>
    private void RenderDetail()
    {
        DetailPanel.Children.Clear();
        if (ResultsList.SelectedItem is not Hit hit) return;
        var entry = hit.Entry;
        bool term = entry.Kind == EntryKind.Term;

        DetailPanel.Children.Add(new TextBlock
        {
            Text = KindLabel(entry), FontSize = 12, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Accent"),
        });
        DetailPanel.Children.Add(new TextBlock
        {
            Text = entry.Front, FontSize = 22, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Fg"), Margin = new Thickness(0, 2, 0, 0),
        });
        // El tipo de palabra acompaña a la PALABRA, como en la ficha del playbooker.
        if (term && entry.WordType.Trim() != "")
            DetailPanel.Children.Add(new TextBlock
            {
                Text = entry.WordType, FontSize = 14, FontStyle = FontStyles.Italic, TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("FgMuted"), Margin = new Thickness(0, 2, 0, 0),
            });

        AddField(Loc.T(term ? "Playbook.FieldDefinition" : "Playbook.SideBack"), entry.Back);

        if (term)
        {
            if (_translations.TryGetValue(entry.Id, out var translations) && translations.Count > 0)
            {
                var lines = translations
                    .Select(t => (Language: _languageNames.TryGetValue(t.LanguageId, out var name) ? name : "", t.Text))
                    .Where(t => t.Text.Trim() != "")
                    .OrderBy(t => t.Language, StringComparer.CurrentCultureIgnoreCase)
                    .Select(t => t.Language == "" ? t.Text : t.Language + ": " + t.Text);
                AddField(Loc.T("Playbook.FieldTranslations"), string.Join(Environment.NewLine, lines));
            }
            AddField(Loc.T("Playbook.FieldUsage"), entry.UsageContext);
            AddField(Loc.T("Playbook.FieldOrigin"), entry.Origin);
        }
        else if (_glossaries.TryGetValue(entry.Id, out var glossary) && glossary.Count > 0)
        {
            AddField(Loc.T("Playbook.FieldGlossary"),
                string.Join(Environment.NewLine, glossary.Select(g => g.Term + " — " + g.Definition)));
        }

        AddField(Loc.T("Lookup.FieldLibrary"), PathText(entry.LibraryId));
        AddField(Loc.T("Lookup.FieldNature"), NatureText(entry));
        AddField(Loc.T("Playbook.FichaSolidityTitle"), SolidityText(entry, term));
        AddField(Loc.T("Playbook.FieldIssue"), entry.IssueNote, warn: true);

        DetailScroll.ScrollToTop();
    }

    /// <summary>Rótulo + valor. Un valor vacío no pinta nada, ni el rótulo: no hay huecos que leer.</summary>
    private void AddField(string label, string value, bool warn = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        DetailPanel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, Foreground = (Brush)FindResource("FgMuted"),
            Margin = new Thickness(0, 16, 0, 3),
        });
        DetailPanel.Children.Add(new TextBlock
        {
            Text = value.Trim(), FontSize = 15, TextWrapping = TextWrapping.Wrap, LineHeight = 21,
            Foreground = (Brush)FindResource(warn ? "ErrorText" : "Fg"),
        });
    }

    /// <summary>
    /// La naturaleza EFECTIVA (<see cref="LibraryTree.EffectiveNatureId(Entry, IReadOnlyDictionary{long, Library})"/>):
    /// la propia, o la que hereda del árbol — y en ese caso se dice, porque cambiarla es cosa de la
    /// biblioteca y no de la entrada.
    /// </summary>
    private string NatureText(Entry entry)
    {
        string name = NatureName(entry);
        if (name == "") return "";
        return entry.NatureId is null ? string.Format(Loc.T("Lookup.NatureInherited"), name) : name;
    }

    /// <summary>
    /// Un número para la entrada (el promedio de sus lados jugados, <see cref="Solidity.EntryValue"/>) y
    /// el desglose por lado: frente y dorso siempre, los de idioma sólo si alguna vez se jugaron. Nunca
    /// jugada es "sin jugar", un estado propio — no un 0%.
    /// </summary>
    private string SolidityText(Entry entry, bool term)
    {
        string overall = Solidity.EntryValue(_states, entry.Id) is { } value
            ? Percent(value)
            : Loc.T("Playbook.NotPlayed");

        var sides = new List<string> { ReviewSide.Front, ReviewSide.Back };
        sides.AddRange(_states.Keys.Where(k => k.EntryId == entry.Id && k.Side is not (ReviewSide.Front or ReviewSide.Back))
            .Select(k => k.Side));
        var parts = sides.Select(side =>
        {
            var state = Solidity.StateOf(_states, entry.Id, side);
            return SideName(side, term) + " " + (state.Played ? Percent(state.Value) : Loc.T("Playbook.NotPlayed"));
        });
        return overall + Environment.NewLine + string.Join(" · ", parts);
    }

    private string SideName(string side, bool term) => side switch
    {
        ReviewSide.Front => Loc.T(term ? "Playbook.FieldTerm" : "Playbook.SideFront"),
        ReviewSide.Back => Loc.T(term ? "Playbook.FieldDefinition" : "Playbook.SideBack"),
        _ => ReviewSide.TryGetLanguage(side, out long id) && _languageNames.TryGetValue(id, out var name)
            ? name
            : Loc.T("Playbook.FichaUnknownLanguage"),
    };

    // ──────────────────────────── Textos ────────────────────────────

    private static string KindLabel(Entry entry) =>
        Loc.T(entry.Kind == EntryKind.Term ? "Playbook.KindTerm" : "Playbook.KindCard");

    private string PathText(long libraryId) =>
        string.Join(PathSeparator, LibraryTree.PathOf(libraryId, _libraries));

    /// <summary>La naturaleza EFECTIVA de una entrada (propia o heredada); "" si no tiene ninguna.</summary>
    private string NatureName(Entry entry) =>
        LibraryTree.EffectiveNatureId(entry, _libraries) is { } natureId
        && _natureNames.TryGetValue(natureId, out var name) ? name : "";

    private static string Percent(double value) =>
        Math.Round(value).ToString("0", CultureInfo.CurrentCulture) + "%";

    /// <summary>El texto en un solo renglón (los saltos y espacios repetidos pasan a ser un espacio).</summary>
    private static string OneLine(string text) =>
        string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
}
