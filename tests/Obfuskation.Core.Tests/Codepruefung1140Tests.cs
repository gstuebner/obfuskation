using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Obfuskation.Core.Configuration;
using Obfuskation.Core.Detection;
using Obfuskation.Core.Formats;
using Obfuskation.Core.Generation;
using Obfuskation.Core.Mapping;
using Obfuskation.Core.Reporting;

namespace Obfuskation.Core.Tests;

/// <summary>
/// Regressionstests zu den Core-Befunden A1, A6, A7, A8, B1, B3, B7 und B8
/// aus _dev/features+bugs/befunde-codepruefung-1.14.0.md.
/// </summary>
public sealed class Codepruefung1140Tests
{
    // ------------------------------------------------------------------ A1

    [Fact]
    public void A1_Json_Objekt_mit_redact_schwaerzt_Objekt_statt_Klartext_durchzulassen()
    {
        using var p = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Passthrough)
            .WithField("person", FieldAction.Redact);
        var input = "{\"person\":{\"vorname\":\"Max\",\"nachname\":\"Mustermann\"},\"betrag\":42}";

        var obf = p.CreateEngine().Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions());
        var text = TestProfile.FromUtf8(obf.Content);

        Assert.Equal("{\"person\":\"***\",\"betrag\":42}", text);
        Assert.DoesNotContain("Max", text);
        Assert.DoesNotContain("Mustermann", text);

        var back = p.CreateEngine().Deobfuscate(obf.Content, "a.json", new RunOptions());
        Assert.Contains(back.Report.Findings, f => f.Kind == "nichtWiederherstellbar");
    }

    [Fact]
    public void A1_Json_Array_von_Werten_schwaerzt_je_nach_Regelart_als_Ganzes_oder_elementweise()
    {
        using var pPath = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Error);
        pPath.Profile.Fields.Add(new FieldRule
        {
            Match = "$.tags",
            MatchType = FieldMatchType.JsonPath,
            Action = FieldAction.Redact,
        });
        var input = "{\"tags\":[\"geheim\",\"intern\"]}";
        var outPath = TestProfile.FromUtf8(
            pPath.CreateEngine().Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions()).Content);
        Assert.Equal("{\"tags\":\"***\"}", outPath);

        using var pExact = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Error)
            .WithField("tags", FieldAction.Redact);
        var outExact = TestProfile.FromUtf8(
            pExact.CreateEngine().Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions()).Content);
        Assert.Equal("{\"tags\":[\"***\",\"***\"]}", outExact);
    }

    [Fact]
    public void A1_Json_Objekt_mit_pseudonymize_oder_scanText_wirft_ConfigurationException()
    {
        using var pPseudo = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Passthrough)
            .WithField("person", FieldAction.Pseudonymize, "token");
        var input = "{\"person\":{\"vorname\":\"Max\"}}";

        var ex = Assert.Throws<ConfigurationException>(
            () => pPseudo.CreateEngine().Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions()));
        Assert.Contains("person", ex.Message);

        using var pDefault = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Pseudonymize);
        var outDefault = TestProfile.FromUtf8(
            pDefault.CreateEngine().Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions()).Content);
        Assert.DoesNotContain("Max", outDefault);
    }

    // ------------------------------------------------------------------ A6

    [Fact]
    public void A6_Scan_meldet_MusterTreffer_trotz_Echtwert_aus_Tabelle_in_derselben_Zeile()
    {
        using var p = new TestProfile()
            .WithField("name", FieldAction.Pseudonymize, "firstName")
            .WithField("notiz", FieldAction.ScanText);
        var engine = p.CreateEngine();

        var obf1 = engine.Obfuscate(TestProfile.Utf8("name;notiz\nHans;ok\n"), "a.csv", new RunOptions());
        var pseudoHans = TestProfile.FromUtf8(obf1.Content).Split('\n')[1].Split(';')[0];

        // Jetzt tritt das vergebene Pseudonym auch als eigener Klartext in den Daten auf.
        engine.Obfuscate(TestProfile.Utf8($"name;notiz\n{pseudoHans};ok\n"), "a.csv", new RunOptions());

        var probe = $"name;notiz\n{pseudoHans};Kunde {pseudoHans} zahlt per DE89370400440532013000\n";
        var scan = engine.Scan(TestProfile.Utf8(probe), "a.csv", new RunOptions());

        Assert.Contains(scan.Report.Findings, f => f.Kind == "echtwertAusTabelle");
        Assert.Contains(scan.Report.Findings, f => f.Kind == "musterTreffer" && f.Rule == "iban");
    }

    [Fact]
    public void A6_Scan_vermeidet_Doppelmeldung_an_derselben_Stelle_und_Fehlalarm_bei_Randleerraum()
    {
        using var p = new TestProfile()
            .WithField("mail", FieldAction.Pseudonymize, "email")
            .WithField("notiz", FieldAction.Passthrough);
        var engine = p.CreateEngine();
        engine.Obfuscate(TestProfile.Utf8("mail;notiz\nmax@firma.de;ok\n"), "a.csv", new RunOptions());

        var doppelProbe = engine.Scan(TestProfile.Utf8("mail;notiz\n-\nmax@firma.de;ok\n".Replace("-\n", "")),
            "a.csv", new RunOptions());
        Assert.Single(doppelProbe.Report.Findings);
        Assert.Equal("echtwertAusTabelle", doppelProbe.Report.Findings[0].Kind);

        using var pSpace = new TestProfile().WithField("name", FieldAction.Pseudonymize, "firstName");
        var engSpace = pSpace.CreateEngine();
        var r1 = engSpace.Obfuscate(TestProfile.Utf8("name\n\" Hans \"\n"), "a.csv", new RunOptions());
        var pseudoHans = TestProfile.FromUtf8(r1.Content).Split('\n')[1].Trim().Trim('"');
        engSpace.Obfuscate(TestProfile.Utf8($"name\n{pseudoHans}\n"), "a.csv", new RunOptions());

        var ownOutput = TestProfile.Utf8($"name\n\" {pseudoHans} \"\n");
        var scanSpace = engSpace.Scan(ownOutput, "a.csv", new RunOptions());
        Assert.Empty(scanSpace.Report.Findings);
    }

    // ------------------------------------------------------------------ A7

    [Fact]
    public void A7_Konkrete_JsonPath_Indizes_greifen_in_Strict_Analyze_und_Datumsformat()
    {
        using var p = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Error);
        p.Profile.Fields.Add(new FieldRule { Match = "$.kunden", MatchType = FieldMatchType.JsonPath, Action = FieldAction.Passthrough });
        p.Profile.Fields.Add(new FieldRule { Match = "$.kunden[0].datum", MatchType = FieldMatchType.JsonPath, Action = FieldAction.Pseudonymize, Generator = "dateShift" });
        p.Profile.Fields.Add(new FieldRule { Match = "$.kunden[1].datum", MatchType = FieldMatchType.JsonPath, Action = FieldAction.Passthrough });

        var input = "{\"kunden\":[{\"datum\":\"5.3.2024\"},{\"datum\":\"15.03.2024\"}]}";
        var engine = p.CreateEngine();

        var analyse = engine.Analyze(TestProfile.Utf8(input), "a.json", new RunOptions { Strict = true });
        Assert.Empty(analyse.Undecided);

        var obf = engine.Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions { Strict = true });
        var back = engine.Deobfuscate(obf.Content, "a.json", new RunOptions());
        Assert.Equal(input, TestProfile.FromUtf8(back.Content));
    }

    [Fact]
    public void A7_Konkreter_JsonPath_Error_bricht_schon_vor_dem_Lauf_und_in_Analyze_ab()
    {
        using var p = new TestProfile(pr => pr.Defaults.UnknownField = FieldAction.Passthrough);
        p.Profile.Fields.Add(new FieldRule { Match = "$.kunden[0].name", MatchType = FieldMatchType.JsonPath, Action = FieldAction.Error });
        p.Profile.Fields.Add(new FieldRule { Match = "name", Action = FieldAction.Passthrough });

        var input = "{\"kunden\":[{\"name\":\"Anna\"},{\"name\":\"Bert\"}]}";
        var engine = p.CreateEngine();

        var analyse = engine.Analyze(TestProfile.Utf8(input), "a.json");
        Assert.Contains(analyse.Undecided, f => f.FieldName == "name");
        Assert.Throws<UnhandledFieldException>(
            () => engine.Obfuscate(TestProfile.Utf8(input), "a.json", new RunOptions()));
    }

    // ------------------------------------------------------------------ A8

    [Fact]
    public void A8_Zwei_DateShift_Namensraeume_erhalten_unterschiedliche_Versaetze()
    {
        using var p = new TestProfile(pr =>
        {
            pr.Generators["shiftA"] = new GeneratorSettings { Type = "dateShift", MaxDays = 400 };
            pr.Generators["shiftB"] = new GeneratorSettings { Type = "dateShift", MaxDays = 400 };
        })
            .WithField("d0", FieldAction.Pseudonymize, "dateShift")
            .WithField("d1", FieldAction.Pseudonymize, "shiftA")
            .WithField("d2", FieldAction.Pseudonymize, "shiftB");

        var engine = p.CreateEngine();
        var input = "d0;d1;d2\n2024-05-10;2024-05-10;2024-05-10\n";
        var obf = engine.Obfuscate(TestProfile.Utf8(input), "a.csv", new RunOptions());
        var row = TestProfile.FromUtf8(obf.Content).Split('\n')[1].Split(';');

        Assert.NotEqual(row[1], row[2]);

        // Der eingebaute Standardname "dateShift" behaelt die bekannte Ableitung.
        var salt = Convert.FromBase64String(JsonNode.Parse(File.ReadAllText(p.Profile.MappingStore!))!["salt"]!.GetValue<string>());
        var direct = new DateShiftGenerator();
        direct.Configure(new GeneratorSettings { MaxDays = 400 });
        direct.SetOffsetFrom(new SeedDeriver(salt));
        Assert.Equal(direct.Generate(new byte[32], "2024-05-10"), row[0]);

        var back = engine.Deobfuscate(obf.Content, "a.csv", new RunOptions());
        Assert.Equal(input, TestProfile.FromUtf8(back.Content));
    }

    [Fact]
    public void A8_DateOffsets_GrossKleinschreibung_und_DateRange_Expanded_Spaltenformat()
    {
        using var p = new TestProfile(pr =>
        {
            pr.Generators["ShiftA"] = new GeneratorSettings { Type = "dateShift", MaxDays = 30 };
        }).WithField("d", FieldAction.Pseudonymize, "ShiftA");

        var input = "d\n15.06.2020\n";
        var obf = p.CreateEngine().Obfuscate(TestProfile.Utf8(input), "a.csv", new RunOptions());

        // Schluessel in mapping.json abweichend schreiben (kleingeschrieben): muss weiter gefunden werden.
        var json = JsonNode.Parse(File.ReadAllText(p.Profile.MappingStore!))!;
        var offset = json["dateOffsets"]!["ShiftA"]!.GetValue<int>();
        json["dateOffsets"] = new JsonObject { ["shifta"] = offset };
        File.WriteAllText(p.Profile.MappingStore!, json.ToJsonString());

        var back = p.CreateEngine().Deobfuscate(obf.Content, "a.csv", new RunOptions());
        Assert.Equal(input, TestProfile.FromUtf8(back.Content));

        // DateRange.GenerateExpanded behaelt spaltenweites d.M.yyyy-Format.
        var range = new DateRangeGenerator();
        range.Configure(new GeneratorSettings());
        var expanded = range.GenerateExpanded(new byte[32], "5.3.2024", 0, "d.M.yyyy")!;
        Assert.True(DateValues.TryParseExact(expanded, "d.M.yyyy", out var parsed));
        Assert.Equal(expanded, DateValues.Format(parsed, "d.M.yyyy"));
    }

    // ------------------------------------------------------------------ B1

    [Fact]
    public void B1_Json_mit_Utf8Bom_und_Windows1252_wird_inspiziert_und_bemustert()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var bomBytes = Encoding.UTF8.GetPreamble()
            .Concat(new UTF8Encoding(false).GetBytes("{\"vorname\":\"Max\",\"ort\":\"Köln\"}"))
            .ToArray();

        var inspectedBom = FieldInspector.Inspect(bomBytes, "a.json");
        Assert.Equal(["vorname", "ort"], inspectedBom.FieldNames);
        var samplesBom = FieldSampler.Sample(bomBytes, "a.json");
        Assert.Equal(["Max"], samplesBom["vorname"]);
        Assert.Equal(["Köln"], samplesBom["ort"]);

        var win1252 = Encoding.GetEncoding(1252).GetBytes("{\"ort\":\"Köln\"}");
        var inspectedWin = FieldInspector.Inspect(win1252, "a.json");
        Assert.Equal(["ort"], inspectedWin.FieldNames);
        Assert.Equal("windows-1252", inspectedWin.Encoding);
        var samplesWin = FieldSampler.Sample(win1252, "a.json");
        Assert.Equal(["Köln"], samplesWin["ort"]);
    }

    // ------------------------------------------------------------------ B3

    [Fact]
    public void B3_Csv_ohne_Kopfzeile_mit_fuehrender_Leerzeile_prueft_alle_Spalten()
    {
        using var p = new TestProfile(pr =>
        {
            pr.Input.HasHeaderRecord = false;
            pr.Input.CsvDelimiter = ";";
        })
            .WithField("1", FieldAction.Passthrough)
            .WithField("2", FieldAction.Pseudonymize, "dateShift");

        var csv = "\n\nalpha;5.3.2024\nbeta;15.03.2024\n";
        var obf = p.CreateEngine().Obfuscate(TestProfile.Utf8(csv), "a.csv", new RunOptions { Strict = true });
        var back = p.CreateEngine().Deobfuscate(obf.Content, "a.csv", new RunOptions());
        Assert.Equal(csv, TestProfile.FromUtf8(back.Content));
    }

    // ------------------------------------------------------------------ B7

    [Fact]
    public void B7_Unbrauchbare_Profilnamen_werden_beim_Erzeugen_abgelehnt()
    {
        Assert.Throws<ConfigurationException>(() => ProfileScaffolder.Create("...", sampleFilePath: null));
        Assert.Throws<ConfigurationException>(() => ProfileScaffolder.Create("___", sampleFilePath: null));
    }

    // ------------------------------------------------------------------ B8

    [Fact]
    public void B8_Erweiterungs_Tippfehler_doppelte_Tabellen_und_Strict_EmptyValues()
    {
        using var p = new TestProfile().WithField("a", FieldAction.Passthrough);
        var extPath = Path.Combine(p.Directory, "obfuskation.json");
        File.WriteAllText(extPath, """
            {
              "version": 1,
              "textRuels": [],
              "fieldRuels": [],
              "generators": {
                "iban": { "contry": "AT" }
              }
            }
            """);

        var ext = ExtensionLibrary.Load(extPath);
        Assert.Contains(ext.UnknownProperties, u => u.Path == "textRuels");
        Assert.Contains(ext.UnknownProperties, u => u.Path == "fieldRuels");
        Assert.Contains(ext.UnknownProperties, u => u.Path == "generators.iban.contry");

        var issues = ProfileValidator.Validate(p.Profile, ext);
        Assert.Contains(issues, i => i.Severity == ValidationSeverity.Warning && i.Path == "extensions.textRuels");

        var report = p.CreateEngine(ext).Obfuscate(TestProfile.Utf8("a\n1\n"), "a.csv", new RunOptions()).Report;
        Assert.Contains(report.Warnings, w => w.Code == "unbekannteEigenschaft" && w.Message.Contains("extensions.textRuels"));

        // Doppelte Tabellennamen (Gross-/Kleinschreibung) beim JSON-Laden pruefen.
        var dupPath = Path.Combine(p.Directory, "dup-profil.json");
        File.WriteAllText(dupPath, """
            {
              "profileName": "dup",
              "generators": {
                "kfz": {
                  "type": "expression",
                  "expression": "{kreis}-[A-Z]{2}",
                  "tables": { "kreis": ["B"], "Kreis": ["HH"] }
                }
              }
            }
            """);
        var dupProfil = ProfileStore.Load(dupPath);
        var dupIssues = ProfileValidator.Validate(dupProfil, ExtensionLibrary.Empty);
        Assert.Contains(dupIssues, i => i.Severity == ValidationSeverity.Error && i.Path.Contains("tables"));

        // CloneWithStrictDefaults behaelt EmptyValues (verifizierbar ueber Obfuscate mit Strict + EmptyValues).
        p.Profile.Defaults.EmptyValues = ["N/A"];
        p.Profile.Fields[0] = new FieldRule { Match = "a", Action = FieldAction.Pseudonymize, Generator = "token" };
        var strictRes = p.CreateEngine().Obfuscate(TestProfile.Utf8("a\nN/A\n"), "a.csv", new RunOptions { Strict = true });
        Assert.Equal("a\nN/A\n", TestProfile.FromUtf8(strictRes.Content));
    }
}
