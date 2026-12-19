# Application Mobile VR — Lecteur vidéo 360° (Shinecon G06E / Google Cardboard XR)

Application Android VR pour casques mobiles type **Shinecon G06E** : bibliothèque des vidéos de la galerie du
téléphone, lecture en 360°, 180° ou écran plat, en 2D ou 3D, et commandes au regard.

## Prérequis

- **Unity 6** (projet en `6000.6.8f1`) avec le module **Android Build Support** (SDK/NDK + OpenJDK).
- Un téléphone Android 8.0+ (API 26), ARM64.

## Installation (première ouverture)

1. Cloner le dépôt puis l'ouvrir via **Unity Hub > Ajouter > Ajouter un projet depuis le disque**.
2. **File > Build Profiles** : basculer la plateforme sur **Android**.
3. Menu **VR Kiosk > 1-Click Setup (Projet + Scène)**. Cet outil :
   - règle Android : IL2CPP, ARM64, API 26 minimum, paysage, point d'entrée *Activity* ;
   - passe *Active Input Handling* sur **Both** ;
   - active **Google Cardboard** dans *XR Plug-in Management* (Android) ;
   - génère la scène `Assets/Scenes/VR360_Kiosk.unity` et l'ajoute aux Build Settings.
4. Si Unity demande de redémarrer, accepter puis relancer l'étape 3.
5. **File > Build Profiles > Build And Run**.

Mise à jour du projet : fermer Unity puis `git pull`.

### Compilation et installation en ligne de commande (sans ouvrir Unity)

```sh
UNITY=~/Unity/Hub/Editor/6000.6.8f1/Editor/Unity
# 1. Configuration du projet + scène (à refaire seulement après un clone)
$UNITY -batchmode -nographics -projectPath "$PWD" -buildTarget Android -executeMethod VRSceneSetupHelper.BatchSetup -logFile Logs/setup.log
# 2. Compilation de Builds/App_mobile_VR.apk
$UNITY -batchmode -nographics -projectPath "$PWD" -buildTarget Android -executeMethod VRSceneSetupHelper.BatchBuild -logFile Logs/build.log
# 3. Installation sur le téléphone branché en USB (débogage USB activé)
adb install -r Builds/App_mobile_VR.apk
```

## Utilisation

### Accueil : applications du téléphone (au lancement)
- L'application peut servir d'**écran d'accueil du téléphone** : bouton `Écran d'accueil` → choisir
  « App_mobile_VR » dans le réglage Android qui s'ouvre. Le bouton **Home** revient alors toujours à ce menu VR.
  Pour revenir à l'accueil d'origine : même réglage (Paramètres > Applications > Applications par défaut > Écran d'accueil).
- Toutes les applications installées s'affichent avec leur icône, 18 par page.
- **Viser** une application puis **appuyer sur le bouton du casque** pour l'ouvrir (pas de clic par fixation ici,
  pour éviter les ouvertures involontaires).
- Si le **service d'écran virtuel** tourne (voir ci-dessous), l'application s'ouvre **dans le casque**, sur un écran
  flottant. Sinon (ADB par réseau coupé, par exemple après un **redémarrage du téléphone**) un premier appui affiche
  un message, et un second appui sur la même application l'ouvre normalement (à plat, plein écran) ;
  **Retour** / **Home** ramènent au menu VR.
- `Mes vidéos` ouvre la bibliothèque vidéo ci-dessous.

### Applications dans le casque (écran virtuel)
Android n'autorise pas une application ordinaire à afficher les autres applications. Un petit service
(`VRServer/`, embarqué dans l'APK) tourne avec les droits ADB, crée un écran virtuel et le transmet à l'application VR.
L'application le **démarre elle-même** en se connectant au démon ADB du téléphone (ADB par réseau, port 5555).

Mise en route, **une fois par téléphone**, application installée et téléphone branché en USB :

```sh
./tools/start-vr-server.sh     # adb tcpip 5555 + permission WRITE_SECURE_SETTINGS pour l'application
```

Un redémarrage du téléphone referme le port 5555. L'application le **rouvre elle-même** (Android 11+) en passant
par le « Débogage sans fil », qu'elle active le temps de l'opération. Conditions : le téléphone doit être
**connecté à un Wi-Fi** au lancement de l'application, et la première fois sur un réseau donné il faut accepter
la demande Android « Autoriser le débogage sans fil sur ce réseau ? » (toujours autoriser). Sans Wi-Fi, l'accueil
indique « affichage VR inactif » : connecter le Wi-Fi, ou relancer le script depuis le PC.

- Au premier lancement de l'application, Android affiche **« Autoriser le débogage ? »** : cocher
  « Toujours autoriser » puis accepter (c'est l'application VR qui demande l'accès).
- L'accueil indique « affichage VR actif » quand le service est joint. Si le service est tué (sur ce type de
  téléphone, chaque branchement / débranchement USB redémarre ADB), l'application le relance en quelques secondes.
- **Viser + appui** = toucher l'endroit visé ; **maintenir l'appui et bouger la tête** = glisser / faire défiler.
- Boutons : `Retour` (touche Retour de l'application), `Défiler haut` / `Défiler bas`, `Portrait` / `Paysage`,
  `Recentrer`, `Menu VR`.
- L'application est **relancée** à son ouverture dans le casque et **fermée** quand l'application VR se ferme.
- Limites : les applications protégées (vidéo avec DRM, banque) affichent un écran noir ; image 1280 × 720.
- Sécurité : ADB par réseau ouvre le port 5555 sur le Wi-Fi du téléphone ; une machine inconnue qui s'y connecte
  déclenche la fenêtre « Autoriser le débogage ? » (à refuser). Pour le fermer : `adb usb` ou redémarrer le téléphone.
  Le service lui-même n'écoute que sur 127.0.0.1 et exige un jeton aléatoire que seule l'application VR peut lire.
- Après une modification de `VRServer/` : `./tools/start-vr-server.sh build` puis recompiler l'APK.

### Bibliothèque vidéo
- Au 1er lancement, Android demande l'**accès aux vidéos** : acceptez (sinon bouton « Autoriser l'accès aux vidéos »).
- **Toutes les vidéos du téléphone** s'affichent (galerie + fichiers vidéo du stockage non indexés),
  avec miniature, durée et taille, 12 par page. C'est l'utilisateur qui choisit la vidéo à lire.
- **Viser** une vidéo avec le point blanc au centre de la vue, puis **appuyer sur le bouton du casque**
  (ou **fixer 2 secondes** : l'anneau bleu se remplit) pour la lancer.
- Boutons : `< Précédent` / `Suivant >`, `Actualiser`, `Recentrer`, `Accueil`.

### Lecteur
| Action | Effet |
|---|---|
| Appui sur le bouton du casque (sans viser de bouton) | Ramène l'image et les commandes devant le regard, où que l'on soit tourné |
| Viser un bouton + appui (ou le fixer 2 s) | Active le bouton |
| Appui long (> 1,2 s) | Recentre la vue |
| Bouton Play/Pause d'écouteurs (USB-C, jack, Bluetooth) | Lecture / Pause |
| **✕** du widget Cardboard ou touche **Retour** | Lecteur → bibliothèque → accueil |
| **⚙** du widget Cardboard | Scanner le QR code du casque |

Commandes : `Préc.`, `-10 s`, `Lecture/Pause`, `+10 s`, `Suiv.`, `Stop`, puis `Vidéos`, `Vol -`, `Vol +`,
`Format`, `Boucle`, `Recentrer`, et barre de progression (viser l'endroit voulu + appui).
À la fin d'une vidéo, la suivante démarre automatiquement (ou la même si `Boucle : oui`).
`Préc.` revient au début de la vidéo si elle est entamée, sinon passe à la vidéo précédente.

### Formats vidéo (bouton « Format », mémorisé pour chaque vidéo)
360° 2D · 360° 3D côte à côte · 360° 3D haut/bas · 180° 3D côte à côte · Écran 2D · Écran 3D côte à côte.
Détection automatique au 1er lancement selon les proportions et le nom du fichier
(`360`, `180`, `3D`, `SBS`, `_LR`, `_TB`, `_OU`).

## Casque Shinecon G06E (calibration Cardboard)

- Au 1er lancement, le scanner Cardboard s'ouvre : scanner le **QR code fourni avec le casque**
  (mémorisé ensuite). Le bouton **⚙** permet de le refaire.
- Pour éviter le scan sur un parc de téléphones : renseigner l'URL du QR code dans **Device Params Uri**
  du composant `VR360VideoPlayer` (objet `VR_Video_Manager` de la scène).

## Mode kiosque (optionnel, désactivé par défaut)

Cocher **Kiosk Mode** sur le composant `VR360VideoPlayer` pour épingler l'application, empêcher de quitter
via ✕ / Retour et masquer « Quitter ». Pour désépingler : glisser vers le haut depuis le bas de l'écran et maintenir.

## Structure

- `Assets/Scripts/VR360VideoPlayer.cs` : application (bibliothèque, lecteur, commandes, formats, Cardboard).
- `Assets/Scripts/VRGazeUI.cs` : interface VR au regard (boutons, viseur, clic par fixation).
- `Assets/Scripts/AndroidLauncher.cs` + `Assets/Plugins/Android/LauncherBridge.java` : applications installées, icônes, lancement, bouton Home.
- `Assets/Scripts/AppStream.cs` + `Assets/Plugins/Android/AppStreamBridge.java` : réception de l'écran virtuel, envoi des touchers.
- `VRServer/` + `tools/start-vr-server.sh` : service d'écran virtuel (droits ADB), compilé dans `Assets/StreamingAssets/vrserver.bin`.
- `Assets/Plugins/Android/AdbStarter.java` : client ADB minimal, démarre le service depuis l'application.
- `Assets/Scripts/AndroidGallery.cs` + `Assets/Plugins/Android/GalleryBridge.java` : galerie, miniatures, volume.
- `Assets/Plugins/Android/HeadsetButtonBridge.java` : bouton Play/Pause des écouteurs.
- `Assets/Shaders/Stereo360SBS.shader` : shader vidéo multi-format (360°/180°/écran, mono/côte à côte/haut-bas).
- `Assets/Scripts/Editor/VRSceneSetupHelper.cs` : configuration en 1 clic (menu `VR Kiosk`).
- `Assets/Scripts/Editor/CardboardGradleDependencies.cs` : bibliothèques Java requises par Cardboard.
- `Assets/Scripts/Editor/AndroidManifestPermissions.cs` : permissions de lecture vidéo, déclaration écran d'accueil.
- `Packages/com.google.xr.cardboard/` : Google Cardboard XR Plugin 1.36.0 (embarqué).
