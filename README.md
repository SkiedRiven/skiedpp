# Lecteur osu!

Petite appli Windows qui lit osu!lazer en direct (map, pp, précision, combo, résultat) pour un overlay de stream.
Lecture seule : elle n'écrit rien dans le jeu et ne touche pas aux scores.

*English below.*

## Ce qu'elle a de particulier

- **Pas de table par version.** Les champs sont retrouvés par leur nom, à partir des DLL de l'osu! installé. À chaque lancement, l'appli contrôle que tout ce qu'elle lit existe encore et que le calcul des pp marche ; sinon elle prévient et coupe sa connexion au lieu d'envoyer des valeurs fausses.
- **Les pp du jeu.** Le calcul utilise le calculateur d'osu! lui-même, à la même version que ton jeu.
- **Légère.** Environ 40 Mo de mémoire et moins de 1 % d'un cœur sur un i7-2700K, hors calcul de difficulté au changement de map.

## Utilisation

Il faut Windows 64 bits, osu!lazer installé à son emplacement normal et le [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

1. Lance `LecteurOsu.exe`. Un rond doré apparaît près de l'horloge ; clic droit pour l'état, le journal ou quitter.
2. Branche ton overlay :
   - `ws://localhost:24051/websocket/v2` : l'état en direct, 10 fois par seconde ;
   - `http://localhost:24051/json` : le dernier état ;
   - `http://localhost:24051/files/beatmap/background` : le fond de la map.

L'appli se ferme une minute après OBS. Pour qu'elle reste ouverte : `LecteurOsu.exe --rester`.

Les noms JSON suivent l'API v2 de tosu, mais seulement une partie : `state`, `beatmap`, `performance.accuracy`, `play`, `resultsScreen`.

## Compiler

Avec le SDK .NET 10 et osu!lazer installé (ses DLL servent de références, elles ne sont pas copiées) :

```
dotnet publish -c Release -o pub
```


## Vérifier

Avec tosu lancé en même temps, `node outils/comparer.mjs 40` affiche les écarts entre les deux.
## Limites

- osu!lazer seulement, pas osu!stable.
- Les pp à 95 % et 99 %, et le « si FC », ne sont calculés qu'en mode osu!.
- Au menu, un mod réglé à la main (DT à 1,3x) compte avec son réglage par défaut. En jeu, le vrai réglage est lu.

## Merci

À [tosu](https://github.com/tosuapp/tosu), dont le code a montré où regarder dans lazer. Si tu veux un outil complet (stable, tournois, touches, dizaines d'overlays), prends tosu.

Projet non officiel, sans lien avec osu! ni ppy Pty Ltd.

---

## English

A small Windows app that reads osu!lazer live (map, pp, accuracy, combo, result) for stream overlays. Read-only.

- **No per-version offset table**: fields are found by name, using the DLLs of the installed game.
- **The game's own pp calculator**, always at the version you play.
- Run `LecteurOsu.exe` and connect to `ws://localhost:24051/websocket/v2`. The JSON is a subset of tosu's v2 API.
- It closes one minute after OBS; use `--rester` to keep it running.
- Needs Windows x64, osu!lazer in its default location and the .NET 10 Desktop Runtime. Lazer only.

Thanks to [tosu](https://github.com/tosuapp/tosu) for showing where to look. Unofficial project, not affiliated with osu! or ppy Pty Ltd.
