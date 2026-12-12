using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace GbfrDbgQuestWatch
{
    /// <summary>
    /// 掉落表改写：把当前任务的 reward 行换成「无尽 5 个任务」中随机一个的同段位行。
    ///
    /// 内存结构（2.1.1.0 实测）：每行 28 字节 = [lot1..lot6] + [key 哈希]
    /// 注意：表在内存里可能有**多份副本**（实测见过 44MB 和 188MB 两个区域各一份），
    /// 所以这里把命中的所有区域都建进索引，改写时每份都写。
    /// </summary>
    internal sealed class RewardDrop
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MBI
        {
            public ulong BaseAddress;
            public ulong AllocationBase;
            public uint AllocationProtect;
            public uint __a1;
            public ulong RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
            public uint __a2;
        }

        [DllImport("kernel32.dll")]
        private static extern int VirtualQuery(IntPtr lpAddress, out MBI lpBuffer, IntPtr dwLength);

        private const uint MEM_COMMIT = 0x1000;
        private const uint EMPTY_A = 0x887AE0B0;
        private const int ROW_SIZE = 28;
        private const int LOT_BYTES = 24;
        private const long MaxWindow = 256L << 20;

        private readonly string _dir;
        private readonly Action<string> _log;

        private List<string> _endless = new List<string>();
        private List<string> _sections = new List<string>();
        private readonly Dictionary<string, Dictionary<string, List<(int slot, uint val)>>> _quests
            = new Dictionary<string, Dictionary<string, List<(int, uint)>>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<uint> _firstValues = new HashSet<uint>();

        private bool _loaded;
        private volatile bool _locating;
        private volatile bool _located;
        private readonly Dictionary<uint, List<long>> _index = new Dictionary<uint, List<long>>();
        private readonly List<string> _windowInfo = new List<string>();

        private readonly List<(long addr, byte[] orig)> _patched = new List<(long, byte[])>();

        internal RewardDrop(string dir, Action<string> log) { _dir = dir; _log = log; }

        internal bool Located => _located;

        internal bool Load()
        {
            try
            {
                string p = Path.Combine(_dir, "drop_map.json");
                if (!File.Exists(p)) { _log("DROP_MAP missing: " + p); return false; }
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                var root = doc.RootElement;
                if (root.TryGetProperty("endless", out var el))
                    foreach (var x in el.EnumerateArray()) _endless.Add(x.GetString());
                if (root.TryGetProperty("sections", out var sl))
                    foreach (var x in sl.EnumerateArray()) _sections.Add(x.GetString());
                if (root.TryGetProperty("quests", out var qs))
                {
                    foreach (var q in qs.EnumerateObject())
                    {
                        var secs = new Dictionary<string, List<(int, uint)>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var s in q.Value.EnumerateObject())
                        {
                            var sig = new List<(int, uint)>();
                            foreach (var pair in s.Value.EnumerateArray()) sig.Add((pair[0].GetInt32(), pair[1].GetUInt32()));
                            if (sig.Count > 0) { secs[s.Name] = sig; _firstValues.Add(sig[0].Item2); }
                        }
                        if (secs.Count > 0) _quests[q.Name] = secs;
                    }
                }
                _loaded = true;
                _log("DROP_MAP | loaded quests=" + _quests.Count + " sections=" + _sections.Count);
                return true;
            }
            catch (Exception ex) { _log("DROP_MAP load failed: " + ex.Message); return false; }
        }

        internal void StartLocate()
        {
            if (!_loaded || _locating || _located) return;
            _locating = true;
            new Thread(() =>
            {
                try { Locate(); }
                catch (Exception ex) { _log("DROP_LOCATE failed: " + ex.Message); }
                finally { _locating = false; }
            })
            { IsBackground = true, Name = "GbfrDropLocate" }.Start();
        }

        private void Locate()
        {
            if (!_quests.TryGetValue("40B313", out var s313) || !s313.TryGetValue("101", out var sig) || sig.Count < 3) return;
            byte[] pat = BuildPattern(sig);
            int lead = sig[0].slot;

            var hits = new List<(long addr, ulong regionBase, ulong regionSize)>();
            var seenRegions = new HashSet<ulong>();
            MBI mbi = default;
            ulong addr = 0x10000;
            var buf = new byte[4 << 20];

            while (VirtualQuery(new IntPtr((long)addr), out mbi, new IntPtr(Marshal.SizeOf(typeof(MBI)))) != 0)
            {
                ulong baseAddr = mbi.BaseAddress, size = mbi.RegionSize;
                uint pb = mbi.Protect & 0xFF;
                bool readable = mbi.State == MEM_COMMIT && (mbi.Protect & 0x100) == 0
                                && (pb == 0x02 || pb == 0x04 || pb == 0x08 || pb == 0x20 || pb == 0x40);
                if (readable && size > 0 && size < (1UL << 32))
                {
                    for (ulong off = 0; off < size; off += (ulong)buf.Length)
                    {
                        int n = (int)Math.Min((ulong)buf.Length, size - off);
                        if (n < pat.Length) break;
                        try { Marshal.Copy(new IntPtr((long)(baseAddr + off)), buf, 0, n); } catch { break; }
                        int from = 0;
                        while (true)
                        {
                            int i = IndexOf(buf, from, n, pat);
                            if (i < 0) break;
                            long cand = (long)(baseAddr + off) + i - lead * 4;
                            if (RowMatches(cand, sig) && seenRegions.Add(mbi.BaseAddress))
                                hits.Add((cand, mbi.BaseAddress, mbi.RegionSize));
                            from = i + 4;
                        }
                    }
                }
                ulong next = baseAddr + size;
                if (next <= addr) break;
                addr = next;
            }

            if (hits.Count == 0) { _log("DROP_LOCATE | anchor not found"); return; }

            // 每个候选区域各建一份索引，用「已知任务的行能不能找到」打分，选最优
            var tests = new List<List<(int slot, uint val)>>();
            foreach (var kv in _quests)
            {
                if (_endless.Contains(kv.Key)) continue;
                if (kv.Value.TryGetValue("101", out var t)) tests.Add(t);
                if (tests.Count >= 8) break;
            }

            int bestScore = -1, bestCount = 0;
            Dictionary<uint, List<long>> bestIndex = null;
            string bestInfo = null;

            foreach (var (hit, rb, rs) in hits)
            {
                long ws = (long)rb;
                long we = (long)(rb + rs);
                if (we - ws > MaxWindow) { ws = Math.Max(ws, hit - MaxWindow / 2); we = Math.Min(we, ws + MaxWindow); }
                int len = (int)(we - ws);
                byte[] wbuf;
                try { wbuf = new byte[len]; Marshal.Copy(new IntPtr(ws), wbuf, 0, len); }
                catch { continue; }

                var idx = new Dictionary<uint, List<long>>();
                for (int p = 0; p + ROW_SIZE <= len; p += 4)
                {
                    uint v = BitConverter.ToUInt32(wbuf, p);
                    if (!_firstValues.Contains(v)) continue;
                    if (!idx.TryGetValue(v, out var list)) { list = new List<long>(); idx[v] = list; }
                    if (list.Count < 512) list.Add(ws + p);
                }

                int score = 0;
                foreach (var t in tests)
                    if (FindRowsIn(idx, t).Count > 0) score++;

                _log("DROP_LOCATE | region=0x" + rb.ToString("X") + " size=" + (rs / 1048576) + "MB score="
                     + score + "/" + tests.Count + " values=" + idx.Count);
                if (score > bestScore) { bestScore = score; bestIndex = idx; bestCount = idx.Count; bestInfo = "0x" + rb.ToString("X") + "/" + (rs / 1048576) + "MB"; }
            }

            if (bestIndex == null) { _log("DROP_LOCATE | no usable region"); return; }
            _index.Clear();
            foreach (var kv in bestIndex) _index[kv.Key] = kv.Value;
            _located = _index.Count > 0;
            _log("DROP_LOCATE | chosen=" + bestInfo + " score=" + bestScore + "/" + tests.Count + " values=" + bestCount);
        }

        private static bool RowMatches(long rowStart, List<(int slot, uint val)> sig)
        {
            if (rowStart <= 0) return false;
            for (int s = 0; s < 6; s++)
            {
                bool has = false; uint want = 0;
                foreach (var x in sig) { if (x.slot == s) { has = true; want = x.val; break; } }
                uint got = ReadU32(rowStart + s * 4);
                if (has ? got != want : (got != 0 && got != EMPTY_A)) return false;
            }
            return true;
        }

        private static byte[] BuildPattern(List<(int slot, uint val)> sig)
        {
            var bytes = new List<byte>();
            int expect = sig[0].slot;
            foreach (var (slot, val) in sig)
            {
                if (slot != expect) break;
                bytes.AddRange(BitConverter.GetBytes(val));
                expect++;
            }
            return bytes.ToArray();
        }

        private static int IndexOf(byte[] hay, int start, int len, byte[] needle)
        {
            if (start >= len) return -1;
            int idx = new ReadOnlySpan<byte>(hay, start, len - start).IndexOf(needle);
            return idx < 0 ? -1 : idx + start;
        }

        private List<long> FindRows(List<(int slot, uint val)> sig) => FindRowsIn(_index, sig);

        /// <summary>在指定索引里找出该签名的所有匹配行。</summary>
        private static List<long> FindRowsIn(Dictionary<uint, List<long>> index, List<(int slot, uint val)> sig)
        {
            var res = new List<long>();
            if (sig.Count == 0 || index == null) return res;
            if (!index.TryGetValue(sig[0].Item2, out var cands)) return res;
            int lead = sig[0].slot;
            foreach (long raw in cands)
            {
                long a = raw - lead * 4;
                bool ok = true;
                for (int s = 0; s < 6 && ok; s++)
                {
                    bool has = false; uint want = 0;
                    foreach (var x in sig) { if (x.slot == s) { has = true; want = x.val; break; } }
                    uint got = ReadU32(a + s * 4);
                    ok = has ? got == want : (got == 0 || got == EMPTY_A);
                }
                if (ok && !res.Contains(a)) res.Add(a);
            }
            return res;
        }

        private static uint ReadU32(long a) { try { return (uint)Marshal.ReadInt32(new IntPtr(a)); } catch { return 0; } }
        private static void WriteU32(long a, uint v) { try { Marshal.WriteInt32(new IntPtr(a), (int)v); } catch { } }

        internal void Apply(uint qid, bool enabled)
        {
            if (!enabled) return;
            if (!_located) { _log("DROP_APPLY | not located"); return; }

            string key = qid.ToString("X6");
            if (!_quests.TryGetValue(key, out var secs)) { _log("DROP_APPLY | quest " + key + " not in map"); return; }

            var rnd = new Random();
            string srcQ = _endless[rnd.Next(_endless.Count)];
            if (!_quests.TryGetValue(srcQ, out var srcSecs)) return;

            Restore();
            int done = 0;
            var miss = new List<string>();
            foreach (string sec in _sections)
            {
                if (!secs.TryGetValue(sec, out var dSig) || !srcSecs.TryGetValue(sec, out var sSig)) continue;
                var dsts = FindRows(dSig);
                var srcs = FindRows(sSig);
                if (dsts.Count == 0 || srcs.Count == 0) { miss.Add(sec + (dsts.Count == 0 ? "(dst)" : "(src)")); continue; }
                long src = srcs[0];
                var srcLots = new byte[LOT_BYTES];
                try { Marshal.Copy(new IntPtr(src), srcLots, 0, LOT_BYTES); } catch { miss.Add(sec + "(srcrd)"); continue; }
                foreach (long dst in dsts)
                {
                    var orig = new byte[LOT_BYTES];
                    try { Marshal.Copy(new IntPtr(dst), orig, 0, LOT_BYTES); } catch { continue; }
                    for (int i = 0; i < 6; i++) WriteU32(dst + i * 4, BitConverter.ToUInt32(srcLots, i * 4));
                    _patched.Add((dst, orig));
                }
                done++;
            }
            _log("DROP_APPLY | quest=" + key + " src=" + srcQ + " sections=" + done + "/" + secs.Count
                 + " writes=" + _patched.Count + (miss.Count > 0 ? " miss=" + string.Join(",", miss) : ""));
        }

        internal void Restore()
        {
            if (_patched.Count == 0) return;
            foreach (var (addr, orig) in _patched)
                for (int i = 0; i < 6; i++) WriteU32(addr + i * 4, BitConverter.ToUInt32(orig, i * 4));
            _log("DROP_RESTORE | rows=" + _patched.Count);
            _patched.Clear();
        }
    }
}
