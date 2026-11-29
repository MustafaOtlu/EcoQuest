using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>Six permanent achievements; conditions must continuously hold for 120 simulation seconds.</summary>
public sealed class EcoProjects : MonoBehaviour
{
    public const float VerifySeconds = 120f;
    public const int RewardYep = 40;
    public static EcoProjects Current { get; private set; }
    public delegate bool Check(out string status);
    public sealed class Project
    {
        public string name, concept, goal, fact, symptom, cause, action, status = "";
        public float held;
        public bool done, met;
        public Check check;
    }
    private readonly List<Project> projects = new List<Project>();
    public IReadOnlyList<Project> All => projects;
    public int CompletedCount => projects.Count(p => p.done);
    public float Readiness => projects.Count == 0 ? 0f : (float)CompletedCount / projects.Count;
    public bool PanelOpen { get; private set; }
    public float ChargedEnergy { get; set; }
    public bool Charged { get => ChargedEnergy >= 10f; set { if (value) ChargedEnergy = Mathf.Max(10f, ChargedEnergy); else ChargedEnergy = 0; } }
    public bool WasBurning { get; set; }
    public int SelectedIndex { get; set; }
    public int[] HintLevels { get; private set; } = new int[6];
    public Vector3 HintPosition { get; private set; }
    public float HintUntil { get; private set; }
    public event Action<int> Completed;
    private readonly Dictionary<int, float> chargeObserved = new Dictionary<int, float>();
    private float accumulated, nextScan, scanSeconds;
    private PlayerWeaponSystem player;
    private EcoRegion[] regions = Array.Empty<EcoRegion>();
    private EcoPowerNode[] power = Array.Empty<EcoPowerNode>();
    private EcoWaterNode[] water = Array.Empty<EcoWaterNode>();
    private Vector2 scroll;
    private string cardTitle = "", cardText = "";
    private float cardUntil;
    private bool showLearningCard;
    private GUIStyle journalHeading, journalFootnote;
    private readonly List<JournalRow> journalRows = new List<JournalRow>(6);
    private readonly List<Rect> noticeObstacles = new List<Rect>();
    private struct JournalRow
    {
        public float heading, goal, status, hint, height;
        public bool stackedActions;
    }

    private void Awake()
    {
        Current = this;
        if (GetComponent<EcoEnergyTutorial>() == null) gameObject.AddComponent<EcoEnergyTutorial>();
        if (GetComponent<EcoDiscoveries>() == null) gameObject.AddComponent<EcoDiscoveries>();
        if (GetComponent<EcoStory>() == null) gameObject.AddComponent<EcoStory>();
        if (GetComponent<EcoHomeSaving>() == null) gameObject.AddComponent<EcoHomeSaving>();
        if (GetComponent<EcoCarbonFootprint>() == null) gameObject.AddComponent<EcoCarbonFootprint>();
        if (GetComponent<EcoTransformationMoment>() == null) gameObject.AddComponent<EcoTransformationMoment>();
        if (GetComponent<EcoExpertDemo>() == null) gameObject.AddComponent<EcoExpertDemo>();
        if (FindFirstObjectByType<EcoGameMenu>() == null) gameObject.AddComponent<EcoGameMenu>();
        if (GetComponent<EcoRun>() == null) gameObject.AddComponent<EcoRun>();
        Add("Mahalleye ilk enerji", "Üretim, kablo ve şarj",
            "Kendi güneş panelini, bataryanı ve şarj istasyonunu kur; iki kabloyu bağla, 10 EB şarj al ve ağı çalışır tut.",
            "Araç elektriği kısıtlı; hazırlık için yerel bir şebeke gerekiyor.",
            "Üretim, depolama ve tüketim ayrı parçalardır.",
            "Başlangıç görevindeki sırayı izle: güneş paneli → batarya → kablo → şarj istasyonu → kablo → 10 EB şarj.",
            "Panel üretir, batarya fazlayı saklar, kablo taşır. Güneşsiz zamanda üretim ve depo aynı şey değildir.", EnergyCheck);
        Add("Gölü canlandır", "Kaynak müdahalesi ve arıtma",
            "Fabrika Gölü'nün girişi kapalı, kendi pompa–arıtma–deposu çalışıyor; su kalitesi en az 70.",
            "Doğu kıyısında tortu ve azalan balık görülüyor.",
            "Sürekli kirli giriş varken yalnız su toplamak sorunu çözmez.",
            "Girişi kapat; kıyıya pompa kur (göle boru gerekmez, suyu kendi çeker). Pompa→arıtma kirli boru, arıtma→depo temiz boru. Elektrik ver, arıtmada [E] ile göle dönüşü aç.",
            "Kaynağı azaltma ile arıtma birbirini tamamlar. Depolanan suyu aynı anda göle dönmüş sayamayız.", LakeCheck);
        Add("Ormanı toparla", "Bitki örtüsü ve habitat",
            "Yerel bitki örtüsü en az %60, habitat %50; yangın yok ve sağlıklı ekim var.",
            "Ormanda sessizlik, zarar görmüş ağaçlar ve seyrek örtü var.",
            "Yangın ve kirli toprak yeni canlıların yerleşmesini zorlaştırır.",
            "Ormanda mevcut yangını söndür, uygun sağlıklı ağaç dik ve bakımını sürdür.",
            "Habitat yalnız ağaç adedi değildir. Uygun örtü, su ve temiz toprak kuşları ve kelebekleri geri getirir.", GroveCheck);
        Add("Sanayiyi dönüştür", "Filtre ve temiz enerji",
            "Yerel fabrikaların filtreleri ve enerji dönüşümü etkin; hava kalitesi en az 70.",
            "Baca dumanı görüşü ve yakın bitkileri etkiliyor.",
            "Parçacık filtresi karbonu ortadan kaldırmaz; yakıt dönüşümü ayrıca gerekir.",
            "Sanayide büyük filtre ve dönüşüm paketi uygula; çalışan temiz şebekeye bağla.",
            "Hava filtresi ve karbon azaltımı farklıdır. Temiz enerjiye dönüşen fabrika enerjisizken kirli yakıta dönmez.", IndustryCheck);
        Add("Yerleşimi dayanıklı yap", "Kesintide hizmet ve rezerv",
            "Bir üretici kapalıyken aynı ağdaki pompa, arıtma ve şarj çalışabilir; 120 sn su/elektrik rezervi.",
            "Hava değişince tek üretim kaynağına bağlı hizmetler durabilir.",
            "Kapasite etiketi dolu depo anlamına gelmez; bağlı rezerv ve debi gerekir.",
            "Bir üreticiyi kontrol panelinden kapat; yedek üretim/batarya ve temiz depo ile hizmeti sürdür.",
            "Yenilenebilir üretim hava koşullarına bağlıdır. Güvenilir başka kaynak ve rezerv birlikte dayanıklılık sağlar.", ResilienceCheck);
        Add("Buzulu koru", "Dünya karbonu ve ölçüm",
            "İzleme istasyonu etkin; alan ağırlıklı karbon en çok 20 ve erime artmıyor.",
            "Buzuldaki ölçüm çizgisi geri çekiliyor.",
            "İstasyon ölçer; karbonu kendiliğinden düşürmez.",
            "Buzul istasyonunu etkinleştir; emisyon dönüşümü ve habitatla dünya karbonunu azalt.",
            "Yerel çevre kararları birlikte iklim baskısını değiştirir. Bu endeksler oyunun stilize modelidir.", GlacierCheck);
    }
    private void Add(string name, string concept, string goal, string symptom, string cause, string action, string fact, Check check)
    { projects.Add(new Project { name = name, concept = concept, goal = goal, symptom = symptom, cause = cause, action = action, fact = fact, check = check }); }
    private void OnDestroy() { if (Current == this) Current = null; EcoUIFlow.SetPanel(this, false); }
    private void OnDisable() { PanelOpen = false; EcoUIFlow.SetPanel(this, false); }
    public void SetOpen(bool open) { PanelOpen = open; EcoUIFlow.SetPanel(this, open); }
    public void RestoreHints(int selected, int[] hints)
    {
        SelectedIndex = Mathf.Clamp(selected, 0, 5); HintLevels = new int[6];
        if (hints != null) for (int i = 0; i < Mathf.Min(6, hints.Length); i++) HintLevels[i] = Mathf.Clamp(hints[i], 0, 3);
        HintUntil = 0;
    }

    private void Update()
    {
        var keyboard = Keyboard.current;
        if (keyboard != null && EcoKeys.Pressed(EcoKeys.Action.Journal) && !PlayerController.Paused) SetOpen(!PanelOpen);
        if (keyboard != null && keyboard.escapeKey.wasPressedThisFrame && PanelOpen) { EcoUIFlow.ConsumeEscape(); SetOpen(false); }
        if (PanelOpen && !EcoUIFlow.IsPanel(this)) PanelOpen = false;
        accumulated += Time.deltaTime;
        if (Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + 0.5f; scanSeconds = accumulated; accumulated = 0;
        regions = FindObjectsByType<EcoRegion>(FindObjectsSortMode.None);
        power = FindObjectsByType<EcoPowerNode>(FindObjectsSortMode.None);
        water = FindObjectsByType<EcoWaterNode>(FindObjectsSortMode.None);
        if (player == null) player = FindFirstObjectByType<PlayerWeaponSystem>();
        ObserveCharge();
        for (int i = 0; i < projects.Count; i++)
        {
            var project = projects[i]; project.met = project.check(out project.status);
            if (project.done) { player?.Progression?.AwardOnce("project." + i, RewardYep); continue; }
            project.held = project.met ? Mathf.Min(VerifySeconds, project.held + scanSeconds) : 0f;
            if (project.held < VerifySeconds) continue;
            project.done = true; showLearningCard = true; cardTitle = project.name; cardText = project.fact; cardUntil = Time.unscaledTime + 14f;
            player?.Progression?.AwardOnce("project." + i, RewardYep);
            player?.ShowFeedback("PROJE TAMAMLANDI • " + project.name + " • +40 YEP");
            if (i == 1) EcoDiscoveries.Remember("recipe.hydro");
            Completed?.Invoke(i);
        }
    }
    private void ObserveCharge()
    {
        var lesson = EcoEnergyTutorial.Current;
        if (lesson != null && lesson.initialized && projects.Count > 0 && !projects[0].done)
        {
            ChargedEnergy = Mathf.Clamp(lesson.chargedEnergy, 0f, 10f);
            return;
        }
        foreach (var station in FindObjectsByType<EcoChargingStation>(FindObjectsSortMode.None))
        {
            int id = station.GetInstanceID(); chargeObserved.TryGetValue(id, out float observed);
            ChargedEnergy = Mathf.Clamp(ChargedEnergy + Mathf.Max(0, station.TotalDeliveredEnergy - observed), 0f, 10f);
            chargeObserved[id] = station.TotalDeliveredEnergy;
        }
    }
    public void ResetChargeObservation() { chargeObserved.Clear(); foreach (var station in FindObjectsByType<EcoChargingStation>(FindObjectsSortMode.None)) chargeObserved[station.GetInstanceID()] = station.TotalDeliveredEnergy; }
    // Regions are found by kind, not by name, so a rolled or reshuffled valley still resolves its goals. With two
    // regions of a kind (two lakes) the most polluted one is the one a project is about.
    private static EcoRegion Region(EcoRegionInfo.Kind kind) => EcoRun.RegionOf(kind);
    public EcoRegion GroveRegion => Region(EcoRegionInfo.Kind.Grove) ?? Region(EcoRegionInfo.Kind.Wind);
    private static bool Generator(EcoPowerNode node) => node.kind == EcoPowerNode.Kind.Solar || node.kind == EcoPowerNode.Kind.Wind || node.kind == EcoPowerNode.Kind.Hydro;
    private static bool Supported(EcoPowerNode node, float demand) => node != null && node.Operational
        && (node.NetworkGeneration >= demand || node.NetworkStored >= Mathf.Max(1f, demand));

    private bool EnergyCheck(out string status)
    {
        var lesson = EcoEnergyTutorial.Current;
        if (lesson != null && lesson.Active)
        {
            status = lesson.StepText;
            return false;
        }
        foreach (var charger in power)
        {
            if (!charger.Operational || charger.kind != EcoPowerNode.Kind.Charger) continue;
            if (lesson != null && lesson.initialized && !projects[0].done && !lesson.MatchesNetwork(charger)) continue;
            var circuit = EcoPowerGrid.ComponentOf(charger).ToArray();
            bool producer = circuit.Any(Generator), battery = circuit.Any(n => n.kind == EcoPowerNode.Kind.Battery);
            float rate = charger.TryGetComponent<EcoChargingStation>(out var station) ? station.chargeRate : 4f;
            if (!producer || !battery || !Supported(charger, rate)) continue;
            status = "Gerçek şarj " + ChargedEnergy.ToString("0.0") + "/10 EB • Ağ beslemesi hazır";
            return Charged;
        }
        status = "Üretici + batarya + şarj aynı çalışan ağda olmalı; boş rezerv yeterli değildir";
        return false;
    }
    private bool LakeCheck(out string status)
    {
        var lake = Region(EcoRegionInfo.Kind.Lake);
        if (lake == null) { status = "Fabrika Gölü bulunamadı"; return false; }
        if (!EcoDiscoveries.InletRemediated(lake)) { status = "Doğu kıyısındaki kirletici girişi kapat " + EcoKeys.Tag(EcoKeys.Action.Interact) + ""; return false; }
        foreach (var intake in water)
        {
            if (!intake.Operational || intake.kind != EcoWaterNode.Kind.Intake || intake.SourceRegion != lake) continue;
            var inletPower = intake.GetComponent<EcoPowerNode>();
            foreach (var purifier in water)
            {
                if (!purifier.Operational || purifier.kind != EcoWaterNode.Kind.Purifier || !purifier.returnToLake || purifier.SourceRegion != lake) continue;
                if (!EcoWaterGrid.AreConnected(intake, purifier, EcoWaterNode.Fluid.Dirty)) continue;
                var purifierPower = purifier.GetComponent<EcoPowerNode>();
                if (!EcoPowerGrid.AreConnected(inletPower, purifierPower)
                    || !Supported(inletPower, intake.litresPerSecond * intake.electricityPerLitre)
                    || !Supported(purifierPower, purifier.litresPerSecond * purifier.electricityPerLitre)) continue;
                bool tank = water.Any(t => t.Operational && t.kind == EcoWaterNode.Kind.Tank && EcoWaterGrid.AreConnected(purifier, t, EcoWaterNode.Fluid.Clean));
                if (!tank || purifier.LastProcessedClean <= 0f) continue;
                status = "Fabrika Gölü su kalitesi " + (100f - lake.waterPollution).ToString("0") + "/70 • Yerel arıtma ve göle dönüş bağlı";
                return lake.waterPollution <= 30f;
            }
        }
        string next = EcoLakeStatus.NextStep(lake);
        status = next.Length > 0 ? "Fabrika Gölü · " + next : "Fabrika Gölü pompa→kirli hat→enerjili arıtma→temiz depo; aynı göle dönüş açık olmalı";
        return false;
    }
    private bool GroveCheck(out string status)
    {
        var grove = GroveRegion;
        if (grove == null) { status = "Orman bulunamadı"; return false; }
        bool burning = FindObjectsByType<EcoFire>(FindObjectsSortMode.None).Any(f => f.Burning && grove.Contains(f.transform.position));
        if (burning) WasBurning = true;
        float habitat = grove.TryGetComponent<EcoHabitat>(out var wildlife) ? wildlife.recovery : 0f;
        bool planting = FindObjectsByType<PlantedSeed>(FindObjectsSortMode.None).Any(p => grove.Contains(p.transform.position)
            && p.kind == EcoCropCatalog.Kind.Tree && !p.IsWithered && !p.contaminated && p.health >= 0.5f && p.moisture >= 0.2f);
        status = "Örtü %" + (grove.vegetation * 100f).ToString("0") + "/60 • Habitat %" + (habitat * 100f).ToString("0") + "/50"
            + (burning ? " • Yerel yangın var" : " • Yangın yok") + (planting ? " • Sağlıklı ekim var" : " • Sağlıklı ağaç ekimi gerekli");
        return !burning && grove.vegetation >= 0.6f && habitat >= 0.5f && planting;
    }
    private bool IndustryCheck(out string status)
    {
        var region = Region(EcoRegionInfo.Kind.Industry);
        if (region == null) { status = "Fabrikalar bölgesi bulunamadı"; return false; }
        var factories = FindObjectsByType<EcoFactory>(FindObjectsSortMode.None).Where(f => region.Contains(f.transform.position)).ToArray();
        int ready = factories.Count(f => f.Filtered && f.Converted && Supported(f.GetComponent<EcoPowerNode>(), 2f));
        status = "Filtre ve temiz ağ " + ready + "/" + factories.Length + " • Hava kalitesi " + (100f - region.airPollution).ToString("0") + "/70";
        return factories.Length > 0 && ready == factories.Length && region.airPollution <= 30f;
    }
    private bool ResilienceCheck(out string status)
    {
        float remaining = Mathf.Max(0.5f, VerifySeconds - projects[4].held);
        foreach (var charger in power)
        {
            if (!charger.Operational || charger.kind != EcoPowerNode.Kind.Charger) continue;
            var circuit = EcoPowerGrid.ComponentOf(charger).ToArray();
            if (!circuit.Any(n => Generator(n) && n.GenerationIsDisabled)) continue;
            var pumps = circuit.Select(n => n.GetComponent<EcoWaterNode>()).Where(n => n != null && n.Operational).ToArray();
            var intake = pumps.FirstOrDefault(n => n.kind == EcoWaterNode.Kind.Intake);
            var purifier = pumps.FirstOrDefault(n => n.kind == EcoWaterNode.Kind.Purifier && intake != null && EcoWaterGrid.AreConnected(intake, n, EcoWaterNode.Fluid.Dirty));
            if (intake == null || purifier == null) continue;
            var tanks = water.Where(t => t.Operational && t.kind == EcoWaterNode.Kind.Tank && EcoWaterGrid.AreConnected(purifier, t, EcoWaterNode.Fluid.Clean)).ToArray();
            if (tanks.Length == 0) continue;
            float demand = (charger.TryGetComponent<EcoChargingStation>(out var station) ? station.chargeRate : 4f)
                + intake.litresPerSecond * intake.electricityPerLitre + purifier.litresPerSecond * purifier.electricityPerLitre;
            float generated = circuit.Sum(n => n.Generation(EcoWorldClock.Current));
            float deficit = Mathf.Max(0, demand - generated);
            float stored = circuit.Where(n => n.kind == EcoPowerNode.Kind.Battery).Sum(n => n.storedEnergy);
            float dischargeRate = circuit.Where(n => n.kind == EcoPowerNode.Kind.Battery && n.storedEnergy > 0).Sum(n => n.batteryRate);
            // A modest essential water load is checked against remaining verified time; real farm use can be larger.
            float waterDemand = 0.1f;
            foreach (var farm in FindObjectsByType<EcoFarm>(FindObjectsSortMode.None))
                if (farm.HasCrops && tanks.Any(t => EcoWaterGrid.AreConnected(t, farm.GetComponent<EcoWaterNode>(), EcoWaterNode.Fluid.Clean)))
                    waterDemand += 0.1f;
            float clean = tanks.Sum(t => t.cleanWater);
            bool enough = stored + 0.01f >= deficit * remaining && generated + dischargeRate + 0.01f >= demand && clean + 0.01f >= waterDemand * remaining;
            bool service = Supported(intake.GetComponent<EcoPowerNode>(), intake.litresPerSecond * intake.electricityPerLitre)
                && Supported(purifier.GetComponent<EcoPowerNode>(), purifier.litresPerSecond * purifier.electricityPerLitre);
            status = "Kesintide ağ: " + generated.ToString("0.0") + "/" + demand.ToString("0.0") + " EB/sn • Rezerv "
                + stored.ToString("0") + "/" + (deficit * remaining).ToString("0") + " EB, "
                + clean.ToString("0") + "/" + (waterDemand * remaining).ToString("0") + " SB";
            if (enough && service) return true;
        }
        status = "Bir üreticiyi kapat; aynı ağda pompa/arıtma/şarj ile 120 sn elektrik ve temiz su rezervini koru";
        return false;
    }
    private bool GlacierCheck(out string status)
    {
        var station = EcoGlacierStation.Current;
        var melt = FindFirstObjectByType<EcoGlacierMelt>();
        if (station == null || !station.Active) { status = "Buzul istasyonunu keşfet, kur ve etkinleştir " + EcoKeys.Tag(EcoKeys.Action.Interact) + ""; return false; }
        status = "Alan ağırlıklı karbon " + station.AverageCarbon.ToString("0.0") + "/20 • Erime "
            + (melt == null ? "ölçülmüyor" : melt.MeltRate > 0.0001f ? "artıyor" : "artmıyor");
        return station.Safe && melt != null && melt.MeltRate <= 0.0001f;
    }
    // ---------------------------------------------------------------- objective card (GDD v4 Ö3, Ö5)

    private static int Cost(string id, bool metal)
    {
        int index = EcoBuildingCatalog.Find(id);
        if (index < 0) return 0;
        var entry = EcoBuildingCatalog.Entries[index];
        return metal ? entry.Metal : entry.Plastic;
    }

    // The first project uses the learner's own circuit, so a prebuilt world network cannot skip construction.
    private EcoPowerNode ReadyCharger(Vector3 from)
    {
        EcoPowerNode best = null; float bestDistance = float.MaxValue;
        foreach (var charger in power)
        {
            if (charger == null || !charger.Operational || charger.kind != EcoPowerNode.Kind.Charger) continue;
            var lesson = EcoEnergyTutorial.Current;
            if (lesson != null && lesson.initialized && !projects[0].done && !lesson.MatchesNetwork(charger)) continue;
            var circuit = EcoPowerGrid.ComponentOf(charger).ToArray();
            if (!circuit.Any(Generator) || !circuit.Any(n => n.kind == EcoPowerNode.Kind.Battery)) continue;
            float d = (charger.transform.position - from).sqrMagnitude;
            if (d < bestDistance) { bestDistance = d; best = charger; }
        }
        return best;
    }

    /// <summary>Rough metal/plastic still needed for a project's missing structures (an estimate for planning, not a price).</summary>
    public (int metal, int plastic) MaterialNeed(int index)
    {
        if (index < 0 || index >= projects.Count || projects[index].done) return (0, 0);
        int metal = 0, plastic = 0;
        void Need(string id) { metal += Cost(id, true); plastic += Cost(id, false); }
        // Pipes cost 2 plastic and cables 1 metal + 1 plastic per metre; a compact shore layout needs about 6 m of each.
        void Lines() { metal += 6; plastic += 6 + 12; }
        switch (index)
        {
            case 0:
                var lesson = EcoEnergyTutorial.Current;
                if (lesson != null && lesson.initialized)
                {
                    bool HasOwn(string id) => power.Any(n => n != null && n.Operational && n.TryGetComponent<EcoStructure>(out var s) && s.playerBuilt && s.buildingId == id);
                    if (!HasOwn("solar")) Need("solar");
                    if (!HasOwn("battery")) Need("battery");
                    if (!HasOwn("charger")) Need("charger");
                    int cableAllowance = lesson.stage <= 3 ? 10 : lesson.stage <= 5 ? 5 : 0;
                    metal += cableAllowance; plastic += cableAllowance;
                }
                else if (ReadyCharger(Vector3.zero) == null) { Need("solar"); Need("battery"); Need("charger"); metal += 10; plastic += 10; }
                break;
            case 1:
            {
                var lake = Region(EcoRegionInfo.Kind.Lake);
                bool intake = water.Any(n => n != null && n.Operational && n.kind == EcoWaterNode.Kind.Intake && n.SourceRegion == lake);
                bool purifier = water.Any(n => n != null && n.Operational && n.kind == EcoWaterNode.Kind.Purifier && n.SourceRegion == lake);
                bool tank = water.Any(n => n != null && n.Operational && n.kind == EcoWaterNode.Kind.Tank);
                // What was knocked out is repaired for a fraction; only what is missing is bought new.
                void Part(bool works, string id, EcoWaterNode.Kind kind)
                {
                    if (works) return;
                    var broken = lake != null ? EcoLakeStatus.Broken(kind, lake) : null;
                    if (broken == null) { Need(id); return; }
                    broken.RepairCost(out int m, out int p); metal += m; plastic += p;
                }
                Part(intake, "intake", EcoWaterNode.Kind.Intake);
                Part(purifier, "purifier", EcoWaterNode.Kind.Purifier);
                Part(tank, "tank", EcoWaterNode.Kind.Tank);
                if (EcoWaterPipe.Active.Count(p => p != null && p.playerBuilt) < 2) Lines();
                break;
            }
            case 3:
            {
                var region = Region(EcoRegionInfo.Kind.Industry);
                var factories = FindObjectsByType<EcoFactory>(FindObjectsSortMode.None).Where(f => region != null && region.Contains(f.transform.position)).ToArray();
                int filters = Mathf.Max(0, factories.Count(f => !f.Filtered) - (player != null ? player.LargeFilters : 0));
                int conversions = factories.Count(f => !f.Converted);
                metal += filters * 6 + conversions * 20; plastic += filters * 4 + conversions * 12; // GDD §8 large filter, §9 conversion package
                break;
            }
            case 4:
            {
                bool intake = water.Any(n => n != null && n.Operational && n.kind == EcoWaterNode.Kind.Intake);
                bool purifier = water.Any(n => n != null && n.Operational && n.kind == EcoWaterNode.Kind.Purifier);
                bool tank = water.Any(n => n != null && n.Operational && n.kind == EcoWaterNode.Kind.Tank);
                if (!intake) Need("intake");
                if (!purifier) Need("purifier");
                if (!tank) Need("tank");
                if (!intake || !purifier || !tank) Lines();
                break;
            }
        }
        return (metal, plastic);
    }

    /// <summary>What is still missing compared with the player's stock (0 when there is enough).</summary>
    public (int metal, int plastic) MaterialShortfall(int index)
    {
        var need = MaterialNeed(index);
        int metal = player != null ? player.Metal : 0, plastic = player != null ? player.Plastic : 0;
        return (Mathf.Max(0, need.metal - metal), Mathf.Max(0, need.plastic - plastic));
    }

    /// <summary>One objective line for the open project: the next concrete step and its key, or what material is missing
    /// and where it comes from. The guide marker gets the matching place.</summary>
    public string Step(int index, out Vector3? goal, out string label)
    {
        index = Mathf.Clamp(index, 0, projects.Count - 1);
        var project = projects[index];
        (goal, label) = GuideTarget(index);
        string verifying = project.name + " · doğrulanıyor " + project.held.ToString("0") + "/120 sn";
        if (index == 0)
        {
            if (EcoEnergyTutorial.Current != null && EcoEnergyTutorial.Current.Active) return EcoEnergyTutorial.Current.StepText;
            if (Charged) return project.met ? verifying : "İlk enerji · ağ beslemesi kesildi; şarj istasyonunun ağına üretici ve batarya bağla";
            if (player != null && player.Energy > player.maximumEnergy - 1f)
                return "İlk enerji · aracın dolu; biraz kullan, sonra şarj istasyonunda " + EcoKeys.Tag(EcoKeys.Action.Interact) + " (" + ChargedEnergy.ToString("0") + "/10 EB)";
            return "İlk enerji · şarj istasyonunda " + EcoKeys.Tag(EcoKeys.Action.Interact) + " ile aracına 10 EB şarj et (" + ChargedEnergy.ToString("0") + "/10)";
        }
        if (project.met) return verifying;
        if (index == 1)
        {
            var lake = Region(EcoRegionInfo.Kind.Lake);
            if (lake != null && !EcoDiscoveries.InletRemediated(lake)) return "Gölü canlandır · kirletici girişi kapat, yanında " + EcoKeys.Tag(EcoKeys.Action.Interact);
        }
        var lake1 = index == 1 ? Region(EcoRegionInfo.Kind.Lake) : null;
        var (metal, plastic) = MaterialShortfall(index);
        if (plastic > 0 || metal > 0)
        {
            string missing = (metal > 0 ? "~" + metal + " metal" : "") + (metal > 0 && plastic > 0 ? ", " : "") + (plastic > 0 ? "~" + plastic + " plastik" : "");
            string source = plastic >= metal ? "Salya, hasat" : "Teneke, hasat"; // Salya drops 5 plastic, Teneke 6 metal
            return project.name + " · " + missing + " eksik (" + source + ")";
        }
        switch (index)
        {
            case 1 when lake1 != null && EcoLakeStatus.NextStep(lake1) is { Length: > 0 } todo: return "Gölü canlandır · " + todo;
            case 1: return project.met ? verifying : "Gölü canlandır · arıtma çalışıyor, su kalitesi " + (lake1 != null ? (100f - lake1.waterPollution).ToString("0") : "?") + "/70";
            case 3: return "Sanayiyi dönüştür · fabrikada " + EcoKeys.Tag(EcoKeys.Action.Interact) + " büyük filtre ve dönüşüm";
            case 5: return "Buzulu koru · istasyonu etkinleştir " + EcoKeys.Tag(EcoKeys.Action.Interact) + ", dünya karbonunu azalt";
            default: return "Proje: " + project.name + " · " + EcoKeys.Tag(EcoKeys.Action.Journal) + " günlük";
        }
    }

    /// <summary>Where to walk for a project (objective marker): the thing to fix when there is one, otherwise the area.</summary>
    public (Vector3? position, string label) GuideTarget(int index)
    {
        switch (index)
        {
            case 0:
            {
                var lesson = EcoEnergyTutorial.Current;
                if (lesson != null && lesson.Active) return (lesson.Target, lesson.TargetName);
                var charger = ReadyCharger(player != null ? player.transform.position : Vector3.zero);
                if (charger != null) return (charger.transform.position, "Şarj istasyonu");
                var r = Region(EcoRegionInfo.Kind.Sun); return (r != null ? r.transform.position : (Vector3?)null, "Güneş Ovası");
            }
            case 1:
                foreach (var inlet in FindObjectsByType<EcoPollutionInlet>(FindObjectsSortMode.None))
                    if (!inlet.Remediated) return (inlet.transform.position, "Kirletici giriş");
                { var r = Region(EcoRegionInfo.Kind.Lake); return (r != null ? r.transform.position : (Vector3?)null, "Fabrika Gölü"); }
            case 2: { var r = GroveRegion; return (r != null ? r.transform.position : (Vector3?)null, "Orman"); }
            case 3:
                foreach (var factory in FindObjectsByType<EcoFactory>(FindObjectsSortMode.None))
                    if (!factory.Filtered) return (factory.transform.position, "Filtresiz fabrika");
                { var r = Region(EcoRegionInfo.Kind.Industry); return (r != null ? r.transform.position : (Vector3?)null, "Fabrikalar"); }
            case 5:
                if (EcoGlacierStation.Current != null) return (EcoGlacierStation.Current.transform.position, "Buzul istasyonu");
                { var r = Region(EcoRegionInfo.Kind.Glacier); return (r != null ? r.transform.position : (Vector3?)null, "Buzul Dağı"); }
            default: { var r = Region(EcoRegionInfo.Kind.City); return (r != null ? r.transform.position : (Vector3?)null, "Şehir"); }
        }
    }

    public string RequestHint(int index)
    {
        index = Mathf.Clamp(index, 0, projects.Count - 1); SelectedIndex = index;
        HintLevels[index] = Mathf.Clamp(HintLevels[index] + 1, 1, 3);
        var project = projects[index];
        string text = HintLevels[index] == 1 ? project.symptom : HintLevels[index] == 2 ? project.cause : project.action;
        if (HintLevels[index] == 3)
        {
            var target = index == 1 ? Region(EcoRegionInfo.Kind.Lake) : index == 2 ? GroveRegion : index == 3 ? Region(EcoRegionInfo.Kind.Industry)
                : index == 5 ? Region(EcoRegionInfo.Kind.Glacier) : Region(EcoRegionInfo.Kind.Sun) ?? Region(EcoRegionInfo.Kind.City);
            if (target != null) { HintPosition = target.transform.position; HintUntil = Time.unscaledTime + 18f; }
        }
        player?.ShowFeedback(text); return text;
    }
    private static readonly string[] ProjectIcons = { "electricity", "region_lake_dirty", "poi_tree", "poi_factory", "ui_layers", "region_glacier" };

    private void OnGUI()
    {
        if (showLearningCard && Time.unscaledTime < cardUntil && !EcoUI.WorldCovered && EcoUI.Mode != EcoUI.HudMode.Hidden)
        {
            EcoTheme.Begin();
            float width = Mathf.Min(410f, EcoTheme.Width * .45f);
            string heading = cardTitle + " · Biliyor muydun?";
            float height = EcoTheme.LearningNoteHeight(width, heading, cardText);
            float bottom = EcoTheme.Height - Mathf.Max(68f, EcoQuestHUD.DockTop + 12f);
            noticeObstacles.Clear();
            EcoUI.AppendWorldLabelObstacles(noticeObstacles);
            var card = new Rect(16f, bottom - height, width, height);
            if (NoticeOverlaps(card)) card.x = EcoTheme.Width - width - 16f;
            if (card.y >= 110f && !NoticeOverlaps(card))
            {
                EcoTheme.DrawLearningNote(card, heading, cardText);
                var close = new Rect(card.xMax - 33f, card.y + 8f, 26f, 26f);
                if (EcoTheme.Press(close, GUIContent.none, GUIStyle.none)) showLearningCard = false;
                EcoTheme.Icon(new Rect(close.x + 4f, close.y + 4f, 18f, 18f), "ui_close");
            }
            EcoTheme.End();
        }
        if (!PanelOpen) return;
        EcoTheme.Begin();
        var panel = EcoTheme.Window(940f, 720f, "PROJE GÜNLÜĞÜ",
            CompletedCount + "/6 proje tamamlandı  •  Final hazırlığı %" + Mathf.RoundToInt(Readiness * 100), "ui_journal", 48f);
        if (EcoTheme.CloseButton(panel)) SetOpen(false);
        DrawJournalContents(panel);
        EcoTheme.End();
    }

    private bool NoticeOverlaps(Rect rect)
    {
        float scale = Screen.width / EcoTheme.Width;
        var screen = new Rect(rect.x * scale, Screen.height - rect.yMax * scale, rect.width * scale, rect.height * scale);
        foreach (var obstacle in noticeObstacles) if (screen.Overlaps(obstacle)) return true;
        return false;
    }

    private void PrepareJournalStyles()
    {
        if (journalHeading != null) return;
        journalHeading = new GUIStyle(EcoTheme.Subtitle)
        {
            fontSize = 19, wordWrap = true, clipping = TextClipping.Clip,
            padding = new RectOffset(), margin = new RectOffset(), alignment = TextAnchor.UpperLeft
        };
        journalFootnote = new GUIStyle(EcoTheme.Muted) { fontSize = 14 };
    }

    private static float TextHeight(GUIStyle style, string text, float width, float minimum)
        => Mathf.Max(minimum, style.CalcHeight(new GUIContent(text ?? ""), Mathf.Max(40, width)));

    private JournalRow MeasureRow(Project project, int index, float width)
    {
        float textWidth = Mathf.Max(80, width - 90);
        var row = new JournalRow
        {
            heading = TextHeight(journalHeading, project.name + " · " + project.concept, textWidth, 26),
            goal = TextHeight(EcoTheme.Body, project.goal, textWidth, 26),
            status = TextHeight(EcoTheme.Muted, ProjectStatus(project), textWidth, 22),
            hint = HintLevels[index] > 0 ? TextHeight(EcoTheme.Muted, ProjectHint(project, index), textWidth, 22) : 0,
            stackedActions = textWidth < 340
        };
        row.height = 16 + row.heading + 6 + row.goal + 8 + row.status + 11 + 37
            + (row.stackedActions ? 38 : 0) + (row.hint > 0 ? row.hint + 10 : 0) + 16;
        return row;
    }

    private string ProjectStatus(Project project)
    {
        string status = (project.done ? "Başarı korundu · Güncel: " : "") + project.status;
        var (metal, plastic) = MaterialNeed(projects.IndexOf(project));
        if (metal + plastic <= 0) return status;
        // GDD v4 Ö5: the planning estimate next to what the player has.
        return status + "\nTahmini malzeme: ~" + metal + " metal · ~" + plastic + " plastik  (sende " + (player != null ? player.Metal : 0)
            + " · " + (player != null ? player.Plastic : 0) + ")";
    }

    private string ProjectHint(Project project, int index)
        => HintLevels[index] == 1 ? project.symptom : HintLevels[index] == 2 ? project.cause : project.action;

    private void DrawJournalContents(Rect panel)
    {
        PrepareJournalStyles();
        const string footnote = "Koşulu 120 sn koru • Proje sırası serbest • Başarı kalıcı • Günlük açıkken dünya %10 hızda";
        float footerHeight = TextHeight(journalFootnote, footnote, panel.width - 72, 24);
        var viewport = new Rect(panel.x + 32, panel.y + 114, panel.width - 64, panel.height - 158 - footerHeight);
        float width = viewport.width - 22, total = 0;
        journalRows.Clear();
        for (int i = 0; i < projects.Count; i++)
        {
            var row = MeasureRow(projects[i], i, width); journalRows.Add(row); total += row.height + 8;
        }
        scroll.x = 0;
        scroll = GUI.BeginScrollView(viewport, scroll, new Rect(0, 0, width, Mathf.Max(1, total - 8)), false, true);
        float top = 0;
        for (int i = 0; i < projects.Count; i++)
        {
            var project = projects[i]; var row = journalRows[i];
            GUI.Box(new Rect(0, top, width, row.height), GUIContent.none, EcoTheme.Card);
            var previous = GUI.color;
            GUI.color = SelectedIndex == i ? EcoNotebook.Accent : EcoNotebook.Rule;
            GUI.DrawTexture(new Rect(8, top + 12, SelectedIndex == i ? 3 : 1, row.height - 24), Texture2D.whiteTexture);
            GUI.color = previous;
            EcoTheme.Icon(new Rect(24, top + 16, 30, 30), ProjectIcons[Mathf.Clamp(i, 0, ProjectIcons.Length - 1)]);
            if (project.done) EcoTheme.Icon(new Rect(44, top + 40, 17, 17), "ui_check");
            float x = 68, textWidth = width - 90, y = top + 16;
            if (EcoTheme.Press(new Rect(x, y, textWidth, row.heading), project.name + " · " + project.concept, journalHeading)) SelectedIndex = i;
            y += row.heading + 6;
            GUI.Label(new Rect(x, y, textWidth, row.goal), project.goal, EcoTheme.Body); y += row.goal + 8;
            GUI.Label(new Rect(x, y, textWidth, row.status), ProjectStatus(project), EcoTheme.Muted); y += row.status + 11;
            float barWidth = row.stackedActions ? textWidth : textWidth - 166;
            DrawBar(new Rect(x, y + 3, barWidth, 5), project.done ? 1 : project.held / VerifySeconds);
            GUI.Label(new Rect(x, y + 12, barWidth, 22), project.done ? "40 YEP kazanıldı" : project.held.ToString("0") + " / 120 sn", EcoTheme.Muted);
            float buttonY = row.stackedActions ? y + 38 : y - 4;
            if (EcoTheme.IconButton(new Rect(width - 165, buttonY, 143, 34), "İpucu " + HintLevels[i] + "/3", "ui_help")) RequestHint(i);
            y += 37 + (row.stackedActions ? 38 : 0);
            if (row.hint > 0) GUI.Label(new Rect(x, y + 10, textWidth, row.hint), ProjectHint(project, i), EcoTheme.Muted);
            top += row.height + 8;
        }
        GUI.EndScrollView();
        GUI.Label(new Rect(panel.x + 36, panel.yMax - 30 - footerHeight, panel.width - 72, footerHeight), footnote, journalFootnote);
    }
    private static void DrawBar(Rect rect, float fill)
    {
        var previous = GUI.color; GUI.color = EcoNotebook.Inset; GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = EcoSettings.Good; GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width * Mathf.Clamp01(fill), rect.height), Texture2D.whiteTexture); GUI.color = previous;
    }
}
