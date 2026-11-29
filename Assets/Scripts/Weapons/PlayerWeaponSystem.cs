using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

[DefaultExecutionOrder(20)]
public sealed class PlayerWeaponSystem : MonoBehaviour
{
    public enum Tool { Vacuum, SeedGun, Recycler, Scanner, Hands, Flashlight }
    public const int ToolCount = 6;
    public enum VacuumMode { Collect, Disperse, Water }
    public FirstPersonWeaponHolder holder;
    public GameObject[] modelPrefabs = new GameObject[4];
    public Material effectMaterial;
    public bool FlashlightOn => flashlight != null && flashlight.IsOn;
    public bool AutomaticCombatActive => combatRequested && ToolAreaTargeting.Alive(combatTarget) && CanOperate;
    public float maximumEnergy = 100f, maximumWater = 100f;
    [field: SerializeField] public Tool Selected { get; private set; }
    [field: SerializeField] public VacuumMode Mode { get; private set; }
    [field: SerializeField] public bool MetalMode { get; private set; }
    [field: SerializeField] public float Energy { get; private set; }
    [field: SerializeField] public float Water { get; private set; }
    [field: SerializeField] public int MetalAmmo { get; private set; } = 40;
    [field: SerializeField] public int Seeds { get; private set; } = 20;
    [SerializeField] private int[] otherSeeds = new int[3];
    [field: SerializeField] public EcoCropCatalog.Kind SelectedSeed { get; private set; }
    public int TotalSeeds => Seeds + otherSeeds[0] + otherSeeds[1] + otherSeeds[2];
    public int SeedCount(EcoCropCatalog.Kind kind) => !EcoCropCatalog.Valid(kind) ? 0 : kind == EcoCropCatalog.Kind.Cabbage ? Seeds : otherSeeds[(int)kind - 1];
    public void AddSeeds(EcoCropCatalog.Kind kind, int amount)
    { if (kind == EcoCropCatalog.Kind.Cabbage) Seeds += amount; else otherSeeds[(int)kind - 1] += amount; }
    public void CycleSeed()
    {
        for (int i = 1; i <= EcoCropCatalog.Count; i++)
        {
            var next = (EcoCropCatalog.Kind)(((int)SelectedSeed + i) % EcoCropCatalog.Count);
            if (!EcoDiscoveries.CanPlant(next)) continue;
            SelectedSeed = next; Notify(EcoCropCatalog.Get(next).Name + " • İklim " + EcoCropCatalog.Get(next).Climate); Changed?.Invoke(); return;
        }
    }
    [field: SerializeField] public int Metal { get; private set; }
    [field: SerializeField] public int Plastic { get; private set; }
    [field: SerializeField] public int CollectedMetalScrap { get; private set; }
    [field: SerializeField] public int CollectedPlasticScrap { get; private set; }
    [field: SerializeField] public int CollectedOrganicWaste { get; private set; }
    [field: SerializeField] public int ProcessedOrganicRemainder { get; private set; }
    public EcoProgression Progression { get; private set; }
    public EcoBuildController Builder { get; private set; }
    public EcoEquipmentUpgrades Upgrades { get; private set; }
    [field: SerializeField] public int SmallFilters { get; private set; }
    [field: SerializeField] public int LargeFilters { get; private set; }
    private float baseWaterCapacity;
    public void ApplyEquipmentCapacity()
    {
        if (baseWaterCapacity > 0 && Upgrades != null)
            maximumWater = baseWaterCapacity + 50 * Upgrades.Rank(EcoEquipmentUpgrades.Upgrade.WaterTank);
        Changed?.Invoke();
    }
    [field: SerializeField] public string LastScan { get; private set; } = "";
    [field: SerializeField] public int Food { get; private set; }
    [SerializeField] private int[] cleanProduce = new int[3];
    public int CountProduce(EcoCropCatalog.Kind kind) => (int)kind >= 0 && (int)kind < 3 ? cleanProduce[(int)kind] : 0;
    public bool HasCareFood => Food >= 2 || CleanFish >= 1;
    public bool HasFinaleTools => holder != null && models[(int)Tool.SeedGun] != null;
    public bool TrySpendElectricity(float amount)
    { if (!CanOperate || !EcoRegion.Valid(amount) || Energy < amount) return false; Energy -= amount; Changed?.Invoke(); return true; }
    public bool TryTakeCleanWater(float amount)
    { if (!CanOperate || !EcoRegion.Valid(amount) || HasDirtyWater || Water < amount) return false; Water -= amount; Changed?.Invoke(); return true; }
    public bool TrySpendMetalAmmo(int amount)
    { if (!CanOperate || amount <= 0 || MetalAmmo < amount) return false; MetalAmmo -= amount; Changed?.Invoke(); return true; }
    public bool TryTakeProduce(EcoCropCatalog.Kind kind, int amount)
    { if (!CanOperate || amount <= 0 || CountProduce(kind) < amount) return false; cleanProduce[(int)kind] -= amount; Food -= amount; Changed?.Invoke(); return true; }
    public bool TryTakeCleanProduce(int amount)
    {
        if (!CanOperate || amount <= 0 || Food < amount) return false;
        int remaining = amount;
        for (int i = 0; i < 3; i++) { int taken = Mathf.Min(remaining, cleanProduce[i]); cleanProduce[i] -= taken; remaining -= taken; }
        Food -= amount; Changed?.Invoke(); return true;
    }
    public bool TryTakeCleanFish(int amount)
    { if (!CanOperate || amount <= 0 || CleanFish < amount) return false; CleanFish -= amount; Changed?.Invoke(); return true; }
    public bool TryConsumeCareFood() => Food >= 2 ? TryTakeCleanProduce(2) : TryTakeCleanFish(1);
    public void EmergencySupplies()
    { if (TotalSeeds == 0 && Food == 0) AddSeeds(EcoCropCatalog.Kind.Cabbage, 1); if (Water < 2) { dirtyWater = false; Water = 2; } Changed?.Invoke(); }
    public void HandSort()
    {
        TakeRawResources(1, out int m, out int p, out int o);
        if (m + p + o > 0) ReceiveProcessedResources(m, p, o);
    }
    [field: SerializeField] public int CleanFish { get; private set; }
    [field: SerializeField] public int DirtyFish { get; private set; }
    public bool ReceiveFish(bool clean)
    {
        if (!CanOperate || CleanFish + DirtyFish >= 20) return false;
        if (clean) CleanFish++; else DirtyFish++;
        // The catch message first, so a field milestone granted by the same catch (SAHA BAŞARISI +20 YEP) stays visible.
        Notify(clean ? "Temiz balık yakalandı." : "Kirli balık yakalandı • Yemek olarak kullanma.");
        if (clean) EcoDiscoveries.NotifyCleanFish(EcoRegion.At(owner.position));
        Changed?.Invoke(); return true;
    }
    [field: SerializeField] public int Compost { get; private set; }
    // The jam notice counts down by itself while it is on screen (GDD v5 §21, "Geri bildirim 25").
    public string Feedback { get => jamShown ? JamText : feedback; private set => feedback = value; }
    public float FeedbackUntil { get; private set; }
    public event Action Changed;
    public event Action<string> Scanned;
    public EcoChargingStation ChargingStation { get; private set; }
    public bool CanOperate => vitals == null || !vitals.IsRecovering;
    public bool HasDirtyWater => dirtyWater && Water > 0;
    public float ReceiveWater(float amount, bool clean)
    {
        if (!CanOperate || amount <= 0 || float.IsNaN(amount) || float.IsInfinity(amount)) return 0;
        float received = Mathf.Min(amount, Mathf.Max(0, maximumWater - Water));
        if (received <= 0) return 0;
        if (Water < 0.001f) dirtyWater = false;
        dirtyWater |= !clean; Water += received; Changed?.Invoke(); return received;
    }
    public float TransferWaterTo(WeaponWaterSource destination, float amount)
    {
        if (!CanOperate || destination == null || !destination.finiteVolume || !EcoRegion.Valid(amount)) return 0f;
        float accepted = destination.Deposit(Mathf.Min(Water, amount), !HasDirtyWater);
        if (accepted <= 0f) return 0f;
        Water = Mathf.Max(0f, Water - accepted);
        if (Water <= 0.001f) { Water = 0f; dirtyWater = false; }
        Changed?.Invoke(); return accepted;
    }
    public void BeginCharging(EcoChargingStation station)
    {
        if (!CanOperate || station == null) return;
        CancelAutomaticCombat();
        ChargingStation = station; ResetProcessing(); Notify("Şarj bağlantısı kuruldu. Ayrılmak için E veya silahı kullan.");
    }
    public void StopCharging()
    {
        var station = ChargingStation; ChargingStation = null;
        if (station != null && station.User == this) station.Stop();
    }
    public float ReceiveElectricity(float amount)
    {
        if (!CanOperate || amount <= 0f || float.IsNaN(amount) || float.IsInfinity(amount)) return 0f;
        float received = Mathf.Min(amount, Mathf.Max(0f, maximumEnergy - Energy));
        Energy += received; Changed?.Invoke(); return received;
    }
    public void ShowFeedback(string message) => Notify(message);
    /// <summary>Keeps the current message up at least until the given time (dialogue held while next to the speaker).</summary>
    public void HoldFeedback(float until) { if (until > FeedbackUntil) FeedbackUntil = until; }
    public void SpendFraction(float fraction) { Energy = Mathf.Max(0f, Energy - Energy * Mathf.Clamp01(fraction)); Changed?.Invoke(); }
    private Transform[] models = new Transform[ToolCount];
    private PlayerFlashlight flashlight;
    private Transform owner;
    private PlayerVitals vitals;
    private Camera view;
    private readonly ToolAreaTargeting areaTargeting = new ToolAreaTargeting();
    private ToolAreaIndicator areaIndicator;
    private EnemyBrain combatTarget;
    private bool combatRequested;
    private bool suppressManualUntilRelease;
    private const float AreaHalfAngle = 35f;
    private int aimFrame = -1;
    private Vector3 aimDirection = Vector3.forward;
    // Visual effects and swept projectile collision share the actual held tool's muzzle.
    private Vector3 AimOrigin => holder != null && holder.IsHandMounted && holder.EquippedWeapon != null
        ? holder.MuzzlePosition : owner != null ? owner.position + Vector3.up * 1.15f : transform.position;
    private Vector3 AimDir { get { RefreshAim(); return aimDirection; } }
    private Vector3 AimRight
    {
        get
        {
            Vector3 right = Vector3.Cross(Vector3.up, AimDir);
            return right.sqrMagnitude > 0.0001f ? right.normalized : (owner != null ? owner.right : Vector3.right);
        }
    }
    private void RefreshAim()
    {
        if (aimFrame == Time.frameCount) return;
        aimFrame = Time.frameCount;
        Vector3 direction = owner != null ? owner.forward : Vector3.forward;
        Vector3 point;
        bool auto = TryGetAutoCombatAim(out point);
        if (auto || (owner != null && EcoIsoCamera.TryCursorPoint(owner, out point)))
        {
            Vector3 delta = point - AimOrigin;
            // The heading comes from the body, not the tool's tip, and follows the cursor as seen on screen: with the
            // cursor on a building's wall or roof the point hit is metres away from where it seems to be on the ground,
            // and the tip can even reach past it, so the area used to turn sideways or flip to the opposite side.
            Vector3 flat = Vector3.zero;
            if (owner != null && (auto || !EcoIsoCamera.TryCursorHeading(owner, out flat)))
                flat = Vector3.ProjectOnPlane(point - owner.position, Vector3.up);
            if (flat.sqrMagnitude > 0.09f)
            {
                float reach = Mathf.Max(new Vector2(delta.x, delta.z).magnitude, 0.5f);
                direction = (flat.normalized * reach + Vector3.up * delta.y).normalized;
            }
            else if (delta.sqrMagnitude > 0.04f) direction = delta.normalized;
        }
        aimDirection = direction;
    }
    private WeaponVisualEffects streamEffects;
    private float nextShot, nextScan;
    private float nextHitFeedback;
    private RecyclableResource processing;
    private float progress;
    private bool dirtyWater;
    private float jamUntil, clog;
    private string feedback;
    private bool jamShown, flushing;
    private const string JamMessage = "Araç tıkandı", FlushMessage = "Kirli su hattı temizleniyor";
    private const float JamSeconds = 8f, FlushSeconds = 2f;
    private string JamText
    {
        get
        {
            float left = jamUntil - Time.time;
            if (left <= 0f) return "Hat açıldı • Araç yeniden çalışıyor.";
            string seconds = Mathf.CeilToInt(left) + " sn";
            if (flushing) return FlushMessage + " • " + seconds;
            return JamMessage + " (kirli su) • " + seconds + " sonra açılır"
                + (Selected == Tool.Vacuum && HasDirtyWater && left > FlushSeconds ? " • Hemen temizle: " + EcoKeys.Tag(EcoKeys.Action.Rotate) : "");
        }
    }
    // It used to jam forever: once the dirty water was gone there was no way left to clear it.
    private void AddClog(float seconds)
    {
        if (!dirtyWater) return;
        clog += seconds * 0.1f;
        if (clog < 1f) return;
        clog = 0f; flushing = false; jamUntil = Time.time + JamSeconds; Notify(JamMessage);
        EcoSound.Play("tool.jam");
    }
    [SerializeField] private string sessionKey = "EcoQuest.Session";

    private void Start()
    {
        owner = GetComponentInParent<PlayerController>().transform;
        vitals = owner.GetComponent<PlayerVitals>();
        Progression = owner.GetComponent<EcoProgression>();
        if (Progression == null) Progression = owner.gameObject.AddComponent<EcoProgression>();
        Builder = owner.GetComponent<EcoBuildController>();
        if (Builder == null) Builder = owner.gameObject.AddComponent<EcoBuildController>();
        Builder.weapons = this;
        baseWaterCapacity = maximumWater;
        Upgrades = owner.GetComponent<EcoEquipmentUpgrades>();
        if (Upgrades == null) Upgrades = owner.gameObject.AddComponent<EcoEquipmentUpgrades>();
        Upgrades.weapons = this;
        ApplyEquipmentCapacity();
        view = Camera.main;
        if (view == null) view = owner.GetComponentInChildren<Camera>(true);
        if (view == null)
        {
            Debug.LogError("PlayerWeaponSystem: sahne kamerası bulunamadı; silah kullanılamıyor.");
            enabled = false;
            return;
        }
        maximumWater = 50f; baseWaterCapacity = maximumWater; ApplyEquipmentCapacity();
        Energy = maximumEnergy; Water = 20f; Seeds = 5;
        Metal = 50; Plastic = 40;
        if (holder.EquippedWeapon != null) holder.EquippedWeapon.gameObject.SetActive(false);
        for (int i = 0; i < (int)Tool.Hands; i++)
            models[i] = EcoCatalogueToolVisual.Create((Tool)i, this, holder.transform).transform;
        flashlight = PlayerFlashlight.Create(this, holder.transform);
        models[(int)Tool.Flashlight] = flashlight.transform;
        if (holder.BindToCharacter(owner.GetComponent<PlayerController>(), this)) holder.Equip(models[0], 0);
        else
        {
            foreach (var model in models) if (model != null) model.gameObject.SetActive(false);
            Selected = Tool.Hands; holder.Unequip();
            Debug.LogWarning("Araç tutuşu için karakterin sağ el kemiği bulunamadı.", this);
        }
        var fx = new GameObject("Weapon particles"); fx.transform.SetParent(transform, false);
        streamEffects = fx.AddComponent<WeaponVisualEffects>();
        streamEffects.BindMuzzle(holder);
        areaIndicator = ToolAreaIndicator.Create(owner);
    }
    private bool restoringTool;
    public void SelectTool(int index)
    {
        CancelAutomaticCombat();
        var previous = Selected;
        if (index == (int)Tool.Hands)
        {
            Selected = Tool.Hands; holder.Unequip(); ResetProcessing();
            if (previous != Selected && !restoringTool) ToolSwitchFx(null);
            Changed?.Invoke(); return;
        }
        if (index < 0 || index >= models.Length || models[index] == null) return;
        Selected = (Tool)index; holder.Equip(models[index], index); ResetProcessing();
        if (flashlight != null) flashlight.Refresh(0f);
        if (previous != Selected && !restoringTool) ToolSwitchFx(models[index]);
        Changed?.Invoke();
    }

    /// <summary>Feedback (GDD v5 §21, "Geri bildirim 10"): the new tool pops into the hand with a small flash;
    /// putting a tool away leaves a puff.</summary>
    private void ToolSwitchFx(Transform model)
    {
        EcoSound.Play(model != null ? "tool.select" : "tool.holster");
        Vector3 hand = holder != null ? holder.transform.position : transform.position + Vector3.up * 1.1f;
        if (model != null && model.gameObject.activeInHierarchy) EcoPopIn.On(model.gameObject);
        EcoLitterToss.Burst(hand, model != null ? new Color(1f, 1f, 0.92f, 0.9f) : new Color(0.9f, 0.9f, 0.9f, 0.6f), model != null ? 10 : 6, 0.9f, 0.07f, 0.25f);
        if (model != null)
            for (int i = 0; i < 4; i++)
                EcoLitterToss.Puff(hand, UnityEngine.Random.insideUnitSphere * 0.6f + Vector3.up * 0.6f, 0.3f, 0.06f, new Color32(255, 236, 140, 230));
    }
    public void CycleMode()
    {
        CancelAutomaticCombat();
        if (Selected == Tool.Vacuum) Mode = (VacuumMode)(((int)Mode + 1) % 3);
        if (Selected == Tool.SeedGun) MetalMode = !MetalMode;
        EcoSound.Play("tool.mode");
        ResetProcessing(); Changed?.Invoke();
    }
    private void Update()
    {
        bool locked = Application.isFocused && !PlayerController.Paused;
        var mouse = Mouse.current;
        if (mouse == null || !mouse.leftButton.isPressed) suppressManualUntilRelease = false;
        if (!locked || EcoUIFlow.InputBlocked || EcoMarketUI.BlocksGameplay || (vitals != null && vitals.IsRecovering))
        { CancelAutomaticCombat(); suppressManualUntilRelease = mouse != null && mouse.leftButton.isPressed; ResetProcessing(); if (areaIndicator != null) areaIndicator.Hide(); return; }
        if (Builder != null && Builder.IsBuilding)
        { CancelAutomaticCombat(); suppressManualUntilRelease = mouse != null && mouse.leftButton.isPressed; ResetProcessing(); if (areaIndicator != null) areaIndicator.Hide(); return; }
        var keyboard = Keyboard.current;
        if (keyboard != null)
        {
            if (keyboard.digit1Key.wasPressedThisFrame) SelectTool(0);
            if (keyboard.digit2Key.wasPressedThisFrame) SelectTool(1);
            if (keyboard.digit3Key.wasPressedThisFrame) SelectTool(2);
            if (keyboard.digit4Key.wasPressedThisFrame) SelectTool(3);
            if (keyboard.digit5Key.wasPressedThisFrame) SelectTool(4);
            if (keyboard.digit6Key.wasPressedThisFrame) SelectTool((int)Tool.Flashlight);
            if (EcoKeys.Pressed(EcoKeys.Action.Interact)) Interact();
            if (EcoMarketUI.IsOpen) return;
            if (EcoKeys.Pressed(EcoKeys.Action.Toggle) && (Builder == null || !Builder.IsBuilding))
                EcoStructure.RepairNearby(this, Aim(12f, out var broken) ? broken.collider.GetComponentInParent<EcoStructure>() : null);
            if (EcoKeys.Pressed(EcoKeys.Action.Mode)) CycleMode();
            if (EcoKeys.Pressed(EcoKeys.Action.Rotate) && Selected == Tool.SeedGun && !MetalMode) CycleSeed();
            if (EcoKeys.Pressed(EcoKeys.Action.Rotate) && Selected == Tool.Vacuum && HasDirtyWater) 
            {
                if (!flushing || Time.time >= jamUntil)
                {
                    clog = 0; flushing = true; jamUntil = Time.time < jamUntil ? Mathf.Min(jamUntil, Time.time + FlushSeconds) : Time.time + FlushSeconds;
                    Water = Mathf.Max(0, Water - 2f); Notify(FlushMessage); EcoSound.Play("tool.flush");
                }
            }
            if (EcoKeys.Pressed(EcoKeys.Action.Rotate) && Selected == Tool.Recycler)
            {
                if (!TryFertilize()) RecycleInventory();
            }
            // World saves own F5/F9; inventory is captured in the same atomic snapshot.
        }
        // Mouse wheel zooms the isometric camera (GDD §3); it no longer cycles tools.
        // A press/release within one input update is still a shot. Never retain clicks from menus or focus loss.
        bool overUI = EcoIsoCamera.PointerOverUI();
        bool consumed = false;
        if (mouse != null && mouse.rightButton.wasPressedThisFrame)
        { CancelAutomaticCombat(); suppressManualUntilRelease = mouse.leftButton.isPressed; ResetProcessing(); consumed = true; }
        if (mouse != null && mouse.leftButton.wasPressedThisFrame && !mouse.rightButton.wasPressedThisFrame)
        {
            if (overUI) { CancelAutomaticCombat(); suppressManualUntilRelease = true; consumed = true; }
            else
            {
                bool combatTool = Selected == Tool.Vacuum || Selected == Tool.Recycler || (Selected == Tool.SeedGun && MetalMode);
                var enemy = combatTool ? areaTargeting.EnemyAtCursor(owner, view, mouse.position.ReadValue(), PlayerMetalProjectile.Range) : null;
                if (combatRequested) CancelAutomaticCombat();
                if (enemy != null) { consumed = true; BeginAutomaticCombat(enemy); suppressManualUntilRelease = true; }
            }
        }
        bool firing = !overUI && mouse != null && (combatRequested || (!consumed && !suppressManualUntilRelease
            && (EcoKeys.FireHeld(mouse) || mouse.leftButton.wasPressedThisFrame)));
        if (firing && (Selected != Tool.Flashlight || mouse.leftButton.wasPressedThisFrame)) Use(Time.deltaTime);
        else { processing = null; progress = 0f; if (streamEffects != null) streamEffects.Stop(false); }
        UpdateAreaPreview(firing);
        Changed?.Invoke();
    }
    public void Use(float deltaTime)
    {
        if (view == null || deltaTime <= 0f || EcoUIFlow.InputBlocked || EcoMarketUI.BlocksGameplay || (vitals != null && vitals.IsRecovering)) return;
        if (Builder != null && Builder.IsBuilding) return;
        if (Selected == Tool.Hands) return;
        StopCharging();
        if (combatRequested) { UseAutomaticCombat(deltaTime); return; }
        if (Selected == Tool.Flashlight)
        {
            if (flashlight != null)
            {
                flashlight.Toggle(); EcoSound.Play("tool.light");
                if (flashlight.SwitchedOn && Energy <= 0f) Notify("Fener için elektrik yetersiz. Şarj istasyonuna bağlan.");
                Changed?.Invoke();
            }
            return;
        }
        if (Selected == Tool.Scanner)
        {
            if (Time.time >= nextScan)
            {
                nextScan = Time.time + 0.3f;
                Scan();
            }
            return;
        }
        if (Selected == Tool.SeedGun) { FireSeedGun(); return; }
        if (Selected == Tool.Vacuum) AutoSelectMode();
        float cost = (Selected == Tool.Recycler ? 1f * Upgrades.RecyclerElectricity : (Mode == VacuumMode.Disperse ? 3f : Mode == VacuumMode.Water ? 1f : 2f) * Upgrades.VacuumElectricity) * deltaTime;
        if (Energy < cost || Time.time < jamUntil) { ResetProcessing(); Notify(Time.time < jamUntil ? JamMessage : "Elektrik yetersiz. Şarj istasyonuna bağlan."); return; }
        // A transfer moves the accepted volume once; it must precede the ordinary 2 SB/s watering drain.
        if (Selected == Tool.Vacuum && TryUseWaterBody(deltaTime, cost)) return;
        if (Selected == Tool.Vacuum && Mode == VacuumMode.Water && Water < 2f * deltaTime) { Notify("Su bitti. Vakumu göle ya da su deposuna tut, kendiliğinden dolar."); return; }
        Energy -= cost;
        if (Selected == Tool.Vacuum && Mode == VacuumMode.Water)
        {
            Water = Mathf.Max(0, Water - 2f * deltaTime);
            AddClog(deltaTime);
        }
        float range = Selected == Tool.Recycler ? 5f : (Mode == VacuumMode.Water ? 6f : 5f) + Upgrades.VacuumRangeBonus;
        ToolAreaTargeting.ResourcePick areaPick;
        if ((Selected == Tool.Recycler || (Selected == Tool.Vacuum && Mode == VacuumMode.Collect))
            && !CursorPrefersOtherAction(range)
            && areaTargeting.TryResource(owner, AimOrigin, AimDir, range, CurrentAreaAngle, processing, AllowedRecyclerRank, out areaPick))
        {
            ShowStream(areaPick.point, true, (AimOrigin - areaPick.point).normalized, deltaTime, areaPick.collider);
            ProcessResource(areaPick.resource, deltaTime); return;
        }
        bool found = Aim(range, out var hit, Selected == Tool.Vacuum && Mode == VacuumMode.Collect ? Upgrades.CollectionRadius : 0);
        // A spray is a cone, not a laser: if the ray meets nothing the spray acts on (ground, water surface, a wall), the water/anti-vacuum stream bends to the nearest
        // enemy this mode affects within range and 25° of the cursor direction.
        if (Selected == Tool.Vacuum && Mode != VacuumMode.Collect && (!found || !SprayActsOn(hit.collider)))
        {
            var assisted = SprayTarget(range);
            if (assisted != null)
            {
                Vector3 at = assisted.transform.position + Vector3.up * 0.7f;
                ShowStream(at, true, (AimOrigin - at).normalized, deltaTime);
                processing = null; progress = 0f;
                DamageEnemy(assisted, DamageRate(Selected, Mode, assisted.species) * deltaTime * Upgrades.VacuumStrength);
                HitFeedback(assisted, at, true);
                return;
            }
        }
        ShowStream(found ? hit.point : AimOrigin + AimDir * range, found, found ? hit.normal : -AimDir, deltaTime, found ? hit.collider : null);
        if (!found) { processing = null; progress = 0; return; }
        var focus = hit.collider.GetComponentInParent<EcoFinaleFocus>();
        if (focus != null && Selected == Tool.Vacuum)
        {
            if (Mode == VacuumMode.Water && !dirtyWater) focus.TryUseWater(2f * deltaTime);
            if (Mode == VacuumMode.Disperse) focus.TryUseAir(deltaTime);
            if (Mode != VacuumMode.Collect) Pulse(Mode == VacuumMode.Water ? WeaponVisualEffects.Burst.Steam : WeaponVisualEffects.Burst.Hit, hit.point);
            return;
        }
        var fire = hit.collider.GetComponentInParent<EcoFire>();
        if (fire != null && Selected == Tool.Vacuum && Mode == VacuumMode.Water)
        {
            fire.Extinguish(10 * deltaTime * Upgrades.VacuumStrength); processing = null; progress = 0;
            Pulse(WeaponVisualEffects.Burst.Steam, hit.point);
            Notify(fire.Burning ? "Yangın söndürülüyor…" : "Yangın söndürüldü."); return;
        }
        var plant = hit.collider.GetComponentInParent<PlantedSeed>();
        if (plant != null && Selected == Tool.Vacuum && Mode == VacuumMode.Water)
        {
            plant.WaterPlant(deltaTime * 0.4f * Upgrades.VacuumStrength, !dirtyWater); processing = null; progress = 0f;
            if (!dirtyWater) Pulse(WeaponVisualEffects.Burst.Grow, plant.transform.position);
            return;
        }
        var enemy = hit.collider.GetComponentInParent<EnemyBrain>();
        if (enemy != null)
        {
            processing = null; progress = 0f;
            float dps = DamageRate(Selected, Mode, enemy.species);
            DamageEnemy(enemy, dps * deltaTime * (Selected == Tool.Vacuum ? Upgrades.VacuumStrength : 1));
            HitFeedback(enemy, hit.point, dps > 0f);
            if (dps <= 0f) Notify("Bu mod etkisiz. Su: Alev • Anti-vakum: Duman/Asit • Demir top: Teneke");
            return;
        }
        var waterStore = hit.collider.GetComponentInParent<EcoWaterNode>();
        if (waterStore != null && Selected == Tool.Vacuum && Mode == VacuumMode.Collect)
        {
            processing = null; progress = 0;
            waterStore.FillWeapon(this, true, 35 * deltaTime); return;
        }
        var source = hit.collider.GetComponentInParent<WeaponWaterSource>();
        if (source != null && Selected == Tool.Vacuum && Mode == VacuumMode.Collect)
        {
            processing = null; progress = 0f;
            source.FillWeapon(this, 35 * deltaTime); return;
        }
        var resource = hit.collider.GetComponentInParent<RecyclableResource>();
        if (resource != null && (Selected == Tool.Recycler || (Selected == Tool.Vacuum && Mode == VacuumMode.Collect)))
            ProcessResource(resource, deltaTime);
        else { processing = null; progress = 0; }
    }
    private bool TryUseWaterBody(float seconds, float electricityCost)
    {
        if (Mode == VacuumMode.Disperse || !Aim(ToolReach, out var hit)) return false;
        var source = hit.collider.GetComponentInParent<WeaponWaterSource>();
        var node = hit.collider.GetComponentInParent<EcoWaterNode>();
        bool pouring = Mode == VacuumMode.Water;
        if (source == null && node == null) return false;
        if (pouring && source != null && !source.finiteVolume) return false;
        if (pouring && node != null && node.kind != EcoWaterNode.Kind.Tank) return false;
        processing = null; progress = 0f;
        float moved;
        if (!pouring)
            moved = source != null ? source.FillWeapon(this, 35f * seconds) : node.FillWeapon(this, true, 35f * seconds);
        else if (source != null)
            moved = TransferWaterTo(source, 35f * seconds);
        else
        {
            moved = node.Add(HasDirtyWater ? EcoWaterNode.Fluid.Dirty : EcoWaterNode.Fluid.Clean, Mathf.Min(Water, 35f * seconds));
            Water = Mathf.Max(0f, Water - moved);
            if (Water <= 0.001f) { Water = 0f; dirtyWater = false; }
        }
        if (moved <= 0f)
        {
            ResetProcessing();
            Notify(pouring ? (Water <= 0f ? "Taşıdığın su bitti." : "Hedef su deposu/gölet dolu.")
                : Water >= maximumWater - 0.001f ? "Su depon dolu • Su moduyla başka gölete aktarabilirsin."
                : source != null && source.finiteVolume ? "Gölet boş • Su taşı veya yağmurla dolmasını bekle." : "Kaynakta alınabilecek su yok.");
            return true;
        }
        Energy = Mathf.Max(0f, Energy - electricityCost);
        Vector3 point = hit.point;
        var basin = source != null ? source.GetComponent<EcoPondBasin>() : null;
        if (basin != null)
        {
            Vector3 flat = Vector3.ProjectOnPlane(point - source.transform.position, Vector3.up);
            flat = Vector3.ClampMagnitude(flat, Mathf.Max(0.05f, basin.SurfaceRadius * 0.9f));
            point = source.transform.position + flat; point.y = basin.SurfaceHeight;
        }
        ShowStream(point, true, (AimOrigin - point).normalized, seconds, hit.collider);
        Changed?.Invoke(); return true;
    }
    private void ProcessResource(RecyclableResource resource, float deltaTime)
    {
        if (resource == null || resource.Claimed || !resource.isActiveAndEnabled) { ResetProcessing(); return; }
        if (resource.requiredRecyclerRank > 0 && (Selected != Tool.Recycler || Upgrades.Rank(EcoEquipmentUpgrades.Upgrade.HeavyRecycling) < resource.requiredRecyclerRank))
        { ResetProcessing(); Notify("Büyük atık • Geri dönüşüm cihazında işleme kademesi " + resource.requiredRecyclerRank + " gerekiyor."); return; }
        if (processing != resource) { processing = resource; progress = 0f; }
        progress += deltaTime * (Selected == Tool.Recycler ? Upgrades.RecyclingSpeed : 1);
        bool done = progress >= (Selected == Tool.Recycler ? resource.processingSeconds : 0.4f);
        if (done && !resource.Claimed)
        {
            // Feedback before the claim deactivates it: a copy is pulled into the nozzle and the yield floats up.
            EcoSuckedIn.Pull(resource.gameObject, () => AimOrigin);
            EcoFloatingText.Gain(resource.transform.position + Vector3.up * 0.6f,
                Mathf.Max(0, resource.metal), Mathf.Max(0, resource.plastic), Mathf.Max(0, resource.organic));
        }
        if (done && resource.TryClaim())
        {
            int recoveredMetal = Mathf.Max(0, resource.metal), recoveredPlastic = Mathf.Max(0, resource.plastic), recoveredOrganic = Mathf.Max(0, resource.organic);
            Pulse(WeaponVisualEffects.Burst.Pop, resource.transform.position + Vector3.up * 0.2f);
            EcoRegion.At(resource.transform.position)?.AddPollution(0, 0, -(recoveredMetal + recoveredPlastic) * 0.3f, 0);
            if (Selected == Tool.Recycler) { AddProcessedResources(recoveredMetal, recoveredPlastic, recoveredOrganic); EcoSound.Play("tool.recycled"); }
            else { CollectedMetalScrap += recoveredMetal; CollectedPlasticScrap += recoveredPlastic; CollectedOrganicWaste += recoveredOrganic; }
            Notify(Selected == Tool.Recycler
                ? "Geri dönüştürüldü • +" + recoveredMetal + " metal • +" + recoveredPlastic + " plastik • " + recoveredOrganic + " organik"
                : "Ham kaynak toplandı • R ile işle");
            processing = null; progress = 0f; Changed?.Invoke();
        }
    }

    private float CurrentAreaAngle => Mathf.Min(42f, AreaHalfAngle + (Upgrades != null ? Upgrades.CollectionRadius * 8f : 0f));
    private int AllowedRecyclerRank => Selected == Tool.Recycler && Upgrades != null ? Upgrades.Rank(EcoEquipmentUpgrades.Upgrade.HeavyRecycling) : 0;
    private float ToolReach => Selected == Tool.SeedGun ? PlayerMetalProjectile.Range : Selected == Tool.Recycler ? 5f
        : (Mode == VacuumMode.Water ? 6f : 5f) + (Upgrades != null ? Upgrades.VacuumRangeBonus : 0f);

    public bool TryGetAutoCombatAim(out Vector3 point)
    {
        point = default;
        if (!AutomaticCombatActive) return false;
        point = ToolAreaTargeting.EnemyPoint(combatTarget); return true;
    }

    private void CancelAutomaticCombat(string reason = null)
    {
        bool wasActive = combatRequested;
        combatRequested = false; combatTarget = null; aimFrame = -1;
        EcoKeys.CancelFire();
        if (wasActive) ResetProcessing();
        if (!string.IsNullOrEmpty(reason)) Notify(reason);
    }

    private void BeginAutomaticCombat(EnemyBrain enemy)
    {
        CancelAutomaticCombat();
        if (!ToolAreaTargeting.Alive(enemy)) return;
        if (Selected == Tool.Vacuum)
        {
            var suitable = ModeAgainst(enemy.species);
            if (!suitable.HasValue) { Notify("Teneke için [2] tohum aracının demir top modunu kullan."); return; }
            Mode = suitable.Value;
        }
        else if ((Selected == Tool.Recycler && DamageRate(Selected, Mode, enemy.species) <= 0)
            || (Selected != Tool.Recycler && !(Selected == Tool.SeedGun && MetalMode)))
        { Notify("Bu araç bu hedefe etkili değil. Vakum veya demir top modunu kullan."); return; }
        combatTarget = enemy; combatRequested = true; aimFrame = -1;
        string reason;
        if (!ValidateAutomaticCombat(0f, out reason)) { CancelAutomaticCombat(reason); return; }
        owner.GetComponent<PlayerController>()?.CancelWalkOrder();
        ResetProcessing();
        Notify("Otomatik saldırı • " + enemy.DisplayName + " • Sağ tıkla bırak");
    }

    private bool ValidateAutomaticCombat(float seconds, out string reason)
    {
        reason = "Hedef etkisiz hale geldi.";
        if (!ToolAreaTargeting.Alive(combatTarget)) return false;
        // A stunned Tin can still be shot (GDD v5 §21 "Geri bildirim 18"): each hit does damage and keeps it stunned.
        if (!(Selected == Tool.SeedGun && MetalMode) && DamageRate(Selected, Mode, combatTarget.species) <= 0)
        { reason = "Bu araç bu hedefe etkili değil."; return false; }
        Vector3 at = ToolAreaTargeting.EnemyPoint(combatTarget);
        var body = combatTarget.GetComponent<CharacterController>();
        Vector3 nearest = body != null && body.enabled ? body.bounds.ClosestPoint(owner.position + Vector3.up) : at;
        if (Vector3.ProjectOnPlane(nearest - owner.position, Vector3.up).sqrMagnitude > ToolReach * ToolReach
            || Mathf.Abs(at.y - owner.position.y) > 4f
            || (Selected == Tool.SeedGun && Vector3.Distance(AimOrigin, at) > PlayerMetalProjectile.Range))
        { reason = "Hedef menzil dışında • Yaklaş ve yeniden tıkla"; return false; }
        if (!areaTargeting.HasClearPath(owner, AimOrigin, combatTarget.transform, at))
        { reason = "Hedefin önünde engel var • Saldırı durdu"; return false; }
        float cost = Selected == Tool.SeedGun ? 3f * Upgrades.SeedElectricity : ContinuousEnergyRate * seconds;
        if (Energy <= 0 || Energy + 0.0001f < cost)
        { reason = "Elektrik yetersiz • Şarj istasyonuna bağlan"; return false; }
        if (Selected == Tool.SeedGun && MetalAmmo <= 0)
        { reason = "Demir top bitti • Saldırı durdu"; return false; }
        if (Time.time < jamUntil)
        { reason = JamMessage; return false; }
        if (Selected == Tool.Vacuum && Mode == VacuumMode.Water && (Water <= 0 || Water < 2f * seconds))
        { reason = "Su bitti • Saldırı durdu"; return false; }
        return true;
    }

    private float ContinuousEnergyRate => Selected == Tool.Recycler ? Upgrades.RecyclerElectricity
        : (Mode == VacuumMode.Disperse ? 3f : Mode == VacuumMode.Water ? 1f : 2f) * Upgrades.VacuumElectricity;

    private void UseAutomaticCombat(float seconds)
    {
        string reason;
        if (!ValidateAutomaticCombat(seconds, out reason)) { CancelAutomaticCombat(reason); return; }
        if (Selected == Tool.SeedGun) { FireSeedGun(); return; }
        Energy -= ContinuousEnergyRate * seconds;
        if (Selected == Tool.Vacuum && Mode == VacuumMode.Water)
        {
            Water = Mathf.Max(0, Water - 2f * seconds);
            AddClog(seconds);
        }
        Vector3 at = ToolAreaTargeting.EnemyPoint(combatTarget);
        ShowStream(at, true, (AimOrigin - at).normalized, seconds, combatTarget.GetComponent<Collider>());
        processing = null; progress = 0f;
        DamageEnemy(combatTarget, DamageRate(Selected, Mode, combatTarget.species) * seconds
            * (Selected == Tool.Vacuum ? Upgrades.VacuumStrength : 1f));
        HitFeedback(combatTarget, at, true);
    }

    private bool CursorPrefersOtherAction(float range)
    {
        RaycastHit hit;
        if (!EcoIsoCamera.TryCursorHit(owner, out hit) || hit.collider == null
            || Vector3.Distance(owner.position, hit.collider.bounds.ClosestPoint(owner.position)) > range + 0.5f) return false;
        var c = hit.collider;
        return c.GetComponentInParent<EnemyBrain>() != null || c.GetComponentInParent<EcoFire>() != null
            || c.GetComponentInParent<PlantedSeed>() != null || c.GetComponentInParent<EcoFinaleFocus>() != null
            || c.GetComponentInParent<EcoWaterNode>() != null || c.GetComponentInParent<WeaponWaterSource>() != null;
    }

    private void UpdateAreaPreview(bool active)
    {
        if (areaIndicator == null) return;
        if (owner == null || Upgrades == null || (Selected != Tool.Vacuum && Selected != Tool.Recycler)
            || Mouse.current == null || EcoIsoCamera.PointerOverUI()) { areaIndicator.Hide(); return; }
        Vector3? target = AutomaticCombatActive ? (Vector3?)combatTarget.transform.position : null;
        ToolAreaTargeting.ResourcePick pick;
        if (!target.HasValue && (Selected == Tool.Recycler || Mode == VacuumMode.Collect) && !CursorPrefersOtherAction(ToolReach)
            && areaTargeting.TryResource(owner, AimOrigin, AimDir, ToolReach, CurrentAreaAngle, processing, AllowedRecyclerRank, out pick))
            target = pick.resource.transform.position;
        Color tint = Selected == Tool.Recycler ? new Color(0.58f, 0.9f, 0.35f) : Mode == VacuumMode.Water
            ? new Color(0.3f, 0.75f, 1f) : new Color(0.32f, 0.9f, 0.7f);
        areaIndicator.Show(owner.position, AimDir, ToolReach, CurrentAreaAngle, tint, target, active);
    }
    public void RecycleInventory()
    {
        if (!CanOperate || EcoMarketUI.BlocksGameplay || Selected != Tool.Recycler) return;
        float unitCost = 2f * Upgrades.RecyclerElectricity;
        int budget = Mathf.Min(Upgrades.RecyclingBatch, Mathf.FloorToInt(Energy / unitCost));
        int metal = Mathf.Min(CollectedMetalScrap, budget);
        int plastic = Mathf.Min(CollectedPlasticScrap, budget - metal);
        int organic = Mathf.Min(CollectedOrganicWaste, budget - metal - plastic);
        int total = metal + plastic + organic;
        if (total <= 0) { Notify(Energy < unitCost ? "Elektrik yetersiz. Şarj istasyonuna bağlan." : "İşlenecek ham atık yok."); return; }
        StopCharging();
        Energy -= total * unitCost; CollectedMetalScrap -= metal; CollectedPlasticScrap -= plastic; CollectedOrganicWaste -= organic;
        int reward = AddProcessedResources(metal, plastic, organic); EcoSound.Play("tool.recycled");
        Notify(total + " atık işlendi" + (organic > 0 ? " • Organik birikim " + ProcessedOrganicRemainder + "/3" : ""));
        Changed?.Invoke();
    }
    private int AddProcessedResources(int metal, int plastic, int organic)
    {
        Metal += metal; Plastic += plastic;
        int organics = ProcessedOrganicRemainder + organic;
        Compost += organics / 3; ProcessedOrganicRemainder = organics % 3;
        return metal + plastic + organic;
    }
    public void TakeRawResources(int capacity, out int metal, out int plastic, out int organic)
    {
        metal = plastic = organic = 0;
        if (!CanOperate || capacity <= 0) return;
        metal = Mathf.Min(CollectedMetalScrap, capacity); plastic = Mathf.Min(CollectedPlasticScrap, capacity - metal);
        organic = Mathf.Min(CollectedOrganicWaste, capacity - metal - plastic);
        CollectedMetalScrap -= metal; CollectedPlasticScrap -= plastic; CollectedOrganicWaste -= organic; Changed?.Invoke();
    }
    public void ReturnRawResources(int metal, int plastic, int organic)
    {
        if (metal < 0 || plastic < 0 || organic < 0) return;
        CollectedMetalScrap += metal; CollectedPlasticScrap += plastic; CollectedOrganicWaste += organic; Changed?.Invoke();
    }
    public void ReceiveProcessedResources(int metal, int plastic, int organic)
    {
        if (metal < 0 || plastic < 0 || organic < 0) return;
        AddProcessedResources(metal, plastic, organic); Changed?.Invoke();
    }
    public bool TrySpendMaterials(int metal, int plastic, int compost = 0)
    {
        if (!CanOperate || metal < 0 || plastic < 0 || compost < 0) return false;
        if (Metal < metal || Plastic < plastic || Compost < compost)
        { EcoQuestHUD.Shortage(Metal < metal, Plastic < plastic, Compost < compost); return false; }
        Metal -= metal; Plastic -= plastic; Compost -= compost; Changed?.Invoke(); return true;
    }
    public void ReturnMaterials(int metal, int plastic, int compost = 0)
    {
        if (metal < 0 || plastic < 0 || compost < 0) return;
        Metal += metal; Plastic += plastic; Compost += compost; Changed?.Invoke();
    }
    public bool CanMarketTrade(EcoMarket.Offer offer, out string reason)
    {
        reason = "İşlem kullanılamıyor";
        if ((int)offer < 0 || (int)offer >= EcoMarket.Titles.Length || !CanOperate || Upgrades == null) return false;
        if (EcoMarket.IsSeedOffer(offer))
        {
            var seed = offer == EcoMarket.Offer.CarrotSeeds ? EcoCropCatalog.Kind.Carrot : offer == EcoMarket.Offer.TomatoSeeds ? EcoCropCatalog.Kind.Tomato : offer == EcoMarket.Offer.TreeSeeds ? EcoCropCatalog.Kind.Tree : EcoCropCatalog.Kind.Cabbage;
            if (!EcoDiscoveries.CanPlant(seed)) { reason = "Önce ilgili bölgeyi tara"; return false; }
        }
        if (offer == EcoMarket.Offer.SellProduce) { reason = CountProduce(SelectedSeed) > 0 ? "Sat" : "Seçili türden temiz ürün yok"; return CountProduce(SelectedSeed) > 0; }
        if (offer == EcoMarket.Offer.SellFish) { reason = CleanFish > 0 ? "Sat" : "Temiz balık yok"; return CleanFish > 0; }
        if (offer == EcoMarket.Offer.SellSeeds) { reason = SeedCount(SelectedSeed) >= 5 ? "Sat" : "Seçili türden en az 5 tohum gerekli"; return SeedCount(SelectedSeed) >= 5; }
        if ((offer == EcoMarket.Offer.IronAmmo && MetalAmmo > Upgrades.AmmoCapacity - 5) || (EcoMarket.IsSeedOffer(offer) && TotalSeeds > Upgrades.SeedCapacity - 5)
            || (offer == EcoMarket.Offer.SmallFilter && SmallFilters >= 20) || (offer == EcoMarket.Offer.LargeFilter && LargeFilters >= 10))
        { reason = "Depoda yeterli yer yok"; return false; }
        if (Metal < EcoMarket.MetalPrice(offer) || Plastic < EcoMarket.PlasticPrice(offer)) { reason = "Malzeme yetersiz"; return false; }
        reason = "Satın al"; return true;
    }
    /// <summary>Hands over produce for an order reward (EcoOrders). Returns false when the produce is missing.</summary>
    public bool DeliverTypedOrder(int cropKind, bool fish, int amount, int metal, int plastic)
    {
        bool taken = fish ? TryTakeCleanFish(amount) : TryTakeProduce((EcoCropCatalog.Kind)cropKind, amount);
        if (!taken) return false;
        ReturnMaterials(metal, plastic); return true;
    }
    public bool DeliverOrder(int food, int metal, int plastic)
    {
        if (food < 0 || Food < food) return false;
        if (food > 0 && !TryTakeCleanProduce(food)) return false;
        Metal += Mathf.Max(0, metal); Plastic += Mathf.Max(0, plastic);
        Changed?.Invoke();
        return true;
    }
    internal bool ExecuteMarketTrade(EcoMarket.Offer offer)
    {
        if (!CanMarketTrade(offer, out string reason)) { Notify(reason); return false; }
        if (offer == EcoMarket.Offer.SellProduce)
        { var price = EcoMarket.ProduceValue(SelectedSeed); if (!TryTakeProduce(SelectedSeed, 1)) return false; Metal += price.x; Plastic += price.y; }
        else if (offer == EcoMarket.Offer.SellFish) { if (!TryTakeCleanFish(1)) return false; Metal += 4; Plastic += 2; }
        else if (offer == EcoMarket.Offer.SellSeeds) { AddSeeds(SelectedSeed, -5); Plastic++; }
        else
        {
            if (!TrySpendMaterials(EcoMarket.MetalPrice(offer), EcoMarket.PlasticPrice(offer))) return false;
            switch (offer)
            {
                case EcoMarket.Offer.IronAmmo: MetalAmmo += 5; break;
                case EcoMarket.Offer.Seeds: AddSeeds(EcoCropCatalog.Kind.Cabbage, 5); break;
                case EcoMarket.Offer.CarrotSeeds: AddSeeds(EcoCropCatalog.Kind.Carrot, 5); break;
                case EcoMarket.Offer.TomatoSeeds: AddSeeds(EcoCropCatalog.Kind.Tomato, 5); break;
                case EcoMarket.Offer.TreeSeeds: AddSeeds(EcoCropCatalog.Kind.Tree, 5); break;
                case EcoMarket.Offer.SmallFilter: SmallFilters++; break;
                case EcoMarket.Offer.LargeFilter: LargeFilters++; break;
            }
        }
        Notify(EcoMarket.Titles[(int)offer] + " • İşlem tamamlandı"); Changed?.Invoke(); return true;
    }
    public bool UseAirFilter(bool large)
    {
        if (!CanOperate || (large ? LargeFilters <= 0 : SmallFilters <= 0)) return false;
        if (large) LargeFilters--; else SmallFilters--; Changed?.Invoke(); return true;
    }
    public static float DamageRate(Tool tool, VacuumMode mode, EnemyBrain.Species species)
    {
        if (tool == Tool.Recycler) return species == EnemyBrain.Species.Slime ? 30f : 0f;
        if (tool != Tool.Vacuum) return 0f;
        if (mode == VacuumMode.Water) return species == EnemyBrain.Species.Flame ? 40f : 0f;
        if (mode == VacuumMode.Disperse) return species == EnemyBrain.Species.Smoke || species == EnemyBrain.Species.Acid ? 32f : 0f;
        return species == EnemyBrain.Species.Slime ? 15f : 0f;
    }
    public void HitWithMetal(EnemyBrain enemy)
    {
        if (enemy == null) return;
        DamageEnemy(enemy, enemy.species == EnemyBrain.Species.Tin ? 45f : 8f);
        EcoSound.Play(enemy.species == EnemyBrain.Species.Tin ? "hit.tin" : "hit.iron", enemy.transform.position);
        enemy.StunFromMetal();
        enemy.ApplyKnockback(enemy.transform.position - owner.position, 1.15f);
        Notify(enemy.IsStunned ? "Teneke sersemledi • Yaklaş ve " + EcoKeys.Tag(EcoKeys.Action.Interact) + " ile küçük filtre tak" : "İsabet • " + enemy.DisplayName + " savruldu");
    }
    private void DamageEnemy(EnemyBrain enemy, float amount)
    {
        if (amount <= 0 || enemy.Health <= 0) return;
        enemy.TakeDamage(amount);
        if (Time.time >= nextHitFeedback)
        { Notify("İsabet • " + enemy.DisplayName + " • Can " + Mathf.CeilToInt(enemy.Health)); nextHitFeedback = Time.time + 0.2f; }
        if (enemy.Health <= 0) Changed?.Invoke();
    }
    // The vacuum picks its mode from what it is aimed at: clean water fills the tank, a fire or a young plant gets water, waste is
    // collected and each threat gets the mode that hurts it. Only an empty aim keeps the mode chosen with the mode key.
    private void AutoSelectMode()
    {
        VacuumMode? wanted = null;
        if (EcoIsoCamera.TryCursorHit(owner, out var hit)
            && Vector3.Distance(owner.position, hit.collider.bounds.ClosestPoint(owner.position)) <= 6f + Upgrades.VacuumRangeBonus)
        {
            var c = hit.collider;
            var enemy = c.GetComponentInParent<EnemyBrain>();
            var plant = c.GetComponentInParent<PlantedSeed>();
            var source = c.GetComponentInParent<WeaponWaterSource>();
            if (enemy != null) wanted = ModeAgainst(enemy.species);
            else if (c.GetComponentInParent<EcoFire>() != null) wanted = VacuumMode.Water;
            else if (plant != null) wanted = plant.IsMature || plant.IsWithered ? (VacuumMode?)null : VacuumMode.Water;
            else if (source != null) wanted = source.finiteVolume && Mode == VacuumMode.Water ? VacuumMode.Water : VacuumMode.Collect;
            else if (c.GetComponentInParent<EcoWaterNode>() is EcoWaterNode node)
                wanted = node.kind == EcoWaterNode.Kind.Tank && Mode == VacuumMode.Water ? VacuumMode.Water : VacuumMode.Collect;
            else if (c.GetComponentInParent<RecyclableResource>() != null) wanted = VacuumMode.Collect;
        }
        ToolAreaTargeting.ResourcePick areaPick;
        if (wanted == null && areaTargeting.TryResource(owner, AimOrigin, AimDir, 5f + Upgrades.VacuumRangeBonus,
            CurrentAreaAngle, processing, 0, out areaPick)) wanted = VacuumMode.Collect;
        if (wanted == null)
        {
            float best = 25f; Vector3 flat = new Vector3(AimDir.x, 0f, AimDir.z);
            foreach (var enemy in FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None))
            {
                var mode = enemy == null || enemy.State == EnemyBrain.Behaviour.Dead ? null : ModeAgainst(enemy.species);
                if (mode == null || !ToolAreaTargeting.Alive(enemy)
                    || !areaTargeting.HasClearPath(owner, AimOrigin, enemy.transform, ToolAreaTargeting.EnemyPoint(enemy))) continue;
                Vector3 to = enemy.transform.position - owner.position; to.y = 0f;
                if (to.magnitude > 6f + Upgrades.VacuumRangeBonus) continue;
                float angle = to.magnitude < 2.5f ? 0f : Vector3.Angle(flat, to);
                if (angle <= best) { best = angle; wanted = mode; }
            }
        }
        if (wanted == null || wanted.Value == Mode) return;
        Mode = wanted.Value; processing = null; progress = 0f; Changed?.Invoke();
    }
    private static VacuumMode? ModeAgainst(EnemyBrain.Species species)
    {
        foreach (VacuumMode mode in Enum.GetValues(typeof(VacuumMode)))
            if (DamageRate(Tool.Vacuum, mode, species) > 0f) return mode;
        return null;
    }
    /// <summary>[E] waters every young plant within reach from the tank, whichever tool is in hand.</summary>
    private bool TryWaterNearby()
    {
        var thirsty = new List<PlantedSeed>();
        foreach (var plant in FindObjectsByType<PlantedSeed>(FindObjectsSortMode.None))
            if (plant != null && !plant.IsMature && !plant.IsWithered && plant.moisture < 0.95f
                && (plant.transform.position - transform.position).sqrMagnitude <= 3.5f * 3.5f) thirsty.Add(plant);
        if (thirsty.Count == 0) return false;
        if (HasDirtyWater) { Notify("Depondaki su kirli, bitkiyi zehirler. Vakumla " + EcoKeys.Tag(EcoKeys.Action.Rotate) + " ile hattı temizle."); return true; }
        if (Water < 0.5f) { Notify("Su deposu boş. Vakumu göle ya da su deposuna tut, kendiliğinden dolar."); return true; }
        thirsty.Sort((a, b) => a.moisture.CompareTo(b.moisture));
        int watered = 0;
        foreach (var plant in thirsty)
        {
            // Same rate as the spray: 5 SB of water for a full root zone (3 SB with drip irrigation, EcoHomeSaving).
            float perFull = EcoHomeSaving.WaterPerFullWatering;
            float need = Mathf.Min(1f - plant.moisture, Water / perFull);
            if (need <= 0.01f) break;
            plant.WaterPlant(need, true); Water -= need * perFull; watered++; EcoHomeSaving.CountWaterSaved(need);
            Pulse(WeaponVisualEffects.Burst.Grow, plant.transform.position);
        }
        Notify(watered + " bitki sulandı • Depoda " + Mathf.FloorToInt(Water) + " SB su" + (watered < thirsty.Count ? " • Su yetmedi" : ""));
        Changed?.Invoke(); return true;
    }
    private static bool SprayActsOn(Collider c) => c.GetComponentInParent<EnemyBrain>() != null || c.GetComponentInParent<EcoFinaleFocus>() != null
        || c.GetComponentInParent<EcoFire>() != null || c.GetComponentInParent<PlantedSeed>() != null;
    private EnemyBrain SprayTarget(float range)
    {
        EnemyBrain best = null; float bestAngle = 25f;
        Vector3 flat = new Vector3(AimDir.x, 0f, AimDir.z);
        foreach (var enemy in FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None))
        {
            if (!ToolAreaTargeting.Alive(enemy) || DamageRate(Selected, Mode, enemy.species) <= 0f
                || !areaTargeting.HasClearPath(owner, AimOrigin, enemy.transform, ToolAreaTargeting.EnemyPoint(enemy))) continue;
            Vector3 to = enemy.transform.position - owner.position; to.y = 0f;
            if (to.magnitude > range) continue;
            float angle = to.magnitude < 2.5f ? 0f : Vector3.Angle(flat, to); // point-blank: inside the spray whatever the cursor
            if (angle <= bestAngle) { bestAngle = angle; best = enemy; }
        }
        return best;
    }
    private bool Aim(float range, out RaycastHit nearest, float radius = 0)
    {
        nearest = default; float closest = float.PositiveInfinity;
        var hits = radius > 0 ? Physics.SphereCastAll(AimOrigin, radius, AimDir, range, ~0, QueryTriggerInteraction.Ignore)
            : Physics.RaycastAll(AimOrigin, AimDir, range, ~0, QueryTriggerInteraction.Ignore);
        foreach (var hit in hits)
        {
            if (hit.transform.IsChildOf(owner) || hit.distance >= closest) continue;
            closest = hit.distance; nearest = hit;
        }
        return closest < float.PositiveInfinity;
    }
    private void FireSeedGun()
    {
        if (Time.time < nextShot) return;
        float unitCost = (MetalMode ? 3f : 2f) * Upgrades.SeedElectricity;
        if (Energy < unitCost) { Notify("Elektrik yetersiz. Şarj istasyonuna bağlan."); return; }
        if (MetalMode ? MetalAmmo <= 0 : SeedCount(SelectedSeed) <= 0)
        { Notify(MetalMode ? "Demir top bitti. Marketten metal karşılığında al." : "Tohum bitti. Hasat yap veya markete uğra."); return; }
        int count = 1;
        if (!MetalMode)
        {
            bool aimed = Aim(35, out var ground);
            for (int i = 0; i < count; i++)
            {
            var seed = GameObject.CreatePrimitive(PrimitiveType.Sphere); seed.name = "Flying Seed";
            seed.transform.position = AimOrigin; seed.transform.localScale = new Vector3(0.075f, 0.075f, 0.105f);
            Destroy(seed.GetComponent<Collider>()); seed.GetComponent<Renderer>().sharedMaterial = effectMaterial;
            float offset = i - (count - 1) * 0.5f;
            Vector3 direction = count == 1 ? AimDir : aimed
                ? (ground.point + AimRight * offset * 0.9f - AimOrigin).normalized
                : Quaternion.AngleAxis(offset * 8, Vector3.up) * AimDir;
            seed.AddComponent<PlayerSeedProjectile>().Launch(owner, this, direction);
            AddSeeds(SelectedSeed, -1);
            }
        }
        else
        {
            // Spawn at the camera ray to avoid firing through a wall next to the weapon barrel.
            var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere); ball.name = "Player Metal Ball";
            ball.transform.position = AimOrigin; ball.transform.localScale = Vector3.one * 0.12f;
            Destroy(ball.GetComponent<Collider>()); ball.GetComponent<Renderer>().sharedMaterial = effectMaterial;
            ball.AddComponent<PlayerMetalProjectile>().Launch(owner, this, AimDir); MetalAmmo--;
        }
        if (streamEffects != null) streamEffects.Shot(AimOrigin, AimDir, MetalMode);
        Energy -= unitCost * count; nextShot = Time.time + 0.5f; // GDD §11: at most two shots per second Changed?.Invoke();
    }
    public bool TryPlant(RaycastHit hit) => TryPlant(hit, SelectedSeed);
    public bool TryPlant(RaycastHit hit, EcoCropCatalog.Kind kind)
    {
        if (!EcoCropCatalog.Valid(kind) || !EcoDiscoveries.CanPlant(kind)) return false;
        if (hit.normal.y < 0.7f || (!EcoGround.IsSoil(hit.collider) && hit.collider.GetComponentInParent<PlantingSurface>() == null))
        {
            string surfaceName = EcoGround.SurfaceName(hit.collider);
            Notify(surfaceName.Length > 0 ? surfaceName : "Tohum için düz bir toprak yüzeyi gerekiyor."); return false;
        }
        bool tree = kind == EcoCropCatalog.Kind.Tree;
        var surface = hit.collider.GetComponentInParent<PlantingSurface>();
        if (tree && (hit.collider.GetComponentInParent<EcoFarm>() != null || (surface != null && !surface.allowTrees)))
        { Notify("Ağacı ekim yatağına değil, açık toprağa dik."); return false; }
        foreach (var nearby in Physics.OverlapSphere(hit.point + Vector3.up * 0.1f, tree ? 1.8f : 0.45f))
            if (nearby.GetComponentInParent<PlantedSeed>() != null || nearby.GetComponentInParent<EcoVegetation>() != null
                || (tree && nearby.GetComponentInParent<EcoStructure>() != null)) { Notify("Bitkiler ve yapılar arasında biraz boşluk bırak."); return false; }
        var planted = PlantedSeed.Create(hit.point + Vector3.up * 0.01f, kind);
        if (planted == null) return false;
        EcoSound.Play("plant.sow", hit.point);
        Notify("Tohum ekildi. Yanına git, " + EcoKeys.Tag(EcoKeys.Action.Interact) + " ile sula.");
        EcoDiscoveries.NotifyPlanting(planted); // may grant a field milestone; its message must not be overwritten
        return true;
    }
    public void Interact()
    {
        if (EcoUIFlow.InputBlocked || EcoMarketUI.BlocksGameplay || (vitals != null && vitals.IsRecovering)) return;
        CancelAutomaticCombat();
        if (Selected == Tool.Hands) holder?.PlayHandInteraction();
        if (EcoTutorialLesson.Current != null && EcoTutorialLesson.Current.TryUseTrainingCharger(this)) return;
        if (EcoFinale.Current != null && EcoFinale.Current.TryInteractAtTerminal(this)) return;
        if (EcoStory.Current != null && EcoStory.Current.TryInteract(this)) return;
        if (EcoHomeSaving.Current != null && EcoHomeSaving.Current.TryInteract(this)) return;
        if (EcoGlacierStation.Current != null && EcoGlacierStation.Current.TryInteract(this)) return;
        if (EcoPollutionInlet.TryInteract(this)) return;
        // GDD §11: the 4 s stun window is for closing in, not for pixel aiming; E fits the filter on a stunned Tin nearby.
        foreach (var stunned in FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None))
            if (stunned.IsStunned && (stunned.transform.position - transform.position).sqrMagnitude <= 3.5f * 3.5f) { stunned.InstallFilter(this); return; }
        // At the bank with empty hands, E fishes without aiming down at the water.
        if (Selected == Tool.Hands)
            foreach (var spot in FindObjectsByType<EcoFishingSpot>(FindObjectsSortMode.None))
                if (spot.Fisher == this || spot.CanFish(this)) { spot.Interact(this); return; }
        if (!Aim(3f, out var hit)) { NearbyFallback(); return; }
        var tin = hit.collider.GetComponentInParent<EnemyBrain>();
        if (tin != null && tin.species == EnemyBrain.Species.Tin) { tin.InstallFilter(this); return; }
        var fishing = hit.collider.GetComponentInParent<EcoFishingSpot>();
        if (fishing != null) { fishing.Interact(this); return; }
        var factory = hit.collider.GetComponentInParent<EcoFactory>();
        if (factory != null) { if (!factory.Filtered) factory.InstallFilter(this); else factory.ConvertToCleanPower(this); return; }
        var market = hit.collider.GetComponentInParent<EcoMarket>();
        if (market != null) { market.Interact(this); return; }
        // A broken building has no other use: [E] repairs it (what a recycling plant still holds is handed over first).
        var broken = hit.collider.GetComponentInParent<EcoStructure>();
        if (broken != null && broken.integrity <= 0f && EcoBuildingCatalog.Find(broken.buildingId) >= 0)
        {
            if (broken.TryGetComponent<EcoRecyclingFacility>(out var plant0)) plant0.Collect(this);
            broken.Repair(this); return;
        }
        var charger = hit.collider.GetComponentInParent<EcoChargingStation>();
        if (charger != null) { charger.Toggle(this); return; }
        var recycling = hit.collider.GetComponentInParent<EcoRecyclingFacility>();
        if (recycling != null) { recycling.Interact(this); return; }
        var farm = hit.collider.GetComponentInParent<EcoFarm>();
        if (farm != null) { if (!TryWaterNearby()) Notify("Tohum silahıyla tarlaya ekim yap. Temiz su hattı otomatik sular."); return; }
        var waterStore = hit.collider.GetComponentInParent<EcoWaterNode>();
        if (waterStore != null)
        {
            if (waterStore.leaking && EcoHomeSaving.TryRepair(waterStore, this)) return;
            if (waterStore.kind == EcoWaterNode.Kind.Purifier) { waterStore.ToggleReturn(this); return; }
            float filled = waterStore.FillWeapon(this);
            if (filled > 0) Notify(filled.ToString("0") + " temiz su dolduruldu.");
            else if (Water >= maximumWater) Notify("Silahın su deposu dolu.");
            return;
        }
        var plant = hit.collider.GetComponentInParent<PlantedSeed>();
        if (plant == null) { NearbyFallback(); return; }
        if (plant.IsMature && TotalSeeds + 1 > Upgrades.SeedCapacity)
        { Notify("Tohum depon dolu. Marketten kapasite geliştir veya fazla tohumları sat."); return; }
        if (plant.TryHarvest(out int seeds, out int food))
        { AddSeeds(plant.kind, seeds); Food += food; Notify("Hasat: +" + seeds + " " + EcoCropCatalog.Get(plant.kind).Name + " tohumu, +" + food + " ürün"); if (food > 0) { cleanProduce[(int)plant.kind] += food; EcoDiscoveries.NotifyCleanHarvest(plant); } else CollectedOrganicWaste++; Changed?.Invoke(); }
        else if (Selected == Tool.Recycler && Energy >= 2f && plant.TryCompost())
        { StopCharging(); Energy -= 2f; Compost++; Notify("Kuruyan bitki gübreye dönüştürüldü."); Changed?.Invoke(); }
        else TryWaterNearby();
    }
    /// <summary>E without a usable aim: harvest a ripe plant within 3.5 m, otherwise open a market within reach.</summary>
    private void NearbyFallback()
    {
        PlantedSeed ripe = null; float best = 3.5f * 3.5f;
        foreach (var plant in FindObjectsByType<PlantedSeed>(FindObjectsSortMode.None))
        {
            if (plant == null || !plant.IsMature) continue;
            float d = (plant.transform.position - transform.position).sqrMagnitude;
            if (d < best) { best = d; ripe = plant; }
        }
        if (ripe != null)
        {
            if (TotalSeeds + 1 > Upgrades.SeedCapacity) { Notify("Tohum depon dolu. Marketten kapasite geliştir veya fazla tohumları sat."); return; }
            if (ripe.TryHarvest(out int seeds, out int food))
            {
                AddSeeds(ripe.kind, seeds); Food += food;
                Notify("Hasat: +" + seeds + " " + EcoCropCatalog.Get(ripe.kind).Name + " tohumu, +" + food + " ürün");
                if (food > 0) { cleanProduce[(int)ripe.kind] += food; EcoDiscoveries.NotifyCleanHarvest(ripe); } else CollectedOrganicWaste++;
                Changed?.Invoke();
            }
            return;
        }
        if (TryWaterNearby()) return;
        NearbyMarket()?.Interact(this);
    }
    /// <summary>[E] next to the market opens it even when the cursor points elsewhere.</summary>
    private EcoMarket NearbyMarket()
    {
        foreach (var shop in FindObjectsByType<EcoMarket>(FindObjectsSortMode.None)) if (shop.CanReach(this)) return shop;
        return null;
    }
    private bool TryFertilize()
    {
        if (Compost <= 0 || Energy < 2f || !Aim(3f, out var hit)) return false;
        var plant = hit.collider.GetComponentInParent<PlantedSeed>();
        if (plant == null || !plant.Fertilize()) return false;
        StopCharging(); Compost--; Energy -= 2f; EcoSound.Play("plant.fertilize", hit.point); Notify("Organik gübre: büyüme desteği ve 120 saniye böcek koruması."); Changed?.Invoke(); return true;
    }
    /// <summary>Where the last <see cref="ContextHint"/> is about: the top of the thing (GDD v5 §21, "Geri bildirim 12":
    /// the hint is drawn there in the world). False when the hint has no place (it then stays in the HUD panel).</summary>
    public bool ContextAnchored { get; private set; }
    public Vector3 ContextTop { get; private set; }
    public Vector3 LastScanTop { get; private set; }
    public float LastScanTime { get; private set; } = -99f;

    private static Vector3 TopOf(Collider collider, Vector3 point)
    {
        if (collider == null || EcoGround.IsGround(collider)) return point + Vector3.up * 0.6f;
        var b = collider.bounds;
        // Wide things (a lake, a field) are labelled where the cursor is, not at their far-away centre.
        Vector3 at = Mathf.Max(b.extents.x, b.extents.z) > 5f ? point : b.center;
        return new Vector3(at.x, Mathf.Min(b.max.y, point.y + 6f) + 0.35f, at.z);
    }

    public string ContextHint()
    {
        ContextAnchored = false;
        // Things used by standing next to them get a prompt even when the cursor points elsewhere.
        string near = EcoStory.Current != null ? EcoStory.Current.Prompt(this) : "";
        if (near.Length == 0 && EcoHomeSaving.Current != null) near = EcoHomeSaving.Current.Prompt(this);
        if (near.Length > 0) { ContextAnchored = true; ContextTop = owner.position + Vector3.up * 2.3f; return near; }
        var shop = NearbyMarket();
        if (shop != null)
        {
            var shopBody = shop.GetComponentInChildren<Collider>();
            ContextAnchored = true; ContextTop = shopBody != null ? TopOf(shopBody, shopBody.bounds.center) : shop.transform.position + Vector3.up * 3f;
            return shop.Describe();
        }
        if (view == null || !Aim(12f, out var hit)) return "";
        ContextAnchored = true; ContextTop = TopOf(hit.collider, hit.point);
        var fishing = hit.collider.GetComponentInParent<EcoFishingSpot>();
        if (fishing != null) return fishing.Describe();
        var factory = hit.collider.GetComponentInParent<EcoFactory>();
        if (factory != null) return factory.Describe();
        var fire = hit.collider.GetComponentInParent<EcoFire>();
        if (fire != null) return fire.Describe();
        var market = hit.collider.GetComponentInParent<EcoMarket>();
        if (market != null) return market.Describe();
        var recycling = hit.collider.GetComponentInParent<EcoRecyclingFacility>();
        var structure = hit.collider.GetComponentInParent<EcoStructure>();
        string damage = structure != null ? structure.DamageLine : "";
        if (recycling != null) return recycling.Describe() + damage;
        var farm = hit.collider.GetComponentInParent<EcoFarm>();
        if (farm != null) return farm.Describe() + damage;
        var waterStore = hit.collider.GetComponentInParent<EcoWaterNode>();
        if (waterStore != null) return waterStore.Describe() + damage;
        var power = hit.collider.GetComponentInParent<EcoPowerNode>();
        if (power != null)
            return power.Describe() + damage + (power.kind == EcoPowerNode.Kind.Charger && hit.distance <= 3f
                ? (ChargingStation != null ? "\n" + EcoKeys.Tag(EcoKeys.Action.Interact) + " Şarjı bırak" : "\n" + EcoKeys.Tag(EcoKeys.Action.Interact) + " Silahı şarj et") : "");
        var plant = hit.collider.GetComponentInParent<PlantedSeed>();
        if (plant != null)
            return plant.Status + " • Su %" + Mathf.RoundToInt(plant.moisture * 100) + " • Büyüme %" + Mathf.RoundToInt(plant.growth * 100)
                + (plant.IsMature ? (Vector3.Distance(plant.transform.position, transform.position) <= 3.5f ? "\n" + EcoKeys.Tag(EcoKeys.Action.Interact) + " Hasat et" : "\nHasat için yaklaş") : "")
                + (!plant.IsMature && !plant.IsWithered && plant.moisture < 0.95f
                    ? (Vector3.Distance(plant.transform.position, transform.position) <= 3.5f ? "\n" + EcoKeys.Tag(EcoKeys.Action.Interact) + " Sula (depodan)" : "\nSulamak için yaklaş") : "")
                + (hit.distance <= 3f && plant.IsWithered && Selected == Tool.Recycler ? "\n" + EcoKeys.Tag(EcoKeys.Action.Interact) + " Gübreye dönüştür" : "")
                + (hit.distance <= 3f && !plant.IsWithered && !plant.IsMature && Selected == Tool.Recycler && Compost > 0 ? "\n" + EcoKeys.Tag(EcoKeys.Action.Rotate) + " Gübrele" : "");
        if (hit.collider.GetComponentInParent<WeaponWaterSource>() is WeaponWaterSource water) return water.Describe();
        var waste = hit.collider.GetComponentInParent<RecyclableResource>();
        if (waste != null) return waste.requiredRecyclerRank > 0 ? "Büyük atık • Geri dönüşüm işleme kademesi " + waste.requiredRecyclerRank : "Atık • Vakumla topla veya geri dönüştür";
        var tree = hit.collider.GetComponentInParent<EcoVegetation>();
        if (tree != null) return "Ağaç • Sağlık %" + Mathf.RoundToInt(tree.health * 100) + "\nHavayı ve toprağı iyileştirir, canlılara yaşam alanı sağlar";
        var enemy = hit.collider.GetComponentInParent<EnemyBrain>();
        return enemy == null ? "" : enemy.IsStunned ? "Teneke • Sersemleme " + enemy.StunRemaining.ToString("0.0") + " sn\n" + EcoKeys.Tag(EcoKeys.Action.Interact) + " Küçük hava filtresi tak"
            : enemy.DisplayName + " • Can " + Mathf.CeilToInt(enemy.Health);
    }
    // GDD §13: text stays long enough to read (about 14 characters per second, at least 3 s); a character's spoken
    // line ("Çocuk: …") gets half again as long, so dialogue no longer vanishes mid-sentence.
    private void Notify(string text)
    {
        if (text.IndexOf("yetersiz", StringComparison.Ordinal) >= 0 || text.StartsWith("Su bitti") || text.StartsWith("Demir top bitti") || text.StartsWith("Tohum bitti")) EcoSound.Play("tool.empty");
        float seconds = Mathf.Clamp(text.Length / 14f, 3f, 9f);
        if (text.StartsWith("Çocuk")) seconds = Mathf.Min(12f, seconds * 1.5f);
        jamShown = Time.time < jamUntil && (text == JamMessage || text == FlushMessage);
        if (jamShown) seconds = jamUntil - Time.time + 1.5f;
        Feedback = text; FeedbackUntil = Time.time + seconds;
    }
    private void Scan()
    {
        int known = EcoDiscoveries.Count;
        var here = EcoRegion.At(owner.position);
        bool hereNew = here != null && !EcoDiscoveries.Has("region." + here.Key);
        EcoDiscoveries.DiscoverRegion(here);
        bool aimed = Aim(40f, out var hit);
        var there = aimed ? EcoRegion.At(hit.point) : null;
        bool thereNew = there != null && there != here && !EcoDiscoveries.Has("region." + there.Key);
        if (!aimed) LastScan = EcoRegion.At(owner.position)?.Describe() ?? "Bölge dışında • Hedef yok";
        else
        {
            EcoDiscoveries.DiscoverRegion(EcoRegion.At(hit.point));
            var enemy = hit.collider.GetComponentInParent<EnemyBrain>();
            var water = hit.collider.GetComponentInParent<WeaponWaterSource>();
            var scrap = hit.collider.GetComponentInParent<RecyclableResource>();
            var plant = hit.collider.GetComponentInParent<PlantedSeed>();
            var power = hit.collider.GetComponentInParent<EcoPowerNode>();
            var waterStore = hit.collider.GetComponentInParent<EcoWaterNode>();
            var recycling = hit.collider.GetComponentInParent<EcoRecyclingFacility>();
            var farm = hit.collider.GetComponentInParent<EcoFarm>();
            LastScan = recycling != null ? recycling.Describe() : farm != null ? farm.Describe() : waterStore != null ? waterStore.Describe() : power != null ? power.Describe() : plant != null ? ContextHint() : enemy != null ? enemy.DisplayName + " | Can: " + Mathf.CeilToInt(enemy.Health) + " | " + enemy.StateName
                : water != null ? water.Describe()
                : scrap != null ? "Geri dönüştürülebilir: " + scrap.metal + " metal, " + scrap.plastic + " plastik, " + scrap.organic + " organik"
                : EcoRegion.At(hit.point)?.Describe() ?? hit.collider.name;
            if (hit.collider.GetComponentInParent<EcoFactory>() is EcoFactory factory) LastScan = factory.Describe();
            if (hit.collider.GetComponentInParent<EcoFire>() is EcoFire fire) LastScan = fire.Describe();
            if (hit.collider.GetComponentInParent<EcoFishingSpot>() is EcoFishingSpot fishing) LastScan = fishing.Describe();
        }
        LastScanTime = Time.time;
        LastScanTop = aimed ? TopOf(hit.collider, hit.point) : owner.position + Vector3.up * 2.3f;
        // Feedback (GDD v5 §21, "Geri bildirim 11"): the scan is seen on the ground and at the target.
        string found = EcoDiscoveries.Count <= known ? null : thereNew ? there.regionName : hereNew ? here.regionName : "yeni tarif";
        EcoScanFx.Pulse(owner.position, AimOrigin, aimed, aimed ? hit.point : Vector3.zero, aimed ? hit.collider : null, found);
        Scanned?.Invoke(LastScan); Changed?.Invoke();
    }
    private void ShowStream(Vector3 target, bool contact, Vector3 normal, float seconds, Collider aimed = null)
    {
        if (streamEffects == null) return;
        // Drawing water up from a lake or a tank shows blue droplets instead of dust.
        bool filling = Selected == Tool.Vacuum && Mode == VacuumMode.Collect && aimed != null
            && (aimed.GetComponentInParent<WeaponWaterSource>() != null || aimed.GetComponentInParent<EcoWaterNode>() != null);
        var flow = Selected == Tool.Recycler ? WeaponVisualEffects.Flow.Recycle
            : Mode == VacuumMode.Water ? WeaponVisualEffects.Flow.Water
            : Mode == VacuumMode.Disperse ? WeaponVisualEffects.Flow.Disperse
            : filling ? WeaponVisualEffects.Flow.Fill : WeaponVisualEffects.Flow.Collect;
        streamEffects.Show(flow, AimOrigin, target, contact, normal, seconds);
    }

    private void Pulse(WeaponVisualEffects.Burst kind, Vector3 at, Color? tint = null) { if (streamEffects != null) streamEffects.Pulse(kind, at, tint); }

    // The right mode on a threat gets a burst in the mode's colour (steam on Alev); the wrong mode only a grey puff.
    private void HitFeedback(EnemyBrain enemy, Vector3 at, bool effective)
    {
        if (!effective) { Pulse(WeaponVisualEffects.Burst.Fizzle, at); return; }
        if (Selected == Tool.Vacuum && Mode == VacuumMode.Water) { Pulse(WeaponVisualEffects.Burst.Steam, at); return; }
        Color tint = Selected == Tool.Recycler ? new Color(0.55f, 1f, 0.45f, 0.95f)
            : Mode == VacuumMode.Disperse ? new Color(0.95f, 0.98f, 1f, 0.95f) : new Color(1f, 0.85f, 0.45f, 0.95f);
        Pulse(WeaponVisualEffects.Burst.Hit, at, tint);
    }
    private void ResetProcessing() { processing = null; progress = 0; if (streamEffects != null) streamEffects.Stop(); }
    private void OnDisable()
    {
        CancelAutomaticCombat();
        if (areaIndicator != null) areaIndicator.Hide();
        if (flashlight != null) flashlight.Suspend();
        ResetProcessing(); StopCharging(); EcoMarketUI.CloseFor(this);
    }

    [Serializable]
    private sealed class SessionData
    {
        public int version = 3;
        public int selected, mode; public bool metalMode, flashlightOn;
        public int[] produce;
        public float energy, water;
        public bool dirtyWater;
        public int metalAmmo, seeds, metal, plastic, rawMetal, rawPlastic, food, compost;
        public int organic, organicRemainder, yep, smallFilters, largeFilters;
        public int[] upgrades;
        public int[] otherSeeds;
        public int selectedSeed;
        public int cleanFish, dirtyFish;
    }

    public string CaptureSessionJson()
    {
        var data = new SessionData
        {
            produce = (int[])cleanProduce.Clone(), selected = (int)Selected, mode = (int)Mode, metalMode = MetalMode,
            flashlightOn = flashlight == null || flashlight.SwitchedOn,
            energy = Energy, water = Water, metalAmmo = MetalAmmo, seeds = Seeds,
            metal = Metal, plastic = Plastic, rawMetal = CollectedMetalScrap,
            rawPlastic = CollectedPlasticScrap, food = Food, compost = Compost, dirtyWater = dirtyWater,
            organic = CollectedOrganicWaste, organicRemainder = ProcessedOrganicRemainder, yep = Progression.Experience,
            smallFilters = SmallFilters, largeFilters = LargeFilters, upgrades = Upgrades.Capture(), otherSeeds = (int[])otherSeeds.Clone(), selectedSeed = (int)SelectedSeed,
            cleanFish = CleanFish, dirtyFish = DirtyFish
        };
        return JsonUtility.ToJson(data);
    }

    public void SaveSession()
    {
        if (EcoWorldSave.Current != null) { EcoWorldSave.Current.QuickSave(); return; }
        PlayerPrefs.SetString(sessionKey, CaptureSessionJson()); PlayerPrefs.Save();
    }
    public void LoadSession()
    {
        if (EcoWorldSave.Current != null) { EcoWorldSave.Current.QuickLoad(); return; }
        if (PlayerPrefs.HasKey(sessionKey)) RestoreSessionJson(PlayerPrefs.GetString(sessionKey));
    }
    public bool RestoreSessionJson(string json)
    {
        if (string.IsNullOrEmpty(json) || Progression == null || Upgrades == null) return false;
        SessionData data;
        try { data = JsonUtility.FromJson<SessionData>(json); }
        catch (ArgumentException) { return false; }
        if (data == null || !EcoRegion.Finite(data.energy) || !EcoRegion.Finite(data.water)) return false;
        CancelAutomaticCombat();
        StopCharging();
        Progression.Restore(data.yep); Upgrades.Restore(data.upgrades);
        Energy = Mathf.Clamp(data.energy, 0f, maximumEnergy); Water = Mathf.Clamp(data.water, 0f, maximumWater);
        MetalAmmo = Mathf.Max(0, data.metalAmmo); Seeds = Mathf.Max(0, data.seeds);
        Array.Clear(otherSeeds, 0, otherSeeds.Length);
        if (data.otherSeeds != null) for (int i = 0; i < Mathf.Min(otherSeeds.Length, data.otherSeeds.Length); i++) otherSeeds[i] = Mathf.Max(0, data.otherSeeds[i]);
        SelectedSeed = EcoCropCatalog.Valid((EcoCropCatalog.Kind)data.selectedSeed) ? (EcoCropCatalog.Kind)data.selectedSeed : EcoCropCatalog.Kind.Cabbage;
        Metal = Mathf.Max(0, data.metal); Plastic = Mathf.Max(0, data.plastic);
        CollectedMetalScrap = Mathf.Max(0, data.rawMetal); CollectedPlasticScrap = Mathf.Max(0, data.rawPlastic);
        Array.Clear(cleanProduce, 0, cleanProduce.Length);
        if (data.produce != null) for (int i = 0; i < Mathf.Min(3, data.produce.Length); i++) cleanProduce[i] = Mathf.Max(0, data.produce[i]);
        else cleanProduce[0] = Mathf.Max(0, data.food);
        Food = cleanProduce[0] + cleanProduce[1] + cleanProduce[2]; Compost = Mathf.Max(0, data.compost);
        CleanFish = Mathf.Clamp(data.cleanFish, 0, 20); DirtyFish = Mathf.Clamp(data.dirtyFish, 0, 20 - CleanFish);
        CollectedOrganicWaste = Mathf.Max(0, data.organic); ProcessedOrganicRemainder = Mathf.Clamp(data.organicRemainder, 0, 2);
        SmallFilters = Mathf.Clamp(data.smallFilters, 0, 20); LargeFilters = Mathf.Clamp(data.largeFilters, 0, 10);
        dirtyWater = data.dirtyWater;
        ResetProcessing();
        Mode = (VacuumMode)Mathf.Clamp(data.mode, 0, 2); MetalMode = data.metalMode;
        if (flashlight != null) flashlight.SetSwitch(data.version < 3 || data.flashlightOn);
        restoringTool = true; SelectTool(Mathf.Clamp(data.selected, 0, ToolCount - 1)); restoringTool = false;
        Changed?.Invoke(); return true;
    }
}
