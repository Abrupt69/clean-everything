using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CleanEverything;

/// <summary>Les teintes dont le code a besoin, les mêmes que dans la palette de la fenêtre.</summary>
internal static class Teintes
{
    public static readonly Brush Douce = Figee(0xA3, 0xA3, 0xA3);
    public static readonly Brush Signal = Figee(0xFF, 0xB0, 0x00);
    public static readonly Brush Reussite = Figee(0x5F, 0xD3, 0x8D);
    public static readonly Brush Alerte = Figee(0xFF, 0x6B, 0x5E);

    private static Brush Figee(byte rouge, byte vert, byte bleu)
    {
        var pinceau = new SolidColorBrush(Color.FromRgb(rouge, vert, bleu));
        pinceau.Freeze();
        return pinceau;
    }
}

/// <summary>Une base pour prévenir la fenêtre qu'une valeur affichée a changé.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Prevenir(string propriete) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propriete));
}

/// <summary>Un fichier à nettoyer : sa sorte, ce qu'on y a trouvé, et où il en est.</summary>
public sealed class ElementMeta : Observable
{
    private string _trouve = "…";
    private string _etat = "en attente";
    private Brush _couleur = Teintes.Douce;

    public ElementMeta(string chemin)
    {
        Chemin = chemin;
        Nom = Path.GetFileName(chemin);
        Sorte = Nettoyage.Reconnaitre(chemin);
        if (Sorte is Sorte.Inconnue or Sorte.VieilOffice)
        {
            // Un vieux .doc/.xls/.ppt ne se réécrit pas sans risque : il faut d'abord l'enregistrer au format récent.
            _trouve = Sorte is Sorte.VieilOffice ? "à enregistrer en format récent" : "";
            _etat = Sorte is Sorte.VieilOffice ? "ancien format" : "non pris en charge";
            Fait = true;
        }
    }

    public string Chemin { get; set; }
    public string Nom { get; }
    public Sorte Sorte { get; }
    public string Type => Nettoyage.Libelle(Sorte);

    /// <summary>Vrai une fois traité, pour ne pas le refaire au lancement suivant.</summary>
    public bool Fait { get; set; }

    /// <summary>Le fichier propre, une fois nettoyé (à côté de l'original, ou à sa place).</summary>
    public string? Sortie { get; set; }

    /// <summary>« GPS · appareil · auteur », ou « rien de personnel ».</summary>
    public string Trouve
    {
        get => _trouve;
        set { _trouve = value; Prevenir(nameof(Trouve)); }
    }

    public string Etat => _etat;
    public Brush Couleur => _couleur;

    public void Marquer(string etat, Brush couleur)
    {
        _etat = etat;
        _couleur = couleur;
        Prevenir(nameof(Etat));
        Prevenir(nameof(Couleur));
    }
}

/// <summary>Un groupe de doublons tel qu'affiché : un titre, et ses fichiers.</summary>
public sealed class GroupeAffiche(string titre, List<LigneDoublon> lignes)
{
    public string Titre { get; } = titre;
    public List<LigneDoublon> Lignes { get; } = lignes;
    public bool UnGarde => Lignes.Any(l => l.Garder && !l.Parti);
}

/// <summary>Un fichier d'un groupe de doublons : à garder (coché) ou à mettre à la corbeille.</summary>
public sealed class LigneDoublon(Fichier fichier, bool garder, Action changement) : Observable
{
    private bool _garder = garder;
    private bool _parti;
    private ImageSource? _vignette;
    private bool _vignetteDemandee;

    public Fichier Fichier { get; } = fichier;
    public string Nom => Path.GetFileName(Fichier.Chemin);
    public string Dossier => Path.GetDirectoryName(Fichier.Chemin) ?? "";
    public string Poids => Lisible(Fichier.Taille);
    public string Date => Fichier.Modifie.ToString("dd/MM/yyyy");
    public string Dimensions => Fichier.Largeur > 0 ? $"{Fichier.Largeur} × {Fichier.Hauteur}" : "";
    public bool EstUnePhoto => Doublons.EstUnePhoto(Fichier.Chemin);

    public bool Garder
    {
        get => _garder;
        set
        {
            if (_garder == value) return;
            _garder = value;
            Prevenir(nameof(Garder));
            changement();
        }
    }

    /// <summary>Déjà mis à la corbeille.</summary>
    public bool Parti
    {
        get => _parti;
        set { _parti = value; Prevenir(nameof(Parti)); Prevenir(nameof(Opacite)); }
    }

    public double Opacite => _parti ? 0.35 : 1;

    /// <summary>La vignette, chargée à la demande (seulement quand la ligne s'affiche), en tâche de fond.</summary>
    public ImageSource? Vignette
    {
        get
        {
            if (!_vignetteDemandee && EstUnePhoto)
            {
                _vignetteDemandee = true;
                Task.Run(() => Vignettes.Charger(Fichier.Chemin, 64)).ContinueWith(t =>
                {
                    if (t.Result is null) return;
                    _vignette = t.Result;
                    Prevenir(nameof(Vignette));
                }, TaskScheduler.Default);
            }
            return _vignette;
        }
    }

    public static string Lisible(long octets)
    {
        const double Mo = 1024 * 1024;
        if (octets >= 1024 * Mo) return $"{octets / (1024 * Mo):0.0} Go";
        if (octets >= 10 * Mo) return $"{octets / Mo:0} Mo";
        if (octets >= Mo) return $"{octets / Mo:0.0} Mo";
        return $"{Math.Max(1, octets / 1024)} Ko";
    }
}

/// <summary>Les vignettes des photos : réduites en décodant (rapide), redressées d'après l'EXIF, figées pour l'affichage.</summary>
internal static class Vignettes
{
    public static ImageSource? Charger(string chemin, int taille)
    {
        try
        {
            int orientation;
            using (var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var cadre = BitmapFrame.Create(flux, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                orientation = cadre.Metadata is BitmapMetadata m && m.ContainsQuery("System.Photo.Orientation")
                              && m.GetQuery("System.Photo.Orientation") is ushort o ? o : 1;
            }
            var image = new BitmapImage();
            using (var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                image.BeginInit();
                image.StreamSource = flux;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelHeight = taille;
                image.EndInit();
            }
            BitmapSource resultat = image;
            var angle = orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
            if (angle != 0) resultat = new TransformedBitmap(resultat, new RotateTransform(angle));
            resultat.Freeze();
            return resultat;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException or ArgumentException
                                       or InvalidOperationException or UnauthorizedAccessException or OverflowException
                                       or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
