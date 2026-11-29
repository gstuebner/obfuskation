using System.Diagnostics;

namespace Obfuskation.Cli.Tests;

/// <summary>
/// Regressionstests zu den CLI-Befunden B4 und B7
/// aus _dev/features+bugs/befunde-codepruefung-1.14.0.md.
/// </summary>
public sealed class Codepruefung1140CliTests : IDisposable
{
    private readonly string _verzeichnis;

    public Codepruefung1140CliTests()
    {
        _verzeichnis = Path.Combine(Path.GetTempPath(), "obfuskation-cli1140-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_verzeichnis);
    }

    [Fact]
    public void B4_Init_mit_Tilde_Pfad_loest_Heimatverzeichnis_auf()
    {
        var fakeHome = Path.Combine(_verzeichnis, "home");
        var workDir = Path.Combine(_verzeichnis, "work");
        Directory.CreateDirectory(fakeHome);
        Directory.CreateDirectory(workDir);

        var (exitCode, _, stderr) = RunCli(workDir, fakeHome, "init", "-c", "~/meinprofil.json");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.True(File.Exists(Path.Combine(fakeHome, "meinprofil.json")), stderr);
        Assert.False(Directory.Exists(Path.Combine(workDir, "~")));
    }

    [Fact]
    public void B7_Init_lehnt_unbrauchbare_Profilnamen_ab()
    {
        var workDir = Path.Combine(_verzeichnis, "work2");
        Directory.CreateDirectory(workDir);

        var (exitCode, _, stderr) = RunCli(workDir, _verzeichnis, "init", "--profile", "...");

        Assert.Equal(ExitCodes.ConfigurationError, exitCode);
        Assert.Contains("brauchbaren", stderr);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(
        string workingDirectory, string homeDirectory, params string[] args)
    {
        var cliAssembly = typeof(CommandContext).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(cliAssembly);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        psi.Environment["HOME"] = homeDirectory;
        psi.Environment["USERPROFILE"] = homeDirectory;

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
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
