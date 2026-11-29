using System.Globalization;
using System.Text.RegularExpressions;
using Obfuskation.Core.Generation;

namespace Obfuskation.Core.Configuration;

/// <summary>
/// Prueft ein Profil auf Widersprueche. Liefert eine Liste einzelner Befunde
/// statt einer Sammelmeldung, damit die Oberflaeche jeden Hinweis am
/// zugehoerigen Eingabefeld anzeigen kann.
///
/// Seit der Erweiterungsdatei (<see cref="ExtensionLibrary"/>) prueft diese
/// Klasse zwei Quellen: das Profil selbst und die Erweiterung, die neben jedem
/// Profil in dieselbe Generatorenmenge einfliesst. Ein Verweis auf einen
/// Erweiterungseintrag gilt als bekannt; ein fehlerhafter Erweiterungseintrag
/// wird mit demselben Massstab gemeldet wie ein fehlerhafter Profileintrag,
/// nur unter dem Pfad <c>extensions.generators.&lt;key&gt;</c> bzw.
/// <c>extensions.textRules[i]</c> bzw. <c>extensions.fieldRules[i]</c>.
/// </summary>
public static class ProfileValidator
{
    /// <summary>
    /// Erlaubter Zeichenvorrat eines Token-Praefixes: keine CSV-Trennzeichen,
    /// keine Anfuehrungszeichen, keine Steuerzeichen, und ein Abschluss mit
    /// '~' oder '_', damit das Praefix im fertigen Wert als solches erkennbar
    /// bleibt und nicht mit dem folgenden "TOK_" verschmilzt.
    /// </summary>
    private static readonly Regex PrefixPattern =
        new(@"^[A-Za-z0-9ÄÖÜäöüß_-]+[~_]$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Erlaubte Rundungsstufen fuer <c>dateGeneralize</c>.</summary>
    private static readonly string[] AllowedGranularities = ["month", "quarter", "year"];

    /// <summary>
    /// Ab wie vielen Werten der Wertevorrat von <c>wordlist</c> nicht mehr als
    /// zu knapp gilt. Kein hartes Limit -- der Pseudonymizer verwirft nur
    /// Kollisionen -- aber ein kleiner Vorrat lässt die 100 Ausweichversuche
    /// schnell aufbrauchen (siehe <c>Pseudonymizer.MaxCollisionRetries</c>).
    /// </summary>
    private const int MinimumWordlistValues = 5;

    /// <summary>Dieselbe Schwelle, angewandt auf die Grosse des Wertevorrats einer <c>pattern</c>-Maske.</summary>
    private const long MinimumPatternValuePool = 1000;

    /// <summary>
    /// Saettigungsgrenze fuer <see cref="GeneratorExpression.ValuePool"/>.
    /// Deutlich groesser als <see cref="MinimumPatternValuePool"/>, damit die
    /// Saettigung selbst den Vergleich mit dieser Schwelle nicht verfaelscht.
    /// </summary>
    private const long ExpressionValuePoolCap = 1_000_000;

    /// <summary>
    /// Ordnet jede generatorspezifische Option ihrem bzw. ihren zulaessigen
    /// Basistypen zu. Ersetzt die fruehere Sonderbehandlung einzelner Optionen:
    /// alle gesetzten Optionen eines Generator-Eintrags werden gegen diese
    /// Tabelle geprueft, statt fuer jede Option einen eigenen Codepfad zu
    /// pflegen. Anders als der Name vermuten laesst, ist der Basistyp nicht
    /// je Option eindeutig: <c>formats</c> gilt fuer drei Datumsarten,
    /// <c>country</c> fuer <c>iban</c> und <c>bic</c> -- eine Option darf
    /// darum mehrfach in dieser Liste stehen.
    /// </summary>
    /// <remarks>
    /// Oeffentlich, weil die Oberflaeche dieselbe Zuordnung braucht, um zu
    /// entscheiden, welche Optionen sie zu einem Generator anzeigt. Zwei
    /// Kopien liefen bei jedem neuen Generator auseinander -- die Oberflaeche
    /// zeigte dann ein Feld, das der Validator bemaengelt, oder verbaerge
    /// eines, das gebraucht wird. Fuer die Abfrage stehen die Helfer
    /// <see cref="OptionBelongsTo"/> und <see cref="OwnersOf"/> bereit, statt
    /// dass jeder Aufrufer diese Liste selbst durchsucht.
    /// </remarks>
    public static readonly (string Option, string BaseType)[] OptionOwnership =
    [
        ("prefix", "token"),
        ("placeholder", "redact"),
        ("from", "dateRange"),
        ("to", "dateRange"),
        ("granularity", "dateGeneralize"),
        ("pattern", "pattern"),
        ("values", "wordlist"),
        ("keepFirst", "partialMask"),
        ("keepLast", "partialMask"),
        ("maskChar", "partialMask"),
        ("expression", "expression"),
        ("tables", "expression"),
        ("maxDays", "dateShift"),
        ("keepDates", "dateShift"),
        ("formats", "dateShift"),
        ("formats", "dateRange"),
        ("formats", "dateGeneralize"),
        ("country", "iban"),
        ("country", "bic"),
        ("domain", "email"),
    ];

    /// <summary>
    /// Ob <paramref name="option"/> unter den Basistypen von
    /// <paramref name="baseType"/> gefuehrt wird -- ohne Ruecksicht auf
    /// Gross-/Kleinschreibung. Ersetzt das fruehere, in der Oberflaeche
    /// gespiegelte Woerterbuch Option -&gt; Basistyp, das mit einer Option je
    /// mehreren Basistypen (<c>formats</c>, <c>country</c>) nicht mehr
    /// auskam.
    /// </summary>
    public static bool OptionBelongsTo(string option, string baseType)
        => OptionOwnership.Any(eintrag =>
            string.Equals(eintrag.Option, option, StringComparison.OrdinalIgnoreCase)
            && string.Equals(eintrag.BaseType, baseType, StringComparison.OrdinalIgnoreCase));

    /// <summary>Alle Basistypen, fuer die <paramref name="option"/> etwas bewirkt -- fuer die Fehlermeldung bei mehreren Besitzern.</summary>
    public static IReadOnlyList<string> OwnersOf(string option)
        => OptionOwnership
            .Where(eintrag => string.Equals(eintrag.Option, option, StringComparison.OrdinalIgnoreCase))
            .Select(eintrag => eintrag.BaseType)
            .ToArray();

    /// <summary>
    /// Domains, unter denen mit Sicherheit kein echtes Postfach liegt: die
    /// vier von RFC 2606 fuer genau diesen Zweck reservierten Endungen, dazu
    /// die drei Beispieldomains derselben RFC. Gemeinsamer Massstab fuer die
    /// Warnung in <see cref="ValidateGeneratorEntry"/> und die gleichnamige
    /// Anzeige im Generator-Dialog (<c>GeneratorEditorViewModel.DomainWarning</c>),
    /// damit beide dieselbe Domain gleich beurteilen.
    /// </summary>
    private static readonly string[] ReservedDomainSuffixes = [".invalid", ".test", ".example", ".localhost"];

    private static readonly string[] ReservedDomainNames = ["example.com", "example.net", "example.org"];

    /// <summary>Ob <paramref name="domain"/> (ohne fuehrendes '@') zu den reservierten Domains zaehlt.</summary>
    public static bool IsReservedDomain(string domain)
    {
        var trimmed = domain.Trim();
        // Auch Unterdomains sind reserviert: "mail.example.com" gehoert so
        // wenig jemandem wie "example.com" selbst (RFC 2606).
        return ReservedDomainNames.Any(name =>
                   string.Equals(trimmed, name, StringComparison.OrdinalIgnoreCase)
                   || trimmed.EndsWith("." + name, StringComparison.OrdinalIgnoreCase))
            || ReservedDomainSuffixes.Any(suffix => trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<ValidationIssue> Validate(Profile profile, ExtensionLibrary? extensions = null)
    {
        extensions ??= ExtensionLibrary.Load();
        var issues = new List<ValidationIssue>();

        if (profile.Version > Profile.CurrentVersion)
        {
            issues.Add(new ValidationIssue("version", ValidationSeverity.Error,
                $"Die Konfiguration hat Version {profile.Version}, dieses Programm kennt höchstens " +
                $"Version {Profile.CurrentVersion}."));
        }

        if (string.IsNullOrWhiteSpace(profile.ProfileName))
        {
            issues.Add(new ValidationIssue("profileName", ValidationSeverity.Error,
                "Der Profilname darf nicht leer sein; er bestimmt die Ablage der Ersetzungstabelle."));
        }

        // Ein relativer Pfad hinge vom aktuellen Verzeichnis ab: von anderswo
        // aufgerufen entstuende still eine neue Tabelle mit neuem Salt, und die
        // Rueckuebersetzung faende nichts mehr (Befund B7).
        if (!string.IsNullOrWhiteSpace(profile.MappingStore)
            && !Path.IsPathFullyQualified(PathHelper.ExpandHome(profile.MappingStore)))
        {
            issues.Add(new ValidationIssue("mappingStore", ValidationSeverity.Error,
                $"Der Pfad der Ersetzungstabelle '{profile.MappingStore}' ist relativ und hinge vom " +
                "aktuellen Verzeichnis ab. Einen absoluten Pfad oder einen mit '~/' angeben, oder das " +
                "Feld leer lassen (Vorgabeort)."));
        }

        // Ein vertipptes "textRuels" liesse die Regeln still wirkungslos, im
        // Freitext stuende dann Klartext in der Ausgabe (Befund C5).
        foreach (var unknown in profile.UnknownProperties)
        {
            var hint = unknown.Suggestion is null ? "" : $" Gemeint ist vermutlich '{unknown.Suggestion}'.";
            issues.Add(new ValidationIssue(unknown.Path, ValidationSeverity.Warning,
                $"Die Eigenschaft '{unknown.Path}' ist unbekannt und bleibt wirkungslos.{hint} Beim " +
                "nächsten Speichern über die Oberfläche entfällt sie."));
        }

        // Dasselbe fuer die Erweiterungsdatei obfuskation.json (Befund B8).
        foreach (var unknown in extensions.UnknownProperties)
        {
            var path = $"extensions.{unknown.Path}";
            var hint = unknown.Suggestion is null ? "" : $" Gemeint ist vermutlich '{unknown.Suggestion}'.";
            issues.Add(new ValidationIssue(path, ValidationSeverity.Warning,
                $"Die Eigenschaft '{path}' ist unbekannt und bleibt wirkungslos.{hint} Beim " +
                "nächsten Speichern über die Oberfläche entfällt sie."));
        }

        ValidateGenerators(profile, extensions, issues);
        ValidateTextRules(profile, extensions, issues);
        ValidateFields(profile, extensions, issues);
        ValidateFieldRules(profile, extensions, issues);

        if (profile.Fields.Count == 0 && profile.TextRules.Count == 0)
        {
            issues.Add(new ValidationIssue("fields", ValidationSeverity.Warning,
                "Weder Feld- noch Textregeln sind hinterlegt. Der Lauf würde nichts ersetzen."));
        }

        if (profile.Defaults.UnknownField == FieldAction.Passthrough)
        {
            issues.Add(new ValidationIssue("defaults.unknownField", ValidationSeverity.Warning,
                "Felder ohne Regel werden unverändert durchgereicht. Damit können Echtdaten in die " +
                "Ausgabe gelangen, ohne dass es auffällt. 'error' ist die sichere Vorgabe."));
        }

        return issues;
    }

    private static void ValidateGenerators(Profile profile, ExtensionLibrary extensions, List<ValidationIssue> issues)
    {
        foreach (var (key, settings) in extensions.Generators)
            ValidateGeneratorEntry("extensions.generators", key, settings, issues);

        foreach (var (key, settings) in profile.Generators)
        {
            ValidateGeneratorEntry("generators", key, settings, issues);

            // Ein gleichnamiger Profileintrag gewinnt (siehe
            // GeneratorRegistry.Build) — das ist gewollt moeglich, aber ein
            // wortlos ueberschriebener Erweiterungseintrag ist eine leichte
            // Ueberraschung wert.
            if (extensions.Generators.ContainsKey(key))
            {
                issues.Add(new ValidationIssue($"generators.{key}", ValidationSeverity.Warning,
                    $"'{key}' überschreibt den gleichnamigen Eintrag aus der Erweiterungsdatei für " +
                    "dieses Profil; die Erweiterungsfassung greift hier nicht."));
            }
        }
    }

    private static void ValidateGeneratorEntry(
        string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        var baseName = string.IsNullOrWhiteSpace(settings.Type) ? key : settings.Type;

        if (!GeneratorRegistry.KnownNames.Contains(baseName, StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.type", ValidationSeverity.Error,
                $"Unbekannter Generatortyp '{baseName}'. Verfügbar: " +
                string.Join(", ", GeneratorRegistry.KnownNames)));
        }

        if (settings.MaxDays < 0)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.maxDays", ValidationSeverity.Error,
                "maxDays darf nicht negativ sein."));
        }

        if (settings.MaxDays > GeneratorSettings.MaxDaysLimit)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.maxDays", ValidationSeverity.Error,
                $"maxDays darf höchstens {GeneratorSettings.MaxDaysLimit} sein (rund 100 Jahre); " +
                "größere Verschiebungen führen über den Kalender hinaus."));
        }

        ValidateOptionOwnership(pathPrefix, key, baseName, settings, issues);

        if (string.Equals(baseName, "token", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(settings.Prefix))
        {
            if (!PrefixPattern.IsMatch(settings.Prefix))
            {
                issues.Add(new ValidationIssue($"{pathPrefix}.{key}.prefix", ValidationSeverity.Error,
                    $"Das Präfix '{settings.Prefix}' ist ungültig. Erlaubt sind Buchstaben, " +
                    "Ziffern, '_' und '-', abgeschlossen mit '~' oder '_' " +
                    "(Muster: ^[A-Za-z0-9ÄÖÜäöüß_-]+[~_]$)."));
            }

            // Unabhaengig vom Zeichenvorrat geprueft: das Praefix steht in
            // jedem einzelnen Wert der Spalte, laenger macht die Pseudodatei
            // unleserlicher, statt sie lesbar zu machen.
            if (settings.Prefix.Length > 32)
            {
                issues.Add(new ValidationIssue($"{pathPrefix}.{key}.prefix", ValidationSeverity.Error,
                    "Das Präfix darf höchstens 32 Zeichen lang sein."));
            }
        }

        if (string.Equals(baseName, "dateRange", StringComparison.OrdinalIgnoreCase))
            ValidateDateRange(pathPrefix, key, settings, issues);

        if (string.Equals(baseName, "dateGeneralize", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(settings.Granularity)
            && !AllowedGranularities.Contains(settings.Granularity, StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.granularity", ValidationSeverity.Error,
                $"'{settings.Granularity}' ist keine gültige Granularität. Erlaubt: " +
                string.Join(", ", AllowedGranularities) + "."));
        }

        if (string.Equals(baseName, "pattern", StringComparison.OrdinalIgnoreCase))
            ValidatePattern(pathPrefix, key, settings, issues);

        if (string.Equals(baseName, "wordlist", StringComparison.OrdinalIgnoreCase))
            ValidateWordlist(pathPrefix, key, settings, issues);

        if (string.Equals(baseName, "partialMask", StringComparison.OrdinalIgnoreCase))
            ValidatePartialMask(pathPrefix, key, settings, issues);

        if (string.Equals(baseName, "expression", StringComparison.OrdinalIgnoreCase))
            ValidateExpression(pathPrefix, key, settings, issues);

        if (!string.IsNullOrWhiteSpace(settings.Country))
            ValidateCountry(pathPrefix, key, baseName, settings, issues);

        if (!string.IsNullOrWhiteSpace(settings.Domain))
            ValidateDomain(pathPrefix, key, settings, issues);

        if (settings.Formats is { Count: > 0 })
            ValidateFormats(pathPrefix, key, settings, issues);

        foreach (var date in settings.KeepDates ?? [])
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _))
            {
                issues.Add(new ValidationIssue($"{pathPrefix}.{key}.keepDates", ValidationSeverity.Error,
                    $"'{date}' unter 'keepDates' ist kein Datum im Format yyyy-MM-dd."));
            }
        }
    }

    /// <summary>
    /// Prueft <c>country</c>: <see cref="IbanGenerator.Configure"/> und
    /// <see cref="BicGenerator.Configure"/> uebernehmen nur genau zwei
    /// ASCII-Buchstaben und ignorieren jeden anderen Wert stillschweigend --
    /// wer sich auf einen falschen Laendercode verlaesst, soll das vorher
    /// erfahren, statt dass der Generator kommentarlos bei der Vorgabe bleibt.
    /// </summary>
    private static void ValidateCountry(
        string pathPrefix, string key, string baseName, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        var country = settings.Country!;
        if (country.Length == 2 && country.All(char.IsAsciiLetter))
            return;

        issues.Add(new ValidationIssue($"{pathPrefix}.{key}.country", ValidationSeverity.Error,
            $"'{country}' ist kein gültiger Ländercode. Erwartet sind genau zwei Buchstaben, etwa 'DE' " +
            $"oder 'AT' – jeder andere Wert wird von '{baseName}' stillschweigend übergangen und die " +
            "eingebaute Vorgabe bleibt bestehen."));
    }

    /// <summary>
    /// Prueft <c>domain</c>: <see cref="EmailGenerator.Configure"/> entfernt
    /// zuerst ein fuehrendes '@' und haengt den Rest unveraendert an jede
    /// erzeugte Adresse an, ohne selbst auf Gueltigkeit zu pruefen. Zusaetzlich
    /// eine Warnung, wenn die Domain nicht zu den reservierten
    /// (<see cref="IsReservedDomain"/>) gehoert: eine erreichbare Domain
    /// koennte echten Postfaechern gehoeren, die die erzeugten Adressen dann
    /// unbeabsichtigt treffen.
    /// </summary>
    private static void ValidateDomain(string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        var original = settings.Domain!;
        var domain = original.TrimStart('@');

        var ungueltig = domain.Length == 0
            || domain.Any(char.IsWhiteSpace)
            || domain.Contains('@')
            || !domain.Contains('.');

        if (ungueltig)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.domain", ValidationSeverity.Error,
                $"'{original}' ist keine gültige Domain. Erwartet wird ein Domainname wie 'firma.test', " +
                "ohne Leerraum und ohne weiteres '@'."));
            return;
        }

        if (!IsReservedDomain(domain))
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.domain", ValidationSeverity.Warning,
                $"Die Domain '{domain}' ist möglicherweise echt erreichbar – erzeugte Adressen könnten " +
                "echten Postfächern gehören. Eine reservierte Domain wie firma.test ist sicherer."));
        }
    }

    /// <summary>Prueft <c>formats</c>: ein leerer Eintrag koennte nie mit einem echten Datumsformat gemeint sein.</summary>
    private static void ValidateFormats(string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        if (settings.Formats!.Any(string.IsNullOrEmpty))
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.formats", ValidationSeverity.Error,
                "Ein Eintrag unter 'formats' darf nicht leer sein."));
        }
    }

    /// <summary>Die unterschiedlichen Optionsnamen aus <see cref="OptionOwnership"/>, je einmal.</summary>
    private static readonly string[] DistinctOptions =
        OptionOwnership.Select(eintrag => eintrag.Option).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Prueft jede gesetzte Option gegen <see cref="OptionOwnership"/>: eine
    /// Option, deren Besitzer (<see cref="OwnersOf"/>) den Basistyp dieses
    /// Generators nicht enthaelt, hat dort keine Wirkung und ist ein
    /// Konfigurationsfehler. Gepruft werden die <b>verschiedenen</b>
    /// Optionsnamen, nicht jedes Paar einzeln -- sonst gaebe es bei einer
    /// Option mit mehreren Besitzern (<c>formats</c>, <c>country</c>) einen
    /// Befund je nicht passendem Paar statt einem einzigen, der alle
    /// zulaessigen Basistypen nennt.
    /// </summary>
    private static void ValidateOptionOwnership(
        string pathPrefix, string key, string baseName, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        foreach (var option in DistinctOptions)
        {
            if (!IsOptionSet(settings, option))
                continue;

            var owners = OwnersOf(option);
            if (owners.Contains(baseName, StringComparer.OrdinalIgnoreCase))
                continue;

            if (option == "prefix")
            {
                // Alle anderen Generatoren liefern das Format ihres Wertes (eine
                // gueltige IBAN, eine Zahlenkennung mit erhaltener Stellenzahl,
                // ein verschobenes Datum) — ein vorangestelltes Praefix zerstoert
                // genau das und macht z. B. aus einer IBAN keine IBAN mehr.
                issues.Add(new ValidationIssue($"{pathPrefix}.{key}.prefix", ValidationSeverity.Error,
                    $"'prefix' gilt nur für den Generatortyp 'token'. Generator '{key}' erzeugt Werte " +
                    $"vom Typ '{baseName}', die ihr eigenes Format tragen; ein Präfix würde dieses " +
                    "Format zerstören."));
                continue;
            }

            var ziel = owners.Count == 1
                ? $"den Generatortyp '{owners[0]}'"
                : $"die Generatortypen {FormatOwnerList(owners)}";

            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.{option}", ValidationSeverity.Error,
                $"'{option}' gilt nur für {ziel}. Generator '{key}' " +
                $"erzeugt Werte vom Typ '{baseName}' und wertet '{option}' nicht aus."));
        }
    }

    /// <summary>Formatiert mehrere Basistypen als Aufzaehlung, etwa <c>'iban' und 'bic'</c>.</summary>
    private static string FormatOwnerList(IReadOnlyList<string> owners)
    {
        var quoted = owners.Select(o => $"'{o}'").ToList();
        return quoted.Count == 1
            ? quoted[0]
            : string.Join(", ", quoted.Take(quoted.Count - 1)) + " und " + quoted[^1];
    }

    private static bool IsOptionSet(GeneratorSettings settings, string option) => option switch
    {
        "prefix" => !string.IsNullOrEmpty(settings.Prefix),
        "placeholder" => !string.IsNullOrEmpty(settings.Placeholder),
        "from" => !string.IsNullOrWhiteSpace(settings.From),
        "to" => !string.IsNullOrWhiteSpace(settings.To),
        "granularity" => !string.IsNullOrWhiteSpace(settings.Granularity),
        "pattern" => !string.IsNullOrEmpty(settings.Pattern),
        "values" => settings.Values is { Count: > 0 },
        "keepFirst" => settings.KeepFirst > 0,
        "keepLast" => settings.KeepLast > 0,
        "maskChar" => !string.IsNullOrEmpty(settings.MaskChar),
        "expression" => !string.IsNullOrEmpty(settings.Expression),
        "tables" => settings.Tables is { Count: > 0 },
        // Anders als die uebrigen Optionen hat maxDays keinen leeren Zustand:
        // gespeicherte Profile tragen den Vorgabewert 400 bei jedem Generator.
        // Gesetzt heisst darum "weder Vorgabe noch 0" (0 wirkt wie die Vorgabe).
        "maxDays" => settings.MaxDays is not (0 or GeneratorSettings.DefaultMaxDays),
        "formats" => settings.Formats is { Count: > 0 },
        "keepDates" => settings.KeepDates is not null,
        "country" => !string.IsNullOrWhiteSpace(settings.Country),
        "domain" => !string.IsNullOrWhiteSpace(settings.Domain),
        _ => false,
    };

    private static void ValidateDateRange(
        string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(settings.From) && string.IsNullOrWhiteSpace(settings.To))
            return; // Ohne Angabe gilt das Kalenderjahr des Originals, siehe DateRangeGenerator.

        var fromOk = DateTime.TryParseExact(settings.From, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var from);
        var toOk = DateTime.TryParseExact(settings.To, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var to);

        if (!fromOk || !toOk)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.from", ValidationSeverity.Error,
                "'from' und 'to' müssen beide als ISO-Datum gesetzt sein (z. B. '1950-01-01')."));
            return;
        }

        if (from > to)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.from", ValidationSeverity.Error,
                "'from' darf nicht nach 'to' liegen."));
        }
    }

    private static void ValidatePattern(
        string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        if (settings.Pattern is { Length: 0 })
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.pattern", ValidationSeverity.Error,
                "Die Maske darf nicht leer sein. Nicht gesetzt ist erlaubt -- dann wird sie aus dem " +
                "Original abgeleitet."));
            return;
        }

        if (settings.Pattern is not { Length: > 0 } mask)
            return;

        var pool = PatternValuePool(mask);
        if (pool < MinimumPatternValuePool)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.pattern", ValidationSeverity.Warning,
                $"Die Maske '{mask}' lässt nur {pool} verschiedene Werte zu. Bei vielen Klartexten kann " +
                "der Generator keinen freien Wert mehr finden und der Lauf mit einer " +
                "MappingConflictException abbrechen; eine längere Maske schafft mehr Spielraum."));
        }
    }

    /// <summary>
    /// Groesse des Wertevorrats einer Maske: 'A'/'a' 26 Moeglichkeiten, '9' 10,
    /// 'X' 62, alles andere (auch ein escaptes Zeichen) genau eine. Bricht
    /// frueh ab, sobald die Warnschwelle erreicht ist -- die genaue Groesse
    /// jenseits davon interessiert fuer die Warnung nicht mehr.
    /// </summary>
    private static long PatternValuePool(string mask)
    {
        long pool = 1;
        for (var i = 0; i < mask.Length; i++)
        {
            var symbol = mask[i];
            if (symbol == '\\' && i + 1 < mask.Length)
            {
                i++;
                continue;
            }

            pool *= symbol switch
            {
                'A' or 'a' => 26,
                '9' => 10,
                'X' => 62,
                _ => 1,
            };

            if (pool >= MinimumPatternValuePool)
                return pool;
        }

        return pool;
    }

    private static void ValidateWordlist(
        string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        if (settings.Values is not { Count: > 0 })
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.values", ValidationSeverity.Error,
                $"Generator '{key}' vom Typ 'wordlist' braucht mindestens einen Wert unter 'values'."));
            return;
        }

        if (settings.Values.Count < MinimumWordlistValues)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.values", ValidationSeverity.Warning,
                $"Nur {settings.Values.Count} Werte unter 'values'. Bei vielen Klartexten kann der " +
                "Generator keinen freien Wert mehr finden und der Lauf mit einer " +
                "MappingConflictException abbrechen; mehr Werte schaffen mehr Spielraum."));
        }
    }

    private static void ValidatePartialMask(
        string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        if (settings.KeepFirst < 0)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.keepFirst", ValidationSeverity.Error,
                "'keepFirst' darf nicht negativ sein."));
        }

        if (settings.KeepLast < 0)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.keepLast", ValidationSeverity.Error,
                "'keepLast' darf nicht negativ sein."));
        }

        if (settings.MaskChar is { Length: not 1 })
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.maskChar", ValidationSeverity.Error,
                "'maskChar' muss genau ein Zeichen lang sein."));
        }
    }

    /// <summary>
    /// Prueft einen <c>expression</c>-Eintrag: den Ausdruck selbst (ueber
    /// <see cref="GeneratorExpression.TryParse"/>), die eigenen
    /// Tabellen und, aus beidem zusammen, Laenge und Wertevorrat der
    /// erzeugten Werte. Ein leerer oder fehlerhafter Ausdruck macht die
    /// weiteren Pruefungen unmoeglich und bricht darum sofort ab.
    /// </summary>
    private static void ValidateExpression(
        string pathPrefix, string key, GeneratorSettings settings, List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(settings.Expression))
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Error,
                "Der Ausdruck darf nicht leer sein."));
            return;
        }

        if (!GeneratorExpression.TryParse(settings.Expression, out var expression, out var parseError))
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Error,
                $"Stelle {parseError!.Position}: {parseError.Message}"));
            return;
        }

        // Tabellen ohne Ruecksicht auf Gross-/Kleinschreibung, wie ExpressionGenerator.Configure sie liest.
        var tables = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tablesComplete = true;

        if (settings.DuplicateTableNames is { Count: > 0 })
        {
            tablesComplete = false;
            foreach (var duplicate in settings.DuplicateTableNames)
            {
                issues.Add(new ValidationIssue($"{pathPrefix}.{key}.tables.{duplicate}", ValidationSeverity.Error,
                    $"Der Tabellenname '{duplicate}' ist mehrfach vorhanden (Groß-/Kleinschreibung wird nicht unterschieden)."));
            }
        }

        if (settings.Tables is not null)
        {
            foreach (var (name, values) in settings.Tables)
            {
                if (!declared.Add(name))
                {
                    tablesComplete = false;
                    issues.Add(new ValidationIssue($"{pathPrefix}.{key}.tables.{name}", ValidationSeverity.Error,
                        $"Der Tabellenname '{name}' ist mehrfach vorhanden (Groß-/Kleinschreibung wird nicht unterschieden)."));
                    continue;
                }

                if (!GeneratorExpression.TableNamePattern.IsMatch(name))
                {
                    tablesComplete = false;
                    issues.Add(new ValidationIssue($"{pathPrefix}.{key}.tables", ValidationSeverity.Error,
                        $"Der Tabellenname '{name}' ist ungültig. Erlaubt: ein Buchstabe am Anfang, danach " +
                        "Buchstaben, Ziffern, '_' oder '-'."));
                    continue;
                }

                if (values is not { Count: > 0 })
                {
                    tablesComplete = false;
                    issues.Add(new ValidationIssue($"{pathPrefix}.{key}.tables.{name}", ValidationSeverity.Error,
                        $"Die Tabelle '{name}' braucht mindestens einen Wert."));
                    continue;
                }

                if (values.Any(string.IsNullOrEmpty))
                {
                    tablesComplete = false;
                    issues.Add(new ValidationIssue($"{pathPrefix}.{key}.tables.{name}", ValidationSeverity.Error,
                        $"Die Tabelle '{name}' enthält einen leeren Eintrag."));
                }

                tables[name] = values;
            }
        }

        foreach (var reference in expression!.TableReferences)
        {
            // Eine angelegte, aber leere oder falsch benannte Tabelle hat
            // oben schon ihre eigene Meldung -- "fehlt" waere hier falsch.
            if (!tables.ContainsKey(reference) && !declared.Contains(reference))
            {
                tablesComplete = false;
                issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Error,
                    $"Der Ausdruck verweist auf die Tabelle '{reference}', die unter 'tables' fehlt."));
            }
        }

        if (settings.Tables is not null)
        {
            var referenced = new HashSet<string>(expression.TableReferences, StringComparer.OrdinalIgnoreCase);
            foreach (var name in settings.Tables.Keys)
            {
                if (!referenced.Contains(name))
                {
                    issues.Add(new ValidationIssue($"{pathPrefix}.{key}.tables.{name}", ValidationSeverity.Warning,
                        $"Die Tabelle '{name}' ist angelegt, wird im Ausdruck aber nicht verwendet."));
                }
            }
        }

        // Laenge und Vorrat erst, wenn alle Tabellen in Ordnung sind: eine
        // fehlende oder leere Tabelle zaehlt dort als leer, und zur einen
        // Meldung kaemen sonst zwei Folgemeldungen (leerer Wert moeglich,
        // Vorrat 0), die nur dieselbe Ursache wiederholen.
        if (!tablesComplete)
            return;

        if (expression.MinLength(tables) == 0)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Error,
                "Der Ausdruck kann einen leeren Wert erzeugen – ein leeres Pseudonym ließe sich nicht " +
                "zurückführen."));
        }

        var maxLength = expression.MaxLength(tables);
        if (maxLength > GeneratorExpression.MaxValueLength)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Error,
                $"Der Ausdruck kann Werte bis {maxLength} Zeichen erzeugen, erlaubt sind höchstens " +
                $"{GeneratorExpression.MaxValueLength}."));
        }

        var pool = expression.ValuePool(tables, ExpressionValuePoolCap);
        if (pool == 1)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Error,
                "Der Ausdruck erzeugt immer denselben Wert."));
        }
        else if (pool < MinimumPatternValuePool)
        {
            issues.Add(new ValidationIssue($"{pathPrefix}.{key}.expression", ValidationSeverity.Warning,
                $"Der Ausdruck lässt nur {pool} verschiedene Werte zu. Bei vielen Klartexten kann der " +
                "Generator keinen freien Wert mehr finden und der Lauf mit einer MappingConflictException " +
                "abbrechen; ein längerer Ausdruck oder größere Tabellen schaffen mehr Spielraum."));
        }
    }

    private static void ValidateTextRules(Profile profile, ExtensionLibrary extensions, List<ValidationIssue> issues)
    {
        ValidateTextRuleList(extensions.TextRules, "extensions.textRules", profile, extensions, issues);
        ValidateTextRuleList(profile.TextRules, "textRules", profile, extensions, issues);
    }

    private static void ValidateTextRuleList(
        IReadOnlyList<TextRule> rules, string pathPrefix, Profile profile, ExtensionLibrary extensions,
        List<ValidationIssue> issues)
    {
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            var path = $"{pathPrefix}[{index}]";

            if (string.IsNullOrWhiteSpace(rule.Name))
            {
                issues.Add(new ValidationIssue($"{path}.name", ValidationSeverity.Error,
                    "Jede Textregel braucht einen Namen; Feldregeln verweisen darauf."));
            }
            else if (!seenNames.Add(rule.Name))
            {
                issues.Add(new ValidationIssue($"{path}.name", ValidationSeverity.Error,
                    $"Der Name '{rule.Name}' ist mehrfach vergeben."));
            }

            Regex? compiled = null;
            if (string.IsNullOrWhiteSpace(rule.Pattern))
            {
                issues.Add(new ValidationIssue($"{path}.pattern", ValidationSeverity.Error,
                    "Das Muster darf nicht leer sein."));
            }
            else
            {
                try
                {
                    compiled = new Regex(rule.Pattern);
                }
                catch (ArgumentException ex)
                {
                    issues.Add(new ValidationIssue($"{path}.pattern", ValidationSeverity.Error,
                        $"Ungültiger regulärer Ausdruck: {ex.Message}"));
                }
            }

            ValidateGeneratorReference(profile, extensions, rule.Generator, $"{path}.generator", issues);

            if (rule.CaptureGroup < 0)
            {
                issues.Add(new ValidationIssue($"{path}.captureGroup", ValidationSeverity.Error,
                    "Die Gruppennummer darf nicht negativ sein."));
            }
            else if (rule.CaptureGroup > 0 && compiled is not null && rule.CaptureGroup > compiled.GetGroupNumbers().Max())
            {
                // Heute laeuft die Regel dann still ins Leere (TextRuleEngine:
                // "group.Success" ist falsch) -- sie faende nie etwas, ohne
                // dass das irgendwo auffiele. Das schon kompilierte Regex-Objekt
                // wird hier wiederverwendet statt ein zweites Mal gebaut.
                issues.Add(new ValidationIssue($"{path}.captureGroup", ValidationSeverity.Error,
                    $"Das Muster hat keine Gruppe {rule.CaptureGroup} – die Regel fände nie etwas."));
            }
        }
    }

    private static void ValidateFields(Profile profile, ExtensionLibrary extensions, List<ValidationIssue> issues)
    {
        var textRuleNames = new HashSet<string>(
            extensions.TextRules.Select(rule => rule.Name).Concat(profile.TextRules.Select(rule => rule.Name)),
            StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < profile.Fields.Count; index++)
        {
            var rule = profile.Fields[index];
            var path = $"fields[{index}]";

            if (string.IsNullOrWhiteSpace(rule.Match))
            {
                issues.Add(new ValidationIssue($"{path}.match", ValidationSeverity.Error,
                    "Das Muster für den Feldnamen darf nicht leer sein."));
            }
            else if (rule.MatchType == FieldMatchType.Regex)
            {
                try
                {
                    _ = new Regex(rule.Match);
                }
                catch (ArgumentException ex)
                {
                    issues.Add(new ValidationIssue($"{path}.match", ValidationSeverity.Error,
                        $"Ungültiger regulärer Ausdruck: {ex.Message}"));
                }
            }

            switch (rule.Action)
            {
                case FieldAction.Pseudonymize:
                    if (string.IsNullOrWhiteSpace(rule.Generator))
                    {
                        issues.Add(new ValidationIssue($"{path}.generator", ValidationSeverity.Error,
                            "Bei 'pseudonymize' muss ein Generator angegeben sein."));
                    }
                    else
                    {
                        ValidateGeneratorReference(profile, extensions, rule.Generator, $"{path}.generator", issues);
                    }
                    break;

                case FieldAction.ScanText:
                    if (rule.TextRules is { Count: > 0 })
                    {
                        foreach (var name in rule.TextRules)
                        {
                            if (!textRuleNames.Contains(name))
                            {
                                issues.Add(new ValidationIssue($"{path}.textRules", ValidationSeverity.Error,
                                    $"Die Textregel '{name}' ist nicht definiert."));
                            }
                        }
                    }
                    else if (profile.TextRules.Count == 0 && extensions.TextRules.Count == 0)
                    {
                        issues.Add(new ValidationIssue($"{path}.textRules", ValidationSeverity.Warning,
                            "'scanText' ohne hinterlegte Textregeln bewirkt nichts."));
                    }
                    break;

                case FieldAction.Error:
                    issues.Add(new ValidationIssue($"{path}.action", ValidationSeverity.Warning,
                        $"Für '{rule.Match}' steht noch keine Entscheidung fest; der Lauf wird " +
                        "abbrechen, sobald das Feld auftaucht."));
                    break;
            }
        }
    }

    private static void ValidateGeneratorReference(
        Profile profile, ExtensionLibrary extensions, string? generatorName, string path,
        List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(generatorName))
            return;

        var known = GeneratorRegistry.KnownNames.Contains(generatorName, StringComparer.OrdinalIgnoreCase)
                    || profile.Generators.ContainsKey(generatorName)
                    || extensions.Generators.ContainsKey(generatorName);

        if (!known)
        {
            issues.Add(new ValidationIssue(path, ValidationSeverity.Error,
                $"Unbekannter Generator '{generatorName}'. Verfügbar: " +
                string.Join(", ", GeneratorRegistry.KnownNames)));
            return;
        }

        // Aufgeloest wird ohne Ruecksicht auf die Schreibweise, Namensraum und
        // Seed haengen aber an der Schreibweise des Registers (Befund A9).
        var canonical = GeneratorRegistry.KnownNames
            .Concat(extensions.Generators.Keys)
            .Concat(profile.Generators.Keys)
            .FirstOrDefault(name => string.Equals(name, generatorName, StringComparison.OrdinalIgnoreCase));
        if (canonical is not null && !string.Equals(canonical, generatorName, StringComparison.Ordinal))
        {
            issues.Add(new ValidationIssue(path, ValidationSeverity.Warning,
                $"Der Generator '{generatorName}' heißt eigentlich '{canonical}'. Die Schreibweise hier " +
                "anpassen; gerechnet wird mit der eigentlichen."));
        }
    }

    /// <summary>
    /// Prueft die Spaltenmuster der Erweiterungsdatei
    /// (<see cref="ExtensionLibrary.FieldRules"/>): Muster gesetzt und
    /// uebersetzbar, Generator gesetzt und bekannt -- eingebaut, aus
    /// <see cref="ExtensionLibrary.Generators"/>, aus den Generatoren des
    /// Profils, oder der Sonderwert <c>scanText</c>.
    /// </summary>
    private static void ValidateFieldRules(Profile profile, ExtensionLibrary extensions, List<ValidationIssue> issues)
    {
        for (var index = 0; index < extensions.FieldRules.Count; index++)
        {
            var rule = extensions.FieldRules[index];
            var path = $"extensions.fieldRules[{index}]";

            if (string.IsNullOrWhiteSpace(rule.Pattern))
            {
                issues.Add(new ValidationIssue($"{path}.pattern", ValidationSeverity.Error,
                    "Das Muster darf nicht leer sein."));
            }
            else
            {
                try
                {
                    _ = new Regex(rule.Pattern);
                }
                catch (ArgumentException ex)
                {
                    issues.Add(new ValidationIssue($"{path}.pattern", ValidationSeverity.Error,
                        $"Ungültiger regulärer Ausdruck: {ex.Message}"));
                }
            }

            if (string.IsNullOrWhiteSpace(rule.Generator))
            {
                issues.Add(new ValidationIssue($"{path}.generator", ValidationSeverity.Error,
                    "Der Generator darf nicht leer sein."));
            }
            else if (!string.Equals(rule.Generator, "scanText", StringComparison.OrdinalIgnoreCase))
            {
                ValidateGeneratorReference(profile, extensions, rule.Generator, $"{path}.generator", issues);
            }
        }
    }
}
