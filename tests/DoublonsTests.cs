using System.Diagnostics;
using System.IO;
using CleanEverything;
using Xunit;

/// <summary>La recherche de doublons, sur de vrais fichiers fabriqués pour l'occasion.</summary>
public sealed class DoublonsTests : IDisposable
{
    private static readonly string Ffmpeg = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Download Everything", "ffmpeg.exe");

    private readonly DirectoryInfo _dossier = Directory.CreateTempSubdirectory("cl-doublons-");

    public void Dispose()
    {
        try { _dossier.Delete(true); } catch (IOException) { }
    }

    private string Chemin(string relatif)
    {
        var chemin = Path.Combine(_dossier.FullName, relatif);
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        return chemin;
    }

    private string Ecrire(string relatif, byte[] contenu)
    {
        var chemin = Chemin(relatif);
        File.WriteAllBytes(chemin, contenu);
        return chemin;
    }

    private static byte[] Hasard(int taille, int graine)
    {
        var o = new byte[taille];
        new Random(graine).NextBytes(o);
        return o;
    }

    private static void Ff(params string[] args)
    {
        var psi = new ProcessStartInfo(Ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in (string[])["-hide_banner", "-y", .. args]) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardError.ReadToEnd();
        p.WaitForExit();
    }

    private List<Groupe> Identiques() =>
        Doublons.Identiques(Doublons.Explorer([_dossier.FullName], _ => { }, CancellationToken.None), _ => { }, CancellationToken.None);

    [Fact]
    public void Trouve_les_copies_et_propose_de_garder_l_original()
    {
        var gros = Hasard(300_000, 1);
        var original = Ecrire(@"Photos\soirée.mov", gros);
        File.SetLastWriteTime(original, new DateTime(2026, 1, 1));
        Ecrire(@"Téléchargements\soirée.mov", gros);
        Ecrire(@"Photos\soirée - Copie.mov", gros);

        var groupes = Identiques();
        var g = Assert.Single(groupes);
        Assert.Equal(3, g.Fichiers.Count);
        Assert.Equal(original, g.Fichiers[g.AGarder].Chemin);
        Assert.Equal(600_000, g.Recuperable);
    }

    [Fact]
    public void Meme_taille_mais_contenu_different_ne_sont_pas_des_doublons()
    {
        var a = Hasard(200_000, 2);
        var b = (byte[])a.Clone();
        b[^1] ^= 0xFF;                       // même début (64 Ko), fin différente
        Ecrire("a.bin", a);
        Ecrire("b.bin", b);
        Ecrire("c.bin", Hasard(200_000, 3)); // même taille, tout différent
        Ecrire("petit1.txt", Hasard(5000, 4));
        Ecrire("petit2.txt", Hasard(5000, 5));
        Assert.Empty(Identiques());
    }

    [Fact]
    public void Petits_fichiers_identiques()
    {
        var p = Hasard(5000, 6);
        Ecrire("un.txt", p);
        Ecrire(@"sous\deux.txt", p);
        Ecrire("minuscule1.txt", [1, 2, 3]);  // sous le kilo-octet : ignorés
        Ecrire("minuscule2.txt", [1, 2, 3]);
        var g = Assert.Single(Identiques());
        Assert.Equal(2, g.Fichiers.Count);
    }

    [Fact]
    public void Dossiers_systeme_et_de_developpement_ignores()
    {
        var p = Hasard(10_000, 7);
        Ecrire(@"projet\node_modules\lib.js", p);
        Ecrire(@"projet\.git\objet", p);
        Ecrire(@"AppData\Local\cache.bin", p);
        Ecrire(@"projet\lib.js", p);
        Assert.Empty(Identiques());
    }

    [Fact]
    public void Fichier_cache_ignore()
    {
        var p = Hasard(10_000, 8);
        Ecrire("visible.bin", p);
        var cache = Ecrire("cache.bin", p);
        File.SetAttributes(cache, FileAttributes.Hidden);
        Assert.Empty(Identiques());
    }

    // -------------------------------------------------------------- photos

    [Fact]
    public void Photos_semblables_reunies_la_plus_grande_proposee()
    {
        var originale = Chemin(@"Photos\IMG_0001.jpg");
        Ff("-f", "lavfi", "-i", "testsrc2=size=1600x1200", "-frames:v", "1", "-q:v", "2", originale);
        // La version WhatsApp : réduite et plus compressée.
        Ff("-i", originale, "-vf", "scale=800:600", "-q:v", "12", Chemin(@"WhatsApp\IMG-20261129-WA0001.jpg"));
        // Une version en PNG, légèrement recadrée.
        Ff("-i", originale, "-vf", "crop=1580:1185:10:8,scale=1024:-1", Chemin(@"Export\soirée.png"));
        // Une photo sans rapport.
        Ff("-f", "lavfi", "-i", "mandelbrot=size=1600x1200", "-frames:v", "1", Chemin(@"Photos\autre.jpg"));

        var fichiers = Doublons.Explorer([_dossier.FullName], _ => { }, CancellationToken.None);
        var g = Assert.Single(Doublons.Semblables(fichiers, _ => { }, CancellationToken.None));
        Assert.Equal(3, g.Fichiers.Count);
        Assert.Equal(originale, g.Fichiers[g.AGarder].Chemin);
        Assert.Equal((1600, 1200), (g.Fichiers[g.AGarder].Largeur, g.Fichiers[g.AGarder].Hauteur));
    }

    [Fact]
    public void Grand_menage_copies_exactes_puis_photos_semblables_sans_doublon_de_proposition()
    {
        var originale = Chemin(@"Photos\IMG_0001.jpg");
        Ff("-f", "lavfi", "-i", "testsrc2=size=1600x1200", "-frames:v", "1", "-q:v", "2", originale);
        var copie = Chemin(@"Téléchargements\IMG_0001.jpg");
        File.Copy(originale, copie);
        var whatsapp = Chemin(@"WhatsApp\IMG-WA0001.jpg");
        Ff("-i", originale, "-vf", "scale=800:600", "-q:v", "12", whatsapp);
        var document = Hasard(50_000, 11);
        Ecrire(@"Documents\facture.pdf", document);
        Ecrire(@"Téléchargements\facture (1).pdf", document);

        var groupes = Doublons.Tout(Doublons.Explorer([_dossier.FullName], _ => { }, CancellationToken.None), _ => { }, CancellationToken.None);

        Assert.Equal(3, groupes.Count);   // la photo copiée, la facture copiée, la photo et sa version WhatsApp
        var semblable = Assert.Single(groupes, g => g.Semblables);
        Assert.Equal([originale, whatsapp], semblable.Fichiers.Select(f => f.Chemin).Order());
        // Chaque fichier n'est proposé qu'une fois à la corbeille.
        var aJeter = groupes.SelectMany(g => g.Fichiers.Where((_, i) => i != g.AGarder)).Select(f => f.Chemin).ToList();
        Assert.Equal(aJeter.Count, aJeter.Distinct().Count());
        Assert.DoesNotContain(originale, aJeter);
        Assert.Contains(copie, aJeter);
        Assert.Contains(whatsapp, aJeter);
    }

    [Fact]
    public void Photo_tournee_par_l_EXIF_reconnue()
    {
        var droite = Chemin("droite.jpg");
        Ff("-f", "lavfi", "-i", "testsrc2=size=1200x900", "-frames:v", "1", droite);
        // Les pixels tournés d'un quart de tour à gauche, et une étiquette EXIF qui dit de les remettre droits.
        var couchee = Chemin("couchee.jpg");
        Ff("-i", droite, "-vf", "transpose=2", couchee);
        var exiftool = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\..\outils\tiers\exiftool-13.64_64\exiftool.exe"));
        using (var p = Process.Start(new ProcessStartInfo(exiftool, ["-Orientation#=6", "-overwrite_original", couchee]) { UseShellExecute = false, RedirectStandardOutput = true }))
            p!.WaitForExit();

        var a = Doublons.EmpreinteDePhoto(droite)!.Value;
        var b = Doublons.EmpreinteDePhoto(couchee)!.Value;
        Assert.True(System.Numerics.BitOperations.PopCount(a.Empreinte ^ b.Empreinte) <= Doublons.EcartMaximal);
        Assert.Equal((1200, 900), (b.Largeur, b.Hauteur));
    }

    [Fact]
    public void Corbeille_par_lot()
    {
        var a = Ecrire("élève.bin", Hasard(2000, 9));
        var b = Ecrire(@"sous dossier\copie (1).bin", Hasard(2000, 9));
        var garde = Ecrire("garde.bin", Hasard(2000, 9));
        var restes = Corbeille.Jeter([a, b, Chemin("n'existe pas.bin")]);
        Assert.Empty(restes);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        Assert.True(File.Exists(garde));
    }

    [Fact]
    public void Corbeille_qui_va_deborder_prevenue_avant()
    {
        const long Go = 1L << 30;
        var etats = new Dictionary<string, Corbeille.EtatCorbeille>
        {
            [@"C:\"] = new(@"C:\", 23 * Go, 26 * Go, false),   // le cas du 03/12/2026 : 23 Go dedans, 26 au plus
            [@"D:\"] = new(@"D:\", 1 * Go, 50 * Go, false),
            [@"E:\"] = new(@"E:\", 0, 10 * Go, true),
        };
        Corbeille.EtatCorbeille? Etat(string d) => etats.GetValueOrDefault(d);

        // Tient dans la corbeille : rien à dire.
        Assert.Empty(Corbeille.Avertissements([(@"C:\a.mp3", 2 * Go), (@"D:\b.mp3", 40 * Go)], Etat));

        // Déborde : on dit combien de ce qu'elle contient déjà sera perdu.
        var c = Assert.Single(Corbeille.Avertissements([(@"c:\Musique\a.mp3", 20 * Go), (@"C:\b.mp3", 6 * Go), (@"D:\b.mp3", Go)], Etat));
        Assert.Contains("C:", c);
        Assert.Contains("26,0 Go", c);
        Assert.Contains("23,0 Go", c);
        Assert.Contains("23,0 Go de ce qu'elle contient déjà", c);

        // Plus gros que la corbeille elle-même, et corbeille réglée pour effacer directement.
        var deux = Corbeille.Avertissements([(@"D:\film.mkv", 60 * Go), (@"E:\x.txt", 10)], Etat);
        Assert.Equal(2, deux.Count);
        Assert.Contains("une partie de ces fichiers", deux[0]);
        Assert.Contains("pas récupérables", deux[1]);

        // Disque inconnu (réseau, clé retirée) : on ne bloque pas.
        Assert.Empty(Corbeille.Avertissements([(@"Z:\a.bin", 99 * Go)], Etat));
    }

    [Fact]
    public void Etat_reel_de_la_corbeille_du_disque_systeme()
    {
        var e = Corbeille.Etat(Path.GetTempPath());
        Assert.NotNull(e);
        Assert.True(e.Occupe >= 0);
        Assert.True(e.Maximum is -1 or > 0);
    }

    [Theory]
    [InlineData(@"C:\Photos\a.jpg", @"C:\Users\d\Downloads\a.jpg", 0)]
    [InlineData(@"C:\Photos\a - Copie.jpg", @"C:\Photos\a.jpg", 1)]
    public void Choix_de_l_original(string premier, string second, int attendu)
    {
        var date = new DateTime(2026, 1, 1);
        Assert.Equal(attendu, Doublons.ChoisirLOriginal([new Fichier(premier, 10, date), new Fichier(second, 10, date)]));
    }
}
