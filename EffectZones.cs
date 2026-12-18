using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Nodes;

namespace EffectZones;

public class EffectZones : BaseSettingsPlugin<EffectZonesSettings>
{
    private readonly ConditionalWeakTable<string, Func<string, bool>> _pathMatchers = [];
    public const int TileToGridConversion = 23;
    public const int TileToWorldConversion = 250;
    public const float WorldToGridConversion = TileToGridConversion / (float)TileToWorldConversion;

    private IngameUIElements _ingameUi;

    private readonly ConditionalWeakTable<Entity, Stopwatch> _rejectedCache = [];
    private readonly TimeBasedEntityCache entityCache = new(TimeSpan.FromSeconds(2));
    private readonly ConcurrentBag<uint> soundAlertCache = new();
    private readonly Stopwatch soundAlertTimer = Stopwatch.StartNew();
    private readonly TimeSpan soundAlertCooldown = TimeSpan.FromSeconds(5);

    private AttackLearner _learner;
    public Inspector Inspector { get; private set; }
    private BuildLog _buildLog;
    public string LearnedAttacksFile => Path.Combine(DirectoryFullName ?? ".", "LearnedAttacks.json");

    public override bool Initialise()
    {
        Settings.RemoveMatchedUnknownEffects.OnPressed += () =>
        {
            var contentToRemove = new HashSet<string>();
            foreach (var node in Settings.UnknownEffects.Content)
            {
                if (Settings.BlacklistTemplates.Content.Any(x => IsMatch(x.Value, node.Value)) ||
                    Settings.EntityGroups.Content.Any(g => g.PathTemplates.Content.Any(p => IsMatch(p.Value, node.Value))))
                {
                    contentToRemove.Add(node.Value);
                }
            }

            if (contentToRemove.Any())
            {
                Settings.UnknownEffects.Content.RemoveAll(x => contentToRemove.Contains(x.Value));
            }
        };
        Settings.RemoveAllUnknownEffects.OnPressed += () =>
        {
            Settings.UnknownEffects.Content.Clear();
            Settings.LethalUnknownEffects.Content.Clear();
        };
        _learner = new AttackLearner(this);
        _learner.Load();
        Inspector = new Inspector(this);
        _buildLog = new BuildLog(this);

        // Shared with other plugins (CombatAgent's dodge): the current danger zones, and a way to
        // report a dodge so dodged attacks are not learned as misses.
        try
        {
            GameController.PluginBridge.SaveMethod("EffectZones.GetDangerZones",
                (Func<List<float[]>>)(() => _learner?.Zones ?? new List<float[]>()));
            GameController.PluginBridge.SaveMethod("EffectZones.NotifyDodge",
                (Action<float, float>)((x, y) => _learner?.NotifyDodge(new System.Numerics.Vector2(x, y))));
        }
        catch (Exception ex)
        {
            DebugWindow.LogError($"[EffectZones] could not share danger zones: {ex.Message}");
        }
        Settings.Learning.ResetLearnedAttacks.OnPressed += () => _learner.Reset();
        return true;
    }

    public override void Tick()
    {
        _ingameUi = GameController.Game.IngameState.IngameUi;
        try { _learner?.Tick(); }
        catch (Exception ex) { DebugWindow.LogError($"[EffectZones] learning tick failed: {ex.Message}"); }
        try { Inspector?.Tick(); }
        catch (Exception ex) { DebugWindow.LogError($"[EffectZones] inspector tick failed: {ex.Message}"); }
        try { _buildLog?.Tick(); }
        catch (Exception ex) { DebugWindow.LogError($"[EffectZones] build log tick failed: {ex.Message}"); }
    }

    public override void AreaChange(AreaInstance area)
    {
        _learner?.AreaChange();
    }

    public override void Dispose()
    {
        _learner?.Save(wait: true);
        Inspector?.Flush();
        _buildLog?.Flush(wait: true);
        entityCache.Dispose();
        base.Dispose();
    }

    private bool IsMatch(string template, string path)
    {
        if (string.IsNullOrWhiteSpace(template) || 
            string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return _pathMatchers.GetValue(template, t =>
        {
            var regexes = t.Split('&').Select(x => x.StartsWith('!')
                    ? (false, x[1..])
                    : (true, x))
                .Select(p => (p.Item1, new Regex(p.Item2, RegexOptions.IgnoreCase)))
                .ToList();
            return s => regexes.All(x => x.Item2.IsMatch(s) == x.Item1);
        })!(path);
    }

    public override void Render()
    {
        if (!Settings.IgnoreFullscreenPanels &&
            _ingameUi.FullscreenPanels.Any(x => x.IsVisible) ||
            !Settings.IgnoreLargePanels &&
            _ingameUi.LargePanels.Any(x => x.IsVisible))
            return;

        var entityLists = new List<IEnumerable<Entity>>
        {
            GameController?.EntityListWrapper?.ValidEntitiesByType[EntityType.Effect] ?? [],
            GameController?.EntityListWrapper?.ValidEntitiesByType[EntityType.MonsterMods] ?? [],
            GameController?.EntityListWrapper?.ValidEntitiesByType[EntityType.Terrain] ?? [],
            GameController?.EntityListWrapper?.ValidEntitiesByType[EntityType.None] ?? [],
            GameController?.EntityListWrapper?.ValidEntitiesByType[EntityType.Monster] ?? [],
        };

        var entityList = entityLists.SelectMany(list => list).ToList();

        foreach (var entity in entityList)
        {
            if (entity == null) continue;
            if (_rejectedCache.TryGetValue(entity, out var stopwatch))
            {
                if (stopwatch.Elapsed > TimeSpan.FromSeconds(1))
                {
                    _rejectedCache.Remove(entity);
                }
                else
                {
                    continue;
                }
            }

            if (!entity.TryGetComponent<Animated>(out var animated) || animated.BaseAnimatedObjectEntity is not { } baseEntity || string.IsNullOrEmpty(baseEntity.Path))
            {
                _rejectedCache.AddOrUpdate(entity, Stopwatch.StartNew());
                continue;
            }

            if (entity.DistancePlayer >= Settings.EntityLookupRange)
            {
                continue;
            }

            if (Settings.BlacklistTemplates.Content.Any(x => IsMatch(x.Value, baseEntity.Path)))
            {
                _rejectedCache.AddOrUpdate(entity, Stopwatch.StartNew());
                continue;
            }

            // Ground effects (not monsters) feed the attack learner, matched to a group or not.
            if (!entity.HasComponent<Monster>())
                _learner?.SeeEffect(entity, baseEntity.Path);

            var matchingGroup = Settings.EntityGroups.Content.FirstOrDefault(g => g.PathTemplates.Content.Any(p => IsMatch(p.Value, baseEntity.Path)));
            if (matchingGroup != null)
            {
                float? baseRadius = matchingGroup.BaseSizeOverride.Value is > 0 and { } baseOverride
                        ? baseOverride
                        : entity.TryGetComponent<GroundEffect>(out var effect) && effect.EffectDescription?.BaseSize is { } groundEffectSize
                            ? groundEffectSize
                            : animated.MiscAnimated?.BaseSize;
                if (baseRadius == null && !matchingGroup.IgnoreBaseSize)
                {
                    _rejectedCache.AddOrUpdate(entity, Stopwatch.StartNew());
                    continue;
                }

                var scale = matchingGroup.IgnoreScale ? 1 : entity.GetComponent<Positioned>()?.Scale;
                if (scale == null && !matchingGroup.IgnoreBaseSize)
                {
                    DebugWindow.LogError($"Unable to grab scale for entity {entity}  {baseEntity}");
                    _rejectedCache.AddOrUpdate(entity, Stopwatch.StartNew());
                    continue;
                }

				if (matchingGroup.PlayAlert && soundAlertTimer.Elapsed > soundAlertCooldown && !soundAlertCache.Contains(entity.Id))
                {
                    soundAlertTimer.Restart();
                    soundAlertCache.Add(entity.Id);
                    GameController.SoundController.PlaySound("alert.wav");
                }

                var finalRadius = 0f;
				if (matchingGroup.IgnoreBaseSize)
                {
					finalRadius = matchingGroup.CustomSize;
				}
                else
                {
					finalRadius = baseRadius.Value * scale.Value * matchingGroup.CustomScale;
				}
                
                if (matchingGroup.CircleColor.Value.A > 0)
                {
                    if (Settings.EnableDebugging)
                        Graphics.DrawText(baseEntity.Path.Split('/').Last(), GameController.IngameState.Camera.WorldToScreen(entity.Pos));
                    Graphics.DrawFilledCircleInWorld(entity.Pos, finalRadius, matchingGroup.CircleColor);
                }

                if (matchingGroup.BorderColor.Value.A > 0 && matchingGroup.BorderThickness.Value > 0)
                {
                    Graphics.DrawCircleInWorld(entity.Pos, finalRadius, matchingGroup.BorderColor, matchingGroup.BorderThickness);
                }
            }
            else
            {
                if (Settings.EnableDebugging)
                    DebugWindow.LogMsg($"EffectZone for Entity Path: {baseEntity.Path}");

                if (Settings.CollectUnknownEffects)
                {
                    
                    if (!Settings.UnknownEffects.Content.Any(x => x.Value == baseEntity.Path))
                    {
                        Settings.UnknownEffects.Content.Add(new TextNode(baseEntity.Path));
                    }
                }

                _rejectedCache.AddOrUpdate(entity, Stopwatch.StartNew());
            }

            HandleLethalEntities(entity);
        }

        try { _learner?.Render(Graphics); }
        catch (Exception ex) { DebugWindow.LogError($"[EffectZones] learning render failed: {ex.Message}"); }
    }

    // An effect's radius in grid units (its base size times its scale), or null when unreadable.
    public static float? EffectRadiusGrid(Entity entity)
    {
        try
        {
            if (entity == null || !entity.TryGetComponent<Animated>(out var animated)) return null;
            float? baseRadius = entity.TryGetComponent<GroundEffect>(out var effect) && effect.EffectDescription?.BaseSize is { } groundEffectSize
                                ? groundEffectSize
                                : animated.MiscAnimated?.BaseSize;
            if (baseRadius == null) return null;
            var scale = entity.GetComponent<Positioned>()?.Scale ?? 1f;
            return baseRadius.Value * scale * WorldToGridConversion;
        }
        catch
        {
            return null;
        }
    }

    private bool PlayerInEffect(Entity entity)
    {
        if (!entity.TryGetComponent<Animated>(out var animated)) return false;
        float? baseRadius = entity.TryGetComponent<GroundEffect>(out var effect) && effect.EffectDescription?.BaseSize is { } groundEffectSize
                            ? groundEffectSize
                            : animated.MiscAnimated?.BaseSize;
        if (baseRadius == null) return false;
        var scale = entity.GetComponent<Positioned>()?.Scale ?? 1f;
        return entity.DistancePlayer <= (baseRadius * scale * WorldToGridConversion);
    }

    private void HandleLethalEntities(Entity entity)
    {
        if (GameController.Player.IsAlive)
        {
            entityCache.Add(entity);
        }
        else
        {
            var recentEntities = entityCache.GetAll();
            foreach (var recentEntity in recentEntities.Where(PlayerInEffect))
            {
                // Was entity (the one being drawn), which recorded the wrong path.
                var baseEntity = recentEntity.GetComponent<Animated>()?.BaseAnimatedObjectEntity;
                var path = baseEntity?.Path;
                if (string.IsNullOrEmpty(path)) continue;
                if (!Settings.LethalUnknownEffects.Content.Any(x => x.Value == path))
                {
                    Settings.LethalUnknownEffects.Content.Add(new TextNode(path));
                }
            }
        }
    }
}
