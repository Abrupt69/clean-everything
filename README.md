# Clean Everything

Le quatrième de la famille, après Download, Compress et Convert Everything. Deux outils dans la même fenêtre :

- **Métadonnées** : on glisse des fichiers, l'appli montre ce qu'ils disent de vous (GPS, appareil, numéro de série, auteur,
  entreprise, logiciel, commentaires…), puis l'enlève. Ensuite elle relit le fichier propre et dit ce qu'il y reste
  (« plus rien »).
- **Doublons** : on choisit des dossiers, ou tout le PC, et l'appli trouve les fichiers en double et les photos qui se
  ressemblent, propose lesquels garder, et met les autres à la corbeille.

Un seul `.exe` (Windows 10 et 11), sans installation : .NET, ExifTool, ffmpeg et Ghostscript voyagent dedans.
© Dorian BOYER. Créé le 03/12/2026 dans l'atelier d'applis.

## S'en servir

**Télécharger l'exe** : page [Releases](https://github.com/Abrupt69/clean-everything/releases/latest), fichier
`CleanEverything.exe`. On le lance, c'est tout (rien à installer, rien à compiler). Le premier lancement prend quelques
secondes, le temps de déposer ses outils dans `%LOCALAPPDATA%\Clean Everything`.

### Métadonnées

1. Glisser des fichiers ou des dossiers sur la fenêtre (ou sur l'icône de l'exe). La colonne du milieu dit ce que chaque
   fichier contient de personnel.
2. Choisir le **niveau** :
   - **Raisonnable** enlève GPS, appareil, numéro de série, auteur, entreprise, logiciel et commentaires, mais garde la
     date de prise de vue des photos (sans elle, elles ne se trient plus) et les titres, artistes et albums des musiques.
     Le fichier garde aussi sa date de modification.
   - **Total** enlève tout ce qui peut l'être. Les photos ne gardent que leur orientation et leurs couleurs.
3. Choisir quoi faire des **originaux** : **Garder** (une copie propre arrive à côté, `photo_propre.jpg`) ou **Remplacer**
   (la copie propre prend sa place, l'original part à la corbeille, d'où on peut le reprendre).
4. **Nettoyer.** L'image, le son et le texte ne sont jamais réencodés : seules les étiquettes changent.

| Fichiers | Ce qui part | Par |
|---|---|---|
| Photos (jpg, png, webp, heic, avif, jxl, tiff, gif, psd) | Tout (EXIF, GPS, XMP, IPTC, aperçus), sauf orientation et profil de couleurs, et la date en Raisonnable | ExifTool |
| RAW (cr2, cr3, nef, arw, dng, orf, rw2, raf…) | GPS, XMP, IPTC, numéros de série, propriétaire, auteur, copyright, commentaires (le reste est indispensable au développement du RAW) | ExifTool |
| Vidéos de téléphone (mp4, mov, m4v, 3gp) | Tout, dont la position et le modèle du téléphone (la rotation reste en Raisonnable) | ExifTool |
| Autres vidéos (mkv, webm, avi, wmv, mts…) | Toutes les étiquettes (sauf la date en Raisonnable) | ffmpeg |
| Musiques (mp3, m4a, flac, ogg, opus, wav…) | Commentaires, encodeur, et en Total aussi titre, artiste, pochette | ffmpeg |
| PDF | Auteur, logiciel, sujet, mots-clés, XMP (et le titre en Total) | Ghostscript |
| Word, Excel, PowerPoint récents (docx, xlsx, pptx…) | Auteur, « modifié par », entreprise, responsable, sujet, mots-clés, propriétés personnalisées, noms des auteurs des commentaires (et titre, dates, logiciel en Total) | l'appli elle-même |
| LibreOffice (odt, ods, odp, odg) | Auteur, auteur initial, logiciel, sujet, mots-clés, propriétés personnalisées, auteurs des commentaires (et titre, dates en Total) | l'appli elle-même |

Les anciens formats (`.doc`, `.xls`, `.ppt`, `.rtf`) sont signalés « ancien format » : les enregistrer d'abord en `.docx`,
`.xlsx`, `.pptx` (ou les passer dans Convert Everything), puis les nettoyer.

### Doublons

1. Onglet **Doublons**. Glisser des dossiers sur la fenêtre, ou **Ajouter un dossier…**, ou **Tout le PC** (tous les disques
   internes ; Windows, les programmes, `AppData`, les dossiers techniques comme `node_modules` ou `.git`, les fichiers cachés
   et ceux de OneDrive qui ne sont pas sur le disque sont laissés de côté).
2. Choisir quoi **chercher** :
   - **Tout** (le grand ménage) : les fichiers en double, puis les photos qui se ressemblent.
   - **Identiques** : exactement le même contenu, quel que soit le nom. Sans risque : une copie reste toujours.
   - **Semblables** : la même photo réduite, recompressée ou recadrée (WhatsApp, exports, captures…). À regarder avant de jeter.
3. **Chercher.** Les résultats arrivent par groupes, du plus de place à récupérer au moins, avec une vignette pour les photos.
   Dans chaque groupe, un fichier est coché « garder » : pour les copies exactes, celui qui n'est ni dans Téléchargements, ni
   une « - Copie », ni un « (1) », et sinon le plus ancien ; pour les photos semblables, la plus grande. On coche et décoche
   à volonté ; double-clic sur un fichier pour le voir dans son dossier.
4. **Mettre à la corbeille** : les fichiers décochés y partent, après confirmation. Un groupe où plus rien n'est coché est
   laissé tel quel, pour ne jamais tout jeter par erreur. Si la corbeille n'a pas la place, la confirmation le dit avant
   (voir plus bas, « Décisions »).

Raccourci possible : `CleanEverything.exe --doublons "D:\Photos"` ouvre directement la recherche sur ce dossier.

## Pour le développeur

```powershell
dotnet test tests                                     # 32 tests, avec les vrais ExifTool, ffmpeg et Ghostscript du poste
..\..\outils\construire.ps1 . -Version 1.0.0          # l'exe dans ..\..\sorties\clean-everything\app
pwsh -File creer-icone.ps1 [-Apercu apercu.png]       # redessine icone.ico (un balai)
```

- `Nettoyage.cs` : reconnaissance des fichiers, lecture de ce qu'ils contiennent (ExifTool, en JSON, en un seul passage par
  lot de 100), recettes de nettoyage par sorte de fichier, fichier provisoire `.partiel`, rangement. `Doublons.cs` :
  inventaire, copies exactes, photos semblables, choix de l'exemplaire à garder. `Corbeille.cs` : la corbeille de Windows en
  une opération par lot. Aucun ne connaît la fenêtre, d'où les tests.
- `Outils.cs` + `Charge\` : ExifTool (pris dans `outils\tiers` de l'atelier, réuni dans un zip à la compilation), ffmpeg
  (pris chez Download Everything) et Ghostscript (`C:\Program Files\gs\gs10.08.0`) sont embarqués, et déposés au premier
  lancement dans `%LOCALAPPDATA%\Clean Everything` seulement s'ils manquent.
- La fenêtre reprend tels quels les styles du « panneau avant » de Download Everything.

### Décisions

- **ExifTool** pour les photos et les vidéos (03/12/2026) : c'est la référence, il sait réécrire les étiquettes sans toucher
  aux pixels, et lire ce que contiennent tous les formats d'un coup. Son paquet Windows, c'est un exe et plus de 500 fichiers
  Perl : ils voyagent en un zip, déballé au premier lancement. Les noms de fichiers lui passent par un fichier d'arguments
  en UTF-8, sinon les accents se perdent.
- **Les tests vérifient que le contenu ne bouge pas** : l'image, le son ou la vidéo décodés du fichier propre sont comparés
  à ceux de l'original (empreinte identique), pas seulement l'absence des étiquettes.
- **Raisonnable par défaut** (03/12/2026) : garder la date des photos et les titres des musiques, c'est ce qui permet de les
  ranger ; ça ne dit rien de qui vous êtes ni d'où vous étiez.
- **Copies exactes** par étapes : même taille, puis même début (64 Ko), puis même contenu entier (SHA-256). Chaque étape ne
  relit que ce qui reste en lice : un disque entier se compare sans tout relire.
- **Photos semblables** par empreinte visuelle (« dHash » 9 × 8 en gris, orientation EXIF appliquée), à 8 bits d'écart au
  plus, avec des proportions voisines à 8 % près. Prévu dès la 1.0 à la demande de Dorian (03/12/2026).
- **« Tout » par défaut** (03/12/2026, demande de Dorian : « en gros, cleaner le PC ») : une copie exacte en trop n'est pas
  comparée une seconde fois parmi les photos, un fichier n'est donc jamais proposé deux fois.
- **Corbeille par `SHFileOperation`** avec avertissement (03/12/2026) : par défaut, .NET efface pour de bon, sans rien dire,
  un fichier trop gros pour la corbeille. Ici Windows prévient avant.
- **Alerte quand la corbeille va déborder** (1.0.1, 03/12/2026, demande de Dorian) : la corbeille de Windows a une taille
  limite par disque (environ 26 Go sur ce PC). La dépasser fait effacer pour de bon, sans rien dire, ce qu'elle contient de
  plus ancien : c'est arrivé le 03/12/2026 pendant un grand ménage, 21 Go de vieux éléments sont partis. Avant de jeter,
  l'appli lit ce que contient la corbeille de chaque disque (`SHQueryRecycleBin`) et sa taille limite (réglage de Windows,
  dans le registre), et si le lot ne tient pas, la confirmation passe en avertissement et dit combien sera perdu. Elle
  prévient aussi si la corbeille d'un disque est réglée pour effacer directement.
- **La colonne « Trouvé » ne compte pas « logiciel » après nettoyage** : un PDF réécrit porte le nom de Ghostscript, un
  document Office en Raisonnable garde « Microsoft Office » ; rien de personnel.

## Pas encore fait (03/12/2026)

Les anciens formats Office (`.doc`, `.xls`, `.ppt`), les fichiers à l'intérieur des archives (zip), les photos HEIC n'ont pas
été essayées sur un vrai fichier d'iPhone (ffmpeg ne sait pas en fabriquer pour les tests), ni les RAW. La comparaison des
photos semblables compare chaque photo à toutes les autres : au-delà de 100 000 photos, elle prendra plusieurs minutes.

## Licence

Le code de Clean Everything est sous **licence MIT** (voir `LICENSE`), libre et open source.

## Licences des outils embarqués

ExifTool 13.64 (Phil Harvey, mêmes conditions que Perl : Artistic License ou GPL, avec Strawberry Perl dans le paquet
Windows d'Oliver Betz), ffmpeg (LGPL/GPL selon la compilation, celle de Download Everything) et Ghostscript 10.08 (**AGPL**,
Artifex). Leurs textes de licence voyagent dans l'exe. Ils ne sont pas dans ce dépôt : ils sont pris sur le poste au moment
de compiler. Qui diffuse l'exe compilé diffuse aussi Ghostscript, et doit donc indiquer où trouver son code source
(https://github.com/ArtifexSoftware/ghostpdl).
