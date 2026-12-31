using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SullysMiiBongo;

sealed record DiscordFriend(string Id, string Name, bool Muted, bool Speaking);

sealed class DiscordClient : IDisposable
{
    const string Redirect = "http://localhost";
    const int MaxFrame = 8 << 20;
    static readonly HttpClient Http = MakeClient();
    static readonly string[][] ScopeSets = [["rpc", "rpc.voice.read"], ["rpc"]];

    readonly string _pipePrefix = "discord-ipc-";
    readonly string _tokenBase = "https://discord.com/api/oauth2";

    public string Status { get; private set; } = "non connecté";
    public string? Login => _tokens?.Login;
    public string? Channel { get; private set; }
    public bool Connected { get; private set; }
    public bool HasAccount => _tokens != null;
    public event Action? Changed;
    public event Action? FriendsChanged;
    public event Action<string, bool>? Speaking;

    CancellationTokenSource? _cts;
    Tokens? _tokens;
    string _clientId = "";
    readonly object _gate = new();
    readonly List<DiscordFriend> _friends = new();

    sealed class Tokens
    {
        public string Access { get; set; } = "";
        public string Refresh { get; set; } = "";
        public string UserId { get; set; } = "";
        public string Login { get; set; } = "";
        public string ClientId { get; set; } = "";
    }

    sealed class RpcException(int code, string message) : Exception(message) { public int Code => code; }
    sealed class LoginException(string message) : Exception(message);

    public DiscordClient()
    {
        var test = Environment.GetEnvironmentVariable("SULLYS_MII_BONGO_DISCORD_TEST");
        if (test != null && Uri.TryCreate(test, UriKind.Absolute, out var u) && u.IsLoopback && u.Scheme == "http")
        {
            _tokenBase = test.TrimEnd('/') + "/oauth2";
            _pipePrefix = "sullys-discord-test-";
        }
        _tokens = LoadTokens();
    }

    static HttpClient MakeClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"SullysMiiBongo/{Updater.CurrentText}");
        return c;
    }

    public DiscordFriend[] Friends { get { lock (_gate) return _friends.ToArray(); } }

    void Set(string status, bool? connected = null)
    {
        Status = status;
        if (connected != null) Connected = connected.Value;
        Changed?.Invoke();
    }

    static string TokenFile => Path.Combine(AppPaths.SettingsDir, "discord.dat");

    static Tokens? LoadTokens()
    {
        try
        {
            if (!File.Exists(TokenFile)) return null;
            var t = JsonSerializer.Deserialize<Tokens>(Encoding.UTF8.GetString(TwitchClient.Dpapi.Unprotect(File.ReadAllBytes(TokenFile))));
            return t is { Access.Length: > 0 } ? t : null;
        }
        catch { return null; }
    }

    void SaveTokens()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.SettingsDir);
            if (_tokens == null) { if (File.Exists(TokenFile)) File.Delete(TokenFile); return; }
            File.WriteAllBytes(TokenFile, TwitchClient.Dpapi.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_tokens))));
        }
        catch { }
    }

    public void Start(string clientId) => Launch(clientId, false);
    public void StartLogin(string clientId) => Launch(clientId, true);

    void Launch(string clientId, bool login)
    {
        Halt();
        _clientId = clientId;
        if (!login && _tokens == null) { Set("non connecté : cliquez sur « Se connecter à Discord »", false); return; }
        if (!login && !string.Equals(_tokens!.ClientId, clientId, StringComparison.Ordinal)) { Set("l'identifiant a changé : reconnectez-vous", false); return; }
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(() => RunAsync(login, cts.Token));
    }

    void Halt()
    {
        var c = _cts;
        _cts = null;
        try { c?.Cancel(); } catch { }
        Connected = false;
        ClearFriends();
    }

    public void Stop()
    {
        Halt();
        Set(_tokens == null ? "non connecté" : "désactivé : l'appli n'écoute pas Discord", false);
    }

    public async Task LogoutAsync()
    {
        Halt();
        var t = _tokens;
        _tokens = null;
        SaveTokens();
        Set("déconnecté", false);
        if (t == null) return;
        try { using var r = await PostAsync("/token/revoke", new() { ["client_id"] = t.ClientId, ["token"] = t.Refresh.Length > 0 ? t.Refresh : t.Access }, CancellationToken.None); }
        catch { }
    }

    void ClearFriends()
    {
        bool had;
        lock (_gate) { had = _friends.Count > 0 || Channel != null; _friends.Clear(); Channel = null; }
        if (had) FriendsChanged?.Invoke();
    }

    async Task RunAsync(bool login, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = await OpenPipeAsync(ct);
                if (pipe == null)
                {
                    Set("en attente de Discord : ouvrez l'application Discord sur ce PC", false);
                    await Task.Delay(4000, ct);
                    continue;
                }
                await SessionAsync(pipe, login, ct);
                login = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (LoginException ex)
            {
                if (ct.IsCancellationRequested) return;
                ClearFriends();
                Set(ex.Message, false);
                return;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException or JsonException or RpcException or HttpRequestException)
            {
                if (ct.IsCancellationRequested) return;
                ClearFriends();
                Set(ex is RpcException or HttpRequestException ? "souci avec Discord, nouvel essai : " + ex.Message : "Discord s'est fermé, nouvel essai…", false);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                ErrorLog.Write(ex, "Discord");
                ClearFriends();
                Set("souci avec Discord, nouvel essai…", false);
            }
            try { await Task.Delay(4000, ct); } catch { return; }
        }
    }

    async Task<NamedPipeClientStream?> OpenPipeAsync(CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            var p = new NamedPipeClientStream(".", _pipePrefix + i, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await p.ConnectAsync(150, ct); return p; }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { await p.DisposeAsync(); }
            catch { await p.DisposeAsync(); throw; }
        }
        return null;
    }

    sealed class Rpc(NamedPipeClientStream pipe)
    {
        readonly SemaphoreSlim _write = new(1, 1);
        readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _waiting = new();
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<string, JsonElement>? OnEvent;

        public async Task SendAsync(int op, string json, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var frame = new byte[8 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, op);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length);
            body.CopyTo(frame, 8);
            await _write.WaitAsync(ct);
            try { await pipe.WriteAsync(frame, ct); await pipe.FlushAsync(ct); }
            finally { _write.Release(); }
        }

        public async Task<JsonElement> CallAsync(string cmd, JsonObject args, TimeSpan timeout, CancellationToken ct, string? evt = null)
        {
            var nonce = Guid.NewGuid().ToString();
            var tcs = _waiting[nonce] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var msg = new JsonObject { ["cmd"] = cmd, ["nonce"] = nonce, ["args"] = args };
                if (evt != null) msg["evt"] = evt;
                await SendAsync(1, msg.ToJsonString(), ct);
                return await tcs.Task.WaitAsync(timeout, ct);
            }
            finally { _waiting.TryRemove(nonce, out _); }
        }

        public async Task ReadAsync(CancellationToken ct)
        {
            var head = new byte[8];
            while (true)
            {
                await pipe.ReadExactlyAsync(head, ct);
                int op = BinaryPrimitives.ReadInt32LittleEndian(head), len = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4));
                if (len < 0 || len > MaxFrame) throw new IOException("message illisible");
                var body = new byte[len];
                await pipe.ReadExactlyAsync(body, ct);
                if (op == 3) { await SendAsync(4, Encoding.UTF8.GetString(body), ct); continue; }
                if (op is not (1 or 2)) continue;
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (op == 2)
                {
                    int code = Int(root, "code");
                    throw code == 4000 ? new LoginException("identifiant d'application inconnu de Discord : vérifiez l'ID copié") : new IOException(Str(root, "message"));
                }
                var evt = Str(root, "evt");
                var data = root.TryGetProperty("data", out var d) ? d.Clone() : default;
                if (evt == "READY") { Ready.TrySetResult(); continue; }
                if (Str(root, "nonce") is { Length: > 0 } nonce)
                {
                    if (!_waiting.TryGetValue(nonce, out var tcs)) continue;
                    if (evt == "ERROR") tcs.TrySetException(new RpcException(Int(data, "code"), Str(data, "message"))); else tcs.TrySetResult(data);
                }
                else if (evt.Length > 0 && evt != "ERROR") OnEvent?.Invoke(evt, data);
            }
        }

        public void Fail(Exception ex)
        {
            Ready.TrySetException(ex);
            foreach (var t in _waiting.Values) t.TrySetException(ex);
        }
    }

    static string Str(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static int Int(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
    static bool Bool(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    static readonly TimeSpan Short = TimeSpan.FromSeconds(10);

    async Task SessionAsync(NamedPipeClientStream pipe, bool login, CancellationToken outer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var ct = linked.Token;
        var rpc = new Rpc(pipe);
        var changes = System.Threading.Channels.Channel.CreateUnbounded<string>();
        string? channelId = null, hinted = null;
        var hintedAt = DateTime.MinValue;
        int checks = 0;
        rpc.OnEvent = (evt, data) =>
        {
            if (evt.StartsWith("VOICE_", StringComparison.Ordinal)) Alerts++;
            if (evt == "VOICE_CHANNEL_SELECT") changes.Writer.TryWrite(Str(data, "channel_id"));
            else if (evt is "SPEAKING_START" or "SPEAKING_STOP") SetSpeaking(Str(data, "user_id"), evt == "SPEAKING_START");
            else if (evt is "VOICE_STATE_CREATE" or "VOICE_STATE_UPDATE") Upsert(data);
            else if (evt == "VOICE_STATE_DELETE") Remove(data.TryGetProperty("user", out var u) ? Str(u, "id") : "");
        };
        Exception? broken = null;
        var reader = Task.Run(async () =>
        {
            try { await rpc.ReadAsync(ct); }
            catch (Exception ex) { broken = ex; rpc.Fail(ex); changes.Writer.TryComplete(ex); }
        });
        try
        {
            Set("connexion à Discord…", false);
            await rpc.SendAsync(0, new JsonObject { ["v"] = 1, ["client_id"] = _clientId }.ToJsonString(), ct);
            await rpc.Ready.Task.WaitAsync(Short, ct);
            if (login) await AuthorizeAsync(rpc, false, ct);
            await AuthenticateAsync(rpc, ct);
            await rpc.CallAsync("SUBSCRIBE", new JsonObject(), Short, ct, "VOICE_CHANNEL_SELECT");
            Set("connecté", true);
            while (true)
            {
                var data = await rpc.CallAsync("GET_SELECTED_VOICE_CHANNEL", new JsonObject(), Short, ct);
                var id = Str(data, "id") is { Length: > 0 } s ? s : null;
                if (id == null && hinted != null && DateTime.UtcNow - hintedAt < TimeSpan.FromSeconds(20))
                {
                    try { data = await rpc.CallAsync("GET_CHANNEL", new JsonObject { ["channel_id"] = hinted }, Short, ct); id = hinted; }
                    catch (RpcException ex) { Trouble = ex.Message; }
                }
                if (id != channelId)
                {
                    if (channelId != null) foreach (var e in VoiceEvents) try { await rpc.CallAsync("UNSUBSCRIBE", new JsonObject { ["channel_id"] = channelId }, Short, ct, e); } catch (RpcException) { }
                    channelId = id;
                    if (id != null)
                    {
                        foreach (var e in VoiceEvents) await rpc.CallAsync("SUBSCRIBE", new JsonObject { ["channel_id"] = id }, Short, ct, e);
                        var again = await rpc.CallAsync("GET_SELECTED_VOICE_CHANNEL", new JsonObject(), Short, ct);
                        if (Str(again, "id") == id) data = again;
                    }
                }
                Fill(id == null ? default : data);
                using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (checks < Recheck.Length) pause.CancelAfter(Recheck[checks++]);
                try
                {
                    var next = await changes.Reader.ReadAsync(pause.Token);
                    while (changes.Reader.TryRead(out var later)) next = later;
                    hinted = next.Length > 0 ? next : null;
                    hintedAt = DateTime.UtcNow;
                    checks = 0;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch when (broken is LoginException) { throw broken; }
        catch (System.Threading.Channels.ChannelClosedException) { throw broken ?? new IOException("connexion fermée"); }
        finally
        {
            linked.Cancel();
            try { await reader; } catch { }
        }
    }

    static readonly int[] Recheck = [1000, 3000, 6000];
    static readonly string[] VoiceEvents = ["VOICE_STATE_CREATE", "VOICE_STATE_UPDATE", "VOICE_STATE_DELETE", "SPEAKING_START", "SPEAKING_STOP"];

    async Task AuthorizeAsync(Rpc rpc, bool silent, CancellationToken ct)
    {
        if (!silent) Set("regardez Discord : autorisez l'application dans la fenêtre qui s'ouvre", false);
        Exception? last = null;
        foreach (var scopes in ScopeSets)
        {
            var verifier = Url64(RandomNumberGenerator.GetBytes(48));
            var args = new JsonObject
            {
                ["client_id"] = _clientId,
                ["scopes"] = new JsonArray(scopes.Select(s => (JsonNode)s!).ToArray()),
                ["code_challenge"] = Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
                ["code_challenge_method"] = "S256",
            };
            if (silent) args["prompt"] = "none";
            try
            {
                var data = await rpc.CallAsync("AUTHORIZE", args, silent ? Short : TimeSpan.FromMinutes(3), ct);
                await ExchangeAsync(new()
                {
                    ["client_id"] = _clientId, ["grant_type"] = "authorization_code", ["code"] = Str(data, "code"),
                    ["redirect_uri"] = Redirect, ["code_verifier"] = verifier,
                }, ct);
                return;
            }
            catch (RpcException ex) when (ex.Message.Contains("access_denied", StringComparison.OrdinalIgnoreCase)) { throw new LoginException("vous avez refusé l'autorisation dans Discord"); }
            catch (RpcException ex) { last = ex; if (!ex.Message.Contains("scope", StringComparison.OrdinalIgnoreCase)) break; }
            catch (TimeoutException) { throw new LoginException("aucune réponse dans Discord : réessayez et cliquez sur Autoriser"); }
        }
        throw new LoginException("Discord a refusé la connexion : " + (last?.Message is { Length: > 0 } m ? m : "raison inconnue"));
    }

    async Task AuthenticateAsync(Rpc rpc, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            var t = _tokens ?? throw new LoginException("non connecté : cliquez sur « Se connecter à Discord »");
            try
            {
                var data = await rpc.CallAsync("AUTHENTICATE", new JsonObject { ["access_token"] = t.Access }, Short, ct);
                if (data.TryGetProperty("user", out var user))
                {
                    t.UserId = Str(user, "id");
                    t.Login = Str(user, "global_name") is { Length: > 0 } g ? g : Str(user, "username");
                    SaveTokens();
                }
                return;
            }
            catch (RpcException) when (attempt == 0)
            {
                bool renewed = false;
                if (t.Refresh.Length > 0)
                    try { await ExchangeAsync(new() { ["client_id"] = _clientId, ["grant_type"] = "refresh_token", ["refresh_token"] = t.Refresh }, ct); renewed = true; }
                    catch (LoginException) { }
                if (!renewed)
                    try { await AuthorizeAsync(rpc, true, ct); }
                    catch (LoginException) { throw new LoginException("connexion expirée : cliquez sur « Se reconnecter »"); }
            }
            catch (RpcException ex) { throw new LoginException("Discord a refusé la connexion : " + ex.Message); }
        }
    }

    Task<HttpResponseMessage> PostAsync(string path, Dictionary<string, string> form, CancellationToken ct) => Http.PostAsync(_tokenBase + path, new FormUrlEncodedContent(form), ct);

    async Task ExchangeAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var resp = await PostAsync("/token", form, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429) throw new HttpRequestException("Discord est occupé");
        JsonElement r;
        try { using var doc = JsonDocument.Parse(text); r = doc.RootElement.Clone(); }
        catch (JsonException) { throw new LoginException("réponse illisible de Discord"); }
        var access = Str(r, "access_token");
        if (!resp.IsSuccessStatusCode || access.Length == 0)
        {
            var why = Str(r, "error_description") is { Length: > 0 } d ? d : Str(r, "error");
            throw new LoginException(why.Contains("redirect", StringComparison.OrdinalIgnoreCase)
                ? "ajoutez http://localhost dans « Redirects » (page OAuth2 de votre application Discord), puis réessayez"
                : "Discord a refusé la connexion : " + why);
        }
        var old = _tokens;
        _tokens = new Tokens { Access = access, Refresh = Str(r, "refresh_token"), ClientId = _clientId, UserId = old?.UserId ?? "", Login = old?.Login ?? "" };
        SaveTokens();
    }

    static string Url64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    DiscordFriend? Read(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("user", out var u)) return null;
        var id = Str(u, "id");
        if (id.Length == 0 || id == _tokens?.UserId || Bool(u, "bot")) return null;
        var name = Str(s, "nick") is { Length: > 0 } n ? n : Str(u, "global_name") is { Length: > 0 } g ? g : Str(u, "username");
        var v = s.TryGetProperty("voice_state", out var vs) ? vs : default;
        return new DiscordFriend(id, name, Bool(s, "mute") || Bool(v, "mute") || Bool(v, "self_mute") || Bool(v, "suppress"), false);
    }

    public int Seen { get; private set; }
    public int Alerts { get; private set; }
    public int Bots { get; private set; }
    public bool Me { get; private set; }
    public string? Trouble { get; private set; }

    void Fill(JsonElement channel)
    {
        lock (_gate)
        {
            var was = _friends.ToArray();
            var wasIn = Channel;
            var before = _friends.Where(f => f.Speaking).Select(f => f.Id).ToHashSet();
            Seen = Bots = 0;
            Me = false;
            _friends.Clear();
            Channel = channel.ValueKind == JsonValueKind.Object ? (Str(channel, "name") is { Length: > 0 } n ? n : "appel privé") : null;
            if (channel.ValueKind == JsonValueKind.Object && channel.TryGetProperty("voice_states", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var s in list.EnumerateArray())
                {
                    Seen++;
                    if (s.TryGetProperty("user", out var who)) { if (Bool(who, "bot")) Bots++; if (Str(who, "id") == _tokens?.UserId) Me = true; }
                    if (Read(s) is { } f && _friends.All(x => x.Id != f.Id)) _friends.Add(f with { Speaking = before.Contains(f.Id) });
                }
            var known = was.Select((f, i) => (f.Id, i)).ToDictionary(x => x.Id, x => x.i);
            _friends.Sort((a, b) => known.GetValueOrDefault(a.Id, int.MaxValue).CompareTo(known.GetValueOrDefault(b.Id, int.MaxValue)));
            if (wasIn == Channel && was.SequenceEqual(_friends)) return;
        }
        FriendsChanged?.Invoke();
        Changed?.Invoke();
    }

    void Upsert(JsonElement data)
    {
        if (Read(data) is not { } f) return;
        lock (_gate)
        {
            int i = _friends.FindIndex(x => x.Id == f.Id);
            if (i < 0) _friends.Add(f);
            else if (_friends[i] is var old && (old.Name != f.Name || old.Muted != f.Muted)) _friends[i] = f with { Speaking = old.Speaking && !f.Muted };
            else return;
        }
        FriendsChanged?.Invoke();
        Changed?.Invoke();
    }

    void Remove(string id)
    {
        bool gone;
        lock (_gate) gone = _friends.RemoveAll(x => x.Id == id) > 0;
        if (!gone) return;
        FriendsChanged?.Invoke();
        Changed?.Invoke();
    }

    void SetSpeaking(string id, bool on)
    {
        lock (_gate)
        {
            int i = _friends.FindIndex(x => x.Id == id);
            if (i < 0 || _friends[i].Speaking == on) return;
            _friends[i] = _friends[i] with { Speaking = on };
        }
        Speaking?.Invoke(id, on);
    }

    public void Dispose() => Halt();
}
