using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace EffectZones;

// What kind of danger an attack is and how it moves. Only numbers in, numbers out, so it can be tested
// without the game. The families come from the skill names the game gives its monsters (the same ones
// poe2db lists: MPS/MPW projectiles, GA/GS/GT areas, DTT dashes, TC charges, MMS mortars, ...).
public static class DangerShapes
{
    // The first part of a dodge roll avoids strikes and projectiles, but never area damage, ground or
    // damage over time. So the first two can be rolled through at the right moment, everything else
    // has to be left. Whatever is not clearly a strike or projectile counts as an area.
    private static readonly Regex RollThroughNames = new(
        @"^(melee|player_melee.*|blade_flurry|monster_projectile_(spell|weapon)|.*projectile.*|.*arrow.*|monster_spark|monster_soulrend|tornado_shot)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AreaNames = new(
        @"mortar|grenade|slam|burst|rain|explo|growth|blast|impact|ground|nova|wave|smash|stomp|sunder|leap|geometry_(attack|spell|trigger)|^(?-i:GA|GS|GT|MMA|MMS)(?-i:[A-Z])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Things monsters do that are no attacks (seen in recordings): appearing, dodging, shouting, dying twice.
    private static readonly Regex NoAttackNames = new(
        @"^(GoblinEmerge|Emerge\d*$|Revive|transform)|^dodge_roll|^monster_dodge_target|shield_block|DoLiterallyNothing",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsNoAttack(string skill) => !string.IsNullOrEmpty(skill) && NoAttackNames.IsMatch(skill);

    // key: "monster|path|skill#animation", name: the skill's own name. Many slams and leaps run on the
    // plain melee skill and only tell by their name.
    public static bool CanRollThrough(string key, string name = null)
    {
        if (string.IsNullOrEmpty(key) || !key.StartsWith("monster|")) return false;
        string skill = key[(key.LastIndexOf('|') + 1)..];
        int hash = skill.IndexOf('#');
        if (hash >= 0) skill = skill[..hash];
        if (!string.IsNullOrEmpty(name) && AreaNames.IsMatch(name)) return false;
        return RollThroughNames.IsMatch(skill) && !AreaNames.IsMatch(skill);
    }

    private const float MIN_FLIGHT_SPEED = 8f;      // grid units per second; slower counts as standing
    private const float PROJECTILE_SPEED = 60f;     // from here on a projectile, below an orb that explodes
    public const float OUTWALK_SPEED = 30f;         // slower than walking: getting away on foot works better than a roll
    private const float MAX_FLIGHT_SECONDS = 2f;    // further away it may still turn

    // Something flying at the player: when it arrives. False when it stands, flies away or passes by.
    // An orb that chases the player keeps pointing at him, so it is caught by the same test.
    public static bool Arrives(Vector2 pos, Vector2 velocity, float radius, Vector2 player,
        out Vector2 dir, out float length, out float msUntil, out bool projectile)
    {
        dir = Vector2.Zero; length = 0; msUntil = 0; projectile = false;
        float speed = velocity.Length();
        if (speed < MIN_FLIGHT_SPEED) return false;
        dir = velocity / speed;
        var to = player - pos;
        float along = Vector2.Dot(to, dir);
        if (along <= 0) return false;
        float beside = MathF.Abs(to.X * dir.Y - to.Y * dir.X);
        if (beside > radius + 5f) return false;
        float seconds = MathF.Max(0f, along - radius) / speed;
        if (seconds > MAX_FLIGHT_SECONDS) return false;
        msUntil = seconds * 1000f;
        length = along + 20f;
        projectile = speed >= PROJECTILE_SPEED;
        return true;
    }

    // Ring attacks (safe in the middle): every hit was far out although the player also stood closer
    // several times. Returns the radius of the safe middle, 0 for an ordinary attack.
    public static float SafeMiddle(List<float> hitDistances, List<float> missDistances)
    {
        if (hitDistances == null || missDistances == null || hitDistances.Count < 3) return 0;
        float safe = hitDistances.Min() - 3f;
        if (safe < 8f) return 0;
        int inside = missDistances.Count(d => d < safe);
        return inside >= 4 ? safe : 0;
    }

    // Something that lies still and goes off after a fixed time (beacons, bombs, volatile plants):
    // true if the time from its appearance to the hit was always about the same.
    public static bool HasFuse(List<float> hitDelays, out float fuseMs)
    {
        fuseMs = 0;
        if (hitDelays == null || hitDelays.Count < 3) return false;
        var s = hitDelays.OrderBy(x => x).ToList();
        fuseMs = s[s.Count / 2];
        float spread = s[(int)((s.Count - 1) * 0.8f)] - s[(int)MathF.Ceiling((s.Count - 1) * 0.2f)];
        return spread <= 600f;
    }
}
