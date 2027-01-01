# HWCTRL

**Ton PC silencieux quand il se repose, frais quand il travaille, et à tes couleurs.** HWCTRL règle les ventilateurs, les lumières et surveille les températures d'un PC Windows, dans une seule fenêtre, quelle que soit la marque des composants.

![La vue d'ensemble : températures en direct, profils, ventilateurs qui tournent et bande lumineuse](docs/ensemble.webp)

*Captures faites en mode démonstration.*

## Ce qu'il fait

- **Le silence en un clic.** Quatre profils prêts à l'emploi : Auto, Silence, Équilibré et Performance. Le profil Perso garde tes propres réglages.
- **Des courbes que tu dessines à la souris.** Chaque ventilateur suit le processeur, la carte graphique ou le plus chaud des deux. « Repérer » t'aide à savoir lequel tu règles.
- **Toutes les lumières ensemble.** Carte mère, mémoire, bandes LED, souris : dix effets, de l'arc-en-ciel au feu, dont deux qui réagissent à la température et à la charge.
- **Les programmes en conflit, repérés.** AURA, FURY CTRL ou l'éclairage dynamique de Windows se disputent tes LED ? HWCTRL les signale et les désactive si tu veux. Tu peux les réactiver ensuite.
- **Ta sécurité d'abord.** En cas de surchauffe, les ventilateurs pilotés passent à fond. En cas d'erreur répétée ou de sonde muette, ils sont rendus au BIOS.

| Une courbe par ventilateur | Dix effets lumineux |
| --- | --- |
| ![La courbe d'un ventilateur, avec le point de fonctionnement actuel](docs/ventilation.webp) | ![Les appareils lumineux et le choix des effets](docs/lumiere.webp) |

## Installer

1. Télécharger `HWCTRL.zip` depuis la [dernière version](https://github.com/znvcx/HWCTRL/releases/latest) et le décompresser dans un dossier définitif, par exemple `C:\Program Files\HWCTRL`.
2. Installer le pilote [PawnIO](https://pawnio.eu) s'il est absent (le programme le signale).
3. Lancer `HWCTRL.exe` et accepter la demande d'administrateur, nécessaire pour accéder au matériel.

Le dossier inclut .NET. Si HWCTRL signale que « WebView2 Runtime » est absent, installe-le depuis le [site de Microsoft](https://aka.ms/webview2), puis relance HWCTRL.

Windows peut afficher un avertissement SmartScreen : le programme n'est pas signé.

Au premier lancement, rien n'est modifié : les ventilateurs restent sous le contrôle du BIOS et les LED gardent leur couleur tant que rien n'est choisi.

Juste pour voir : `HWCTRL.exe --demo` ouvre une machine simulée, sans toucher au matériel ni demander de droits.

## Sécurités

- À 95 °C (CPU ou GPU), les ventilateurs pilotés (hors mode Auto) passent à fond jusqu'au retour sous 85 °C ou la perte de la mesure. Le mode Auto reste prioritaire et laisse le BIOS ou le pilote graphique gérer la vitesse.
- Sonde muette : le ventilateur qui la suit est rendu au BIOS. Erreurs de lecture : après trois échecs consécutifs, une restitution générale est tentée (puis relancée si les échecs persistent). Mise en veille ou fermeture : les ventilateurs sont rendus au BIOS.
- Si le programme est tué, un processus de surveillance le relance.
- À sa découverte, un canal hors GPU à au moins 99 % et plus de 1 500 tr/min est considéré comme une pompe : les profils n'y touchent pas.

## Éclairage

- Une LED n'obéit qu'à un programme à la fois. La page Lumière signale les concurrents (AURA, FURY CTRL, éclairage dynamique de Windows…) et propose de les désactiver ; la page Matériel permet de les réactiver.
- « Repérer » fait clignoter une zone en blanc pour savoir à quoi elle correspond.
- La mémoire vive est lente à piloter : ses effets sont moins fluides que les autres.

## Autre PC, autre composant

Rien n'est propre à une machine : tout est détecté au démarrage. Les courbes visent « la carte graphique » ou « le processeur », pas un modèle précis. La prise en charge dépend de [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (ventilateurs) et d'[OpenRGB](https://openrgb.org/devices.html) (LED). Certains PC portables verrouillent leurs ventilateurs.

## Températures dans une autre application

Tant qu'il est ouvert, HWCTRL donne la température du processeur et de la carte graphique aux programmes du PC, comme la barre de [Hodag](https://github.com/znvcx/hodag) : `http://127.0.0.1:8734/Sensor?action=Get&id=cpu.temp` (ou `gpu.temp`). En mode démonstration (`--demo`), ce serveur écoute sur le port `8735` avec des mesures simulées. Lecture seule, inaccessible depuis le réseau.

## Participation

Au premier lancement, HWCTRL demande s'il peut vous compter parmi ses utilisateurs. Sans votre accord, rien n'est envoyé. Avec, il envoie une fois par semaine au plus à [ping.zrx.one](https://ping.zrx.one/) son nom, sa version et un numéro tiré au hasard. Rien sur vous, vos composants ou vos réglages. Le choix se change à tout moment dans la page Matériel ; votre installation est alors retirée des chiffres.

## Développer

    .\build.ps1                          # dist\HWCTRL et dist\HWCTRL.zip
    dotnet test tests\HWCTRL.Tests       # ou %LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe si le SDK n'est pas dans le PATH
    node --test "tests/web/*.test.*js"   # tests de l'interface (Node 22 ou plus)
    HWCTRL.exe --demo                    # machine simulée, sans droits administrateur
    HWCTRL.exe --check rapport.txt       # teste les commandes sur le matériel réel (quitter HWCTRL depuis la zone de notification, droits administrateur)

| Dossier | Contenu |
|---|---|
| `src/HWCTRL/Core` | Configuration, catalogue (profils, sources, effets), participation, journal |
| `src/HWCTRL/Hardware` | Sondes, régulation des ventilateurs (`IHardwareSource`) |
| `src/HWCTRL/Lighting` | Effets, moteur RGB (`ILightBackend`) |
| `src/HWCTRL/App` | Fenêtre, zone de notification, liaison avec l'interface, partage des températures, diagnostic (`--check`) |
| `src/HWCTRL/web` | Interface (HTML, CSS, JavaScript sans dépendance) |

Ajouter un effet : une ligne dans `Catalog.Effects` (`src/HWCTRL/Core/Catalog.cs`) et son rendu dans `Effects.Render` (`src/HWCTRL/Lighting/Effects.cs`).

Réglages et journal : `%APPDATA%\HWCTRL`.
