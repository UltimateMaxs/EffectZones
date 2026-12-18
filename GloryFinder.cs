using System;
using System.Collections.Generic;
using System.Linq;

namespace EffectZones;

// Finds where the game keeps the current Glory of a skill, and which pointers lead there. Read-only.
//
// Known from the recording of 18 Dec: Glory is a whole number stored times 100 (Shock and Awe: 5000 =
// full). It sits at its cap until the cast, is 0 right after, and climbs again once the buff is gone.
//
// 1. Walk the memory around the player's skills and note every place that holds exactly cap * 100.
// 2. Read those places every tick. One that was full and is (nearly) empty when the skill's buff
//    appears is the Glory value ("gloryFound").
// 3. Log the memory around it and every pointer the walk meets that leads there ("gloryHome"), so a
//    route that still works after a zone change can be picked.
public class GloryFinder
{
    private const int BLOCK = 0x200;
    private const int BLOCKS_PER_TICK = 200;
    private const int MAX_BLOCKS = 12000;
    private const int MAX_DEPTH = 4;
    private const int MAX_PLACES = 400;             // per skill
    private const long FULL_MEMORY_MS = 1500;       // full this recently = full at the cast
    private const int BEFORE = 0x400, AFTER = 0x200;
    private const int MAX_POINTERS = 60;

    public class Target
    {
        public string Skill;
        public int Cap;
        public bool BuffUp;
    }

    private class Place
    {
        public string Path;
        public long LastFullMs;
        public int Hits;
        public int LastValue = -1;
        public int HomesLogged;
        public bool Dump;
    }

    private class State
    {
        public int Cap;
        public bool WasUp, Seen;
        public int Casts;
        public long CastAtMs = -1;
        public readonly Dictionary<long, Place> Places = new();
    }

    private readonly Func<long, int, byte[]> _read;
    private readonly Action<string, Dictionary<string, object>> _write;
    private readonly Dictionary<string, State> _states = new();
    private readonly Queue<(string path, long address, int size, int depth)> _queue = new();
    private readonly HashSet<long> _visited = new();
    private readonly Dictionary<long, List<string>> _pointers = new();   // found value -> pointers in this pass
    private bool _running;

    public GloryFinder(Func<long, int, byte[]> read, Action<string, Dictionary<string, object>> write)
    {
        _read = read;
        _write = write;
    }

    public void Tick(long nowMs, List<Target> targets, Func<List<(string path, long address, int size)>> roots)
    {
        foreach (var t in targets)
        {
            if (!_states.TryGetValue(t.Skill, out var s)) _states[t.Skill] = s = new State();
            if (s.Cap != t.Cap) { s.Cap = t.Cap; s.Places.Clear(); }
            if (t.BuffUp && !s.WasUp && s.Seen) { s.Casts++; s.CastAtMs = nowMs; }
            s.WasUp = t.BuffUp;
            s.Seen = true;
            WatchPlaces(nowMs, t.Skill, s);
            // Judged a moment after the buff shows up: the value can change a tick later than the buff.
            if (s.CastAtMs >= 0 && nowMs - s.CastAtMs >= 300) { Judge(t.Skill, s); s.CastAtMs = -1; }
        }

        if (!_running)
        {
            _queue.Clear(); _visited.Clear(); _pointers.Clear();
            foreach (var s in _states.Values)
                foreach (var (address, p) in s.Places)
                    if (p.Dump) _pointers[address] = new List<string>();
            foreach (var (path, address, size) in roots())
                if (IsPointer(address) && _visited.Add(address)) _queue.Enqueue((path, address, size, 0));
            _running = _queue.Count > 0;
        }

        for (int n = 0; n < BLOCKS_PER_TICK && _queue.Count > 0; n++)
        {
            var (path, address, size, depth) = _queue.Dequeue();
            byte[] data;
            try { data = _read(address, size); } catch { continue; }
            if (data == null || data.Length < 8) continue;
            ScanBlock(nowMs, path, address, data);
            for (int i = 0; i + 8 <= data.Length; i += 8)
            {
                long p = BitConverter.ToInt64(data, i);
                if (!IsPointer(p)) continue;
                foreach (var (value, list) in _pointers)
                    if (p <= value && value - p < BEFORE && list.Count < MAX_POINTERS)
                        list.Add($"{path}+{i:X} -> -{value - p:X}");
                if (depth < MAX_DEPTH && _visited.Count < MAX_BLOCKS && _visited.Add(p))
                    _queue.Enqueue(($"{path}+{i:X}>", p, BLOCK, depth + 1));
            }
        }

        if (_running && _queue.Count == 0) EndPass();
    }

    private void ScanBlock(long nowMs, string path, long address, byte[] data)
    {
        foreach (var s in _states.Values)
        {
            int full = s.Cap * 100;
            if (full <= 0) continue;
            for (int i = 0; i + 4 <= data.Length; i += 4)
                if (BitConverter.ToInt32(data, i) == full && !s.Places.ContainsKey(address + i) && s.Places.Count < MAX_PLACES)
                    s.Places[address + i] = new Place { Path = $"{path}+{i:X}", LastFullMs = nowMs };
        }
    }

    private void WatchPlaces(long nowMs, string skill, State s)
    {
        int full = s.Cap * 100;
        List<long> gone = null;
        foreach (var (address, p) in s.Places)
        {
            int v = ReadInt(address);
            if (v == full) p.LastFullMs = nowMs;
            if (p.Hits > 0)
            {
                if (v < 0 || v > full) (gone ??= new()).Add(address);   // the memory was reused
                else if (v != p.LastValue)
                    _write("gloryValue", new() { ["skill"] = skill, ["at"] = address.ToString("X"), ["value"] = v });
                p.LastValue = v;
            }
            else if (nowMs - p.LastFullMs > FULL_MEMORY_MS * 2) (gone ??= new()).Add(address);
        }
        if (gone != null) foreach (var a in gone) s.Places.Remove(a);
    }

    private void Judge(string skill, State s)
    {
        int tenth = s.Cap * 10, hits = 0;
        foreach (var (address, p) in s.Places)
        {
            if (s.CastAtMs - p.LastFullMs > FULL_MEMORY_MS) continue;
            int v = ReadInt(address);
            if (v < 0 || v > tenth) { if (p.Hits > 0) p.Hits--; continue; }
            p.Hits++; hits++;
            p.LastValue = v;
            p.Dump = p.HomesLogged < 3;
            _write("gloryFound", new()
            {
                ["skill"] = skill, ["at"] = address.ToString("X"), ["path"] = p.Path, ["hits"] = p.Hits,
                ["cast"] = s.Casts, ["value"] = v,
            });
        }
        _write("gloryCast", new() { ["skill"] = skill, ["cast"] = s.Casts, ["places"] = s.Places.Count, ["found"] = hits });
    }

    private void EndPass()
    {
        _running = false;
        foreach (var (skill, s) in _states)
            foreach (var (address, p) in s.Places)
            {
                if (!p.Dump || !_pointers.TryGetValue(address, out var list)) continue;
                p.Dump = false;
                p.HomesLogged++;
                var around = new List<string>();
                // Read in small steps, so an unreadable page next to the value does not lose the rest.
                long start = (address - BEFORE) & ~7L;
                for (long a = start; a < address + AFTER; a += 0x40)
                {
                    byte[] d; try { d = _read(a, 0x40); } catch { continue; }
                    if (d == null || d.Length < 0x40) continue;
                    for (int i = 0; i < 0x40; i += 8)
                    {
                        long v = BitConverter.ToInt64(d, i);
                        if (v != 0) around.Add($"{(a + i >= address ? "+" : "-")}{Math.Abs(a + i - address):X}={v:X}");
                    }
                }
                _write("gloryHome", new()
                {
                    ["skill"] = skill, ["at"] = address.ToString("X"), ["hits"] = p.Hits, ["blocks"] = _visited.Count,
                    ["pointers"] = list, ["around"] = around,
                });
            }
    }

    private int ReadInt(long address)
    {
        try
        {
            var b = _read(address, 4);
            return b == null || b.Length < 4 ? -1 : BitConverter.ToInt32(b, 0);
        }
        catch { return -1; }
    }

    // Heap pointers only: code and game data files sit above 0x7FF000000000 and never hold Glory.
    private static bool IsPointer(long p) => p > 0x1000000 && p < 0x7FF000000000 && p % 8 == 0;
}
