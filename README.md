# HWCTRL

Ventilateurs, lumières et températures d'un PC Windows, dans une seule fenêtre.

## Installer

1. Décompresser `HWCTRL.zip` dans un dossier définitif, par exemple `C:\Program Files\HWCTRL`.
2. Installer le pilote [PawnIO](https://pawnio.eu) s'il est absent (le programme le signale).
3. Lancer `HWCTRL.exe` et accepter la demande d'administrateur, nécessaire pour accéder au matériel.

Windows peut afficher un avertissement SmartScreen : le programme n'est pas signé.

Au premier lancement, rien n'est modifié : les ventilateurs restent sous le contrôle du BIOS et les LED gardent leur couleur tant que rien n'est choisi.

## Sécurités

- À 95 °C (CPU ou GPU), tous les ventilateurs pilotés passent à fond jusqu'au retour sous 85 °C.
- Sonde muette, erreur répétée, mise en veille ou fermeture : les ventilateurs sont rendus au BIOS.
- Si le programme est tué, un processus de surveillance le relance.
- Un canal bloqué à 100 % par le BIOS est considéré comme une pompe : les profils n'y touchent pas.

## Éclairage

- Une LED n'obéit qu'à un programme à la fois. La page Lumière signale les concurrents (AURA, FURY CTRL, éclairage dynamique de Windows…) et propose de les désactiver ; la page Matériel permet de les réactiver.
- « Repérer » fait clignoter une zone en blanc pour savoir à quoi elle correspond.
- La mémoire vive est lente à piloter : ses effets sont moins fluides que les autres.

## Autre PC, autre composant

Rien n'est propre à une machine : tout est détecté au démarrage. Les courbes visent « la carte graphique » ou « le processeur », pas un modèle précis. La prise en charge dépend de [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (ventilateurs) et d'[OpenRGB](https://openrgb.org/devices.html) (LED). Certains PC portables verrouillent leurs ventilateurs.

## Températures dans une autre application

Tant qu'il est ouvert, HWCTRL donne la température du processeur et de la carte graphique aux programmes du PC, comme la barre de [Hodag](https://github.com/znvcx/hodag) : `http://127.0.0.1:8734/Sensor?action=Get&id=cpu.temp` (ou `gpu.temp`). Lecture seule, inaccessible depuis le réseau.

## Développer

    .\build.ps1                          # dist\HWCTRL et dist\HWCTRL.zip
    dotnet test tests\HWCTRL.Tests       # ou %LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe si le SDK n'est pas dans le PATH
    HWCTRL.exe --demo                    # machine simulée, sans droits administrateur
    HWCTRL.exe --check rapport.txt       # teste les commandes sur le matériel réel

| Dossier | Contenu |
|---|---|
| `src/HWCTRL/Core` | Configuration, journal |
| `src/HWCTRL/Hardware` | Sondes, régulation des ventilateurs (`IHardwareSource`) |
| `src/HWCTRL/Lighting` | Effets, moteur RGB (`ILightBackend`) |
| `src/HWCTRL/App` | Fenêtre, zone de notification, liaison avec l'interface |
| `src/HWCTRL/web` | Interface (HTML, CSS, JavaScript sans dépendance) |

Ajouter un effet : une ligne dans `Catalog.Effects` (`src/HWCTRL/Core/Catalog.cs`) et son rendu dans `Effects.Render` (`src/HWCTRL/Lighting/Effects.cs`).

Réglages et journal : `%APPDATA%\HWCTRL`.
