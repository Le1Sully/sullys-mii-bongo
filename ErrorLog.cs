namespace SullysMiiBongo;

static class ErrorLog
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sully's Mii-Bongo");
    public static string FilePath => Path.Combine(Dir, "erreurs.log");
    const long MaxBytes = 1_000_000;

    static readonly object Gate = new();
    static long _lastBubble;

    public static Action<string>? Bubble;
    public static DateTime? LastTime { get; private set; }
    public static string? LastMessage { get; private set; }
    public static int Count { get; private set; }

    public static void Install()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception, "interface");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write(e.ExceptionObject as Exception, e.IsTerminating ? "arrêt de l'appli" : "tâche de fond", e.ExceptionObject?.ToString());
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            e.SetObserved();
            Report(e.Exception, "tâche non surveillée");
        };
    }

    public static void Report(Exception? ex, string where)
    {
        Write(ex, where);
        var b = Bubble;
        if (b == null) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastBubble) < 30_000) return;
        Interlocked.Exchange(ref _lastBubble, now);
        try { b(Short(ex)); } catch { }
    }

    static string Short(Exception? ex)
    {
        var inner = ex;
        while (inner is AggregateException { InnerException: { } i }) inner = i;
        var msg = inner?.Message ?? "erreur inconnue";
        return msg.Length > 120 ? msg[..117] + "…" : msg;
    }

    public static void Write(Exception? ex, string where, string? fallback = null)
    {
        lock (Gate)
        {
            LastTime = DateTime.Now;
            LastMessage = Short(ex);
            Count++;
            try
            {
                Directory.CreateDirectory(Dir);
                var f = new FileInfo(FilePath);
                if (f.Exists && f.Length > MaxBytes)
                {
                    var old = Path.Combine(Dir, "erreurs.ancien.log");
                    File.Copy(FilePath, old, true);
                    File.Delete(FilePath);
                }
                File.AppendAllText(FilePath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] version {Updater.CurrentText}, {where}{Environment.NewLine}" +
                    $"{ex?.ToString() ?? fallback ?? "erreur inconnue"}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
        }
    }

    public static void Try(string what, Action a)
    {
        try { a(); }
        catch (Exception ex) { Write(ex, "fermeture : " + what); }
    }
}
