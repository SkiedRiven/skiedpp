using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

static class Journal
{
    static readonly string Fichier = Path.Combine(AppContext.BaseDirectory, "lecteur-osu.log");
    public static readonly bool Bavard = Environment.GetCommandLineArgs().Contains("--bavard");
    public static void Vider() { try { if (File.Exists(Fichier) && new FileInfo(Fichier).Length > 1_000_000) File.Delete(Fichier); } catch { } }
    public static void Ecrire(string s) { try { lock (Fichier) File.AppendAllText(Fichier, $"{DateTime.Now:dd/MM HH:mm:ss} {s}\n"); } catch { } }
}

static class Program
{
    const int Port = 24051;
    static readonly ConcurrentDictionary<WebSocket, byte> clients = new();
    static volatile string statut = "En attente d'osu!", fond;
    static string dossierOsu;
    static volatile byte[] derniere;
    static volatile bool incompatible, prevenu, fondPret;

    [STAThread]
    static void Main(string[] args)
    {
        using var unique = new Mutex(true, "LecteurOsuSkiedRiven", out var premier);
        if (!premier) return;
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal; // une tache planifiee lance en priorite basse
        Journal.Vider(); Journal.Ecrire("demarrage");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Journal.Ecrire("plantage : " + e.ExceptionObject);
        new Thread(Serveur) { IsBackground = true }.Start();
        new Thread(Boucle) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
        if (!args.Contains("--rester")) new Thread(SuivreObs) { IsBackground = true }.Start();

        using var icone = new NotifyIcon { Icon = Icone(), Visible = true, Text = "Lecteur osu!" };
        var menu = new ContextMenuStrip(); var ligne = menu.Items.Add(statut); ligne.Enabled = false;
        menu.Items.Add("Ouvrir le journal", null, (_, _) => Process.Start("notepad.exe", Path.Combine(AppContext.BaseDirectory, "lecteur-osu.log")));
        menu.Items.Add("Quitter", null, (_, _) => Application.Exit());
        menu.Opening += (_, _) => ligne.Text = statut;
        icone.ContextMenuStrip = menu;
        var t = new System.Windows.Forms.Timer { Interval = 1000, Enabled = true }; t.Tick += (_, _) =>
        {
            if (incompatible && !prevenu) { prevenu = true; icone.ShowBalloonTip(15000, "Lecteur osu!", "Cette version d'osu! a change : appli a mettre a jour. Tosu prend le relais s'il tourne.", ToolTipIcon.Warning); }
            var s = statut; icone.Text = s.Length > 120 ? s[..120] : s; };
        Application.Run();
    }

    /// Rond neon dessine, pour ne pas trainer de fichier.
    static Icon Icone()
    {
        var b = new Bitmap(32, 32); using var g = Graphics.FromImage(b); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fondNoir = new SolidBrush(Color.FromArgb(18, 12, 8)); g.FillEllipse(fondNoir, 1, 1, 30, 30);
        using var braise = new Pen(Color.FromArgb(232, 135, 74), 5); g.DrawEllipse(braise, 5, 5, 22, 22);
        using var creme = new Pen(Color.FromArgb(255, 227, 176), 2.5f); g.DrawEllipse(creme, 5, 5, 22, 22);
        return Icon.FromHandle(b.GetHicon());
    }

    /// Lance avec OBS : se ferme une minute apres lui.
    static void SuivreObs()
    {
        var vu = false; var absent = 0;
        while (true) { Thread.Sleep(5000); if (Process.GetProcessesByName("obs64").Length > 0) { vu = true; absent = 0; } else if (vu && ++absent >= 12) { Journal.Ecrire("OBS ferme, arret"); Application.Exit(); return; } }
    }

    static void Boucle()
    {
        DateTime versionChargee = default;
        while (true)
        {
            try
            {
                var p = Process.GetProcessesByName("osu!").FirstOrDefault();
                string exe = null; try { exe = p?.MainModule?.FileName; } catch { }
                var dll = exe == null ? null : Path.Combine(Path.GetDirectoryName(exe), "osu.Game.dll");
                if (dll == null || !File.Exists(dll) || DateTime.Now - p.StartTime < TimeSpan.FromSeconds(8)) { statut = "En attente d'osu!"; Thread.Sleep(2000); continue; }
                var version = File.GetLastWriteTimeUtc(dll);
                if (versionChargee == default) { dossierOsu = Path.GetDirectoryName(dll); AssemblyLoadContext.Default.Resolving += Charger; versionChargee = version; }
                else if (version != versionChargee) { Journal.Ecrire("osu! mis a jour, redemarrage"); Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & start \"\" \"{Environment.ProcessPath}\"") { CreateNoWindow = true, UseShellExecute = false }); Application.Exit(); return; }
                try { Suivre(p); }
                catch (Exception e) when (e is MissingMemberException or TypeLoadException or TypeInitializationException or FileNotFoundException) { Incompatible([e.Message]); }
                if (incompatible) while (!p.HasExited) Thread.Sleep(2000);
            }
            catch (Exception e) { statut = "Erreur, voir le journal"; Journal.Ecrire(e.ToString()); Thread.Sleep(5000); }
        }
    }

    /// Lu en memoire : le fichier reste libre pour les mises a jour d'osu!.
    static System.Reflection.Assembly Charger(AssemblyLoadContext c, System.Reflection.AssemblyName n)
    {
        var f = Path.Combine(dossierOsu, n.Name + ".dll");
        return File.Exists(f) ? c.LoadFromStream(new MemoryStream(File.ReadAllBytes(f))) : null;
    }

    static void Incompatible(List<string> soucis)
    {
        foreach (var s in soucis) Journal.Ecrire("INCOMPATIBLE : " + s);
        statut = "osu! a change : appli a mettre a jour"; incompatible = true; derniere = null; fond = null; fondPret = true;
        foreach (var c in clients.Keys) c.Abort(); // l'overlay passe alors sur tosu
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // ses types viennent d'osu! : a ne charger qu'apres Resolving
    static void Suivre(Process p)
    {
        var v = FileVersionInfo.GetVersionInfo(Path.Combine(dossierOsu, "osu.Game.dll")).FileVersion;
        if (Controle.Lancer() is { Count: > 0 } soucis) { Incompatible(soucis); return; }
        Journal.Ecrire($"osu! {v} : controle ok");
        using var lecteur = new Lecteur(p, dossierOsu);
        Journal.Ecrire($"attache a osu! ({p.Id})");
        int ratees = 0; string derniereErreur = null;
        while (!p.HasExited)
        {
            var debut = Stopwatch.GetTimestamp();
            try
            {
                if (lecteur.Lire() is { } json) { derniere = json; fond = lecteur.Fond; fondPret = lecteur.FondPret; statut = lecteur.Resume; ratees = 0; Diffuser(json); }
            }
            catch (LectureRatee) { if (++ratees % 100 == 0) Journal.Ecrire($"{ratees} lectures ratees de suite"); }
            catch (MissingMemberException) { throw; }
            catch (Exception e) when (e is not OutOfMemoryException) { var m = e.ToString(); if (m != derniereErreur) Journal.Ecrire("lecture : " + (derniereErreur = m)); Thread.Sleep(500); }
            Thread.Sleep(Math.Max(10, 100 - (int)Stopwatch.GetElapsedTime(debut).TotalMilliseconds));
        }
        Journal.Ecrire("osu! ferme"); derniere = "{\"state\":{\"number\":0},\"beatmap\":{}}"u8.ToArray(); fond = null; Diffuser(derniere);
    }

    static void Diffuser(byte[] json)
    {
        foreach (var c in clients.Keys)
            try { using var d = new CancellationTokenSource(1000); c.SendAsync(json, WebSocketMessageType.Text, true, d.Token).GetAwaiter().GetResult(); }
            catch { clients.TryRemove(c, out _); c.Dispose(); }
    }

    static void Serveur()
    {
        var s = new HttpListener(); s.Prefixes.Add($"http://localhost:{Port}/");
        try { s.Start(); } catch (Exception e) { Journal.Ecrire("port occupe : " + e.Message); statut = $"Port {Port} occupe"; return; }
        while (true) { var c = s.GetContext(); _ = Task.Run(() => Repondre(c)); }
    }

    static async Task Repondre(HttpListenerContext c)
    {
        try
        {
            var image = c.Request.Url.AbsolutePath == "/files/beatmap/background";
            // l'overlay demande le fond des qu'il voit la map : on attend le bon plutot que de rendre rien ou le precedent
            for (var i = 0; image && !fondPret && i < 100; i++) await Task.Delay(50);
            if (c.Request.IsWebSocketRequest && !incompatible)
            {
                var ws = (await c.AcceptWebSocketAsync(null)).WebSocket; clients[ws] = 0;
                var t = new byte[256]; // garde la connexion et voit la fermeture
                try { while (ws.State == WebSocketState.Open && (await ws.ReceiveAsync(t, default)).MessageType != WebSocketMessageType.Close) { } } catch { }
                clients.TryRemove(ws, out _); ws.Dispose(); return;
            }
            var r = c.Response; r.Headers["Cache-Control"] = "no-store";
            if (image && fondPret && fond is { } f)
            {
                var b = await File.ReadAllBytesAsync(f); r.ContentType = b.Length > 1 && b[0] == 0x89 ? "image/png" : "image/jpeg"; await r.OutputStream.WriteAsync(b);
            }
            else if (c.Request.Url.AbsolutePath == "/json") { r.ContentType = "application/json"; await r.OutputStream.WriteAsync(derniere ?? "{}"u8.ToArray()); }
            else r.StatusCode = 404;
            r.Close();
        }
        catch { try { c.Response.Abort(); } catch { } }
    }
}
