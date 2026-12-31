using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace SullysMiiBongo;

sealed class Updater
{
    public const string Repo = "Le1Sully/sullys-mii-bongo-releases";
    const string ExeName = "Sully's Mii-Bongo.exe";

    public static Version Current { get; } = ReadCurrent();
    public static string CurrentText => $"{Current.Major}.{Current.Minor}.{Current.Build}";

    static readonly HttpClient Http = MakeClient();

    public static bool CanInstall =>
        Environment.ProcessPath is { } p
        && Path.GetFileName(p).Equals(ExeName, StringComparison.OrdinalIgnoreCase)
        && !File.Exists(Path.ChangeExtension(p, ".dll"));

    public string Status { get; private set; } = "";
    public string? Latest { get; private set; }
    public string? Notes { get; private set; }
    public string? PageUrl { get; private set; }
    public bool Available { get; private set; }
    public bool Busy { get; private set; }
    public event Action? Changed;

    string? _assetUrl;
    long _assetSize;
    string? _assetDigest;

    static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"SullysMiiBongo/{CurrentText}");
        return c;
    }

    static Version ReadCurrent()
    {
        var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    void Set(string status)
    {
        Status = status;
        Changed?.Invoke();
    }

    public async Task CheckAsync()
    {
        if (Busy) return;
        Busy = true;
        Available = false;
        Set("recherche d'une mise à jour…");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await Http.SendAsync(req, cts.Token);
            if (resp.StatusCode == HttpStatusCode.NotFound) { Status = "aucune version publiée pour l'instant"; return; }
            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429) { Status = "GitHub limite les recherches pour le moment : réessayez dans une heure"; return; }
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var r = doc.RootElement;
            var tag = r.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var online)) { Status = "version en ligne illisible : " + tag; return; }
            online = new Version(online.Major, online.Minor, Math.Max(0, online.Build));
            Latest = $"{online.Major}.{online.Minor}.{online.Build}";
            Notes = r.TryGetProperty("body", out var b) ? b.GetString() : null;
            PageUrl = r.TryGetProperty("html_url", out var h) ? h.GetString() : null;
            _assetUrl = null;
            _assetDigest = null;
            if (r.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                    if (a.GetProperty("name").GetString() is { } n && n.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                    {
                        _assetUrl = a.GetProperty("browser_download_url").GetString();
                        _assetSize = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                        _assetDigest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                        break;
                    }
            if (online <= Current) { Status = $"à jour : vous avez la dernière version ({CurrentText})"; return; }
            if (_assetUrl == null || !_assetUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                Status = $"la version {Latest} est en ligne, mais sans fichier à télécharger";
                return;
            }
            Available = true;
            Status = $"nouvelle version {Latest} disponible (vous avez la {CurrentText})";
        }
        catch (OperationCanceledException) { Status = "GitHub ne répond pas : réessayez plus tard"; }
        catch (HttpRequestException ex) { Status = "pas de connexion à GitHub : " + ex.Message; }
        catch (Exception ex) { Status = "recherche impossible : " + ex.Message; }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }

    public async Task<bool> InstallAsync()
    {
        if (Busy || !Available || _assetUrl == null) return false;
        if (!CanInstall)
        {
            Set("installation automatique impossible ici (version de développement) : téléchargez le zip depuis GitHub");
            return false;
        }
        Busy = true;
        var exe = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(exe)!;
        var newExe = Path.Combine(dir, StagedName);
        var tmpZip = Path.Combine(Path.GetTempPath(), $"SullysMiiBongo-{Latest}-{Environment.ProcessId}.zip");
        Set($"téléchargement de la version {Latest}…");
        try
        {
            using (var resp = await Http.GetAsync(_assetUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? _assetSize;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(tmpZip);
                var buf = new byte[1 << 16];
                long done = 0;
                int n, shown = -1;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    done += n;
                    if (total <= 0) continue;
                    int pct = (int)(done * 100 / total);
                    if (pct != shown) { shown = pct; Set($"téléchargement de la version {Latest} : {pct} %"); }
                }
            }
            Set("vérification du fichier téléchargé…");
            var (ok, why) = VerifyDigest(tmpZip, _assetDigest);
            if (!ok) throw new InvalidDataException(why);
            Log(why);
            Set("installation…");
            using (var zip = ZipFile.OpenRead(tmpZip))
            {
                var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals(ExeName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("le fichier téléchargé ne contient pas l'appli");
                var prefix = entry.FullName[..^entry.Name.Length];
                entry.ExtractToFile(newExe, true);
                using (var f = File.OpenRead(newExe))
                    if (f.Length < 1_000_000 || f.ReadByte() != 'M' || f.ReadByte() != 'Z')
                        throw new InvalidDataException("l'appli téléchargée est invalide");
                var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
                foreach (var e in zip.Entries)
                {
                    if (e.Name.Length == 0 || !e.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    var rel = e.FullName[prefix.Length..];
                    if (rel != "Lisez-moi.md" && !rel.StartsWith("Licences/", StringComparison.Ordinal)) continue;
                    var target = Path.GetFullPath(Path.Combine(dir, rel));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    e.ExtractToFile(target, true);
                }
            }
            Available = false;
            Status = $"version {Latest} téléchargée, redémarrage…";
            Log($"version {Latest} prête : {newExe}");
            StagedExe = newExe;
            return true;
        }
        catch (Exception ex)
        {
            Status = "mise à jour impossible : " + ex.Message;
            Log("échec du téléchargement : " + ex.Message);
            try { File.Delete(newExe); } catch { }
            return false;
        }
        finally
        {
            try { File.Delete(tmpZip); } catch { }
            Busy = false;
            Changed?.Invoke();
        }
    }

    public static (bool Ok, string Message) VerifyDigest(string file, string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return (true, "pas d'empreinte SHA-256 publiée pour ce fichier (ancienne release) : installé sans vérification");
        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return (true, $"empreinte d'un type inconnu ({digest.Split(':')[0]}) : installé sans vérification");
        var expected = digest[7..].Trim();
        string actual;
        using (var f = File.OpenRead(file)) actual = Convert.ToHexString(SHA256.HashData(f));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            Log($"empreinte SHA-256 différente : attendue {expected.ToLowerInvariant()}, reçue {actual.ToLowerInvariant()}");
            return (false, "le fichier téléchargé ne correspond pas à celui publié sur GitHub (empreinte SHA-256 différente) : rien n'a été installé, réessayez plus tard");
        }
        return (true, "empreinte SHA-256 vérifiée : " + actual.ToLowerInvariant());
    }

    public const string StagedName = "Sully's Mii-Bongo.update.exe";
    public const string PreviousName = "Sully's Mii-Bongo.previous.exe";
    public const string StartedSignal = "SullysMiiBongo_UpdateStarted";
    const int StartTimeoutSeconds = 45;
    public string? StagedExe { get; private set; }

    static string LogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sully's Mii-Bongo", "mise-a-jour.log");

    public static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {line}{Environment.NewLine}");
        }
        catch { }
    }

    public static void StopOld(int pid, string appExe, TimeSpan wait)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (path != null && !path.StartsWith(appExe, StringComparison.OrdinalIgnoreCase)) { Log($"processus {pid} ignoré : {path}"); return; }
            if (p.WaitForExit((int)wait.TotalMilliseconds)) return;
            Log($"l'ancienne appli ({pid}) ne se ferme pas : arrêt forcé");
            p.Kill();
            p.WaitForExit(5000);
        }
        catch { }
    }

    static bool CopyRetry(string from, string to)
    {
        for (int i = 0; i < 50; i++)
        {
            try { File.Copy(from, to, true); return true; }
            catch (Exception ex) { if (i == 49) Log($"copie impossible de {Path.GetFileName(from)} vers {Path.GetFileName(to)} : " + ex.Message); else Thread.Sleep(200); }
        }
        return false;
    }

    static string? VersionOf(string exe)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(exe);
            return v.FileMajorPart + v.FileMinorPart + v.FileBuildPart > 0 ? $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}" : null;
        }
        catch { return null; }
    }

    static (string Path, DateTime Stamp, string? Version)? _previousCache;

    public static string? PreviousVersion
    {
        get
        {
            if (Environment.ProcessPath is not { } p) return null;
            var prev = Path.Combine(Path.GetDirectoryName(p)!, PreviousName);
            if (!File.Exists(prev)) return null;
            var stamp = File.GetLastWriteTimeUtc(prev);
            if (_previousCache is { } c && c.Path == prev && c.Stamp == stamp) return c.Version;
            var v = VersionOf(prev) ?? "?";
            _previousCache = (prev, stamp, v);
            return v;
        }
    }

    public static void FinishUpdate(int oldPid)
    {
        var self = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(self)!;
        var target = Path.Combine(dir, ExeName);
        var previous = Path.Combine(dir, PreviousName);
        Log($"fin de mise à jour vers {CurrentText}, attente de l'ancienne appli ({oldPid})");
        StopOld(oldPid, target, TimeSpan.FromSeconds(20));
        bool saved = File.Exists(target) && CopyRetry(target, previous);
        if (saved) Log($"version précédente gardée : {PreviousName} ({VersionOf(previous) ?? "?"})");
        bool copied = CopyRetry(self, target);
        Log(copied ? $"version {CurrentText} installée" : "l'ancienne version est gardée");
        if (!copied)
        {
            StartApp(target, dir, "")?.Dispose();
            return;
        }
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, StartedSignal);
        started.Reset();
        using var app = StartApp(target, dir, "--after-update");
        if (app == null) { RollBack(target, previous, dir, saved, "elle n'a pas pu être lancée"); return; }
        var deadline = DateTime.UtcNow.AddSeconds(StartTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (started.WaitOne(250)) { Log($"version {CurrentText} bien démarrée"); return; }
            if (app.HasExited)
            {
                RollBack(target, previous, dir, saved, $"elle s'est arrêtée au lancement (code {app.ExitCode})");
                return;
            }
        }
        Log($"pas de signal de démarrage après {StartTimeoutSeconds} s : arrêt de la nouvelle version");
        try { app.Kill(); app.WaitForExit(5000); } catch { }
        RollBack(target, previous, dir, saved, $"elle n'a pas fini de démarrer en {StartTimeoutSeconds} s");
    }

    static Process? StartApp(string exe, string dir, string args)
    {
        try { return Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = dir }); }
        catch (Exception ex) { Log("redémarrage impossible : " + ex.Message); return null; }
    }

    static void RollBack(string target, string previous, string dir, bool saved, string why)
    {
        Log($"la version {CurrentText} ne démarre pas : {why}");
        if (!saved || !File.Exists(previous)) { Log("pas de version précédente à remettre"); return; }
        if (!CopyRetry(previous, target)) return;
        var back = VersionOf(target) ?? "précédente";
        Log($"retour à la version {back}");
        try { File.Delete(previous); } catch { }
        StartApp(target, dir, $"--rolled-back {CurrentText}")?.Dispose();
    }

    public static bool StartRollback(int pid)
    {
        if (!CanInstall || Environment.ProcessPath is not { } exe) return false;
        var dir = Path.GetDirectoryName(exe)!;
        if (!File.Exists(Path.Combine(dir, PreviousName))) return false;
        var helper = Path.Combine(dir, StagedName);
        if (!CopyRetry(exe, helper)) return false;
        Log($"retour demandé à la version précédente ({PreviousVersion}) depuis {CurrentText}");
        try
        {
            Process.Start(new ProcessStartInfo(helper, $"--finish-rollback {pid}") { UseShellExecute = false, WorkingDirectory = dir })?.Dispose();
            return true;
        }
        catch (Exception ex) { Log("retour impossible : " + ex.Message); return false; }
    }

    public static void FinishRollback(int oldPid)
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath!)!;
        var target = Path.Combine(dir, ExeName);
        var previous = Path.Combine(dir, PreviousName);
        var swap = Path.Combine(dir, ExeName + ".old-swap");
        StopOld(oldPid, target, TimeSpan.FromSeconds(20));
        var from = VersionOf(target);
        if (!CopyRetry(target, swap)) { Log("retour annulé"); StartApp(target, dir, "")?.Dispose(); return; }
        if (!CopyRetry(previous, target))
        {
            CopyRetry(swap, target);
            Log("retour annulé");
            StartApp(target, dir, "")?.Dispose();
            return;
        }
        CopyRetry(swap, previous);
        try { File.Delete(swap); } catch { }
        Log($"retour de la version {from} à la version {VersionOf(target)} (la {from} est gardée comme version précédente)");
        StartApp(target, dir, "")?.Dispose();
    }

    public static void SignalStarted()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(StartedSignal, out var h)) using (h) h.Set();
        }
        catch { }
    }

    public static void CleanupOld()
    {
        if (Environment.ProcessPath is not { } p) return;
        var dir = Path.GetDirectoryName(p)!;
        new Thread(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                bool left = false;
                foreach (var f in Directory.GetFiles(dir, ExeName + ".old*").Append(Path.Combine(dir, StagedName)))
                {
                    if (!File.Exists(f)) continue;
                    try { File.Delete(f); } catch { left = true; }
                }
                if (!left) return;
                Thread.Sleep(250);
            }
        }) { IsBackground = true, Name = "UpdateCleanup" }.Start();
    }
}
