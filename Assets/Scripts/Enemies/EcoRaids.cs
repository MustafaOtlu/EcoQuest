using System.Collections.Generic;
using System.Linq;
using UnityEngine;

/// <summary>
/// Enemy raids on the player's buildings (GDD v5 §21, "Geri bildirim 22"). Each species has its own prey, and a raid is
/// never silent: a message names the building when the creature sets out for it, and a marker points there (from the
/// screen edge when it is out of view) with its remaining integrity until the raid is over. Off in the training valley.
/// </summary>
public sealed class EcoRaids : MonoBehaviour
{
    private sealed class Raid { public EcoStructure structure; public float until, hitAt = -10f; }
    private const float Quiet = 25f;
    private static EcoRaids current;
    private static readonly List<Raid> raids = new List<Raid>();
    private static readonly Dictionary<EcoStructure, float> announced = new Dictionary<EcoStructure, float>();
    private GUIStyle style;
    private readonly List<Rect> drawn = new List<Rect>();
    private PlayerWeaponSystem player;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() { current = null; raids.Clear(); announced.Clear(); }

    public static bool Active => EcoRun.Current != null && EcoRun.Current.Active && !EcoRun.Current.Ended && !EcoRun.Current.State.training;
    /// <summary>Hits on buildings are weakened so a lone raider needs about a minute: enough to come back and stop it.</summary>
    public static float DamageScale => Active ? 0.35f * EcoRun.EnemyFactor : 1f;

    public static bool Prefers(EnemyBrain.Species species, EcoStructure structure)
    {
        if (structure == null || !structure.playerBuilt) return false;
        string id = structure.buildingId;
        return species switch
        {
            EnemyBrain.Species.Tin => id == "solar" || id == "recycling",
            EnemyBrain.Species.Smoke => id == "solar",
            EnemyBrain.Species.Slime => id == "intake" || id == "purifier",
            EnemyBrain.Species.Flame => id == "battery" || id == "charger",
            EnemyBrain.Species.Acid => id == "farm" || id == "tank",
            _ => false
        };
    }

    public static EcoStructure PreyIn(EcoRegion region, EnemyBrain.Species species)
    {
        var prey = EcoStructure.Active.Where(s => s != null && s.integrity > 0f && Prefers(species, s) && EcoRegion.At(s.transform.position) == region).ToArray();
        return prey.Length == 0 ? null : prey[Random.Range(0, prey.Length)];
    }

    /// <summary>A creature is on its way to this target (or has just hit it).</summary>
    public static void Report(MonoBehaviour target, bool hit)
    {
        var structure = target != null ? target.GetComponentInParent<EcoStructure>() : null;
        if (structure == null || !structure.playerBuilt) return;
        if (current == null) current = new GameObject("Eco raids").AddComponent<EcoRaids>();
        var raid = raids.Find(r => r.structure == structure);
        if (raid == null) raids.Add(raid = new Raid { structure = structure });
        raid.until = Mathf.Max(raid.until, Time.time + (hit ? 7f : 2f));
        if (hit) raid.hitAt = Time.time;
        if (announced.TryGetValue(structure, out float last) && Time.time - last < Quiet) return;
        announced[structure] = Time.time;
        EcoSound.Play("event.raid"); EcoSound.Duck();
        if (current.player == null) current.player = FindFirstObjectByType<PlayerWeaponSystem>();
        if (current.player != null) current.player.ShowFeedback("TESİSE SALDIRI • " + NameOf(structure) + " hedefte. Düşmanı durdur.");
    }

    private static string NameOf(EcoStructure structure)
    {
        int index = EcoBuildingCatalog.Find(structure.buildingId);
        return index >= 0 ? EcoBuildingCatalog.Entries[index].Name : "Tesis";
    }

    private void OnDestroy() { if (current == this) { current = null; raids.Clear(); announced.Clear(); } }

    private void Update()
    {
        for (int i = raids.Count - 1; i >= 0; i--)
        {
            var raid = raids[i];
            if (raid.structure == null) { raids.RemoveAt(i); continue; }
            if (raid.structure.integrity <= 0f)
            {
                if (player != null) player.ShowFeedback(NameOf(raid.structure) + " bozuldu ve durdu. Yanına git, " + EcoKeys.Tag(EcoKeys.Action.Toggle) + " ile tamir et.");
                raids.RemoveAt(i); continue;
            }
            if (Time.time > raid.until) raids.RemoveAt(i);
        }
    }

    private void OnGUI()
    {
        if (raids.Count == 0 || Event.current.type != EventType.Repaint || EcoUIFlow.WorldBlocked) return;
        var cam = Camera.main;
        if (cam == null) return;
        float scale = Screen.height / 1080f;
        if (style == null)
        {
            style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, wordWrap = false };
            style.normal.textColor = Color.white;
        }
        style.fontSize = Mathf.Max(11, Mathf.RoundToInt(22 * scale));
        var old = GUI.color;
        drawn.Clear();
        foreach (var raid in raids)
        {
            if (raid.structure == null) continue;
            Vector3 at = raid.structure.transform.position;
            Vector3 p = cam.WorldToScreenPoint(at + Vector3.up * 3f);
            if (p.z < 0f) { p.x = Screen.width - p.x; p.y = Screen.height - p.y; }
            Vector2 raw = new Vector2(p.x, Screen.height - p.y);
            float far = player != null ? Vector3.Distance(player.transform.position, at) : 0f;
            string text = "! " + NameOf(raid.structure) + " %" + raid.structure.integrity.ToString("0") + (far > 12f ? " · " + far.ToString("0") + " m" : "");
            float h = 40f * scale, w = style.CalcSize(new GUIContent("← " + text)).x + 28f * scale;
            Vector2 shown = new Vector2(Mathf.Clamp(raw.x, w * 0.5f + 385f * scale, Screen.width - w * 0.5f - 435f * scale),
                Mathf.Clamp(raw.y, 150f * scale, Screen.height - 210f * scale));
            bool off = p.z < 0f || (raw - shown).sqrMagnitude > 4f;
            string arrow = !off ? "" : Mathf.Abs(raw.x - shown.x) >= Mathf.Abs(raw.y - shown.y) ? (raw.x < shown.x ? "← " : "→ ") : (raw.y < shown.y ? "↑ " : "↓ ");
            // Markers of neighbouring buildings stack instead of covering each other.
            var rect = new Rect(shown.x - w * 0.5f, shown.y - h * 0.5f, w, h);
            float step = (h + 6f * scale) * (shown.y > Screen.height * 0.5f ? -1f : 1f);
            for (int tries = 0; tries < 12 && drawn.Exists(d => d.Overlaps(rect)); tries++) rect.y += step;
            drawn.Add(rect);
            bool hot = Time.time - raid.hitAt < 0.6f;
            GUI.color = new Color(0.12f, 0.05f, 0.04f, 0.78f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = new Color(1f, 0.45f, 0.2f, 1f);
            GUI.DrawTexture(new Rect(rect.x, rect.yMax - 5f * scale, w * raid.structure.integrity / 100f, 5f * scale), Texture2D.whiteTexture);
            GUI.color = hot ? Color.white : new Color(1f, 0.72f, 0.4f, 0.75f + 0.25f * Mathf.Sin(Time.unscaledTime * 6f));
            GUI.Label(rect, arrow + text, style);
        }
        GUI.color = old;
    }
}
