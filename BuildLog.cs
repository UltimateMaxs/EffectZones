using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using Newtonsoft.Json;

namespace EffectZones;

// Build log: writes how the player's own skills, buffs and stats change during a fight, to find
// values the HUD does not name (above all Glory) and to tune a CombatAgent profile.
// Read-only: it presses nothing, writes nothing to the game and draws nothing.
//
// One file per HUD session: BuildLog_<time>.jsonl in the plugin folder. Only changes are written.
//   skill     flags of a tracked skill (canUse, allowed, prepare, using, stage, uses, cooldown)
//   skillStat every non-zero stat of a tracked skill the first time, then only what changed
//   bar       the tracked skill's icon on the skill bar (texts, sizes, textures, flags)
//   threshold the actor's threshold table
//   buff      a player buff appearing, ending, or changing its charges
//   stat      player stats about glory, rage, charges, speed and empowered attacks
//   vitals    life / mana / energy shield / ward after a change of 5 points of percent
//   pack      monsters near the player, and the life and debuffs of rares and uniques
//   gloryFound / gloryValue / gloryHome   where the Glory of a skill is kept, how it moves, and the
//             memory and pointers around it (see GloryFinder); gloryRoots = the known addresses
public class BuildLog
{
    private const long SKILL_EVERY_MS = 50;
    private const long SLOW_EVERY_MS = 500;
    private const long FLUSH_EVERY_MS = 2000;
    private const int CONTAINER_OFFSET = 0xC8;  // ActorSkill -> skills container (see CombatAgent's CooldownMemory)

    private static readonly string[] StatParts =
        { "Glory", "Rage", "FrenzyCharge", "Empowered", "Exerted", "AttackSpeed", "MovementSpeed", "Berserk" };

    private readonly EffectZones _plugin;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly List<string> _pending = new();
    private readonly Dictionary<string, string> _last = new();                     // last text written per key
    private readonly Dictionary<string, Dictionary<string, int>> _lastStats = new();
    private readonly Dictionary<string, int> _buffs = new();
    private readonly Dictionary<string, int> _gloryCaps = new();
    private readonly object _fileLock = new();
    private Task _writeTask = Task.CompletedTask;
    private string _path;
    private long _skillAt, _slowAt, _flushAt;
    private int _lines;
    private int _hp = -1, _mana = -1, _es = -1;
    private bool _fullLogged;

    public BuildLog(EffectZones plugin) { _plugin = plugin; }

    private GameController Gc => _plugin.GameController;
    private EffectZonesSettings.InspectorSettings S => _plugin.Settings.Inspector;

    public void Tick()
    {
        if (!S.Enable.Value || !S.BuildLog.Value) return;
        long now = _clock.ElapsedMilliseconds;
        if (_pending.Count > 0 && now - _flushAt > FLUSH_EVERY_MS) Flush();
        if (_lines >= S.MaxBuildLogLines.Value)
        {
            if (!_fullLogged) DebugWindow.LogMsg("[EffectZones] Build log is full for this session (Max Build Log Lines)");
            _fullLogged = true;
            return;
        }

        var player = Gc?.Player;
        if (player == null || !player.TryGetComponent<Actor>(out var actor)) return;

        if (now - _skillAt >= SKILL_EVERY_MS)
        {
            _skillAt = now;
            var tracked = Tracked(actor, S.BuildLogSkills.Value);
            Try("skills", () => Skills(tracked));
            Try("buffs", () => PlayerBuffs(player));
            if (S.GlorySearch.Value)
                Try("glory", () => GlorySearch(now, player, actor, Tracked(actor, S.GlorySkills.Value)));
            if (now - _slowAt >= SLOW_EVERY_MS)
            {
                _slowAt = now;
                Try("skillStats", () => SkillStats(tracked));
                Try("bar", () => SkillBar());
                Try("thresholds", () => Thresholds(actor));
                Try("stats", () => PlayerStats(player));
                Try("vitals", () => Vitals(player));
                Try("pack", () => Pack(player));
            }
        }
    }

    // ---------------------------------------------------------------- what is logged

    // The actor lists most skills twice (a live and an idle copy), so each copy gets a number.
    private static List<(string id, ActorSkill s)> Tracked(Actor actor, string names)
    {
        var want = Split(names);
        var copies = new Dictionary<string, int>();
        var list = new List<(string, ActorSkill)>();
        foreach (var s in actor.ActorSkills ?? new List<ActorSkill>())
        {
            if (s == null || s.Address == 0) continue;
            string name;
            try { name = s.Name; } catch { continue; }
            if (string.IsNullOrEmpty(name) || !Wanted(want, name)) continue;
            copies[name] = copies.TryGetValue(name, out var n) ? n + 1 : 1;
            list.Add(($"{name}#{copies[name]}", s));
        }
        return list;
    }

    private void Skills(List<(string id, ActorSkill s)> tracked)
    {
        foreach (var (id, s) in tracked)
        {
            Changed("skill|" + id, "skill", new Dictionary<string, object>
            {
                ["id"] = id,
                ["canUse"] = T(() => s.CanBeUsed),
                ["allowed"] = T(() => s.AllowedToCast),
                ["prepare"] = T(() => s.PrepareForUsage),
                ["withWeapon"] = T(() => s.CanBeUsedWithWeapon),
                ["using"] = T(() => s.IsUsing),
                ["charging"] = T(() => s.IsUsingOrCharging),
                ["stage"] = T(() => (int)s.SkillUseStage),
                ["uses"] = T(() => s.RemainingUses),
                ["totalUses"] = T(() => s.TotalUses),
                ["onCooldown"] = T(() => s.IsOnCooldown),
                ["souls"] = T(() => s.SoulsPerUse),
                ["cost"] = T(() => s.Cost),
                ["set"] = T(() => s.WeaponSetBinding),
            });
        }
    }

    private void SkillStats(List<(string id, ActorSkill s)> tracked)
    {
        foreach (var (id, s) in tracked)
            StatChanges("skillStat", id, s.Stats, _ => true);
    }

    private void PlayerStats(Entity player) =>
        StatChanges("stat", "player", player.GetComponent<Stats>()?.StatDictionary,
            n => StatParts.Any(p => n.Contains(p, StringComparison.OrdinalIgnoreCase)));

    private void StatChanges(string kind, string id, Dictionary<GameStat, int> stats, Func<string, bool> keep)
    {
        if (stats == null) return;
        var now = new Dictionary<string, int>();
        foreach (var kv in stats.ToList())
        {
            string n = kv.Key.ToString();
            if (kv.Value != 0 && keep(n)) now[n] = kv.Value;
        }
        string key = kind + "|" + id;
        if (!_lastStats.TryGetValue(key, out var old))
        {
            _lastStats[key] = now;
            Write(kind, new Dictionary<string, object> { ["id"] = id, ["all"] = now });
            return;
        }
        var diff = new Dictionary<string, object>();
        foreach (var kv in now)
            if (!old.TryGetValue(kv.Key, out var v) || v != kv.Value) diff[kv.Key] = new[] { v, kv.Value };
        foreach (var kv in old)
            if (!now.ContainsKey(kv.Key)) diff[kv.Key] = new[] { kv.Value, 0 };
        if (diff.Count == 0) return;
        _lastStats[key] = now;
        Write(kind, new Dictionary<string, object> { ["id"] = id, ["changed"] = diff });
    }

    private void PlayerBuffs(Entity player)
    {
        var list = player.GetComponent<Buffs>()?.BuffsList;
        if (list == null) return;
        // Several copies of one buff count as one, with the highest charges.
        var best = new Dictionary<string, Buff>();
        var now = new Dictionary<string, int>();
        foreach (var b in list.ToList())
        {
            string n = b?.Name;
            if (string.IsNullOrEmpty(n)) continue;
            int charges = b.BuffCharges;
            if (now.TryGetValue(n, out var c) && c >= charges) continue;
            now[n] = charges;
            best[n] = b;
        }
        foreach (var (n, b) in best)
        {
            bool had = _buffs.TryGetValue(n, out var was);
            if (had && was == now[n]) continue;
            Write("buff", new Dictionary<string, object>
            {
                ["name"] = n,
                ["state"] = had ? "charges" : "on",
                ["charges"] = now[n],
                ["stacks"] = T(() => (int)b.BuffStacks),
                ["slot"] = T(() => b.FlaskSlot),
                ["timer"] = T(() => Num(b.Timer)),
                ["maxTime"] = T(() => Num(b.MaxTime)),
            });
        }
        foreach (var n in _buffs.Keys.Where(k => !now.ContainsKey(k)).ToList())
            Write("buff", new Dictionary<string, object> { ["name"] = n, ["state"] = "off" });
        _buffs.Clear();
        foreach (var kv in now) _buffs[kv.Key] = kv.Value;
    }

    private void SkillBar()
    {
        var want = Split(S.GlorySkills.Value);
        var icons = Gc.IngameState.IngameUi.SkillBar?.Skills;
        if (icons == null) return;
        int i = 0;
        foreach (var icon in icons.ToList())
        {
            int slot = i++;
            if (icon == null) continue;
            string name = T(() => icon.Skill?.Name) as string;
            if (string.IsNullOrEmpty(name) || !Wanted(want, name)) continue;
            var parts = new List<string>();
            Walk(icon, "", 0, parts);
            Changed("bar|" + slot, "bar", new Dictionary<string, object>
            {
                ["slot"] = slot,
                ["skill"] = name,
                ["elements"] = parts,
            });
        }
    }

    private static void Walk(Element e, string at, int depth, List<string> parts)
    {
        if (e == null || depth > 4 || parts.Count >= 40) return;
        parts.Add($"{(at == "" ? "root" : at)} vis={T(() => e.IsVisibleLocal)} act={T(() => e.IsActive)} sat={T(() => e.IsSaturated)}" +
                  $" hl={T(() => e.isHighlighted)} w={T(() => Num(e.Width))} h={T(() => Num(e.Height))}" +
                  $" x={T(() => Num(e.X))} y={T(() => Num(e.Y))} tex={T(() => e.TextureName)} txt={T(() => e.Text)}");
        IList<Element> kids;
        try { kids = e.Children; } catch { return; }
        for (int i = 0; kids != null && i < kids.Count && i < 12; i++)
            Walk(kids[i], at == "" ? i.ToString() : at + "." + i, depth + 1, parts);
    }

    private void Thresholds(Actor actor)
    {
        var table = actor.Thresholds;
        if (table == null) return;
        var values = new Dictionary<string, object>();
        foreach (var kv in table.ToList())
            values[kv.Key.ToString()] = T(() => $"{kv.Value.CurrentValue}/{kv.Value.Threshold}");
        Changed("thresholds", "threshold", values);
    }

    private void Vitals(Entity player)
    {
        var l = player.GetComponent<Life>();
        if (l == null) return;
        int hp = Pct(l.CurHP, l.MaxHP), mana = Pct(l.CurMana, l.MaxMana), es = Pct(l.CurES, l.MaxES);
        if (Math.Abs(hp - _hp) < 5 && Math.Abs(mana - _mana) < 5 && Math.Abs(es - _es) < 5) return;
        _hp = hp; _mana = mana; _es = es;
        Write("vitals", new Dictionary<string, object>
        {
            ["hp"] = hp, ["mana"] = mana, ["es"] = es, ["maxHp"] = l.MaxHP, ["maxMana"] = l.MaxMana,
        });
    }

    private void Pack(Entity player)
    {
        int r22 = 0, r45 = 0, r60 = 0;
        var elites = new List<Dictionary<string, object>>();
        foreach (var m in Gc.EntityListWrapper?.ValidEntitiesByType[EntityType.Monster] ?? new List<Entity>())
        {
            try
            {
                if (m == null || !m.IsAlive || !m.IsHostile) continue;
                float d = m.DistancePlayer;
                if (d > 90) continue;
                if (d <= 22) r22++;
                if (d <= 45) r45++;
                if (d <= 60) r60++;
                if (elites.Count >= 5 || (m.Rarity != MonsterRarity.Rare && m.Rarity != MonsterRarity.Unique)) continue;
                var l = m.GetComponent<Life>();
                elites.Add(new Dictionary<string, object>
                {
                    ["id"] = m.Id,
                    ["rarity"] = m.Rarity.ToString(),
                    ["path"] = m.Path?.Split('/').Last(),
                    ["dist"] = (int)d,
                    ["hp"] = l == null ? -1 : Pct(l.CurHP, l.MaxHP),
                    ["buffs"] = T(() => m.GetComponent<Buffs>()?.BuffsList?.Where(b => b != null).Select(b => b.Name).Distinct().Take(20).ToList()),
                });
            }
            catch { }
        }
        Changed("pack", "pack", new Dictionary<string, object>
        {
            ["r22"] = r22, ["r45"] = r45, ["r60"] = r60, ["elites"] = elites,
        });
    }

    // ---------------------------------------------------------------- search for the Glory value

    // The buff that shows a Glory skill was really cast.
    private static readonly Dictionary<string, string> GloryBuffs = new()
    {
        ["SandblastPlayer"] = "sand_vortex",
        ["ShockAndAwePlayer"] = "fulgurating_strikes",
    };

    private GloryFinder _finder;
    private long _gloryContainer;

    private void GlorySearch(long now, Entity player, Actor actor, List<(string id, ActorSkill s)> tracked)
    {
        if (tracked.Count == 0) return;
        var m = tracked[0].s.M;
        _finder ??= new GloryFinder((a, n) => Gc.Player?.M?.ReadBytes(a, n), Write);
        var targets = new List<GloryFinder.Target>();
        foreach (var (id, s) in tracked)
        {
            if (!id.EndsWith("#1") || !GloryBuffs.TryGetValue(s.Name, out var buff)) continue;
            if (!_gloryCaps.TryGetValue(s.Name, out int cap) || cap <= 0)
                _gloryCaps[s.Name] = cap = s.Stats != null && s.Stats.TryGetValue(GameStat.VirtualMaximumAmountOfGlory, out var c) ? c : 0;
            if (cap > 0) targets.Add(new GloryFinder.Target { Skill = s.Name, Cap = cap, BuffUp = _buffs.ContainsKey(buff) });
        }
        if (targets.Count == 0) return;
        long container = m.Read<long>(tracked[0].s.Address + CONTAINER_OFFSET);
        if (container != _gloryContainer)
        {
            _gloryContainer = container;
            Write("gloryRoots", new Dictionary<string, object>
            {
                ["container"] = container.ToString("X"),
                ["actor"] = actor.Address.ToString("X"),
                ["player"] = player.Address.ToString("X"),
                ["skills"] = actor.ActorSkills.Select(s => $"{s.Name} {s.Address:X} id={s.Id:X}").ToList(),
            });
        }
        _finder.Tick(now, targets, () =>
        {
            var roots = new List<(string, long, int)>();
            roots.Add(("container", container, 0x800));
            foreach (var (id, s) in tracked) roots.Add((id, s.Address, 0x400));
            roots.Add(("actor", actor.Address, 0x1000));
            roots.Add(("stats", player.GetComponent<Stats>()?.Address ?? 0, 0x400));
            roots.Add(("buffs", player.GetComponent<Buffs>()?.Address ?? 0, 0x400));
            roots.Add(("player", player.GetComponent<Player>()?.Address ?? 0, 0x800));
            return roots;
        });
    }

    // ---------------------------------------------------------------- writing

    private void Changed(string key, string kind, Dictionary<string, object> data)
    {
        string text = JsonConvert.SerializeObject(data, Formatting.None);
        if (_last.TryGetValue(key, out var old) && old == text) return;
        _last[key] = text;
        Write(kind, data);
    }

    private void Write(string kind, Dictionary<string, object> data)
    {
        if (_lines >= S.MaxBuildLogLines.Value) return;
        _lines++;
        _pending.Add(JsonConvert.SerializeObject(new Dictionary<string, object>
        {
            ["t"] = DateTime.Now.ToString("HH:mm:ss.fff"),
            ["e"] = kind,
            ["d"] = data,
        }, Formatting.None));
    }

    public void Flush(bool wait = false)
    {
        _flushAt = _clock.ElapsedMilliseconds;
        if (!wait && !_writeTask.IsCompleted) return;
        if (_pending.Count > 0)
        {
            var lines = _pending.ToList();
            _pending.Clear();
            _path ??= Path.Combine(Path.GetDirectoryName(_plugin.LearnedAttacksFile) ?? ".", $"BuildLog_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl");
            var path = _path;
            _writeTask = Task.Run(() =>
            {
                lock (_fileLock)
                {
                    try { File.AppendAllLines(path, lines); }
                    catch (Exception ex) { DebugWindow.LogError($"[EffectZones] Build log could not write: {ex.Message}"); }
                }
            });
        }
        if (wait) { try { _writeTask.Wait(2000); } catch { } }
    }

    // ---------------------------------------------------------------- helpers

    // A part that cannot be read is reported once and does not stop the others.
    private void Try(string part, Action a)
    {
        try { a(); }
        catch (Exception ex)
        {
            if (_last.TryAdd("err|" + part + ex.GetType().Name, ""))
                Write("error", new Dictionary<string, object> { ["part"] = part, ["error"] = ex.GetType().Name + ": " + ex.Message });
        }
    }

    private static object T(Func<object> f) { try { return f(); } catch (Exception ex) { return "ERR " + ex.GetType().Name; } }
    private static double Num(float f) => float.IsFinite(f) && f < 1e9f ? Math.Round(f, 2) : -1;
    private static int Pct(int cur, int max) => max > 0 ? (int)Math.Round(100.0 * cur / max) : 0;
    private static string[] Split(string s) => (s ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static bool Wanted(string[] want, string name) => want.Any(w => name.StartsWith(w, StringComparison.OrdinalIgnoreCase));
}
