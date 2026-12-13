using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace NetSplit.Core
{
    /// <summary>
    /// Token bucket in bytes per second. Rate 0 = no limit. Shared by the packet shaper and the IDM proxy.
    /// </summary>
    public sealed class RateBucket
    {
        private readonly object _g = new();
        private double _rate, _tokens;
        private long _last = Stopwatch.GetTimestamp();

        public double Rate
        {
            get => _rate;
            set { lock (_g) { _rate = Math.Max(0, value); _tokens = Math.Min(_tokens, Burst); } }
        }

        /// <summary>About 50 ms of traffic, never below 4 KB, so small limits still pass whole packets.</summary>
        private double Burst => Math.Max(_rate * 0.05, 4096);

        private void Refill()
        {
            long now = Stopwatch.GetTimestamp();
            _tokens = Math.Min(Burst, _tokens + _rate * (now - _last) / Stopwatch.Frequency);
            _last = now;
        }

        /// <summary>Takes n bytes if they fit now. A packet bigger than the burst passes once the bucket is full.</summary>
        public bool TryTake(int n)
        {
            lock (_g)
            {
                if (_rate <= 0) return true;
                Refill();
                if (_tokens >= n || _tokens >= Burst) { _tokens -= n; return true; }
                return false;
            }
        }

        /// <summary>Takes n bytes now (may go into debt) and returns how long to wait before sending them.</summary>
        public TimeSpan Reserve(int n)
        {
            lock (_g)
            {
                if (_rate <= 0) return TimeSpan.Zero;
                Refill();
                _tokens -= n;
                return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _rate);
            }
        }

        /// <summary>Largest read that keeps a limited stream smooth (about 50 ms of traffic).</summary>
        public int Chunk(int max) => _rate <= 0 ? max : (int)Math.Clamp(_rate * 0.05, 1460, max);
    }

    /// <summary>One limited app: its download / upload buckets and the packets waiting for them.</summary>
    internal sealed class ShapeTarget
    {
        public readonly string Name;
        public readonly RateBucket Down = new(), Up = new();
        public readonly Queue<Shaper.Pkt> QDown = new(), QUp = new();
        public long QueuedDown, QueuedUp, Dropped;
        public ShapeTarget(string name) => Name = name;
    }

    /// <summary>
    /// Per-app speed limits with the WinDivert driver (the same one Zapret and GoodbyeDPI use).
    ///
    /// Only the packets of limited apps leave the kernel: a flow-layer handle reports each new connection with
    /// its process id, and the packet handle's filter lists just those apps' local ports. Packets over the limit
    /// wait in a short queue (TCP slows down by itself as they are delayed); if the queue is full they are dropped.
    /// Nothing is intercepted while no limited app has a connection.
    /// </summary>
    public sealed unsafe class Shaper : IDisposable
    {
        internal struct Pkt { public byte[] Data; public int Len; public Addr A; }

        [StructLayout(LayoutKind.Sequential, Size = 80)]
        internal struct Addr { public long Timestamp; public uint Bits; public uint R2; public fixed byte U[64]; }

        private const int LayerNetwork = 0, LayerFlow = 2;
        private const ulong FlagSniff = 1, FlagRecvOnly = 4;
        private const int EventFlowEstablished = 1;
        private const short Priority = 1000;
        private const int MaxPorts = 120;

        // ---- WinDivert.dll, loaded from NetSplit's tools folder ----
        private static IntPtr _lib;
        private static delegate* unmanaged<byte*, int, short, ulong, IntPtr> _open;
        private static delegate* unmanaged<IntPtr, void*, uint, uint*, Addr*, int> _recv;
        private static delegate* unmanaged<IntPtr, void*, uint, uint*, Addr*, int> _send;
        private static delegate* unmanaged<IntPtr, int, int> _shutdown;
        private static delegate* unmanaged<IntPtr, int> _close;
        private static delegate* unmanaged<IntPtr, int, ulong, int> _setParam;

        public static string Dir => Path.Combine(Store.ToolsDir, "windivert");

        /// <summary>Folder with WinDivert.dll + WinDivert64.sys, copied from Zapret or GoodbyeDPI. Null if neither is here.</summary>
        public static string? Find()
        {
            if (File.Exists(Path.Combine(Dir, "WinDivert.dll")) && File.Exists(Path.Combine(Dir, "WinDivert64.sys"))) return Dir;
            try
            {
                var src = new List<string>();
                var z = Path.Combine(Store.ToolsDir, "zapret");
                if (Directory.Exists(z)) src.AddRange(Directory.GetFiles(z, "WinDivert.dll", SearchOption.AllDirectories));
                var g = Path.Combine(Store.ToolsDir, "goodbyedpi");
                if (Directory.Exists(g)) src.AddRange(Directory.GetFiles(g, "WinDivert.dll", SearchOption.AllDirectories)
                                                         .Where(p => p.Contains("x86_64", StringComparison.OrdinalIgnoreCase)));
                foreach (var dll in src)
                {
                    var d = Path.GetDirectoryName(dll)!;
                    var sys = Path.Combine(d, "WinDivert64.sys");
                    if (!File.Exists(sys)) continue;
                    Directory.CreateDirectory(Dir);
                    File.Copy(dll, Path.Combine(Dir, "WinDivert.dll"), true);
                    File.Copy(sys, Path.Combine(Dir, "WinDivert64.sys"), true);
                    Log.Write("Speed limits: WinDivert copied from " + d);
                    return Dir;
                }
            }
            catch (Exception ex) { Log.Write("Speed limits: could not copy WinDivert: " + ex.Message); }
            return null;
        }

        private static void Load(string dir)
        {
            if (_lib != IntPtr.Zero) return;
            var lib = NativeLibrary.Load(Path.Combine(dir, "WinDivert.dll"));
            _open = (delegate* unmanaged<byte*, int, short, ulong, IntPtr>)NativeLibrary.GetExport(lib, "WinDivertOpen");
            _recv = (delegate* unmanaged<IntPtr, void*, uint, uint*, Addr*, int>)NativeLibrary.GetExport(lib, "WinDivertRecv");
            _send = (delegate* unmanaged<IntPtr, void*, uint, uint*, Addr*, int>)NativeLibrary.GetExport(lib, "WinDivertSend");
            _shutdown = (delegate* unmanaged<IntPtr, int, int>)NativeLibrary.GetExport(lib, "WinDivertShutdown");
            _close = (delegate* unmanaged<IntPtr, int>)NativeLibrary.GetExport(lib, "WinDivertClose");
            _setParam = (delegate* unmanaged<IntPtr, int, ulong, int>)NativeLibrary.GetExport(lib, "WinDivertSetParam");
            _lib = lib;
        }

        private static IntPtr Open(string filter, int layer, ulong flags)
        {
            var bytes = Encoding.ASCII.GetBytes(filter + "\0");
            fixed (byte* p = bytes)
            {
                var h = _open(p, layer, Priority, flags);
                if (h == new IntPtr(-1)) throw new ShaperException(Marshal.GetLastPInvokeError());
                return h;
            }
        }

        // ---- state ----
        private readonly object _g = new();
        private Dictionary<string, ShapeTarget> _targets = new(StringComparer.OrdinalIgnoreCase);
        private volatile ConcurrentDictionary<uint, ShapeTarget> _ports = new();
        private readonly ConcurrentDictionary<int, (string? name, long at)> _pidNames = new();
        private IntPtr _flow = IntPtr.Zero, _net = IntPtr.Zero;
        private string _filter = "";
        private Thread? _flowThread, _pumpThread;
        private Timer? _scanTimer, _rebuildTimer;
        private readonly AutoResetEvent _wake = new(false);
        private volatile bool _running;
        private readonly object _sendLock = new();

        public bool Running => _running;
        public long Dropped => _targets.Values.Sum(t => Interlocked.Read(ref t.Dropped));
        public Action<string>? Message;

        /// <summary>Sets the limits (bytes/s, 0 = none) per exe name. Starts or stops the driver handles as needed.</summary>
        public void Update(IEnumerable<(string exe, double down, double up)> limits)
        {
            lock (_g)
            {
                var next = new Dictionary<string, ShapeTarget>(StringComparer.OrdinalIgnoreCase);
                foreach (var (exe, down, up) in limits)
                {
                    if (down <= 0 && up <= 0) continue;
                    var name = Path.GetFileNameWithoutExtension(exe);
                    if (!_targets.TryGetValue(name, out var t)) t = new ShapeTarget(name);
                    t.Down.Rate = down;
                    t.Up.Rate = up;
                    next[name] = t;
                }
                // Packets queued for an app that lost its limit go out now.
                foreach (var (name, t) in _targets) if (!next.ContainsKey(name)) Flush(t);
                _targets = next;
                if (next.Count == 0) { StopLocked(); return; }
                if (!_running) StartLocked();
            }
            Scan();
        }

        private void StartLocked()
        {
            var dir = Find() ?? throw new ShaperException(2);
            Load(dir);
            _flow = Open("!loopback and (tcp or udp)", LayerFlow, FlagSniff | FlagRecvOnly);
            _running = true;
            _flowThread = new Thread(FlowLoop) { IsBackground = true, Name = "Shaper flow", Priority = ThreadPriority.AboveNormal };
            _flowThread.Start();
            _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "Shaper pump", Priority = ThreadPriority.AboveNormal };
            _pumpThread.Start();
            _scanTimer = new Timer(_ => Scan(), null, 2000, 2000);
            _rebuildTimer = new Timer(_ => Rebuild(), null, Timeout.Infinite, Timeout.Infinite);
            Log.Write("Speed limits on");
        }

        public void Stop() { lock (_g) StopLocked(); }

        private void StopLocked()
        {
            if (!_running) return;
            _running = false;
            _scanTimer?.Dispose(); _scanTimer = null;
            _rebuildTimer?.Dispose(); _rebuildTimer = null;
            var f = _flow;
            _flow = IntPtr.Zero;
            if (f != IntPtr.Zero) _shutdown(f, 3);
            _flowThread?.Join(1000);
            if (f != IntPtr.Zero) _close(f);
            _wake.Set();
            _pumpThread?.Join(1000);
            foreach (var t in _targets.Values) Flush(t); // while the packet handle can still send them
            CloseNet();
            _ports = new();
            _filter = "";
            Log.Write("Speed limits off");
        }

        public void Dispose() => Stop();

        // ---- which ports belong to limited apps ----

        private static uint Key(int proto, int port) => (uint)(proto << 16 | port);

        private ShapeTarget? TargetForPid(int pid)
        {
            var t = _targets;
            if (t.Count == 0 || pid <= 4) return null;
            long now = Environment.TickCount64;
            if (!_pidNames.TryGetValue(pid, out var e) || now - e.at > 30_000)
            {
                e = (ProcName(pid), now);
                _pidNames[pid] = e;
            }
            return e.name != null && t.TryGetValue(e.name, out var target) ? target : null;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, char* buf, ref int size);

        private static string? ProcName(int pid)
        {
            var h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                char* buf = stackalloc char[1024];
                int n = 1024;
                return QueryFullProcessImageNameW(h, 0, buf, ref n) ? Path.GetFileNameWithoutExtension(new string(buf, 0, n)) : null;
            }
            finally { CloseHandle(h); }
        }

        /// <summary>Rebuilds the port list from Windows' TCP/UDP tables (catches connections that existed before).</summary>
        private void Scan()
        {
            if (!_running) return;
            try
            {
                var map = new ConcurrentDictionary<uint, ShapeTarget>();
                foreach (var (proto, port, pid) in Sockets.All())
                    if (TargetForPid(pid) is { } t) map[Key(proto, port)] = t;
                var old = _ports;
                bool same = map.Count == old.Count && map.All(kv => old.TryGetValue(kv.Key, out var o) && o == kv.Value);
                if (!same) { _ports = map; Rebuild(); }
                if (_pidNames.Count > 2000) _pidNames.Clear();
            }
            catch (Exception ex) { Log.Write("Speed limits scan: " + ex.Message); }
        }

        private void FlowLoop()
        {
            Addr a;
            uint len;
            while (_running)
            {
                var h = _flow;
                if (h == IntPtr.Zero || _recv(h, null, 0, &len, &a) == 0) { if (!_running || _flow == IntPtr.Zero) break; Thread.Sleep(50); continue; }
                int ev = (int)(a.Bits >> 8) & 0xFF;
                if (ev != EventFlowEstablished) continue;
                int pid = (int)*(uint*)(a.U + 16);
                int port = *(ushort*)(a.U + 52);
                int proto = a.U[56];
                if (TargetForPid(pid) is { } t && _ports.TryAdd(Key(proto, port), t))
                    _rebuildTimer?.Change(30, Timeout.Infinite);
            }
        }

        // ---- the packet handle: reopened with a new filter when the ports change ----

        private void Rebuild()
        {
            lock (_g)
            {
                if (!_running) return;
                var keys = _ports.Keys.ToList();
                string filter;
                if (keys.Count == 0) filter = "";
                else if (keys.Count > MaxPorts) filter = "!loopback and (tcp or udp)";
                else
                {
                    var sb = new StringBuilder("!loopback and (");
                    bool first = true;
                    foreach (var proto in new[] { 6, 17 })
                    {
                        var ports = keys.Where(k => (k >> 16) == proto).Select(k => (int)(k & 0xFFFF)).OrderBy(p => p).ToList();
                        if (ports.Count == 0) continue;
                        var f = proto == 6 ? "tcp" : "udp";
                        if (!first) sb.Append(" or ");
                        first = false;
                        sb.Append('(').Append(f).Append(" and (");
                        sb.Append(string.Join(" or ", ports.Select(p => $"{f}.SrcPort == {p} or {f}.DstPort == {p}")));
                        sb.Append("))");
                    }
                    sb.Append(')');
                    filter = sb.ToString();
                }
                if (filter == _filter) return;
                IntPtr fresh = IntPtr.Zero;
                if (filter.Length > 0)
                {
                    try { fresh = Open(filter, LayerNetwork, 0); }
                    catch (ShaperException ex) when (ex.Code == 87 && keys.Count <= MaxPorts)
                    {
                        filter = "!loopback and (tcp or udp)"; // filter too long for the driver: take everything, sort it here
                        fresh = Open(filter, LayerNetwork, 0);
                    }
                    _setParam(fresh, 0, 16384);        // queue length (packets)
                    _setParam(fresh, 2, 32 * 1024 * 1024); // queue size (bytes)
                    var t = new Thread(NetLoop) { IsBackground = true, Name = "Shaper net", Priority = ThreadPriority.AboveNormal };
                    t.Start(fresh);
                }
                var old = _net;
                _net = fresh;
                _filter = filter;
                if (old != IntPtr.Zero) _shutdown(old, 1); // its thread drains what is left, then closes it
            }
        }

        private void CloseNet()
        {
            var old = _net;
            _net = IntPtr.Zero;
            if (old != IntPtr.Zero) _shutdown(old, 1);
        }

        private void NetLoop(object? state)
        {
            var h = (IntPtr)state!;
            var buf = new byte[0xFFFF + 64];
            Addr a;
            uint len;
            try
            {
                fixed (byte* p = buf)
                    while (true)
                    {
                        if (_recv(h, p, (uint)buf.Length, &len, &a) == 0) break; // shut down and drained
                        Handle(h, p, (int)len, ref a);
                    }
            }
            catch (Exception ex) { Log.Write("Speed limits: " + ex.Message); }
            finally { _close(h); }
        }

        private void Handle(IntPtr h, byte* p, int len, ref Addr a)
        {
            bool outbound = (a.Bits & (1u << 17)) != 0;
            int proto, src, dst;
            if (len >= 20 && (p[0] >> 4) == 4)
            {
                int ihl = (p[0] & 0xF) * 4;
                proto = p[9];
                if ((proto != 6 && proto != 17) || len < ihl + 4 || ((p[6] & 0x1F) | p[7]) != 0) { Send(h, p, len, ref a); return; }
                src = p[ihl] << 8 | p[ihl + 1];
                dst = p[ihl + 2] << 8 | p[ihl + 3];
            }
            else if (len >= 44 && (p[0] >> 4) == 6)
            {
                proto = p[6];
                if (proto != 6 && proto != 17) { Send(h, p, len, ref a); return; }
                src = p[40] << 8 | p[41];
                dst = p[42] << 8 | p[43];
            }
            else { Send(h, p, len, ref a); return; }

            if (!_running || !_ports.TryGetValue(Key(proto, outbound ? src : dst), out var t)) { Send(h, p, len, ref a); return; }
            var bucket = outbound ? t.Up : t.Down;
            var q = outbound ? t.QUp : t.QDown;
            lock (q)
            {
                if (q.Count == 0 && bucket.TryTake(len)) { Send(h, p, len, ref a); return; }
                // Up to ~400 ms of traffic may wait; more than that is dropped so TCP backs off.
                long cap = (long)Math.Max(bucket.Rate * 0.4, 64 * 1024);
                ref long queued = ref (outbound ? ref t.QueuedUp : ref t.QueuedDown);
                if (queued + len > cap) { Interlocked.Increment(ref t.Dropped); return; }
                var copy = ArrayPool<byte>.Shared.Rent(len);
                new ReadOnlySpan<byte>(p, len).CopyTo(copy);
                q.Enqueue(new Pkt { Data = copy, Len = len, A = a });
                queued += len;
            }
            _wake.Set();
        }

        private void Send(IntPtr h, byte* p, int len, ref Addr a)
        {
            uint sent;
            fixed (Addr* pa = &a) _send(h, p, (uint)len, &sent, pa);
        }

        private void SendPkt(Pkt k)
        {
            var h = _net;
            if (h != IntPtr.Zero)
            {
                var a = k.A;
                fixed (byte* p = k.Data) Send(h, p, k.Len, ref a);
            }
            ArrayPool<byte>.Shared.Return(k.Data);
        }

        private static bool Drain(Queue<Pkt> q, RateBucket b, ref long queued, Action<Pkt> send, bool all)
        {
            while (true)
            {
                Pkt k;
                lock (q)
                {
                    if (q.Count == 0) return false;
                    if (!all && !b.TryTake(q.Peek().Len)) return true;
                    k = q.Dequeue();
                    queued -= k.Len;
                }
                send(k);
            }
        }

        private void Flush(ShapeTarget t)
        {
            Drain(t.QDown, t.Down, ref t.QueuedDown, SendPkt, true);
            Drain(t.QUp, t.Up, ref t.QueuedUp, SendPkt, true);
        }

        [DllImport("kernel32.dll")] private static extern IntPtr CreateWaitableTimerExW(IntPtr attr, IntPtr name, uint flags, uint access);
        [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr cb, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);

        /// <summary>Lets queued packets out as their bucket refills. Sleeps while nothing waits.</summary>
        private void PumpLoop()
        {
            // High-resolution waitable timer: 2 ms ticks without raising the system timer resolution.
            var timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2 /* HIGH_RESOLUTION */, 0x1F0003);
            try
            {
                while (_running)
                {
                    bool waiting = false;
                    foreach (var t in _targets.Values)
                    {
                        waiting |= Drain(t.QDown, t.Down, ref t.QueuedDown, SendPkt, false);
                        waiting |= Drain(t.QUp, t.Up, ref t.QueuedUp, SendPkt, false);
                    }
                    if (!waiting) { _wake.WaitOne(500); continue; }
                    if (timer != IntPtr.Zero)
                    {
                        long due = -20_000; // 2 ms, relative, in 100 ns units
                        SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
                        WaitForSingleObject(timer, 50);
                    }
                    else Thread.Sleep(1);
                }
            }
            finally { if (timer != IntPtr.Zero) CloseHandle(timer); }
        }
    }

    public sealed class ShaperException : Exception
    {
        public int Code { get; }
        public ShaperException(int code) : base(Describe(code)) => Code = code;

        private static string Describe(int code) => code switch
        {
            2 => "The WinDivert driver files are missing. Get them with the Fix button on the dashboard.",
            5 => "Speed limits need NetSplit to run as admin.",
            577 or 1275 => "Windows blocked the WinDivert driver (driver signature or security policy).",
            654 => "Another WinDivert version is loaded. Turn Unblock off, then try again.",
            1058 => "The WinDivert driver service is disabled.",
            _ => $"The WinDivert driver could not start (error {code}).",
        };
    }

    /// <summary>Local ports with their owning process, from Windows' TCP and UDP tables.</summary>
    internal static unsafe class Sockets
    {
        [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(void* t, ref int size, bool order, int af, int cls, uint r);
        [DllImport("iphlpapi.dll")] private static extern uint GetExtendedUdpTable(void* t, ref int size, bool order, int af, int cls, uint r);

        public static List<(int proto, int port, int pid)> All()
        {
            var list = new List<(int, int, int)>();
            Read(list, 6, 2, 5, 24, 8, 20);   // TCP4 owner pid all: port @8, pid @20
            Read(list, 6, 23, 5, 56, 20, 52); // TCP6: port @20, pid @52
            Read(list, 17, 2, 1, 12, 4, 8);   // UDP4 owner pid: port @4, pid @8
            Read(list, 17, 23, 1, 28, 20, 24); // UDP6: port @20, pid @24
            return list;
        }

        private static void Read(List<(int, int, int)> list, int proto, int af, int cls, int rowSize, int portOff, int pidOff)
        {
            int size = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (proto == 6) GetExtendedTcpTable(null, ref size, false, af, cls, 0);
                else GetExtendedUdpTable(null, ref size, false, af, cls, 0);
                if (size <= 0) return;
                var buf = ArrayPool<byte>.Shared.Rent(size + 4096);
                try
                {
                    fixed (byte* p = buf)
                    {
                        int sz = buf.Length;
                        uint rc = proto == 6 ? GetExtendedTcpTable(p, ref sz, false, af, cls, 0) : GetExtendedUdpTable(p, ref sz, false, af, cls, 0);
                        if (rc == 122) { size = sz; continue; } // grew meanwhile
                        if (rc != 0) return;
                        int n = *(int*)p;
                        for (int i = 0; i < n; i++)
                        {
                            byte* row = p + 4 + i * rowSize;
                            int port = row[portOff] << 8 | row[portOff + 1];
                            list.Add((proto, port, *(int*)(row + pidOff)));
                        }
                        return;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            }
        }
    }
}
