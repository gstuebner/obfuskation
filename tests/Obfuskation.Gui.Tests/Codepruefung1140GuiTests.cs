using System.Text;
using Obfuskation.Core;
using Obfuskation.Core.Configuration;
using Obfuskation.Core.Mapping;
using Obfuskation.Gui.Services;
using Obfuskation.Gui.ViewModels;

namespace Obfuskation.Gui.Tests;

/// <summary>
/// Regressionstests zu den GUI-Befunden A2, A3, A4, A5, B2, B5, B7 und C1
/// aus _dev/features+bugs/befunde-codepruefung-1.14.0.md.
/// </summary>
public sealed class Codepruefung1140GuiTests : IDisposable
{
    private readonly string _verzeichnis;

    public Codepruefung1140GuiTests()
    {
        _verzeichnis = Path.Combine(Path.GetTempPath(), "obfuskation-gui1140-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_verzeichnis);
    }

    private ProfileSession ErzeugeSitzung(ExtensionLibrary? extensions = null, Action<Profile>? anpassen = null)
    {
        var profil = new Profile
        {
            ProfileName = "test1140",
            MappingStore = Path.Combine(_verzeichnis, "mapping.json"),
            TextRules = ProfileScaffolder.DefaultTextRules(),
        };
        anpassen?.Invoke(profil);

        var pfad = Path.Combine(_verzeichnis, ProfileStore.DefaultFileName);
        ProfileStore.Save(profil, pfad);
        return ProfileSession.Load(pfad, extensions ?? ExtensionLibrary.Empty);
    }

    // ------------------------------------------------------------------ A2

    [Fact]
    public void A2_Abgewaehlter_Fund_bleibt_nach_RunReal_abgewaehlt_und_fehlt_in_mapping_json()
    {
        var sitzung = ErzeugeSitzung();
        var modell = new TextViewModel(sitzung, debounceDelay: TimeSpan.Zero);

        const string email = "max.mustermann@beispiel.de";
        const string iban = "DE02120300000000202051";
        modell.InputText = $"Kontakt: {email}, IBAN {iban}.";
        modell.RefreshPreview();

        var emailFund = modell.Matches.Single(m => m.RuleName == "email");
        var ibanFund = modell.Matches.Single(m => m.RuleName == "iban");
        emailFund.IsIncluded = false;

        var kopiert = modell.RunReal();

        Assert.False(emailFund.IsIncluded);
        Assert.True(ibanFund.IsIncluded);
        Assert.Contains(email, kopiert, StringComparison.Ordinal);
        Assert.DoesNotContain(iban, kopiert, StringComparison.Ordinal);
        Assert.Contains(ibanFund.Replacement, kopiert, StringComparison.Ordinal);

        using var store = MappingStore.Open(sitzung.Profile.MappingStore!, sitzung.Profile.ProfileName,
            readOnly: true, allowInsideGitWorkingTree: true);
        Assert.False(store.IsPlaintextKnown("email", email));
        Assert.True(store.IsPlaintextKnown("iban", iban));
    }

    // ------------------------------------------------------------------ A3

    [Fact]
    public async Task A3_OpenCurrentFileInTextView_dekodiert_Windows1252_verlustfrei()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var profilPfad = Path.Combine(_verzeichnis, ProfileStore.DefaultFileName);
        ProfileStore.Save(new Profile
        {
            ProfileName = "win",
            MappingStore = Path.Combine(_verzeichnis, "mapping.json"),
            TextRules = ProfileScaffolder.DefaultTextRules(),
        }, profilPfad);

        var textPfad = Path.Combine(_verzeichnis, "brief.txt");
        const string inhalt = "Sehr geehrter Herr Müller-Groß, Betrag: 50 €.";
        File.WriteAllBytes(textPfad, Encoding.GetEncoding(1252).GetBytes(inhalt));

        var main = new MainViewModel(new GuiSettings(),
            () => throw new InvalidOperationException("Kein Dialog erwartet."));
        await main.InitializeAsync(profilPfad, textPfad);

        main.OpenInTextViewCommand.Execute(null);

        Assert.NotNull(main.Text);
        Assert.Equal(inhalt, main.Text!.InputText);
        Assert.DoesNotContain("\uFFFD", main.Text.InputText, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ A4

    [Fact]
    public void A4_Optionen_am_Erweiterungsgenerator_klonen_Basistyp_und_kaperung_wird_vermieden()
    {
        var ext = new ExtensionLibrary
        {
            Generators =
            {
                ["inventarNr"] = new GeneratorSettings { Type = "pattern", Pattern = "INV999999" },
            },
        };
        var sitzung = ErzeugeSitzung(ext, p =>
        {
            p.Fields.Add(new FieldRule
            {
                Match = "Anlage",
                MatchType = FieldMatchType.Exact,
                Action = FieldAction.Pseudonymize,
                Generator = "inventarNr",
            });
            p.Fields.Add(new FieldRule
            {
                Match = "email",
                MatchType = FieldMatchType.Exact,
                Action = FieldAction.Pseudonymize,
                Generator = "token",
            });
        });

        var main = new MainViewModel(new GuiSettings(),
            () => throw new InvalidOperationException("Kein Dialog erwartet."));
        var csv = Path.Combine(_verzeichnis, "daten.csv");
        File.WriteAllText(csv, "Anlage;email\nINV123456;a@b.de\n", new UTF8Encoding(false));

        // Synchron ueber Session/FieldRuleViewModel-Analyse pruefen:
        Assert.True(sitzung.TryGetEngine(out var engine, out _));
        var analyse = engine!.Analyze(File.ReadAllBytes(csv), csv);

        var anlageVm = new FieldRuleViewModel(
            sitzung.Profile, ext, analyse.Fields.Single(f => f.FieldName == "Anlage"), ["INV123456"], () => { });
        Assert.Equal("INV999999", anlageVm.Pattern);
        anlageVm.Pattern = "INV-9999";

        Assert.NotNull(anlageVm.Generator);
        Assert.NotEqual("inventarNr", anlageVm.Generator);
        var geklont = sitzung.Profile.Generators[anlageVm.Generator!];
        Assert.Equal("pattern", geklont.Type);
        Assert.Equal("INV-9999", geklont.Pattern);

        // Spaltenname "email" darf den eingebauten Generator "email" nicht kapern.
        var emailVm = new FieldRuleViewModel(
            sitzung.Profile, ext, analyse.Fields.Single(f => f.FieldName == "email"), ["a@b.de"], () => { });
        emailVm.Prefix = "Mail~";

        Assert.NotEqual("email", emailVm.Generator);
        Assert.False(sitzung.Profile.Generators.ContainsKey("email"));
        Assert.Equal("token", sitzung.Profile.Generators[emailVm.Generator!].Type);

        // Profil bleibt nach beiden Aenderungen gueltig.
        var fehler = ProfileValidator.Validate(sitzung.Profile, ext)
            .Where(i => i.Severity == ValidationSeverity.Error)
            .ToList();
        Assert.Empty(fehler);
    }

    // ------------------------------------------------------------------ A5

    [Fact]
    public void A5_Vorherrschende_RegexRegel_wird_durch_neue_ExactRegel_vorn_uebersteuert()
    {
        var sitzung = ErzeugeSitzung(anpassen: p =>
        {
            p.Fields.Add(new FieldRule { Match = "^Kunde.*", MatchType = FieldMatchType.Regex, Action = FieldAction.Pseudonymize, Generator = "personName" });
            p.Fields.Add(new FieldRule { Match = "KundenTyp", MatchType = FieldMatchType.Exact, Action = FieldAction.Error });
        });

        Assert.True(sitzung.TryGetEngine(out var engine, out _));
        var analyse = engine!.Analyze(Encoding.UTF8.GetBytes("KundenTyp\nStamm\n"), "k.csv");
        var analysis = analyse.Fields.Single(f => f.FieldName == "KundenTyp");

        var vm = new FieldRuleViewModel(sitzung.Profile, ExtensionLibrary.Empty, analysis, ["Stamm"], () => { });
        vm.Action = FieldAction.Redact;

        Assert.Equal(FieldMatchType.Exact, sitzung.Profile.Fields[0].MatchType);
        Assert.Equal("KundenTyp", sitzung.Profile.Fields[0].Match);
        Assert.Equal(FieldAction.Redact, sitzung.Profile.Fields[0].Action);
        Assert.DoesNotContain(sitzung.Profile.Fields.Skip(1),
            r => r.MatchType == FieldMatchType.Exact && r.Match == "KundenTyp");
    }

    // ------------------------------------------------------------------ B2

    [Fact]
    public void B2_MaxDaysChangeWarning_nennt_festgehaltenen_Versatz_in_Ersetzungstabelle()
    {
        var profil = new Profile();
        profil.Generators["datumKurz"] = new GeneratorSettings { Type = "dateShift", MaxDays = 30 };

        var modell = new GeneratorEditorViewModel(
            profil, ExtensionLibrary.Empty,
            canEditGlobal: true, globalLockReason: null,
            initialScope: RuleScope.Project, existingName: "datumKurz");

        modell.MaxDays = 60;
        Assert.True(modell.HasMaxDaysChangeWarning);
        Assert.Contains("Bisher 30 Tage", modell.MaxDaysChangeWarning);
        Assert.Contains("festgehaltene Versatz", modell.MaxDaysChangeWarning);
    }

    // ------------------------------------------------------------------ B5

    [Fact]
    public async Task B5_Neuer_Generator_aktualisiert_Auswahl_unter_SpaltenVorschlaegen()
    {
        var session = ErzeugeSitzung();
        var ext = new ExtensionLibrary
        {
            FieldRules = { new FieldNameRule { Pattern = ".*inv.*", Generator = "token" } },
        };
        var extPath = Path.Combine(_verzeichnis, ExtensionLibrary.FileName);
        var state = new ExtensionWriteState(extPath, CanWrite: true, Reason: null);
        var resolution = new ExtensionResolution(null, null, []);

        var settings = new SettingsViewModel(
            session, ext, state, null, resolution, SettingsTab.Generators);
        settings.ShowGeneratorEditor = editor =>
        {
            editor.Name = "inventarNeu";
            editor.IsGlobalScope = true;
            editor.Prefix = "INV~";
            editor.ApplyCommand.Execute(null);
            return Task.FromResult(editor.Confirmed);
        };

        settings.NewGeneratorCommand.Execute(null);
        await Task.Yield();

        Assert.Contains(settings.FieldRules[0].Generators, g => g.Name == "inventarNeu");
    }

    // ------------------------------------------------------------------ B7

    [Fact]
    public void B7_NewProfileViewModel_sperrt_unbrauchbare_Namen()
    {
        var vm = new NewProfileViewModel("...", "a.csv");
        Assert.True(vm.HasInvalidName);
        Assert.False(vm.OkCommand.CanExecute(null));

        vm.Name = "___";
        Assert.True(vm.HasInvalidName);
        Assert.False(vm.OkCommand.CanExecute(null));

        vm.Name = "Kunden";
        Assert.False(vm.HasInvalidName);
        Assert.True(vm.OkCommand.CanExecute(null));
    }

    // ------------------------------------------------------------------ C1

    [Fact]
    public async Task C1_EmptyHint_im_Freitextmodus_verweist_auf_Regeln_bearbeiten()
    {
        var profilPfad = Path.Combine(_verzeichnis, ProfileStore.DefaultFileName);
        ProfileStore.Save(new Profile
        {
            ProfileName = "txt",
            MappingStore = Path.Combine(_verzeichnis, "mapping.json"),
        }, profilPfad);
        var txtPfad = Path.Combine(_verzeichnis, "notiz.txt");
        File.WriteAllText(txtPfad, "Hallo Welt");

        var main = new MainViewModel(new GuiSettings(),
            () => throw new InvalidOperationException("Kein Dialog erwartet."));
        await main.InitializeAsync(profilPfad, txtPfad);

        Assert.Contains("Regeln bearbeiten", main.EmptyHint);
        Assert.DoesNotContain("Immer ersetzen", main.EmptyHint);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_verzeichnis))
                Directory.Delete(_verzeichnis, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
