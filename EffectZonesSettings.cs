using System.Drawing;
using ExileCore2.Shared.Attributes;
using ExileCore2.Shared.Interfaces;
using ExileCore2.Shared.Nodes;
using Newtonsoft.Json;

namespace EffectZones;

public class EffectZonesSettings : ISettings
{
    public ToggleNode Enable { get; set; } = new ToggleNode(false);
    public ToggleNode IgnoreFullscreenPanels { get; set; } = new();
    public ToggleNode IgnoreLargePanels { get; set; } = new();
    public RangeNode<int> EntityLookupRange { get; set; } = new RangeNode<int>(120, 0, 200);

    [Menu(null, CollapsedByDefault = true)]
    public ContentNode<EntityGroup> EntityGroups { get; set; } = new ContentNode<EntityGroup>() { ItemFactory = () => new EntityGroup() };

    [Menu(null, CollapsedByDefault = true)]
    public ContentNode<TextNode> BlacklistTemplates { get; set; } = new ContentNode<TextNode>() { UseFlatItems = true, ItemFactory = () => new TextNode("^$") };

    public ToggleNode CollectUnknownEffects { get; set; } = new ToggleNode(true);

    [JsonIgnore]
    public ButtonNode RemoveMatchedUnknownEffects { get; set; } = new ButtonNode();
    [JsonIgnore]
    public ButtonNode RemoveAllUnknownEffects { get; set; } = new ButtonNode();

    [Menu(null, CollapsedByDefault = true)]
    public ContentNode<TextNode> UnknownEffects { get; set; } = new ContentNode<TextNode>() { UseFlatItems = true, };
    [Menu(null, CollapsedByDefault = true)]
    public ContentNode<TextNode> LethalUnknownEffects { get; set; } = new ContentNode<TextNode>() { UseFlatItems = true, };
    public ToggleNode EnableDebugging { get; set; } = new ToggleNode(false);

    public LearningSettings Learning { get; set; } = new LearningSettings();

    public InspectorSettings Inspector { get; set; } = new InspectorSettings();

    // Inspector: writes what the HUD can read (monsters, effects, player, area, terrain) to files
    // for checking. Changes nothing in the game, learning or drawing.
    [Submenu(CollapsedByDefault = true)]
    public class InspectorSettings
    {
        [Menu("Enable Inspector", "Writes logs to files, for working on the plugin. Not needed for learning or dodging: leave it off for normal play")]
        public ToggleNode Enable { get; set; } = new ToggleNode(false);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Dump Key", "Writes one full snapshot to InspectorDump_<time>.json in the plugin folder. Best pressed while monsters are near or winding up an attack")]
        public HotkeyNode DumpKey { get; set; } = new HotkeyNode(System.Windows.Forms.Keys.F9);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Dump Range", "Grid units around the player included in a snapshot")]
        public RangeNode<int> DumpRange { get; set; } = new RangeNode<int>(60, 10, 200);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Log Attack Starts", "Write one line per monster attack start to InspectorAttacks.jsonl (timing, melee shape, skill radius)")]
        public ToggleNode LogAttackStarts { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Max Attack Lines", "Most attack lines written per HUD session")]
        public RangeNode<int> MaxAttackLines { get; set; } = new RangeNode<int>(3000, 100, 20000);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Auto Catalog", "Automatically record every monster type, ground effect, area, player skill and buff/debuff the first time it is met (InspectorCatalog.jsonl). Remembered across sessions in InspectorSeen.json, so nothing is recorded twice")]
        public ToggleNode AutoCatalog { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Max New Per Scan", "Most new things recorded per half second; the rest wait for the next scan, so a crowded screen does not cause a hitch")]
        public RangeNode<int> MaxNewPerScan { get; set; } = new RangeNode<int>(3, 1, 20);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Build Log", "Write how your own skills, buffs and stats change during fights to BuildLog_<time>.jsonl (one file per HUD session). Read-only. Used to tune a CombatAgent profile")]
        public ToggleNode BuildLog { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Build Log Skills", "Start of the skill names to follow, separated by commas")]
        public TextNode BuildLogSkills { get; set; } = new TextNode("Sandblast, ShockAndAwe, Engage, Eviscerate, WhispersOfTheDamned, Shroud, Berserk, InfernalCry, WarBanner, RendingDash");

        [ConditionalDisplay(nameof(Enable), true)]
        [Menu("Max Build Log Lines", "Most lines written per HUD session")]
        public RangeNode<int> MaxBuildLogLines { get; set; } = new RangeNode<int>(150000, 1000, 1000000);

        [ConditionalDisplay(nameof(Enable), true)]
        [JsonIgnore]
        [Menu("Forget Recorded Things", "Clear InspectorSeen.json so everything is recorded again")]
        public ButtonNode ForgetSeen { get; set; } = new ButtonNode();
    }

    // Attack learning (step 1): watches monster attacks and ground effects, learns which ones hit
    // the player, how far they reach and how fast, and draws what it has learned. It never moves
    // the character.
    [Submenu(CollapsedByDefault = true)]
    public class LearningSettings
    {
        [Menu("Enable Learning", "Watch monster attacks and ground effects and learn which ones hit you. Saved to LearnedAttacks.json in the plugin folder")]
        public ToggleNode EnableLearning { get; set; } = new ToggleNode(true);

        [Menu("Treat Boss Attacks As Dangerous", "Every real attack of a boss (unique monsters and the area's bosses) counts as dangerous from the first time, before anything is learned, and so does hostile ground that appears while a boss is near. Movement, stance and idle skills are left out (Boss Utility Skills)")]
        public ToggleNode TreatBossAttacksAsDangerous { get; set; } = new ToggleNode(true);

        [Menu("Show Learned Zones", "Draw the learned area of attacks that are happening right now")]
        public ToggleNode ShowLearnedZones { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(ShowLearnedZones), true)]
        [Menu("Draw Only Learned Attacks", "Draw an attack only once it is learned as dangerous. Off = also draw boss attacks that are not known yet, as a guess. Changes only the drawing: CombatAgent still dodges them")]
        public ToggleNode DrawOnlyLearned { get; set; } = new ToggleNode(true);

        [Menu("Show Labels", "Write the attack name, hit rate, reach and hit time next to each circle")]
        public ToggleNode ShowLabels { get; set; } = new ToggleNode(true);

        [JsonIgnore]
        [Menu("Reset Learned Attacks", "Forget everything learned and delete the contents of LearnedAttacks.json")]
        public ButtonNode ResetLearnedAttacks { get; set; } = new ButtonNode();

        [Menu("More Settings", "Calibration. The defaults work for every character, nothing here has to be changed")]
        public ToggleNode MoreSettings { get; set; } = new(false);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Learn Ground Effects", "Also learn ground effects (pools, burning ground, markers), not only monster attacks")]
        public ToggleNode LearnGroundEffects { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Watch Range", "Grid units around the player in which monsters and effects are watched")]
        public RangeNode<int> WatchRange { get; set; } = new RangeNode<int>(80, 20, 200);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Hit Min Percent", "A drop of life + energy shield of at least this % of the pool (within 0.25 s) counts as a hit. Smaller drops (damage over time ticks) are ignored")]
        public RangeNode<float> HitMinPercent { get; set; } = new RangeNode<float>(3f, 0.5f, 20f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Attack Window (ms)", "How long after a monster starts an attack a hit can still be blamed on it")]
        public RangeNode<int> AttackWindowMs { get; set; } = new RangeNode<int>(2000, 300, 6000);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Effect Window (ms)", "How long after a ground effect appears a hit can still be blamed on it")]
        public RangeNode<int> EffectWindowMs { get; set; } = new RangeNode<int>(4000, 500, 15000);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Min Observations", "An attack is only treated as learned after it was seen this many times")]
        public RangeNode<int> MinObservations { get; set; } = new RangeNode<int>(5, 1, 50);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Min Hit Rate", "An attack is only drawn as dangerous if at least this share of its uses hit you")]
        public RangeNode<float> MinHitRate { get; set; } = new RangeNode<float>(0.3f, 0.05f, 1f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Boss Default Radius", "Grid units: area of a boss attack around where it aims, until its real area is learned")]
        public RangeNode<float> BossDefaultRadius { get; set; } = new RangeNode<float>(18f, 5f, 60f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Boss Timing", "Hit time of a boss attack as a share of its animation length, until its real hit time is learned (0.5 = halfway)")]
        public RangeNode<float> BossTimingFraction { get; set; } = new RangeNode<float>(0.5f, 0.1f, 1f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Boss Exclude Patterns", "Regex (case-insensitive) on the monster path: matching monsters are not treated as bosses. Default: rogue exiles")]
        public TextNode BossExcludePatterns { get; set; } = new TextNode("RogueExile");

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Boss Utility Skills", "Regex (case-insensitive) on the skill name: boss skills that are not attacks (movement, stance, idle)")]
        public TextNode BossUtilitySkills { get; set; } = new TextNode("^(Move|MoveForced|MoveToFormation|DoNothing|do_nothing|StrafeLeft|StrafeRight|StrafeRandom|MonsterPickup|Interaction)$|stance|formation|idle|taunt");

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Big Hit Instant Danger", "One clean hit that takes at least Big Hit Percent of your life + energy shield marks the attack dangerous right away, without waiting for Min Observations and 3 hits")]
        public ToggleNode BigHitInstantDanger { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Big Hit Percent", "Size of a single hit (% of life + energy shield) that counts as a big hit")]
        public RangeNode<float> BigHitPercent { get; set; } = new RangeNode<float>(25f, 5f, 100f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Show Still Learning", "Also draw a small thin circle for attacks that are not learned yet")]
        public ToggleNode ShowStillLearning { get; set; } = new ToggleNode(false);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Show Summary", "List the 10 attacks that hit you most, on screen")]
        public ToggleNode ShowSummary { get; set; } = new ToggleNode(false);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        public RangeNode<int> SummaryX { get; set; } = new RangeNode<int>(20, 0, 3840);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        public RangeNode<int> SummaryY { get; set; } = new RangeNode<int>(300, 0, 2160);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        public ColorNode DangerColor { get; set; } = new ColorNode(Color.FromArgb(255, 255, 40, 40));

        [ConditionalDisplay(nameof(MoreSettings), true)]
        public ColorNode LearningColor { get; set; } = new ColorNode(Color.FromArgb(120, 200, 200, 200));

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Watch Effect Patterns", "Regex (case-insensitive): only ground effects whose path matches are learned. The default covers monster attacks, monster mods, generic ground zones and strongboxes, so player skills of any class are left out. Add a folder here if a hazard from elsewhere should be learned. Empty = watch everything")]
        public TextNode WatchEffectPatterns { get; set; } = new TextNode("monsters_effects|monster_mods|/Monsters/|grd_Zones|Strongbox");

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Ignore Friendly Effects", "Skip ground effects the game marks as friendly (your own burning ground and similar). Effects are marked hostile by default, so this only removes ones that are clearly yours")]
        public ToggleNode IgnoreFriendlyEffects { get; set; } = new ToggleNode(true);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Ignore Effect Patterns", "Regex (case-insensitive): ground effects whose path matches are never learned, even if Watch Effect Patterns matches. A backup list: your Duelist/Werewolf skill effects, supports, cosmetics, sound and weather objects")]
        public TextNode IgnoreEffectPatterns { get; set; } = new TextNode("duelist_|werewolf_|/supports/|Microtransactions|AudioTools|weather_|/Terrain/");

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("DoT Min Percent", "Small life + energy shield drops adding up to this % of the pool within 1 s are blamed on the ground effects you are standing in (burning ground, pools)")]
        public RangeNode<float> DotMinPercent { get; set; } = new RangeNode<float>(1f, 0.3f, 10f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Max Entries", "Most attacks/effects kept in LearnedAttacks.json. Boss attacks and learned dangerous attacks are never deleted; harmless ones go first")]
        public RangeNode<int> MaxEntries { get; set; } = new RangeNode<int>(50000, 1000, 200000);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Harmless After Seen", "An attack counts as harmless after this many close sightings (you were within Harmless Near Distance when it landed) with (almost) no hits among them")]
        public RangeNode<int> HarmlessAfterSeen { get; set; } = new RangeNode<int>(15, 5, 100);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Harmless Near Distance", "Grid units: a miss only proves an attack harmless if you were this close to where it aimed (or to the monster)")]
        public RangeNode<float> HarmlessNearDistance { get; set; } = new RangeNode<float>(15f, 3f, 60f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Harmless Max Hit Rate", "Of the close sightings, at most this share may have hit you for the attack to be judged harmless")]
        public RangeNode<float> HarmlessMaxHitRate { get; set; } = new RangeNode<float>(0.03f, 0f, 0.2f);

        [ConditionalDisplay(nameof(MoreSettings), true)]
        [Menu("Undodgeable Below (ms)", "A dangerous attack whose damage lands sooner than this after it starts is marked too fast to dodge (not drawn, kept as counters only)")]
        public RangeNode<int> UndodgeableBelowMs { get; set; } = new RangeNode<int>(250, 50, 1000);
    }
}

public class EntityGroup
{
    public ContentNode<TextNode> PathTemplates { get; set; } = new ContentNode<TextNode>() { UseFlatItems = true, ItemFactory = () => new TextNode("^$") };
    public ColorNode CircleColor { get; set; } = new ColorNode(Color.Transparent);
    public RangeNode<float> BorderThickness { get; set; } = new RangeNode<float>(1, 0, 10);
    public ColorNode BorderColor { get; set; } = new ColorNode(Color.White);
    public RangeNode<float> CustomScale { get; set; } = new RangeNode<float>(1, 0, 10);
	public ToggleNode IgnoreBaseSize { get; set; } = new ToggleNode(false);
    public RangeNode<float> CustomSize { get; set; } = new RangeNode<float>(1, 0, 100);
    public RangeNode<int> BaseSizeOverride { get; set; } = new RangeNode<int>(0, 0, 2000);
    public ToggleNode IgnoreScale { get; set; } = new ToggleNode(false);
    public ToggleNode PlayAlert { get; set; } = new ToggleNode(false);
}