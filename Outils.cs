using System.IO;
using System.IO.Compression;
using System.Reflection;

namespace CleanEverything;

/// <summary>
/// Où trouver ffmpeg, Ghostscript et ExifTool. Dans l'ordre : le dossier de cette application dans le profil, ceux déjà posés
/// sur le poste (Download Everything pour ffmpeg, l'installation de Ghostscript), puis le PATH.
/// S'il en manque un, ceux que l'exécutable transporte sont déposés dans le profil, une fois pour toutes.
/// </summary>
internal static class Outils
{
    private const string NomAssemblage = "CleanEverything.Charge";

    private static string Profil => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string Dossier { get; } = Path.Combine(Profil, "Clean Everything");

    // Écrit en dernier : sa présence dit que le dépôt est allé au bout.
    private static string Temoin => Path.Combine(Dossier, "outils-complets-2.txt");

    public static string? TrouverFfmpeg() =>
        Ici("ffmpeg.exe") ?? Existant(Path.Combine(Profil, "Download Everything", "ffmpeg.exe")) ?? DansLePath("ffmpeg.exe");

    public static string? TrouverGhostscript()
    {
        if (Ici("gswin64c.exe") is { } ici) return ici;
        var programmes = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        try
        {
            var installe = Directory.Exists(Path.Combine(programmes, "gs"))
                ? Directory.GetFiles(Path.Combine(programmes, "gs"), "gswin64c.exe", SearchOption.AllDirectories)
                    .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
                : null;
            if (installe is not null) return installe;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return DansLePath("gswin64c.exe");
    }

    /// <summary>ExifTool n'a pas d'installation standard : celui que l'exécutable a déposé dans le profil, ou celui du PATH.</summary>
    public static string? TrouverExiftool() => Ici("exiftool.exe") ?? DansLePath("exiftool.exe");

    private static string? Ici(string nom)
    {
        var chemin = Path.Combine(Dossier, nom);
        return File.Exists(Temoin) && File.Exists(chemin) ? chemin : null;
    }

    private static string? Existant(string chemin) => File.Exists(chemin) ? chemin : null;

    private static string? DansLePath(string nom)
    {
        foreach (var dossier in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidat = Path.Combine(dossier.Trim('"'), nom);
                if (File.Exists(candidat)) return candidat;
            }
            catch (ArgumentException)
            {
                // Une entrée du PATH mal écrite ne doit pas empêcher de lire les suivantes.
            }
        }
        return null;
    }

    /// <summary>Dépose dans le profil les outils embarqués. Rend faux si l'exécutable n'en transporte pas.</summary>
    public static bool Deployer()
    {
        Assembly charge;
        try
        {
            charge = Assembly.Load(new AssemblyName(NomAssemblage));
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return false;
        }

        // Les bibliothèques d'abord, les programmes ensuite : un programme n'apparaît qu'une fois ce dont il dépend en place.
        var noms = charge.GetManifestResourceNames()
            .OrderBy(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (noms.Length == 0) return false;

        try
        {
            Directory.CreateDirectory(Dossier);
            foreach (var nom in noms)
            {
                if (nom.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    // ExifTool : un exe et son dossier exiftool_files, déballés tels quels dans le profil.
                    using var zip = new System.IO.Compression.ZipArchive(charge.GetManifestResourceStream(nom)!);
                    zip.ExtractToDirectory(Dossier, overwriteFiles: true);
                    continue;
                }
                var cible = Path.Combine(Dossier, Path.GetFileName(nom));
                if (File.Exists(cible)) continue;
                var provisoire = cible + ".partiel";
                using (var source = charge.GetManifestResourceStream(nom)!)
                using (var sortie = new FileStream(provisoire, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    source.CopyTo(sortie);
                File.Move(provisoire, cible, overwrite: true);
            }
            File.WriteAllText(Temoin, $"Outils déposés le {DateTime.Now:dd/MM/yyyy} par Clean Everything.");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
