using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Feedback (GDD v5 §21, "Geri bildirim 21"): cleaning a lake answers at once. Every working purifier pours a visible
/// arc of clean water into the lake, each gained point of water quality rises as "+1", every tenth point sends a ring
/// over the water, and the dock sign shows quality, speed, time left or the one thing that is still missing. An open
/// polluted inlet bubbles brown. Cosmetic only: it never writes to the simulation.
/// </summary>
public sealed class EcoLakeStatus : MonoBehaviour
{
    private const float Goal = 70f, Near = 45f;
    private static readonly Color Dirt = new Color32(122, 92, 44, 230);
    private EcoRegion region;
    private WeaponWaterSource source;
    private EcoPollutionInlet inlet;
    private Text sign, inletSign;
    private string baseTitle = "";
    private bool troubled;
    private float last = -1f, sampled, sampledAt, rate, nextSample, nextDrop, nextSign;
    private int shownQuality;
    private Transform player;

    private float Radius => source != null && source.shoreRadius > 0f ? source.shoreRadius : 9f;

    private void Start()
    {
        source = transform.parent != null ? transform.parent.GetComponentInChildren<WeaponWaterSource>() : null;
        inlet = transform.parent != null ? transform.parent.GetComponentInChildren<EcoPollutionInlet>() : null;
        var dock = transform.parent != null ? transform.parent.Find("Dock") : null;
        sign = dock != null ? dock.GetComponentInChildren<Text>(true) : null;
        inletSign = inlet != null ? inlet.GetComponentInChildren<Text>(true) : null;
        if (sign != null) baseTitle = sign.text.Split('\n')[0];
    }

    private void Update()
    {
        float now = Time.time;
        if (region == null) region = EcoRegion.At(transform.position);
        if (region == null || Time.deltaTime <= 0f) return;
        if (player == null) { var p = FindFirstObjectByType<PlayerWeaponSystem>(); if (p != null) player = p.transform; }
        if (now >= nextSample) { nextSample = now + 0.5f; Sample(now); }
        if (now >= nextDrop) { nextDrop = now + 0.22f; Pour(); }
        DrawJets();
        if (now >= nextSign) { nextSign = now + 1f; Sign(); }
    }

    private bool PlayerNear => player != null && (player.position - transform.position).sqrMagnitude < Near * Near;

    private void Sample(float now)
    {
        float quality = 100f - region.waterPollution;
        if (region.waterPollution >= 30f) troubled = true;
        // The first reading, a loaded save or a rolled valley is not progress.
        if (last < 0f || Mathf.Abs(quality - last) > 2f)
        { last = sampled = quality; sampledAt = now; rate = 0f; shownQuality = Mathf.FloorToInt(quality + 0.01f); return; }
        // A jump within half a second (a crisis, a card) is shown but does not count as cleaning speed.
        if (Mathf.Abs(quality - last) > 0.5f) { sampled = quality; sampledAt = now; }
        last = quality;
        if (now - sampledAt >= 3f)
        {
            float measured = (quality - sampled) / (now - sampledAt) * 60f;
            rate = Mathf.Abs(rate) < 0.01f || rate * measured < 0f ? measured : Mathf.Lerp(rate, measured, 0.5f);
            sampled = quality; sampledAt = now;
        }
        if (!troubled) return;
        int whole = Mathf.FloorToInt(quality + 0.01f);
        // A small dead band, so a reading that hovers on a whole number does not blink +1/−1.
        if (whole > shownQuality) Gained(whole);
        else if (quality < shownQuality - 0.5f) { shownQuality = Mathf.CeilToInt(quality - 0.5f); Lost(); }
    }

    private void Gained(int whole)
    {
        int before = shownQuality; shownQuality = whole;
        if (PlayerNear) EcoFloatingText.Show(OutletOrCentre() + Vector3.up * 1.2f, "+" + (whole - before) + " su kalitesi · " + whole + "/100", EcoFloatingText.Plastic, 2f, 1.1f, 32f);
        bool ten = whole / 10 > before / 10, clean = before < 66 && whole >= 66, goal = before < Goal && whole >= Goal;
        if (!ten && !clean && !goal) return;
        for (int ring = 0; ring < 3; ring++) EcoLitterToss.Burst(transform.position + Vector3.up * 0.1f, EcoWorkFx.Splash, 30, 2.2f + ring * 1.6f, 0.26f, 1.1f);
        // Over the player, so the side panels never cover it.
        EcoFloatingText.Show((player != null ? player.position : transform.position) + Vector3.up * 2.6f, goal ? "HEDEF: SU KALİTESİ " + whole : clean ? "SU ARTIK TEMİZ" : "SU KALİTESİ " + whole,
            goal || clean ? EcoWorkFx.Clean : EcoFloatingText.Plastic, 3f, 1.4f, 44f);
        if (player != null && player.TryGetComponent<PlayerWeaponSystem>(out var weapons))
            weapons.ShowFeedback(goal ? region.regionName + " hedef su kalitesine ulaştı (" + whole + "/100)."
                : clean ? region.regionName + ": su artık temiz, balıklar geri dönecek."
                : region.regionName + " temizleniyor • Su kalitesi " + whole + "/100");
    }

    private void Lost()
    {
        if (PlayerNear) EcoFloatingText.Show(OutletOrCentre() + Vector3.up * 1.2f, "−1 su kalitesi · " + shownQuality + "/100", EcoBuildFx.Spend, 2f, 1.1f, 30f);
    }

    private bool Returns(EcoWaterNode n) => n != null && n.kind == EcoWaterNode.Kind.Purifier && n.Returning && n.SourceRegion == region;

    /// <summary>Where a purifier's clean water meets the lake: the point of the shore nearest to it.</summary>
    private Vector3 Outlet(Vector3 from)
    {
        var dir = from - transform.position; dir.y = 0f;
        return transform.position + (dir.sqrMagnitude > 0.01f ? dir.normalized : Vector3.forward) * Radius * 0.72f + Vector3.up * 0.08f;
    }

    private Vector3 OutletOrCentre()
    {
        foreach (var n in EcoWaterNode.Active) if (Returns(n)) return Outlet(n.transform.position);
        return transform.position;
    }

    private void Pour()
    {
        if (!PlayerNear) return;
        foreach (var n in EcoWaterNode.Active)
        {
            if (!Returns(n)) continue;
            var b = Outlet(n.transform.position) + Vector3.up * 0.15f;
            for (int i = 0; i < 4; i++)
                EcoLitterToss.Puff(b + Random.insideUnitSphere * 0.3f, new Vector3(Random.Range(-0.8f, 0.8f), Random.Range(1.2f, 2.2f), Random.Range(-0.8f, 0.8f)), 0.5f, Random.Range(0.16f, 0.28f), Color.white);
        }
        if (inlet == null || inlet.Remediated) return;
        var mouth = Outlet(inlet.transform.position);
        EcoLitterToss.Puff(mouth + Random.insideUnitSphere * 0.25f, Vector3.up * Random.Range(0.4f, 0.9f), 0.7f, Random.Range(0.16f, 0.3f), Dirt);
        EcoLitterToss.Burst(mouth, Dirt, 4, 0.5f, 0.15f, 0.6f);
    }

    // ------------------------------------------------------------------ jet and ripples

    private readonly Dictionary<EcoWaterNode, Jet> jets = new Dictionary<EcoWaterNode, Jet>();
    private sealed class Jet { public Transform root; public LineRenderer water; public LineRenderer[] rings; public float open; }
    private static Material jetMaterial;
    private static readonly List<EcoWaterNode> Gone = new List<EcoWaterNode>();

    private void DrawJets()
    {
        foreach (var n in EcoWaterNode.Active)
            if (Returns(n) && !jets.ContainsKey(n)) jets.Add(n, NewJet());
        foreach (var pair in jets)
        {
            var n = pair.Key; var jet = pair.Value;
            bool on = n != null && Returns(n);
            jet.open = Mathf.MoveTowards(jet.open, on ? 1f : 0f, Time.deltaTime * 2f);
            if (n == null || jet.open <= 0f && !on) { Gone.Add(n); continue; }
            Vector3 a = n.transform.position + Vector3.up * 1.5f, b = Outlet(n.transform.position);
            a += Vector3.ProjectOnPlane(b - a, Vector3.up).normalized * 1.2f;
            int count = jet.water.positionCount;
            for (int i = 0; i < count; i++)
            {
                float t = i / (count - 1f) * jet.open;
                var p = Vector3.Lerp(a, b, t) + Vector3.up * (4f * 1.3f * t * (1f - t));
                p.y += Mathf.Sin(Time.time * 14f - t * 18f) * 0.05f * t;
                jet.water.SetPosition(i, p);
            }
            jet.water.widthMultiplier = 0.2f + 0.03f * Mathf.Sin(Time.time * 11f);
            for (int k = 0; k < jet.rings.Length; k++)
            {
                float t = Mathf.Repeat(Time.time * 0.6f + k / (float)jet.rings.Length, 1f), radius = 0.2f + 1.7f * t;
                var ring = jet.rings[k];
                var color = new Color(0.85f, 0.97f, 1f, (1f - t) * 0.9f * jet.open);
                ring.startColor = ring.endColor = color; ring.widthMultiplier = 0.1f * (1f - t) + 0.02f;
                for (int i = 0; i < ring.positionCount; i++)
                {
                    float angle = i * Mathf.PI * 2f / ring.positionCount;
                    ring.SetPosition(i, b + new Vector3(Mathf.Cos(angle) * radius, 0.1f, Mathf.Sin(angle) * radius));
                }
            }
        }
        foreach (var n in Gone) { if (jets[n].root != null) Destroy(jets[n].root.gameObject); jets.Remove(n); }
        Gone.Clear();
    }

    private Jet NewJet()
    {
        if (jetMaterial == null) jetMaterial = new Material(Shader.Find("Sprites/Default")) { hideFlags = HideFlags.DontSave };
        var root = new GameObject("Lake return jet").transform; root.SetParent(transform, false);
        LineRenderer Line(string name, int points, bool loop)
        {
            var go = new GameObject(name); go.transform.SetParent(root, false);
            var line = go.AddComponent<LineRenderer>();
            line.sharedMaterial = jetMaterial; line.useWorldSpace = true; line.positionCount = points; line.loop = loop; line.numCapVertices = 3;
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; line.receiveShadows = false;
            return line;
        }
        var jet = new Jet { root = root, water = Line("Jet", 18, false), rings = new[] { Line("Ring", 24, true), Line("Ring", 24, true), Line("Ring", 24, true) } };
        jet.water.startColor = new Color(0.45f, 0.82f, 1f, 0.9f); jet.water.endColor = new Color(0.8f, 0.95f, 1f, 0.85f);
        return jet;
    }

    private void Sign()
    {
        if (inletSign != null && inlet != null && inlet.Remediated) inletSign.text = "GİRİŞ KAPATILDI\nGölün kalan suyu arıtılmalı";
        if (sign == null || !troubled) return;
        float quality = 100f - region.waterPollution;
        string text = baseTitle + "\nSu kalitesi " + quality.ToString("0") + "/100";
        if (Mathf.Abs(rate) >= 0.05f) text += (rate > 0f ? " ▲ " : " ▼ ") + Mathf.Abs(rate).ToString("0.0") + "/dk";
        string missing = NextStep(region);
        if (missing.Length > 0) text += "\n" + missing;
        else if (quality < Goal && rate > 0.05f) text += "\nTemizleniyor • hedefe ~" + Mathf.Max(1, Mathf.CeilToInt((Goal - quality) / rate)) + " dk";
        else text += quality < Goal ? "\nTemizleniyor" : "\nHedef tamam (" + Goal.ToString("0") + ")";
        if (sign.text != text) sign.text = text;
    }

    /// <summary>The first thing that still keeps the lake from being cleaned; empty when water is being treated.</summary>
    public static string NextStep(EcoRegion lake)
    {
        if (lake == null) return "";
        string e = EcoKeys.Tag(EcoKeys.Action.Interact);
        foreach (var i in FindObjectsByType<EcoPollutionInlet>(FindObjectsSortMode.None))
            if (EcoRegion.At(i.transform.position) == lake && !i.Remediated) return "Önce kirletici girişi kapat " + e + " • 10M + 5P";
        EcoWaterNode pump = null, purifier = null; bool piped = false, tank = false;
        foreach (var n in EcoWaterNode.Active)
        {
            if (n == null || !n.Operational || n.kind != EcoWaterNode.Kind.Intake || n.SourceRegion != lake || n.source == null) continue;
            if (pump == null) pump = n;
            foreach (var p in EcoWaterNode.Active)
                if (p != null && p.Operational && p.kind == EcoWaterNode.Kind.Purifier && EcoWaterGrid.AreConnected(n, p, EcoWaterNode.Fluid.Dirty))
                { if (!piped || p.returnToLake) { pump = n; purifier = p; } piped = true; }
        }
        if (pump == null) return Fix(Broken(EcoWaterNode.Kind.Intake, lake)) ?? "Kıyıya su pompası kur (borusuz, suyu kendi çeker)";
        if (purifier == null) return Fix(Broken(EcoWaterNode.Kind.Purifier, lake)) ?? "Pompadan arıtmaya kirli su borusu çek";
        foreach (var t in EcoWaterNode.Active)
            if (t != null && t.Operational && t.kind == EcoWaterNode.Kind.Tank && EcoWaterGrid.AreConnected(purifier, t, EcoWaterNode.Fluid.Clean)) tank = true;
        bool dark = !Powered(pump) && pump.Space > 1f || !Powered(purifier) && purifier.dirtyWater > 1f;
        if (dark && Fix(BrokenPower(pump.transform.position)) is string repair) return repair;
        if (!Powered(pump) && !Powered(purifier) && !purifier.Returning) return "Pompaya ve arıtmaya elektrik ver";
        if (!purifier.returnToLake) return "Arıtmada göle dönüşü aç " + e;
        if (!Powered(pump) && pump.Space > 1f) return "Pompaya elektrik ver";
        if (!Powered(purifier) && purifier.dirtyWater > 1f) return "Arıtmaya elektrik ver";
        if (!tank) return Fix(Broken(EcoWaterNode.Kind.Tank, lake)) ?? "Arıtmadan depoya temiz su borusu çek";
        return "";
    }

    private static string Fix(EcoStructure s) => s == null ? null : "Bozuk tesisi " + EcoKeys.Tag(EcoKeys.Action.Toggle) + " ile tamir et: " + EcoBuildingCatalog.Entries[EcoBuildingCatalog.Find(s.buildingId)].Name;
    /// <summary>A water building of this kind that stands by the lake but has been knocked out.</summary>
    public static EcoStructure Broken(EcoWaterNode.Kind kind, EcoRegion lake)
    {
        foreach (var n in EcoWaterNode.Active)
            if (n != null && n.kind == kind && n.TryGetComponent<EcoStructure>(out var s) && s.integrity <= 0f && EcoBuildingCatalog.Find(s.buildingId) >= 0
                && (n.SourceRegion == lake || EcoRegion.At(n.transform.position) == lake || Vector3.Distance(n.transform.position, lake.transform.position) < 45f)) return s;
        return null;
    }
    private static EcoStructure BrokenPower(Vector3 near)
    {
        foreach (var s in EcoStructure.Active)
            if (s != null && s.playerBuilt && s.integrity <= 0f && (s.buildingId == "solar" || s.buildingId == "wind" || s.buildingId == "battery" || s.buildingId == "hydro")
                && Vector3.Distance(s.transform.position, near) < 45f) return s;
        return null;
    }

    private static bool Powered(EcoWaterNode n) => n.TryGetComponent<EcoPowerNode>(out var power) && power.DeliveredPower > 0f;
}
