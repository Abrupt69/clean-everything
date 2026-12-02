using System.IO;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CleanEverything;

/// <summary>Un fichier trouvé : où il est, son poids, sa date, et (pour une photo) sa taille en pixels.</summary>
public sealed record Fichier(string Chemin, long Taille, DateTime Modifie, int Largeur = 0, int Hauteur = 0)
{
    public long Pixels => (long)Largeur * Hauteur;
}

/// <summary>Des fichiers identiques (ou des photos semblables) : un seul suffit. <see cref="AGarder"/> est le rang proposé.</summary>
public sealed record Groupe(IReadOnlyList<Fichier> Fichiers, int AGarder, bool Semblables = false)
{
    /// <summary>Ce qu'on récupère en ne gardant que l'exemplaire proposé.</summary>
    public long Recuperable => Fichiers.Where((_, i) => i != AGarder).Sum(f => f.Taille);
}

/// <summary>
/// Cherche les doublons. Deux sortes :
/// <list type="bullet">
/// <item>les fichiers identiques à l'octet près : même taille d'abord (99 % des fichiers s'arrêtent là), puis même empreinte
/// des premiers 64 Ko, puis même empreinte complète (SHA-256) ;</item>
/// <item>les photos semblables : même image en deux tailles, recompressée, envoyée par WhatsApp, ou rafale. Chaque photo est
/// réduite à 9 × 8 pixels gris, et son « empreinte de différence » (64 bits) comparée aux autres.</item>
/// </list>
/// Rien n'est supprimé ici : ce code trouve et propose, la fenêtre fait choisir.
/// </summary>
public static class Doublons
{
    /// <summary>En dessous, un doublon ne vaut pas la peine (et les petits fichiers identiques sont souvent voulus).</summary>
    public const long TailleMinimale = 1024;

    /// <summary>
    /// Les dossiers où des fichiers identiques sont normaux et nécessaires : Windows, les programmes installés, les réglages
    /// des applis, la corbeille, et les dossiers que les outils de développement remplissent eux-mêmes.
    /// </summary>
    private static readonly HashSet<string> Exclus = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData", "$Recycle.Bin", "$WinREAgent",
        "System Volume Information", "Recovery", "PerfLogs", "MSOCache", "Config.Msi", "$SysReset", "$Windows.~BT", "$Windows.~WS",
        "node_modules", ".git", ".svn", ".hg", ".vs", ".idea", "obj", "__pycache__", ".gradle", ".nuget", ".venv", "venv",
        "site-packages", ".cargo", ".rustup",
    };

    /// <summary>Fichiers cachés ou système, raccourcis de dossiers, et fichiers OneDrive « en ligne uniquement ».</summary>
    private const FileAttributes AIgnorer = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        | FileAttributes.Offline | (FileAttributes)0x00040000 /* RecallOnOpen */ | (FileAttributes)0x00400000 /* RecallOnDataAccess */;

    public static bool EstExclu(string nomDeDossier) => Exclus.Contains(nomDeDossier);

    /// <summary>Les disques fixes du PC (C:\, D:\…), pour « Tout le PC ».</summary>
    public static IEnumerable<string> Disques() =>
        DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName);

    /// <summary>
    /// Tous les fichiers sous ces dossiers, sauf les dossiers exclus. Un fichier OneDrive qui n'est pas sur le disque est
    /// laissé de côté : le lire le ferait télécharger.
    /// </summary>
    public static List<Fichier> Explorer(IEnumerable<string> racines, Action<int> compte, CancellationToken jeton)
    {
        var vus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fichiers = new List<Fichier>();
        var pile = new Stack<DirectoryInfo>(racines.Where(Directory.Exists).Select(r => new DirectoryInfo(r)));
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = AIgnorer, RecurseSubdirectories = false };
        while (pile.Count > 0)
        {
            jeton.ThrowIfCancellationRequested();
            var dossier = pile.Pop();
            if (!vus.Add(dossier.FullName)) continue;
            try
            {
                foreach (var entree in dossier.EnumerateFileSystemInfos("*", options))
                {
                    if (entree is DirectoryInfo d)
                    {
                        if (!EstExclu(d.Name)) pile.Push(d);
                    }
                    else if (entree is FileInfo f && f.Length >= TailleMinimale)
                    {
                        fichiers.Add(new Fichier(f.FullName, f.Length, f.LastWriteTime));
                        if (fichiers.Count % 2000 == 0) compte(fichiers.Count);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Dossier illisible : on passe au suivant.
            }
        }
        compte(fichiers.Count);
        return fichiers;
    }

    // --------------------------------------------------------- identiques

    /// <summary>
    /// Les groupes de fichiers identiques, du plus de place à récupérer au moins. <paramref name="avancer"/> reçoit la part
    /// faite (0 à 1).
    /// </summary>
    public static List<Groupe> Identiques(IReadOnlyList<Fichier> fichiers, Action<double> avancer, CancellationToken jeton)
    {
        // 1. Même taille.
        var candidats = fichiers.GroupBy(f => f.Taille).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        if (candidats.Count == 0) return [];

        // 2. Même début (64 Ko), puis 3. même contenu entier. Chaque étape ne relit que ce qui reste en lice.
        var octetsTotal = candidats.Sum(f => Math.Min(f.Taille, 65536)) + candidats.Sum(f => f.Taille);
        long octetsFaits = 0;
        void Compter(long n) { octetsFaits += n; avancer(Math.Min(1, octetsFaits / (double)octetsTotal)); }

        var parDebut = Regrouper(candidats, f => Empreinte(f.Chemin, 65536, jeton), f => Compter(Math.Min(f.Taille, 65536)));
        // Chaque groupe du début est affiné à part : deux fichiers aux débuts différents ne se retrouvent jamais ensemble.
        // Un fichier de 64 Ko ou moins a déjà été lu en entier : rien à relire.
        var parContenu = parDebut.SelectMany(g => Regrouper(g,
            f => f.Taille <= 65536 ? "entier" : Empreinte(f.Chemin, long.MaxValue, jeton), f => Compter(f.Taille))).ToList();
        avancer(1);

        return parContenu
            .Select(g => new Groupe(g.OrderBy(f => f.Chemin, StringComparer.OrdinalIgnoreCase).ToList(), 0))
            .Select(g => g with { AGarder = ChoisirLOriginal(g.Fichiers) })
            .OrderByDescending(g => g.Recuperable)
            .ToList();
    }

    /// <summary>Range en groupes de même clé (taille comprise), en ne gardant que les groupes d'au moins deux.</summary>
    private static List<List<Fichier>> Regrouper(IEnumerable<Fichier> fichiers, Func<Fichier, string?> cle, Action<Fichier> fait)
    {
        var groupes = new Dictionary<string, List<Fichier>>();
        foreach (var taille in fichiers.GroupBy(f => f.Taille))
        {
            foreach (var f in taille)
            {
                var c = cle(f);
                fait(f);
                if (c is null) continue;   // illisible (ouvert ailleurs, supprimé entre-temps) : laissé de côté
                var k = $"{f.Taille}:{c}";
                if (!groupes.TryGetValue(k, out var g)) groupes[k] = g = [];
                g.Add(f);
            }
        }
        return groupes.Values.Where(g => g.Count > 1).ToList();
    }

    private static string? Empreinte(string chemin, long longueur, CancellationToken jeton)
    {
        jeton.ThrowIfCancellationRequested();
        try
        {
            using var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20,
                                            FileOptions.SequentialScan);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var tampon = new byte[1 << 20];
            long lus = 0;
            int n;
            while (lus < longueur && (n = flux.Read(tampon, 0, (int)Math.Min(tampon.Length, longueur - lus))) > 0)
            {
                sha.AppendData(tampon, 0, n);
                lus += n;
                if ((lus & ((1 << 26) - 1)) == 0) jeton.ThrowIfCancellationRequested();
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly string[] MotsDeCopie =
        [@"\downloads\", @"\téléchargements\", @"\temp\", @"\tmp\", " - copie", " - copy", "copie de ", "copy of ", " (1)", " (2)", " (3)"];

    /// <summary>
    /// L'exemplaire à garder, proposé : pas dans les Téléchargements ni dans un dossier temporaire, pas nommé « - Copie »
    /// ou « (1) » ; à égalité, le plus ancien, puis le chemin le plus court (le mieux rangé, en général).
    /// </summary>
    public static int ChoisirLOriginal(IReadOnlyList<Fichier> fichiers)
    {
        var meilleur = fichiers
            .Select((f, i) => (i, f, malus: MotsDeCopie.Count(m => f.Chemin.Contains(m, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(x => x.malus).ThenBy(x => x.f.Modifie).ThenBy(x => x.f.Chemin.Length).First();
        return meilleur.i;
    }

    // -------------------------------------------------------- semblables

    public static readonly string[] ExtensionsDePhotos =
        [".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".webp", ".heic", ".heif", ".bmp", ".gif", ".tif", ".tiff"];

    public static bool EstUnePhoto(string chemin) => ExtensionsDePhotos.Contains(Path.GetExtension(chemin).ToLowerInvariant());

    /// <summary>Écart maximal entre deux empreintes (sur 64 bits) pour parler de la même photo.</summary>
    public const int EcartMaximal = 8;

    /// <summary>
    /// L'empreinte d'une photo : réduite (et redressée d'après l'EXIF) à 9 × 8 pixels gris ; chaque bit dit si un pixel est
    /// plus clair que son voisin de droite. Une photo recadrée de quelques pixels, réduite ou recompressée garde presque la
    /// même empreinte. Rend aussi la taille d'origine en pixels. Null si Windows ne sait pas lire l'image.
    /// </summary>
    public static (ulong Empreinte, int Largeur, int Hauteur)? EmpreinteDePhoto(string chemin)
    {
        try
        {
            int largeur, hauteur, orientation;
            using (var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var cadre = BitmapFrame.Create(flux, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                largeur = cadre.PixelWidth;
                hauteur = cadre.PixelHeight;
                orientation = cadre.Metadata is BitmapMetadata m && m.ContainsQuery("System.Photo.Orientation")
                              && m.GetQuery("System.Photo.Orientation") is ushort o ? o : 1;
            }

            // Le décodeur JPEG de Windows sait réduire en décodant : bien plus rapide qu'un décodage complet.
            var reduite = new BitmapImage();
            using (var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                reduite.BeginInit();
                reduite.StreamSource = flux;
                reduite.CacheOption = BitmapCacheOption.OnLoad;
                reduite.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (largeur >= hauteur) reduite.DecodePixelWidth = 64; else reduite.DecodePixelHeight = 64;
                reduite.EndInit();
            }
            BitmapSource image = reduite;
            var angle = orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
            if (angle != 0) image = new TransformedBitmap(image, new RotateTransform(angle));
            if (angle is 90 or 270) (largeur, hauteur) = (hauteur, largeur);
            var gris = new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
            var petite = new TransformedBitmap(gris, new ScaleTransform(9.0 / gris.PixelWidth, 8.0 / gris.PixelHeight));
            var pixels = new byte[9 * 8];
            var cadreFinal = new FormatConvertedBitmap(petite, PixelFormats.Gray8, null, 0);
            if (cadreFinal.PixelWidth != 9 || cadreFinal.PixelHeight != 8) return null;
            cadreFinal.CopyPixels(pixels, 9, 0);

            ulong empreinte = 0;
            for (var y = 0; y < 8; y++)
                for (var x = 0; x < 8; x++)
                    if (pixels[y * 9 + x] > pixels[y * 9 + x + 1]) empreinte |= 1UL << (y * 8 + x);
            return (empreinte, largeur, hauteur);
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or ArgumentException
                                       or InvalidOperationException or UnauthorizedAccessException or OverflowException
                                       or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>
    /// Les groupes de photos semblables. Deux photos vont ensemble si leurs empreintes diffèrent de peu et que leurs
    /// proportions se ressemblent (une photo en hauteur n'est jamais le double d'une photo en largeur).
    /// </summary>
    public static List<Groupe> Semblables(IReadOnlyList<Fichier> fichiers, Action<double> avancer, CancellationToken jeton)
    {
        var photos = fichiers.Where(f => EstUnePhoto(f.Chemin)).ToList();
        var empreintes = new (ulong E, Fichier F)?[photos.Count];
        var faites = 0;
        Parallel.For(0, photos.Count, new ParallelOptions { CancellationToken = jeton, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) }, i =>
        {
            var e = EmpreinteDePhoto(photos[i].Chemin);
            if (e is { } v) empreintes[i] = (v.Empreinte, photos[i] with { Largeur = v.Largeur, Hauteur = v.Hauteur });
            var n = Interlocked.Increment(ref faites);
            if (n % 20 == 0) avancer(0.95 * n / photos.Count);
        });
        var lues = empreintes.Where(e => e is not null).Select(e => e!.Value).ToList();

        // Regroupement par « union-find » : si A ressemble à B et B à C, les trois vont ensemble.
        var parent = Enumerable.Range(0, lues.Count).ToArray();
        int Racine(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        for (var i = 0; i < lues.Count; i++)
        {
            jeton.ThrowIfCancellationRequested();
            for (var j = i + 1; j < lues.Count; j++)
            {
                if (System.Numerics.BitOperations.PopCount(lues[i].E ^ lues[j].E) > EcartMaximal) continue;
                if (!MemesProportions(lues[i].F, lues[j].F)) continue;
                parent[Racine(i)] = Racine(j);
            }
        }
        avancer(1);

        return Enumerable.Range(0, lues.Count).GroupBy(Racine).Where(g => g.Count() > 1)
            .Select(g => g.Select(i => lues[i].F).OrderByDescending(f => f.Pixels).ThenByDescending(f => f.Taille).ToList())
            // La plus grande (en pixels, puis en poids) est proposée : c'est en général l'originale.
            .Select(l => new Groupe(l, 0, Semblables: true))
            .OrderByDescending(g => g.Recuperable)
            .ToList();
    }

    // ---------------------------------------------------------------- tout

    /// <summary>
    /// Le grand ménage : les copies exactes de tous les fichiers, puis les photos semblables. Une copie exacte en trop
    /// n'est pas comparée une seconde fois parmi les photos (seul l'exemplaire gardé l'est) : un fichier ne se retrouve
    /// donc jamais proposé deux fois à la corbeille.
    /// </summary>
    public static List<Groupe> Tout(IReadOnlyList<Fichier> fichiers, Action<double> avancer, CancellationToken jeton)
    {
        var identiques = Identiques(fichiers, p => avancer(0.6 * p), jeton);
        var enTrop = new HashSet<string>(
            identiques.SelectMany(g => g.Fichiers.Where((_, i) => i != g.AGarder)).Select(f => f.Chemin), StringComparer.OrdinalIgnoreCase);
        var semblables = Semblables(fichiers.Where(f => !enTrop.Contains(f.Chemin)).ToList(), p => avancer(0.6 + 0.4 * p), jeton);
        return identiques.Concat(semblables).OrderByDescending(g => g.Recuperable).ToList();
    }

    private static bool MemesProportions(Fichier a, Fichier b)
    {
        if (a.Hauteur == 0 || b.Hauteur == 0) return true;
        var ra = a.Largeur / (double)a.Hauteur;
        var rb = b.Largeur / (double)b.Hauteur;
        return Math.Abs(ra - rb) / Math.Max(ra, rb) < 0.08;
    }
}
