# Composants tiers

| Composant | Rôle | Licence | Source |
|---|---|---|---|
| OpenRGB 1.1 | Pilotage des LED, lancé comme programme séparé (`engine\OpenRGB`), non modifié | GPL-2.0-or-later | https://codeberg.org/OpenRGB/OpenRGB/src/tag/release_1.1 |
| LibreHardwareMonitorLib | Sondes et ventilateurs | MPL-2.0 | https://github.com/LibreHardwareMonitor/LibreHardwareMonitor |
| BlackSharp (Core, Driver, Hardware) | Accès au matériel, utilisé par LibreHardwareMonitorLib | MPL-2.0 | https://github.com/Blacktempel/BlackSharp, https://github.com/Blacktempel/BlackSharp.Driver, https://github.com/Blacktempel/BlackSharp.Hardware |
| HidSharp | Périphériques USB HID, utilisé par LibreHardwareMonitorLib | Apache-2.0 | https://software.seekye.com/hidsharp |
| Mono.Posix.NETStandard | Dépendance de LibreHardwareMonitorLib | Licence indiquée par le paquet : https://go.microsoft.com/fwlink/?linkid=869050 | https://www.nuget.org/packages/Mono.Posix.NETStandard/1.0.0 |
| OpenRGB.NET | Dialogue avec OpenRGB | MIT | https://github.com/diogotr7/OpenRGB.NET |
| SDK WebView2 | Affichage via le runtime WebView2 installé sur le PC | BSD à 3 clauses (Microsoft) | https://aka.ms/webview2 |
| .NET (runtime, Windows Forms et paquets `System.*`) | Exécution du programme, inclus dans le dossier | MIT | https://github.com/dotnet/dotnet |

PawnIO (https://pawnio.eu) n'est pas inclus : il s'installe séparément.
