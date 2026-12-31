using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SullysMiiBongo;

sealed record TwitchEvent(string Type, string User, int Amount, string Reward, string Text);

sealed class TwitchClient : IDisposable
{
    public const string Scopes = "moderator:read:followers channel:read:subscriptions bits:read channel:read:redemptions";
    static readonly HttpClient Http = MakeClient();

    readonly string _idBase = "https://id.twitch.tv/oauth2";
    readonly string _apiBase = "https://api.twitch.tv/helix";
    readonly string _wsUrl = "wss://eventsub.wss.twitch.tv/ws?keepalive_timeout_seconds=30";
    readonly string _activateBase = "https://www.twitch.tv/";

    public string Status { get; private set; } = "non connecté";
    public string? Login => _tokens?.Login;
    public string? UserCode { get; private set; }
    public string? ActivateUrl { get; private set; }
    public bool Connected { get; private set; }
    public bool HasAccount => _tokens != null;
    public event Action<TwitchEvent>? Event;
    public event Action? Changed;

    CancellationTokenSource? _cts;
    Tokens? _tokens;
    readonly object _gate = new();
    readonly Queue<string> _seen = new();
    DateTime _lastValidate = DateTime.MinValue;

    sealed class Tokens
    {
        public string Access { get; set; } = "";
        public string Refresh { get; set; } = "";
        public string UserId { get; set; } = "";
        public string Login { get; set; } = "";
        public string ClientId { get; set; } = "";
    }

    sealed class AuthException(string message) : Exception(message);

    public TwitchClient()
    {
        var test = Environment.GetEnvironmentVariable("SULLYS_MII_BONGO_TWITCH_TEST");
        if (test != null && Uri.TryCreate(test, UriKind.Absolute, out var u) && u.IsLoopback && u.Scheme == "http")
        {
            var b = test.TrimEnd('/');
            _idBase = b + "/oauth2";
            _apiBase = b + "/helix";
            _wsUrl = "ws://" + u.Authority + "/ws";
            _activateBase = b + "/";
        }
        _tokens = LoadTokens();
    }

    static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"SullysMiiBongo/{Updater.CurrentText}");
        return c;
    }

    void Set(string status, bool? connected = null)
    {
        Status = status;
        if (connected != null) Connected = connected.Value;
        Changed?.Invoke();
    }

    static string TokenFile => Path.Combine(AppPaths.SettingsDir, "twitch.dat");

    static Tokens? LoadTokens()
    {
        try
        {
            if (!File.Exists(TokenFile)) return null;
            var json = Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(TokenFile)));
            var t = JsonSerializer.Deserialize<Tokens>(json);
            return t is { Access.Length: > 0, UserId.Length: > 0 } ? t : null;
        }
        catch { return null; }
    }

    void SaveTokens()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.SettingsDir);
            if (_tokens == null) { if (File.Exists(TokenFile)) File.Delete(TokenFile); return; }
            File.WriteAllBytes(TokenFile, Dpapi.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_tokens))));
        }
        catch { }
    }

    public void Start(string clientId)
    {
        Stop();
        if (_tokens == null) { Set("non connecté : cliquez sur « Se connecter à Twitch »", false); return; }
        if (!string.Equals(_tokens.ClientId, clientId, StringComparison.Ordinal))
        { Set("l'identifiant client a changé : reconnectez-vous", false); return; }
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => RunAsync(cts.Token));
    }

    public void Stop()
    {
        var c = _cts;
        _cts = null;
        try { c?.Cancel(); } catch { }
        UserCode = null;
        ActivateUrl = null;
        Set(_tokens == null ? "non connecté" : $"en pause (compte {_tokens.Login})", false);
    }

    public void StartLogin(string clientId)
    {
        Stop();
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoginAsync(clientId, cts.Token));
    }

    public async Task LogoutAsync()
    {
        Stop();
        var t = _tokens;
        _tokens = null;
        SaveTokens();
        Set("déconnecté", false);
        if (t == null) return;
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = t.ClientId, ["token"] = t.Access });
            using var _ = await Http.PostAsync(_idBase + "/revoke", content);
        }
        catch { }
    }

    async Task LoginAsync(string clientId, CancellationToken ct)
    {
        try
        {
            Set("demande d'un code à Twitch…", false);
            JsonElement dev;
            using (var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = clientId, ["scopes"] = Scopes }))
            using (var resp = await Http.PostAsync(_idBase + "/device", content, ct))
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    Set(resp.StatusCode == HttpStatusCode.BadRequest
                        ? "Twitch refuse cet identifiant client : vérifiez-le, et que l'application est de type « Public »"
                        : $"Twitch répond {(int)resp.StatusCode} : réessayez plus tard", false);
                    return;
                }
                dev = JsonDocument.Parse(text).RootElement.Clone();
            }
            var deviceCode = dev.GetProperty("device_code").GetString()!;
            UserCode = dev.GetProperty("user_code").GetString();
            var uri = dev.TryGetProperty("verification_uri", out var vu) ? vu.GetString() : null;
            ActivateUrl = uri != null && uri.StartsWith(_activateBase, StringComparison.OrdinalIgnoreCase) ? uri : _activateBase + "activate";
            int interval = Math.Max(1, dev.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5);
            var expires = DateTime.UtcNow.AddSeconds(dev.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 1800);
            Set($"sur la page Twitch qui vient de s'ouvrir, vérifiez le code {UserCode} et autorisez l'appli", false);
            OpenActivatePage();
            while (DateTime.UtcNow < expires)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId, ["scopes"] = Scopes, ["device_code"] = deviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                });
                using var resp = await Http.PostAsync(_idBase + "/token", content, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    var tok = JsonDocument.Parse(text).RootElement;
                    _tokens = new Tokens
                    {
                        Access = tok.GetProperty("access_token").GetString() ?? "",
                        Refresh = tok.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "",
                        ClientId = clientId,
                    };
                    UserCode = null;
                    ActivateUrl = null;
                    if (!await ValidateAsync(ct)) { _tokens = null; Set("connexion refusée par Twitch : réessayez", false); return; }
                    SaveTokens();
                    await RunAsync(ct);
                    return;
                }
                if (text.Contains("authorization_pending")) continue;
                if (text.Contains("slow_down")) { interval += 5; continue; }
                UserCode = null;
                ActivateUrl = null;
                Set(text.Contains("access_denied") ? "autorisation refusée sur Twitch" : "code expiré ou refusé : recommencez la connexion", false);
                return;
            }
            UserCode = null;
            ActivateUrl = null;
            Set("code expiré : recommencez la connexion", false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UserCode = null;
            ActivateUrl = null;
            Set("connexion impossible : " + ex.Message, false);
        }
    }

    public void OpenActivatePage()
    {
        var url = ActivateUrl;
        if (url == null || !url.StartsWith(_activateBase, StringComparison.OrdinalIgnoreCase) || _activateBase != "https://www.twitch.tv/") return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    async Task<bool> ValidateAsync(CancellationToken ct)
    {
        var t = _tokens!;
        using var req = new HttpRequestMessage(HttpMethod.Get, _idBase + "/validate");
        req.Headers.Authorization = new AuthenticationHeaderValue("OAuth", t.Access);
        using var resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) return false;
        resp.EnsureSuccessStatusCode();
        var v = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)).RootElement;
        t.UserId = v.GetProperty("user_id").GetString() ?? "";
        t.Login = v.GetProperty("login").GetString() ?? "";
        _lastValidate = DateTime.UtcNow;
        return t.UserId.Length > 0;
    }

    async Task<bool> RefreshAsync(CancellationToken ct)
    {
        var t = _tokens;
        if (t == null || t.Refresh.Length == 0) return false;
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = t.ClientId, ["grant_type"] = "refresh_token", ["refresh_token"] = t.Refresh,
        });
        using var resp = await Http.PostAsync(_idBase + "/token", content, ct);
        if (!resp.IsSuccessStatusCode) return false;
        var tok = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)).RootElement;
        t.Access = tok.GetProperty("access_token").GetString() ?? "";
        if (tok.TryGetProperty("refresh_token", out var rt) && rt.GetString() is { Length: > 0 } r) t.Refresh = r;
        SaveTokens();
        return true;
    }

    async Task EnsureTokenAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow - _lastValidate < TimeSpan.FromMinutes(55)) return;
        if (await ValidateAsync(ct)) { SaveTokens(); return; }
        if (await RefreshAsync(ct) && await ValidateAsync(ct)) { SaveTokens(); return; }
        throw new AuthException("accès Twitch expiré ou révoqué : reconnectez-vous");
    }

    async Task RunAsync(CancellationToken ct)
    {
        int fails = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnsureTokenAsync(ct);
                await SessionAsync(ct);
                fails = 0;
            }
            catch (OperationCanceledException) { return; }
            catch (AuthException ex) { Set(ex.Message, false); return; }
            catch (Exception ex) { fails++; Set("connexion à Twitch perdue, nouvel essai… (" + ex.Message + ")", false); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(fails, 5))), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    sealed class Socket(ClientWebSocket ws, string id, int keepalive)
    {
        public ClientWebSocket Ws = ws;
        public string Id = id;
        public int Keepalive = keepalive;
    }

    async Task<Socket> OpenAsync(string url, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(new Uri(url), t.Token);
            var msg = await ReceiveAsync(ws, t.Token) ?? throw new IOException("Twitch a fermé la connexion");
            var root = JsonDocument.Parse(msg).RootElement;
            if (root.GetProperty("metadata").GetProperty("message_type").GetString() != "session_welcome") throw new IOException("réponse inattendue de Twitch");
            var session = root.GetProperty("payload").GetProperty("session");
            int ka = session.TryGetProperty("keepalive_timeout_seconds", out var k) && k.ValueKind == JsonValueKind.Number ? k.GetInt32() : 30;
            return new Socket(ws, session.GetProperty("id").GetString()!, ka);
        }
        catch { ws.Dispose(); throw; }
    }

    static async Task<string?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16384];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (ms.Length > 1_000_000) throw new IOException("message trop long");
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    async Task SessionAsync(CancellationToken ct)
    {
        Set("connexion à Twitch…", false);
        var s = await OpenAsync(_wsUrl, ct);
        try
        {
            var missing = await SubscribeAllAsync(s.Id, ct);
            Set(missing.Count == 0 ? $"connecté au compte {_tokens!.Login}" : $"connecté au compte {_tokens!.Login}, sauf : {string.Join(", ", missing)}", true);
            while (!ct.IsCancellationRequested)
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(s.Keepalive + 10));
                string? msg;
                try { msg = await ReceiveAsync(s.Ws, t.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("Twitch ne répond plus"); }
                if (msg == null) throw new IOException("Twitch a fermé la connexion");
                var root = JsonDocument.Parse(msg).RootElement;
                var meta = root.GetProperty("metadata");
                switch (meta.GetProperty("message_type").GetString())
                {
                    case "notification":
                        if (meta.TryGetProperty("message_id", out var mid) && !FirstTime(mid.GetString() ?? "")) break;
                        var payload = root.GetProperty("payload");
                        var type = payload.GetProperty("subscription").GetProperty("type").GetString() ?? "";
                        if (Parse(type, payload.GetProperty("event")) is { } ev) Event?.Invoke(ev);
                        break;
                    case "session_reconnect":
                        var url = root.GetProperty("payload").GetProperty("session").GetProperty("reconnect_url").GetString();
                        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var ru) || ru.Host != new Uri(_wsUrl).Host || ru.Scheme != new Uri(_wsUrl).Scheme)
                            throw new IOException("adresse de reconnexion inattendue");
                        var next = await OpenAsync(url, ct);
                        try { await s.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
                        s.Ws.Dispose();
                        s = next;
                        break;
                    case "revocation":
                        var rtype = root.GetProperty("payload").GetProperty("subscription").GetProperty("type").GetString();
                        Set($"Twitch a retiré l'accès à « {rtype} » : reconnectez-vous", true);
                        break;
                }
                if (DateTime.UtcNow - _lastValidate > TimeSpan.FromMinutes(55)) await EnsureTokenAsync(ct);
            }
        }
        finally
        {
            try { await s.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
            s.Ws.Dispose();
            if (!ct.IsCancellationRequested) Connected = false;
        }
    }

    bool FirstTime(string id)
    {
        lock (_gate)
        {
            if (id.Length == 0) return true;
            if (_seen.Contains(id)) return false;
            _seen.Enqueue(id);
            while (_seen.Count > 200) _seen.Dequeue();
            return true;
        }
    }

    static readonly (string Type, string Version, string Nom)[] Subscriptions =
    [
        ("channel.follow", "2", "follows"),
        ("channel.subscribe", "1", "abonnements"),
        ("channel.subscription.message", "1", "réabonnements"),
        ("channel.subscription.gift", "1", "abonnements offerts"),
        ("channel.cheer", "1", "bits"),
        ("channel.raid", "1", "raids"),
        ("channel.channel_points_custom_reward_redemption.add", "1", "points de chaîne"),
    ];

    async Task<List<string>> SubscribeAllAsync(string sessionId, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var (type, version, nom) in Subscriptions)
        {
            var uid = _tokens!.UserId;
            object condition = type switch
            {
                "channel.follow" => new { broadcaster_user_id = uid, moderator_user_id = uid },
                "channel.raid" => new { to_broadcaster_user_id = uid },
                _ => new { broadcaster_user_id = uid },
            };
            var body = JsonSerializer.Serialize(new { type, version, condition, transport = new { method = "websocket", session_id = sessionId } });
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, _apiBase + "/eventsub/subscriptions")
                { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.Access);
                req.Headers.Add("Client-Id", _tokens.ClientId);
                using var resp = await Http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.Conflict) break;
                if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    if (!await RefreshAsync(ct)) throw new AuthException("accès Twitch expiré : reconnectez-vous");
                    continue;
                }
                missing.Add(nom);
                break;
            }
        }
        return missing;
    }

    static TwitchEvent? Parse(string type, JsonElement e)
    {
        string S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int N(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        string Msg() => e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("text", out var t) ? t.GetString() ?? "" : S("message");
        string Who(string k) => S(k) is { Length: > 0 } n ? n : "anonyme";
        return type switch
        {
            "channel.follow" => new TwitchEvent("follow", Who("user_name"), 0, "", ""),
            "channel.subscribe" => e.TryGetProperty("is_gift", out var g) && g.ValueKind == JsonValueKind.True ? null : new TwitchEvent("sub", Who("user_name"), 1, "", ""),
            "channel.subscription.message" => new TwitchEvent("sub", Who("user_name"), Math.Max(1, N("cumulative_months")), "", Msg()),
            "channel.subscription.gift" => new TwitchEvent("gift", Who("user_name"), Math.Max(1, N("total")), "", ""),
            "channel.cheer" => new TwitchEvent("bits", Who("user_name"), N("bits"), "", Msg()),
            "channel.raid" => new TwitchEvent("raid", Who("from_broadcaster_user_name"), N("viewers"), "", ""),
            "channel.channel_points_custom_reward_redemption.add" => new TwitchEvent("points", Who("user_name"),
                e.TryGetProperty("reward", out var r) && r.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0,
                e.TryGetProperty("reward", out var r2) && r2.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "", S("user_input")),
            _ => null,
        };
    }

    public void Dispose() => Stop();

    internal static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob input, string? desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob input, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr p);

        static byte[] Run(byte[] data, bool protect)
        {
            var h = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var input = new Blob { Size = data.Length, Data = h.AddrOfPinnedObject() };
                bool ok = protect
                    ? CryptProtectData(ref input, "Sully's Mii-Bongo Twitch", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
                if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally { LocalFree(output.Data); }
            }
            finally { h.Free(); }
        }

        public static byte[] Protect(byte[] data) => Run(data, true);
        public static byte[] Unprotect(byte[] data) => Run(data, false);
    }
}
