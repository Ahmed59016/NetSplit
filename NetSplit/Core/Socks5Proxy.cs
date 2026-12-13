using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NetSplit.Core
{
    public enum Route { Lan = 0, Wifi = 1, Direct = 2 }

    public sealed class RouteStats
    {
        public long Down;
        public long Up;
        public int Active;
        public long Total;
        public long Failed;
    }

    /// <summary>Where a link's connections must leave from: its IPv4 address and interface index.</summary>
    public sealed record LinkBinding(IPAddress Ip, int IfIndex);

    /// <summary>One live proxied connection (for the connection map).</summary>
    public sealed class ConnInfo
    {
        public int Id;
        public Route Route;
        public string Host = "";
        public int Port;
        public long Down;
        public long Up;
        public long StartedTicks;
    }

    /// <summary>
    /// Local SOCKS5 + HTTP proxy (CONNECT and plain http://, no auth). Each new outgoing connection goes out on LAN or Wi-Fi
    /// by a smooth weighted round robin, and is retried on the other link if it fails.
    ///
    /// Pinning: the socket is bound to the link's IPv4 address AND given IP_UNICAST_IF with the link's
    /// interface index. Binding alone is not enough on every PC: when both links reach the same router,
    /// or one link's route has a lower metric, Windows can still send everything out of one adapter
    /// (the "split 100/0" bug). IP_UNICAST_IF forces the outgoing interface.
    /// </summary>
    public sealed class Socks5Proxy
    {
        private const int IP_UNICAST_IF = 31;
        private const int BufSize = 64 * 1024;

        private readonly Func<Route, LinkBinding?> _bindingFor;
        private readonly ConcurrentDictionary<Socket, byte> _open = new();
        private readonly ConcurrentDictionary<int, ConnInfo> _conns = new();
        private readonly object _pickLock = new();
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private int _lanCredit, _wifiCredit, _nextId;
        private volatile int _lanWeight = 60;

        public readonly RouteStats[] Stats = { new(), new(), new() };

        public Socks5Proxy(Func<Route, LinkBinding?> bindingFor) => _bindingFor = bindingFor;

        public event Action<string>? Message;

        /// <summary>Percent of new connections that go out on LAN (0-100). Takes effect for the next connection.</summary>
        public int LanWeight
        {
            get => _lanWeight;
            set => _lanWeight = Math.Clamp(value, 0, 100);
        }

        private volatile int _pinned = -1;

        /// <summary>
        /// When set, every connection leaves on this link only: no split, no fallback to the other link, and no
        /// direct connection. Used to keep one app (IDM) on the link the user picked in App routing.
        /// </summary>
        public Route? Pinned
        {
            get => _pinned < 0 ? null : (Route)_pinned;
            set => _pinned = value is { } r ? (int)r : -1;
        }

        /// <summary>Refuse every connection (the app this proxy serves is blocked in App routing).</summary>
        public volatile bool Blocked;

        /// <summary>Speed limits shared by all connections through this proxy (bytes/s, 0 = none).</summary>
        public RateBucket DownLimit { get; } = new();
        public RateBucket UpLimit { get; } = new();

        /// <summary>Milliseconds to wait for one connect attempt before trying the next address / link.</summary>
        public int ConnectTimeoutMs { get; set; } = 6000;

        public bool IsRunning => _listener != null;
        public int Port { get; private set; }

        /// <summary>Snapshot of live connections (allocates; call only while the UI is visible).</summary>
        public ConnInfo[] Live() => _conns.Values.ToArray();

        public void Start(int port)
        {
            if (IsRunning) return;
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Server.ExclusiveAddressUse = true;
            l.Start(1024); // throws SocketException if the port is taken
            _listener = l;
            Port = port;
            _cts = new CancellationTokenSource();
            _ = AcceptLoop(l, _cts.Token);
        }

        public void Stop()
        {
            var l = _listener;
            _listener = null;
            try { _cts?.Cancel(); } catch { }
            try { l?.Stop(); } catch { }
            foreach (var s in _open.Keys)
            {
                try { s.Close(); } catch { }
            }
            _open.Clear();
            _conns.Clear();
        }

        private async Task AcceptLoop(TcpListener l, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                Socket s;
                try { s = await l.AcceptSocketAsync(ct); }
                catch { break; }
                _ = HandleAsync(s, ct);
            }
        }

        /// <summary>Smooth weighted round robin: over any window the split follows LanWeight closely.</summary>
        public Route Pick()
        {
            int w = LanWeight;
            lock (_pickLock)
            {
                _lanCredit += w;
                _wifiCredit += 100 - w;
                if (_lanCredit >= _wifiCredit)
                {
                    _lanCredit -= 100;
                    return Route.Lan;
                }
                _wifiCredit -= 100;
                return Route.Wifi;
            }
        }

        private static readonly byte[] Http200 = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n");
        private static readonly byte[] Http400 = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
        private static readonly byte[] Http502 = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

        /// <summary>
        /// One client connection. The first byte tells the protocol: 5 = SOCKS5, a letter = HTTP proxy
        /// (CONNECT tunnels for https, and plain http:// requests), so apps without SOCKS5 can use the same port.
        /// </summary>
        private async Task HandleAsync(Socket client, CancellationToken ct)
        {
            Socket? remote = null;
            Route route = Route.Direct;
            bool counted = false;
            ConnInfo? info = null;
            _open.TryAdd(client, 0);
            var buf = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                client.NoDelay = true;
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hs.CancelAfter(30000);
                var t = hs.Token;

                await RecvExact(client, buf, 1, t);
                bool http = buf[0] != 5;
                IPAddress? ip = null;
                string? host = null;
                int port;
                byte[]? toRemote = null;   // HTTP: bytes to send to the server first
                bool tunnel = true;        // HTTP: CONNECT (reply 200) vs plain request (forward it)

                if (!http)
                {
                    // Greeting: VER (read), NMETHODS, METHODS
                    await RecvExact(client, buf, 1, t);
                    int n = buf[0];
                    await RecvExact(client, buf, n, t);
                    bool noAuth = false;
                    for (int i = 0; i < n; i++) if (buf[i] == 0) noAuth = true;
                    if (!noAuth)
                    {
                        await SendAll(client, new byte[] { 5, 0xFF }, 2, t);
                        return;
                    }
                    await SendAll(client, new byte[] { 5, 0 }, 2, t);

                    // Request: VER, CMD, RSV, ATYP, ADDR, PORT
                    await RecvExact(client, buf, 4, t);
                    byte cmd = buf[1], atyp = buf[3];
                    switch (atyp)
                    {
                        case 1:
                            await RecvExact(client, buf, 4, t);
                            ip = new IPAddress(buf.AsSpan(0, 4));
                            break;
                        case 3:
                            await RecvExact(client, buf, 1, t);
                            int len = buf[0];
                            await RecvExact(client, buf, len, t);
                            host = Encoding.ASCII.GetString(buf, 0, len);
                            break;
                        case 4:
                            await RecvExact(client, buf, 16, t);
                            ip = new IPAddress(buf.AsSpan(0, 16));
                            break;
                        default:
                            await Reply(client, 8, null, t);
                            return;
                    }
                    await RecvExact(client, buf, 2, t);
                    port = (buf[0] << 8) | buf[1];

                    if (cmd != 1) // only CONNECT
                    {
                        await Reply(client, 7, null, t);
                        return;
                    }
                }
                else
                {
                    var req = await ReadHttpHead(client, buf, t);
                    if (req == null) { await SendAll(client, Http400, Http400.Length, t); return; }
                    (host, port, toRemote, tunnel) = req.Value;
                    if (port == -1) { await ServeLocal(client, host!, t); return; }
                    if (IPAddress.TryParse(host, out var lit)) { ip = lit; host = null; }
                }

                if (Blocked)
                {
                    // The app this proxy serves is blocked in App routing: refuse ("connection not allowed by ruleset").
                    if (http) await SendAll(client, Http502, Http502.Length, t);
                    else await Reply(client, 2, null, t);
                    return;
                }

                IPAddress[] targets;
                if (ip != null) targets = new[] { ip };
                else if (IPAddress.TryParse(host, out var parsed)) targets = new[] { parsed };
                else
                {
                    try { targets = await Dns.GetHostAddressesAsync(host!, t); }
                    catch
                    {
                        if (http) await SendAll(client, Http502, Http502.Length, t);
                        else await Reply(client, 4, null, t);
                        return;
                    }
                }

                (remote, route) = await ConnectAsync(targets, port, ct);
                if (remote == null)
                {
                    if (http) await SendAll(client, Http502, Http502.Length, t);
                    else await Reply(client, 5, null, t);
                    return;
                }
                _open.TryAdd(remote, 0);
                var stats = Stats[(int)route];
                Interlocked.Increment(ref stats.Active);
                Interlocked.Increment(ref stats.Total);
                counted = true;

                info = new ConnInfo
                {
                    Id = Interlocked.Increment(ref _nextId),
                    Route = route,
                    Host = host ?? ip!.ToString(),
                    Port = port,
                    StartedTicks = Environment.TickCount64,
                };
                _conns[info.Id] = info;

                if (!http) await Reply(client, 0, (IPEndPoint?)remote.LocalEndPoint, t);
                else if (tunnel) await SendAll(client, Http200, Http200.Length, t);
                if (toRemote != null && toRemote.Length > 0)
                {
                    await SendAll(remote, toRemote, toRemote.Length, t);
                    Interlocked.Add(ref stats.Up, toRemote.Length);
                    Interlocked.Add(ref info.Up, toRemote.Length);
                }

                // Pump never throws: it returns false on a broken connection. (A faulted task that WhenAny
                // returned first was never observed, so every dropped download logged an "Unobserved" stack trace.)
                var up = Pump(client, remote, stats, info, false, UpLimit, ct);
                var down = Pump(remote, client, stats, info, true, DownLimit, ct);
                var first = await Task.WhenAny(up, down);
                if (!first.Result)
                {
                    try { client.Close(); } catch { }
                    try { remote.Close(); } catch { }
                }
                await (first == up ? down : up);
            }
            catch
            {
                // client went away / protocol error: just close
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
                if (counted) Interlocked.Decrement(ref Stats[(int)route].Active);
                if (info != null) _conns.TryRemove(info.Id, out _);
                _open.TryRemove(client, out _);
                try { client.Close(); } catch { }
                if (remote != null)
                {
                    _open.TryRemove(remote, out _);
                    try { remote.Close(); } catch { }
                }
            }
        }

        /// <summary>
        /// Reads an HTTP proxy request head (the first byte is already in buf[0]).
        /// CONNECT host:port gives a tunnel. "GET http://host/path" is rewritten to "GET /path" with
        /// Connection: close (one request per proxy connection keeps each request on its own link).
        /// </summary>
        private static async Task<(string host, int port, byte[]? toRemote, bool tunnel)?> ReadHttpHead(Socket client, byte[] buf, CancellationToken t)
        {
            int len = 1, end;
            while ((end = IndexOfCrlfCrlf(buf, len)) < 0)
            {
                if (len >= buf.Length) return null;
                int n = await client.ReceiveAsync(buf.AsMemory(len, buf.Length - len), SocketFlags.None, t);
                if (n == 0) return null;
                len += n;
            }
            int bodyStart = end + 4;
            var head = Encoding.ASCII.GetString(buf, 0, end);
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3) return null;
            string method = parts[0], target = parts[1], version = parts[2];
            byte[] leftover = buf.AsSpan(bodyStart, len - bodyStart).ToArray();

            if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                if (!SplitHostPort(target, 443, out var h, out var p)) return null;
                return (h, p, leftover, true);
            }

            // A request for a local path (not a proxy request): e.g. Windows fetching the proxy script.
            if (target.StartsWith("/")) return (target, -1, null, false);

            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "http") return null;
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(version).Append("\r\n");
            bool hasHost = false;
            for (int i = 1; i < lines.Length; i++)
            {
                var l = lines[i];
                int c = l.IndexOf(':');
                var name = c > 0 ? l.Substring(0, c).Trim() : "";
                if (name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) hasHost = true;
                sb.Append(l).Append("\r\n");
            }
            if (!hasHost) sb.Append("Host: ").Append(uri.Authority).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");
            var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
            var all = new byte[headBytes.Length + leftover.Length];
            headBytes.CopyTo(all, 0);
            leftover.CopyTo(all, headBytes.Length);
            return (uri.IdnHost, uri.Port, all, false);
        }

        /// <summary>Proxy auto-config script served at /netsplit.pac (null = not served).</summary>
        public string? PacScript { get; set; }

        private async Task ServeLocal(Socket client, string path, CancellationToken t)
        {
            var pac = PacScript;
            string resp;
            if (pac != null && path.Split('?')[0].Equals("/netsplit.pac", StringComparison.OrdinalIgnoreCase))
            {
                var body = Encoding.UTF8.GetByteCount(pac);
                resp = "HTTP/1.1 200 OK\r\nContent-Type: application/x-ns-proxy-autoconfig\r\nCache-Control: no-cache\r\nConnection: close\r\n" +
                       $"Content-Length: {body}\r\n\r\n" + pac;
            }
            else resp = "HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
            var bytes = Encoding.UTF8.GetBytes(resp);
            await SendAll(client, bytes, bytes.Length, t);
        }

        private static int IndexOfCrlfCrlf(byte[] b, int len)
        {
            for (int i = 3; i < len; i++)
                if (b[i] == '\n' && b[i - 1] == '\r' && b[i - 2] == '\n' && b[i - 3] == '\r') return i - 3;
            return -1;
        }

        private static bool SplitHostPort(string s, int defPort, out string host, out int port)
        {
            host = s; port = defPort;
            if (s.StartsWith("["))
            {
                int close = s.IndexOf(']');
                if (close < 0) return false;
                host = s.Substring(1, close - 1);
                if (close + 1 < s.Length && s[close + 1] == ':') return int.TryParse(s.AsSpan(close + 2), out port);
                return true;
            }
            int c = s.LastIndexOf(':');
            if (c > 0) { host = s.Substring(0, c); return int.TryParse(s.AsSpan(c + 1), out port) && port is > 0 and < 65536; }
            return host.Length > 0;
        }
        private async Task<(Socket?, Route)> ConnectAsync(IPAddress[] targets, int port, CancellationToken ct)
        {
            var v4 = targets.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Take(2).ToArray();
            var pin = Pinned;
            if (pin is { } only)
            {
                // Pinned: the chosen link or nothing. Never fall back, or the app would quietly use the other link.
                var b = _bindingFor(only);
                if (b != null)
                    foreach (var dst in v4)
                    {
                        var s = await TryConnect(b, dst, port, ct);
                        if (s != null) return (s, only);
                    }
                Interlocked.Increment(ref Stats[(int)only].Failed);
                return (null, Route.Direct);
            }
            if (v4.Length > 0)
            {
                var first = Pick();
                var order = first == Route.Lan ? new[] { Route.Lan, Route.Wifi } : new[] { Route.Wifi, Route.Lan };
                bool anyLink = false;
                foreach (var r in order)
                {
                    var b = _bindingFor(r);
                    if (b == null) continue;
                    anyLink = true;
                    foreach (var dst in v4)
                    {
                        var s = await TryConnect(b, dst, port, ct);
                        if (s != null)
                        {
                            if (r != first && _bindingFor(first) != null)
                                Message?.Invoke($"{Name(first)} could not reach {dst}:{port}, used {Name(r)} instead");
                            return (s, r);
                        }
                    }
                    Interlocked.Increment(ref Stats[(int)r].Failed);
                }
                if (anyLink) return (null, Route.Direct);
            }

            // IPv6-only target, or neither link has an IPv4 address: let Windows pick the route.
            foreach (var dst in targets.Take(3))
            {
                var s = await TryConnect(null, dst, port, ct);
                if (s != null) return (s, Route.Direct);
            }
            Interlocked.Increment(ref Stats[(int)Route.Direct].Failed);
            return (null, Route.Direct);
        }

        private static string Name(Route r) => r == Route.Lan ? "LAN" : r == Route.Wifi ? "Wi-Fi" : "Direct";

        /// <summary>Creates a socket that can only leave through the given link (bind + IP_UNICAST_IF).</summary>
        public static Socket CreatePinned(LinkBinding? b, AddressFamily family)
        {
            var s = new Socket(family, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            if (b != null && family == AddressFamily.InterNetwork)
            {
                s.Bind(new IPEndPoint(b.Ip, 0));
                if (b.IfIndex > 0)
                {
                    // IPv4 IP_UNICAST_IF takes the interface index in network byte order.
                    try { s.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IP_UNICAST_IF, IPAddress.HostToNetworkOrder(b.IfIndex)); }
                    catch { /* older stacks: the bind still applies */ }
                }
            }
            return s;
        }

        private async Task<Socket?> TryConnect(LinkBinding? b, IPAddress dst, int port, CancellationToken ct)
        {
            Socket? s = null;
            try
            {
                s = CreatePinned(b, dst.AddressFamily);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(ConnectTimeoutMs);
                await s.ConnectAsync(new IPEndPoint(dst, port), cts.Token);
                return s;
            }
            catch
            {
                s?.Dispose();
                return null;
            }
        }

        /// <summary>Copies one direction until EOF (true) or an error / cancel (false). Never throws.</summary>
        private static async Task<bool> Pump(Socket from, Socket to, RouteStats stats, ConnInfo info, bool down, RateBucket limit, CancellationToken ct)
        {
            var buf = ArrayPool<byte>.Shared.Rent(BufSize);
            try
            {
                while (true)
                {
                    // With a speed limit, read small pieces and wait for the bucket; the sender slows down by itself.
                    int n = await from.ReceiveAsync(buf.AsMemory(0, limit.Chunk(BufSize)), SocketFlags.None, ct);
                    if (n == 0) break;
                    var wait = limit.Reserve(n);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                    await SendAll(to, buf, n, ct);
                    if (down) { Interlocked.Add(ref stats.Down, n); Interlocked.Add(ref info.Down, n); }
                    else { Interlocked.Add(ref stats.Up, n); Interlocked.Add(ref info.Up, n); }
                }
                try { to.Shutdown(SocketShutdown.Send); } catch { }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static async Task Reply(Socket s, byte code, IPEndPoint? bound, CancellationToken ct)
        {
            byte[] r;
            if (bound != null && bound.AddressFamily == AddressFamily.InterNetworkV6)
            {
                r = new byte[22];
                r[3] = 4;
                bound.Address.GetAddressBytes().CopyTo(r, 4);
                r[20] = (byte)(bound.Port >> 8);
                r[21] = (byte)bound.Port;
            }
            else
            {
                r = new byte[10];
                r[3] = 1;
                if (bound != null)
                {
                    bound.Address.MapToIPv4().GetAddressBytes().CopyTo(r, 4);
                    r[8] = (byte)(bound.Port >> 8);
                    r[9] = (byte)bound.Port;
                }
            }
            r[0] = 5;
            r[1] = code;
            await SendAll(s, r, r.Length, ct);
        }

        private static async ValueTask RecvExact(Socket s, byte[] buf, int count, CancellationToken ct)
        {
            int got = 0;
            while (got < count)
            {
                int n = await s.ReceiveAsync(buf.AsMemory(got, count - got), SocketFlags.None, ct);
                if (n == 0) throw new SocketException((int)SocketError.ConnectionReset);
                got += n;
            }
        }

        private static async ValueTask SendAll(Socket s, byte[] buf, int count, CancellationToken ct)
        {
            int sent = 0;
            while (sent < count)
                sent += await s.SendAsync(buf.AsMemory(sent, count - sent), SocketFlags.None, ct);
        }
    }
}
