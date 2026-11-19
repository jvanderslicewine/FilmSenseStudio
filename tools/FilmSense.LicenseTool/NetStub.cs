using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using FilmSense.Licensing;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FilmSense.LicenseTool;

/// <summary>
/// A clock for the network selftest: the wall clock and the monotonic clock move only when the test moves them, and its
/// timers (the scheduler's 60 s look, the request timeouts) fire on the way, each at its own instant, in order.
/// <see cref="JumpWall"/> moves only the wall clock, firing nothing, as a computer waking from sleep sees it.
/// </summary>
internal sealed class FakeTime : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _wall;
    private long _mono = TimeSpan.TicksPerDay;   // monotonic ticks; never 0

    public FakeTime(DateTimeOffset start) => _wall = start;

    public DateTimeOffset Now => GetUtcNow();
    public override DateTimeOffset GetUtcNow() { lock (_gate) return _wall; }
    public override long GetTimestamp() { lock (_gate) return _mono; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Moves both clocks forward by <paramref name="by"/>, firing every timer due on the way at its instant.</summary>
    public void Advance(TimeSpan by)
    {
        long target;
        lock (_gate) target = _mono + Math.Max(0, by.Ticks);
        while (true)
        {
            FakeTimer? next = null;
            lock (_gate)
            {
                foreach (var t in _timers)
                    if (t.DueAt is { } due && due <= target && (next is null || due < next.DueAt)) next = t;
                if (next is null)
                {
                    _wall += TimeSpan.FromTicks(target - _mono);
                    _mono = target;
                    return;
                }
                long at = next.DueAt!.Value;
                if (at > _mono)
                {
                    _wall += TimeSpan.FromTicks(at - _mono);
                    _mono = at;
                }
                next.DueAt = next.Period > 0 ? at + next.Period : null;
            }
            next.Fire();
        }
    }

    /// <summary>Moves both clocks to the next timer due within <paramref name="max"/> and fires it (or by
    /// <paramref name="max"/> when none is due); returns how far the clocks moved. A test that waits for the work a timer
    /// started before it moves on never has a later timer (a request timeout) fire under that work.</summary>
    public TimeSpan AdvanceToNext(TimeSpan max)
    {
        FakeTimer? next = null;
        long start;
        lock (_gate)
        {
            start = _mono;
            long target = _mono + Math.Max(0, max.Ticks);
            foreach (var t in _timers)
                if (t.DueAt is { } due && due <= target && (next is null || due < next.DueAt)) next = t;
            long at = next is null ? target : Math.Max(next.DueAt!.Value, _mono);
            _wall += TimeSpan.FromTicks(at - _mono);
            _mono = at;
            if (next != null) next.DueAt = next.Period > 0 ? at + next.Period : null;
        }
        next?.Fire();
        lock (_gate) return TimeSpan.FromTicks(_mono - start);
    }

    /// <summary>The wall clock jumps (sleep, or someone changes the clock); the monotonic clock stands still and no
    /// timer fires.</summary>
    public void JumpWall(TimeSpan by) { lock (_gate) _wall += by; }

    private sealed class FakeTimer(FakeTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long? DueAt;
        public long Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._mono + Math.Max(0, dueTime.Ticks);
                Period = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? 0 : period.Ticks;
                if (!owner._timers.Contains(this)) owner._timers.Add(this);
            }
            return true;
        }

        public void Fire()
        {
            try { callback(state); }
            catch (Exception ex) { Console.WriteLine($"FakeTime: a timer callback threw {ex.GetType().Name}: {ex.Message}"); }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                DueAt = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}

/// <summary>One request the stub received; <see cref="Bom"/> tells whether its raw body began with a UTF-8 BOM.</summary>
internal sealed record StubRequest(string Route, string Body, JObject? Json, string? UserAgent, string? ContentType, DateTimeOffset At, bool Bom = false)
{
    /// <summary>The activation the request is about: a check-in's embedded file's, or a deactivation's.</summary>
    public string? ActivationId => Route switch
    {
        "checkin" when Json?["license"] is JValue { Type: JTokenType.String, Value: string text } => TryTerms(text)?.ActivationId,
        "deactivate" => (string?)Json?["activationId"],
        _ => null,
    };

    /// <summary>The embedded license text of a check-in.</summary>
    public string? License => Route == "checkin" ? (string?)Json?["license"] : null;

    private static LicenseTerms? TryTerms(string text)
    {
        try { return LicenseTerms.Read(text); }
        catch (LicenseException) { return null; }
    }
}

/// <summary>What the stub does with one request instead of its default answer.</summary>
internal sealed record StubAction
{
    public int Status { get; init; } = 200;
    /// <summary>The body to send (with <see cref="ContentType"/>); null with a non-200 status sends an empty body.</summary>
    public string? Body { get; init; }
    public string ContentType { get; init; } = "application/json";
    public string? Location { get; init; }
    /// <summary>Real-time wait before answering.</summary>
    public TimeSpan Delay { get; init; }
    /// <summary>Drop the connection without an answer.</summary>
    public bool Drop { get; init; }
    /// <summary>Never answer (the connection stays open until the client gives up or the stub stops).</summary>
    public bool Hold { get; init; }
    /// <summary>Do the default work (commit an activation, a deactivation), then drop the connection.</summary>
    public bool CommitThenDrop { get; init; }

    public static StubAction Json(int status, object body) => new() { Status = status, Body = JsonConvert.SerializeObject(body) };
    public static StubAction Error(int status, string code, string message) => Json(status, new { error = message, code });
    public static StubAction Html(int status, string html = "<html><body>Sign in to the network</body></html>") => new() { Status = status, Body = html, ContentType = "text/html" };
}

/// <summary>A license the stub sells.</summary>
internal sealed class StubLicense
{
    public required string Number { get; init; }
    public string Licensee { get; set; } = "Net Test Optics";
    public string Expires { get; set; } = "9999-12-31";
    public bool Trial { get; set; }
    public bool WhiteLabel { get; set; }
    /// <summary>active, suspended, revoked or expired: the Activate-1 refusals.</summary>
    public string Status { get; set; } = "active";
}

/// <summary>An activation row the stub keeps (§5.1, much simplified).</summary>
internal sealed class StubRow
{
    public required string Id { get; init; }
    public required string Number { get; init; }
    public required string M1 { get; set; }
    public string? H1 { get; set; }
    public string Label { get; set; } = "";
    public List<string> Dkhs { get; } = [];
}

/// <summary>
/// The selftest's license server: a localhost HttpListener on a free port that answers the three app routes as §5.4–§5.6
/// describe them (much simplified: identity by m1 and h1, retire, seats unlimited), signing License-2 and CheckIn-1 with
/// a throwaway key the selftest trusts via LicenseTrust.UseForTesting. Every request is recorded; a test's
/// <see cref="Behavior"/> can answer any request its own way (an error, HTML, a redirect, a delay, a dropped or held
/// connection).
/// </summary>
internal sealed class NetStub : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ECDsa _key;
    private readonly string _kid;
    private readonly object _gate = new();
    private readonly List<HttpListenerContext> _held = [];
    private readonly CancellationTokenSource _stop = new();
    private int _rows;

    public NetStub(ECDsa key, string kid, Func<DateTimeOffset> now)
    {
        _key = key;
        _kid = kid;
        Now = now;
        for (int attempt = 0; ; attempt++)
        {
            int port = FreePort();
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                _listener.Start();
                Port = port;
                break;
            }
            catch (HttpListenerException) when (attempt < 20) { /* taken meanwhile: another port */ }
        }
        Base = new Uri($"http://127.0.0.1:{Port}/api/licensing/");
        _ = Task.Run(LoopAsync);
    }

    public int Port { get; }
    /// <summary>The licensing base URL: http://127.0.0.1:&lt;port&gt;/api/licensing/.</summary>
    public Uri Base { get; }
    /// <summary>The server's clock (serverTime, issuedAt).</summary>
    public Func<DateTimeOffset> Now { get; set; }
    public ConcurrentQueue<StubRequest> Requests { get; } = new();
    /// <summary>Called for each request as it arrives, before it is answered.</summary>
    public Action<StubRequest>? Arrived { get; set; }
    /// <summary>A test's own answer for a request; null keeps the default.</summary>
    public Func<StubRequest, StubAction?>? Behavior { get; set; }
    public Dictionary<string, StubLicense> Keys { get; } = new(StringComparer.Ordinal);
    public List<StubRow> Rows { get; } = [];
    /// <summary>The check-in status of an activation (default: active while its row exists, else removed).</summary>
    public ConcurrentDictionary<string, string> StatusOf { get; } = new(StringComparer.Ordinal);
    /// <summary>A renewed License-2 text for an active check-in answer (the held file's terms in); null for none.</summary>
    public Func<LicenseTerms, string?>? Renewal { get; set; }

    public int Count(string route) => Requests.Count(r => r.Route == route);
    public List<StubRequest> Of(string route) => Requests.Where(r => r.Route == route).ToList();
    public void Clear() { while (Requests.TryDequeue(out _)) { } }

    /// <summary>A license sold with <paramref name="licenseKey"/>.</summary>
    public StubLicense Sell(string licenseKey, string number)
    {
        var license = new StubLicense { Number = number };
        lock (_gate) Keys[licenseKey] = license;
        return license;
    }

    public StubRow? Row(string activationId) { lock (_gate) return Rows.FirstOrDefault(r => r.Id == activationId); }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate)
        {
            foreach (var c in _held)
                try { c.Response.Abort(); } catch (Exception) { /* gone */ }
            _held.Clear();
        }
        try { _listener.Stop(); _listener.Close(); } catch (Exception) { /* stopped */ }
    }

    /// <summary>A free TCP port on the loopback interface.</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // ---- signing (the server's documents, §3.4 and §3.6, in key order) --------------------------------------------------

    public string SignLicense(StubLicense license, string m1, string? h1, string activationId, string dkh, DateTimeOffset issuedAt, string? expires = null,
                              string? licensee = null) =>
        Envelope(LicenseFormats.License2, new JObject
        {
            ["fmt"] = LicenseFormats.License2,
            ["id"] = license.Number,
            ["licensee"] = licensee ?? license.Licensee,
            ["features"] = new JArray("ai", "sdk", "studio"),
            ["whiteLabel"] = license.WhiteLabel,
            ["trial"] = license.Trial,
            ["expires"] = expires ?? license.Expires,
            ["issuedAt"] = LicenseState.TimeText(issuedAt),
            ["machines"] = new JArray(m1),
            ["hardwareId"] = h1 is null ? JValue.CreateNull() : h1,
            ["activationId"] = activationId,
            ["dkh"] = dkh,
        });

    public string SignCheckIn(string activationId, string nonce, string status, DateTimeOffset serverTime, ECDsa? key = null, string? kid = null) =>
        Envelope(LicenseFormats.CheckIn1, new JObject
        {
            ["fmt"] = LicenseFormats.CheckIn1,
            ["activationId"] = activationId,
            ["nonce"] = nonce,
            ["serverTime"] = LicenseState.TimeText(serverTime),
            ["status"] = status,
        }, key, kid);

    public string Envelope(string format, JObject payload, ECDsa? key = null, string? kid = null)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
        return new JObject
        {
            ["format"] = format,
            ["kid"] = kid ?? _kid,
            ["payload"] = Convert.ToBase64String(bytes),
            ["signature"] = Convert.ToBase64String((key ?? _key).SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)),
        }.ToString(Formatting.Indented).ReplaceLineEndings("\n") + "\n";
    }

    /// <summary>A request file uploaded in the portal to the license <paramref name="number"/> (route 8, §5.7): retire
    /// (only for a row of that license, with a matching key), identity, a signed License-2.</summary>
    public string IssueForRequest(string requestJson, string number)
    {
        var o = JObject.Parse(requestJson);
        var license = Keys.Values.First(l => l.Number == number);
        return Commit(license, o, out _);
    }

    // ---- the routes ---------------------------------------------------------------------------------------------------

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) { break; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url!.AbsolutePath;
            string route = path.StartsWith(Base.AbsolutePath, StringComparison.Ordinal) ? path[Base.AbsolutePath.Length..] : path;
            // the raw bytes: a StreamReader would drop a BOM and hide it
            using var raw = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(raw).ConfigureAwait(false);
            byte[] bytes = raw.ToArray();
            string body = new UTF8Encoding(false).GetString(bytes);
            bool bom = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
            var request = new StubRequest(route, body, StrictJson.TryParseObject(bytes), context.Request.UserAgent, context.Request.ContentType, Now(), bom);
            Requests.Enqueue(request);
            Arrived?.Invoke(request);
            var action = Behavior?.Invoke(request);
            if (action is { Hold: true })
            {
                lock (_gate) _held.Add(context);
                return;
            }
            if (action is { Delay: { } delay } && delay > TimeSpan.Zero) await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
            if (action is { CommitThenDrop: true })
            {
                Default(request);
                context.Response.Abort();
                return;
            }
            if (action is { Drop: true })
            {
                context.Response.Abort();
                return;
            }
            // an action with only a delay keeps the default answer
            bool own = action is not null && (action.Body is not null || action.Status != 200 || action.Location is not null);
            var (status, text, type, location) = own ? (action!.Status, action.Body ?? "", action.ContentType, action.Location) : Default(request);
            context.Response.StatusCode = status;
            if (location != null) context.Response.RedirectLocation = location;
            context.Response.ContentType = type;
            byte[] answer = Encoding.UTF8.GetBytes(text);
            context.Response.ContentLength64 = answer.Length;
            await context.Response.OutputStream.WriteAsync(answer).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception)
        {
            try { context.Response.Abort(); } catch (Exception) { /* gone */ }
        }
    }

    private (int Status, string Body, string Type, string? Location) Default(StubRequest request)
    {
        static (int, string, string, string?) Json(int status, object body) => (status, JsonConvert.SerializeObject(body), "application/json", null);
        static (int, string, string, string?) Error(int status, string code, string message) => Json(status, new { error = message, code });
        var o = request.Json;
        if (o is null) return Error(400, "BAD_REQUEST", "The request is not valid.");
        switch (request.Route)
        {
            case "activate":
            {
                StubLicense? license;
                lock (_gate) Keys.TryGetValue((string?)o["licenseKey"] ?? "", out license);
                if (license is null) return Error(401, "LICENSE_KEY_INVALID", "That license key isn't valid; ask your license manager for a new one.");
                switch (license.Status)
                {
                    case "revoked": return Error(403, "LICENSE_REVOKED", "This license has been revoked.");
                    case "suspended": return Error(403, "LICENSE_SUSPENDED", "This license is turned off.");
                    case "expired": return Error(403, "LICENSE_EXPIRED", "This license ended on Dec 15, 2026.");
                }
                string text = Commit(license, o, out bool reused);
                return Json(200, new { success = true, license = text, reused });
            }
            case "checkin":
            {
                string nonce = (string?)o["nonce"] ?? "";
                LicenseTerms terms;
                try { terms = LicenseTerms.Read((string?)o["license"] ?? ""); }
                catch (LicenseException) { return Error(400, "BAD_REQUEST", "The request is not valid."); }
                string id = terms.ActivationId!;
                string status = StatusOf.TryGetValue(id, out var s) ? s : Row(id) is null ? "removed" : "active";
                string? renewal = status == "active" ? Renewal?.Invoke(terms) : null;
                return Json(200, new { success = true, checkin = SignCheckIn(id, nonce, status, Now()), license = renewal });
            }
            case "deactivate":
            {
                string id = (string?)o["activationId"] ?? "";
                var row = Row(id);
                if (row is null) return Error(404, "ACTIVATION_NOT_FOUND", "This computer is no longer on this license.");
                byte[] key = StrictBase64.Decode(o["key"]) ?? [];
                if (!row.Dkhs.Contains(Convert.ToBase64String(SHA256.HashData(key))))
                    return Error(401, "DEACTIVATION_KEY_INVALID", "This deactivation file doesn't match a computer on this license.");
                lock (_gate) Rows.Remove(row);
                return Json(200, new { success = true, licenseNumber = row.Number, label = row.Label });
            }
            default:
                return Error(404, "NOT_FOUND", "Not found.");
        }
    }

    // retire, then identity (same m1 and a compatible h1 reissues the row), then a signed file
    private string Commit(StubLicense license, JObject o, out bool reused)
    {
        string m1 = (string?)o["machine"]?["m1"] ?? "";
        string? h1 = (string?)o["os"] == "windows" ? (string?)o["machine"]?["h1"] : null;
        string dkh = (string?)o["dkh"] ?? "";
        string label = (string?)o["label"] ?? "";
        lock (_gate)
        {
            if (o["retire"] is JObject retire && Rows.FirstOrDefault(r => r.Id == (string?)retire["activationId"]) is { } old && old.Number == license.Number &&
                StrictBase64.Decode(retire["key"]) is { } key && old.Dkhs.Contains(Convert.ToBase64String(SHA256.HashData(key))))
                Rows.Remove(old);
            var row = Rows.FirstOrDefault(r => r.Number == license.Number && r.M1 == m1 && (r.H1 is null || h1 is null || r.H1 == h1));
            reused = row != null && !row.Dkhs.Contains(dkh);
            if (row is null)
            {
                row = new StubRow { Id = $"cmstub{Interlocked.Increment(ref _rows):D18}", Number = license.Number, M1 = m1, H1 = h1, Label = label };
                Rows.Add(row);
            }
            if (!row.Dkhs.Contains(dkh)) row.Dkhs.Add(dkh);
            row.H1 ??= h1;
            if (label.Length > 0) row.Label = label;
            return SignLicense(license, row.M1, row.H1, row.Id, dkh, Now());
        }
    }
}

/// <summary>A raw TCP server for what HttpListener can't be: a proxy that answers 407 (to a plain request and to a
/// CONNECT), or a TLS server with a given certificate.</summary>
internal sealed class RawServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    private RawServer(Func<TcpClient, Task> handle)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
                catch (Exception) { break; }
                Interlocked.Increment(ref _connections);
                _ = Task.Run(async () =>
                {
                    try { await handle(client).ConfigureAwait(false); }
                    catch (Exception) { /* the client went away */ }
                    finally { client.Dispose(); }
                });
            }
        });
    }

    private int _connections;

    public int Port { get; }
    public ConcurrentQueue<string> Lines { get; } = new();
    /// <summary>The connections accepted so far.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>A proxy that answers every request, plain or CONNECT, "407 Proxy Authentication Required" (Basic).</summary>
    public static RawServer Proxy407()
    {
        RawServer? server = null;
        server = new RawServer(async client =>
        {
            var stream = client.GetStream();
            string head = await ReadHeadAsync(stream).ConfigureAwait(false);
            server!.Lines.Enqueue(head.Split('\n')[0].Trim());
            byte[] answer = Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"selftest\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(answer).ConfigureAwait(false);
        });
        return server;
    }

    /// <summary>A TLS server presenting <paramref name="certificate"/>; a request that gets through is answered 503.</summary>
    public static RawServer Tls(X509Certificate2 certificate)
    {
        RawServer? server = null;
        server = new RawServer(async client =>
        {
            using var ssl = new SslStream(client.GetStream());
            try { await ssl.AuthenticateAsServerAsync(certificate).ConfigureAwait(false); }
            catch (Exception)
            {
                server!.Lines.Enqueue("handshake failed");
                return;
            }
            string head = await ReadHeadAsync(ssl).ConfigureAwait(false);
            server!.Lines.Enqueue(head.Split('\n')[0].Trim());
            await ssl.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).ConfigureAwait(false);
        });
        return server;
    }

    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        var head = new StringBuilder();
        var buffer = new byte[4096];
        while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal) && head.Length < 64 * 1024)
        {
            int n = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (n == 0) break;
            head.Append(Encoding.ASCII.GetString(buffer, 0, n));
        }
        return head.ToString();
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.Stop(); } catch (Exception) { /* stopped */ }
    }
}

/// <summary>Throwaway certificates for the TLS checks: a root that only the test trusts, and leaf certificates for
/// 127.0.0.1 (current, expired, or self-signed).</summary>
internal sealed class TestCertificates : IDisposable
{
    private readonly ECDsa _rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TestCertificates()
    {
        var request = new CertificateRequest("CN=FilmSense selftest root (throwaway)", _rootKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        Root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    public X509Certificate2 Root { get; }

    /// <summary>A leaf for 127.0.0.1 signed by <see cref="Root"/>, valid from <paramref name="from"/> to
    /// <paramref name="to"/>, with its private key in a form a TLS server can use on Windows.</summary>
    public X509Certificate2 Leaf(DateTimeOffset from, DateTimeOffset to)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = Request(key);
        using var issued = request.Create(Root, from, to, RandomNumberGenerator.GetBytes(8));
        using var withKey = issued.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }

    /// <summary>A self-signed leaf for 127.0.0.1 (no chain anyone trusts), current unless <paramref name="expired"/>.</summary>
    public static X509Certificate2 SelfSigned(bool expired = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        using var cert = Request(key).CreateSelfSigned(expired ? now.AddDays(-30) : now.AddDays(-1), expired ? now.AddDays(-1) : now.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>A chain policy that trusts only <see cref="Root"/>.</summary>
    public X509ChainPolicy Policy()
    {
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        policy.CustomTrustStore.Add(Root);
        return policy;
    }

    private static CertificateRequest Request(ECDsa key)
    {
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request;
    }

    public void Dispose()
    {
        Root.Dispose();
        _rootKey.Dispose();
    }
}
