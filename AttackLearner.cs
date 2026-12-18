using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using Newtonsoft.Json;

namespace EffectZones;

// Learns, while you play, which monster attacks and ground effects actually hurt the player,
// how far they reach and how long after they start the damage lands. No dodging here: this
// only watches, learns, saves and draws.
//
//   1. Watch    - a nearby hostile monster starts a skill, or a ground effect appears: an
//                 observation is opened (what, where it aims, where the player is, when).
//                 Effects matching Ignore Effect Patterns (your own skills, decoration) are skipped.
//   2. Hits     - player life + energy shield are summed every tick. A drop of at least
//                 Hit Min Percent of the pool within HIT_SUM_MS counts as one hit.
//      DoT      - small drops (each below Hit Min Percent) adding up to Dot Min Percent within
//                 DOT_WINDOW_MS are blamed on the ground effects the player is standing in.
//   3. Blame    - the game does not say who hit you. Each hit is shared out between the open
//                 observations whose distance fits, closer ones getting more. The leading
//                 suspect keeps the hit's distance and timing if it has LEAD_BLAME of it.
//   4. Misses   - an observation that closes without a hit records how close the player was
//                 when the hit would have landed: for monster attacks at the end of the attack
//                 (or at the learned hit time), for effects the closest the player got.
//   5. Keep     - stats per "monster | skill" (or "effect | path") go to LearnedAttacks.json
//                 in the plugin folder, so they carry over between sessions.
public class AttackLearner
{
    // ---- tuning ----
    private const long HIT_SUM_MS = 250;            // drops inside this window add up to one hit
    private const long DOT_WINDOW_MS = 1000;        // small drops inside this window add up to DoT
    private const float BLAME_MAX_DIST = 40f;       // grid units: farther observations are not blamed
    private const float BLAME_FALLOFF = 10f;        // weight = 1 / (1 + dist / falloff)
    private const float LEAD_BLAME = 0.35f;         // share the leading suspect needs to keep the hit's details
    private const float DOT_FALLBACK_RADIUS = 6f;   // grid units, for effects whose size is unreadable
    private const float DOT_MAX_RADIUS = 15f;       // grid units: no ground effect counts as "inside" from farther
    private const long MIN_HIT_DELAY_MS = 50;       // a hit this soon after an attack starts belongs to an earlier one
    private const float LASTING_MS = 300f;          // an attack that hurts at least this long is shown until it ends
    private const float MELEE_MAX_DIST = 45f;       // grid units
    private const float UNKNOWN_SPREAD_MS = 200f;
    private const long SPEED_EVERY_MS = 60;         // effects are measured this often for their speed
    private const int CROWD = 4;                    // this many monsters attacking at once, near or ranged: a hit proves nothing
    private const int CROWD_EFFECTS = 8;            // the same for effects in the air (one monster can make several)
    private const int BIG_HIT_CHANCES = 10;         // after this many close sightings a single big hit ...
    private const float BIG_HIT_MIN_RATE = 0.15f;   // ... only counts if at least this share of them hit
    private const int MAX_SAMPLES = 20;             // per list, oldest dropped first (keeps the file small)
    private const int MAX_OPEN = 300;               // open observations at once
    private const int MAX_LIVE_EFFECTS = 2000;
    private const long LIVE_EFFECT_MAX_MS = 60000;
    private const long SAVE_EVERY_MS = 30000;
    private const long SUMMARY_EVERY_MS = 1000;
    private const int CURRENT_REV = 6;              // 2: misses re-measured; 3: keyed by animation; 4: lanes; 5: landing points; 6: far melee
    private const float MAX_TRAVEL_DIST = 150f;     // grid units: a landing point farther than this is not believed
    private const float LANE_MAX_LENGTH = 120f;     // grid units a projectile lane is followed for
    private const float MIN_DIR_LENGTH = 2f;        // grid units: shorter than this has no usable direction

    private readonly EffectZones _plugin;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Dictionary<string, AttackStats> _stats = new();
    private readonly List<Observation> _open = new();
    private readonly Dictionary<uint, MonsterState> _monsters = new();
    private readonly HashSet<uint> _seenEffects = new();
    private readonly Dictionary<uint, LiveEffect> _liveEffects = new();

    // Test (no filtering yet): for every ground effect path, how often it showed up as hostile,
    // friendly, or without the position data the hostile flag comes from. Includes effects that
    // Ignore Effect Patterns skips, so your own skills can be compared with monster ones.
    // Saved to EffectTeams.json next to LearnedAttacks.json.
    private const int MAX_TEAM_ENTRIES = 5000;
    private Dictionary<string, TeamCount> _teams = new();
    private bool _teamsDirty;
    private bool _dirty;
    private long _lastSaveMs;

    // Saving: the table is copied on the HUD thread (cheap), then written on a background thread,
    // so a save never holds up a frame. Only one write runs at a time.
    private Task _saveTask = Task.CompletedTask;
    private readonly object _fileLock = new();

    // Summary overlay lines, rebuilt once per second instead of every frame.
    private List<string> _summaryLines = new();
    private long _summaryBuiltMs = -SUMMARY_EVERY_MS;

    // Ignore Effect Patterns, compiled once per change of the setting.
    private string _ignoreText;
    private Regex _ignoreRegex;
    private string _watchText;
    private Regex _watchRegex;
    private bool? _lastIgnoreFriendly;
    private string _bossExcludeText, _bossUtilityText;
    private Regex _bossExcludeRegex, _bossUtilityRegex;
    private HashSet<string> _areaBosses = new();
    private uint _areaBossesHash;
    private const long BOSS_NEAR_MS = 1000;     // a boss counts as near this long after it was last seen
    private long _bossSeenMs = -BOSS_NEAR_MS;

    // player pool tracking
    private double _lastPool = -1;
    private double _pendingDrop;
    private long _pendingSinceMs = -1;
    private readonly Queue<(long ms, double drop)> _smallDrops = new();
    private long _lastDotBlameMs = -DOT_WINDOW_MS;
    private int _unblamedHits;
    private int _unblamedDot;

    // ---- Danger zones shared with other plugins (CombatAgent) through the PluginBridge ----
    //
    // Rebuilt every tick from what is learned as dangerous and happening right now; read by
    // "EffectZones.GetDangerZones" as a list of float arrays (grid units), layout ZONE_*:
    //   [0] kind: 0 circle (timed), 1 lane (timed), 2 ground (on the ground now)
    //   [1],[2] centre (circle/ground) or lane start, grid
    //   [3] radius (circle/ground) or half width (lane)
    //   [4],[5] lane direction (unit), [6] lane length
    //   [7] ms until the hit lands (timed zones; -1 for ground)
    //   [8] hit rate when close (0-1), [9] 1 = big hit seen, [11] 1 = damage over time
    //   [12] % of life + energy shield one hit usually takes, 0 = not known
    //   [13] 1 = strike or projectile with known timing: a dodge roll passes through it
    //   [14] radius of the safe middle of a ring attack, 0 = none
    //   [15] 1 = already landed and still hurting (beams, breath, flurries)
    //   [16] how far the hit time usually is off, ms
    //   [17] how fast the radius grows (minus: shrinks), [18],[19] speed of the centre: grid units per second
    //   [10] 1 = from a boss: anything it does, and effects that appear while one is near
    // The list is replaced, never changed in place, so reading it from another plugin is safe.
    public const int ZONE_FIELDS = 20;
    private const int MAX_ZONES = 64;
    private volatile List<float[]> _zones = new();
    public List<float[]> Zones => _zones;

    private GameController Gc => _plugin.GameController;
    private EffectZonesSettings.LearningSettings S => _plugin.Settings.Learning;
    private long Now => _clock.ElapsedMilliseconds;

    public int UnblamedHits => _unblamedHits;
    public int LearnedCount => _stats.Count;

    public AttackLearner(EffectZones plugin)
    {
        _plugin = plugin;
    }

    private string FilePath => _plugin.LearnedAttacksFile;
    private string TeamsFilePath => Path.Combine(Path.GetDirectoryName(FilePath) ?? ".", "EffectTeams.json");

    // ---------------------------------------------------------------- data

    public class AttackStats
    {
        public string Kind;            // "monster" or "effect"
        public bool Boss;              // seen used by a unique monster: never deleted, details always kept
        public string Verdict = "learning";  // learning / danger / harmless / too_fast (see Classify)
        public int Rev;                // data format revision (CURRENT_REV)
        public int Seen;               // observations closed
        public float HitWeight;        // summed blame shares
        public int NearMisses;         // closed without a hit while the player was within Harmless Near Distance
        public int DotHits;            // times blamed for damage over time while standing in it
        public int Dodged;             // reserved for step 2: closed while a dodge was made
        public float GameRadius;       // the skill's own area radius from the game (grid units), 0 = none
        public float GameRadius2;      // its secondary area radius, 0 = none
        public int TravelSeen;         // effects: times a landing point (TravelTarget) was read
        public int BigHits;            // clean hits that took at least Big Hit Percent of the pool
        public float BiggestHitPct;    // largest clean hit so far, % of life + energy shield
        public List<float> HitDistAim = new();      // player to aim point (or effect centre) at hit
        public List<float> HitDistMonster = new();  // player to monster at hit (monster attacks only)
        public List<float> HitDelayMs = new();      // observation start to hit
        public List<float> HitProgress = new();     // monster animation progress at hit (0-1), monster only
        public List<float> MissDistAim = new();     // player distance when a miss "landed"
        public List<float> MissDistMonster = new();
        public List<float> HitDistLine = new();     // player to the attack's lane (monster through aim, or an effect's flight path) at hit
        public List<float> HitAlong = new();        // how far along the lane the player was at hit
        public List<float> MissDistLine = new();
        public List<float> HitSpans = new();        // from the first to the last hit of one attack, ms
        public List<float> HitSizes = new();        // size of each clean hit, % of life + energy shield
        public DateTime LastSeenUtc;

        [JsonIgnore] public float HitRate => Seen == 0 ? 0 : Math.Min(1f, HitWeight / Seen);

        // Of the times the player was close enough to be hit, how often it did hit.
        [JsonIgnore] public float NearHitRate => HitWeight + NearMisses <= 0 ? 0 : HitWeight / (HitWeight + NearMisses);

        [JsonIgnore] public int HitSamples => HitDelayMs.Count;

        // Aim = the damage lands around where the monster aims; otherwise around the monster.
        [JsonIgnore] public bool AnchorAtMonster =>
            Kind == "monster" && HitDistMonster.Count >= 3 && HitDistAim.Count >= 3 &&
            Median(HitDistMonster) < Median(HitDistAim);

        // Lane = hits stay close to a line (projectiles, charges, beams) but far from any one
        // point: the attack is drawn and judged as a lane instead of a circle.
        [JsonIgnore] public bool IsLane
        {
            get
            {
                if (HitDistLine.Count < 3) return false;
                var point = AnchorAtMonster ? HitDistMonster : HitDistAim;
                if (point.Count < 3) return false;
                return Median(HitDistLine) + 1f < 0.6f * Median(point);
            }
        }

        // Circle: radius around the anchor. Lane: half the lane's width.
        [JsonIgnore] public float Radius
        {
            get
            {
                var hits = IsLane ? HitDistLine : AnchorAtMonster ? HitDistMonster : HitDistAim;
                return hits.Count == 0 ? 0 : Percentile(hits, 0.8f) + 2f;
            }
        }

        // Lane: how far it reaches from where it starts.
        [JsonIgnore] public float LaneLength => HitAlong.Count == 0 ? 0 : Percentile(HitAlong, 0.9f) + 5f;

        [JsonIgnore] public float DelayMs => HitDelayMs.Count == 0 ? 0 : Median(HitDelayMs);

        // A copy whose lists the background save can read while the HUD thread keeps learning.
        public AttackStats Snapshot() => new AttackStats
        {
            Kind = Kind, Boss = Boss, Verdict = Verdict, Rev = Rev,
            GameRadius = GameRadius, GameRadius2 = GameRadius2, TravelSeen = TravelSeen,
            BigHits = BigHits, BiggestHitPct = BiggestHitPct,
            Seen = Seen, HitWeight = HitWeight, NearMisses = NearMisses, DotHits = DotHits, Dodged = Dodged,
            HitDistAim = new List<float>(HitDistAim),
            HitDistMonster = new List<float>(HitDistMonster),
            HitDelayMs = new List<float>(HitDelayMs),
            HitProgress = new List<float>(HitProgress),
            MissDistAim = new List<float>(MissDistAim),
            MissDistMonster = new List<float>(MissDistMonster),
            HitDistLine = new List<float>(HitDistLine),
            HitAlong = new List<float>(HitAlong),
            MissDistLine = new List<float>(MissDistLine),
            HitSizes = new List<float>(HitSizes),
            HitSpans = new List<float>(HitSpans),
            LastSeenUtc = LastSeenUtc,
        };

        public void ClearSamples(bool keepDelays)
        {
            HitDistAim.Clear(); HitDistMonster.Clear(); HitProgress.Clear();
            MissDistAim.Clear(); MissDistMonster.Clear();
            HitDistLine.Clear(); HitAlong.Clear(); MissDistLine.Clear(); HitSizes.Clear(); HitSpans.Clear();
            if (!keepDelays) HitDelayMs.Clear();
        }
    }

    // Half the range in which most hits of an attack landed. Unknown until there are enough of them.
    private static float DelaySpread(AttackStats st) =>
        st.HitDelayMs.Count < 3 ? UNKNOWN_SPREAD_MS : (Percentile(st.HitDelayMs, 0.85f) - Percentile(st.HitDelayMs, 0.15f)) / 2f;

    private static void TrackSpeed(LiveEffect fx, long now)
    {
        if (now - fx.LastPosMs < SPEED_EVERY_MS) return;
        Vector2 pos;
        try { pos = fx.Entity.GridPos; }
        catch { return; }
        if (fx.LastPosMs > 0)
        {
            var v = (pos - fx.LastPos) / ((now - fx.LastPosMs) / 1000f);
            fx.Velocity = v.Length() < 3f ? Vector2.Zero : v;
        }
        float radius = EffectZones.EffectRadiusGrid(fx.Entity) ?? 0f;
        if (radius > 0f && fx.LastRadius > 0f)
        {
            float g = (radius - fx.LastRadius) / ((now - fx.LastPosMs) / 1000f);
            fx.Growth = Math.Abs(g) is > 4f and < 200f ? g : 0f;
        }
        fx.LastRadius = radius;
        fx.LastPos = pos;
        fx.LastPosMs = now;
    }

    // What one hit usually takes (median), or the biggest one seen for attacks learned before sizes were kept.
    private static float TypicalHit(AttackStats st)
    {
        return st.HitSizes.Count == 0 ? st.BiggestHitPct : Median(st.HitSizes);
    }

    private class Observation
    {
        public string Key;
        public string Label;
        public string SkillName;      // monster attacks: skill#animation, to see when the attack ends
        public string RawName;        // monster attacks: the skill's own name (tells slams from strikes)
        public bool IsEffect;
        public bool IsBoss;
        public uint EntityId;
        public long StartMs;
        public long EndMs;
        public Vector2 Aim;           // grid
        public Vector2 MonsterAtStart;
        public Entity Source;         // monster or effect entity (may go stale)
        public float WorldZ;
        public Vector2 Origin;        // lane start: the monster at the start, or where an effect was first seen
        public Vector2 Dir;           // lane direction (unit), zero when unknown
        public float GameRadius;      // monster attacks: the skill's area radius from the game, 0 = none
        public bool Travels;          // effects: a landing point was read, Aim follows it
        public float MinDistAim = float.MaxValue;      // effects: closest the player got
        public float MinDistLine = float.MaxValue;     // effects: closest the player got to its flight path
        public float ImpactDistLine = float.MaxValue;  // monster attacks: distance to the lane when the hit lands
        public float ImpactDistAim = float.MaxValue;   // monster attacks: distance when the hit lands
        public float ImpactDistMonster = float.MaxValue;
        public bool ImpactFrozen;
        public float Blame;
        public bool FirstHitTaken;
        public long FirstHitMs, LastHitMs;
        public bool Dodged;           // a dodge was made while it was open (CombatAgent told us)
        public bool FromBoss;         // anything a boss does, see IsBossMonster
        public bool BossAttack;       // a real attack (not movement/stance) of a boss
        public float EstDelayMs;      // boss attacks: hit time estimated from the animation length
    }

    private class MonsterState
    {
        public bool Using;
        public string SkillKey;
        public float Progress;
        public long LastSeenMs;
    }

    public class TeamCount
    {
        public int Hostile;
        public int Friendly;
        public int NoPosition;   // no Positioned component: the flag cannot be read
        public int Error;        // reading the flag failed
        public bool Ignored;     // not learned by the path filters (Watch / Ignore Effect Patterns) when last seen
    }

    private class LiveEffect
    {
        public Entity Entity;
        public string Key;
        public string Label;
        public long FirstMs;
        public float RadiusGrid;      // <= 0: unknown
        public bool IsGround;         // has the game's GroundEffect component (pools, burning ground)
        public float WorldZ;
        public Vector2 FirstPos;      // where it was first seen, for the direction of moving effects
        public Vector2 LastPos;       // for its speed
        public long LastPosMs;
        public Vector2 Velocity;      // grid units per second
        public float LastRadius, Growth;    // size, and how fast it grows or shrinks
        public bool FromBoss;         // a boss was near while it was there (the game does not say who made it)
    }

    // ---------------------------------------------------------------- load / save

    public void Load()
    {
        try
        {
            if (File.Exists(TeamsFilePath))
                _teams = JsonConvert.DeserializeObject<Dictionary<string, TeamCount>>(File.ReadAllText(TeamsFilePath)) ?? new();
        }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] could not read {TeamsFilePath}: {ex.Message}");
        }

        try
        {
            if (!File.Exists(FilePath)) return;
            var loaded = JsonConvert.DeserializeObject<Dictionary<string, AttackStats>>(File.ReadAllText(FilePath));
            if (loaded == null) return;

            foreach (var st in loaded.Values)
            {
                st.HitDistAim ??= new(); st.HitDistMonster ??= new(); st.HitDelayMs ??= new();
                st.HitProgress ??= new(); st.MissDistAim ??= new(); st.MissDistMonster ??= new();
                st.HitDistLine ??= new(); st.HitAlong ??= new(); st.MissDistLine ??= new(); st.HitSizes ??= new(); st.HitSpans ??= new();
                foreach (var l in new[] { st.HitDistAim, st.HitDistMonster, st.HitDelayMs, st.HitProgress, st.MissDistAim, st.MissDistMonster,
                                          st.HitDistLine, st.HitAlong, st.MissDistLine, st.HitSizes, st.HitSpans })
                    if (l.Count > MAX_SAMPLES) l.RemoveRange(0, l.Count - MAX_SAMPLES);
                if (string.IsNullOrEmpty(st.Verdict)) st.Verdict = "learning";

                // Saved before misses were measured at impact time and before the harmless rule
                // used close sightings: those counts were wrong, so start them over.
                if (st.Rev < 2)
                {
                    st.NearMisses = 0;
                    st.MissDistAim.Clear();
                    st.MissDistMonster.Clear();
                    if (st.Verdict == "harmless") st.Verdict = "learning";
                }
            }

            // Before rev 3 a monster attack was keyed by skill name alone, which lumps different
            // attacks behind generic boss names (empty_action_attack, geometry_attack) together.
            // Those entries cannot be split afterwards, so they are dropped and relearned.
            var oldMonsterKeys = loaded.Where(kv => kv.Value.Rev < 3 && kv.Key.StartsWith("monster|") && !kv.Key.Contains('#'))
                .Select(kv => kv.Key).ToList();
            foreach (var k in oldMonsterKeys) loaded.Remove(k);
            if (oldMonsterKeys.Count > 0)
                DebugWindow.LogMsg($"[EffectZones] dropped {oldMonsterKeys.Count} monster attacks learned without animation id; they will be relearned");
            // Rev 4: ground judged harmless before damage over time could be seen at your level
            // (DoT Min Percent was 2%) is checked again.
            foreach (var kv in loaded)
            {
                var st = kv.Value;
                if (st.Rev < 4 && st.Verdict == "harmless" && kv.Key.StartsWith("effect|") &&
                    (kv.Key.Contains("burning", StringComparison.OrdinalIgnoreCase) ||
                     kv.Key.Contains("grd", StringComparison.OrdinalIgnoreCase) ||
                     kv.Key.Contains("ground", StringComparison.OrdinalIgnoreCase)))
                {
                    st.Verdict = "learning";
                    st.NearMisses = 0;
                }
            }
            // Rev 5: an effect that flies (mortar shell, projectile) is now measured against where it
            // lands instead of where it was first seen, so its old distances no longer fit.
            foreach (var kv in loaded)
            {
                if (kv.Value.Rev >= 5 || !kv.Key.StartsWith("effect|")) continue;
                kv.Value.HitDistAim.Clear();
                kv.Value.MissDistAim.Clear();
            }
            // Rev 6: this melee hit was blamed on it from 70 grid units away (see IsPlainMelee). Learned again.
            const string FAR_MELEE = "monster|Metadata/Monsters/Parasites/FishParasite|melee#0";
            if (loaded.TryGetValue(FAR_MELEE, out var far) && far.Rev < 6 && far.HitDistMonster.Count > 0 &&
                far.HitDistMonster.Min() > MELEE_MAX_DIST)
                loaded.Remove(FAR_MELEE);
            foreach (var st in loaded.Values) st.Rev = CURRENT_REV;
            _stats = loaded;
            _dirty = true;
        }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] could not read {FilePath}: {ex.Message}");
        }
    }

    // wait = true (closing the HUD): write now and block until done, so nothing is lost.
    public void Save(bool wait = false)
    {
        if (!_dirty && !_teamsDirty && !wait) return;
        if (!wait && !_saveTask.IsCompleted) return;   // previous write still running: try next time

        int maxEntries = S.MaxEntries.Value;
        if (_stats.Count > maxEntries)
        {
            // Never deleted: boss attacks and learned dangerous attacks. Deleted first: harmless,
            // then too fast to dodge, then still-learning; oldest and least-seen first in each.
            foreach (var k in _stats.Where(kv => !kv.Value.Boss && kv.Value.Verdict != "danger")
                         .OrderBy(kv => EvictOrder(kv.Value.Verdict))
                         .ThenBy(kv => kv.Value.LastSeenUtc).ThenBy(kv => kv.Value.Seen)
                         .Take(_stats.Count - maxEntries).Select(kv => kv.Key).ToList())
                _stats.Remove(k);
        }

        var snapshot = new Dictionary<string, AttackStats>(_stats.Count);
        foreach (var kv in _stats) snapshot[kv.Key] = kv.Value.Snapshot();
        var path = FilePath;
        _dirty = false;
        _lastSaveMs = Now;

        Dictionary<string, TeamCount> teams = null;
        var teamsPath = TeamsFilePath;
        if (_teamsDirty)
        {
            teams = _teams.ToDictionary(kv => kv.Key, kv => new TeamCount
            {
                Hostile = kv.Value.Hostile, Friendly = kv.Value.Friendly,
                NoPosition = kv.Value.NoPosition, Error = kv.Value.Error, Ignored = kv.Value.Ignored,
            });
            _teamsDirty = false;
        }

        if (wait)
        {
            try { _saveTask.Wait(2000); } catch { }
            WriteFile(path, snapshot);
            if (teams != null) WriteJson(teamsPath, teams);
            return;
        }
        _saveTask = Task.Run(() =>
        {
            WriteFile(path, snapshot);
            if (teams != null) WriteJson(teamsPath, teams);
        });
    }

    private void WriteJson(string path, object data)
    {
        lock (_fileLock)
        {
            try
            {
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(data, Formatting.Indented));
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[EffectZones] could not save {path}: {ex.Message}");
                _teamsDirty = true;
            }
        }
    }

    private static int EvictOrder(string verdict) => verdict switch
    {
        "harmless" => 0,
        "too_fast" => 1,
        _ => 2,
    };

    private void WriteFile(string path, Dictionary<string, AttackStats> snapshot)
    {
        lock (_fileLock)
        {
            try
            {
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(snapshot, Formatting.None));
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
            catch (Exception ex)
            {
                DebugWindow.LogError($"[EffectZones] could not save {path}: {ex.Message}");
                _dirty = true;
            }
        }
    }

    public void Reset()
    {
        _stats.Clear();
        _open.Clear();
        _liveEffects.Clear();
        _dirty = true;
        _unblamedHits = 0;
        _unblamedDot = 0;
        _teams.Clear();
        _teamsDirty = true;
        Save();
    }

    public void AreaChange()
    {
        // Close everything as "not seen to the end": an area change is not a miss.
        _open.Clear();
        _monsters.Clear();
        _seenEffects.Clear();
        _liveEffects.Clear();
        _smallDrops.Clear();
        _lastPool = -1;
        _pendingDrop = 0;
        _pendingSinceMs = -1;
        Save();
    }

    // ---------------------------------------------------------------- which effects are learned
    //
    // An effect path is learned only if it matches Watch Effect Patterns (monster sources: player
    // skills of any class never live in those folders) and does not match Ignore Effect Patterns.
    // With Ignore Friendly Effects on, effects the game marks as friendly are skipped too. The
    // hostile flag on effects is "hostile" by default (your own skills read as hostile), so only
    // "friendly" is trusted, never "hostile".

    private void RefreshFilters()
    {
        string ign = S.IgnoreEffectPatterns.Value ?? "";
        string watch = S.WatchEffectPatterns.Value ?? "";
        bool friendly = S.IgnoreFriendlyEffects.Value;
        if (ign == _ignoreText && watch == _watchText && friendly == _lastIgnoreFriendly) return;

        _ignoreText = ign;
        _watchText = watch;
        _lastIgnoreFriendly = friendly;
        _ignoreRegex = Compile(ign, "Ignore Effect Patterns");
        _watchRegex = Compile(watch, "Watch Effect Patterns");
        PurgeFiltered();
    }

    private static Regex Compile(string text, string settingName)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return new Regex(text, RegexOptions.IgnoreCase | RegexOptions.Compiled); }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] {settingName} is not a valid pattern: {ex.Message}");
            return null;
        }
    }

    private bool IsLearnablePath(string path) =>
        (_watchRegex == null || _watchRegex.IsMatch(path)) &&
        (_ignoreRegex == null || !_ignoreRegex.IsMatch(path));

    // Seen only as friendly so far (e.g. your own burning ground).
    private bool IsFriendlyOnly(string path) =>
        S.IgnoreFriendlyEffects.Value && _teams.TryGetValue(path, out var tc) && tc.Friendly > 0 && tc.Hostile == 0;

    // Entries learned before a filter was set (your own skills, footsteps, critters) are dropped.
    private void PurgeFiltered()
    {
        var drop = _stats.Keys.Where(k => k.StartsWith("effect|"))
            .Where(k => { var path = k.Substring(7); return !IsLearnablePath(path) || IsFriendlyOnly(path); })
            .ToHashSet();
        if (drop.Count == 0) return;
        foreach (var k in drop) _stats.Remove(k);
        _open.RemoveAll(o => o.IsEffect && drop.Contains(o.Key));
        foreach (var id in _liveEffects.Where(kv => drop.Contains(kv.Value.Key)).Select(kv => kv.Key).ToList())
            _liveEffects.Remove(id);
        _dirty = true;
        DebugWindow.LogMsg($"[EffectZones] removed {drop.Count} learned effects that the effect filters now skip");
    }

    // ---------------------------------------------------------------- tick

    public void Tick()
    {
        if (!S.EnableLearning.Value) return;
        RefreshFilters();   // keeps the compiled patterns in step with the settings
        RefreshBossPatterns();
        var player = Gc?.Player;
        if (player == null || !player.IsAlive)
        {
            _lastPool = -1;
            _smallDrops.Clear();
            return;
        }

        long now = Now;
        var playerGrid = player.GridPos;

        WatchMonsters(playerGrid, now);
        UpdateOpen(playerGrid, now);
        PruneLiveEffects(now);
        WatchPlayerPool(player, playerGrid, now);
        CloseExpired(now);

        try { BuildZones(playerGrid, now); }
        catch { _zones = new List<float[]>(); }

        if ((_dirty || _teamsDirty) && now - _lastSaveMs > SAVE_EVERY_MS) Save();
    }

    // Called from Render for every ground effect EffectZones looks at (already in range).
    public void SeeEffect(Entity entity, string basePath)
    {
        if (!S.EnableLearning.Value || !S.LearnGroundEffects.Value) return;
        if (entity == null || string.IsNullOrEmpty(basePath)) return;
        if (!_seenEffects.Add(entity.Id)) return;
        RefreshFilters();
        bool learnable = IsLearnablePath(basePath);
        bool friendly = CountTeam(entity, basePath, !learnable);
        if (!learnable) return;
        if (friendly && S.IgnoreFriendlyEffects.Value) return;
        if (entity.DistancePlayer > S.WatchRange.Value) return;

        long now = Now;
        string key = "effect|" + basePath;
        string label = basePath.Split('/').Last();

        if (_liveEffects.Count < MAX_LIVE_EFFECTS)
        {
            _liveEffects[entity.Id] = new LiveEffect
            {
                Entity = entity,
                Key = key,
                Label = label,
                FirstMs = now,
                RadiusGrid = EffectZones.EffectRadiusGrid(entity) ?? 0f,
                IsGround = IsGroundEffect(entity),
                WorldZ = entity.Pos.Z,
                FirstPos = entity.GridPos,
            };
        }

        // Keep room for monster attacks: effects may only fill part of the open list.
        if (_open.Count >= MAX_OPEN - 100) return;
        _open.Add(new Observation
        {
            Key = key,
            Label = label,
            IsEffect = true,
            IsBoss = now - _bossSeenMs < BOSS_NEAR_MS,
            EntityId = entity.Id,
            StartMs = now,
            EndMs = now + S.EffectWindowMs.Value,
            Aim = entity.GridPos,
            MonsterAtStart = entity.GridPos,
            Origin = entity.GridPos,
            Source = entity,
            WorldZ = entity.Pos.Z,
        });
    }

    // Counts the effect's side in EffectTeams.json and returns true if the game marks it friendly.
    private bool CountTeam(Entity entity, string basePath, bool ignored)
    {
        int side;   // 0 hostile, 1 friendly, 2 no position, 3 error
        try
        {
            if (!entity.HasComponent<Positioned>()) side = 2;
            else side = entity.IsHostile ? 0 : 1;
        }
        catch
        {
            side = 3;
        }

        if (!_teams.TryGetValue(basePath, out var tc))
        {
            if (_teams.Count >= MAX_TEAM_ENTRIES) return side == 1;
            tc = new TeamCount();
            _teams[basePath] = tc;
        }
        tc.Ignored = ignored;
        switch (side)
        {
            case 0: tc.Hostile++; break;
            case 1: tc.Friendly++; break;
            case 2: tc.NoPosition++; break;
            default: tc.Error++; break;
        }
        _teamsDirty = true;
        return side == 1;
    }

    // ---- Boss attacks (Learning > Treat Boss Attacks As Dangerous) ----
    //
    // A boss is a unique monster or one of the current area's listed bosses, unless its path
    // matches Boss Exclude Patterns (rogue exiles by default). Its real attacks - every skill
    // except movement, stance and idle ones (Boss Utility Skills) - count as dangerous from the
    // first time. Until enough is learned, the area is a Boss Default Radius circle around where
    // it aims and the hit time is Boss Timing x the attack's animation length.

    private void RefreshBossPatterns()
    {
        string ex = S.BossExcludePatterns.Value ?? "";
        if (ex != _bossExcludeText) { _bossExcludeText = ex; _bossExcludeRegex = Compile(ex, "Boss Exclude Patterns"); }
        string ut = S.BossUtilitySkills.Value ?? "";
        if (ut != _bossUtilityText) { _bossUtilityText = ut; _bossUtilityRegex = Compile(ut, "Boss Utility Skills"); }
    }

    private bool IsBossMonster(Entity m, string monsterPath)
    {
        if (_bossExcludeRegex != null && _bossExcludeRegex.IsMatch(monsterPath)) return false;
        try { if (m.Rarity == MonsterRarity.Unique) return true; }
        catch { }
        return AreaBosses().Contains(monsterPath);
    }

    private bool IsBossUtilitySkill(string skillName) =>
        _bossUtilityRegex != null && !string.IsNullOrEmpty(skillName) && _bossUtilityRegex.IsMatch(skillName);

    // The current area's bosses (monster type ids), read once per area.
    private HashSet<string> AreaBosses()
    {
        try
        {
            var data = Gc.IngameState.Data;
            uint hash = data.CurrentAreaHash;
            if (hash == _areaBossesHash) return _areaBosses;
            _areaBossesHash = hash;
            var set = new HashSet<string>();
            foreach (var v in data.CurrentArea?.Bosses ?? new List<MonsterVariety>())
            {
                string id = v?.VarietyId;
                if (!string.IsNullOrEmpty(id)) set.Add(StripInstance(id));
            }
            _areaBosses = set;
        }
        catch { }
        return _areaBosses;
    }

    private float EstimateDelay(AnimationController ac)
    {
        float total = 0;
        try { total = (float)(ac?.AnimationCompletesIn.TotalMilliseconds ?? 0); }
        catch { }
        return total > 0 ? total * S.BossTimingFraction.Value : 600f;
    }

    // The area and hit time of a monster attack in progress, or false when it is not treated as
    // dangerous. Learned values where there are enough, otherwise (boss attacks) the boss defaults.
    private bool MonsterZone(Observation o, AttackStats st, long now, out int kind, out Vector2 at,
                             out float radius, out Vector2 dir, out float length, out float msUntil)
    {
        kind = 0; at = o.Aim; radius = 0; dir = Vector2.Zero; length = 0; msUntil = 0;
        bool danger = st.Verdict == "danger";
        bool bossCaution = !danger && o.BossAttack && S.TreatBossAttacksAsDangerous.Value
                           && st.Verdict != "harmless" && st.Verdict != "too_fast";
        if (!danger && !bossCaution) return false;

        bool learnedTiming = st.HitDelayMs.Count >= 3 || (danger && st.HitDelayMs.Count > 0);
        float delay = learnedTiming ? st.DelayMs : o.EstDelayMs;
        msUntil = delay - (now - o.StartMs);

        bool learnedShape = st.HitDistAim.Count >= 3 || (danger && st.HitDistAim.Count > 0);
        if (learnedShape && st.IsLane && o.Dir != Vector2.Zero)
        {
            kind = 1;
            at = o.Origin;
            radius = st.Radius;
            dir = o.Dir;
            length = st.LaneLength > 0 ? st.LaneLength : 60f;
            return radius > 0;
        }
        radius = o.GameRadius > 0 ? o.GameRadius : learnedShape ? st.Radius : S.BossDefaultRadius.Value;
        if (radius <= 0 && o.BossAttack) radius = S.BossDefaultRadius.Value;
        at = learnedShape && st.AnchorAtMonster ? CurrentSourcePos(o) : o.Aim;
        return radius > 0;
    }

    // Ground in a boss fight that is not learned yet: dangerous until it turns out harmless, like the
    // boss's attacks (Treat Boss Attacks As Dangerous). Only real ground effects of the hostile side
    // with a size from the game; other effects are too often just decoration.
    private bool BossGround(LiveEffect fx, AttackStats st, out float[] zone)
    {
        zone = null;
        if (!fx.FromBoss || !fx.IsGround || !S.TreatBossAttacksAsDangerous.Value) return false;
        if (st != null && st.Verdict != "learning") return false;
        try
        {
            if (!fx.Entity.IsHostile) return false;
            float radius = EffectZones.EffectRadiusGrid(fx.Entity) ?? fx.RadiusGrid;
            if (radius <= 0) return false;
            zone = Zone(2, fx.Entity.GridPos, radius, Vector2.Zero, 0, -1f, st ?? new AttackStats(), true, growth: fx.Growth, speed: fx.Velocity);
            return true;
        }
        catch { return false; }
    }

    private void BuildZones(Vector2 playerGrid, long now)
    {
        var zones = new List<float[]>();
        bool bossNear = now - _bossSeenMs < BOSS_NEAR_MS;

        foreach (var o in _open)
        {
            if (o.IsEffect) continue;
            if (!_stats.TryGetValue(o.Key, out var st)) continue;
            if (!MonsterZone(o, st, now, out int kind, out var at, out float radius, out var dir, out float length, out float msUntil))
                continue;
            bool lasting = false;
            if (msUntil < -150f)    // already landed
            {
                // Beams, breath and flurries keep hurting for a while: usually this long.
                float span = st.HitSpans.Count >= 3 ? Median(st.HitSpans) : 0f;
                if (span < LASTING_MS || msUntil < -(span + 150f)) continue;
                lasting = true;
                msUntil = 0f;
            }
            bool through = !lasting && st.HitDelayMs.Count >= 3 && o.GameRadius <= 0 && DangerShapes.CanRollThrough(o.Key, o.RawName);
            float middle = kind == 0 && st.HitDistAim.Count >= 3
                ? DangerShapes.SafeMiddle(st.AnchorAtMonster ? st.HitDistMonster : st.HitDistAim,
                                          st.AnchorAtMonster ? st.MissDistMonster : st.MissDistAim) : 0f;
            zones.Add(Zone(kind, at, radius, dir, length, msUntil, st, o.FromBoss, through, middle, lasting));
        }

        foreach (var fx in _liveEffects.Values)
        {
            if (bossNear) fx.FromBoss = true;
            TrackSpeed(fx, now);
            _stats.TryGetValue(fx.Key, out var st);
            if (st?.Verdict != "danger")
            {
                if (BossGround(fx, st, out var ground)) zones.Add(ground);
                continue;
            }
            Vector2 pos;
            try { pos = fx.Entity.GridPos; }
            catch { continue; }

            if (TryLandingPoint(fx.Entity, out var landing))
            {
                float msUntil = st.HitDelayMs.Count > 0 ? st.DelayMs - (now - fx.FirstMs) : 0f;
                if (st.IsLane)
                {
                    var dir = DirOf(pos, landing);
                    if (dir != Vector2.Zero)
                    {
                        zones.Add(Zone(1, pos, st.Radius, dir, Vector2.Distance(pos, landing), msUntil, st, fx.FromBoss));
                        continue;
                    }
                }
                if (st.Radius > 0) zones.Add(Zone(0, landing, st.Radius, Vector2.Zero, 0, msUntil, st, fx.FromBoss));
                continue;
            }

            float gameRadius = EffectZones.EffectRadiusGrid(fx.Entity) ?? fx.RadiusGrid;
            float radiusGrid = gameRadius > 0 ? gameRadius : st.Radius;
            if (radiusGrid <= 0) continue;

            if (!fx.IsGround && st.DotHits < 3)
            {
                // In the air: timed by its real speed. Orbs that chase the player are covered as well.
                // Slow ones near a boss stay a moving danger spot (below), which is walked away from.
                bool slow = fx.FromBoss && fx.Velocity.Length() < DangerShapes.OUTWALK_SPEED;
                if (fx.Velocity != Vector2.Zero && !slow)
                {
                    if (DangerShapes.Arrives(pos, fx.Velocity, radiusGrid, playerGrid, out var flyDir, out float flyLength,
                                             out float flyMs, out bool projectile))
                        zones.Add(Zone(1, pos, radiusGrid, flyDir, flyLength, flyMs, st, fx.FromBoss, projectile, spread: 60f));
                    continue;
                }
                // Lying still with a fuse (beacons, bombs, volatile plants): leave before it goes off.
                if (fx.Velocity == Vector2.Zero && DangerShapes.HasFuse(st.HitDelayMs, out float fuse))
                {
                    float left = fuse - (now - fx.FirstMs);
                    if (left > -150f) zones.Add(Zone(0, pos, radiusGrid, Vector2.Zero, 0, left, st, fx.FromBoss));
                    continue;
                }
            }
            zones.Add(Zone(2, pos, radiusGrid, Vector2.Zero, 0, -1f, st, fx.FromBoss, growth: fx.Growth, speed: fx.Velocity));
        }

        if (zones.Count > MAX_ZONES)
            zones = zones.OrderBy(z => Vector2.Distance(playerGrid, new Vector2(z[1], z[2])) - z[3]).Take(MAX_ZONES).ToList();
        _zones = zones;
    }

    private static float[] Zone(int kind, Vector2 at, float radius, Vector2 dir, float length, float msUntil, AttackStats st,
                                bool boss, bool rollThrough = false, float safeMiddle = 0f, bool lasting = false,
                                float spread = -1f, float growth = 0f, Vector2 speed = default) => new[]
    {
        kind, at.X, at.Y, radius, dir.X, dir.Y, length, msUntil,
        st.NearHitRate, st.BigHits > 0 ? 1f : 0f, boss ? 1f : 0f, st.DotHits >= 3 ? 1f : 0f,
        TypicalHit(st), rollThrough ? 1f : 0f, safeMiddle, lasting ? 1f : 0f,
        spread >= 0f ? spread : DelaySpread(st), growth, speed.X, speed.Y,
    };

    // CombatAgent dodged at this spot: attacks open near it that do not hit afterwards are not
    // counted as misses ("dodged, unknown"), so dodging never teaches that an attack is harmless.
    public void NotifyDodge(Vector2 atGrid)
    {
        foreach (var o in _open)
        {
            if (Vector2.Distance(atGrid, o.Aim) <= BLAME_MAX_DIST * 1.5f ||
                Vector2.Distance(atGrid, CurrentSourcePos(o)) <= BLAME_MAX_DIST * 1.5f)
                o.Dodged = true;
        }
    }

    private static bool IsGroundEffect(Entity entity)
    {
        try { return entity.HasComponent<GroundEffect>(); }
        catch { return false; }
    }

    private void PruneLiveEffects(long now)
    {
        if (_liveEffects.Count == 0) return;
        List<uint> gone = null;
        foreach (var kv in _liveEffects)
        {
            bool alive;
            try { alive = kv.Value.Entity != null && kv.Value.Entity.IsValid; }
            catch { alive = false; }
            if (!alive || now - kv.Value.FirstMs > LIVE_EFFECT_MAX_MS)
                (gone ??= new List<uint>()).Add(kv.Key);
        }
        if (gone != null) foreach (var id in gone) _liveEffects.Remove(id);
    }

    private void WatchMonsters(Vector2 playerGrid, long now)
    {
        var list = Gc?.EntityListWrapper?.ValidEntitiesByType[EntityType.Monster];
        if (list == null) return;

        foreach (var m in list)
        {
            try
            {
                if (m == null || !m.IsAlive || !m.IsHostile) continue;
                if (m.DistancePlayer > S.WatchRange.Value) continue;
                if (!m.TryGetComponent<Actor>(out var actor)) continue;

                if (!_monsters.TryGetValue(m.Id, out var st))
                {
                    st = new MonsterState();
                    _monsters[m.Id] = st;
                }
                st.LastSeenMs = now;
                string monsterPath = StripInstance(m.Path);
                bool boss = IsBossMonster(m, monsterPath);
                if (boss) _bossSeenMs = now;

                bool usingAbility = actor.Action.HasFlag(ActionFlags.UsingAbility);
                var action = actor.CurrentAction;
                var skill = action?.Skill;
                string skillName = null, rawName = null;
                if (skill != null)
                {
                    try { rawName = skill.Name; } catch { }
                    try { skillName = !string.IsNullOrEmpty(skill.InternalName) ? skill.InternalName : skill.Name; }
                    catch { skillName = null; }
                }
                var animController = actor.AnimationController;
                float progress = animController?.AnimationProgress ?? 0f;
                int animId = animController?.CurrentAnimationId ?? -1;

                bool isAttack = usingAbility && !string.IsNullOrEmpty(skillName) && !IsIgnoredSkill(skillName);
                // Skill plus animation: one generic skill name (common on bosses) can play several
                // different attacks, each with its own reach and timing.
                string skillKey = isAttack ? skillName + "#" + animId : null;

                // A new attack: ability use began, the skill or animation changed, or the animation restarted.
                bool started = isAttack && (!st.Using || skillKey != st.SkillKey || progress < st.Progress - 0.3f);
                if (started)
                {
                    // The previous swing of this monster ends here: fix where the player was.
                    foreach (var prev in _open)
                        if (!prev.IsEffect && prev.EntityId == m.Id && !prev.ImpactFrozen) prev.ImpactFrozen = true;
                }
                if (started && _open.Count < MAX_OPEN)
                {
                    var aim = new Vector2(action.DestinationX, action.DestinationY);
                    if (aim == Vector2.Zero) aim = playerGrid;
                    var (radius, radius2) = SkillRadius(skill);
                    try { _plugin.Inspector?.OnAttackStart(m, actor, skill, StripInstance(m.Path) + "|" + skillKey, playerGrid); }
                    catch { }
                    _open.Add(new Observation
                    {
                        Key = "monster|" + monsterPath + "|" + skillKey,
                        Label = monsterPath.Split('/').Last() + " " + skillKey,
                        SkillName = skillKey,
                        RawName = rawName,
                        IsEffect = false,
                        EntityId = m.Id,
                        StartMs = now,
                        EndMs = now + S.AttackWindowMs.Value,
                        Aim = aim,
                        MonsterAtStart = m.GridPos,
                        Origin = m.GridPos,
                        Dir = DirOf(m.GridPos, aim),
                        Source = m,
                        WorldZ = m.Pos.Z,
                        IsBoss = m.Rarity == MonsterRarity.Unique,
                        GameRadius = radius,
                        FromBoss = boss,
                        BossAttack = boss && !IsBossUtilitySkill(skillName) && !DangerShapes.IsNoAttack(skillName) && !DangerShapes.IsNoAttack(rawName),
                        EstDelayMs = EstimateDelay(animController),
                    });
                    if (radius > 0 || radius2 > 0)
                    {
                        var known = Get(_open[^1]);
                        known.GameRadius = radius;
                        known.GameRadius2 = radius2;
                    }
                }

                st.Using = isAttack;
                st.SkillKey = skillKey;
                st.Progress = progress;
            }
            catch
            {
                // one unreadable monster must not stop the rest
            }
        }

        if (_monsters.Count > 500)
        {
            foreach (var id in _monsters.Where(kv => now - kv.Value.LastSeenMs > 10000).Select(kv => kv.Key).ToList())
                _monsters.Remove(id);
        }
    }

    private static bool IsIgnoredSkill(string name) =>
        name.Equals("Move", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Interaction", StringComparison.OrdinalIgnoreCase) ||
        name.IndexOf("walk", StringComparison.OrdinalIgnoreCase) >= 0;

    // "Metadata/Monsters/X/Y@51" -> "Metadata/Monsters/X/Y": the level suffix would split one
    // monster type into a new entry per area level.
    private static string StripInstance(string path)
    {
        if (string.IsNullOrEmpty(path)) return "?";
        int at = path.IndexOf('@');
        return at > 0 ? path[..at] : path;
    }

    // Effects: track the closest the player got. Monster attacks: track the player's distance
    // until the hit would land - the learned hit time if known, otherwise the end of the
    // monster's attack (it stops using the skill, starts another, or is gone) - then freeze it.
    private void UpdateOpen(Vector2 playerGrid, long now)
    {
        foreach (var o in _open)
        {
            if (o.IsEffect && TryLandingPoint(o.Source, out var landing))
            {
                // A flying effect (mortar shell, projectile) is judged where it lands.
                if (!o.Travels && _stats.TryGetValue(o.Key, out var fst)) fst.TravelSeen++;
                o.Travels = true;
                o.Aim = landing;
            }
            float dAim = Vector2.Distance(playerGrid, o.Aim);
            if (o.IsEffect)
            {
                // A moving effect (projectile) gets its direction from where it has flown so far.
                if (o.Dir == Vector2.Zero) o.Dir = DirOf(o.Origin, CurrentSourcePos(o));
                o.MinDistAim = Math.Min(o.MinDistAim, dAim);
                o.MinDistLine = Math.Min(o.MinDistLine, LaneDist(playerGrid, o.Origin, o.Dir, out _));
                continue;
            }
            if (o.ImpactFrozen) continue;

            o.ImpactDistAim = dAim;
            o.ImpactDistMonster = Vector2.Distance(playerGrid, CurrentSourcePos(o));
            o.ImpactDistLine = LaneDist(playerGrid, o.Origin, o.Dir, out _);

            bool freeze;
            if (_stats.TryGetValue(o.Key, out var known) && known.HitDelayMs.Count >= 3)
                freeze = now - o.StartMs >= known.DelayMs;
            else
                freeze = !_monsters.TryGetValue(o.EntityId, out var ms) || now - ms.LastSeenMs > 500 ||
                         !ms.Using || ms.SkillKey != o.SkillName;
            if (freeze) o.ImpactFrozen = true;
        }
    }

    // Unit direction from a to b, or zero when they are too close to tell.
    private static Vector2 DirOf(Vector2 a, Vector2 b)
    {
        var v = b - a;
        float len = v.Length();
        return len < MIN_DIR_LENGTH ? Vector2.Zero : v / len;
    }

    // Distance from p to the lane starting at origin in direction dir (followed for
    // LANE_MAX_LENGTH), and how far along the lane p is. Without a direction it is the plain
    // distance to origin.
    private static float LaneDist(Vector2 p, Vector2 origin, Vector2 dir, out float along)
    {
        if (dir == Vector2.Zero)
        {
            along = 0;
            return Vector2.Distance(p, origin);
        }
        along = Math.Clamp(Vector2.Dot(p - origin, dir), 0f, LANE_MAX_LENGTH);
        return Vector2.Distance(p, origin + dir * along);
    }

    // The skill's own area radius and secondary radius from its stats (grid units; the game's
    // radius stats use the same units as grid positions). 0 when the skill has none.
    private static (float radius, float radius2) SkillRadius(ActorSkill skill)
    {
        try
        {
            var stats = skill?.Stats;
            if (stats == null) return (0, 0);
            float r = stats.TryGetValue(GameStat.ActiveSkillAreaOfEffectRadius, out var v) && v > 0 ? v
                : stats.TryGetValue(GameStat.ActiveSkillBaseAreaOfEffectRadius, out v) && v > 0 ? v : 0;
            float r2 = stats.TryGetValue(GameStat.ActiveSkillSecondaryAreaOfEffectRadius, out v) && v > 0 ? v
                : stats.TryGetValue(GameStat.ActiveSkillBaseSecondaryAreaOfEffectRadius, out v) && v > 0 ? v : 0;
            return (r, r2);
        }
        catch
        {
            return (0, 0);
        }
    }

    // Where a flying entity will land (Positioned.TravelTarget), in grid units. The field's unit
    // is not documented, so the reading (grid or world) that lies nearer the entity is taken.
    // False when it is not flying anywhere believable.
    private static bool TryLandingPoint(Entity e, out Vector2 landingGrid)
    {
        landingGrid = default;
        try
        {
            if (e == null || !e.IsValid) return false;
            var p = e.GetComponent<Positioned>();
            if (p == null) return false;
            var t = p.TravelTarget;
            if (t == Vector2.Zero) return false;
            var grid = e.GridPos;
            var world = new Vector2(e.Pos.X, e.Pos.Y);
            landingGrid = Vector2.Distance(t, grid) <= Vector2.Distance(t, world)
                ? t
                : t * EffectZones.WorldToGridConversion;
            float d = Vector2.Distance(landingGrid, grid);
            return d >= MIN_DIR_LENGTH && d <= MAX_TRAVEL_DIST;
        }
        catch
        {
            return false;
        }
    }

    private static Vector2 CurrentSourcePos(Observation o)
    {
        try
        {
            if (o.Source != null && o.Source.IsValid) return o.Source.GridPos;
        }
        catch { }
        return o.MonsterAtStart;
    }

    private void WatchPlayerPool(Entity player, Vector2 playerGrid, long now)
    {
        if (!player.TryGetComponent<Life>(out var life)) return;
        double cur = life.Health.Current + life.EnergyShield.Current;
        double max = life.Health.Unreserved + life.EnergyShield.Unreserved;
        if (max <= 0) return;

        if (_lastPool >= 0 && cur < _lastPool)
        {
            double drop = _lastPool - cur;
            if (_pendingSinceMs < 0) _pendingSinceMs = now;
            _pendingDrop += drop;
            // Small drops also feed the damage-over-time check; big ones are hits, not DoT.
            if (drop / max * 100.0 < S.HitMinPercent.Value) _smallDrops.Enqueue((now, drop));
        }
        _lastPool = cur;

        if (_pendingSinceMs >= 0 && now - _pendingSinceMs >= HIT_SUM_MS)
        {
            double pct = _pendingDrop / max * 100.0;
            long hitAt = _pendingSinceMs;
            _pendingDrop = 0;
            _pendingSinceMs = -1;
            if (pct >= S.HitMinPercent.Value)
            {
                Blame(playerGrid, hitAt, (float)pct);
                _smallDrops.Clear();   // explained as a hit
            }
        }

        while (_smallDrops.Count > 0 && now - _smallDrops.Peek().ms > DOT_WINDOW_MS) _smallDrops.Dequeue();
        if (_smallDrops.Count > 0 && now - _lastDotBlameMs >= DOT_WINDOW_MS)
        {
            double dotPct = _smallDrops.Sum(d => d.drop) / max * 100.0;
            if (dotPct >= S.DotMinPercent.Value)
            {
                DotBlame(playerGrid, now);
                _smallDrops.Clear();
                _lastDotBlameMs = now;
            }
        }
    }

    private static bool IsPlainMelee(string key) => key.Contains("|melee#", StringComparison.Ordinal);

    private void Blame(Vector2 playerGrid, long hitAt, float hitPct)
    {
        var candidates = new List<(Observation o, float dist, float weight)>();
        foreach (var o in _open)
        {
            if (o.StartMs > hitAt) continue;
            // A monster attack cannot hit this soon after it starts: that damage is from an earlier one.
            // (Effects are timed from when they were first seen, so they are not held to this.)
            if (!o.IsEffect && hitAt - o.StartMs < MIN_HIT_DELAY_MS) continue;
            float dAim = Vector2.Distance(playerGrid, o.Aim);
            float dSrc = Vector2.Distance(playerGrid, CurrentSourcePos(o));
            float dLine = LaneDist(playerGrid, o.Origin, o.Dir, out _);
            float d = o.IsEffect ? Math.Min(dAim, dLine) : Math.Min(Math.Min(dAim, dSrc), dLine);

            // Plain melee does not reach this far, even if the player stands in the line the monster faces:
            // the hit came from something else. Bosses can be bigger.
            if (!o.IsEffect && !o.IsBoss && Math.Min(dAim, dSrc) > MELEE_MAX_DIST && IsPlainMelee(o.Key)) continue;

            // Learned attacks: trust what is already known about their reach.
            if (_stats.TryGetValue(o.Key, out var known) && known.HitDistAim.Count >= 5)
            {
                float dKnown = known.IsLane ? dLine : known.AnchorAtMonster ? dSrc : dAim;
                if (dKnown > known.Radius * 1.5f + 5f) continue;
            }
            else if (d > BLAME_MAX_DIST) continue;

            candidates.Add((o, d, 1f / (1f + d / BLAME_FALLOFF)));
        }

        if (candidates.Count == 0)
        {
            _unblamedHits++;
            return;
        }

        float total = candidates.Sum(c => c.weight);
        foreach (var (o, _, w) in candidates) o.Blame += w / total;

        // The leading suspect is an attack TYPE: several copies of one attack (a row of flame
        // walls, a rain of skyfalls) add up their shares. It keeps the hit's distance and timing,
        // taken from its nearest copy, only if together they carry a fair share of the blame.
        var lead = candidates.GroupBy(c => c.o.Key)
            .Select(g => (key: g.Key, weight: g.Sum(c => c.weight)))
            .OrderByDescending(g => g.weight).First();
        if (lead.weight / total < LEAD_BLAME)
        {
            _dirty = true;
            return;
        }
        var nearest = candidates.Where(c => c.o.Key == lead.key && !c.o.FirstHitTaken)
            .OrderBy(c => c.dist).Select(c => c.o).FirstOrDefault();
        if (nearest == null)
        {
            // All of them have hit before: the attack goes on (a beam, a breath, a flurry).
            var again = candidates.Where(c => c.o.Key == lead.key).OrderBy(c => c.dist).Select(c => c.o).FirstOrDefault();
            if (again != null) again.LastHitMs = hitAt;
            _dirty = true;
            return;
        }

        var lo = nearest;
        // All damage within HIT_SUM_MS arrives here as one hit. In a crowd that is the sum of many small
        // ones and nobody can tell whose: the blame is shared above, but the hit teaches no reach, timing
        // or size, and never counts as a big hit. Attacks of a boss stand out enough to be trusted.
        int attackers = candidates.Where(c => !c.o.IsEffect).Select(c => c.o.EntityId).Distinct().Count();
        if (!lo.IsBoss)
        {
            if (attackers >= CROWD || candidates.Count(c => c.o.IsEffect) >= CROWD_EFFECTS)
            {
                _dirty = true;
                return;
            }
            hitPct /= Math.Max(1, attackers);
        }
        lo.FirstHitTaken = true;
        lo.FirstHitMs = lo.LastHitMs = hitAt;
        var st = Get(lo);
        if (lo.IsBoss) st.Boss = true;
        Add(st.HitDistAim, Vector2.Distance(playerGrid, lo.Aim));
        if (lo.Dir != Vector2.Zero)
        {
            Add(st.HitDistLine, LaneDist(playerGrid, lo.Origin, lo.Dir, out float along));
            Add(st.HitAlong, along);
        }
        if (!lo.IsEffect)
        {
            Add(st.HitDistMonster, Vector2.Distance(playerGrid, CurrentSourcePos(lo)));
            float prog = MonsterProgress(lo);
            if (prog >= 0) Add(st.HitProgress, prog);
        }
        Add(st.HitDelayMs, hitAt - lo.StartMs);
        Add(st.HitSizes, hitPct);
        st.BiggestHitPct = Math.Max(st.BiggestHitPct, MathF.Round(hitPct, 1));
        if (S.BigHitInstantDanger.Value && hitPct >= S.BigHitPercent.Value)
        {
            // One hit this big is enough: judge it now, so the very next one is drawn.
            st.BigHits++;
            Classify(st);
        }
        // A "harmless" attack that clearly hits after all goes back to learning.
        if (st.Verdict == "harmless") st.Verdict = "learning";
        _dirty = true;
    }

    // Damage over time: blamed on the ground effects the player is standing in right now.
    private void DotBlame(Vector2 playerGrid, long now)
    {
        var inside = new List<(LiveEffect fx, float dist)>();
        foreach (var fx in _liveEffects.Values)
        {
            Vector2 pos;
            try { pos = fx.Entity.GridPos; }
            catch { continue; }
            // Only real ground effects hurt over time by standing in them; bleeding or poison from
            // an attack effect is not "standing in" it.
            if (!fx.IsGround) continue;
            float d = Vector2.Distance(playerGrid, pos);
            float r = fx.RadiusGrid > 0 ? Math.Min(fx.RadiusGrid, DOT_MAX_RADIUS) + 1f : DOT_FALLBACK_RADIUS;
            if (d <= r) inside.Add((fx, d));
        }

        if (inside.Count == 0)
        {
            _unblamedDot++;
            return;
        }

        float share = 1f / inside.Count;
        foreach (var (fx, d) in inside)
        {
            if (!_stats.TryGetValue(fx.Key, out var st))
            {
                st = new AttackStats { Kind = "effect", Rev = CURRENT_REV };
                _stats[fx.Key] = st;
            }
            st.DotHits++;
            st.LastSeenUtc = DateTime.UtcNow;

            // Still open: the share is counted when it closes. Otherwise count it now.
            var open = _open.FirstOrDefault(o => o.IsEffect && o.EntityId == fx.Entity.Id);
            if (open != null) open.Blame += share;
            else st.HitWeight += share;

            if (share >= LEAD_BLAME)
            {
                Add(st.HitDistAim, d);
                Add(st.HitDelayMs, now - fx.FirstMs);
            }
            if (st.Verdict == "harmless") st.Verdict = "learning";
            if (open == null) Classify(st);
        }
        _dirty = true;
    }

    private static float MonsterProgress(Observation o)
    {
        try
        {
            if (o.Source != null && o.Source.IsValid && o.Source.TryGetComponent<Actor>(out var a))
                return a.AnimationController?.AnimationProgress ?? -1f;
        }
        catch { }
        return -1f;
    }

    private void CloseExpired(long now)
    {
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            var o = _open[i];
            if (now < o.EndMs) continue;
            _open.RemoveAt(i);

            var st = Get(o);
            if (o.IsBoss) st.Boss = true;
            if (o.FirstHitTaken) Add(st.HitSpans, o.LastHitMs - o.FirstHitMs);
            st.Seen++;
            st.HitWeight += Math.Min(1f, o.Blame);
            st.LastSeenUtc = DateTime.UtcNow;
            if (o.Dodged && o.Blame < 0.2f)
            {
                // Dodged and not hit: unknown whether it would have hit, so no miss is counted.
                st.Dodged++;
                Classify(st);
                _dirty = true;
                continue;
            }
            if (o.Blame < 0.2f)
            {
                float missAim = o.IsEffect ? o.MinDistAim : o.ImpactDistAim;
                float missMon = o.ImpactDistMonster;
                float missLine = o.IsEffect ? o.MinDistLine : o.ImpactDistLine;
                // Measured the way the attack is known to hit: lane, monster, or aim point.
                float closest = st.IsLane ? missLine
                    : st.AnchorAtMonster ? missMon
                    : o.IsEffect ? Math.Min(missAim, missLine) : Math.Min(Math.Min(missAim, missMon), missLine);
                if (closest <= S.HarmlessNearDistance.Value) st.NearMisses++;
                // Settled entries keep counters only (bosses always keep their details).
                if (st.Boss || st.Verdict == "learning" || st.Verdict == "danger")
                {
                    Add(st.MissDistAim, missAim);
                    if (!o.IsEffect) Add(st.MissDistMonster, missMon);
                    if (o.Dir != Vector2.Zero) Add(st.MissDistLine, missLine);
                }
            }
            Classify(st);
            _dirty = true;
        }

        // Effects that are gone can be seen again by id later in a new area.
        if (_seenEffects.Count > 5000) _seenEffects.Clear();
    }

    // How an attack is judged, from its counters:
    //   harmless - at least Harmless After Seen close sightings (the player was within Harmless
    //              Near Distance when it landed) and, of the close sightings, at most Harmless Max
    //              Hit Rate ended in a hit. Never for ground that hurt you over time.
    //   too_fast - dangerous, but the damage lands sooner than Undodgeable Below (ms) after the
    //              attack starts, so no reaction can beat it. Never for damage-over-time ground.
    //   danger   - seen at least Min Observations times, 3+ clean hits, and of the close sightings
    //              at least Min Hit Rate hit.
    //   learning - everything else.
    // Harmless and too_fast entries drop their sample lists (only counters stay), unless it is a
    // boss attack. A verdict is never final: harmless goes back to learning on a clear hit, and
    // the counters keep updating, so a later patch that changes an attack is picked up.
    private void Classify(AttackStats st)
    {
        bool dot = st.DotHits >= 3;
        float nearRate = st.NearHitRate;
        bool danger = st.Seen >= S.MinObservations.Value && st.HitDelayMs.Count >= 3 && nearRate >= S.MinHitRate.Value;
        // One-big-hit rule: a single clean hit of at least Big Hit Percent marks it dangerous at once.
        // Taken back if it stays the only one and the attack hardly ever hits (not for bosses).
        bool oneOff = !st.Boss && st.BigHits == 1 && st.HitWeight + st.NearMisses >= BIG_HIT_CHANCES && nearRate < BIG_HIT_MIN_RATE;
        if (!danger && S.BigHitInstantDanger.Value && st.BigHits > 0 && !oneOff && st.HitDelayMs.Count > 0) danger = true;
        bool harmless = !danger && !dot && st.NearMisses >= S.HarmlessAfterSeen.Value &&
                        nearRate <= S.HarmlessMaxHitRate.Value;

        string verdict;
        if (danger) verdict = !dot && st.DelayMs < S.UndodgeableBelowMs.Value ? "too_fast" : "danger";
        else if (harmless) verdict = "harmless";
        else verdict = st.Verdict == "too_fast" && !dot ? "too_fast" : "learning";

        st.Verdict = verdict;
        if (st.Boss) return;
        if (verdict == "harmless") st.ClearSamples(keepDelays: false);
        else if (verdict == "too_fast") st.ClearSamples(keepDelays: true);   // hit times kept for re-judging
    }

    private AttackStats Get(Observation o)
    {
        if (!_stats.TryGetValue(o.Key, out var st))
        {
            st = new AttackStats { Kind = o.IsEffect ? "effect" : "monster", Rev = CURRENT_REV };
            _stats[o.Key] = st;
        }
        return st;
    }

    private static void Add(List<float> list, float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return;
        list.Add(MathF.Round(v, 1));
        if (list.Count > MAX_SAMPLES) list.RemoveAt(0);
    }

    // ---------------------------------------------------------------- draw

    public void Render(Graphics graphics)
    {
        if (!S.EnableLearning.Value) return;
        var player = Gc?.Player;
        if (player == null) return;
        long now = Now;

        if (S.ShowLearnedZones.Value)
        {
            bool onlyLearned = S.DrawOnlyLearned.Value;
            // Monster attacks that are happening right now.
            foreach (var o in _open)
            {
                if (o.IsEffect) continue;
                if (!_stats.TryGetValue(o.Key, out var st)) continue;
                // Drawing only: boss attacks that are still a guess are shared for dodging all the same.
                if (onlyLearned && st.Verdict != "danger") continue;
                bool trusted = MonsterZone(o, st, now, out int zKind, out var zAt, out float zRadius, out var zDir,
                                           out float zLength, out float zMs);

                if (!trusted)
                {
                    if (st.Verdict != "learning" || !S.ShowStillLearning.Value) continue;
                    DrawZone(graphics, o.Aim, o.WorldZ, 6f, S.LearningColor.Value, 1f,
                             $"{o.Label} ({st.Seen}/{S.MinObservations.Value})");
                    continue;
                }

                // Grows redder as the hit time approaches; fades once it has passed.
                float elapsed = now - o.StartMs;
                float t = Math.Clamp(elapsed / Math.Max(1f, elapsed + zMs), 0f, 1.5f);
                if (zMs < 0) t = Math.Clamp(1f + (-zMs) / 300f, 1f, 1.5f);
                var c = S.DangerColor.Value;
                int alpha = t <= 1f ? (int)(80 + 175 * t) : (int)(255 * (1.5f - t) * 2f);
                var color = System.Drawing.Color.FromArgb(Math.Clamp(alpha, 0, 255), c.R, c.G, c.B);

                string why = st.Verdict == "danger" ? $"{st.NearHitRate:P0}" : "boss";
                if (zKind == 1)
                {
                    DrawLane(graphics, zAt, zDir, zLength, zRadius, o.WorldZ, color, 3f,
                             $"{o.Label} {why} lane w{zRadius * 2:0} {Math.Max(0, zMs):0}ms");
                    continue;
                }
                DrawZone(graphics, zAt, o.WorldZ, zRadius, color, 3f,
                         $"{o.Label} {why} r{zRadius:0}{(o.GameRadius > 0 ? " (game)" : "")} {Math.Max(0, zMs):0}ms");
            }

            // Ground effects that are on the ground right now.
            foreach (var fx in _liveEffects.Values)
            {
                if (!_stats.TryGetValue(fx.Key, out var st)) continue;
                bool trusted = st.Verdict == "danger";
                if (!trusted && onlyLearned) continue;
                if (!trusted && (st.Verdict != "learning" || !S.ShowStillLearning.Value)) continue;

                Vector2 pos;
                try { pos = fx.Entity.GridPos; }
                catch { continue; }
                var color = trusted ? S.DangerColor.Value : S.LearningColor.Value;

                bool flying = TryLandingPoint(fx.Entity, out var landing);

                // A projectile that hits along its way: a lane from where it is now to where it lands
                // (or along the direction it has flown, when the landing point is unknown).
                if (trusted && st.IsLane)
                {
                    var laneDir = flying ? DirOf(pos, landing) : DirOf(fx.FirstPos, pos);
                    if (laneDir != Vector2.Zero)
                    {
                        float laneLeft = flying ? Vector2.Distance(pos, landing)
                            : Math.Max(5f, st.LaneLength - Vector2.Distance(fx.FirstPos, pos));
                        DrawLane(graphics, pos, laneDir, laneLeft, st.Radius, fx.WorldZ, color, 3f,
                                 $"{fx.Label} {st.NearHitRate:P0} lane");
                        continue;
                    }
                }

                // Flying (mortar shell): draw where it lands, sized by what was learned there.
                if (flying)
                {
                    float landRadius = trusted ? st.Radius : 6f;
                    if (landRadius > 0)
                        DrawZone(graphics, landing, fx.WorldZ, landRadius, color, trusted ? 3f : 1f,
                                 trusted ? $"{fx.Label} lands {st.NearHitRate:P0}" : $"{fx.Label} ({st.Seen}/{S.MinObservations.Value})");
                    continue;
                }

                // On the ground: the effect's own current size (pools can grow), read every frame.
                float gameRadius = EffectZones.EffectRadiusGrid(fx.Entity) ?? fx.RadiusGrid;
                float radiusGrid = gameRadius > 0 ? gameRadius : (trusted ? st.Radius : 6f);
                if (radiusGrid <= 0) continue;
                string text = trusted
                    ? $"{fx.Label} {st.NearHitRate:P0}{(st.DotHits >= 3 ? " DoT" : "")}"
                    : $"{fx.Label} ({st.Seen}/{S.MinObservations.Value})";
                DrawZone(graphics, pos, fx.WorldZ, radiusGrid, color, trusted ? 3f : 1f, text);
            }
        }

        if (S.ShowSummary.Value)
        {
            if (now - _summaryBuiltMs >= SUMMARY_EVERY_MS)
            {
                _summaryBuiltMs = now;
                var lines = new List<string>
                {
                    $"EffectZones learning: {_stats.Count} entries ({Count("danger")} danger, {Count("too_fast")} too fast, " +
                    $"{Count("harmless")} harmless, {_stats.Values.Count(x => x.Boss)} boss), {_open.Count} open, " +
                    $"unexplained: {_unblamedHits} hits, {_unblamedDot} DoT"
                };
                foreach (var (key, st) in _stats.Where(kv => kv.Value.HitWeight > 0)
                             .OrderByDescending(kv => kv.Value.HitWeight).Take(10))
                {
                    string name = string.Join(" ", key.Split('|').Skip(1).Select(p => p.Split('/').Last()));
                    lines.Add($"{name}{(st.Boss ? " [boss]" : "")} [{st.Verdict}]: seen {st.Seen}, near hit {st.NearHitRate:P0}, " +
                              $"{(st.IsLane ? "lane w" + (st.Radius * 2).ToString("0") : "r " + st.Radius.ToString("0"))}{(st.GameRadius > 0 ? " (game r " + st.GameRadius.ToString("0") + ")" : "")}, {st.DelayMs:0} ms{(st.DotHits > 0 ? $", DoT {st.DotHits}" : "")}");
                }
                _summaryLines = lines;
            }

            var pos = new Vector2(S.SummaryX.Value, S.SummaryY.Value);
            foreach (var line in _summaryLines)
            {
                graphics.DrawText(line, pos);
                pos.Y += 16;
            }
        }
    }

    private void DrawZone(Graphics graphics, Vector2 anchorGrid, float worldZ, float radiusGrid,
                          System.Drawing.Color color, float thickness, string label)
    {
        var world = new Vector3(anchorGrid.X / EffectZones.WorldToGridConversion,
                                anchorGrid.Y / EffectZones.WorldToGridConversion, worldZ);
        graphics.DrawCircleInWorld(world, radiusGrid / EffectZones.WorldToGridConversion, color, thickness);
        if (S.ShowLabels.Value)
            graphics.DrawText(label, Gc.IngameState.Camera.WorldToScreen(world));
    }

    // A lane on the ground: a rectangle from origin along dir, halfWidth to each side.
    private void DrawLane(Graphics graphics, Vector2 originGrid, Vector2 dir, float length, float halfWidth,
                          float worldZ, System.Drawing.Color color, float thickness, string label)
    {
        if (length <= 0) length = 60f;
        var side = new Vector2(-dir.Y, dir.X) * halfWidth;
        var end = originGrid + dir * length;
        var corners = new[] { originGrid + side, end + side, end - side, originGrid - side };
        var camera = Gc.IngameState.Camera;
        var screen = new Vector2[4];
        for (int i = 0; i < 4; i++)
        {
            var w = new Vector3(corners[i].X / EffectZones.WorldToGridConversion,
                                corners[i].Y / EffectZones.WorldToGridConversion, worldZ);
            screen[i] = camera.WorldToScreen(w);
            if (screen[i] == Vector2.Zero) return;
        }
        for (int i = 0; i < 4; i++)
            graphics.DrawLine(screen[i], screen[(i + 1) % 4], thickness, color);
        if (S.ShowLabels.Value)
            graphics.DrawText(label, (screen[0] + screen[3]) / 2f);
    }

    // ---------------------------------------------------------------- helpers

    private int Count(string verdict) => _stats.Values.Count(s => s.Verdict == verdict);

    private static float Median(List<float> v) => Percentile(v, 0.5f);

    private static float Percentile(List<float> v, float p)
    {
        if (v == null || v.Count == 0) return 0;
        var s = v.OrderBy(x => x).ToList();
        int i = (int)Math.Round((s.Count - 1) * p);
        return s[Math.Clamp(i, 0, s.Count - 1)];
    }
}
