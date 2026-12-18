using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using Newtonsoft.Json;

namespace EffectZones;

// Inspector: writes what the HUD can read about monsters, effects, the player and the area to
// files, so it can be checked whether each value is real before anything is built on it.
// It changes nothing in the game and nothing in learning or drawing.
//
//   Dump Key           -> InspectorDump_<time>.json: one full snapshot (monsters, effects, player,
//                         other players, area, terrain around the player).
//   Log Attack Starts  -> InspectorAttacks.jsonl: one line per monster attack start, with its
//                         animation timing, melee damage shape and skill radius. Full animation
//                         data is written the first time a monster+skill#animation is seen only.
//   Auto Catalog       -> InspectorCatalog.jsonl: every monster type, ground effect, area, player
//                         skill and buff/debuff the first time it is met, written automatically.
//                         What was recorded is remembered in InspectorSeen.json across sessions,
//                         so nothing is recorded twice. A record with unreadable values ("ERR") is
//                         tried again on the next sightings, up to MAX_ATTEMPTS times.
//
// Every value is read on its own; one that fails shows as "ERR <type>" instead of stopping the rest.
public class Inspector
{
    private const int MAX_MONSTERS = 15;
    private const int MAX_EFFECTS = 60;
    private const int MAX_ANIMATIONS = 60;
    private const int MAX_STAGES = 16;
    private const int TERRAIN_HALF = 12;
    private const long FLUSH_EVERY_MS = 2000;
    private const long SCAN_EVERY_MS = 500;
    private const int MAX_ATTEMPTS = 3;
    private const int MAX_SEEN = 100000;

    private readonly EffectZones _plugin;
    private readonly List<string> _pending = new();
    private HashSet<string> _seen;                           // recorded for good (persisted)
    private readonly Dictionary<string, int> _attempts = new(); // tries that came back with ERR
    private readonly List<string> _pendingCatalog = new();
    private bool _seenDirty;
    private long _lastScanMs = -SCAN_EVERY_MS;
    private string _lastAreaKey;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private long _lastFlushMs;
    private int _linesThisSession;
    private Task _writeTask = Task.CompletedTask;
    private readonly object _fileLock = new();
    private Dictionary<string, object> _varieties;   // monster type id -> ranges, built once

    public Inspector(EffectZones plugin)
    {
        _plugin = plugin;
        _plugin.Settings.Inspector.ForgetSeen.OnPressed += Forget;
    }

    // Everything is recorded again from now on.
    public void Forget()
    {
        EnsureSeenLoaded();
        _seen.Clear();
        _attempts.Clear();
        _seenDirty = true;
        DebugWindow.LogMsg("[EffectZones] Inspector: forgot everything recorded; it will be recorded again");
    }

    private GameController Gc => _plugin.GameController;
    private EffectZonesSettings.InspectorSettings S => _plugin.Settings.Inspector;
    private string Dir => Path.GetDirectoryName(_plugin.LearnedAttacksFile) ?? ".";

    // ---------------------------------------------------------------- tick

    public void Tick()
    {
        if (!S.Enable.Value) return;
        if (S.DumpKey.PressedOnce()) Dump();
        long now = _clock.ElapsedMilliseconds;
        if (S.AutoCatalog.Value && now - _lastScanMs >= SCAN_EVERY_MS)
        {
            _lastScanMs = now;
            try { ScanForNew(); }
            catch (Exception ex) { DebugWindow.LogError($"[EffectZones] Inspector scan failed: {ex.Message}"); }
        }
        if ((_pending.Count > 0 || _pendingCatalog.Count > 0 || _seenDirty) && now - _lastFlushMs > FLUSH_EVERY_MS) Flush();
    }

    public void Flush()
    {
        _lastFlushMs = _clock.ElapsedMilliseconds;
        if (!_writeTask.IsCompleted) return;
        var attackLines = _pending.ToList();
        var catalogLines = _pendingCatalog.ToList();
        _pending.Clear();
        _pendingCatalog.Clear();
        string seenJson = null;
        if (_seenDirty && _seen != null)
        {
            seenJson = JsonConvert.SerializeObject(_seen.OrderBy(x => x).ToList(), Formatting.Indented);
            _seenDirty = false;
        }
        if (attackLines.Count == 0 && catalogLines.Count == 0 && seenJson == null) return;

        var attackPath = Path.Combine(Dir, "InspectorAttacks.jsonl");
        var catalogPath = Path.Combine(Dir, "InspectorCatalog.jsonl");
        var seenPath = SeenPath;
        _writeTask = Task.Run(() =>
        {
            lock (_fileLock)
            {
                try
                {
                    if (attackLines.Count > 0) File.AppendAllLines(attackPath, attackLines);
                    if (catalogLines.Count > 0) File.AppendAllLines(catalogPath, catalogLines);
                    if (seenJson != null) File.WriteAllText(seenPath, seenJson);
                }
                catch (Exception ex) { DebugWindow.LogError($"[EffectZones] Inspector could not write: {ex.Message}"); }
            }
        });
    }

    // ---------------------------------------------------------------- auto catalog

    private string SeenPath => Path.Combine(Dir, "InspectorSeen.json");

    private void EnsureSeenLoaded()
    {
        if (_seen != null) return;
        _seen = new HashSet<string>();
        try
        {
            if (File.Exists(SeenPath))
                foreach (var k in JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(SeenPath)) ?? new List<string>())
                    _seen.Add(k);
        }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] Inspector could not read {SeenPath}: {ex.Message}");
        }
    }

    public bool IsSeen(string key)
    {
        EnsureSeenLoaded();
        return _seen.Contains(key);
    }

    // Writes one catalog record for key, unless it was recorded before. A record with unreadable
    // values is kept but tried again later; after MAX_ATTEMPTS it counts as recorded anyway.
    private bool Record(string key, string kind, Func<object> build)
    {
        EnsureSeenLoaded();
        if (_seen.Contains(key) || _seen.Count >= MAX_SEEN) return false;
        object data;
        try { data = build(); }
        catch (Exception ex) { data = "ERR " + ex.GetType().Name; }

        string json = JsonConvert.SerializeObject(new Dictionary<string, object>
        {
            ["t"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["kind"] = kind,
            ["key"] = key,
            ["data"] = data,
        }, Formatting.None);

        int tries = _attempts.TryGetValue(key, out var n) ? n + 1 : 1;
        bool hasErrors = json.Contains("\"ERR ");
        if (!hasErrors || tries >= MAX_ATTEMPTS)
        {
            _seen.Add(key);
            _attempts.Remove(key);
            _seenDirty = true;
        }
        else
        {
            _attempts[key] = tries;
        }
        _pendingCatalog.Add(json);
        return true;
    }

    private void ScanForNew()
    {
        var player = Gc?.Player;
        if (player == null) return;
        var pGrid = player.GridPos;
        float range = S.DumpRange.Value;
        int budget = S.MaxNewPerScan.Value;   // heavy reads are spread out over several scans

        // Area, once per area (name + level).
        var area = T(() => Gc.Area.CurrentArea) as AreaInstance;
        string areaKey = "area|" + (T(() => area?.Name) as string ?? "?") + "|" + (T(() => area?.RealLevel)?.ToString() ?? "?");
        if (areaKey != _lastAreaKey)
        {
            _lastAreaKey = areaKey;
            if (Record(areaKey, "area", () => new Dictionary<string, object>
                {
                    ["area"] = AreaInfo(),
                    ["server"] = ServerInfo(),
                    ["terrain"] = TerrainInfo(pGrid),
                }))
                budget--;
        }

        // Player skills and the buffs / debuffs on the player (with their source).
        if (player.TryGetComponent<Actor>(out var pa))
        {
            foreach (var s in pa.ActorSkills ?? new List<ActorSkill>())
            {
                if (budget <= 0) break;
                if (s == null) continue;
                string name = T(() => s.InternalName ?? s.Name) as string;
                if (string.IsNullOrEmpty(name)) continue;
                if (Record("playerskill|" + name, "playerSkill", () => SkillInfo(s, true))) budget--;
            }
        }
        foreach (var b in T(() => player.GetComponent<Buffs>()?.BuffsList) as List<Buff> ?? new List<Buff>())
        {
            if (budget <= 0) break;
            if (b == null) continue;
            string name = T(() => b.Name) as string;
            if (string.IsNullOrEmpty(name)) continue;
            if (Record("buff|" + name, "playerBuff", () => new Dictionary<string, object>
                {
                    ["name"] = name,
                    ["displayName"] = T(() => b.DisplayName),
                    ["charges"] = T(() => b.BuffCharges),
                    ["maxTime"] = T(() => b.MaxTime),
                    ["source"] = T(() => b.SourceEntity?.Path),
                    ["sourceSkill"] = T(() => b.SourceSkill?.InternalName ?? b.SourceSkill?.Name),
                    ["invisible"] = T(() => b.IsInvisible),
                }))
                budget--;
        }

        // Monster types (alive, in range).
        foreach (var m in Gc.EntityListWrapper?.ValidEntitiesByType[EntityType.Monster] ?? new List<Entity>())
        {
            if (budget <= 0) break;
            if (m == null || !SafeBool(() => m.IsAlive) || SafeFloat(() => m.DistancePlayer) > range) continue;
            string path = T(() => m.Path) as string;
            if (string.IsNullOrEmpty(path)) continue;
            int at = path.IndexOf('@');
            string key = "monster|" + (at > 0 ? path[..at] : path);
            if (IsSeen(key)) continue;
            if (Record(key, "monster", () => MonsterInfo(m, pGrid))) budget--;
        }

        // Ground effects, by their animated base path (what EffectZones and the learner key on).
        var ownIds = OwnIds(player);
        foreach (var type in new[] { EntityType.Effect, EntityType.MonsterMods, EntityType.Terrain, EntityType.None })
        {
            foreach (var e in Gc.EntityListWrapper?.ValidEntitiesByType[type] ?? new List<Entity>())
            {
                if (budget <= 0) break;
                if (e == null || SafeFloat(() => e.DistancePlayer) > range) continue;
                string basePath = T(() => e.GetComponent<Animated>()?.BaseAnimatedObjectEntity?.Path) as string;
                if (string.IsNullOrEmpty(basePath)) continue;
                string key = "effect|" + basePath;
                if (IsSeen(key)) continue;
                if (Record(key, "effect", () => EffectInfo(e, pGrid, ownIds))) budget--;
            }
        }
    }

    private static HashSet<uint> OwnIds(Entity player)
    {
        var ownIds = new HashSet<uint>();
        try
        {
            if (player.TryGetComponent<Actor>(out var pa))
            {
                foreach (var d in pa.DeployedObjects ?? new List<DeployedObject>())
                    if (d != null) ownIds.Add(d.ObjectId);
                var spawned = pa.CurrentAction?.SpawnedEntity;
                if (spawned != null) ownIds.Add(spawned.Id);
                var proj = pa.CurrentAction?.ProjectileEntity;
                if (proj != null) ownIds.Add(proj.Id);
            }
        }
        catch { }
        return ownIds;
    }

    // ---------------------------------------------------------------- attack start log

    // Called by the learner when a hostile monster starts an attack.
    public void OnAttackStart(Entity m, Actor actor, ActorSkill skill, string key, Vector2 playerGrid)
    {
        if (!S.Enable.Value || !S.LogAttackStarts.Value) return;
        if (_linesThisSession >= S.MaxAttackLines.Value) return;
        _linesThisSession++;

        var ac = T(() => actor.AnimationController) as AnimationController;
        int animId = ac != null ? SafeInt(() => ac.CurrentAnimationId) : -1;
        // Full animation data only the first time this monster+attack is ever seen.
        EnsureSeenLoaded();
        bool full = !_seen.Contains("attack|" + key);
        if (full && _seen.Count < MAX_SEEN)
        {
            _seen.Add("attack|" + key);
            _seenDirty = true;
        }

        var line = new Dictionary<string, object>
        {
            ["t"] = DateTime.Now.ToString("HH:mm:ss.fff"),
            ["key"] = key,
            ["rarity"] = T(() => m.Rarity.ToString()),
            ["dist"] = T(() => Round(Vector2.Distance(playerGrid, m.GridPos))),
            ["dest"] = T(() => new[] { actor.CurrentAction.DestinationX, actor.CurrentAction.DestinationY }),
            ["targetIsPlayer"] = T(() => actor.CurrentAction.Target?.Id == Gc.Player.Id),
            ["anim"] = ac == null ? null : AnimNow(ac),
            ["skill"] = SkillInfo(skill, full),
            ["melee"] = T(() => m.TryGetComponent<Melee>(out var mel) ? MeleeInfo(mel) : null),
        };
        if (full && ac != null)
        {
            line["animPatterns"] = T(() => PatternsFor(ac, animId));
            line["animStages"] = T(() => StagesFor(ac, animId));
            line["variety"] = T(() => Variety(m.Path));
        }
        _pending.Add(JsonConvert.SerializeObject(line, Formatting.None));
    }

    // ---------------------------------------------------------------- full snapshot

    public void Dump()
    {
        Dictionary<string, object> snap;
        try
        {
            snap = BuildSnapshot();
        }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] Inspector snapshot failed: {ex.Message}");
            return;
        }

        var path = Path.Combine(Dir, $"InspectorDump_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        string json;
        try { json = JsonConvert.SerializeObject(snap, Formatting.Indented); }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] Inspector could not serialize: {ex.Message}");
            return;
        }
        Task.Run(() =>
        {
            lock (_fileLock)
            {
                try { File.WriteAllText(path, json); }
                catch (Exception ex) { DebugWindow.LogError($"[EffectZones] Inspector could not write {path}: {ex.Message}"); }
            }
        });
        DebugWindow.LogMsg($"[EffectZones] Inspector wrote {Path.GetFileName(path)}");
    }

    private Dictionary<string, object> BuildSnapshot()
    {
        var player = Gc.Player;
        var pGrid = player.GridPos;
        float range = S.DumpRange.Value;

        var ownIds = OwnIds(player);

        var monsters = (Gc.EntityListWrapper?.ValidEntitiesByType[EntityType.Monster] ?? new List<Entity>())
            .Where(e => e != null && SafeBool(() => e.IsAlive) && SafeFloat(() => e.DistancePlayer) <= range)
            .OrderBy(e => SafeFloat(() => e.DistancePlayer)).Take(MAX_MONSTERS).ToList();

        var effectTypes = new[] { EntityType.Effect, EntityType.MonsterMods, EntityType.Terrain, EntityType.None };
        var effects = effectTypes
            .SelectMany(t => Gc.EntityListWrapper?.ValidEntitiesByType[t] ?? new List<Entity>())
            .Where(e => e != null && SafeFloat(() => e.DistancePlayer) <= range)
            .OrderBy(e => SafeFloat(() => e.DistancePlayer)).Take(MAX_EFFECTS).ToList();

        var players = (Gc.EntityListWrapper?.ValidEntitiesByType[EntityType.Player] ?? new List<Entity>())
            .Where(e => e != null && e.Id != player.Id).ToList();

        return new Dictionary<string, object>
        {
            ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["area"] = AreaInfo(),
            ["server"] = ServerInfo(),
            ["player"] = PlayerInfo(player),
            ["otherPlayers"] = players.Select(p => new Dictionary<string, object>
            {
                ["path"] = T(() => p.Path),
                ["id"] = T(() => p.Id),
                ["grid"] = T(() => V(p.GridPos)),
                ["name"] = T(() => p.GetComponent<Player>()?.PlayerName),
                ["deployed"] = T(() => Deployed(p)),
            }).ToList(),
            ["monsters"] = monsters.Select(m => MonsterInfo(m, pGrid)).ToList(),
            ["effects"] = effects.Select(e => EffectInfo(e, pGrid, ownIds)).ToList(),
            ["terrain"] = TerrainInfo(pGrid),
        };
    }

    // ---------------------------------------------------------------- sections

    private object AreaInfo()
    {
        var a = T(() => Gc.Area.CurrentArea) as AreaInstance;
        return new Dictionary<string, object>
        {
            ["name"] = T(() => a?.Name),
            ["level"] = T(() => a?.RealLevel),
            ["act"] = T(() => a?.Act),
            ["isTown"] = T(() => a?.IsTown),
            ["isHideout"] = T(() => a?.IsHideout),
            ["isPeaceful"] = T(() => a?.IsPeaceful),
            ["mapStats"] = T(() => Gc.IngameState.Data.MapStats?.Where(kv => kv.Value != 0).Take(60)
                .ToDictionary(kv => kv.Key.ToString(), kv => (object)kv.Value)),
            ["timeInMap"] = T(() => Gc.IngameState.Data.TimeInMap.TotalSeconds),
        };
    }

    private object ServerInfo()
    {
        return new Dictionary<string, object>
        {
            ["latency"] = T(() => Gc.IngameState.ServerData.Latency),
            ["monstersRemaining"] = T(() => (int)Gc.IngameState.ServerData.MonstersRemaining),
            ["nearestPlayers"] = T(() => Gc.IngameState.ServerData.NearestPlayers?.Select(p => p?.PlayerName).ToList()),
            ["entityEffects"] = T(() => Gc.IngameState.ServerData.EntityEffects?.Take(30)
                .Select(ee => ee?.Entity?.Path).ToList()),
        };
    }

    private object PlayerInfo(Entity p)
    {
        var info = new Dictionary<string, object>
        {
            ["path"] = T(() => p.Path),
            ["id"] = T(() => p.Id),
            ["grid"] = T(() => V(p.GridPos)),
            ["pos"] = T(() => V(p.Pos)),
            ["boundsCenter"] = T(() => V(p.BoundsCenterPos)),
            ["render"] = T(() => RenderInfo(p)),
            ["positioned"] = T(() => PositionedInfo(p)),
            ["life"] = T(() => LifeInfo(p)),
            ["buffs"] = T(() => BuffsInfo(p)),
            ["rangeStats"] = T(() => StatsMatching(p.GetComponent<Stats>()?.StatDictionary,
                "Range", "AttackDistance", "AreaOfEffect", "ProjectileSpeed")),
            ["deployed"] = T(() => Deployed(p)),
        };
        if (p.TryGetComponent<Actor>(out var actor))
        {
            info["action"] = T(() => actor.Action.ToString());
            info["currentAction"] = T(() => ActionInfo(actor));
            info["skills"] = T(() => actor.ActorSkills?.Where(s => s != null && !string.IsNullOrEmpty(s.Name))
                .Select(s => SkillInfo(s, true)).ToList());
            info["anim"] = T(() => actor.AnimationController == null ? null : AnimNow(actor.AnimationController));
        }
        return info;
    }

    private object MonsterInfo(Entity m, Vector2 pGrid)
    {
        var info = new Dictionary<string, object>
        {
            ["path"] = T(() => m.Path),
            ["id"] = T(() => m.Id),
            ["rarity"] = T(() => m.Rarity.ToString()),
            ["hostile"] = T(() => m.IsHostile),
            ["targetable"] = T(() => m.IsTargetable),
            ["hidden"] = T(() => m.IsHidden),
            ["dist"] = T(() => Round(Vector2.Distance(pGrid, m.GridPos))),
            ["grid"] = T(() => V(m.GridPos)),
            ["pos"] = T(() => V(m.Pos)),
            ["boundsCenter"] = T(() => V(m.BoundsCenterPos)),
            ["render"] = T(() => RenderInfo(m)),
            ["positioned"] = T(() => PositionedInfo(m)),
            ["movingTo"] = T(() => m.TryGetComponent<Movement>(out var mv) ? V(mv.MovingToGridPos) : null),
            ["pathTarget"] = T(() => m.TryGetComponent<Pathfinding>(out var pf) ? pf.TargetMovePos.ToString() : null),
            ["life"] = T(() => LifeInfo(m)),
            ["mods"] = T(() => m.GetComponent<ObjectMagicProperties>()?.Mods),
            ["buffs"] = T(() => BuffsInfo(m)),
            ["cannotBeDamaged"] = T(() => m.Stats != null && m.Stats.TryGetValue(GameStat.CannotBeDamaged, out var v) ? v : 0),
            ["variety"] = T(() => Variety(m.Path)),
            ["melee"] = T(() => m.TryGetComponent<Melee>(out var mel) ? MeleeInfo(mel) : null),
        };
        if (m.TryGetComponent<Actor>(out var actor))
        {
            info["action"] = T(() => actor.Action.ToString());
            info["currentAction"] = T(() => ActionInfo(actor));
            info["skills"] = T(() => actor.ActorSkills?.Where(s => s != null && !string.IsNullOrEmpty(s.Name))
                .Select(s => SkillInfo(s, true)).ToList());
            info["deployed"] = T(() => Deployed(m));
            var ac = T(() => actor.AnimationController) as AnimationController;
            if (ac != null)
            {
                info["anim"] = T(() => AnimNow(ac));
                info["animations"] = T(() => AllAnimations(ac));
            }
        }
        return info;
    }

    private object EffectInfo(Entity e, Vector2 pGrid, HashSet<uint> ownIds)
    {
        return new Dictionary<string, object>
        {
            ["path"] = T(() => e.Path),
            ["basePath"] = T(() => e.GetComponent<Animated>()?.BaseAnimatedObjectEntity?.Path),
            ["id"] = T(() => e.Id),
            ["type"] = T(() => e.Type.ToString()),
            ["ownedByPlayer"] = T(() => ownIds.Contains(e.Id)),
            ["hostile"] = T(() => e.IsHostile),
            ["dist"] = T(() => Round(Vector2.Distance(pGrid, e.GridPos))),
            ["grid"] = T(() => V(e.GridPos)),
            ["pos"] = T(() => V(e.Pos)),
            ["positioned"] = T(() => PositionedInfo(e)),
            ["radiusGrid"] = T(() => EffectZones.EffectRadiusGrid(e)),
            ["ground"] = T(() => e.TryGetComponent<GroundEffect>(out var g)
                ? new Dictionary<string, object>
                {
                    ["duration"] = T(() => g.Duration),
                    ["maxDuration"] = T(() => g.MaxDuration),
                    ["scale"] = T(() => g.Scale),
                    ["sizeIncreaseOverTime"] = T(() => g.SizeIncreaseOverTime),
                    ["baseSize"] = T(() => g.EffectDescription?.BaseSize),
                }
                : null),
            ["beam"] = T(() => e.TryGetComponent<Beam>(out var b) ? new[] { V(b.BeamStart), V(b.BeamEnd) } : null),
            ["timeLeft"] = T(() => e.TryGetComponent<TimerComponent>(out var tc) ? tc.TimeLeft : (float?)null),
            ["buffSources"] = T(() => BuffsInfo(e)),
        };
    }

    private object TerrainInfo(Vector2 pGrid)
    {
        var data = Gc.IngameState.Data;
        int px = (int)pGrid.X, py = (int)pGrid.Y;
        return new Dictionary<string, object>
        {
            ["areaDimensions"] = T(() => data.AreaDimensions.ToString()),
            ["playerGrid"] = new[] { px, py },
            ["note"] = "rows are [y][x] around the player, y from top; player is the centre cell",
            ["pathfindingSize"] = T(() => $"{data.RawPathfindingData?.Length} x {data.RawPathfindingData?.FirstOrDefault()?.Length}"),
            ["pathfinding"] = T(() => Window(data.RawPathfindingData, px, py)),
            ["targeting"] = T(() => Window(data.RawTerrainTargetingData, px, py)),
            ["heightCentre"] = T(() => data.RawTerrainHeightData?[py]?[px]),
            ["heightRow"] = T(() => Enumerable.Range(px - 5, 11).Select(x => Round(data.RawTerrainHeightData[py][x])).ToList()),
        };
    }

    // ---------------------------------------------------------------- pieces

    private static List<string> Window(int[][] grid, int px, int py)
    {
        if (grid == null) return null;
        var rows = new List<string>();
        for (int y = py - TERRAIN_HALF; y <= py + TERRAIN_HALF; y++)
        {
            var row = new System.Text.StringBuilder();
            for (int x = px - TERRAIN_HALF; x <= px + TERRAIN_HALF; x++)
            {
                if (y < 0 || y >= grid.Length || grid[y] == null || x < 0 || x >= grid[y].Length) row.Append('?');
                else if (x == px && y == py) row.Append('@');
                else row.Append(Math.Clamp(grid[y][x], 0, 9));
            }
            rows.Add(row.ToString());
        }
        return rows;
    }

    private object ActionInfo(Actor actor)
    {
        var ca = actor.CurrentAction;
        if (ca == null) return null;
        return new Dictionary<string, object>
        {
            ["skill"] = T(() => ca.Skill?.InternalName ?? ca.Skill?.Name),
            ["actionType"] = T(() => ca.ActionType.ToString()),
            ["dest"] = T(() => new[] { ca.DestinationX, ca.DestinationY }),
            ["target"] = T(() => ca.Target?.Path),
            ["targetId"] = T(() => ca.Target?.Id),
            ["spawned"] = T(() => ca.SpawnedEntity?.Path),
            ["projectile"] = T(() => ca.ProjectileEntity?.Path),
            ["projectilePos"] = T(() => ca.ProjectilePosition.ToString()),
        };
    }

    private object SkillInfo(ActorSkill s, bool withStats)
    {
        if (s == null) return null;
        var info = new Dictionary<string, object>
        {
            ["name"] = T(() => s.Name),
            ["internal"] = T(() => s.InternalName),
            ["id"] = T(() => $"{s.Id}/{s.Id2}"),
            ["attack"] = T(() => s.IsAttack),
            ["spell"] = T(() => s.IsSpell),
            ["channel"] = T(() => s.IsChanneling),
            ["instant"] = T(() => s.IsInstant),
            ["castMs"] = T(() => Round((float)s.CastTime.TotalMilliseconds)),
            ["aps100"] = T(() => s.HundredTimesAttacksPerSecond),
            ["cooldown"] = T(() => s.Cooldown),
            ["using"] = T(() => s.IsUsing),
            ["deployed"] = T(() => s.DeployedObjects?.Count ?? 0),
        };
        if (withStats)
            info["stats"] = T(() => StatsMatching(s.Stats, "Radius", "Range", "AttackDistance", "Projectile", "AreaOfEffect", "Duration"));
        return info;
    }

    private object AnimNow(AnimationController ac) => new Dictionary<string, object>
    {
        ["id"] = T(() => ac.CurrentAnimationId),
        ["stage"] = T(() => ac.CurrentAnimationStage),
        ["progress"] = T(() => Round(ac.AnimationProgress)),
        ["completesInMs"] = T(() => Round((float)ac.AnimationCompletesIn.TotalMilliseconds)),
        ["activeForMs"] = T(() => Round((float)ac.AnimationActiveFor.TotalMilliseconds)),
        ["speed"] = T(() => Round(ac.AnimationSpeed)),
        ["timeline"] = T(() => ac.AnimationTimelineName),
    };

    private object AllAnimations(AnimationController ac)
    {
        var sal = ac.SupportedAnimationList;
        if (sal == null) return null;
        return new Dictionary<string, object>
        {
            ["count"] = T(() => sal.Animations?.Count),
            ["metadata"] = T(() => sal.MetadataEntries?.Take(MAX_ANIMATIONS)
                .Select(x => new Dictionary<string, object> { ["name"] = T(() => x.Name), ["baseMs"] = T(() => x.BaseDuration) }).ToList()),
            ["views"] = T(() => sal.Views?.Take(MAX_ANIMATIONS)
                .Select(x => new Dictionary<string, object> { ["name"] = T(() => x.Name), ["meta"] = T(() => x.MetadataId), ["baseMs"] = T(() => x.BaseDuration) }).ToList()),
            ["meleePatterns"] = T(() => sal.AnimationMeleeDamagePatterns?
                .ToDictionary(kv => kv.Key.ToString(), kv => (object)kv.Value?.Select(Pat).ToList())),
        };
    }

    private object PatternsFor(AnimationController ac, int animId)
    {
        var dict = ac.SupportedAnimationList?.AnimationMeleeDamagePatterns;
        if (dict == null || !dict.TryGetValue(animId, out var list)) return null;
        return list?.Select(Pat).ToList();
    }

    private object StagesFor(AnimationController ac, int animId)
    {
        var anims = ac.SupportedAnimationList?.Animations;
        if (anims == null || animId < 0 || animId >= anims.Count) return null;
        return anims[animId]?.AllStages?.Take(MAX_STAGES).Select(st => new Dictionary<string, object>
        {
            ["name"] = T(() => st.StageName),
            ["start"] = T(() => Round(st.StageStart)),
            ["event"] = T(() => st.EventType.ToString()),
        }).ToList();
    }

    private object MeleeInfo(Melee mel) => new Dictionary<string, object>
    {
        ["hasHitProcessors"] = T(() => mel.HasHitProcessors),
        ["progress"] = T(() => Round(mel.RawMeleeAnimationProgress)),
        ["patterns"] = T(() => mel.Patterns?.Select(Pat).ToList()),
    };

    private object Pat(ExileCore2.PoEMemory.FilesInMemory.Animations.AnimationMeleeDamagePattern p)
    {
        if (p == null) return null;
        return new Dictionary<string, object>
        {
            ["shape"] = T(() => p.Shape.ToString()),
            ["width"] = T(() => Round(p.Width)),
            ["length"] = T(() => Round(p.Length)),
            ["angle"] = T(() => Round(p.Angle)),
            ["xScale"] = T(() => Round(p.XAxisScale)),
            ["direction"] = T(() => p.Direction.ToString()),
            ["offset"] = T(() => V(p.Offset)),
            ["localOffset"] = T(() => V(p.LocalOffset)),
            ["rotation"] = T(() => Round(p.Rotation)),
            ["moveWithInitiator"] = T(() => p.MoveWithInitiator),
            ["updateTargetDirection"] = T(() => p.UpdateTargetDirection),
            ["keyFrames"] = T(() => p.KeyFrames?.Select(k => new[] { Round(k.Item1), Round(k.Item2) }).ToList()),
        };
    }

    private object RenderInfo(Entity e)
    {
        var r = e.GetComponent<Render>();
        if (r == null) return null;
        return new Dictionary<string, object>
        {
            ["height"] = T(() => Round(r.Height)),
            ["bounds"] = T(() => V(r.Bounds)),
            ["terrainHeight"] = T(() => Round(r.TerrainHeight)),
            ["pos"] = T(() => V(r.Pos)),
        };
    }

    private object PositionedInfo(Entity e)
    {
        var p = e.GetComponent<Positioned>();
        if (p == null) return null;
        return new Dictionary<string, object>
        {
            ["reaction"] = T(() => (int)p.Reaction),
            ["size"] = T(() => p.Size),
            ["scale"] = T(() => Round(p.Scale)),
            ["rotationDeg"] = T(() => Round(p.RotationDeg)),
            ["travelStart"] = T(() => V(p.TravelStart)),
            ["travelTarget"] = T(() => V(p.TravelTarget)),
            ["travelProgress"] = T(() => Round(p.TravelProgress)),
        };
    }

    private object LifeInfo(Entity e)
    {
        var l = e.GetComponent<Life>();
        if (l == null) return null;
        return new Dictionary<string, object>
        {
            ["hp"] = T(() => $"{l.Health.Current}/{l.Health.Unreserved}"),
            ["es"] = T(() => $"{l.EnergyShield.Current}/{l.EnergyShield.Unreserved}"),
            ["invulnerable"] = T(() => l.Invulnerable),
        };
    }

    private object BuffsInfo(Entity e)
    {
        var b = e.GetComponent<Buffs>();
        return b?.BuffsList?.Where(x => x != null).Take(40).Select(x => new Dictionary<string, object>
        {
            ["name"] = T(() => x.Name),
            ["charges"] = T(() => x.BuffCharges),
            ["stacks"] = T(() => x.BuffStacks),
            ["timer"] = T(() => Round(x.Timer)),
            ["maxTime"] = T(() => Round(x.MaxTime)),
            ["source"] = T(() => x.SourceEntity?.Path),
            ["sourceId"] = T(() => x.SourceEntityId),
            ["sourceSkill"] = T(() => x.SourceSkill?.InternalName ?? x.SourceSkill?.Name),
        }).ToList();
    }

    private object Deployed(Entity e)
    {
        if (!e.TryGetComponent<Actor>(out var a)) return null;
        return a.DeployedObjects?.Where(d => d != null).Take(40).Select(d => new Dictionary<string, object>
        {
            ["objectId"] = T(() => d.ObjectId),
            ["skillKey"] = T(() => d.SkillKey),
            ["path"] = T(() => d.Entity?.Path),
        }).ToList();
    }

    private object Variety(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_varieties == null)
        {
            _varieties = new Dictionary<string, object>();
            foreach (var v in Gc.Files.MonsterVarieties?.EntriesList ?? new List<MonsterVariety>())
            {
                if (v == null) continue;
                string id;
                try { id = v.VarietyId; }
                catch { continue; }
                if (string.IsNullOrEmpty(id) || _varieties.ContainsKey(id)) continue;
                _varieties[id] = new Dictionary<string, object>
                {
                    ["name"] = T(() => v.MonsterName),
                    ["minAttackDistance"] = T(() => v.MinimumAttackDistance),
                    ["maxAttackDistance"] = T(() => v.MaximumAttackDistance),
                    ["objectSize"] = T(() => v.ObjectSize),
                    ["attackSpeed"] = T(() => v.AttackSpeed),
                    ["modelSize"] = T(() => v.ModelSizeMultiplier),
                };
            }
        }
        int at = path.IndexOf('@');
        string key = at > 0 ? path[..at] : path;
        return _varieties.TryGetValue(key, out var found) ? found : "not found";
    }

    private static Dictionary<string, object> StatsMatching(Dictionary<GameStat, int> stats, params string[] parts)
    {
        if (stats == null) return null;
        var result = new Dictionary<string, object>();
        foreach (var kv in stats)
        {
            if (kv.Value == 0) continue;
            string name = kv.Key.ToString();
            if (parts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase)))
                result[name] = kv.Value;
            if (result.Count >= 60) break;
        }
        return result;
    }

    // ---------------------------------------------------------------- helpers

    private static object T(Func<object> f)
    {
        try { return f(); }
        catch (Exception ex) { return "ERR " + ex.GetType().Name; }
    }

    private static int SafeInt(Func<int> f) { try { return f(); } catch { return -1; } }
    private static bool SafeBool(Func<bool> f) { try { return f(); } catch { return false; } }
    private static float SafeFloat(Func<float> f) { try { return f(); } catch { return float.MaxValue; } }
    private static float Round(float v) => MathF.Round(v, 2);
    private static float[] V(Vector2 v) => new[] { Round(v.X), Round(v.Y) };
    private static float[] V(Vector3 v) => new[] { Round(v.X), Round(v.Y), Round(v.Z) };
}
