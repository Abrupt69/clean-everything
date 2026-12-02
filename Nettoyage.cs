using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CleanEverything;

/// <summary>Les sortes de fichiers, chacune nettoyée à sa façon.</summary>
public enum Sorte { Photo, Raw, Video, VideoAutre, Son, Pdf, Office, OpenDocument, VieilOffice, Inconnue }

/// <summary>
/// Raisonnable : garde ce qui sert sans rien dire de personne (date de prise de vue des photos, titres et artistes de la musique,
/// titre d'un PDF, dates d'un document). Total : ne garde que ce sans quoi le fichier s'afficherait mal (orientation, couleurs).
/// </summary>
public enum Mode { Raisonnable, Total }

public enum Issue { Nettoye, Echec, NonPrisEnCharge }

public sealed record Resultat(Issue Issue, string? Sortie = null);

/// <summary>
/// Enlève les métadonnées : position GPS, appareil et numéro de série, auteur, entreprise, logiciel, commentaires cachés.
/// Le contenu ne bouge pas : l'image, le son, la vidéo et le texte ne sont jamais réencodés.
/// Photos, RAW et vidéos Apple par ExifTool, autres vidéos et sons par ffmpeg (recopie sans réencodage), PDF par Ghostscript
/// (le fichier est réécrit : les anciennes métadonnées ne restent pas cachées dedans), documents Office et LibreOffice
/// en réécrivant leurs fiches de propriétés.
/// </summary>
public sealed class Nettoyage(string? exiftool, string? ffmpeg, string? ghostscript, Action<string> journal)
{
    public string? Exiftool { get; } = exiftool;
    public string? Ffmpeg { get; } = ffmpeg;
    public string? Ghostscript { get; } = ghostscript;

    private static readonly Dictionary<string, Sorte> ParExtension = Construire(
        (Sorte.Photo, ".jpg .jpeg .jpe .jfif .png .webp .heic .heif .avif .jxl .tif .tiff .gif .psd"),
        (Sorte.Raw, ".cr2 .cr3 .crw .nef .nrw .arw .srf .sr2 .dng .orf .rw2 .raf .pef .srw .x3f .3fr .iiq .rwl .erf .mrw"),
        (Sorte.Video, ".mp4 .mov .m4v .3gp .3g2"),
        (Sorte.VideoAutre, ".mkv .webm .avi .wmv .flv .ts .mts .m2ts .mpg .mpeg .ogv"),
        (Sorte.Son, ".mp3 .m4a .aac .flac .ogg .oga .opus .wav .aif .aiff .wma .ape .wv"),
        (Sorte.Pdf, ".pdf"),
        (Sorte.Office, ".docx .docm .dotx .xlsx .xlsm .xltx .pptx .pptm .potx .ppsx"),
        (Sorte.OpenDocument, ".odt .ods .odp .odg"),
        (Sorte.VieilOffice, ".doc .xls .ppt .rtf"));

    private static Dictionary<string, Sorte> Construire(params (Sorte sorte, string extensions)[] sortes)
    {
        var table = new Dictionary<string, Sorte>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sorte, extensions) in sortes)
            foreach (var e in extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries)) table[e] = sorte;
        return table;
    }

    public static Sorte Reconnaitre(string chemin) =>
        ParExtension.TryGetValue(Path.GetExtension(chemin), out var s) ? s : Sorte.Inconnue;

    public static string Libelle(Sorte s) => s switch
    {
        Sorte.Photo => "PHOTO",
        Sorte.Raw => "RAW",
        Sorte.Video or Sorte.VideoAutre => "VIDÉO",
        Sorte.Son => "SON",
        Sorte.Pdf => "PDF",
        Sorte.Office or Sorte.VieilOffice => "OFFICE",
        Sorte.OpenDocument => "LIBREOFFICE",
        _ => "?",
    };

    /// <summary>Le fichier nettoyé, à côté de l'original : « photo_propre.jpg », puis « photo_propre (2).jpg »…</summary>
    public static string Cible(string chemin)
    {
        var dossier = Path.GetDirectoryName(chemin) ?? "";
        var racine = Path.GetFileNameWithoutExtension(chemin) + "_propre";
        var ext = Path.GetExtension(chemin);
        var cible = Path.Combine(dossier, racine + ext);
        for (var n = 2; File.Exists(cible); n++) cible = Path.Combine(dossier, $"{racine} ({n}){ext}");
        return cible;
    }

    /// <summary>Un fichier que l'appli a déjà sorti (à ne pas reprendre quand on dépose tout un dossier).</summary>
    public static bool DejaSorti(string chemin) =>
        Regex.IsMatch(Path.GetFileNameWithoutExtension(chemin), @"_propre( \(\d+\))?$", RegexOptions.IgnoreCase);

    public bool SaitFaire(Sorte s) => s switch
    {
        Sorte.Photo or Sorte.Raw or Sorte.Video => Exiftool is not null,
        Sorte.VideoAutre or Sorte.Son => Ffmpeg is not null,
        Sorte.Pdf => Ghostscript is not null,
        Sorte.Office or Sorte.OpenDocument => true,
        _ => false,
    };

    // ---------------------------------------------------------------- inspection

    /// <summary>
    /// Ce que contiennent les fichiers, en mots simples (« GPS », « appareil », « auteur »…), lu par ExifTool en un seul passage.
    /// Rend un dictionnaire chemin → liste (vide si rien de personnel n'a été trouvé).
    /// </summary>
    public async Task<Dictionary<string, List<string>>> Inspecter(IReadOnlyList<string> fichiers, Mode mode, CancellationToken jeton)
    {
        var resultat = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (Exiftool is null || fichiers.Count == 0) return resultat;
        string[] etiquettes =
        [
            "-GPSLatitude", "-GPSCoordinates", "-GPSPosition", "-Make", "-Model", "-SerialNumber", "-InternalSerialNumber",
            "-BodySerialNumber", "-LensSerialNumber", "-OwnerName", "-Artist", "-Author", "-Creator", "-LastModifiedBy", "-Company",
            "-Manager", "-Software", "-CreatorTool", "-Producer", "-XPAuthor", "-By-line", "-Copyright", "-UserComment",
            "-ImageDescription", "-Comment*", "-XPComment", "-DateTimeOriginal", "-Title", "-Encoder", "-EncoderSettings",
            "-Location", "-Application",
        ];
        var json = await ExifTool(["-j", "-n", "-q", "-q", .. etiquettes, .. fichiers], jeton);
        if (string.IsNullOrWhiteSpace(json)) return resultat;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (!e.TryGetProperty("SourceFile", out var source)) continue;
                var chemin = source.GetString()!.Replace('/', Path.DirectorySeparatorChar);
                resultat[chemin] = Categories(Reconnaitre(chemin), e, mode);
            }
        }
        catch (JsonException)
        {
            // Une lecture ratée n'empêche pas de nettoyer : la colonne restera simplement vide.
        }
        return resultat;
    }

    /// <summary>Range les étiquettes lues en catégories parlantes, selon la sorte de fichier et le mode.</summary>
    public static List<string> Categories(Sorte s, JsonElement e, Mode mode)
    {
        bool A(params string[] noms) => noms.Any(n => e.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null
                                                     && !(v.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetString())));
        var c = new List<string>();
        if (A("GPSLatitude", "GPSCoordinates", "GPSPosition", "Location")) c.Add("GPS");
        if (A("Make", "Model")) c.Add("appareil");
        if (A("SerialNumber", "InternalSerialNumber", "BodySerialNumber", "LensSerialNumber")) c.Add("n° de série");
        // Dans un PDF, « Creator » est le logiciel qui l'a fabriqué ; ailleurs, c'est une personne.
        var personne = s == Sorte.Pdf ? A("Author") : A("OwnerName", "Author", "Creator", "LastModifiedBy", "XPAuthor", "By-line");
        if (s == Sorte.Son) { if (mode == Mode.Total && A("Artist")) c.Add("artiste"); }
        else if (personne || A("Artist")) c.Add("auteur");
        if (A("Company", "Manager")) c.Add("entreprise");
        if (A("Copyright")) c.Add("copyright");
        if (A("Software", "CreatorTool", "Producer", "Encoder", "EncoderSettings", "Application") || (s == Sorte.Pdf && A("Creator"))) c.Add("logiciel");
        // Le commentaire d'un MP3 porte sa langue dans son nom (« Comment-und », « Comment-fra »…).
        var commentaireDeMusique = e.EnumerateObject().Any(p => p.Name.StartsWith("Comment-", StringComparison.Ordinal) && A(p.Name));
        if (commentaireDeMusique || A("UserComment", "ImageDescription", "Comment", "XPComment")) c.Add("commentaire");
        if (mode == Mode.Total && A("DateTimeOriginal")) c.Add("date");
        if (mode == Mode.Total && s is not Sorte.Photo and not Sorte.Raw && A("Title")) c.Add("titre");
        return c;
    }

    // ----------------------------------------------------------------- nettoyage

    public async Task<Resultat> Nettoyer(string source, Mode mode, CancellationToken jeton)
    {
        var s = Reconnaitre(source);
        journal($"=== {Path.GetFileName(source)}  [{Libelle(s)}]");
        if (s == Sorte.VieilOffice)
        {
            journal("Ancien format Office (ou RTF) : impossible à réécrire sans risque. L'ouvrir et l'enregistrer en .docx, .xlsx " +
                    "ou .pptx (ou le passer dans Convert Everything), puis le nettoyer.");
            return new Resultat(Issue.NonPrisEnCharge);
        }
        if (s == Sorte.Inconnue)
        {
            journal("Ce genre de fichier ne porte pas de métadonnées que l'appli sache retirer.");
            return new Resultat(Issue.NonPrisEnCharge);
        }
        if (!SaitFaire(s))
        {
            journal(s switch { Sorte.Pdf => "Ghostscript est introuvable.", Sorte.Son or Sorte.VideoAutre => "ffmpeg est introuvable.", _ => "ExifTool est introuvable." });
            return new Resultat(Issue.Echec);
        }

        var ext = Path.GetExtension(source);
        var provisoire = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + ".partiel" + ext);
        Supprimer(provisoire);   // reste d'un arrêt brutal : ExifTool refuse d'écrire sur un fichier existant
        try
        {
            var reussi = s switch
            {
                Sorte.Photo => await ExifToolEcrit(ArgsPhoto(mode), source, provisoire, jeton),
                Sorte.Raw => await ExifToolEcrit(ArgsRaw(), source, provisoire, jeton),
                Sorte.Video => await ExifToolEcrit(ArgsVideo(mode), source, provisoire, jeton),
                Sorte.VideoAutre or Sorte.Son => await ParFfmpeg(source, provisoire, s, mode, jeton),
                Sorte.Pdf => await Lancer(Ghostscript!, ArgsPdf(source, provisoire, mode), jeton) == 0,
                Sorte.Office => await Task.Run(() => Office(source, provisoire, mode), jeton),
                _ => await Task.Run(() => OpenDocument(source, provisoire, mode), jeton),
            };
            if (!reussi || !File.Exists(provisoire) || new FileInfo(provisoire).Length == 0)
            {
                Supprimer(provisoire);
                return new Resultat(Issue.Echec);
            }
            // En mode raisonnable, le fichier garde sa date de modification : il reste à sa place dans un tri par date.
            if (mode == Mode.Raisonnable) File.SetLastWriteTime(provisoire, File.GetLastWriteTime(source));
            return new Resultat(Issue.Nettoye, provisoire);
        }
        catch (OperationCanceledException)
        {
            Supprimer(provisoire);
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException
                                       or System.Xml.XmlException)
        {
            journal($"Erreur : {e.Message}");
            Supprimer(provisoire);
            return new Resultat(Issue.Echec);
        }
    }

    /// <summary>
    /// Range le fichier nettoyé : à côté (« nom_propre.ext ») si on garde l'original, à sa place sinon (l'original part
    /// à la corbeille, d'où on peut le reprendre). Rend le chemin final.
    /// </summary>
    public static string Ranger(string source, string provisoire, bool remplacer)
    {
        if (!remplacer)
        {
            var cible = Cible(source);
            File.Move(provisoire, cible);
            return cible;
        }
        Corbeille.Jeter(source);
        File.Move(provisoire, source);
        return source;
    }

    // ------------------------------------------------------------------ recettes

    /// <summary>
    /// Tout enlever, puis remettre ce qui fait que la photo s'affiche bien : l'orientation et le profil de couleurs.
    /// En mode raisonnable, la date de prise de vue revient aussi (sans elle, les photos ne se trient plus).
    /// </summary>
    public static List<string> ArgsPhoto(Mode mode)
    {
        var a = new List<string> { "-all=", "-tagsFromFile", "@", "-ICC_Profile", "-Orientation", "-ColorSpace", "-InteropIndex" };
        if (mode == Mode.Raisonnable) a.AddRange(["-DateTimeOriginal", "-CreateDate", "-OffsetTimeOriginal", "-SubSecTimeOriginal"]);
        return a;
    }

    /// <summary>
    /// Un RAW a besoin de ses métadonnées pour être développé (balance des blancs, objectif, réglages du capteur) :
    /// on n'y retire que ce qui désigne quelqu'un ou un endroit.
    /// </summary>
    public static List<string> ArgsRaw() =>
    [
        "-gps:all=", "-xmp:all=", "-iptc:all=", "-SerialNumber=", "-InternalSerialNumber=", "-BodySerialNumber=",
        "-LensSerialNumber=", "-OwnerName=", "-Artist=", "-Copyright=", "-UserComment=", "-ImageDescription=", "-XPAuthor=",
    ];

    /// <summary>Vidéos Apple et Android (MP4, MOV) : position, appareil, logiciel. La date d'enregistrement reste dans l'en-tête.</summary>
    public static List<string> ArgsVideo(Mode mode)
    {
        var a = new List<string> { "-all=" };
        if (mode == Mode.Raisonnable) a.AddRange(["-tagsFromFile", "@", "-Rotation"]);
        return a;
    }

    /// <summary>
    /// Ghostscript réécrit le PDF en entier, avec une fiche de propriétés vide. Sans réécriture, un PDF garde ses anciennes
    /// métadonnées cachées dans le fichier (c'est ainsi que les PDF se modifient), et un outil spécialisé les retrouverait.
    /// Images et polices sont recopiées telles quelles.
    /// </summary>
    public static List<string> ArgsPdf(string source, string sortie, Mode mode)
    {
        var vide = "/Author () /Creator () /Subject () /Keywords ()" + (mode == Mode.Total ? " /Title ()" : "");
        return
        [
            "-dSAFER", "-dBATCH", "-dNOPAUSE", "-dQUIET", "-sDEVICE=pdfwrite", "-dPassThroughJPEGImages=true",
            "-dPassThroughJPXImages=true", "-dAutoRotatePages=/None", "-dOmitInfoDate", "-dOmitXMP",
            "-sOutputFile=" + sortie.Replace("%", "%%"), "-f", source, "-c", $"[ {vide} /DOCINFO pdfmark",
        ];
    }

    /// <summary>Les étiquettes d'un son que le mode raisonnable garde : de quoi le retrouver dans une bibliothèque musicale.</summary>
    public static readonly string[] EtiquettesDeMusique =
        ["title", "artist", "album", "album_artist", "date", "track", "disc", "genre", "composer"];

    /// <summary>Ce que le mode raisonnable garde d'une liste ffmpeg « clé=valeur » (le format ffmetadata), le reste tombe.</summary>
    public static string FiltrerMetadonnees(string ffmetadata, Sorte s)
    {
        var gardees = s == Sorte.Son ? EtiquettesDeMusique : ["creation_time"];
        var lignes = new List<string> { ";FFMETADATA1" };
        foreach (var ligne in ffmetadata.Split('\n'))
        {
            var l = ligne.TrimEnd('\r');
            if (l.StartsWith('[')) break;   // les chapitres et les pistes ne sont pas des métadonnées globales
            var egal = l.IndexOf('=');
            if (egal > 0 && gardees.Contains(l[..egal].ToLowerInvariant())) lignes.Add(l);
        }
        return string.Join('\n', lignes) + '\n';
    }

    /// <summary>
    /// Sons et vidéos (hors MP4 et MOV) : recopiés sans réencodage, sans leurs métadonnées globales. En mode raisonnable,
    /// les étiquettes de musique (ou la date d'une vidéo) sont relues puis remises ; en mode total, la pochette tombe aussi.
    /// </summary>
    private async Task<bool> ParFfmpeg(string source, string sortie, Sorte s, Mode mode, CancellationToken jeton)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", source };
        string? fiche = null;
        try
        {
            if (mode == Mode.Raisonnable)
            {
                var brute = Path.Combine(Path.GetTempPath(), $"clean-everything-{Guid.NewGuid():N}.txt");
                fiche = Path.Combine(Path.GetTempPath(), $"clean-everything-{Guid.NewGuid():N}.txt");
                if (await Lancer(Ffmpeg!, ["-hide_banner", "-nostdin", "-y", "-i", source, "-f", "ffmetadata", brute], jeton) == 0)
                {
                    await File.WriteAllTextAsync(fiche, FiltrerMetadonnees(await File.ReadAllTextAsync(brute, jeton), s), new UTF8Encoding(false), jeton);
                    Supprimer(brute);
                    args.AddRange(["-f", "ffmetadata", "-i", fiche]);
                }
                else fiche = null;
            }
            args.AddRange(s == Sorte.Son && mode == Mode.Total ? ["-map", "0:a"] : ["-map", "0"]);
            args.AddRange(["-c", "copy", "-map_metadata", fiche is null ? "-1" : "1"]);
            if (Path.GetExtension(source).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) args.AddRange(["-id3v2_version", "3"]);
            // Le logiciel qui a fabriqué le fichier n'est pas réécrit à la place (ffmpeg signerait sinon « Lavf… »).
            args.AddRange(["-fflags", "+bitexact", "-flags:a", "+bitexact", "-flags:v", "+bitexact", sortie]);
            return await Lancer(Ffmpeg!, args, jeton) == 0;
        }
        finally
        {
            if (fiche is not null) Supprimer(fiche);
        }
    }

    // ------------------------------------------------------- Office, LibreOffice

    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    private static readonly XNamespace Ep = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
    private static readonly XNamespace Meta = "urn:oasis:names:tc:opendocument:xmlns:meta:1.0";
    private static readonly XNamespace OfficeNs = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    /// <summary>Les auteurs des commentaires et des modifications suivies : gardés, mais sans nom.</summary>
    private static readonly Regex AuteursOffice = new(
        @"\b(w:author|w:initials|author|initials|displayName|userId|providerId)=""[^""]*""", RegexOptions.Compiled);

    private static readonly Regex AuteursExcel = new(@"<author>[^<]*</author>", RegexOptions.Compiled);

    /// <summary>
    /// Word, Excel, PowerPoint (format récent) : la fiche de propriétés vidée (auteur, « modifié par », entreprise, mots-clés…),
    /// les propriétés personnalisées retirées, les commentaires gardés mais anonymes.
    /// </summary>
    public static bool Office(string source, string sortie, Mode mode) => Reecrire(source, sortie, (nom, texte) =>
    {
        switch (nom)
        {
            case "docProps/core.xml":
                var core = XDocument.Parse(texte);
                string[] personnels = ["creator", "lastModifiedBy", "keywords", "description", "subject", "category",
                                       "contentStatus", "lastPrinted", "identifier", "revision", "version"];
                core.Root!.Elements().Where(x => personnels.Contains(x.Name.LocalName)
                                              || (mode == Mode.Total && x.Name.LocalName is "title" or "created" or "modified"))
                    .Remove();
                return core.Declaration + core.ToString(SaveOptions.DisableFormatting);
            case "docProps/app.xml":
                var app = XDocument.Parse(texte);
                app.Root!.Elements().Where(x => x.Name.LocalName is "Company" or "Manager" or "HyperlinkBase"
                                             || (mode == Mode.Total && x.Name.LocalName is "Application" or "AppVersion" or "Template"))
                    .Remove();
                return app.Declaration + app.ToString(SaveOptions.DisableFormatting);
            case "docProps/custom.xml":
                var custom = XDocument.Parse(texte);
                custom.Root!.RemoveNodes();
                return custom.Declaration + custom.ToString(SaveOptions.DisableFormatting);
        }
        if (nom.StartsWith("word/") || nom.StartsWith("ppt/comment") || nom.StartsWith("ppt/authors") || nom.StartsWith("xl/persons")
            || nom.StartsWith("xl/threadedComments") || nom.StartsWith("ppt/slides/") || nom.StartsWith("xl/comments"))
        {
            var t = AuteursOffice.Replace(texte, m => $"{m.Groups[1].Value}=\"\"");
            return nom.StartsWith("xl/comments") ? AuteursExcel.Replace(t, "<author></author>") : t;
        }
        return null;
    });

    /// <summary>LibreOffice : la fiche meta.xml vidée (auteur, logiciel, propriétés personnalisées), les commentaires anonymes.</summary>
    public static bool OpenDocument(string source, string sortie, Mode mode) => Reecrire(source, sortie, (nom, texte) =>
    {
        if (nom == "meta.xml")
        {
            var meta = XDocument.Parse(texte);
            var fiche = meta.Root!.Element(OfficeNs + "meta");
            if (fiche is null) return null;
            string[] personnels = ["initial-creator", "creator", "printed-by", "print-date", "user-defined", "keyword",
                                   "description", "subject", "generator", "template", "editing-cycles", "editing-duration"];
            fiche.Elements().Where(x => personnels.Contains(x.Name.LocalName)
                                     || (mode == Mode.Total && x.Name.LocalName is "title" or "creation-date" or "date"))
                .Remove();
            return meta.Declaration + meta.ToString(SaveOptions.DisableFormatting);
        }
        if (nom is "content.xml" or "styles.xml")
            return Regex.Replace(texte, @"<dc:creator>[^<]*</dc:creator>", "<dc:creator></dc:creator>");
        return null;
    });

    /// <summary>
    /// Recopie un document fait de fichiers (zip) en passant ses parties XML par <paramref name="modifier"/> (qui rend null
    /// pour ne rien changer). Le « mimetype » de LibreOffice reste en tête et non compressé, comme le veut le format.
    /// </summary>
    private static bool Reecrire(string source, string sortie, Func<string, string, string?> modifier)
    {
        using var entree = ZipFile.OpenRead(source);
        using var flux = new FileStream(sortie, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(flux, ZipArchiveMode.Create);
        foreach (var e in entree.Entries.OrderBy(e => e.FullName == "mimetype" ? 0 : 1))
        {
            var niveau = e.FullName == "mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Optimal;
            var copie = zip.CreateEntry(e.FullName, niveau);
            copie.LastWriteTime = e.LastWriteTime;
            using var vers = copie.Open();
            if (e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
            {
                string texte;
                using (var lecteur = new StreamReader(e.Open(), Encoding.UTF8)) texte = lecteur.ReadToEnd();
                var change = modifier(e.FullName, texte);
                var octets = new UTF8Encoding(false).GetBytes(change ?? texte);
                vers.Write(octets);
            }
            else
            {
                using var depuis = e.Open();
                depuis.CopyTo(vers);
            }
        }
        return true;
    }

    // ------------------------------------------------------------- les processus

    /// <summary>
    /// ExifTool écrit un nouveau fichier (« -o ») sans toucher à l'original. Les arguments passent par un fichier en UTF-8 :
    /// c'est ainsi qu'ExifTool lit sans faute les noms accentués sous Windows.
    /// </summary>
    private async Task<bool> ExifToolEcrit(List<string> reglages, string source, string sortie, CancellationToken jeton)
    {
        await ExifTool([.. reglages, "-o", sortie, source], jeton);
        return File.Exists(sortie);
    }

    private async Task<string> ExifTool(IEnumerable<string> args, CancellationToken jeton)
    {
        var fichierArgs = Path.Combine(Path.GetTempPath(), $"clean-everything-{Guid.NewGuid():N}.args");
        try
        {
            await File.WriteAllLinesAsync(fichierArgs, args, new UTF8Encoding(false), jeton);
            var sortie = new StringBuilder();
            await Lancer(Exiftool!, ["-charset", "filename=utf8", "-@", fichierArgs], jeton, ligne => sortie.AppendLine(ligne));
            return sortie.ToString();
        }
        finally
        {
            Supprimer(fichierArgs);
        }
    }

    /// <summary>Lance un outil, sans fenêtre, et rend son code de sortie. Arrêté (avec ses enfants) si on annule.</summary>
    private async Task<int> Lancer(string exe, List<string> args, CancellationToken jeton, Action<string>? sortieStandard = null)
    {
        var demarrage = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) demarrage.ArgumentList.Add(a);
        using var p = new Process { StartInfo = demarrage };
        p.OutputDataReceived += (_, d) => { if (d.Data is not null) (sortieStandard ?? journal)(d.Data); };
        p.ErrorDataReceived += (_, d) => { if (d.Data is not null) journal(d.Data); };
        p.Start();
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            await p.WaitForExitAsync(jeton);
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await p.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        if (p.ExitCode != 0) journal($"{Path.GetFileNameWithoutExtension(exe)} s'est arrêté avec le code {p.ExitCode}.");
        return p.ExitCode;
    }

    private static void Supprimer(string fichier)
    {
        try { File.Delete(fichier); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
