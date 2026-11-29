using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

// How each cue behaves, and the sounds that follow a state rather than an event: machines, fires, thunder, the low-energy
// heartbeat, panels opening and buttons being clicked. Lives next to EcoSound.
public sealed class EcoSoundscape : MonoBehaviour
{
    private struct Hum { public string cue; public int owner; public Transform at; public float volume; }

    private readonly List<Hum> hums = new List<Hum>();
    private readonly List<RaycastResult> under = new List<RaycastResult>();
    private PlayerWeaponSystem weapons;
    private PlayerVitals vitals;
    private float nextScan, nextThunder, nextBeat, quietUntil;
    private object lastPanel;
    private bool lastPaused;
    private PointerEventData pointer;

    internal static void RegisterCues()
    {
        // Tools
        Add("tool.water", 0.4f, loops: true); Add("tool.collect", 0.3f, loops: true); Add("tool.blow", 0.34f, loops: true);
        Add("tool.recycle", 0.3f, loops: true); Add("tool.fill", 0.45f, loops: true);
        Add("tool.select", 0.5f, 1); Add("tool.holster", 0.45f, 1); Add("tool.mode", 0.45f, 1); Add("tool.light", 0.5f, 1);
        Add("tool.empty", 0.35f, 1, gap: 1.5f, priority: 2); Add("tool.jam", 0.6f, 1, priority: 3); Add("tool.flush", 0.6f, 1);
        Add("tool.seed", 0.6f, 2); Add("tool.iron", 0.6f, 2, priority: 2); Add("tool.pop", 0.5f, 3); Add("tool.recycled", 0.5f, 2);
        Add("scan.pulse", 0.35f, 1, gap: 0.85f); Add("scan.found", 0.6f, 1, spread: 0f, priority: 3);
        // Hits: a wrong mode must never sound like a right one.
        Add("hit.good", 0.4f, 2, gap: 0.2f, priority: 2); Add("hit.steam", 0.45f, 2, gap: 0.25f, priority: 2); Add("hit.bad", 0.3f, 1, gap: 0.5f, spread: 0.02f);
        Add("hit.iron", 0.6f, 3, priority: 2); Add("hit.tin", 0.6f, 2, priority: 3); Add("hit.ground", 0.4f, 2); Add("hit.acid", 0.45f, 2); Add("hit.ember", 0.45f, 2);
        // Player
        Add("foot.soil", 0.2f, 2, spread: 0.1f, priority: 0); Add("foot.stone", 0.17f, 2, spread: 0.1f, priority: 0); Add("foot.snow", 0.22f, 2, spread: 0.1f, priority: 0);
        Add("foot.land", 0.4f, 1); Add("player.low", 0.5f, 1, spread: 0f, priority: 4); Add("player.down", 0.6f, 1, priority: 5); Add("player.up", 0.5f, 1, priority: 3);
        Add("plant.sow", 0.5f, 2); Add("plant.grow", 0.22f, 1, gap: 0.8f); Add("plant.harvest", 0.55f, 2); Add("plant.fertilize", 0.5f, 1);
        Add("water.splash", 0.45f, 3); Add("fish.cast", 0.35f, 1); Add("fish.bite", 0.7f, 1, priority: 3);
        // Creatures
        foreach (var kind in Kinds)
        {
            Add("enemy." + kind + ".alert", 0.55f, 2, gap: 1.2f, range: 26f, priority: 3); Add("enemy." + kind + ".attack", 0.5f, 2, gap: 0.15f, range: 26f, priority: 3);
            Add("enemy." + kind + ".hurt", 0.4f, 2, gap: 0.35f, range: 24f); Add("enemy." + kind + ".die", 0.65f, 2, range: 28f, priority: 3);
        }
        Add("enemy.stun", 0.45f, 1, priority: 3); Add("boss.roar", 0.8f, 1, gap: 1.5f, range: 60f, priority: 4);
        // Building and machines
        Add("build.place", 0.6f, 2, priority: 2); Add("build.lay", 0.5f, 2); Add("build.remove", 0.5f, 2); Add("build.repair", 0.6f, 1, priority: 2);
        Add("build.upgrade", 0.6f, 1, priority: 2); Add("build.filter", 0.6f, 1); Add("build.load", 0.4f, 1);
        Add("build.hit", 0.5f, 2, gap: 0.3f, range: 45f, priority: 3); Add("build.broken", 0.8f, 2, range: 70f, priority: 4);
        foreach (var id in new[] { "wind", "pump", "purifier", "recycling", "hydro", "charger" }) Add("fac." + id, 0.22f, 2, range: 16f, loops: true);
        Add("fac.factory", 0.22f, 2, range: 24f, loops: true); Add("car.engine", 0.16f, 2, range: 15f, loops: true);
        // World
        Add("amb.fire", 0.5f, 3, range: 24f, loops: true, bus: EcoSound.Bus.Ambient);
        Add("world.bird", 0.3f, 2, range: 30f, priority: 0, spread: 0.12f, bus: EcoSound.Bus.Ambient); Add("world.frog", 0.25f, 2, range: 30f, priority: 0, spread: 0.1f, bus: EcoSound.Bus.Ambient);
        Add("weather.thunder", 0.6f, 1, priority: 2, spread: 0.12f, bus: EcoSound.Bus.Ambient);
        Add("litter.metal", 0.35f, 2, range: 18f); Add("litter.plastic", 0.35f, 2, range: 18f);
        // Interface and big moments also play over the pause screen.
        var ui = EcoSound.Bus.Interface;
        Add("ui.click", 0.45f, 2, spread: 0.02f, bus: ui); Add("ui.open", 0.45f, 1, gap: 0.2f, bus: ui); Add("ui.close", 0.4f, 1, gap: 0.2f, bus: ui);
        Add("ui.notice", 0.2f, 1, gap: 0.5f, priority: 0, bus: ui); Add("ui.save", 0.35f, 1, gap: 1f, spread: 0f, bus: ui);
        Add("market.buy", 0.6f, 1, bus: ui); Add("market.fail", 0.4f, 1, gap: 0.2f, bus: ui);
        Add("title.suck", 0.5f, 1, bus: ui); Add("title.pop", 0.6f, 1, bus: ui); Add("title.land", 0.5f, 1, bus: ui);
        foreach (var id in new[] { "done", "goal", "right", "win", "lose" }) Add("event." + id, 0.6f, 1, gap: 0.5f, spread: 0f, priority: 5, paused: true);
        Add("event.alarm", 0.5f, 1, spread: 0f, priority: 5, paused: true); Add("event.raid", 0.4f, 1, gap: 2f, spread: 0f, priority: 5); Add("finale.phase", 0.7f, 1, spread: 0f, priority: 5);
        // Generated stand-ins, should a recording ever be missing.
        Add("player.hurt", 0.6f, 2, gap: 0.25f, priority: 3, bus: EcoSound.Bus.Effects);
    }

    private static readonly string[] Kinds = { "tin", "flame", "acid", "slime", "smoke" };

    /// <summary>Cue of a creature. Written out: ToLower on an enum name breaks under a Turkish locale ("Tin" → "tın").</summary>
    public static string Creature(EnemyBrain.Species species, string what) => "enemy." + Kinds[(int)species] + "." + what;

    private static void Add(string id, float volume, int voices = 2, float gap = 0.05f, float range = 32f, int priority = 1, float spread = 0.06f,
        bool loops = false, bool paused = false, EcoSound.Bus bus = EcoSound.Bus.Effects)
    {
        EcoSound.Register(id, new EcoSound.Cue { volume = volume, maxVoices = loops && voices < 2 ? 2 : voices, minGap = gap, range = range, priority = priority,
            pitchSpread = loops ? 0f : spread, whilePaused = paused, bus = bus });
    }

    /// <summary>The sound of a shot landing.</summary>
    internal static string Impact(WeaponProjectileVisual.Shot shot) => shot == WeaponProjectileVisual.Shot.Acid ? "hit.acid"
        : shot == WeaponProjectileVisual.Shot.Ember ? "hit.ember" : shot == WeaponProjectileVisual.Shot.Iron || shot == WeaponProjectileVisual.Shot.Rivet ? "hit.ground" : "hit.bad";

    /// <summary>A step on whatever is under the feet.</summary>
    public static string Step(Vector3 feet)
    {
        if (!Physics.Raycast(feet + Vector3.up * 0.5f, Vector3.down, out var hit, 1.5f, ~(1 << 2), QueryTriggerInteraction.Ignore)) return "foot.soil";
        var ground = hit.collider.GetComponentInParent<EcoGround>();
        if (ground == null) return EcoGround.IsSoil(hit.collider) ? "foot.soil" : "foot.stone";
        return ground.surface == EcoGround.Surface.Soil ? "foot.soil" : ground.surface == EcoGround.Surface.Rock ? "foot.snow" : "foot.stone";
    }

    private void Start() { quietUntil = Time.unscaledTime + 1f; nextThunder = Time.time + 12f; lastPaused = PlayerController.Paused; }

    private void Update()
    {
        Interface();
        if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.75f; Scan(); }
        if (PlayerController.Paused) return;
        foreach (var h in hums) if (h.at != null) EcoSound.Hold(h.cue, h.owner, h.at.position, h.volume);
        if (weapons != null && weapons.ChargingStation != null)
            EcoSound.Hold("fac.charger", weapons.GetInstanceID(), weapons.ChargingStation.transform.position, 1.8f, 1.15f);
        var clock = EcoWorldClock.Current;
        if (Time.time >= nextThunder)
        {
            nextThunder = Time.time + Random.Range(14f, 34f);
            if (clock != null && clock.RainIntensity > 0.65f) EcoSound.Play("weather.thunder", Random.Range(0.5f, 1f));
        }
        if (vitals != null && !vitals.IsRecovering && vitals.Energy > 0f && vitals.Energy < vitals.maximumEnergy * 0.3f && Time.time >= nextBeat)
        {
            float left = vitals.Energy / (vitals.maximumEnergy * 0.3f);
            nextBeat = Time.time + Mathf.Lerp(0.75f, 1.2f, left);
            EcoSound.Play("player.low", Mathf.Lerp(1f, 0.5f, left));
        }
    }

    private void Interface()
    {
        var panel = EcoUIFlow.ActivePanel; bool paused = PlayerController.Paused;
        bool quiet = Time.unscaledTime < quietUntil || EcoTitleMenu.Active;
        if (!ReferenceEquals(panel, lastPanel))
        {
            var shown = panel ?? lastPanel;
            if (!quiet && !(shown is EcoTransformationMoment)) EcoSound.Play(panel != null ? "ui.open" : "ui.close");
        }
        else if (paused != lastPaused && !quiet) EcoSound.Play(paused ? "ui.open" : "ui.close");
        lastPanel = panel; lastPaused = paused;

        var mouse = Mouse.current; var events = EventSystem.current;
        if (mouse == null || events == null || !mouse.leftButton.wasPressedThisFrame) return;
        if (pointer == null) pointer = new PointerEventData(events);
        pointer.position = mouse.position.ReadValue();
        under.Clear(); events.RaycastAll(pointer, under);
        if (under.Count == 0) return;
        var button = under[0].gameObject.GetComponentInParent<Button>();
        if (button != null && button.IsInteractable()) EcoSound.Play("ui.click");
    }

    private void Scan()
    {
        hums.Clear();
        if (weapons == null) weapons = FindFirstObjectByType<PlayerWeaponSystem>();
        if (vitals == null) vitals = FindFirstObjectByType<PlayerVitals>();
        if (weapons == null) return;
        Vector3 me = weapons.transform.position;
        var clock = EcoWorldClock.Current;
        foreach (var s in EcoStructure.Active)
        {
            if (s == null || s.integrity <= 0f || (s.transform.position - me).sqrMagnitude > 20f * 20f) continue;
            string cue = s.buildingId == "wind" ? "fac.wind" : s.buildingId == "hydro" ? "fac.hydro" : s.buildingId == "intake" ? "fac.pump"
                : s.buildingId == "purifier" ? "fac.purifier" : s.buildingId == "recycling" ? "fac.recycling" : null;
            if (cue == null || !s.TryGetComponent<EcoPowerNode>(out var node)) continue;
            bool runs = cue == "fac.wind" || cue == "fac.hydro" ? clock != null && node.Operational && node.Generation(clock) > 0.01f : node.DeliveredPower > 0f;
            if (runs) hums.Add(new Hum { cue = cue, owner = s.GetInstanceID(), at = s.transform, volume = 1f });
        }
        foreach (var f in FindObjectsByType<EcoFactory>(FindObjectsSortMode.None))
            if ((f.transform.position - me).sqrMagnitude < 28f * 28f) hums.Add(new Hum { cue = "fac.factory", owner = f.GetInstanceID(), at = f.transform, volume = 1f });
        foreach (var f in FindObjectsByType<EcoFire>(FindObjectsSortMode.None))
            if (f.Burning && (f.transform.position - me).sqrMagnitude < 28f * 28f)
                hums.Add(new Hum { cue = "amb.fire", owner = f.GetInstanceID(), at = f.transform, volume = Mathf.Lerp(0.4f, 1f, f.intensity) });
    }
}
