using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;

namespace CleanEverything;

public partial class FenetrePrincipale : Window
{
    // Métadonnées
    private readonly ObservableCollection<ElementMeta> _elements = new();
    private Nettoyage? _nettoyage;
    private bool _inspectionEnCours;
    private string? _dernierResultat;

    // Doublons
    private readonly ObservableCollection<string> _dossiers = new();
    private readonly ObservableCollection<object> _affichage = new();
    private List<GroupeAffiche> _groupes = [];
    private bool _rechercheFaite;

    // Commun
    private bool _pret;
    private CancellationTokenSource? _arret;
    private bool _fermerApres;
    private bool _resultatMetaVisible;

    // Avancement d'un travail de fond, relu à intervalle régulier pour ne pas inonder la fenêtre de mises à jour.
    private volatile string _etatDeFond = "";
    private double _partDeFond = -1;
    private readonly DispatcherTimer _minuterie = new() { Interval = TimeSpan.FromMilliseconds(150) };

    public FenetrePrincipale()
    {
        InitializeComponent();
        LogoPlaque.Source = Logo.Charger("icone.ico", 24);
        Liste.ItemsSource = _elements;
        ListeDossiers.ItemsSource = _dossiers;
        ListeGroupes.ItemsSource = _affichage;
        _elements.CollectionChanged += (_, _) => Rafraichir();
        _dossiers.CollectionChanged += (_, _) => Rafraichir();
        _minuterie.Tick += (_, _) => MontrerLAvancementDeFond();
        SizeChanged += (_, _) => TenirDansLEcran();

        var version = typeof(FenetrePrincipale).Assembly.GetName().Version;
        TexteVersion.Text = version is null ? "" : $"v{version.Major}.{version.Minor}";
        ChangerDeNiveau(this, new RoutedEventArgs());
        ChangerDeRecherche(this, new RoutedEventArgs());

        // Des fichiers lâchés sur l'icône de l'exe (ou passés par « Ouvrir avec ») arrivent directement dans la liste.
        // « --doublons dossier… » ouvre directement la recherche de doublons sur ces dossiers (pour un raccourci).
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToList();
        if (arguments.FirstOrDefault() is "--doublons")
        {
            OngletDoublons.IsChecked = true;
            foreach (var d in arguments.Skip(1).Where(Directory.Exists)) AjouterUnDossier(d);
        }
        else
        {
            Ajouter(arguments);
        }

        Loaded += async (_, _) => await PreparerLesOutils();
        Rafraichir();
    }

    /// <summary>La barre de titre prend la couleur du fond, comme dans Download Everything.</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var poignee = new WindowInteropHelper(this).Handle;
        // Couleurs au format de Windows, 0x00BBVVRR. Sans effet avant Windows 11, où la barre reste sombre standard.
        var fond = 0x00141414;
        var texte = 0x00A3A3A3;
        var sombre = 1;
        _ = DwmSetWindowAttribute(poignee, 35, ref fond, sizeof(int));     // DWMWA_CAPTION_COLOR
        _ = DwmSetWindowAttribute(poignee, 36, ref texte, sizeof(int));    // DWMWA_TEXT_COLOR
        _ = DwmSetWindowAttribute(poignee, 20, ref sombre, sizeof(int));   // DWMWA_USE_IMMERSIVE_DARK_MODE
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr fenetre, int attribut, ref int valeur, int taille);

    private bool SurLesMetadonnees => OngletMeta.IsChecked == true;
    private Mode NiveauChoisi => ChoixTotal.IsChecked == true ? Mode.Total : Mode.Raisonnable;

    // ---------------------------------------------------------------- outils

    private async Task PreparerLesOutils()
    {
        string? exiftool = Outils.TrouverExiftool(), ffmpeg = Outils.TrouverFfmpeg(), gs = Outils.TrouverGhostscript();
        if (exiftool is null || ffmpeg is null || gs is null)
        {
            // Premier lancement sur un poste qui n'a pas tout : ce que l'exécutable transporte est déposé dans le profil.
            TexteEtat.Text = "Préparation au premier lancement…";
            Barre.IsIndeterminate = true;
            await Task.Run(Outils.Deployer);
            Barre.IsIndeterminate = false;
            exiftool = Outils.TrouverExiftool();
            ffmpeg = Outils.TrouverFfmpeg();
            gs = Outils.TrouverGhostscript();
        }
        _nettoyage = new Nettoyage(exiftool, ffmpeg, gs, ligne => Dispatcher.InvokeAsync(() => Ecrire(ligne)));

        var manque = new List<string>();
        if (exiftool is null) manque.Add("ExifTool (photos, vidéos, et la lecture de ce que disent les fichiers)");
        if (ffmpeg is null) manque.Add("ffmpeg (musiques, vidéos MKV, AVI…)");
        if (gs is null) manque.Add("Ghostscript (PDF)");
        Bandeau.Visibility = manque.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        TexteBandeau.Text = $"Introuvable sur ce poste : {string.Join(", ", manque)}. Ces fichiers-là seront laissés de côté.";
        TexteEtat.Text = "Prêt";
        _pret = true;
        Rafraichir();
        InspecterEnAttente();
    }

    // ------------------------------------------------------------ onglets

    private void ChangerDOnglet(object sender, RoutedEventArgs e)
    {
        if (PanneauMeta is null) return;   // pendant la construction de la fenêtre
        TexteOnglet.Text = SurLesMetadonnees
            ? "Enlever le GPS, l'appareil, l'auteur… des fichiers"
            : "Trouver les fichiers en double, et faire de la place";
        if (_pret) TexteEtat.Text = "Prêt";
        Rafraichir();
    }

    /// <summary>Met chaque commande dans l'état qui convient, selon l'onglet et selon qu'un travail est en cours.</summary>
    private void Rafraichir()
    {
        if (PanneauMeta is null) return;
        var libre = _arret is null;
        var meta = SurLesMetadonnees;

        PanneauMeta.Visibility = meta ? Visibility.Visible : Visibility.Collapsed;
        PanneauDoublons.Visibility = meta ? Visibility.Collapsed : Visibility.Visible;
        ResultatMeta.Visibility = meta && _resultatMetaVisible ? Visibility.Visible : Visibility.Collapsed;
        ResultatDoublons.Visibility = !meta && _rechercheFaite ? Visibility.Visible : Visibility.Collapsed;

        var vide = _elements.Count == 0;
        ZoneVide.Visibility = vide ? Visibility.Visible : Visibility.Collapsed;
        ZoneListe.Visibility = vide ? Visibility.Collapsed : Visibility.Visible;
        BoutonAjouter.IsEnabled = libre;
        BoutonVider.IsEnabled = libre && !vide;

        var sansDossier = _dossiers.Count == 0;
        ZoneDossiersVide.Visibility = sansDossier ? Visibility.Visible : Visibility.Collapsed;
        ListeDossiers.Visibility = sansDossier ? Visibility.Collapsed : Visibility.Visible;
        BoutonAjouterDossier.IsEnabled = libre;
        BoutonToutLePc.IsEnabled = libre;
        BoutonViderDossiers.IsEnabled = libre && !sansDossier;

        RadioButton[] touches = [OngletMeta, OngletDoublons, ChoixRaisonnable, ChoixTotal, ChoixGarder, ChoixRemplacer, ChoixTout, ChoixIdentiques, ChoixSemblables];
        foreach (var touche in touches)
        {
            touche.IsEnabled = libre;
            touche.Opacity = libre ? 1 : 0.5;
        }

        BoutonLancer.Content = !libre ? "A_rrêter" : meta ? "_Nettoyer" : "_Chercher";
        BoutonLancer.IsEnabled = !libre || (_pret && (meta ? _elements.Any(v => !v.Fait) : !sansDossier));
        MettreAJourLeBilan();
    }

    private void SurvolerAvecUnDepot(object sender, DragEventArgs e)
    {
        e.Effects = _arret is null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void RecevoirUnDepot(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_arret is not null || e.Data.GetData(DataFormats.FileDrop) is not string[] chemins) return;
        if (SurLesMetadonnees)
        {
            Ajouter(chemins);
            return;
        }
        // Côté doublons, on dépose des dossiers. Un fichier déposé vaut pour son dossier.
        foreach (var chemin in chemins)
        {
            if (Directory.Exists(chemin)) AjouterUnDossier(chemin);
            else if (File.Exists(chemin) && Path.GetDirectoryName(chemin) is { } dossier) AjouterUnDossier(dossier);
        }
    }

    // ============================================================ MÉTADONNÉES

    private void Ajouter(IEnumerable<string> chemins)
    {
        foreach (var chemin in chemins)
        {
            if (Directory.Exists(chemin))
            {
                try
                {
                    // Tout le dossier, sous-dossiers compris, sauf ce que l'appli ne sait pas nettoyer, ce qu'elle a déjà
                    // produit (« _propre ») et les fichiers provisoires d'un nettoyage en cours.
                    var contenu = Directory.EnumerateFiles(chemin, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                        .Where(f => !f.Contains(".partiel", StringComparison.OrdinalIgnoreCase) && !Nettoyage.DejaSorti(f)
                                    && Nettoyage.Reconnaitre(f) is not Sorte.Inconnue)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var fichier in contenu) AjouterUnFichier(fichier);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Dossier illisible, il n'apporte rien.
                }
            }
            else if (File.Exists(chemin))
            {
                AjouterUnFichier(chemin);
            }
        }
        InspecterEnAttente();
    }

    private void AjouterUnFichier(string chemin)
    {
        if (_elements.Any(v => string.Equals(v.Chemin, chemin, StringComparison.OrdinalIgnoreCase))) return;
        _elements.Add(new ElementMeta(chemin));
    }

    private void ChoisirDesFichiers(object sender, RoutedEventArgs e)
    {
        var dialogue = new Microsoft.Win32.OpenFileDialog { Title = "Choisir des fichiers à nettoyer", Multiselect = true, Filter = "Tous les fichiers|*.*" };
        if (dialogue.ShowDialog(this) == true) Ajouter(dialogue.FileNames);
    }

    private void ViderLaListe(object sender, RoutedEventArgs e)
    {
        _elements.Clear();
        _resultatMetaVisible = false;
        if (_pret) TexteEtat.Text = "Prêt";
        Rafraichir();
    }

    /// <summary>
    /// Lit, par lots, ce que disent les fichiers pas encore lus (colonne du milieu). Tourne en fond pendant qu'on
    /// continue d'ajouter des fichiers ; un seul passage à la fois.
    /// </summary>
    private async void InspecterEnAttente()
    {
        if (_inspectionEnCours || _nettoyage is null) return;
        _inspectionEnCours = true;
        try
        {
            while (true)
            {
                var lot = _elements.Where(v => !v.Fait && v.Trouve == "…").Take(100).ToList();
                if (lot.Count == 0) break;
                if (_nettoyage.Exiftool is null)
                {
                    foreach (var v in lot) v.Trouve = "";
                    continue;
                }
                var mode = NiveauChoisi;
                var lu = await Lire(lot.Select(v => v.Chemin).ToList(), mode);
                // Le niveau a changé pendant la lecture : les fichiers sont repassés à « … », la boucle les relira.
                if (mode != NiveauChoisi) continue;
                foreach (var v in lot.Where(v => v.Trouve == "…"))
                    v.Trouve = lu.TryGetValue(v.Chemin, out var c) ? (c.Count == 0 ? "rien de personnel" : string.Join(" · ", c)) : "";
            }
        }
        finally
        {
            _inspectionEnCours = false;
        }
    }

    private async Task<Dictionary<string, List<string>>> Lire(IReadOnlyList<string> chemins, Mode mode)
    {
        try
        {
            return await _nettoyage!.Inspecter(chemins, mode, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
        {
            Ecrire($"Lecture impossible : {e.Message}");
            return new Dictionary<string, List<string>>();
        }
    }

    private void ChangerDeNiveau(object sender, RoutedEventArgs e)
    {
        if (TexteNiveau is null) return;   // pendant la construction de la fenêtre
        TexteNiveau.Text = NiveauChoisi == Mode.Total
            ? "Tout ce qui peut partir part. Les photos ne gardent que leur orientation et leurs couleurs."
            : "GPS, appareil, auteur, logiciel, commentaires. Garde la date des photos et les titres des musiques.";
        // Ce qui est « personnel » dépend du niveau : tout est relu, et les fichiers déjà nettoyés peuvent l'être à nouveau.
        foreach (var v in _elements)
        {
            if (v.Sortie is not null && File.Exists(v.Chemin))
            {
                v.Fait = false;
                v.Sortie = null;
                v.Marquer("en attente", Teintes.Douce);
            }
            if (!v.Fait) v.Trouve = "…";
        }
        Rafraichir();
        InspecterEnAttente();
    }

    private void ChangerOriginaux(object sender, RoutedEventArgs e)
    {
        if (TexteOriginaux is null) return;
        TexteOriginaux.Text = ChoixRemplacer.IsChecked == true
            ? "Le fichier propre prend sa place, l'original part à la corbeille"
            : "Une copie propre arrive à côté, « nom_propre »";
    }

    private async Task Nettoyer(CancellationToken jeton)
    {
        var aFaire = _elements.Where(v => !v.Fait).ToList();
        var mode = NiveauChoisi;
        var remplacer = ChoixRemplacer.IsChecked == true;
        _resultatMetaVisible = false;
        _dernierResultat = null;
        Rafraichir();

        int nettoyes = 0, ignores = 0, rates = 0;
        var arrete = false;
        var faits = new List<ElementMeta>();
        for (var rang = 0; rang < aFaire.Count; rang++)
        {
            var v = aFaire[rang];
            v.Marquer("en cours", Teintes.Signal);
            TexteEtat.Text = aFaire.Count > 1 ? $"{rang + 1} / {aFaire.Count} · {v.Nom}" : v.Nom;
            Barre.IsIndeterminate = aFaire.Count == 1;
            Barre.Value = 100.0 * rang / aFaire.Count;
            BarreDesTaches.ProgressState = TaskbarItemProgressState.Normal;
            BarreDesTaches.ProgressValue = (double)rang / aFaire.Count;

            Resultat resultat;
            try
            {
                resultat = await _nettoyage!.Nettoyer(v.Chemin, mode, jeton);
            }
            catch (OperationCanceledException)
            {
                v.Marquer("en attente", Teintes.Douce);
                arrete = true;
                break;
            }

            switch (resultat.Issue)
            {
                case Issue.Nettoye:
                    try
                    {
                        v.Sortie = Nettoyage.Ranger(v.Chemin, resultat.Sortie!, remplacer);
                        v.Fait = true;
                        v.Marquer("nettoyé", Teintes.Reussite);
                        _dernierResultat = v.Sortie;
                        faits.Add(v);
                        nettoyes++;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Ecrire($"Le fichier propre n'a pas pu être rangé : {e.Message}");
                        try { File.Delete(resultat.Sortie!); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        v.Marquer("échec", Teintes.Alerte);
                        rates++;
                    }
                    break;
                case Issue.NonPrisEnCharge:
                    v.Fait = true;
                    v.Marquer("non pris en charge", Teintes.Douce);
                    ignores++;
                    break;
                default:
                    v.Marquer("échec", Teintes.Alerte);
                    rates++;
                    break;
            }
        }
        Barre.IsIndeterminate = false;

        // La preuve : on relit les fichiers propres, et la colonne dit ce qu'il y reste (le nom du logiciel qui a écrit
        // le fichier, par exemple Ghostscript pour un PDF, n'a rien de personnel et n'est pas compté).
        if (faits.Count > 0 && _nettoyage!.Exiftool is not null)
        {
            TexteEtat.Text = "Vérification…";
            foreach (var lot in faits.Chunk(100))
            {
                var lu = await Lire(lot.Select(v => v.Sortie!).ToList(), mode);
                foreach (var v in lot)
                {
                    var reste = lu.TryGetValue(v.Sortie!, out var c) ? c.Where(x => x != "logiciel").ToList() : null;
                    v.Trouve = reste is null ? "" : reste.Count == 0 ? "plus rien" : "reste : " + string.Join(" · ", reste);
                }
            }
        }

        TexteEtat.Text = arrete ? "Arrêté" : rates == 0 ? "Terminé" : $"Terminé, {rates} en échec";
        if (nettoyes > 0 || ignores > 0)
        {
            var phrase = nettoyes switch
            {
                0 => "Aucun fichier nettoyé",
                1 => "1 fichier nettoyé",
                _ => $"{nettoyes} fichiers nettoyés",
            };
            if (ignores > 0) phrase += $" · {ignores} non pris en charge";
            if (remplacer && nettoyes > 0) phrase += " · originaux à la corbeille";
            TexteResultatMeta.Text = phrase;
            BoutonMontrer.Visibility = _dernierResultat is null ? Visibility.Collapsed : Visibility.Visible;
            _resultatMetaVisible = true;
        }
        // Un échec s'explique dans le journal, il s'ouvre donc de lui-même.
        if (rates > 0) Journal.Visibility = Visibility.Visible;
    }

    private void MontrerLeResultat(object sender, RoutedEventArgs e) => MontrerDansLExplorateur(_dernierResultat);

    // =============================================================== DOUBLONS

    private void AjouterUnDossier(string dossier)
    {
        var plein = Path.GetFullPath(dossier);
        static bool Dans(string enfant, string parent) =>
            enfant.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || enfant.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        if (_dossiers.Any(d => Dans(plein, d))) return;              // déjà couvert
        foreach (var d in _dossiers.Where(d => Dans(d, plein)).ToList()) _dossiers.Remove(d);   // le nouveau les couvre
        _dossiers.Add(plein);
    }

    private void ChoisirUnDossier(object sender, RoutedEventArgs e)
    {
        var dialogue = new Microsoft.Win32.OpenFolderDialog { Title = "Choisir où chercher des doublons", Multiselect = true };
        if (dialogue.ShowDialog(this) != true) return;
        foreach (var d in dialogue.FolderNames) AjouterUnDossier(d);
    }

    private void ChoisirToutLePc(object sender, RoutedEventArgs e)
    {
        _dossiers.Clear();
        foreach (var d in Doublons.Disques()) AjouterUnDossier(d);
    }

    private void ViderLesDossiers(object sender, RoutedEventArgs e) => _dossiers.Clear();

    private void ChangerDeRecherche(object sender, RoutedEventArgs e)
    {
        if (TexteRecherche is null) return;
        TexteRecherche.Text = ChoixSemblables.IsChecked == true
            ? "La même photo réduite, recompressée ou recadrée (WhatsApp, exports…). À regarder avant de jeter."
            : ChoixIdentiques.IsChecked == true
                ? "Exactement le même contenu, quel que soit le nom. Sans risque : une copie reste toujours."
                : "Le grand ménage : les fichiers en double, puis les photos qui se ressemblent.";
    }

    private async Task Chercher(CancellationToken jeton)
    {
        var racines = _dossiers.ToList();
        var semblables = ChoixSemblables.IsChecked == true;
        var tout = ChoixTout.IsChecked == true;
        _rechercheFaite = false;
        _groupes = [];
        _affichage.Clear();
        Rafraichir();

        _etatDeFond = "Inventaire des fichiers…";
        _partDeFond = -1;
        _minuterie.Start();
        try
        {
            var (inventaire, groupes) = await Task.Run(() =>
            {
                var fichiers = Doublons.Explorer(racines, n => _etatDeFond = $"Inventaire · {n:N0} fichiers", jeton);
                if (semblables)
                {
                    var photos = fichiers.Count(f => Doublons.EstUnePhoto(f.Chemin));
                    _etatDeFond = $"Comparaison de {photos:N0} photos…";
                    _partDeFond = 0;
                    return (photos, Doublons.Semblables(fichiers, p => _partDeFond = p, jeton));
                }
                _etatDeFond = tout ? $"Comparaison de {fichiers.Count:N0} fichiers, puis des photos…" : $"Comparaison de {fichiers.Count:N0} fichiers…";
                _partDeFond = 0;
                return (fichiers.Count, tout ? Doublons.Tout(fichiers, p => _partDeFond = p, jeton) : Doublons.Identiques(fichiers, p => _partDeFond = p, jeton));
            }, jeton);

            _groupes = groupes.Select(Afficher).ToList();
            foreach (var g in _groupes)
            {
                _affichage.Add(g);
                foreach (var l in g.Lignes) _affichage.Add(l);
            }
            var recuperable = groupes.Sum(g => g.Recuperable);
            var quoi = semblables ? "photos" : "fichiers";
            TexteResultatDoublons.Text = groupes.Count switch
            {
                0 => $"Aucun doublon parmi {inventaire:N0} {quoi}",
                1 => $"1 groupe parmi {inventaire:N0} {quoi} · {LigneDoublon.Lisible(recuperable)} à récupérer",
                _ => $"{groupes.Count:N0} groupes parmi {inventaire:N0} {quoi} · {LigneDoublon.Lisible(recuperable)} à récupérer",
            };
            ListeGroupes.Visibility = groupes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _rechercheFaite = true;
            TexteEtat.Text = "Terminé";
        }
        catch (OperationCanceledException)
        {
            TexteEtat.Text = "Arrêté";
        }
        finally
        {
            _minuterie.Stop();
        }
    }

    private GroupeAffiche Afficher(Groupe g)
    {
        var titre = g.Semblables
            ? $"{g.Fichiers.Count} PHOTOS SEMBLABLES"
            : $"{g.Fichiers.Count} COPIES IDENTIQUES · {LigneDoublon.Lisible(g.Fichiers[0].Taille).ToUpperInvariant()} CHACUNE";
        var lignes = g.Fichiers.Select((f, i) => new LigneDoublon(f, i == g.AGarder, MettreAJourLeBilan)).ToList();
        return new GroupeAffiche(titre, lignes);
    }

    /// <summary>Ce qui partira à la corbeille : les fichiers décochés des groupes où au moins un fichier reste.</summary>
    private List<LigneDoublon> AJeter() =>
        _groupes.Where(g => g.UnGarde).SelectMany(g => g.Lignes.Where(l => !l.Garder && !l.Parti)).ToList();

    private void MettreAJourLeBilan()
    {
        if (TexteACorbeille is null) return;
        var aJeter = AJeter();
        var sansGarde = _groupes.Count(g => !g.UnGarde && g.Lignes.Any(l => !l.Parti));
        var phrase = aJeter.Count switch
        {
            0 => "Rien de décoché pour l'instant.",
            1 => $"1 fichier décoché partira à la corbeille ({LigneDoublon.Lisible(aJeter[0].Fichier.Taille)}).",
            _ => $"{aJeter.Count:N0} fichiers décochés partiront à la corbeille ({LigneDoublon.Lisible(aJeter.Sum(l => l.Fichier.Taille))}).",
        };
        if (sansGarde > 0)
            phrase += sansGarde == 1 ? " Un groupe n'a plus rien de coché : il sera laissé tel quel." : $" {sansGarde} groupes n'ont plus rien de coché : ils seront laissés tels quels.";
        TexteACorbeille.Text = phrase + " Double-clic sur un fichier pour le voir dans son dossier.";
        BoutonCorbeille.IsEnabled = _arret is null && aJeter.Count > 0;
    }

    private async void MettreALaCorbeille(object sender, RoutedEventArgs e)
    {
        var aJeter = AJeter();
        if (aJeter.Count == 0) return;
        var poids = LigneDoublon.Lisible(aJeter.Sum(l => l.Fichier.Taille));
        var question = aJeter.Count == 1
            ? $"Mettre 1 fichier ({poids}) à la corbeille ?"
            : $"Mettre {aJeter.Count:N0} fichiers ({poids}) à la corbeille ?";
        // La corbeille a une taille limite : la dépasser fait effacer pour de bon, en silence, ce qu'elle contient de plus ancien.
        var avertissements = Corbeille.Avertissements(aJeter.Select(l => (l.Fichier.Chemin, l.Fichier.Taille)), Corbeille.Etat);
        var message = avertissements.Count == 0
            ? question + "\n\nIls restent récupérables depuis la corbeille tant qu'elle n'est pas vidée."
            : "Attention :\n\n" + string.Join("\n\n", avertissements) +
              "\n\nPour l'éviter, videz d'abord la corbeille (après y avoir repris ce qui vous sert), ou jetez moins de fichiers à la fois." +
              "\n\n" + question.Replace(" ?", " quand même ?");
        if (MessageBox.Show(this, message, "Clean Everything", MessageBoxButton.YesNo,
                avertissements.Count == 0 ? MessageBoxImage.Question : MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var arret = new CancellationTokenSource();
        _arret = arret;
        Rafraichir();
        var fenetre = new WindowInteropHelper(this).Handle;
        var restes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Par lots, pour voir avancer ; chaque lot est une seule opération de Windows, sur un fil à part.
            var lots = aJeter.Chunk(200).ToList();
            for (var i = 0; i < lots.Count && !arret.IsCancellationRequested; i++)
            {
                TexteEtat.Text = $"Mise à la corbeille · {Math.Min((i + 1) * 200, aJeter.Count):N0} / {aJeter.Count:N0}";
                Barre.Value = 100.0 * i / lots.Count;
                var chemins = lots[i].Select(l => l.Fichier.Chemin).ToList();
                foreach (var r in await SurUnFilSta(() => Corbeille.Jeter(chemins, fenetre))) restes.Add(r);
                foreach (var l in lots[i]) l.Parti = !restes.Contains(l.Fichier.Chemin) && !File.Exists(l.Fichier.Chemin);
            }
        }
        finally
        {
            _arret = null;
            arret.Dispose();
            Barre.Value = 0;
            Rafraichir();
        }

        var partis = aJeter.Where(l => l.Parti).ToList();
        TexteEtat.Text = partis.Count == 0 ? "Rien n'est parti" : $"{partis.Count:N0} à la corbeille · {LigneDoublon.Lisible(partis.Sum(l => l.Fichier.Taille))}, rendus au disque quand elle sera vidée";
        if (restes.Count > 0)
        {
            foreach (var r in restes) Ecrire($"Resté en place (ouvert ailleurs, ou refusé) : {r}");
            TexteEtat.Text += $" · {restes.Count} restés en place";
            Journal.Visibility = Visibility.Visible;
        }
        if (_fermerApres) Close();
    }

    /// <summary>Les opérations de l'explorateur Windows se font sur un fil « STA », comme celui d'une fenêtre.</summary>
    private static Task<T> SurUnFilSta<T>(Func<T> travail)
    {
        var fin = new TaskCompletionSource<T>();
        var fil = new Thread(() =>
        {
            try { fin.SetResult(travail()); }
            catch (Exception e) { fin.SetException(e); }
        });
        fil.SetApartmentState(ApartmentState.STA);
        fil.IsBackground = true;
        fil.Start();
        return fin.Task;
    }

    private void OuvrirLeDossierDuFichier(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || (sender as FrameworkElement)?.DataContext is not LigneDoublon l || l.Parti) return;
        MontrerDansLExplorateur(l.Fichier.Chemin);
        e.Handled = true;
    }

    // ================================================================ COMMUN

    private async void LancerOuArreter(object sender, RoutedEventArgs e)
    {
        if (_arret is not null)
        {
            _arret.Cancel();
            TexteEtat.Text = "Arrêt en cours…";
            return;
        }
        if (_nettoyage is null) return;

        var arret = new CancellationTokenSource();
        _arret = arret;
        Journal.Clear();
        Rafraichir();
        try
        {
            if (SurLesMetadonnees) await Nettoyer(arret.Token);
            else await Chercher(arret.Token);
        }
        finally
        {
            _arret = null;
            arret.Dispose();
            Barre.IsIndeterminate = false;
            Barre.Value = 0;
            BarreDesTaches.ProgressState = TaskbarItemProgressState.None;
            Rafraichir();
        }
        if (_fermerApres) Close();
    }

    /// <summary>
    /// La fenêtre suit son contenu en hauteur : avec beaucoup de doublons (ou le journal ouvert), elle passerait sous la
    /// barre des tâches. La liste des groupes rétrécit alors d'autant, et la fenêtre remonte si besoin.
    /// </summary>
    private void TenirDansLEcran()
    {
        var ecran = SystemParameters.WorkArea;
        var depasse = ActualHeight - ecran.Height;
        if (depasse > 0 && ListeGroupes.ActualHeight > 0)
            ListeGroupes.MaxHeight = Math.Max(150, ListeGroupes.ActualHeight - depasse);
        if (Top + ActualHeight > ecran.Bottom) Top = Math.Max(ecran.Top, ecran.Bottom - ActualHeight);
    }

    private void MontrerLAvancementDeFond()
    {
        TexteEtat.Text = _etatDeFond;
        var part = Volatile.Read(ref _partDeFond);
        Barre.IsIndeterminate = part < 0;
        Barre.Value = Math.Max(0, part) * 100;
        BarreDesTaches.ProgressState = part < 0 ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
        BarreDesTaches.ProgressValue = Math.Max(0, part);
    }

    private void Ecrire(string ligne)
    {
        Journal.AppendText(ligne + Environment.NewLine);
        Journal.ScrollToEnd();
    }

    private void BasculerLeJournal(object sender, RoutedEventArgs e) =>
        Journal.Visibility = Journal.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private static void MontrerDansLExplorateur(string? chemin)
    {
        if (chemin is null || !(File.Exists(chemin) || Directory.Exists(chemin))) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{chemin}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Win32Exception)
        {
            // L'explorateur n'a pas voulu s'ouvrir, le fichier reste là où il est.
        }
    }

    /// <summary>
    /// Fenêtre fermée en plein travail : la fermeture attend que l'outil en cours soit arrêté et le fichier à moitié fait
    /// retiré, puis la fenêtre se ferme d'elle-même.
    /// </summary>
    private void FermerProprement(object? sender, CancelEventArgs e)
    {
        if (_arret is null) return;
        e.Cancel = true;
        _fermerApres = true;
        TexteEtat.Text = "Arrêt avant fermeture…";
        _arret.Cancel();
    }
}
