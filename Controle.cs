using System.Text;
using osu.Framework.Bindables;
using osu.Framework.Screens;
using osu.Framework.Timing;
using osu.Game.Beatmaps;
using osu.Game.Models;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Scoring;
using osu.Game.Scoring;
using osu.Game.Screens.Play;
using osu.Game.Screens.Ranking;

/// Verifie que l'osu! installe a encore tout ce que l'appli lit, et que le calcul des pp marche. Renvoie les problemes.
static class Controle
{
    public static List<string> Lancer()
    {
        var soucis = new List<string>();
        void Champs(Type t, params string[] noms)
        {
            foreach (var n in noms) if (Memoire.Chercher(t, n) == null) soucis.Add($"{t.Name}.{n} introuvable");
        }
        Champs(Lecteur.TypeJeu, "ScreenStack", "Beatmap", "Ruleset", "SelectedMods", "beatmapClock");
        Champs(typeof(ScreenStack), "stack");
        Champs(typeof(Stack<IScreen>), "_array", "_size");
        Champs(typeof(Bindable<int>), "value");
        Champs(typeof(WorkingBeatmap), "BeatmapInfo", "BeatmapSetInfo");
        Champs(typeof(BeatmapInfo), "Hash", "MD5Hash", "Metadata", "OnlineID", "DifficultyName");
        Champs(typeof(BeatmapMetadata), "Title", "TitleUnicode", "Artist", "ArtistUnicode");
        Champs(typeof(BeatmapSetInfo), "Files");
        Champs(typeof(RealmNamedFileUsage), "File", "Filename");
        Champs(typeof(RealmFile), "Hash");
        Champs(typeof(RulesetInfo), "ShortName");
        Champs(typeof(FramedBeatmapClock), "finalClockSource");
        Champs(typeof(FramedClock), "CurrentTime");
        Champs(typeof(Player), "Score", "ScoreProcessor");
        Champs(typeof(ScoreProcessor), "Combo");
        Champs(typeof(ResultsScreen), "SelectedScore");
        Champs(typeof(Score), "ScoreInfo");
        Champs(typeof(ScoreInfo), "ModsJson", "statistics", "MaxCombo", "Accuracy", "RankInt");
        Champs(typeof(Dictionary<HitResult, int>), "_entries", "_count");

        try
        {
            var map = new StringBuilder("osu file format v14\n\n[Difficulty]\nHPDrainRate:5\nCircleSize:4\nOverallDifficulty:8\nApproachRate:9\nSliderMultiplier:1.4\nSliderTickRate:1\n\n[TimingPoints]\n0,300,4,2,1,50,1,0\n\n[HitObjects]\n");
            for (var i = 0; i < 100; i++) map.Append($"{(i % 2 == 0 ? 100 : 400)},{100 + i % 5 * 40},{1000 + i * 150},1,0\n");
            var c = new Calcul(new MemoryStream(Encoding.UTF8.GetBytes(map.ToString())), Lecteur.Modes["osu"], [], default);
            c.PreparerDirect(default);
            var tout = new Dictionary<HitResult, int> { [HitResult.Great] = 100 };
            double ss = c.PpParPrecision["100"], fin = c.PpDirect(tout, 100, 1, 0) ?? 0, rate = c.PpFini(new() { [HitResult.Great] = 90, [HitResult.Miss] = 10 }, 50, .9);
            if (!(ss > 1 && Math.Abs(fin - ss) < 0.01 && rate < ss)) soucis.Add($"calcul des pp incoherent (SS {ss:0.##}, en direct {fin:0.##}, avec miss {rate:0.##})");
        }
        catch (Exception e) { soucis.Add("calcul des pp : " + e.Message); }
        try { Relire(soucis); } catch (Exception e) { soucis.Add("relecture : " + e.Message); }
        return soucis;
    }

    /// Relit en memoire des objets du jeu dont on connait les valeurs : prouve que les positions sont justes.
    static void Relire(List<string> soucis)
    {
        var dt = new OsuModDoubleTime(); dt.SpeedChange.Value = 1.3;
        var da = new OsuModDifficultyAdjust(); da.ExtendedLimits.Value = true; da.ApproachRate.Value = 10.7f;
        var score = new ScoreInfo { MaxCombo = 1234, Accuracy = 0.9876 };
        using var moi = new Memoire();
        Obj O(object o) => new(moi, Memoire.AdresseDe(o), o.GetType());
        Mod l1, l2; int combo; double precision;
        var fige = GC.TryStartNoGCRegion(8 << 20); // les objets ne doivent pas bouger pendant la lecture
        try { l1 = Lecteur.LireMod(O(dt)); l2 = Lecteur.LireMod(O(da)); combo = O(score).Val<int>("MaxCombo"); precision = O(score).Val<double>("Accuracy"); }
        finally { if (fige) try { GC.EndNoGCRegion(); } catch (InvalidOperationException) { } }
        if (combo != 1234 || precision != 0.9876) soucis.Add($"score mal relu ({combo}, {precision})");
        if (((OsuModDoubleTime)l1).SpeedChange.Value != 1.3) soucis.Add("reglage de DT mal relu");
        if (l2 is not OsuModDifficultyAdjust d || d.ApproachRate.Value != 10.7f || d.CircleSize.Value != null) soucis.Add("reglages de DA mal relus");
    }
}
