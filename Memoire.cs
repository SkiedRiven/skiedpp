using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;

/// Lecture seule de la memoire d'osu!lazer, champs retrouves par leur nom.
/// Les positions viennent des DLL du jeu installe (meme calcul que le jeu) : pas de table par version.
sealed class Memoire : IDisposable
{
    [DllImport("kernel32")] static extern nint OpenProcess(int acces, bool herite, int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32")] static extern unsafe bool ReadProcessMemory(nint h, ulong adresse, void* tampon, nint taille, out nint lus);
    [DllImport("kernel32")] static extern nint VirtualQueryEx(nint h, ulong adresse, out Region r, nint taille);
    [StructLayout(LayoutKind.Sequential)] struct Region { public ulong Base, BaseAlloc; public uint ProtAlloc, Part; public ulong Taille; public uint Etat, Prot, Type, Fin; }

    const BindingFlags Tout = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    readonly nint poignee;
    readonly int pid;
    readonly string dac;
    readonly Dictionary<ulong, Type> types = [];
    readonly Dictionary<(Type, string), FieldInfo> champs = [];
    long dernierReleve;

    public Memoire(int pid, string dossierOsu)
    {
        this.pid = pid;
        // Copie : garder ouvert un fichier du dossier d'osu! bloquerait ses mises a jour.
        dac = Path.Combine(Path.GetTempPath(), "LecteurOsu", "mscordaccore.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dac));
        try { File.Copy(Path.Combine(dossierOsu, "mscordaccore.dll"), dac, true); } catch (IOException) when (File.Exists(dac)) { }
        poignee = OpenProcess(0x0410, false, pid); // PROCESS_VM_READ | PROCESS_QUERY_INFORMATION
        if (poignee == 0) throw new InvalidOperationException("osu! refuse la lecture (lance en administrateur ?)");
        ReleverTypes();
    }

    /// Lit notre propre memoire, pour le controle : aucun type a relever.
    public Memoire() { pid = Environment.ProcessId; poignee = OpenProcess(0x0410, false, pid); }
    public static unsafe ulong AdresseDe(object o) => *(ulong*)Unsafe.AsPointer(ref o);

    public void Dispose() => CloseHandle(poignee);

    public unsafe bool Lire(ulong adresse, Span<byte> tampon)
    {
        fixed (byte* p = tampon) return ReadProcessMemory(poignee, adresse, p, tampon.Length, out var lus) && lus == tampon.Length;
    }

    public T Lire<T>(ulong adresse)
    {
        Span<T> v = new T[1];
        if (adresse < 0x10000 || !Lire(adresse, MemoryMarshal.CreateSpan(ref Unsafe.As<T, byte>(ref v[0]), Unsafe.SizeOf<T>()))) throw new LectureRatee();
        return v[0];
    }

    /// Identite des objets : table des types charges par le jeu -> types des DLL.
    void ReleverTypes()
    {
        dernierReleve = Stopwatch.GetTimestamp(); Journal.Ecrire("releve des types");
        using var cible = DataTarget.AttachToProcess(pid, false);
        using var clr = cible.ClrVersions[0].CreateRuntime(dac, true); // le .NET d'osu! est une version maison, d'ou le controle de version coupe
        foreach (var m in clr.EnumerateModules())
        {
            var nom = Path.GetFileNameWithoutExtension(m.Name ?? "");
            if (Journal.Bavard) Journal.Ecrire("  module " + nom);
            if (!nom.StartsWith("osu") || nom.Contains("Resources") || nom.Contains(".resources")) continue;
            Assembly a;
            try { a = Assembly.Load(nom); } catch { continue; }
            foreach (var (mt, jeton) in m.EnumerateTypeDefToMethodTableMap())
                if (!types.ContainsKey(mt)) try { types[mt] = a.ManifestModule.ResolveType(jeton); } catch { }
        }
    }

    public Type TypeDe(ulong objet, bool insister = false)
    {
        if (objet == 0) return null;
        var mt = Lire<ulong>(objet) & ~7ul; // le ramasse-miettes marque les bits bas
        if (types.TryGetValue(mt, out var t)) return t;
        if (!insister || Stopwatch.GetElapsedTime(dernierReleve).TotalSeconds < 2) return null;
        ReleverTypes(); // un type charge depuis (premiere partie, premier ecran de resultats)
        return types.GetValueOrDefault(mt);
    }

    public static FieldInfo Chercher(Type t, string nom)
    {
        FieldInfo f = null;
        for (var x = t; x != null && f == null; x = x.BaseType) f = x.GetField(nom, Tout) ?? x.GetField($"<{nom}>k__BackingField", Tout);
        return f;
    }

    public FieldInfo Champ(Type t, string nom)
    {
        if (champs.TryGetValue((t, nom), out var f)) return f;
        return champs[(t, nom)] = Chercher(t, nom) ?? throw new MissingFieldException(t.FullName, nom);
    }

    /// Position dans l'objet : les 27 bits bas du second mot de FieldDesc (CoreCLR), plus l'en-tete de 8 octets.
    public static int Position(FieldInfo f) => (Marshal.ReadInt32(f.FieldHandle.Value + 12) & 0x7FFFFFF) + 8;

    /// Cherche l'unique objet d'un type dans la memoire du jeu (une fois au demarrage).
    public ulong Trouver(Type voulu, Func<Obj, bool> valide)
    {
        var mt = types.FirstOrDefault(p => p.Value == voulu).Key;
        if (mt == 0) { ReleverTypes(); return 0; }
        var tampon = new byte[1 << 20];
        for (ulong a = 0; VirtualQueryEx(poignee, a, out var r, Marshal.SizeOf<Region>()) != 0; a = r.Base + r.Taille)
        {
            if (r.Etat != 0x1000 || r.Type != 0x20000 || (r.Prot & 0xFF) != 4) continue; // memoire privee en lecture-ecriture
            for (ulong p = 0; p < r.Taille; p += (ulong)tampon.Length)
            {
                var n = (int)Math.Min((ulong)tampon.Length, r.Taille - p);
                if (!Lire(r.Base + p, tampon.AsSpan(0, n))) continue;
                var mots = MemoryMarshal.Cast<byte, ulong>(tampon.AsSpan(0, n & ~7));
                for (int i = 0, j; i < mots.Length && (j = mots[i..].IndexOf(mt)) >= 0; i += j + 1)
                {
                    var o = new Obj(this, r.Base + p + (ulong)(i + j) * 8, voulu);
                    try { if (valide(o)) return o.Adresse; } catch (LectureRatee) { }
                }
            }
        }
        return 0;
    }
}

sealed class LectureRatee : Exception { }

/// Un objet du jeu : o["Champ"] suit la reference, o.Val<T>("Champ") lit une valeur.
readonly record struct Obj(Memoire M, ulong Adresse, Type Type)
{
    public bool Nul => Adresse == 0;
    public Obj this[string champ]
    {
        get
        {
            var f = M.Champ(Type, champ);
            var a = M.Lire<ulong>(Adresse + (ulong)Memoire.Position(f));
            return new Obj(M, a, a == 0 ? f.FieldType : M.TypeDe(a) ?? f.FieldType);
        }
    }
    public T Val<T>(string champ) => M.Lire<T>(Adresse + (ulong)Memoire.Position(M.Champ(Type, champ)));
    /// Verifie que l'objet est bien du type attendu : ecarte une lecture faite pendant que le jeu deplace sa memoire.
    public Obj Est<T>() => typeof(T).IsAssignableFrom(M.TypeDe(Adresse)) ? this : throw new LectureRatee();
    public string Texte(string champ)
    {
        var s = M.Lire<ulong>(Adresse + (ulong)Memoire.Position(M.Champ(Type, champ)));
        if (s == 0) return "";
        var n = M.Lire<int>(s + 8);
        if (n is < 0 or > 20000) throw new LectureRatee();
        var c = new char[n];
        if (n > 0 && !M.Lire(s + 12, MemoryMarshal.AsBytes(c.AsSpan()))) throw new LectureRatee();
        return new string(c);
    }
    /// Elements d'un List<T> ou d'un tableau (en-tete de tableau : 16 octets).
    public IEnumerable<ulong> Elements()
    {
        if (Nul) yield break;
        var tete = M.Lire<ulong>(Adresse + 8);
        var (tab, n) = tete > 0x100000 ? (tete, M.Lire<int>(Adresse + 16)) : (Adresse, (int)tete);
        if (n is < 0 or > 5000) throw new LectureRatee();
        for (var i = 0; i < n; i++) yield return M.Lire<ulong>(tab + 16 + (ulong)i * 8);
    }
}
