using Obfuskation.Core.Configuration;

namespace Obfuskation.Core;

/// <summary>Aufloesung von Pfadangaben aus der Konfiguration.</summary>
public static class PathHelper
{
    /// <summary>Ersetzt ein fuehrendes <c>~</c> durch das Benutzerverzeichnis.</summary>
    public static string ExpandHome(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '~')
            return path;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.Length == 1)
            return home;
        if (path[1] == '/' || path[1] == Path.DirectorySeparatorChar)
            return Path.Combine(home, path[2..]);

        // "~user/..." wird nicht unterstuetzt und bleibt unveraendert.
        return path;
    }

    /// <summary>Konfigurationsverzeichnis: $XDG_CONFIG_HOME/obfuskation, sonst ~/.config/obfuskation.</summary>
    public static string ConfigDirectory
    {
        get
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(configHome))
            {
                configHome = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".config");
            }

            return Path.Combine(configHome, "obfuskation");
        }
    }

    /// <summary>Ablageort zentral verwalteter Profile.</summary>
    public static string ProfileDirectory => Path.Combine(ConfigDirectory, "profile");

    /// <summary>Vorgabepfad eines zentral abgelegten Profils.</summary>
    public static string DefaultProfilePath(string profileName)
        => Path.Combine(ProfileDirectory, SanitizeName(profileName) + ".json");

    /// <summary>
    /// Standardablage des Mapping-Stores: ausserhalb des Projekts, damit die
    /// Datei nicht versehentlich mit hochgeladen oder eingecheckt wird.
    /// </summary>
    public static string DefaultMappingStorePath(string profileName)
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome))
            dataHome = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share");

        return Path.Combine(dataHome, "obfuskation", SanitizeName(profileName), "mapping.json");
    }

    /// <summary>
    /// Der tatsaechliche Pfad des Mapping-Stores, wie er sich aus dem Profil
    /// ergibt. Gemeinsame Stelle fuer <see cref="ObfuscationEngine"/> und
    /// <see cref="Configuration.ProfileCatalog"/> — die Regel darf nicht
    /// zweimal dastehen.
    /// </summary>
    public static string ResolveMappingStore(Profile profile)
        => string.IsNullOrWhiteSpace(profile.MappingStore)
            ? DefaultMappingStorePath(profile.ProfileName)
            : ExpandHome(profile.MappingStore);

    /// <summary>Ob ein Verzeichnis unter dem Vorgabeort der Ersetzungstabellen liegt (Befund B8).</summary>
    public static bool IsUnderDefaultMappingRoot(string directory)
    {
        var root = Path.GetFullPath(Path.GetDirectoryName(Path.GetDirectoryName(DefaultMappingStorePath("x"))!)!);
        var full = Path.GetFullPath(directory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.Equals(root, comparison)
               || full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>Entschaerft einen Profilnamen zur Verwendung als Verzeichnisname.</summary>
    public static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "default";

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return cleaned.Trim('.', '_') is { Length: > 0 } result ? result : "default";
    }

    /// <summary>
    /// Ob <paramref name="name"/> ein brauchbarer Profilname ist: nicht leer
    /// und nach <see cref="SanitizeName"/> nicht nur deshalb auf
    /// <c>"default"</c> zurueckgefallen, weil er ausschliesslich aus
    /// Sonderzeichen oder Punkten bestand (Befund B7).
    /// </summary>
    public static bool IsUsableProfileName(string? name)
        => !string.IsNullOrWhiteSpace(name)
           && (SanitizeName(name) != "default" || string.Equals(name.Trim(), "default", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Sucht ab <paramref name="path"/> aufwaerts nach einem <c>.git</c>-Eintrag.
    /// Der Mapping-Store darf nicht in einem Git-Arbeitsverzeichnis liegen.
    /// </summary>
    public static bool IsInsideGitWorkingTree(string path)
    {
        var directory = Directory.Exists(path)
            ? new DirectoryInfo(Path.GetFullPath(path))
            : new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");

        while (directory is not null)
        {
            var git = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return true;
            directory = directory.Parent;
        }
        return false;
    }
}
