using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Formats;
using osu.Game.IO;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Rulesets.Scoring;
using osu.Game.Scoring;
using osu.Game.Skinning;

/// Difficulte et pp d'une map, avec le calculateur du jeu lui-meme.
sealed class Calcul
{
    public readonly Beatmap Carte;
    public readonly Ruleset Mode;
    public readonly Mod[] Mods;
    public readonly DifficultyAttributes Attributs;
    public readonly double Vitesse;
    public readonly Dictionary<string, double> PpParPrecision = [];
    public readonly float AR, CS, OD, HP;
    public readonly double Bpm, Debut, Fin;
    public readonly int[] Courbe;
    List<TimedDifficultyAttributes> parObjet;
    readonly PerformanceCalculator pp;
    readonly Dictionary<HitResult, int> maximum;
    readonly int objets;

    public Calcul(Stream fichier, Ruleset mode, Mod[] mods, CancellationToken stop)
    {
        using var lecteur = new LineBufferedReader(fichier);
        Carte = Decoder.GetDecoder<Beatmap>(lecteur).Decode(lecteur);
        Mode = mode; Mods = mods;
        var travail = new CarteDeTravail(Carte);
        var jouable = travail.GetPlayableBeatmap(mode.RulesetInfo, mods, stop);
        var calc = mode.CreateDifficultyCalculator(travail);
        Attributs = calc.Calculate(mods, stop);
        pp = mode.CreatePerformanceCalculator();
        var score = mode.CreateScoreProcessor(); score.Mods.Value = mods; score.ApplyBeatmap(jouable);
        maximum = score.MaximumStatistics.ToDictionary();
        objets = jouable.HitObjects.Count;
        Vitesse = mods.OfType<IApplicableToRate>().Aggregate(1d, (v, m) => m.ApplyToRate(0, v));
        var d = mode.GetAdjustedDisplayDifficulty(Carte.BeatmapInfo, mods);
        (AR, CS, OD, HP) = (d.ApproachRate, d.CircleSize, d.OverallDifficulty, d.DrainRate);
        Bpm = 60000 / Carte.GetMostCommonBeatLength() * Vitesse;
        Debut = Carte.HitObjects.Count > 0 ? Carte.HitObjects[0].StartTime : 0;
        Fin = Carte.HitObjects.Count > 0 ? Carte.HitObjects.Max(o => (o as IHasDuration)?.EndTime ?? o.StartTime) : 0;
        Courbe = Intensite(Carte.HitObjects.Select(o => (o.StartTime, (o as IHasPosition)?.X ?? 0f, (o as IHasPosition)?.Y ?? 0f)).ToList(), Debut, Fin);
        PpParPrecision["100"] = Pp(maximum, Attributs.MaxCombo, 1, Attributs);
        if (mode.ShortName == "osu") foreach (var a in new[] { 99, 95 })
        {
            var ok = (int)Math.Round(objets * (100 - a) / 100d * 1.5);
            PpParPrecision[a.ToString()] = Pp(Avec(objets - ok, ok, 0, 0), Attributs.MaxCombo, a / 100d, Attributs);
        }
    }

    /// Silhouette de la map pour l'overlay : 64 valeurs de 0 a 100, cadence des notes et longueur des sauts melangees.
    internal static int[] Intensite(List<(double t, float x, float y)> notes, double debut, double fin)
    {
        const int N = 64; var somme = new double[N];
        if (notes.Count < 2 || fin <= debut) return new int[N];
        for (var i = 1; i < notes.Count; i++)
        {
            var saut = Math.Sqrt(Math.Pow(notes[i].x - notes[i - 1].x, 2) + Math.Pow(notes[i].y - notes[i - 1].y, 2));
            somme[Math.Clamp((int)((notes[i].t - debut) / (fin - debut) * N), 0, N - 1)] += 60 + saut;
        }
        var doux = Enumerable.Range(0, N).Select(i => (somme[Math.Max(0, i - 1)] + 2 * somme[i] + somme[Math.Min(N - 1, i + 1)]) / 4).ToArray();
        var max = doux.Max(); return doux.Select(v => max > 0 ? (int)Math.Round(v / max * 100) : 0).ToArray();
    }

    /// Plus long : difficulte objet par objet, seulement quand une partie commence.
    public void PreparerDirect(CancellationToken stop) { if (parObjet == null) parObjet = Mode.CreateDifficultyCalculator(new CarteDeTravail(Carte)).CalculateTimed(Mods, stop); }

    Dictionary<HitResult, int> Avec(int great, int ok, int meh, int miss)
        => new(maximum) { [HitResult.Great] = great, [HitResult.Ok] = ok, [HitResult.Meh] = meh, [HitResult.Miss] = miss };

    double Pp(Dictionary<HitResult, int> stats, int combo, double precision, DifficultyAttributes attr)
        => pp.Calculate(new ScoreInfo(Carte.BeatmapInfo, Mode.RulesetInfo) { Mods = Mods, Statistics = stats, MaximumStatistics = maximum, MaxCombo = combo, Accuracy = precision }, attr).Total;

    public double? PpDirect(Dictionary<HitResult, int> s, int combo, double precision, double temps)
    {
        var liste = parObjet; if (liste == null || liste.Count == 0) return null;
        var juges = N(s, HitResult.Great) + N(s, HitResult.Ok) + N(s, HitResult.Meh) + N(s, HitResult.Miss);
        if (juges == 0) return 0;
        var i = Mode.ShortName == "osu" ? Math.Min(juges, liste.Count) - 1 : liste.FindLastIndex(a => a.Time <= temps);
        return i < 0 ? 0 : Pp(s, combo, precision, liste[i].Attributes);
    }
    public double PpFini(Dictionary<HitResult, int> s, int combo, double precision) => Pp(s, combo, precision, Attributs);

    /// Le meme score sans miss, le reste de la map reussi.
    public double? PpSiFc(Dictionary<HitResult, int> s)
    {
        if (Mode.ShortName != "osu") return null;
        int ok = N(s, HitResult.Ok), meh = N(s, HitResult.Meh), great = objets - ok - meh;
        return great < 0 ? null : Pp(Avec(great, ok, meh, 0), Attributs.MaxCombo, (300d * great + 100 * ok + 50 * meh) / (300d * objets), Attributs);
    }
    public static int N(Dictionary<HitResult, int> s, HitResult r) => s.GetValueOrDefault(r);
}

sealed class CarteDeTravail(Beatmap carte) : WorkingBeatmap(carte.BeatmapInfo, null)
{
    protected override IBeatmap GetBeatmap() => carte;
    public override Texture GetBackground() => null;
    protected override Track GetBeatmapTrack() => null;
    protected override ISkin GetSkin() => null;
    public override Stream GetStream(string chemin) => null;
}
