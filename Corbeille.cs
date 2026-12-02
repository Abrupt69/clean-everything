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
