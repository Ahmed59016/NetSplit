using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using NetSplit.Core;

// Exercises the SOCKS5 split proxy without admin rights.
internal static class Program
{
    private static int _fail;

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {what}");
        if (!ok) _fail++;
    }

    private static long RxBytes(int ifIndex)
    {
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            try { if (ni.GetIPProperties().GetIPv4Properties()?.Index == ifIndex) return ni.GetIPStatistics().BytesReceived; } catch { }
        }
        return -1;
    }

    private static async Task<int> Main()
    {
        var adapters = Adapters.Scan();
        Console.WriteLine("Adapters found:");
        foreach (var a in adapters)
            Console.WriteLine($"  {(a.IsWireless ? "Wi-Fi" : "LAN  ")} {a.Name} | {a.Description} | up={a.IsUp} ip={a.IPv4} idx={a.IfIndex} gw={a.HasGateway}");
        var wifi = Adapters.Pick(adapters, null, true);
        var lan = Adapters.Pick(adapters, null, false);
        Console.WriteLine($"Auto-detect: LAN={lan?.Name ?? "none"}  Wi-Fi={wifi?.Name ?? "none"}");
        var any = wifi?.IPv4 != null ? wifi : lan;
        if (any?.IPv4 == null) { Console.WriteLine("No usable IPv4 link; cannot test."); return 2; }
        var w = new LinkBinding(any.IPv4, any.IfIndex);

        // 1) Weighted split: both routes map to one real link so every connection works; we check the ratio.
        {
            var p = new Socks5Proxy(r => w) { LanWeight = 60 };
            p.Start(18080);
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => HttpViaSocks(18080, "example.com", 80, domain: true)));
            Check(results.All(x => x), "20 HTTP requests through the proxy (domain names) all succeed");
            Check(p.Stats[0].Total == 12 && p.Stats[1].Total == 8, $"60/40 split gives 12 LAN / 8 Wi-Fi (got {p.Stats[0].Total} / {p.Stats[1].Total})");
            Check(p.Stats[0].Down > 0 && p.Stats[1].Down > 0, $"bytes counted per route (LAN {p.Stats[0].Down} B, Wi-Fi {p.Stats[1].Down} B)");
            await Task.Delay(300);
            Check(p.Stats[0].Active == 0 && p.Stats[1].Active == 0, "active connection counters return to 0");
            Check(p.Live().Count() == 0, "no connections left in the live list");
            p.LanWeight = 0;
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => HttpViaSocks(18080, "example.com", 80, domain: true)));
            Check(p.Stats[1].Total == 12, $"changing the split while running applies at once (0% LAN -> 4 more on Wi-Fi, total {p.Stats[1].Total})");
            p.Stop();
        }

        // 2) Failover: LAN IP is not on this PC, so bind fails and the proxy must retry on the other link.
        {
            var bogus = new LinkBinding(IPAddress.Parse("10.254.254.254"), 9999);
            var p = new Socks5Proxy(r => r == Route.Lan ? bogus : w) { LanWeight = 100 };
            p.Start(18081);
            var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => HttpViaSocks(18081, "example.com", 80, domain: true)));
            Check(results.All(x => x), "with LAN broken and 100% LAN weight, all 5 requests still succeed");
            Check(p.Stats[1].Total == 5 && p.Stats[0].Failed == 5, $"they went out on Wi-Fi (Wi-Fi {p.Stats[1].Total}, LAN failed {p.Stats[0].Failed})");
            p.Stop();
        }

        // 3) No links at all: falls back to Windows' default route.
        {
            var p = new Socks5Proxy(r => null);
            p.Start(18082);
            Check(await HttpViaSocks(18082, "example.com", 80, domain: true), "with no link bindings, request goes out directly");
            Check(p.Stats[2].Total == 1, "counted as Direct");
            p.Stop();
        }

        // 4) Protocol details: IPv4 literal target, unsupported command, port in use.
        {
            var p = new Socks5Proxy(r => w);
            p.Start(18083);
            var ip = (await Dns.GetHostAddressesAsync("example.com")).First(a => a.AddressFamily == AddressFamily.InterNetwork);
            Check(await HttpViaSocks(18083, ip.ToString(), 80, domain: false), $"IPv4 address target ({ip}) works");
            Check(await CommandReply(18083, 2) == 7, "BIND command is refused with 'command not supported'");
            var before = p.Stats[0].Total + p.Stats[1].Total;
            Check(await Curl("-s -o NUL -w \"%{http_code}\" -x http://127.0.0.1:18083 https://example.com/") == "200", "HTTP proxy mode: https through CONNECT works");
            Check(await Curl("-s -o NUL -w \"%{http_code}\" -x http://127.0.0.1:18083 http://example.com/") == "200", "HTTP proxy mode: plain http:// request works");
            Check(await Curl("-s -o NUL -w \"%{http_code}\" -x http://127.0.0.1:18083 http://no-such-host.invalid/") == "502", "HTTP proxy mode: unknown host gives 502");
            Check(p.Stats[0].Total + p.Stats[1].Total - before == 2, "HTTP proxy connections go through the LAN/Wi-Fi split like SOCKS5 ones");
            bool threw = false;
            try { new Socks5Proxy(r => w).Start(18083); } catch (SocketException) { threw = true; }
            Check(threw, "starting a second proxy on a busy port fails cleanly");
            p.Stop();
            bool closed = false;
            try { using var c = new TcpClient(); await c.ConnectAsync(IPAddress.Loopback, 18083); } catch { closed = true; }
            Check(closed, "after Stop() the port is closed");
        }

        // 5) The split bug: with both links up, traffic must really leave on BOTH adapters (Windows' own byte counters).
        if (lan?.IPv4 != null && wifi?.IPv4 != null)
        {
            var lb = new LinkBinding(lan.IPv4, lan.IfIndex);
            var wb = new LinkBinding(wifi.IPv4, wifi.IfIndex);

            // 5a) A pinned socket goes out the interface it is pinned to.
            foreach (var (b, name) in new[] { (lb, "LAN"), (wb, "Wi-Fi") })
            {
                long before = RxBytes(b.IfIndex);
                using (var s = Socks5Proxy.CreatePinned(b, AddressFamily.InterNetwork))
                {
                    var target = (await Dns.GetHostAddressesAsync("speed.cloudflare.com")).First(a => a.AddressFamily == AddressFamily.InterNetwork);
                    await s.ConnectAsync(new IPEndPoint(target, 443));
                    using var tls = new System.Net.Security.SslStream(new NetworkStream(s, false));
                    await tls.AuthenticateAsClientAsync("speed.cloudflare.com");
                    await tls.WriteAsync(Encoding.ASCII.GetBytes("GET /__down?bytes=3000000 HTTP/1.1\r\nHost: speed.cloudflare.com\r\nConnection: close\r\n\r\n"));
                    var buf = new byte[65536]; int n; long got = 0;
                    while ((n = await tls.ReadAsync(buf)) > 0) got += n;
                    Console.WriteLine($"  pinned to {name}: local address {s.LocalEndPoint}, read {got / 1e6:0.0} MB");
                }
                await Task.Delay(2000); // adapter counters refresh about once a second
                long delta = RxBytes(b.IfIndex) - before;
                Check(delta > 2_500_000, $"socket pinned to {name} received its 3 MB on {name} (adapter counter +{delta / 1e6:0.0} MB)");
            }

            // 5b) IDM-style: 8 parallel downloads through the proxy at 50/50.
            var p = new Socks5Proxy(r => r == Route.Lan ? lb : r == Route.Wifi ? wb : null) { LanWeight = 50 };
            p.Start(18085);
            long l0 = RxBytes(lan.IfIndex), w0 = RxBytes(wifi.IfIndex);
            var sw = Stopwatch.StartNew();
            // 8 parallel 10 MB downloads, like IDM's connections. Public test servers rate-limit (HTTP 429) after many runs: wait before re-running.
            // IDM opens its connections one after another; test servers refuse a burst of 8 at once from one IP.
            static async Task<string> Ranged(int i)
            {
                await Task.Delay(i * 700);
                return await Curl($"-s -o NUL --socks5-hostname 127.0.0.1:18085 -w \"%{{http_code}}\" \"https://speed.cloudflare.com/__down?bytes=10000000\"");
            }
            var eight = await Task.WhenAll(Enumerable.Range(0, 8).Select(Ranged));
            sw.Stop();
            await Task.Delay(2000); // adapter counters refresh about once a second
            long ld = RxBytes(lan.IfIndex) - l0, wd = RxBytes(wifi.IfIndex) - w0;
            Check(eight.All(x => x == "200"), $"8 parallel 10 MB downloads through Boost all finish (HTTP {string.Join(",", eight)})");
            Check(p.Stats[0].Total == 4 && p.Stats[1].Total == 4, $"connections split 4 LAN / 4 Wi-Fi (got {p.Stats[0].Total} / {p.Stats[1].Total})");
            Check(ld > 35_000_000 && wd > 35_000_000, $"adapters really carried it: Ethernet +{ld / 1e6:0.0} MB, Wi-Fi +{wd / 1e6:0.0} MB (not 100/0)");
            Console.WriteLine($"  80 MB in {sw.Elapsed.TotalSeconds:0.0}s = {80 / sw.Elapsed.TotalSeconds:0.0} MB/s combined");

            // 5c) Same at 75/25.
            p.LanWeight = 75;
            l0 = RxBytes(lan.IfIndex); w0 = RxBytes(wifi.IfIndex);
            var eight2 = await Task.WhenAll(Enumerable.Range(0, 8).Select(Ranged));
            await Task.Delay(2000);
            Check(eight2.All(x => x == "200"), $"second run finishes too (HTTP {string.Join(",", eight2)})");
            ld = RxBytes(lan.IfIndex) - l0; wd = RxBytes(wifi.IfIndex) - w0;
            Check(ld > 55_000_000 && wd > 15_000_000 && wd < 30_000_000, $"75/25 split: Ethernet +{ld / 1e6:0.0} MB, Wi-Fi +{wd / 1e6:0.0} MB");
            p.Stop();
        }
        else Console.WriteLine("[SKIP] dual-link tests: only one link is up");

        Console.WriteLine(_fail == 0 ? "ALL PASSED" : $"{_fail} FAILED");
        return _fail == 0 ? 0 : 1;
    }

    private static string Fmt(string curlOut)
    {
        var parts = curlOut.Split(' ');
        if (parts.Length == 2 && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var bps))
            return $"HTTP {parts[0]}, {bps * 8 / 1e6:0.0} Mbps";
        return curlOut;
    }

    private static async Task<string> Curl(string args)
    {
        var psi = new ProcessStartInfo("curl.exe", args) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var pr = Process.Start(psi)!;
        var o = await pr.StandardOutput.ReadToEndAsync();
        await pr.WaitForExitAsync();
        return o.Trim();
    }

    private static async Task<bool> HttpViaSocks(int port, string host, int dstPort, bool domain)
    {
        try
        {
            using var c = new TcpClient();
            await c.ConnectAsync(IPAddress.Loopback, port);
            var s = c.GetStream();
            await s.WriteAsync(new byte[] { 5, 1, 0 });
            var b = new byte[512];
            await s.ReadExactlyAsync(b, 0, 2);
            if (b[0] != 5 || b[1] != 0) return false;
            byte[] req;
            if (domain)
            {
                var h = Encoding.ASCII.GetBytes(host);
                req = new byte[] { 5, 1, 0, 3, (byte)h.Length }.Concat(h).Concat(new[] { (byte)(dstPort >> 8), (byte)dstPort }).ToArray();
            }
            else
            {
                req = new byte[] { 5, 1, 0, 1 }.Concat(IPAddress.Parse(host).GetAddressBytes()).Concat(new[] { (byte)(dstPort >> 8), (byte)dstPort }).ToArray();
            }
            await s.WriteAsync(req);
            await s.ReadExactlyAsync(b, 0, 10);
            if (b[1] != 0) return false;
            await s.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: example.com\r\nConnection: close\r\n\r\n"));
            int n = await s.ReadAsync(b);
            return Encoding.ASCII.GetString(b, 0, n).StartsWith("HTTP/1.1");
        }
        catch { return false; }
    }

    private static async Task<int> CommandReply(int port, byte cmd)
    {
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, port);
        var s = c.GetStream();
        await s.WriteAsync(new byte[] { 5, 1, 0 });
        var b = new byte[16];
        await s.ReadExactlyAsync(b, 0, 2);
        await s.WriteAsync(new byte[] { 5, cmd, 0, 1, 1, 2, 3, 4, 0, 80 });
        await s.ReadExactlyAsync(b, 0, 10);
        return b[1];
    }
}
