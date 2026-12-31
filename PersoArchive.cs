using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SullysMiiBongo;

static class PersoArchive
{
    public const string Extension = ".miiperso";
    public const string Format = "sullys-mii-bongo-personnage-complet";
    public const string Filter = "Personnage complet (*.miiperso)|*.miiperso";
    const long MaxTotal = 1L << 30;
    const int MaxEntries = 3000;

    static readonly string[] ModelExts = [".glb", ".gltf", ".fbx", ".obj", ".dae", ".3mf", ".stl", ".ply", ".zip"];
    static readonly string[] ImageExts = [".png", ".webp"];

    public static bool Protected(string model) => Regex.IsMatch(model, "gobelin|goblin", RegexOptions.IgnoreCase);

    public sealed record Summary(string Model, int Expressions, int Objects, int Animations, int Physics, List<string> Files, bool WithModel, long Bytes);

    static string Label(string model) => Regex.Replace(model, @"\.(glb|gltf|fbx|obj|dae|3mf|stl|ply|zip)$", "", RegexOptions.IgnoreCase);

    static JsonObject LoadLocal()
    {
        try { if (JsonNode.Parse(AppPaths.LoadPersoJson()) is JsonObject o) return o; } catch { }
        return new JsonObject { ["format"] = "sullys-mii-bongo-personnage", ["version"] = 1, ["items"] = new JsonArray() };
    }

    static string Str(JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    static IEnumerable<(JsonObject Obj, string Key, string Dir)> FileRefs(JsonObject item)
    {
        switch (Str(item, "type"))
        {
            case "expression":
                if (Str(item, "image").Length > 0) yield return (item, "image", "Expressions");
                break;
            case "objet":
                if (Str(item, "modele") is { Length: > 0 } m && !m.StartsWith("forme:", StringComparison.Ordinal)) yield return (item, "modele", "Accessoires");
                break;
            case "animation":
                if (item["objets"] is JsonArray objs)
                    foreach (var o in objs.OfType<JsonObject>())
                        if (Str(o, "modele") is { Length: > 0 } om && !om.StartsWith("forme:", StringComparison.Ordinal)) yield return (o, "modele", "Accessoires");
                break;
        }
    }

    static string DirFor(string kind) => kind == "Expressions" ? AppPaths.ExpressionsDir : kind == "Accessoires" ? AppPaths.AccessoiresDir : AppPaths.MiiDir;

    public static Summary Preview(string model, bool withModel) => Build(model, withModel, null);

    public static Summary Export(string model, bool withModel, string target)
    {
        var tmp = target + ".tmp";
        var s = Build(model, withModel, tmp);
        File.Move(tmp, target, true);
        return s;
    }

    static Summary Build(string model, bool withModel, string? zipPath)
    {
        if (withModel && Protected(model)) throw new InvalidOperationException("ce modèle ne peut pas être partagé");
        var local = LoadLocal();
        var items = (local["items"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(i => Str(i, "mii") is var m && (m.Length == 0 || string.Equals(m, model, StringComparison.OrdinalIgnoreCase)))
            .Select(i => (JsonObject)i.DeepClone()).ToList();
        var ids = items.Select(i => Str(i, "id")).ToHashSet();
        var physics = (local["physique"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(z => Str(z, "cible") is var c && (c.Length == 0 || (c == "mii" ? string.Equals(Str(z, "mii"), model, StringComparison.OrdinalIgnoreCase) : ids.Contains(c))))
            .Select(z => (JsonObject)z.DeepClone()).ToList();

        var files = new List<(string Entry, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
            foreach (var (obj, key, kind) in FileRefs(item))
            {
                var name = Path.GetFileName(Str(obj, key));
                var path = Path.Combine(DirFor(kind), name);
                if (File.Exists(path) && seen.Add(kind + "/" + name)) files.Add((kind + "/" + name, path));
            }
        if (withModel)
        {
            var mp = Path.Combine(AppPaths.MiiDir, Path.GetFileName(model));
            if (!File.Exists(mp)) throw new FileNotFoundException("modèle introuvable : " + model);
            files.Add(("Mii/" + Path.GetFileName(model), mp));
            var os = Path.Combine(AppPaths.MiiDir, Path.GetFileNameWithoutExtension(model) + ".os.json");
            if (File.Exists(os)) files.Add(("Mii/" + Path.GetFileName(os), os));
        }

        var manifest = new JsonObject
        {
            ["format"] = Format,
            ["version"] = 1,
            ["nom"] = Label(model),
            ["modeleOrigine"] = model,
            ["modele"] = withModel ? Path.GetFileName(model) : null,
            ["appli"] = Updater.CurrentText,
            ["date"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            ["items"] = new JsonArray(items.ToArray<JsonNode>()),
            ["physique"] = new JsonArray(physics.ToArray<JsonNode>()),
        };
        long bytes = files.Sum(f => new FileInfo(f.Path).Length);
        if (zipPath != null)
        {
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            var me = zip.CreateEntry("personnage.json", CompressionLevel.Optimal);
            using (var w = new StreamWriter(me.Open(), new System.Text.UTF8Encoding(false)))
                w.Write(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            var re = zip.CreateEntry("Lisez-moi.txt", CompressionLevel.Optimal);
            using (var w = new StreamWriter(re.Open(), new System.Text.UTF8Encoding(true)))
                w.Write($"""
                    Personnage « {Label(model)} » pour Sully's Mii-Bongo ({Updater.CurrentText}).

                    Pour l'utiliser : Sully's Mii-Bongo → Réglages → Personnage → 📥 Importer un personnage…, puis choisissez ce fichier.

                    Droits : les modèles 3D, images et objets de ce fichier appartiennent à leurs auteurs. Ne les utilisez et ne les
                    repartagez que si leurs auteurs le permettent.
                    """);
            foreach (var (entry, path) in files) zip.CreateEntryFromFile(path, entry, CompressionLevel.Optimal);
        }
        int Count(string t) => items.Count(i => Str(i, "type") == t);
        return new Summary(model, Count("expression"), Count("objet"), Count("animation"), physics.Count, files.Select(f => f.Entry).ToList(), withModel, bytes);
    }

    public sealed record Package(string File, string Name, string Origin, string? Model, string? App, string? Date, JsonArray Items, JsonArray Physics, Dictionary<string, ZipArchiveEntry> Entries, ZipArchive Zip) : IDisposable
    {
        public void Dispose() => Zip.Dispose();
        public int Count(string type) => Items.OfType<JsonObject>().Count(i => Str(i, "type") == type);
    }

    static bool Allowed(string dir, string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return dir switch
        {
            "Mii" => ModelExts.Contains(ext) || name.EndsWith(".os.json", StringComparison.OrdinalIgnoreCase),
            "Expressions" => ImageExts.Contains(ext),
            "Accessoires" => ModelExts.Contains(ext),
            _ => false,
        };
    }

    public static Package Open(string file)
    {
        var zip = ZipFile.OpenRead(file);
        try
        {
            if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("trop de fichiers dans l'archive");
            if (zip.Entries.Sum(e => e.Length) > MaxTotal) throw new InvalidDataException("archive trop grosse (plus de 1 Go une fois ouverte)");
            var me = zip.GetEntry("personnage.json") ?? throw new InvalidDataException("ce fichier n'est pas un personnage de Sully's Mii-Bongo");
            if (me.Length > 5_000_000) throw new InvalidDataException("personnage.json trop gros");
            JsonObject m;
            using (var r = new StreamReader(me.Open())) m = JsonNode.Parse(r.ReadToEnd()) as JsonObject ?? throw new InvalidDataException("personnage.json illisible");
            if (Str(m, "format") != Format) throw new InvalidDataException("ce fichier n'est pas un personnage de Sully's Mii-Bongo");
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in zip.Entries)
            {
                var parts = e.FullName.Replace('\\', '/').Split('/');
                if (parts.Length != 2 || parts[1].Length == 0 || parts[1] != Path.GetFileName(parts[1]) || !Allowed(parts[0], parts[1])) continue;
                entries[parts[0] + "/" + parts[1]] = e;
            }
            var items = m["items"] as JsonArray ?? [];
            if (items.Count > 400) throw new InvalidDataException("trop d'extras dans ce personnage");
            var model = Str(m, "modele");
            if (model.Length > 0 && !entries.ContainsKey("Mii/" + Path.GetFileName(model))) model = "";
            return new Package(file, Str(m, "nom") is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(file), Str(m, "modeleOrigine"),
                model.Length > 0 ? Path.GetFileName(model) : null, Str(m, "appli"), Str(m, "date"),
                (JsonArray)items.DeepClone(), (JsonArray)(m["physique"] as JsonArray ?? []).DeepClone(), entries, zip);
        }
        catch { zip.Dispose(); throw; }
    }

    static byte[] Hash(Stream s) { using var h = SHA256.Create(); return h.ComputeHash(s); }

    static string Place(ZipArchiveEntry e, string dir, string name)
    {
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, name);
        if (File.Exists(target))
        {
            byte[] want;
            using (var b = e.Open()) want = Hash(b);
            var ext = Path.GetExtension(name);
            foreach (var f in Directory.GetFiles(dir, "*" + ext).OrderBy(f => !string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase)))
            {
                if (new FileInfo(f).Length != e.Length) continue;
                using var a = File.OpenRead(f);
                if (Hash(a).AsSpan().SequenceEqual(want)) return Path.GetFileName(f);
            }
            name = AppPaths.FreeFileName(dir, Path.GetFileNameWithoutExtension(name), ext);
            target = Path.Combine(dir, name);
        }
        e.ExtractToFile(target, false);
        return name;
    }

    static string NewId() => "imp" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();

    public sealed record Result(string? Model, int Items, List<string> Renamed);

    public static Result Import(Package p, bool withModel)
    {
        var renamed = new List<string>();
        string? finalModel = null;
        if (withModel && p.Model != null)
        {
            finalModel = Place(p.Entries["Mii/" + p.Model], AppPaths.MiiDir, p.Model);
            if (!string.Equals(finalModel, p.Model, StringComparison.OrdinalIgnoreCase)) renamed.Add($"{p.Model} → {finalModel}");
            var osName = Path.GetFileNameWithoutExtension(p.Model) + ".os.json";
            var osTarget = Path.Combine(AppPaths.MiiDir, Path.GetFileNameWithoutExtension(finalModel) + ".os.json");
            if (p.Entries.TryGetValue("Mii/" + osName, out var oe) && !File.Exists(osTarget) && oe.Length < 2_000_000)
            {
                using var r = new StreamReader(oe.Open());
                if (JsonNode.Parse(r.ReadToEnd()) is JsonObject os)
                {
                    os["modele"] = finalModel;
                    File.WriteAllText(osTarget, os.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                }
            }
        }

        var local = LoadLocal();
        var localItems = local["items"] as JsonArray ?? [];
        local["items"] = localItems;
        var localPhys = local["physique"] as JsonArray ?? [];
        local["physique"] = localPhys;
        var usedIds = localItems.OfType<JsonObject>().Select(i => Str(i, "id")).Concat(localPhys.OfType<JsonObject>().Select(z => Str(z, "id"))).ToHashSet();
        var usedKeys = localItems.OfType<JsonObject>().Select(i => Str(i, "touche")).Where(t => t.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (localItems.Count + p.Items.Count > 500) throw new InvalidDataException("trop d'extras : supprimez-en quelques-uns avant d'importer");

        var placed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var idMap = new Dictionary<string, string>();
        int added = 0;
        foreach (var item in p.Items.OfType<JsonObject>().ToList())
        {
            var type = Str(item, "type");
            if (type is not ("expression" or "objet" or "animation")) continue;
            var it = (JsonObject)item.DeepClone();
            var id = Str(it, "id");
            if (id.Length == 0 || usedIds.Contains(id)) { var nid = NewId(); idMap[id] = nid; id = nid; it["id"] = id; }
            usedIds.Add(id);
            if (string.Equals(Str(it, "mii"), p.Origin, StringComparison.OrdinalIgnoreCase) && finalModel != null) it["mii"] = finalModel;
            var key = Str(it, "touche");
            if (key.Length > 0 && !usedKeys.Add(key)) it["touche"] = "";
            foreach (var (obj, k, kind) in FileRefs(it).ToList())
            {
                var name = Path.GetFileName(Str(obj, k));
                var entryKey = kind + "/" + name;
                if (!placed.TryGetValue(entryKey, out var final))
                {
                    if (!p.Entries.TryGetValue(entryKey, out var e)) continue;
                    final = Place(e, DirFor(kind), name);
                    placed[entryKey] = final;
                    if (!string.Equals(final, name, StringComparison.OrdinalIgnoreCase)) renamed.Add($"{name} → {final}");
                }
                obj[k] = final;
            }
            localItems.Add(it);
            added++;
        }
        foreach (var zone in p.Physics.OfType<JsonObject>())
        {
            var z = (JsonObject)zone.DeepClone();
            var cible = Str(z, "cible");
            if (cible == "mii")
            {
                if (finalModel != null && string.Equals(Str(z, "mii"), p.Origin, StringComparison.OrdinalIgnoreCase)) z["mii"] = finalModel;
            }
            else if (idMap.TryGetValue(cible, out var nc)) z["cible"] = nc;
            var zid = Str(z, "id");
            if (zid.Length == 0 || usedIds.Contains(zid)) z["id"] = NewId();
            usedIds.Add(Str(z, "id"));
            localPhys.Add(z);
        }
        using var doc = JsonDocument.Parse(local.ToJsonString());
        if (!AppPaths.SavePerso(doc.RootElement)) throw new IOException("le fichier Personnage.json n'a pas pu être enregistré");
        return new Result(finalModel, added, renamed);
    }
}
