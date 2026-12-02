using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using CleanEverything;
using Xunit;

/// <summary>
/// De bout en bout, avec les vrais outils : chaque test fabrique un fichier chargé de métadonnées (GPS, appareil, auteur…),
/// le nettoie, puis relit le résultat avec ExifTool ou ffmpeg. Le contenu (pixels, son, image vidéo) doit être identique.
/// </summary>
public sealed class NettoyageTests : IDisposable
{
    private static readonly string Ffmpeg = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Download Everything", "ffmpeg.exe");
    private static readonly string Gs = Directory.GetFiles(@"C:\Program Files\gs", "gswin64c.exe", SearchOption.AllDirectories).First();
    private static readonly string Exiftool = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        @"..\..\..\..\..\..\outils\tiers\exiftool-13.64_64\exiftool.exe"));

    private readonly DirectoryInfo _dossier = Directory.CreateTempSubdirectory("cl-tests-");
    private readonly StringBuilder _journal = new();
    private readonly Nettoyage _nettoyage;

    public NettoyageTests() => _nettoyage = new Nettoyage(Exiftool, Ffmpeg, Gs, l => { lock (_journal) _journal.AppendLine(l); });

    public void Dispose()
    {
        try { _dossier.Delete(true); } catch (IOException) { }
    }

    private string Chemin(string nom) => Path.Combine(_dossier.FullName, nom);

    private static string Lancer(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
                                              StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var sortie = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return sortie.Result + err;
    }

    private static string Ff(params string[] args) => Lancer(Ffmpeg, ["-hide_banner", "-y", .. args]);

    /// <summary>Toutes les métadonnées lues par ExifTool, une par ligne « Groupe:Nom: valeur ».</summary>
    private static string Lire(string fichier)
    {
        var args = Path.GetTempFileName();
        File.WriteAllLines(args, ["-a", "-G1", "-s", fichier], new UTF8Encoding(false));
        try { return Lancer(Exiftool, "-charset", "filename=utf8", "-@", args); }
        finally { File.Delete(args); }
    }

    private static void Ecrire(string fichier, params string[] etiquettes)
    {
        var args = Path.GetTempFileName();
        File.WriteAllLines(args, [.. etiquettes, "-overwrite_original", fichier], new UTF8Encoding(false));
        try { Lancer(Exiftool, "-charset", "filename=utf8", "-@", args); }
        finally { File.Delete(args); }
    }

    /// <summary>L'empreinte du contenu décodé (pixels ou échantillons) : identique si rien n'a été réencodé.</summary>
    private static string Contenu(string fichier, string flux = "0") =>
        Ff("-v", "error", "-i", fichier, "-map", flux, "-f", "md5", "-").Trim();

    private async Task<string> Nettoyer(string source, Mode mode = Mode.Raisonnable)
    {
        var r = await _nettoyage.Nettoyer(source, mode, CancellationToken.None);
        Assert.True(r.Issue == Issue.Nettoye, _journal.ToString());
        return Nettoyage.Ranger(source, r.Sortie!, remplacer: false);
    }

    private string PhotoChargee(string nom = "photo.jpg")
    {
        var src = Chemin(nom);
        Ff("-f", "lavfi", "-i", "testsrc2=size=640x480", "-frames:v", "1", src);
        Ecrire(src, "-GPSLatitude=45.75", "-GPSLatitudeRef=N", "-GPSLongitude=4.85", "-GPSLongitudeRef=E", "-Make=Apple",
               "-Model=iPhone 15", "-SerialNumber=ABC123", "-Artist=Dorian", "-Software=Lightroom", "-DateTimeOriginal=2026:11:29 22:30:00",
               "-Orientation#=6", "-XMP:Creator=Dorian", "-IPTC:By-line=Dorian", "-UserComment=soirée privée");
        return src;
    }

    // ------------------------------------------------------------------ photos

    [Fact]
    public async Task Photo_raisonnable_garde_la_date_et_l_orientation()
    {
        var src = PhotoChargee();
        var avant = Contenu(src);
        var propre = await Nettoyer(src);
        Assert.EndsWith("photo_propre.jpg", propre);
        var meta = Lire(propre);
        foreach (var parti in new[] { "GPS", "Apple", "iPhone", "ABC123", "Dorian", "Lightroom", "soirée" })
            Assert.DoesNotContain(parti, meta);
        Assert.Contains("2026:11:29 22:30:00", meta);
        Assert.Contains("Rotate 90 CW", meta);
        Assert.Equal(avant, Contenu(propre));            // pixels identiques : rien n'a été réencodé
        Assert.Contains("iPhone", Lire(src));            // l'original n'a pas bougé
    }

    [Fact]
    public async Task Photo_totale_ne_garde_que_l_orientation()
    {
        var meta = Lire(await Nettoyer(PhotoChargee(), Mode.Total));
        Assert.DoesNotContain("2026:11:29", meta);
        Assert.DoesNotContain("GPS", meta);
        Assert.Contains("Rotate 90 CW", meta);
    }

    [Fact]
    public async Task Nom_accentue()
    {
        var meta = Lire(await Nettoyer(PhotoChargee("été à Lyon.jpg")));
        Assert.DoesNotContain("GPS", meta);
        Assert.True(File.Exists(Chemin("été à Lyon_propre.jpg")));
    }

    [Fact]
    public async Task PNG_sans_ses_textes()
    {
        var src = Chemin("capture.png");
        Ff("-f", "lavfi", "-i", "testsrc2=size=320x240", "-frames:v", "1", src);
        Ecrire(src, "-PNG:Author=Dorian", "-PNG:Software=Snipping", "-XMP:Creator=Dorian");
        Assert.Contains("Dorian", Lire(src));
        var propre = await Nettoyer(src);
        Assert.DoesNotContain("Dorian", Lire(propre));
        Assert.Equal(Contenu(src), Contenu(propre));
    }

    [Fact]
    public async Task Inspection_en_mots_simples()
    {
        var src = PhotoChargee();
        var trouve = await _nettoyage.Inspecter([src], Mode.Raisonnable, CancellationToken.None);
        Assert.Equal(["GPS", "appareil", "n° de série", "auteur", "logiciel", "commentaire"], trouve[src]);
        var total = await _nettoyage.Inspecter([src], Mode.Total, CancellationToken.None);
        Assert.Contains("date", total[src]);
    }

    [Fact]
    public async Task Inspection_du_commentaire_d_un_MP3_puis_plus_rien()
    {
        // Le commentaire d'un MP3 s'appelle « Comment-und » chez ExifTool : il était passé inaperçu au premier essai.
        var src = Chemin("démo.mp3");
        Ff("-f", "lavfi", "-i", "sine=d=1", "-metadata", "artist=Moi", "-metadata", "comment=enregistré chez moi", src);
        var avant = await _nettoyage.Inspecter([src], Mode.Raisonnable, CancellationToken.None);
        Assert.Equal(["logiciel", "commentaire"], avant[src]);
        var propre = await Nettoyer(src);
        var apres = await _nettoyage.Inspecter([propre], Mode.Raisonnable, CancellationToken.None);
        Assert.Empty(apres[propre]);
    }

    // ------------------------------------------------------------ vidéos, sons

    [Fact]
    public async Task Video_de_telephone_sans_position()
    {
        var src = Chemin("video.mp4");
        Ff("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=1", "-c:v", "libx264",
           "-metadata", "location=+45.7500+004.8500/", "-metadata", "make=Apple", "-metadata", "model=iPhone 15", src);
        Ecrire(src, "-Keys:GPSCoordinates=45.75, 4.85", "-UserData:Make=Apple");
        Assert.Contains("GPS", Lire(src));
        var propre = await Nettoyer(src);
        var meta = Lire(propre);
        Assert.DoesNotContain("GPS", meta);
        Assert.DoesNotContain("iPhone", meta);
        Assert.Equal(Contenu(src, "0:v"), Contenu(propre, "0:v"));
    }

    [Fact]
    public async Task Video_mkv_par_ffmpeg()
    {
        var src = Chemin("film.mkv");
        Ff("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=1", "-c:v", "libx264",
           "-metadata", "comment=tourné chez Dorian", "-metadata", "encoded_by=Dorian", src);
        var propre = await Nettoyer(src, Mode.Total);
        var infos = Ff("-i", propre);
        Assert.DoesNotContain("Dorian", infos);
        Assert.Equal(Contenu(src, "0:v"), Contenu(propre, "0:v"));
    }

    [Fact]
    public async Task Musique_raisonnable_garde_titre_et_artiste()
    {
        var src = Chemin("morceau.mp3");
        Ff("-f", "lavfi", "-i", "sine=duration=2", "-c:a", "libmp3lame", "-metadata", "title=Nuit blanche", "-metadata", "artist=BlackBass",
           "-metadata", "comment=enregistré chez Dorian", "-metadata", "encoded_by=Dorian", src);
        var propre = await Nettoyer(src);
        var infos = Ff("-i", propre);
        Assert.Contains("Nuit blanche", infos);
        Assert.Contains("BlackBass", infos);
        Assert.DoesNotContain("Dorian", infos);
        Assert.Equal(Contenu(src), Contenu(propre));
    }

    [Fact]
    public async Task Musique_totale_sans_rien()
    {
        var src = Chemin("vocal.m4a");
        Ff("-f", "lavfi", "-i", "sine=duration=2", "-c:a", "aac", "-metadata", "title=Réunion", "-metadata", "location=+45.75+004.85/", src);
        var propre = await Nettoyer(src, Mode.Total);
        var infos = Ff("-i", propre);
        Assert.DoesNotContain("Réunion", infos);
        Assert.DoesNotContain("+45.75", infos);
    }

    // --------------------------------------------------------------------- PDF

    [Fact]
    public async Task PDF_reecrit_sans_auteur()
    {
        var src = Chemin("devis.pdf");
        Lancer(Gs, "-q", "-dNOPAUSE", "-dBATCH", "-sDEVICE=pdfwrite", "-o", src, "-c",
            "[ /Author (Dorian BOYER) /Title (Devis soirée) /Creator (Word) /DOCINFO pdfmark " +
            "/Helvetica findfont 24 scalefont setfont 72 700 moveto (Devis) show showpage");
        Assert.Contains("Dorian", Lire(src));
        var propre = await Nettoyer(src);
        var meta = Lire(propre);
        Assert.DoesNotContain("Dorian", meta);
        Assert.Contains("Devis", meta);          // le titre reste en mode raisonnable
        Assert.DoesNotContain("Devis", Lire(await Nettoyer(src, Mode.Total)).Replace("devis_propre", ""));
    }

    // ------------------------------------------------------- Office, LibreOffice

    private string Docx()
    {
        var src = Chemin("lettre.docx");
        using (var zip = ZipFile.Open(src, ZipArchiveMode.Create))
        {
            void Partie(string nom, string texte) { using var w = new StreamWriter(zip.CreateEntry(nom).Open(), new UTF8Encoding(false)); w.Write(texte); }
            Partie("[Content_Types].xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/><Override PartName="/docProps/app.xml" ContentType="application/vnd.openxmlformats-officedocument.extended-properties+xml"/></Types>""");
            Partie("_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" Target="docProps/app.xml"/></Relationships>""");
            Partie("word/document.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:ins w:id="1" w:author="Dorian BOYER" w:date="2026-11-29T22:00:00Z"><w:r><w:t>Bonjour</w:t></w:r></w:ins></w:p></w:body></w:document>""");
            Partie("docProps/core.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><dc:title>Lettre</dc:title><dc:creator>Dorian BOYER</dc:creator><cp:lastModifiedBy>Dorian BOYER</cp:lastModifiedBy><cp:keywords>secret</cp:keywords><dcterms:created xsi:type="dcterms:W3CDTF">2026-11-29T22:00:00Z</dcterms:created></cp:coreProperties>""");
            Partie("docProps/app.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties"><Application>Microsoft Office Word</Application><Company>BlackBass Events</Company><Manager>Dorian</Manager></Properties>""");
        }
        return src;
    }

    [Fact]
    public async Task Word_sans_auteur_ni_entreprise()
    {
        var src = Docx();
        Assert.Contains("BlackBass", Lire(src));
        var propre = await Nettoyer(src);
        var meta = Lire(propre);
        Assert.DoesNotContain("Dorian", meta);
        Assert.DoesNotContain("BlackBass", meta);
        Assert.DoesNotContain("secret", meta);
        Assert.Contains("Lettre", meta);                 // le titre reste en mode raisonnable
        using var zip = ZipFile.OpenRead(propre);
        using var doc = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
        var texte = doc.ReadToEnd();
        Assert.Contains("Bonjour", texte);               // le texte et la modification suivie restent…
        Assert.DoesNotContain("Dorian", texte);          // …sans le nom de qui l'a faite
    }

    [Fact]
    public async Task LibreOffice_sans_auteur()
    {
        var src = Chemin("tableau.ods");
        using (var zip = ZipFile.Open(src, ZipArchiveMode.Create))
        {
            void Partie(string nom, string texte, CompressionLevel n = CompressionLevel.Optimal) { using var w = new StreamWriter(zip.CreateEntry(nom, n).Open(), new UTF8Encoding(false)); w.Write(texte); }
            Partie("mimetype", "application/vnd.oasis.opendocument.spreadsheet", CompressionLevel.NoCompression);
            Partie("META-INF/manifest.xml", """<?xml version="1.0" encoding="UTF-8"?><manifest:manifest xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0" manifest:version="1.2"><manifest:file-entry manifest:full-path="/" manifest:media-type="application/vnd.oasis.opendocument.spreadsheet"/></manifest:manifest>""");
            Partie("meta.xml", """<?xml version="1.0" encoding="UTF-8"?><office:document-meta xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:meta="urn:oasis:names:tc:opendocument:xmlns:meta:1.0" xmlns:dc="http://purl.org/dc/elements/1.1/" office:version="1.2"><office:meta><meta:initial-creator>Dorian BOYER</meta:initial-creator><dc:creator>Dorian BOYER</dc:creator><meta:generator>LibreOffice/24.8</meta:generator><dc:title>Budget</dc:title><meta:user-defined meta:name="Client">BlackBass</meta:user-defined></office:meta></office:document-meta>""");
            Partie("content.xml", """<?xml version="1.0" encoding="UTF-8"?><office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" office:version="1.2"><office:body><office:spreadsheet/></office:body></office:document-content>""");
        }
        var propre = await Nettoyer(src);
        var meta = Lire(propre);
        Assert.DoesNotContain("Dorian", meta);
        Assert.DoesNotContain("BlackBass", meta);
        Assert.DoesNotContain("LibreOffice", meta);
        using var lu = ZipFile.OpenRead(propre);
        Assert.Equal("mimetype", lu.Entries[0].FullName);   // en tête, comme le veut le format
    }

    [Fact]
    public async Task Vieux_Word_pas_pris_en_charge()
    {
        var src = Chemin("vieux.doc");
        File.WriteAllBytes(src, [0xD0, 0xCF, 0x11, 0xE0]);
        var r = await _nettoyage.Nettoyer(src, Mode.Raisonnable, CancellationToken.None);
        Assert.Equal(Issue.NonPrisEnCharge, r.Issue);
        Assert.Single(Directory.GetFiles(_dossier.FullName));
    }

    // ----------------------------------------------------------- rangement

    [Fact]
    public async Task Remplacer_met_l_original_a_la_corbeille()
    {
        var src = PhotoChargee("a-remplacer.jpg");
        var r = await _nettoyage.Nettoyer(src, Mode.Raisonnable, CancellationToken.None);
        var final = Nettoyage.Ranger(src, r.Sortie!, remplacer: true);
        Assert.Equal(src, final);
        Assert.DoesNotContain("iPhone", Lire(final));
        Assert.Single(Directory.GetFiles(_dossier.FullName));
    }

    [Theory]
    [InlineData("photo_propre.jpg", true)]
    [InlineData("photo_propre (2).jpg", true)]
    [InlineData("propre.jpg", false)]
    [InlineData("photo.jpg", false)]
    public void Reconnait_ce_qu_elle_a_deja_sorti(string nom, bool attendu) => Assert.Equal(attendu, Nettoyage.DejaSorti(nom));
}
