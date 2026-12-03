using System.IO;
using System.Runtime.InteropServices;

namespace CleanEverything;

/// <summary>
/// La corbeille de Windows, en une seule opération pour tout un lot (bien plus rapide que fichier par fichier).
/// Si un fichier est trop gros pour la corbeille, Windows prévient avant de l'effacer pour de bon, au lieu de le faire
/// en silence comme le ferait Microsoft.VisualBasic avec ses options par défaut.
/// </summary>
public static class Corbeille
{
    /// <summary>Met ces fichiers à la corbeille. Rend ceux qui sont encore là ensuite (refus, fichier ouvert ailleurs…).</summary>
    public static List<string> Jeter(IReadOnlyList<string> chemins, IntPtr fenetre = default)
    {
        var existants = chemins.Where(File.Exists).Select(Path.GetFullPath).ToList();
        if (existants.Count == 0) return [];
        var operation = new Operation
        {
            Fenetre = fenetre,
            Fonction = SupprimerFichiers,
            // Liste terminée par deux caractères nuls, un entre chaque chemin.
            De = string.Join('\0', existants) + "\0\0",
            Options = Annulable | SansConfirmation | Silencieux | AvertirSiDefinitif,
        };
        _ = SHFileOperation(ref operation);
        return existants.Where(File.Exists).ToList();
    }

    /// <summary>Un seul fichier ; lève une IOException s'il n'a pas pu partir.</summary>
    public static void Jeter(string chemin, IntPtr fenetre = default)
    {
        if (Jeter([chemin], fenetre).Count > 0)
            throw new IOException($"« {Path.GetFileName(chemin)} » n'a pas pu aller à la corbeille (ouvert dans un autre programme ?).");
    }

    // ------------------------------------------------------------------ place dans la corbeille

    /// <summary>
    /// La corbeille d'un disque : ce qu'elle contient déjà, ce qu'elle peut garder au plus (réglage de Windows, -1 si
    /// inconnu), et si elle est réglée pour effacer directement.
    /// </summary>
    public sealed record EtatCorbeille(string Disque, long Occupe, long Maximum, bool Definitif);

    /// <summary>Lit l'état de la corbeille du disque « C:\ » (ou de tout autre lecteur). Null si Windows ne répond pas.</summary>
    public static EtatCorbeille? Etat(string disque)
    {
        var racine = Path.GetPathRoot(Path.GetFullPath(disque));
        if (string.IsNullOrEmpty(racine)) return null;
        var info = new InfoCorbeille { Taille = (uint)Marshal.SizeOf<InfoCorbeille>() };
        if (SHQueryRecycleBin(racine, ref info) != 0) return null;

        long maximum = -1;
        var definitif = false;
        var volume = new System.Text.StringBuilder(64);
        if (GetVolumeNameForVolumeMountPoint(racine, volume, (uint)volume.Capacity))
        {
            // « \\?\Volume{guid}\ » → la clé du réglage « Propriétés de la corbeille » de ce disque.
            var nom = volume.ToString();
            var debut = nom.IndexOf('{');
            var fin = nom.IndexOf('}');
            if (debut >= 0 && fin > debut)
            {
                using var cle = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + nom[debut..(fin + 1)]);
                if (cle?.GetValue("MaxCapacity") is int mo && mo > 0) maximum = mo * 1024L * 1024L;
                definitif = cle?.GetValue("NukeOnDelete") is int n && n != 0;
            }
        }
        return new EtatCorbeille(racine, info.Octets, maximum, definitif);
    }

    /// <summary>
    /// Ce qu'il faut dire avant de jeter ce lot : la corbeille d'un disque va déborder (Windows efface alors pour de bon,
    /// sans rien dire, ce qu'elle contient de plus ancien), ou elle est réglée pour ne rien garder. Vide si tout va bien.
    /// </summary>
    public static List<string> Avertissements(IEnumerable<(string Chemin, long Taille)> lot, Func<string, EtatCorbeille?> etat)
    {
        var phrases = new List<string>();
        foreach (var disque in lot.GroupBy(f => (Path.GetPathRoot(f.Chemin) ?? "").ToUpperInvariant()).OrderBy(g => g.Key))
        {
            if (disque.Key.Length == 0) continue;
            var e = etat(disque.Key);
            if (e is null) continue;
            var nom = disque.Key.TrimEnd('\\');
            var poids = disque.Sum(f => f.Taille);
            if (e.Definitif)
                phrases.Add($"Sur {nom}, la corbeille est réglée pour effacer directement : ces fichiers ne seront pas récupérables.");
            else if (e.Maximum > 0 && poids > e.Maximum)
                phrases.Add($"La corbeille de {nom} ne peut garder que {Lisible(e.Maximum)}, et ce lot en fait {Lisible(poids)}. " +
                            $"Windows effacera pour de bon tout ce qu'elle contient déjà ({Lisible(e.Occupe)}), puis une partie de ces fichiers.");
            else if (e.Maximum > 0 && e.Occupe + poids > e.Maximum)
                phrases.Add($"La corbeille de {nom} ne peut garder que {Lisible(e.Maximum)} et en contient déjà {Lisible(e.Occupe)}. " +
                            $"Pour faire de la place à ces {Lisible(poids)}, Windows effacera pour de bon, sans prévenir, " +
                            $"au moins {Lisible(e.Occupe + poids - e.Maximum)} de ce qu'elle contient déjà (le plus ancien, " +
                            "élément par élément : un seul gros fichier peut y passer entier).");
        }
        return phrases;
    }

    private static string Lisible(long octets)
    {
        const double Mo = 1024 * 1024;
        if (octets >= 1024 * Mo) return $"{octets / (1024 * Mo):0.0} Go";
        if (octets >= 10 * Mo) return $"{octets / Mo:0} Mo";
        if (octets >= Mo) return $"{octets / Mo:0.0} Mo";
        return $"{Math.Max(1, octets / 1024)} Ko";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InfoCorbeille
    {
        public uint Taille;
        public long Octets;
        public long Elements;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string racine, ref InfoCorbeille info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string pointDeMontage, System.Text.StringBuilder volume, uint longueur);

    // ------------------------------------------------------------------ appels à Windows

    private const uint SupprimerFichiers = 3;          // FO_DELETE
    private const ushort SansConfirmation = 0x0010;     // FOF_NOCONFIRMATION
    private const ushort Annulable = 0x0040;            // FOF_ALLOWUNDO : la corbeille plutôt que l'effacement
    private const ushort Silencieux = 0x0004;           // FOF_SILENT : pas de fenêtre de progression
    private const ushort AvertirSiDefinitif = 0x4000;   // FOF_WANTNUKEWARNING

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Operation
    {
        public IntPtr Fenetre;
        public uint Fonction;
        [MarshalAs(UnmanagedType.LPWStr)] public string De;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Vers;
        public ushort Options;
        [MarshalAs(UnmanagedType.Bool)] public bool Abandonne;
        public IntPtr Correspondances;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Titre;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref Operation operation);
}
