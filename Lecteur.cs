using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using osu.Framework.Bindables;
using osu.Framework.Screens;
using osu.Game;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Online.API;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Scoring;
using osu.Game.Scoring;
using osu.Game.Screens.Play;
using osu.Game.Screens.Ranking;
using osu.Game.Screens.Select;

/// Suit une partie d'osu!lazer et fabrique le JSON attendu par l'overlay (memes noms que tosu v2).
sealed class Lecteur : IDisposable
{
    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    internal static readonly Type TypeJeu = Assembly.Load("osu!").GetType("osu.Desktop.OsuGameDesktop", true);
    internal static readonly Dictionary<string, Ruleset> Modes = new[] { "Osu", "Taiko", "Catch", "Mania" }
        .Select(n => (Ruleset)Activator.CreateInstance(Assembly.Load("osu.Game.Rulesets." + n).GetTypes().First(t => t.IsSubclassOf(typeof(Ruleset)) && !t.IsAbstract))).ToDictionary(r => r.ShortName);

    public string Resume { get; private set; } = "";
    public string Fond { get; private set; }
    public bool FondPret { get; private set; }
    readonly Memoire mem;
    readonly string fichiers;
    ulong jeu;
    string cleCalcul; Calcul calcul; CancellationTokenSource arret = new(); bool directDemande;
    string cleFond; long dernierPoint;
    (string cle, double? pp, double? fc) cache;

    public Lecteur(Process p, string dossierOsu)
    {
        mem = new Memoire(p.Id, dossierOsu);
        var donnees = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "osu");
        var ini = Path.Combine(donnees, "storage.ini"); // dossier de donnees deplace
        if (File.Exists(ini) && File.ReadLines(ini).FirstOrDefault(l => l.StartsWith("FullPath")) is { } l && Directory.Exists(l[(l.IndexOf('=') + 1)..].Trim())) donnees = l[(l.IndexOf('=') + 1)..].Trim();
        fichiers = Path.Combine(donnees, "files");
    }
    public void Dispose() { arret.Cancel(); mem.Dispose(); }

    string Fichier(string hash) => hash.Length > 2 && hash.All(char.IsAsciiHexDigit) ? Path.Combine(fichiers, hash[..1], hash[..2], hash) : null;

    /// null : osu! pas encore pret, ou lecture a refaire.
    public byte[] Lire()
    {
        if (jeu == 0 || mem.TypeDe(jeu) != TypeJeu)
        {
            if (dernierPoint != 0 && Stopwatch.GetElapsedTime(dernierPoint).TotalSeconds < 3) return null;
            jeu = mem.Trouver(TypeJeu, o => o["ScreenStack"].Est<ScreenStack>()["stack"].Val<int>("_size") > 0 && !o["Beatmap"]["value"].Nul);
            dernierPoint = Stopwatch.GetTimestamp();
            if (jeu == 0) return null;
            Journal.Ecrire($"jeu trouve en {jeu:x}");
        }
        var g = new Obj(mem, jeu, TypeJeu);

        var pile = g["ScreenStack"]["stack"];
        var n = pile.Val<int>("_size");
        if (n is < 1 or > 50) throw new LectureRatee();
        var ecranAdr = mem.Lire<ulong>(pile["_array"].Adresse + 16 + (ulong)(n - 1) * 8);
        var ecran = new Obj(mem, ecranAdr, mem.TypeDe(ecranAdr, true) ?? throw new LectureRatee());
        var enJeu = typeof(Player).IsAssignableFrom(ecran.Type);
        var resultat = typeof(ResultsScreen).IsAssignableFrom(ecran.Type);
        var etat = enJeu || typeof(PlayerLoader).IsAssignableFrom(ecran.Type) ? 2 : resultat ? 7 : typeof(SongSelect).IsAssignableFrom(ecran.Type) ? 5 : 0;

        var travail = g["Beatmap"]["value"];
        var info = travail["BeatmapInfo"].Est<BeatmapInfo>();
        string hash = info.Texte("Hash"), md5 = info.Texte("MD5Hash");
        var mode = Modes.GetValueOrDefault(g["Ruleset"]["value"].Est<RulesetInfo>().Texte("ShortName")) ?? Modes["osu"];

        Obj score = default;
        if (enJeu) score = ecran["Score"]; else if (resultat) score = ecran["SelectedScore"]["value"];
        if (enJeu && !score.Nul) score = score["ScoreInfo"];
        if (!score.Nul) score.Est<ScoreInfo>();
        var modsJson = !score.Nul ? score.Texte("ModsJson") : ModsDuMenu(g);

        Preparer(hash, modsJson, mode, etat == 2);
        var c = calcul; if (c != null && cleCalcul != hash + mode.ShortName + modsJson) c = null;
        ChargerFond(hash, c, travail);

        var temps = g["beatmapClock"]["finalClockSource"].Val<double>("CurrentTime");
        object partie = null, ecranResultat = null;
        if (!score.Nul)
        {
            var stats = Statistiques(score["statistics"]);
            int comboMax = score.Val<int>("MaxCombo"), combo = enJeu ? ecran["ScoreProcessor"]["Combo"].Val<int>("value") : comboMax;
            var precision = score.Val<double>("Accuracy");
            if (combo is < 0 or > 100000 || comboMax is < 0 or > 100000 || !(precision is >= 0 and <= 1)) throw new LectureRatee();
            var rang = (ScoreRank)score.Val<int>("RankInt");
            if (enJeu && stats.Values.Sum() == 0) (precision, rang) = (1, ScoreRank.X); // rien de joue : le jeu laisse 0 % et D
            if (c != null)
            {
                var cle = $"{etat}|{comboMax}|{precision}|{string.Join(",", stats)}|{directPret}|{hash}{modsJson}";
                if (cache.cle != cle) cache = (cle, enJeu ? c.PpDirect(stats, comboMax, precision, temps) : c.PpFini(stats, comboMax, precision), c.PpSiFc(stats));
            }
            var coups = new Dictionary<string, int> {
                ["0"] = Calcul.N(stats, HitResult.Miss), ["50"] = Calcul.N(stats, HitResult.Meh), ["100"] = Calcul.N(stats, HitResult.Ok),
                ["300"] = Calcul.N(stats, HitResult.Great), ["geki"] = Calcul.N(stats, HitResult.Perfect), ["katu"] = Calcul.N(stats, HitResult.Good), ["sliderBreaks"] = Calcul.N(stats, HitResult.LargeTickMiss) };
            var pp = c == null ? null : (object)new { current = cache.pp, fc = cache.fc, maxAchievable = c.PpParPrecision["100"] };
            var mods = new { name = c == null ? "" : string.Concat(c.Mods.Select(m => m.Acronym)) };
            if (enJeu) partie = new { failed = rang == ScoreRank.F, accuracy = precision * 100, combo = new { current = combo, max = comboMax }, hits = coups, mods, rank = new { current = rang.ToString() }, pp };
            else ecranResultat = new { accuracy = precision * 100, maxCombo = comboMax, hits = coups, mods, rank = rang.ToString(), pp };
        }

        else if (etat == 2) partie = new // ecran de chargement : la partie n'a pas commence
        {
            failed = false, accuracy = 100, combo = new { current = 0, max = 0 }, hits = new Dictionary<string, int> { ["0"] = 0, ["50"] = 0, ["100"] = 0, ["300"] = 0 },
            mods = new { name = c == null ? "" : string.Concat(c.Mods.Select(m => m.Acronym)) }, rank = new { current = "X" }, pp = new { current = 0, fc = c?.PpParPrecision["100"], maxAchievable = c?.PpParPrecision["100"] }
        };

        var meta = info["Metadata"];
        string titre = meta.Texte("Title"), titreU = meta.Texte("TitleUnicode"), artiste = meta.Texte("Artist"), artisteU = meta.Texte("ArtistUnicode"), version = info.Texte("DifficultyName");
        if (hash == "") titre = titreU = ""; // l'ecran « pas de map »
        Resume = titre == "" ? "Aucune map" : $"{artiste} - {titre} [{version}]";
        var mesure = c?.Carte.ControlPointInfo.TimingPointAt(temps);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            state = new { number = etat, name = etat switch { 2 => "play", 5 => "selectPlay", 7 => "resultScreen", _ => "menu" } },
            beatmap = new
            {
                checksum = md5, id = info.Val<int>("OnlineID"), set = c?.Carte.BeatmapInfo.BeatmapSet?.OnlineID,
                title = titre, titleUnicode = titreU, artist = artiste, artistUnicode = artisteU, version, mapper = c?.Carte.Metadata.Author.Username,
                isKiai = c?.Carte.ControlPointInfo.EffectPointAt(temps).KiaiMode,
                stats = c == null ? null : new { stars = new { total = c.Attributs.StarRating }, bpm = new { common = c.Bpm }, ar = new { converted = c.AR }, cs = new { converted = c.CS }, od = new { converted = c.OD }, hp = new { converted = c.HP }, maxCombo = c.Attributs.MaxCombo },
                time = new { live = Math.Round(temps), firstObject = c?.Debut, lastObject = c?.Fin, rate = c?.Vitesse },
                beat = mesure == null ? null : new { start = mesure.Time, length = mesure.BeatLength, meter = mesure.TimeSignature.Numerator }, // temps exacts de la musique
                graph = c?.Courbe
            },
            performance = new { accuracy = c?.PpParPrecision },
            play = partie ?? new { }, resultsScreen = ecranResultat ?? new { }
        }, Json);
    }

    /// Mods choisis au menu, avec leurs reglages (DT a 1,3x), au meme format que les scores du jeu.
    string ModsDuMenu(Obj g)
    {
        var mods = new List<APIMod>();
        foreach (var a in g["SelectedMods"]["value"].Elements())
            if (mem.TypeDe(a, true) is { } t && t.IsSubclassOf(typeof(Mod)) && !t.IsAbstract) mods.Add(new APIMod(LireMod(new Obj(mem, a, t))));
        return mods.Count == 0 ? "" : Newtonsoft.Json.JsonConvert.SerializeObject(mods);
    }

    static readonly Dictionary<Type, PropertyInfo[]> reglages = [];
    internal static Mod LireMod(Obj o)
    {
        var mod = (Mod)Activator.CreateInstance(o.Type);
        if (!reglages.TryGetValue(o.Type, out var liste)) // les bool d'abord : « limites etendues » de DA doit etre pose avant ses valeurs
            liste = reglages[o.Type] = mod.GetSettingsSourceProperties().Select(p => p.Item2).OrderBy(p => p.PropertyType != typeof(Bindable<bool>) && p.PropertyType != typeof(BindableBool)).ToArray();
        foreach (var p in liste)
        {
            var valeur = p.PropertyType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly) ?? p.PropertyType.GetProperty("Value");
            var b = o[p.Name]; var t = valeur.PropertyType; object v;
            if (t == typeof(double)) v = b.Val<double>("value");
            else if (t == typeof(float)) v = b.Val<float>("value");
            else if (t == typeof(int)) v = b.Val<int>("value");
            else if (t == typeof(bool)) v = b.Val<byte>("value") != 0;
            else if (t == typeof(float?)) v = b.Val<float?>("value");
            else if (t == typeof(int?)) v = b.Val<int?>("value");
            else if (t.IsEnum && Enum.GetUnderlyingType(t) == typeof(int)) v = Enum.ToObject(t, b.Val<int>("value"));
            else continue;
            valeur.SetValue(p.GetValue(mod), v);
        }
        return mod;
    }

    Dictionary<HitResult, int> Statistiques(Obj dico)
    {
        var r = new Dictionary<HitResult, int>();
        if (dico.Nul) return r;
        var tab = dico["_entries"].Adresse; var n = dico.Val<int>("_count");
        if (tab == 0 || n == 0) return r;
        if (n is < 0 or > 100) throw new LectureRatee();
        for (var i = 0; i < n; i++) // case : empreinte, suivant, cle, valeur (4 entiers)
        {
            var e = tab + 16 + (ulong)i * 16;
            if (mem.Lire<int>(e + 4) < -1) continue; // case liberee
            var v = mem.Lire<int>(e + 12); if (v is < 0 or > 1000000) throw new LectureRatee();
            r[(HitResult)mem.Lire<int>(e + 8)] = v;
        }
        return r;
    }

    volatile bool directPret;
    /// Le calcul des pp se fait a part : la lecture n'attend jamais.
    void Preparer(string hash, string modsJson, Ruleset mode, bool enJeu)
    {
        var cle = hash + mode.ShortName + modsJson;
        if (cle != cleCalcul)
        {
            arret.Cancel(); arret = new(); cleCalcul = cle; calcul = null; directDemande = directPret = false;
            var f = Fichier(hash); if (f == null || !File.Exists(f)) return;
            var stop = arret.Token;
            Tache(() =>
            {
                Thread.Sleep(150); if (stop.IsCancellationRequested) return; // defilement rapide des maps
                var mods = modsJson == "" ? [] : Newtonsoft.Json.JsonConvert.DeserializeObject<APIMod[]>(modsJson).Select(m => m.ToMod(mode)).ToArray();
                var c = new Calcul(File.OpenRead(f), mode, mods, stop);
                if (!stop.IsCancellationRequested) calcul = c;
            }, stop);
        }
        if (enJeu && !directDemande && calcul is { } k) { directDemande = true; var stop = arret.Token; Tache(() => { k.PreparerDirect(stop); directPret = !stop.IsCancellationRequested; }, stop); }
    }
    static void Tache(Action a, CancellationToken stop) => new Thread(() => { try { a(); } catch (Exception e) when (!stop.IsCancellationRequested) { Journal.Ecrire("calcul : " + e); } catch { } }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();

    void ChargerFond(string hash, Calcul c, Obj travail)
    {
        FondPret = cleFond == hash;
        if (FondPret || c == null) return;
        string image = null; var nom = c.Carte.Metadata.BackgroundFile;
        foreach (var a in travail["BeatmapSetInfo"]["Files"].Elements())
        {
            var u = new Obj(mem, a, typeof(osu.Game.Models.RealmNamedFileUsage));
            if (string.Equals(u.Texte("Filename"), nom, StringComparison.OrdinalIgnoreCase)) { image = Fichier(u["File"].Texte("Hash")); break; }
        }
        Fond = image != null && File.Exists(image) ? image : null; cleFond = hash; FondPret = true;
    }
}
