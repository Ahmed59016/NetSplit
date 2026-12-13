// ChmPack: writes a Windows HTML Help (.chm) file without Microsoft's HTML Help Workshop.
// Builds with the C# 5 compiler that ships with Windows:
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /out:ChmPack.exe ChmPack.cs
// Usage:
//   ChmPack.exe <out.chm> <folder> <title> <default topic> <contents .hhc>
//
// Format (ITSF version 3), as documented by the open-source chmlib / libmspack projects:
//   ITSF header, header section 0, directory (ITSP header + PMGL listing chunks [+ PMGI index chunk]),
//   then content section 0 holding every file uncompressed. Content section 1 ("MSCompressed", LZX)
//   must exist; it holds one tiny file stored as an LZX "uncompressed" block.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

internal static class ChmPack
{
    private const int ChunkSize = 0x1000;
    private const int Density = 2;                  // quick-ref entry every 1 + (1 << 2) = 5 entries
    private const uint Lcid = 0x0409;               // English (United States)

    private sealed class Entry
    {
        public string Name;
        public int Section;
        public long Offset;
        public long Length;
        public byte[] NameBytes;
    }

    private static int Main(string[] args)
    {
        if (args.Length < 5)
        {
            Console.Error.WriteLine("usage: ChmPack <out.chm> <folder> <title> <default topic> <contents.hhc>");
            return 2;
        }
        string outFile = args[0], root = Path.GetFullPath(args[1]), title = args[2], topic = args[3], hhc = args[4];

        var sec0 = new MemoryStream();
        var entries = new List<Entry>();
        Func<string, byte[], Entry> add0 = delegate (string name, byte[] data)
        {
            var e = new Entry { Name = name, Section = 0, Offset = sec0.Length, Length = data.Length };
            sec0.Write(data, 0, data.Length);
            entries.Add(e);
            return e;
        };

        // ---- the help files themselves ----
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            string rel = "/" + f.Substring(root.Length).TrimStart('\\').Replace('\\', '/');
            add0(rel, File.ReadAllBytes(f));
        }

        // ---- #SYSTEM ----
        var sys = new MemoryStream();
        var w = new BinaryWriter(sys);
        w.Write(3u); // version
        SysString(w, 0, hhc);
        SysString(w, 2, topic);
        SysString(w, 3, title);
        var c4 = new MemoryStream();
        var w4 = new BinaryWriter(c4);
        w4.Write(Lcid); w4.Write(0u); w4.Write(0u); w4.Write(0u); w4.Write(0u);
        w4.Write(DateTime.UtcNow.ToFileTimeUtc());
        w4.Write(0u); w4.Write(0u);
        SysRaw(w, 4, c4.ToArray());
        SysString(w, 6, Path.GetFileNameWithoutExtension(outFile).ToLowerInvariant());
        SysString(w, 9, "HHA Version 4.74.8702");
        add0("/#SYSTEM", sys.ToArray());

        // ---- content section 1 (LZX): one small file in a single uncompressed LZX block ----
        // Exactly one 32 KB LZX frame: decoders always expand whole frames.
        byte[] payload = new byte[0x8000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)' ';
        Encoding.ASCII.GetBytes("NetSplit help\r\n").CopyTo(payload, 0);
        var lzx = LzxStored(payload);
        entries.Add(new Entry { Name = "/#netsplit", Section = 1, Offset = 0, Length = payload.Length });

        // ---- ::DataSpace ----
        add0("::DataSpace/NameList", NameList());
        add0("::DataSpace/Storage/MSCompressed/Content", lzx);
        var cd = new MemoryStream();
        var wc = new BinaryWriter(cd);
        wc.Write(6u); wc.Write(Encoding.ASCII.GetBytes("LZXC")); wc.Write(2u); wc.Write(2u); wc.Write(2u); wc.Write(0u); wc.Write(0u);
        add0("::DataSpace/Storage/MSCompressed/ControlData", cd.ToArray());
        add0("::DataSpace/Storage/MSCompressed/SpanInfo", BitConverter.GetBytes((ulong)payload.Length));
        add0("::DataSpace/Storage/MSCompressed/Transform/List", Encoding.Unicode.GetBytes("{7FC28940-9D31-11D0-9B27-00A0C91E9C7C}\0"));
        var rt = new MemoryStream();
        var wr = new BinaryWriter(rt);
        wr.Write(2u);            // version
        wr.Write(2u);            // entries: one per 32 KB frame, plus the end of the stream
        wr.Write(8u);            // entry size
        wr.Write(0x28u);         // header size
        wr.Write((ulong)payload.Length);
        wr.Write((ulong)lzx.Length);
        wr.Write(0x8000UL);      // block size
        wr.Write(0UL);           // frame 0 starts at 0
        wr.Write((ulong)lzx.Length);
        add0("::DataSpace/Storage/MSCompressed/Transform/{7FC28940-9D31-11D0-9B27-00A0C91E9C7C}/InstanceData/ResetTable", rt.ToArray());

        // ---- directory ----
        foreach (var e in entries) e.NameBytes = Encoding.UTF8.GetBytes(e.Name);
        entries.Sort(delegate (Entry a, Entry b) { return CompareNames(a.NameBytes, b.NameBytes); });
        for (int i = 1; i < entries.Count; i++)
            if (CompareNames(entries[i - 1].NameBytes, entries[i].NameBytes) == 0) throw new Exception("duplicate name " + entries[i].Name);

        var chunks = new List<byte[]>();
        var firstNames = new List<byte[]>();
        int at = 0;
        while (at < entries.Count)
        {
            byte[] chunk; int taken;
            BuildPmgl(entries, at, out chunk, out taken);
            firstNames.Add(entries[at].NameBytes);
            chunks.Add(chunk);
            at += taken;
        }
        int pmglCount = chunks.Count;
        for (int i = 0; i < pmglCount; i++)
        {
            BitConverter.GetBytes(i == 0 ? -1 : i - 1).CopyTo(chunks[i], 12);
            BitConverter.GetBytes(i == pmglCount - 1 ? -1 : i + 1).CopyTo(chunks[i], 16);
        }
        int rootIndex = -1, depth = 1;
        if (pmglCount > 1)
        {
            chunks.Add(BuildPmgi(firstNames));
            rootIndex = pmglCount;
            depth = 2;
        }

        var dir = new MemoryStream();
        var wd = new BinaryWriter(dir);
        wd.Write(Encoding.ASCII.GetBytes("ITSP"));
        wd.Write(1u); wd.Write(0x54u); wd.Write(0x0Au); wd.Write((uint)ChunkSize); wd.Write((uint)Density);
        wd.Write((uint)depth); wd.Write(rootIndex); wd.Write(0); wd.Write(pmglCount - 1); wd.Write(-1);
        wd.Write((uint)chunks.Count); wd.Write(Lcid);
        wd.Write(new Guid("5D02926A-212E-11D0-9DF9-00A0C922E6EC").ToByteArray());
        wd.Write(0x54u); wd.Write(-1); wd.Write(-1); wd.Write(-1);
        foreach (var c in chunks) wd.Write(c);

        // ---- file ----
        const long itsfLen = 0x60, hs0Len = 0x18;
        long dirOff = itsfLen + hs0Len;
        long contentOff = dirOff + dir.Length;
        long total = contentOff + sec0.Length;
        using (var fs = File.Create(outFile))
        {
            var wf = new BinaryWriter(fs);
            wf.Write(Encoding.ASCII.GetBytes("ITSF"));
            wf.Write(3u); wf.Write((uint)itsfLen); wf.Write(1u);
            uint stamp = (uint)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            wf.Write(new[] { (byte)(stamp >> 24), (byte)(stamp >> 16), (byte)(stamp >> 8), (byte)stamp });
            wf.Write(Lcid);
            wf.Write(new Guid("7C01FD10-7BAA-11D0-9E0C-00A0C922E6EC").ToByteArray());
            wf.Write(new Guid("7C01FD11-7BAA-11D0-9E0C-00A0C922E6EC").ToByteArray());
            wf.Write((ulong)itsfLen); wf.Write((ulong)hs0Len);
            wf.Write((ulong)dirOff); wf.Write((ulong)dir.Length);
            wf.Write((ulong)contentOff);
            // header section 0
            wf.Write(0x01FEu); wf.Write(0u); wf.Write((ulong)total); wf.Write(0u); wf.Write(0u);
            wf.Write(dir.ToArray());
            wf.Write(sec0.ToArray());
        }
        Console.WriteLine("{0}: {1} entries, {2} directory chunk(s), {3:N0} bytes", outFile, entries.Count, chunks.Count, total);
        return 0;
    }

    // ---------- #SYSTEM records ----------

    private static void SysString(BinaryWriter w, ushort code, string s)
    {
        SysRaw(w, code, Encoding.Default.GetBytes(s + "\0"));
    }

    private static void SysRaw(BinaryWriter w, ushort code, byte[] data)
    {
        w.Write(code); w.Write((ushort)data.Length); w.Write(data);
    }

    private static byte[] NameList()
    {
        var names = new[] { "Uncompressed", "MSCompressed" };
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int words = 2 + names.Sum(n => n.Length + 2);
        w.Write((ushort)words);
        w.Write((ushort)names.Length);
        foreach (var n in names)
        {
            w.Write((ushort)n.Length);
            w.Write(Encoding.Unicode.GetBytes(n));
            w.Write((ushort)0);
        }
        return ms.ToArray();
    }

    // ---------- LZX: a stream holding one "uncompressed" block ----------

    private static byte[] LzxStored(byte[] data)
    {
        // Bits are packed MSB-first into 16-bit little-endian words.
        var bits = new List<int>();
        Action<uint, int> put = delegate (uint v, int n) { for (int i = n - 1; i >= 0; i--) bits.Add((int)((v >> i) & 1)); };
        put(0, 1);                    // no Intel E8 translation
        put(3, 3);                    // block type 3 = uncompressed
        put((uint)data.Length, 24);   // block size
        while (bits.Count % 16 != 0) bits.Add(0); // align to the next 16-bit word
        var ms = new MemoryStream();
        for (int i = 0; i < bits.Count; i += 16)
        {
            int v = 0;
            for (int j = 0; j < 16; j++) v = (v << 1) | bits[i + j];
            ms.WriteByte((byte)v); ms.WriteByte((byte)(v >> 8));
        }
        var w = new BinaryWriter(ms);
        w.Write(1u); w.Write(1u); w.Write(1u);   // R0, R1, R2
        w.Write(data);
        if ((data.Length & 1) != 0) w.Write((byte)0);
        return ms.ToArray();
    }

    // ---------- directory chunks ----------

    private static int CompareNames(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int x = Lower(a[i]), y = Lower(b[i]);
            if (x != y) return x - y;
        }
        return a.Length - b.Length;
    }

    private static int Lower(byte c) { return c >= 'A' && c <= 'Z' ? c + 32 : c; }

    private static void EncInt(Stream s, long v)
    {
        var tmp = new List<byte>();
        tmp.Add((byte)(v & 0x7F));
        v >>= 7;
        while (v > 0) { tmp.Add((byte)(0x80 | (v & 0x7F))); v >>= 7; }
        tmp.Reverse();
        foreach (var b in tmp) s.WriteByte(b);
    }

    private static byte[] EntryBytes(Entry e)
    {
        var ms = new MemoryStream();
        EncInt(ms, e.NameBytes.Length);
        ms.Write(e.NameBytes, 0, e.NameBytes.Length);
        EncInt(ms, e.Section);
        EncInt(ms, e.Offset);
        EncInt(ms, e.Length);
        return ms.ToArray();
    }

    private static void BuildPmgl(List<Entry> entries, int start, out byte[] chunk, out int taken)
    {
        int qrEvery = 1 + (1 << Density);
        var body = new MemoryStream();
        var offsets = new List<int>();
        int count = 0;
        for (int i = start; i < entries.Count; i++)
        {
            var eb = EntryBytes(entries[i]);
            int n = count + 1;
            int qr = n / qrEvery;                   // quick-ref slots after adding this entry
            int need = 0x14 + (int)body.Length + eb.Length + 2 + qr * 2;
            if (need > ChunkSize) { if (count == 0) throw new Exception("entry too long"); break; }
            if (count > 0 && count % qrEvery == 0) offsets.Add((int)body.Length);
            body.Write(eb, 0, eb.Length);
            count++;
        }
        chunk = new byte[ChunkSize];
        Encoding.ASCII.GetBytes("PMGL").CopyTo(chunk, 0);
        int free = ChunkSize - 0x14 - (int)body.Length;
        BitConverter.GetBytes(free).CopyTo(chunk, 4);
        body.ToArray().CopyTo(chunk, 0x14);
        BitConverter.GetBytes((ushort)count).CopyTo(chunk, ChunkSize - 2);
        for (int k = 0; k < offsets.Count; k++)
            BitConverter.GetBytes((ushort)offsets[k]).CopyTo(chunk, ChunkSize - 2 - 2 * (k + 1));
        taken = count;
    }

    private static byte[] BuildPmgi(List<byte[]> firstNames)
    {
        var body = new MemoryStream();
        for (int i = 0; i < firstNames.Count; i++)
        {
            EncInt(body, firstNames[i].Length);
            body.Write(firstNames[i], 0, firstNames[i].Length);
            EncInt(body, i);
        }
        if (8 + body.Length + 2 > ChunkSize) throw new Exception("too many directory chunks for one index chunk");
        var chunk = new byte[ChunkSize];
        Encoding.ASCII.GetBytes("PMGI").CopyTo(chunk, 0);
        BitConverter.GetBytes(ChunkSize - 8 - (int)body.Length).CopyTo(chunk, 4);
        body.ToArray().CopyTo(chunk, 8);
        BitConverter.GetBytes((ushort)firstNames.Count).CopyTo(chunk, ChunkSize - 2);
        return chunk;
    }
}
