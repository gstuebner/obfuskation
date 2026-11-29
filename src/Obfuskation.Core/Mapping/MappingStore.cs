using System.Text.Json;
using System.Text.Json.Serialization;
using Obfuskation.Core.Generation;

namespace Obfuskation.Core.Mapping;

/// <summary>
/// Verwaltet die Ersetzungstabelle: haelt sie im Speicher, sichert sie atomar auf
/// Platte und setzt die Zugriffsrechte durch.
/// </summary>
public sealed class MappingStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly MappingDocument _document;

    /// <summary>Rueckwaertsindex je Namensraum: Pseudonym auf Klartext.</summary>
    private readonly Dictionary<string, Dictionary<string, string>> _reverse = new(StringComparer.Ordinal);

    private FileStream? _lock;
    private bool _dirty;

    private MappingStore(string path, MappingDocument document, FileStream? lockStream)
    {
        Path = path;
        _document = document;
        _lock = lockStream;
        if (_document.DateOffsets is not null)
        {
            var normalized = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in _document.DateOffsets)
                normalized.TryAdd(key, value);
            _document.DateOffsets = normalized;
        }
        BuildReverseIndex();
    }

    public string Path { get; }

    public string ProfileName => _document.ProfileName;

    public byte[] Salt => Convert.FromBase64String(_document.Salt);

    /// <summary>Ob seit dem Laden Eintraege hinzugekommen sind.</summary>
    public bool HasUnsavedChanges => _dirty;

    /// <summary>Hinweise, die beim Oeffnen aufgefallen sind (etwa zu weite Dateirechte).</summary>
    public IReadOnlyList<string> OpenWarnings { get; private init; } = Array.Empty<string>();

    public int TotalEntries => _document.Namespaces.Values.Sum(n => n.Count);

    public int NewEntries { get; private set; }

    /// <summary>
    /// Oeffnet den Store, legt ihn bei Bedarf an und sperrt ihn gegen parallele Laeufe.
    /// </summary>
    /// <param name="path">Pfad zur Mapping-Datei.</param>
    /// <param name="profileName">Erwarteter Profilname.</param>
    /// <param name="readOnly">Ohne Sperre oeffnen, etwa fuer reine Auskunft.</param>
    /// <param name="allowInsideGitWorkingTree">
    /// Die Sicherung gegen eine Ablage im Git-Arbeitsverzeichnis aufheben.
    /// </param>
    public static MappingStore Open(
        string path,
        string profileName,
        bool readOnly = false,
        bool allowInsideGitWorkingTree = false)
    {
        path = System.IO.Path.GetFullPath(PathHelper.ExpandHome(path));
        var warnings = new List<string>();

        if (!allowInsideGitWorkingTree && PathHelper.IsInsideGitWorkingTree(path))
        {
            throw new MappingConflictException(
                $"Der Mapping-Store soll unter {path} abgelegt werden, das liegt in einem " +
                "Git-Arbeitsverzeichnis. Die Datei enthält sämtliche Echtdaten und darf dort " +
                "nicht liegen. Pfad in der Konfiguration ändern oder --allow-unsafe-store setzen.");
        }

        var directory = System.IO.Path.GetDirectoryName(path)!;
        var existedBefore = Directory.Exists(directory);

        if (readOnly)
        {
            // Nur lesend wird nichts angelegt und nichts veraendert -- auch die
            // Vorschau der Oberflaeche oeffnet so (Befund B8). Gemeldet wird
            // trotzdem, was zu offen steht.
            if (existedBefore)
                FilePermissions.CheckDirectory(directory, warnings);
        }
        else
        {
            Directory.CreateDirectory(directory);

            // Rechte setzt das Programm nur an Verzeichnissen, die es selbst
            // angelegt hat oder die unter seinem Vorgabeort liegen. Ein
            // vorhandenes fremdes Verzeichnis (das Benutzerverzeichnis, ein
            // Projekt- oder Gruppenordner) bleibt, wie es ist; zu weite Rechte
            // werden dort nur gemeldet (Befund B8).
            if (!existedBefore)
                FilePermissions.RestrictDirectory(directory, new List<string>());
            else if (PathHelper.IsUnderDefaultMappingRoot(directory))
                FilePermissions.RestrictDirectory(directory, warnings);
            else
                FilePermissions.CheckDirectory(directory, warnings);

            // Unter Windows lassen sich die Rechte nicht setzen. Gesagt wird
            // das einmal beim Anlegen einer Tabelle, und nur ausserhalb des
            // Benutzerprofils, das ohnehin nur dem Anwender offensteht.
            if (!File.Exists(path))
                FilePermissions.WarnIfUnprotected(path, warnings);
        }

        FileStream? lockStream = null;
        if (!readOnly)
            lockStream = AcquireLock(path + ".lock");

        try
        {
            MappingDocument document;
            if (File.Exists(path))
            {
                FilePermissions.CheckFile(path, warnings, restrict: !readOnly);
                document = Read(path);

                if (!string.Equals(document.ProfileName, profileName, StringComparison.Ordinal))
                {
                    warnings.Add(
                        $"Der Mapping-Store gehört zum Profil '{document.ProfileName}', " +
                        $"verarbeitet wird aber '{profileName}'.");
                }

                if (document.Version > MappingDocument.CurrentVersion)
                {
                    throw new MappingConflictException(
                        $"Der Mapping-Store hat Version {document.Version}, dieses Programm kennt " +
                        $"hoechstens Version {MappingDocument.CurrentVersion}.");
                }
            }
            else
            {
                document = new MappingDocument
                {
                    ProfileName = profileName,
                    Salt = Convert.ToBase64String(SeedDeriver.CreateSalt()),
                };
            }

            return new MappingStore(path, document, lockStream) { OpenWarnings = warnings };
        }
        catch
        {
            // Die eigene Sperre verschwindet mit Dispose (DeleteOnClose). Eine
            // Sperrdatei ausdruecklich zu loeschen hiesse unter Linux, auch
            // eine fremde, noch offene zu entfernen -- auch bei readOnly, wo
            // gar keine Sperre genommen wurde (Befund B9).
            lockStream?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Schreibt einen neuen Profilnamen in eine bestehende Tabelle. Salt und
    /// Eintraege bleiben unberuehrt. Ohne diesen Schritt warnt jeder folgende
    /// Lauf "Der Mapping-Store gehoert zum Profil ...".
    ///
    /// Tut nichts, wenn unter <paramref name="path"/> keine Datei liegt --
    /// das ist kein Fehlerfall, sondern der erwartete Zustand bei einem frisch
    /// angelegten Profil ohne eigenen Lauf.
    /// </summary>
    public static void RenameProfile(string path, string newProfileName)
    {
        path = System.IO.Path.GetFullPath(PathHelper.ExpandHome(path));
        if (!File.Exists(path))
            return;

        var lockStream = AcquireLock(path + ".lock");
        try
        {
            var document = Read(path);
            document.ProfileName = newProfileName;
            document.UpdatedUtc = DateTimeOffset.UtcNow;

            var temporary = path + ".tmp";
            using (var stream = FilePermissions.CreatePrivate(temporary))
            {
                JsonSerializer.Serialize(stream, document, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            FilePermissions.RestrictFile(temporary);
            File.Move(temporary, path, overwrite: true);
            FilePermissions.RestrictFile(path);
        }
        finally
        {
            lockStream.Dispose();
            TryDeleteLock(path + ".lock");
        }
    }

    private static MappingDocument Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<MappingDocument>(stream, JsonOptions)
                   ?? throw new MappingConflictException($"Der Mapping-Store ist leer: {path}");
        }
        catch (JsonException ex)
        {
            throw new MappingConflictException(
                $"Der Mapping-Store ist beschädigt und kein gültiges JSON: {path} ({ex.Message})");
        }
    }

    private static FileStream AcquireLock(string lockPath)
    {
        try
        {
            return new FileStream(lockPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new MappingLockedException(lockPath);
        }
    }

    private static void TryDeleteLock(string lockPath)
    {
        try
        {
            if (File.Exists(lockPath))
                File.Delete(lockPath);
        }
        catch (IOException)
        {
            // Die Sperrdatei wird ohnehin beim Schliessen entfernt.
        }
    }

    private void BuildReverseIndex()
    {
        _reverse.Clear();
        foreach (var (namespaceName, entries) in _document.Namespaces)
        {
            var reverse = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (plaintext, pseudonym) in entries)
            {
                if (reverse.ContainsKey(pseudonym))
                {
                    // Ohne die Klartexte selbst: die Meldung landet in
                    // Statuszeilen und im Absturzprotokoll (Befund B11).
                    throw new MappingConflictException(
                        $"Im Namensraum '{namespaceName}' verweist dasselbe Pseudonym auf zwei " +
                        "verschiedene Klartexte. Die Rückabbildung wäre mehrdeutig; der Store muss " +
                        "von Hand bereinigt werden (in der Oberfläche unter Ersetzungstabelle, Suche " +
                        "nach dem Pseudonym).");
                }
                reverse[pseudonym] = plaintext;
            }
            _reverse[namespaceName] = reverse;
        }
    }

    /// <summary>Sucht das Pseudonym zu einem Klartext.</summary>
    public bool TryGetPseudonym(string namespaceName, string plaintext, out string pseudonym)
    {
        pseudonym = "";
        return _document.Namespaces.TryGetValue(namespaceName, out var entries)
               && entries.TryGetValue(plaintext, out pseudonym!);
    }

    /// <summary>Sucht den Klartext zu einem Pseudonym.</summary>
    public bool TryGetPlaintext(string namespaceName, string pseudonym, out string plaintext)
    {
        plaintext = "";
        return _reverse.TryGetValue(namespaceName, out var entries)
               && entries.TryGetValue(pseudonym, out plaintext!);
    }

    /// <summary>Ob der Wert in diesem Namensraum bereits als Pseudonym vergeben ist.</summary>
    public bool IsPseudonymTaken(string namespaceName, string candidate)
        => _reverse.TryGetValue(namespaceName, out var entries) && entries.ContainsKey(candidate);

    /// <summary>Ob der Wert in diesem Namensraum als Klartext vorkommt.</summary>
    public bool IsPlaintextKnown(string namespaceName, string candidate)
        => _document.Namespaces.TryGetValue(namespaceName, out var entries) && entries.ContainsKey(candidate);

    /// <summary>Traegt eine neue Zuordnung ein.</summary>
    public void Add(string namespaceName, string plaintext, string pseudonym)
    {
        if (!_document.Namespaces.TryGetValue(namespaceName, out var entries))
        {
            entries = new Dictionary<string, string>(StringComparer.Ordinal);
            _document.Namespaces[namespaceName] = entries;
        }

        if (!_reverse.TryGetValue(namespaceName, out var reverse))
        {
            reverse = new Dictionary<string, string>(StringComparer.Ordinal);
            _reverse[namespaceName] = reverse;
        }

        entries[plaintext] = pseudonym;
        reverse[pseudonym] = plaintext;
        _dirty = true;
        NewEntries++;
    }

    /// <summary>
    /// Entfernt einen einzelnen Eintrag wieder -- aus der Ersetzungstabelle
    /// selbst und aus dem Rueckwaertsindex. Ein dadurch leer werdender
    /// Namensraum entfaellt ganz, statt als leerer Eintrag stehen zu bleiben.
    ///
    /// Bereits erzeugte Pseudodateien, die dieses Pseudonym enthalten, lassen
    /// sich danach an dieser Stelle nicht mehr zurueckuebersetzen -- ein
    /// neuer Lauf vergibt fuer denselben Klartext voraussichtlich wieder
    /// dasselbe Pseudonym, weil Salt und Zaehlerstart unveraendert bleiben
    /// (siehe <see cref="Pseudonymizer.Pseudonymize"/>).
    /// </summary>
    /// <returns>Ob ueberhaupt ein Eintrag entfernt wurde.</returns>
    public bool Remove(string namespaceName, string plaintext)
    {
        if (!_document.Namespaces.TryGetValue(namespaceName, out var entries)
            || !entries.TryGetValue(plaintext, out var pseudonym))
        {
            return false;
        }

        entries.Remove(plaintext);
        if (entries.Count == 0)
            _document.Namespaces.Remove(namespaceName);

        if (_reverse.TryGetValue(namespaceName, out var reverse))
        {
            reverse.Remove(pseudonym);
            if (reverse.Count == 0)
                _reverse.Remove(namespaceName);
        }

        _dirty = true;
        return true;
    }

    /// <summary>
    /// Entfernt einen ganzen Namensraum mit allen seinen Eintraegen -- der
    /// Knopf "Leeren…" der Ersetzungstabelle.
    /// </summary>
    /// <returns>Die Anzahl der entfernten Eintraege.</returns>
    public int RemoveNamespace(string namespaceName)
    {
        if (!_document.Namespaces.TryGetValue(namespaceName, out var entries))
            return 0;

        var anzahl = entries.Count;

        _document.Namespaces.Remove(namespaceName);
        _reverse.Remove(namespaceName);

        if (anzahl > 0)
            _dirty = true;

        return anzahl;
    }

    /// <summary>Der festgehaltene Datumsversatz eines Namensraums, falls es einen gibt (Befund C3).</summary>
    public bool TryGetDateOffset(string namespaceName, out int days)
    {
        days = 0;
        return _document.DateOffsets is not null && _document.DateOffsets.TryGetValue(namespaceName, out days);
    }

    /// <summary>
    /// Haelt den Datumsversatz eines Namensraums fest. Ein vorhandener Wert
    /// wird nicht ueberschrieben: aeltere Pseudodateien rechnen mit ihm.
    /// </summary>
    public void SetDateOffset(string namespaceName, int days)
    {
        _document.DateOffsets ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (_document.DateOffsets.TryAdd(namespaceName, days))
            _dirty = true;
    }

    /// <summary>Alle Zuordnungen eines Namensraums.</summary>
    public IReadOnlyDictionary<string, string> Entries(string namespaceName)
        => _document.Namespaces.TryGetValue(namespaceName, out var entries)
            ? entries
            : new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyCollection<string> NamespaceNames => _document.Namespaces.Keys;

    /// <summary>Alle Pseudonyme mit ihrem Namensraum, fuer die Rueckabbildung von Freitext.</summary>
    public IEnumerable<(string Namespace, string Pseudonym, string Plaintext)> AllReverseEntries()
    {
        foreach (var (namespaceName, entries) in _reverse)
            foreach (var (pseudonym, plaintext) in entries)
                yield return (namespaceName, pseudonym, plaintext);
    }

    /// <summary>Alle Klartexte, fuer die Nachpruefung durch <c>scan</c>.</summary>
    public IEnumerable<(string Namespace, string Plaintext)> AllPlaintexts()
    {
        foreach (var (namespaceName, entries) in _document.Namespaces)
            foreach (var plaintext in entries.Keys)
                yield return (namespaceName, plaintext);
    }

    /// <summary>
    /// Legt die Tabelle an, falls es sie noch nicht gibt, und schreibt damit
    /// das eben erzeugte Salt fest.
    ///
    /// Der Anlass ist die Vorschau: Pseudonyme leiten sich aus Salt und
    /// Klartext ab, ein Probelauf (<c>RunOptions.DryRun</c>) liefert also genau
    /// dann dieselben Werte wie der spaetere echte Lauf, wenn beide dasselbe
    /// Salt vorfinden. Ohne bestehende Datei entsteht in <see cref="Open"/> ein
    /// fluechtiges Salt, das <see cref="Save"/> mangels Aenderungen nie
    /// schreibt — die Vorschau zeigte dann Werte, die spaeter anders
    /// herauskaemen. Wer eine verbindliche Vorschau braucht, ruft dies einmal
    /// vorher auf.
    ///
    /// Mehrfach aufgerufen aendert es nichts: eine vorhandene Datei bleibt
    /// unangetastet, ihr Salt gilt weiter.
    /// </summary>
    public void EnsureCreated()
    {
        if (File.Exists(Path))
            return;

        _dirty = true;
        Save();
    }

    /// <summary>
    /// Schreibt den Store atomar: erst in eine Nebendatei im selben Verzeichnis,
    /// dann umbenennen. Ein Abbruch darf niemals einen halben Store hinterlassen.
    /// </summary>
    public void Save()
    {
        if (!_dirty)
            return;

        _document.UpdatedUtc = DateTimeOffset.UtcNow;

        var temporary = Path + ".tmp";
        using (var stream = FilePermissions.CreatePrivate(temporary))
        {
            JsonSerializer.Serialize(stream, _document, JsonOptions);
            stream.Flush(flushToDisk: true);
        }

        FilePermissions.RestrictFile(temporary);

        // Die vorige Fassung bleibt als .bak stehen: geht die Tabelle verloren
        // oder wird sie beschaedigt, ist keine Rueckuebersetzung mehr moeglich
        // (Befund C4).
        if (File.Exists(Path))
        {
            File.Copy(Path, Path + ".bak", overwrite: true);
            FilePermissions.RestrictFile(Path + ".bak");
        }

        File.Move(temporary, Path, overwrite: true);
        FilePermissions.RestrictFile(Path);

        _dirty = false;
    }

    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
    }
}
