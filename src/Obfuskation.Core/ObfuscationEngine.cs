using System.Diagnostics;
using Obfuskation.Core.Configuration;
using Obfuskation.Core.Detection;
using Obfuskation.Core.Formats;
using Obfuskation.Core.Generation;
using Obfuskation.Core.Mapping;
using Obfuskation.Core.Reporting;

namespace Obfuskation.Core;

/// <summary>Welches Dateiformat verarbeitet wird.</summary>
public enum DataFormat
{
    /// <summary>Aus der Dateiendung bestimmen, sonst Freitext.</summary>
    Auto,
    Csv,
    Json,
    Text,
}

/// <summary>Einstellungen eines einzelnen Laufs.</summary>
public sealed class RunOptions
{
    /// <summary>Unbehandelte Felder fuehren zum Abbruch, unabhaengig vom Profil.</summary>
    public bool Strict { get; set; }

    /// <summary>
    /// Nichts schreiben: weder Ausgabe noch neue Eintraege in der Tabelle. Der
    /// Bericht entsteht trotzdem vollstaendig.
    /// </summary>
    public bool DryRun { get; set; }

    public DataFormat Format { get; set; } = DataFormat.Auto;

    /// <summary>Die Sicherung gegen einen Mapping-Store im Git-Verzeichnis aufheben.</summary>
    public bool AllowUnsafeStore { get; set; }
}

/// <summary>Ergebnis eines Laufs: die erzeugten Daten und der Bericht.</summary>
/// <param name="Content">Die Ausgabedaten.</param>
/// <param name="Report">Der Bericht, frei von Klartexten.</param>
public sealed record RunResult(byte[] Content, RunReport Report);

/// <summary>Wie ein einzelnes Feld nach dem Regelwerk behandelt wuerde.</summary>
/// <param name="FieldName">Spaltenname oder JSON-Eigenschaft.</param>
/// <param name="Action">Die zugeordnete Behandlung.</param>
/// <param name="Generator">Generatorname, falls ersetzt wird.</param>
/// <param name="IsDecided">
/// Ob eine Entscheidung getroffen ist. <c>false</c> heisst: ein Lauf wuerde an
/// diesem Feld abbrechen.
/// </param>
/// <param name="IsFromDefault">Ob keine eigene Regel greift, sondern die Vorgabe.</param>
/// <param name="Rule">Die getroffene Feldregel, oder <c>null</c> bei der Vorgabe.</param>
public sealed record FieldAnalysis(
    string FieldName,
    FieldAction Action,
    string? Generator,
    bool IsDecided,
    bool IsFromDefault,
    FieldRule? Rule = null);

/// <summary>Struktur einer Datei samt der Behandlung, die jedes Feld erfahren wuerde.</summary>
public sealed record AnalysisResult(InspectedFile File, IReadOnlyList<FieldAnalysis> Fields)
{
    /// <summary>Felder, fuer die noch keine Entscheidung feststeht.</summary>
    // "field" waere hier kein gueltiger Name: seit C# 14 ist es innerhalb eines
    // Eigenschaftsaccessors ein Schluesselwort.
    public IReadOnlyList<FieldAnalysis> Undecided
        => Fields.Where(analysis => !analysis.IsDecided).ToList();
}

/// <summary>
/// Der Einstiegspunkt fuer alle Vorgaenge. Sowohl das Kommandozeilenprogramm als
/// auch eine spaetere grafische Oberflaeche arbeiten ausschliesslich hierueber;
/// die Klasse selbst gibt nichts aus und kennt keine Konsole.
/// </summary>
public sealed class ObfuscationEngine
{
    private readonly Profile _profile;
    private readonly ExtensionLibrary _extensions;

    /// <summary>
    /// Das Profil mit hineingemischten Textregeln der Erweiterungsdatei: eine
    /// Erweiterungsregel gilt genauso wie eine Profilregel, ausser eine
    /// gleichnamige Profilregel ersetzt sie vollstaendig (siehe
    /// <see cref="MergeTextRules"/>). Alles, was Textregeln verarbeitet
    /// (Resolver, ObfuscateTransformer, ScanTransformer, ...) bekommt dieses
    /// Profil statt <see cref="_profile"/>, damit die Vereinigung an genau
    /// einer Stelle entsteht.
    /// </summary>
    private readonly Profile _effectiveProfile;

    /// <summary>Warnungen zum Profil selbst, die jeder Laufbericht wiederholt.</summary>
    private readonly IReadOnlyList<string> _profileWarnings;

    public ObfuscationEngine(Profile profile, ExtensionLibrary? extensions = null)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _extensions = extensions ?? ExtensionLibrary.Load();
        _effectiveProfile = MergeTextRules(_profile, _extensions);

        var issues = ProfileValidator.Validate(profile, _extensions);

        // Prueferwarnungen sieht sonst nur die Oberflaeche. Ein Tippfehler im
        // Profil oder in der Erweiterungsdatei betrifft aber gerade die
        // Kommandozeile; er gehoert deshalb in jeden Laufbericht (Befund C5 / B8).
        var unknownPaths = profile.UnknownProperties.Select(u => u.Path)
            .Concat(_extensions.UnknownProperties.Select(u => $"extensions.{u.Path}"))
            .ToHashSet(StringComparer.Ordinal);
        _profileWarnings = issues
            .Where(issue => issue.Severity == ValidationSeverity.Warning && unknownPaths.Contains(issue.Path))
            .Select(issue => issue.Message)
            .ToList();

        var errors = issues.Where(issue => issue.Severity == ValidationSeverity.Error).ToList();
        if (errors.Count > 0)
            throw new ConfigurationException(
                "Die Konfiguration ist fehlerhaft:" + Environment.NewLine +
                string.Join(Environment.NewLine, errors.Select(e => $"  {e.Path}: {e.Message}")),
                issues);
    }

    /// <summary>Pfad des Mapping-Stores, wie er sich aus dem Profil ergibt.</summary>
    public string ResolveMappingStorePath()
        => PathHelper.ResolveMappingStore(_profile);

    /// <summary>
    /// Sieht sich eine Datei an und ordnet jedem Feld seine Behandlung zu.
    ///
    /// Anders als <see cref="Obfuscate"/> bricht dies bei einem Feld ohne
    /// Entscheidung <b>nicht</b> ab: die Oberflaeche muss den offenen Zustand
    /// gerade anzeigen koennen. Verarbeitet wird dabei nichts — gelesen wird
    /// nur die Struktur, was auch bei grossen Dateien sofort geht.
    /// </summary>
    public AnalysisResult Analyze(byte[] content, string? inputName, RunOptions? options = null)
    {
        options ??= new RunOptions();

        var file = FieldInspector.Inspect(content, inputName, _profile.Input);
        var resolver = CreateResolver(options);

        // Bei JSON entscheidet der Lauf je Pfad (Befund B1); die Feldliste
        // muss dasselbe zeigen. Bestehen Regeln mit konkreten Indizes, bleiben
        // die Indizes auch in der Analyse erhalten (Befund A7).
        var occurrences = file.Format == DataFormat.Json
            ? JsonProcessor.ListFields(
                content, _profile.Input.Encoding, JsonProcessor.HasConcreteIndexRules(_effectiveProfile))
            : Array.Empty<FieldOccurrence>();

        var terminatedPrefixes = new List<string>();
        var coveredActionByPath = new Dictionary<string, ResolvedFieldRule>(StringComparer.Ordinal);
        foreach (var occurrence in occurrences)
        {
            if (FieldRuleResolver.IsUnderPrefix(occurrence.JsonPath, terminatedPrefixes))
                continue;

            var resolved = resolver.Resolve(occurrence.Name, occurrence.JsonPath);
            if (occurrence.JsonPath is not null
                && FieldRuleResolver.IsTerminatedContainerRule(resolved, occurrence.IsContainer))
            {
                terminatedPrefixes.Add(occurrence.JsonPath);
                coveredActionByPath[occurrence.JsonPath] = resolved;
            }
        }

        var fields = new List<FieldAnalysis>(file.FieldNames.Count);
        foreach (var fieldName in file.FieldNames)
        {
            var matching = occurrences
                .Where(o => !o.IsNameless && string.Equals(o.Name, fieldName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var active = matching
                .Where(o => !FieldRuleResolver.IsUnderPrefix(o.JsonPath, terminatedPrefixes))
                .OrderByDescending(o => o.JsonPath!.Length)
                .Select(o => resolver.Resolve(o.Name, o.JsonPath))
                .ToList();

            if (active.Count == 0 && matching.Count > 0)
            {
                // Saemtliche Vorkommen dieses Feldes liegen in einem geschwaerzten
                // oder entfernten Container und werden nicht separat durchlaufen.
                var coveringPrefix = terminatedPrefixes.First(prefix =>
                    FieldRuleResolver.IsUnderPrefix(matching[0].JsonPath, [prefix]));
                var parentRule = coveredActionByPath[coveringPrefix];
                fields.Add(new FieldAnalysis(
                    fieldName,
                    parentRule.Action,
                    parentRule.Generator,
                    IsDecided: true,
                    IsFromDefault: false,
                    parentRule.Rule));
                continue;
            }

            if (active.Count == 0)
                active.Add(resolver.Resolve(fieldName));

            var rule = active.FirstOrDefault(r => r.Action == FieldAction.Error) ?? active[0];

            fields.Add(new FieldAnalysis(
                fieldName,
                rule.Action,
                rule.Generator,
                IsDecided: rule.Action != FieldAction.Error,
                rule.IsFromDefault,
                rule.Rule));
        }

        // Namenlose Werte (Elemente eines Wurzelfeldes) laufen ohne eigene
        // Regel durch die Textregeln -- ausser die Vorgabe verlangt den Abbruch.
        foreach (var nameless in occurrences.Where(o => o.IsNameless))
        {
            var rule = resolver.Resolve(nameless.Name, nameless.JsonPath);
            var asText = rule.IsFromDefault && rule.Action != FieldAction.Error;
            fields.Add(new FieldAnalysis(
                nameless.Name,
                asText ? FieldAction.ScanText : rule.Action,
                rule.Generator,
                IsDecided: rule.Action != FieldAction.Error,
                rule.IsFromDefault,
                rule.Rule));
        }

        return new AnalysisResult(file, fields);
    }

    /// <summary>
    /// Zeigt, welches Pseudonym ein Wert bekaeme — ohne etwas festzuhalten.
    ///
    /// Achtung: existiert noch keine Ersetzungstabelle, wird ein Salt erzeugt
    /// und nicht gespeichert. Der gezeigte Wert ist dann nur beispielhaft und
    /// weicht vom spaeteren echten Lauf ab. <see cref="MappingStoreExists"/>
    /// sagt, welcher der beiden Faelle vorliegt.
    /// </summary>
    public string PreviewValue(string generatorName, string sampleValue)
    {
        if (string.IsNullOrEmpty(sampleValue))
            return sampleValue;

        using var store = MappingStore.Open(
            ResolveMappingStorePath(), _profile.ProfileName,
            readOnly: true, allowInsideGitWorkingTree: true);

        var deriver = new SeedDeriver(store.Salt);
        var generators = BuildGenerators(deriver, store, report: null);
        var pseudonymizer = CreatePseudonymizer(deriver, generators, store);

        return pseudonymizer.Pseudonymize(generatorName, sampleValue, persist: false);
    }

    /// <summary>
    /// Ob bereits eine Ersetzungstabelle besteht. Ist sie es nicht, sind
    /// Vorschauwerte nur beispielhaft.
    /// </summary>
    public bool MappingStoreExists => File.Exists(ResolveMappingStorePath());

    /// <summary>
    /// Legt die Ersetzungstabelle an, falls es sie noch nicht gibt, und macht
    /// damit jede folgende Vorschau verbindlich — siehe
    /// <see cref="MappingStore.EnsureCreated"/>. Fuer die Textansicht der
    /// Oberflaeche, die fortlaufend eine Vorschau zeigt, deren Werte der
    /// Anwender anschliessend kopiert: was er sieht, muss das sein, was er
    /// bekommt.
    ///
    /// Duenne Huelle, damit die Oberflaeche den Store nicht selbst oeffnen muss
    /// und die Ablageregeln (Git-Sicherung, Rechte) an einer Stelle bleiben.
    /// </summary>
    public void EnsureMappingStore(bool allowUnsafeStore = false)
    {
        using var store = OpenStore(new RunOptions { AllowUnsafeStore = allowUnsafeStore }, readOnly: false);
        store.EnsureCreated();
    }

    /// <summary>
    /// Pseudonymisiert gezielt einzelne Werte (etwa die angehakten Funde der
    /// Textansicht, Befund A2), sodass abgewaehlte Stellen weder ersetzt noch
    /// in der Ersetzungstabelle festgehalten werden.
    /// </summary>
    public IReadOnlyList<string> ObfuscateValues(
        IReadOnlyList<(string Generator, string Plaintext)> items, RunOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        options ??= new RunOptions();

        if (items.Count == 0)
            return Array.Empty<string>();

        using var store = OpenStore(options, readOnly: options.DryRun);
        var deriver = new SeedDeriver(store.Salt);
        var generators = BuildGenerators(deriver, store, report: null);
        var pseudonymizer = CreatePseudonymizer(deriver, generators, store);

        var results = new List<string>(items.Count);
        foreach (var (generator, plaintext) in items)
            results.Add(pseudonymizer.Pseudonymize(generator, plaintext, persist: !options.DryRun));

        if (!options.DryRun)
        {
            RecordDateOffsets(generators, store);
            store.EnsureCreated();
            store.Save();
        }

        return results;
    }

    /// <param name="progress">
    /// Empfaengt Zwischenstaende. Die Meldungen kommen aus dem Hintergrundfaden;
    /// wer sie anzeigt, muss selbst in seinen Faden zurueckwechseln — ein
    /// <c>Progress&lt;T&gt;</c> tut das von sich aus.
    /// </param>
    public Task<RunResult> ObfuscateAsync(byte[] content, string? inputName, RunOptions options,
        CancellationToken cancellationToken = default, IProgress<RunProgress>? progress = null)
        => Task.Run(() => Obfuscate(content, inputName, options, progress, cancellationToken),
            cancellationToken);

    public Task<RunResult> DeobfuscateAsync(byte[] content, string? inputName, RunOptions options,
        CancellationToken cancellationToken = default, IProgress<RunProgress>? progress = null)
        => Task.Run(() => Deobfuscate(content, inputName, options, progress, cancellationToken),
            cancellationToken);

    public Task<RunResult> ScanAsync(byte[] content, string? inputName, RunOptions options,
        CancellationToken cancellationToken = default, IProgress<RunProgress>? progress = null)
        => Task.Run(() => Scan(content, inputName, options, progress, cancellationToken),
            cancellationToken);

    public RunResult Obfuscate(
        byte[] content,
        string? inputName,
        RunOptions options,
        IProgress<RunProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var report = StartReport("obfuscate", inputName);
        var stopwatch = Stopwatch.StartNew();

        // Bei einem Probelauf wird der Store nur gelesen; die Sperre entfaellt,
        // damit ein Probelauf einen echten Lauf nicht behindert.
        using var store = OpenStore(options, readOnly: options.DryRun);
        TransferOpenWarnings(store, report);

        var deriver = new SeedDeriver(store.Salt);
        var generators = BuildGenerators(deriver, store, report);
        var pseudonymizer = CreatePseudonymizer(deriver, generators, store);
        var resolver = CreateResolver(options);

        var transformer = new ObfuscateTransformer(
            _effectiveProfile, resolver, pseudonymizer, new TextRuleEngine(), report, persist: !options.DryRun);

        var result = RunProcessor(content, inputName, options, transformer, report, progress, cancellationToken);

        if (report.Format == "text")
        {
            if (_effectiveProfile.TextRules.Count == 0)
                report.Warn("freitextOhneTextregeln",
                    "Die Eingabe wurde als Freitext verarbeitet, das Profil hat aber keine Textregeln. " +
                    "Im Freitext greifen nur Textregeln.");
            if (transformer.TextReplacementCount == 0)
                report.Warn("freitextOhneErsetzung",
                    "Die Eingabe wurde als Freitext verarbeitet, und keine Textregel hat etwas gefunden; " +
                    "die Ausgabe entspricht der Eingabe. Feldregeln wirken im Freitext nicht -- handelt es " +
                    "sich um CSV oder JSON, die Endung anpassen oder --format setzen.");
        }

        // Auch ein Lauf ohne einzigen Tabelleneintrag (nur dateShift, nur
        // nicht umkehrbare Generatoren) muss das Salt festschreiben: sonst
        // wuerfelt der naechste Lauf ein neues, und mit ihm einen neuen
        // Datumsversatz (Befund A1).
        if (!options.DryRun)
        {
            RecordDateOffsets(generators, store);
            store.EnsureCreated();
            store.Save();
        }

        report.NewMappings = store.NewEntries;
        report.TotalMappings = store.TotalEntries;
        report.DurationMs = stopwatch.ElapsedMilliseconds;

        return new RunResult(result, report);
    }

    public RunResult Deobfuscate(
        byte[] content,
        string? inputName,
        RunOptions options,
        IProgress<RunProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var report = StartReport("deobfuscate", inputName);
        var stopwatch = Stopwatch.StartNew();

        // Die Rueckabbildung veraendert die Tabelle nicht.
        using var store = OpenStore(options, readOnly: true);
        TransferOpenWarnings(store, report);

        var deriver = new SeedDeriver(store.Salt);
        var generators = BuildGenerators(deriver, store, report);
        var pseudonymizer = CreatePseudonymizer(deriver, generators, store);
        var reverseMapper = new ReverseTextMapper(store, generators);
        var resolver = CreateResolver(options);

        var transformer = new DeobfuscateTransformer(_effectiveProfile, resolver, pseudonymizer, reverseMapper, report);
        var result = RunProcessor(content, inputName, options, transformer, report, progress, cancellationToken);

        if (reverseMapper.AmbiguousCount > 0 && report.RuleHits.GetValueOrDefault("freitext") > 0)
            report.Warn("mehrdeutigesPseudonym",
                $"{reverseMapper.AmbiguousCount} Pseudonym(e) stehen in mehreren Namensräumen für " +
                "verschiedene Klartexte. Im Freitext ist die Rückübersetzung dort mehrdeutig; es gilt " +
                "jeweils der Eintrag des alphabetisch ersten Namensraums.");

        // Eine deutliche Abschlusszeile statt nur Einzelbefunden: wer die
        // Klartextdatei weitergibt, soll sehen, dass sie Pseudonyme enthaelt.
        var unbekannt = report.Findings.Count(f => f.Kind == "unbekanntesPseudonym");
        if (unbekannt > 0)
            report.Warn("unbekanntePseudonyme",
                $"{unbekannt} Wert(e) ließen sich nicht zurückführen und stehen unverändert in der " +
                "Ausgabe. Stammt die Datei aus einem anderen Profil oder wurde sie nach dem " +
                "Verschleiern verändert?");

        // Generatoren mit eigener Umkehrung (heute nur dateShift) rechnen ohne
        // Tabelleneintrag ueber den profilweiten Offset zurueck. Mit einem
        // falschen Profil ist dieser Offset ein anderer Wert, das Ergebnis also
        // ein plausibles, aber falsches Datum -- waehrend alle anderen Spalten
        // korrekt als unbekanntesPseudonym auffallen. Der Bezug laeuft ueber
        // HasIntrinsicInverse statt ueber den Namen "dateShift": ein Profil
        // kann diesen Typ unter einem eigenen Namensraum fuehren, und
        // RuleHits zaehlt unter dem Namen aus der Feldregel, nicht unter dem
        // eingebauten Generatornamen.
        var intrinsicInverseNames = generators.All
            .Where(entry => entry.Value.HasIntrinsicInverse)
            .Select(entry => entry.Key);
        var dateShiftTraf = intrinsicInverseNames.Any(name => report.RuleHits.GetValueOrDefault(name) > 0);
        var unbekanntePseudonyme = report.Findings.Any(f => f.Kind == "unbekanntesPseudonym");
        if (dateShiftTraf && unbekanntePseudonyme)
            report.Warn("datumMitFremdemProfil",
                "Es wurden Datumswerte zurückgerechnet, während andere Werte unbekannt blieben. " +
                "Das deutet auf ein falsches Profil hin: Datumsspalten werden ohne Tabelleneintrag " +
                "über den profilweiten Versatz zurückgerechnet und ergeben dann plausible, aber " +
                "falsche Daten. Bei richtigem Profil muss die Befundzahl 0 sein (außer bei redact " +
                "und drop).");

        report.TotalMappings = store.TotalEntries;
        report.DurationMs = stopwatch.ElapsedMilliseconds;

        return new RunResult(result, report);
    }

    public RunResult Scan(
        byte[] content,
        string? inputName,
        RunOptions options,
        IProgress<RunProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var report = StartReport("scan", inputName);
        var stopwatch = Stopwatch.StartNew();

        using var store = OpenStore(options, readOnly: true);
        TransferOpenWarnings(store, report);

        var resolver = CreateResolver(options);
        var generators = GeneratorRegistry.Build(_profile, new SeedDeriver(store.Salt), _extensions);
        var transformer = new ScanTransformer(_effectiveProfile, resolver, new TextRuleEngine(), store, report, generators);

        // Das Ergebnis wird verworfen: geprueft wird, nicht veraendert.
        RunProcessor(content, inputName, options, transformer, report, progress, cancellationToken);

        report.TotalMappings = store.TotalEntries;
        report.DurationMs = stopwatch.ElapsedMilliseconds;

        return new RunResult(content, report);
    }

    private FieldRuleResolver CreateResolver(RunOptions options)
    {
        if (!options.Strict)
            return new FieldRuleResolver(_effectiveProfile);

        // Der strenge Modus wirkt nur auf eine Kopie, damit das geladene Profil
        // unveraendert bleibt und die Oberflaeche es weiter anzeigen kann.
        var strictProfile = CloneWithStrictDefaults(_effectiveProfile);
        return new FieldRuleResolver(strictProfile);
    }

    /// <summary>
    /// Fuehrt die Textregeln der Erweiterungsdatei und des Profils zusammen —
    /// die Vereinigung selbst steht bei <see cref="ExtensionLibrary.MergeTextRules"/>,
    /// gemeinsam genutzt mit der Oberflaeche, damit dort nie etwas anderes
    /// gefunden wird als das, was ein echter Lauf ersetzt. Prioritaeten
    /// bleiben unveraendert, die vorhandene Ueberlappungsaufloesung in
    /// <see cref="Detection.TextRuleEngine"/> braucht keine Anpassung.
    ///
    /// Ohne Erweiterungsregeln wird <paramref name="profile"/> unveraendert
    /// zurueckgegeben — der haeufige Fall bleibt damit ohne zusaetzliche Kopie.
    /// </summary>
    private static Profile MergeTextRules(Profile profile, ExtensionLibrary extensions)
    {
        if (extensions.TextRules.Count == 0)
            return profile;

        var merged = extensions.MergeTextRules(profile.TextRules);

        // Nur die Textregeln aendern sich; alles andere bleibt dieselbe
        // Referenz wie im Original, damit z. B. CloneWithStrictDefaults und
        // die Defaults-Zugriffe der Transformer unveraendert weiterarbeiten.
        return new Profile
        {
            Version = profile.Version,
            ProfileName = profile.ProfileName,
            Description = profile.Description,
            MappingStore = profile.MappingStore,
            Input = profile.Input,
            Defaults = profile.Defaults,
            Fields = profile.Fields,
            TextRules = merged.ToList(),
            Generators = profile.Generators,
        };
    }

    private static Profile CloneWithStrictDefaults(Profile profile) => new()
    {
        Version = profile.Version,
        ProfileName = profile.ProfileName,
        Description = profile.Description,
        MappingStore = profile.MappingStore,
        Input = profile.Input,
        Defaults = new ProfileDefaults
        {
            UnknownField = FieldAction.Error,
            RedactionPlaceholder = profile.Defaults.RedactionPlaceholder,
            EmptyValues = profile.Defaults.EmptyValues,
        },
        Fields = profile.Fields,
        TextRules = profile.TextRules,
        Generators = profile.Generators,
    };

    private MappingStore OpenStore(RunOptions options, bool readOnly)
        => MappingStore.Open(ResolveMappingStorePath(), _profile.ProfileName, readOnly, options.AllowUnsafeStore);

    /// <summary>
    /// Baut die Generatoren und setzt bei <c>dateShift</c> den in der Tabelle
    /// festgehaltenen Versatz ein (Befund C3). Weicht der aus Salt und
    /// <c>maxDays</c> abgeleitete Versatz davon ab, wurde die Einstellung nach
    /// dem ersten Lauf geaendert; es gilt trotzdem der festgehaltene, sonst
    /// rechnete die Rueckuebersetzung aelterer Dateien falsch zurueck. Der
    /// Bericht nennt den Versatz selbst nicht: mit ihm liessen sich alle Daten
    /// zurueckrechnen.
    /// </summary>
    private GeneratorRegistry BuildGenerators(SeedDeriver deriver, MappingStore store, RunReport? report)
    {
        var generators = GeneratorRegistry.Build(_profile, deriver, _extensions);
        foreach (var (name, generator) in generators.All)
        {
            if (generator is not DateShiftGenerator dateShift || !store.TryGetDateOffset(name, out var stored))
                continue;

            if (stored != dateShift.OffsetDays)
                report?.Warn("datumsversatzFestgehalten",
                    $"Für '{name}' gilt der beim ersten Lauf festgehaltene Datumsversatz; mit den heutigen " +
                    "Einstellungen (etwa maxDays) ergäbe sich ein anderer. So bleiben ältere Dateien " +
                    "umkehrbar. Soll ein neuer Versatz gelten, einen neuen Generatoreintrag mit " +
                    "\"type\": \"dateShift\" anlegen und die Feldregeln darauf umstellen.");

            dateShift.SetOffsetDays(stored);
        }
        return generators;
    }

    /// <summary>
    /// Haelt nach einem echten Lauf den Versatz jedes benutzten
    /// <c>dateShift</c>-Namensraums fest, der noch keinen hat (Befund C3).
    /// </summary>
    private static void RecordDateOffsets(GeneratorRegistry generators, MappingStore store)
    {
        foreach (var (name, generator) in generators.All)
        {
            if (generator is DateShiftGenerator { WasUsed: true } dateShift)
                store.SetDateOffset(name, dateShift.OffsetDays);
        }
    }

    private Pseudonymizer CreatePseudonymizer(SeedDeriver deriver, GeneratorRegistry generators, MappingStore store)
        => new(deriver, generators, store, _profile.Defaults.IsEffectivelyEmpty);

    private byte[] RunProcessor(
        byte[] content, string? inputName, RunOptions options, IRecordTransformer transformer,
        RunReport report, IProgress<RunProgress>? progress, CancellationToken cancellationToken)
    {
        var format = ResolveFormat(options.Format, inputName, out var guessed);

        // Mangels bekannter Endung als Freitext: dort wirken weder die
        // Feldregeln noch 'strict'. Eine CSV namens .dat liefe sonst mit
        // Erfolgsmeldung unveraendert durch (Befund A6).
        if (guessed)
        {
            var extension = Path.GetExtension(inputName);
            var shown = string.IsNullOrEmpty(extension) ? "(keine Endung)" : extension;
            if (options.Strict)
                throw new ConfigurationException(
                    $"Die Dateiendung {shown} ist unbekannt; die Datei würde als Freitext verarbeitet, in " +
                    "dem nur Textregeln greifen. Im strengen Modus wird das nicht stillschweigend " +
                    "angenommen: auf der Kommandozeile '--format text' (oder csv, json) setzen, oder " +
                    "die Datei passend umbenennen (.txt, .csv, .json).");

            report.Warn("formatUnbekannt",
                $"Die Dateiendung {shown} ist unbekannt; die Datei wurde als Freitext verarbeitet. Dort " +
                "greifen nur Textregeln, keine Feldregeln.");
        }

        return format switch
        {
            DataFormat.Csv => new CsvProcessor(_profile)
                .Process(content, transformer, report, progress, cancellationToken),
            DataFormat.Json => new JsonProcessor(_profile)
                .Process(content, transformer, report, progress, cancellationToken),
            _ => new PlainTextProcessor(_profile)
                .Process(content, transformer, report, progress, cancellationToken),
        };
    }

    /// <summary>Bestimmt das Format aus der Vorgabe oder der Dateiendung.</summary>
    public static DataFormat ResolveFormat(DataFormat requested, string? inputName)
        => ResolveFormat(requested, inputName, out _);

    /// <summary>Endungen, die ausdruecklich Freitext bezeichnen.</summary>
    private static readonly string[] TextExtensions = [".txt", ".text", ".md", ".markdown", ".log"];

    /// <summary>
    /// Wie <see cref="ResolveFormat(DataFormat, string?)"/>.
    /// <paramref name="guessed"/> sagt, ob Freitext nur mangels bekannter
    /// Endung gewaehlt wurde -- nicht bei ausdruecklichem Format, bekannter
    /// Textendung oder der Standardeingabe (kein Dateiname).
    /// </summary>
    public static DataFormat ResolveFormat(DataFormat requested, string? inputName, out bool guessed)
    {
        guessed = false;
        if (requested != DataFormat.Auto)
            return requested;

        var extension = string.IsNullOrEmpty(inputName) ? "" : Path.GetExtension(inputName).ToLowerInvariant();

        switch (extension)
        {
            case ".csv" or ".tsv":
                return DataFormat.Csv;
            case ".json":
                return DataFormat.Json;
            default:
                guessed = !string.IsNullOrEmpty(inputName) && !TextExtensions.Contains(extension);
                return DataFormat.Text;
        }
    }

    private RunReport StartReport(string command, string? inputName)
    {
        var report = new RunReport
        {
            Command = command,
            Input = inputName,
        };

        foreach (var warning in _profileWarnings)
            report.Warn("unbekannteEigenschaft", warning);

        return report;
    }

    private static void TransferOpenWarnings(MappingStore store, RunReport report)
    {
        foreach (var warning in store.OpenWarnings)
            report.Warn("mappingStore", warning);
    }
}
