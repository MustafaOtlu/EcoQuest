using System.Collections.Generic;
using System.Linq;
using UnityEngine;

public sealed class EcoStructure : MonoBehaviour
{
    internal static readonly HashSet<EcoStructure> Active = new HashSet<EcoStructure>();
    public string buildingId;
    public bool playerBuilt;
    // Feedback (GDD v5 §21, "Geri bildirim 13"): a structure placed by mistake can be taken back in full for a short
    // while (Time.time when the player placed it; -1 for loaded or scene structures, which refund half as before).
    [System.NonSerialized] public float builtAt = -1f;
    public const float FullRefundSeconds = 30f;
    public bool FreshlyBuilt => playerBuilt && builtAt >= 0f && Time.time - builtAt < FullRefundSeconds;
    /// <summary>What dismantling gives back now: everything while freshly built, otherwise half (GDD §9).</summary>
    public bool RefundOf(out int metal, out int plastic)
    {
        metal = plastic = 0;
        int index = EcoBuildingCatalog.Find(buildingId);
        if (index < 0) return false;
        var entry = EcoBuildingCatalog.Entries[index];
        bool full = FreshlyBuilt;
        metal = full ? entry.Metal : entry.Metal / 2; plastic = full ? entry.Plastic : entry.Plastic / 2;
        return full;
    }
    [Range(0f, 100f)] public float integrity = 100f;
    [Range(1, 3)] public int tier = 1;
    // GDD §9: production/storage facilities have three tiers. Tier 2 needs two completed projects and the base cost
    // again; tier 3 needs four projects and twice the base cost. Capacity/throughput is 1× / 1.5× / 2×; the cost per
    // unit processed stays the same, so a faster pump also draws more power.
    public bool SupportsUpgrade => buildingId == "recycling" || buildingId == "intake" || buildingId == "purifier" || buildingId == "tank" || buildingId == "battery";
    public int NextUpgradeProjects => !SupportsUpgrade || tier >= 3 ? 0 : tier == 1 ? 2 : 4;
    public static float TierScale(int t) => 1f + 0.5f * (Mathf.Clamp(t, 1, 3) - 1);
    public string UpgradeHint
    {
        get
        {
            if (!SupportsUpgrade) return "";
            if (tier >= 3) return "En yüksek kademe";
            int index = EcoBuildingCatalog.Find(buildingId); var entry = EcoBuildingCatalog.Entries[index];
            return EcoKeys.Tag(EcoKeys.Action.Upgrade) + " Kademe " + (tier + 1) + " (×" + TierScale(tier + 1).ToString("0.#") + ") • " + NextUpgradeProjects + " proje • "
                + entry.Metal * tier + "M / " + entry.Plastic * tier + "P";
        }
    }
    private EcoPowerNode power;
    private void Awake() => power = GetComponent<EcoPowerNode>();
    private void OnEnable() { Active.Add(this); EcoNavigation.MarkDirty(); }
    private void OnDisable() { Active.Remove(this); EcoNavigation.MarkDirty(); }
    private void Update() => SimulateEcology(Time.deltaTime);
    public void SimulateEcology(float seconds)
    {
        if (!isActiveAndEnabled || !EcoRegion.Valid(seconds) || !playerBuilt || integrity <= 0 || (buildingId != "wind" && buildingId != "recycling")) return;
        var region = EcoRegion.At(transform.position);
        if (region == null || !region.sensitiveHabitat) return;
        region.vegetation = Mathf.Max(0, region.vegetation - seconds * 0.0005f);
        region.AddPollution(0, 0, seconds * 0.015f, 0);
    }
    public void ReceiveDamage(float amount)
    {
        if (amount <= 0 || float.IsNaN(amount) || float.IsInfinity(amount)) return;
        bool worked = integrity > 0f;
        integrity = Mathf.Max(0, integrity - amount);
        if (worked && integrity <= 0f) { EcoSound.Play("build.broken", transform.position); EcoSound.Duck(0.5f, 1.2f); }
        if (power != null) power.condition = integrity / 100f;
    }
    /// <summary>GDD §9: missing integrity × 25 % of the base materials, rounded up; the run's difficulty scales it.</summary>
    public void RepairCost(out int metal, out int plastic)
    {
        metal = plastic = 0;
        int index = EcoBuildingCatalog.Find(buildingId);
        if (index < 0 || integrity >= 100f) return;
        var entry = EcoBuildingCatalog.Entries[index];
        float share = (100f - integrity) / 100f * 0.25f * EcoRun.RepairFactor;
        metal = Mathf.CeilToInt(entry.Metal * share); plastic = Mathf.CeilToInt(entry.Plastic * share);
    }
    public string RepairHint
    {
        get
        {
            RepairCost(out int metal, out int plastic);
            return EcoKeys.Tag(EcoKeys.Action.Toggle) + " Tamir • Sağlamlık %" + integrity.ToString("0") + (metal + plastic > 0 ? " • " + metal + "M / " + plastic + "P" : "");
        }
    }
    /// <summary>What a damaged structure says about itself outside build mode; empty while it is sound.</summary>
    public string DamageLine
    {
        get
        {
            if (integrity >= 99.5f || EcoBuildingCatalog.Find(buildingId) < 0) return "";
            RepairCost(out int metal, out int plastic);
            return "\n" + (integrity <= 0f ? "BOZUK, çalışmıyor" : "Hasarlı • Sağlamlık %" + integrity.ToString("0"))
                + "\n" + EcoKeys.Tag(EcoKeys.Action.Toggle) + " Tamir et • " + metal + " metal, " + plastic + " plastik";
        }
    }
    /// <summary>Why a broken structure refuses a pipe or a cable, with what to do about it.</summary>
    public string BrokenReason
    {
        get
        {
            RepairCost(out int metal, out int plastic);
            return EcoBuildingCatalog.Entries[EcoBuildingCatalog.Find(buildingId)].Name + " bozuk. Önce tamir et: üstüne gel, "
                + EcoKeys.Tag(EcoKeys.Action.Toggle) + " (" + metal + " metal, " + plastic + " plastik).";
        }
    }
    public const float RepairReach = 5f;
    /// <summary>[T] outside build mode: the structure under the cursor when it needs it, otherwise the worst one in reach.</summary>
    public static bool RepairNearby(PlayerWeaponSystem owner, EcoStructure aimed)
    {
        if (owner == null || !owner.CanOperate) return false;
        float Gap(EcoStructure s)
        {
            var body = s.GetComponentInChildren<Collider>();
            return Vector3.Distance(owner.transform.position, body != null ? body.bounds.ClosestPoint(owner.transform.position) : s.transform.position);
        }
        EcoStructure best = null;
        if (aimed != null && aimed.integrity < 99.5f && Gap(aimed) <= RepairReach) best = aimed;
        else
            foreach (var s in Active)
                if (s != null && s.integrity < 99.5f && EcoBuildingCatalog.Find(s.buildingId) >= 0 && Gap(s) <= RepairReach && (best == null || s.integrity < best.integrity)) best = s;
        if (best == null) { owner.ShowFeedback("Yakında tamir gereken yapı yok."); return false; }
        return best.Repair(owner);
    }
    public bool Repair(PlayerWeaponSystem owner)
    {
        int index = EcoBuildingCatalog.Find(buildingId);
        if (owner == null || index < 0) return false;
        if (integrity >= 100f) { owner.ShowFeedback("Bu yapı sağlam, tamir gerekmiyor."); return false; }
        var entry = EcoBuildingCatalog.Entries[index];
        RepairCost(out int metal, out int plastic);
        if (!owner.TrySpendMaterials(metal, plastic)) { owner.ShowFeedback("Tamir için " + metal + " metal ve " + plastic + " plastik gerekiyor."); return false; }
        integrity = 100;
        EcoSound.Play("build.repair", transform.position);
        EcoWorkFx.Sparkle(transform.position + Vector3.up * 1.6f, EcoWorkFx.Gold, 18);
        EcoFloatingText.Show(transform.position + Vector3.up * 2.6f, "TAMİR EDİLDİ", EcoWorkFx.Clean, 2f, 1f, 36f);
        if (power != null) power.condition = 1;
        owner.ShowFeedback(entry.Name + " onarıldı."); return true;
    }
    public void RestoreTier()
    {
        if (tier >= 3) return;
        tier++;
        ApplyTierScale(tier - 1, tier);
    }
    private void ApplyTierScale(int from, int to)
    {
        float k = TierScale(to) / TierScale(from);
        if (TryGetComponent<EcoWaterNode>(out var water)) { water.capacity *= k; water.litresPerSecond *= k; }
        if (TryGetComponent<EcoRecyclingFacility>(out var recycler)) { recycler.unitsPerSecond *= k; recycler.storageCapacity = Mathf.RoundToInt(recycler.storageCapacity * k); }
        if (buildingId == "battery" && power != null) { power.capacity *= k; power.batteryRate *= k; }
    }
    public bool Upgrade(PlayerWeaponSystem owner)
    {
        if (owner == null || !owner.CanOperate || NextUpgradeProjects == 0) return false;
        int done = EcoProjects.Current != null ? EcoProjects.Current.CompletedCount : 0;
        if (done < NextUpgradeProjects) { owner.ShowFeedback("Kademe " + (tier + 1) + " için " + NextUpgradeProjects + " tamamlanmış proje gerekiyor (" + done + "/" + NextUpgradeProjects + ")."); return false; }
        if (integrity < 100) { owner.ShowFeedback("Geliştirmeden önce yapıyı tamir et."); return false; }
        var entry = EcoBuildingCatalog.Entries[EcoBuildingCatalog.Find(buildingId)];
        if (!owner.TrySpendMaterials(entry.Metal * tier, entry.Plastic * tier)) { owner.ShowFeedback("Geliştirme malzemesi yetersiz."); return false; }
        tier++;
        ApplyTierScale(tier - 1, tier);
        EcoSound.Play("build.upgrade", transform.position);
        owner.ShowFeedback(entry.Name + " kademe " + tier + " oldu • kapasite ×" + TierScale(tier).ToString("0.#") + "."); return true;
    }
    public bool Dismantle(PlayerWeaponSystem owner)
    {
        int index = EcoBuildingCatalog.Find(buildingId);
        if (owner == null || !owner.CanOperate || !playerBuilt || index < 0) return false;
        if (TryGetComponent<EcoFarm>(out var farm) && farm.HasCrops) { owner.ShowFeedback("Tarlayı sökmeden önce bitkileri hasat et veya kuruyanları gübreye dönüştür."); return false; }
        bool full = RefundOf(out int metal, out int plastic); // GDD §9: 50 % of the base cost; all of it just after placing
        playerBuilt = false; // A second request in the same frame cannot refund twice.
        var entry = EcoBuildingCatalog.Entries[index];
        if (TryGetComponent<EcoRecyclingFacility>(out var recycler)) recycler.RecoverContents(owner);
        owner.ReturnMaterials(metal, plastic);
        EcoBuildFx.Dismantled(gameObject, entry.Footprint, metal, plastic);
        gameObject.SetActive(false); Destroy(gameObject);
        owner.ShowFeedback(entry.Name + " söküldü • " + (full ? "Malzemenin tamamı geri alındı." : "Malzemenin yarısı geri alındı.")); return true;
    }
    private void OnDestroy()
    {
        if (power != null)
            foreach (var cable in EcoPowerCable.Active.ToArray())
                if (cable != null && (cable.a == power || cable.b == power)) Destroy(cable.gameObject);
        var water = GetComponent<EcoWaterNode>();
        if (water != null)
            foreach (var pipe in EcoWaterPipe.Active.ToArray())
                if (pipe != null && (pipe.from == water || pipe.to == water)) Destroy(pipe.gameObject);
    }
}
