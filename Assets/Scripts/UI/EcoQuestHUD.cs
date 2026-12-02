using UnityEngine;
using UnityEngine.UI;
using Tone = EcoHudStyle.Tone;

// Player HUD: portrait and meters, the objective and the tool belt. In the world (GDD v5 §21 "Geri bildirim 28") the
// meters, the belt and EcoWorldHUD's named buttons share one bottom bar and the resource counters sit in the top strip;
// the training scenes keep the older cards. [H] cycles Tam → Sade → Gizli.
[DefaultExecutionOrder(40)]
public sealed class EcoQuestHUD : MonoBehaviour
{
    public PlayerWeaponSystem weapons;
    [SerializeField] private bool training;
    [Header("Optional imported UI artwork")]
    public Sprite panelSprite;
    public Sprite slotSprite;
    public Sprite[] toolIcons = new Sprite[PlayerWeaponSystem.ToolCount];

    /// <summary>Bottom edge (canvas units from the top) of the vitals card; EcoWorldHUD places the environment card below.</summary>
    public static float VitalsBottom { get; private set; } = 84f;
    /// <summary>Height of the tool belt + mode line block at the bottom of the screen.</summary>
    public static float DockTop { get; private set; } = 146f;
    public static float DockWidth { get; private set; } = 414f;
    /// <summary>Bottom of the objective card in screen pixels from the top (IMGUI overlays stack below it).</summary>
    public static float ObjectiveBottomPixels { get; private set; } = 90f;
    /// <summary>Bottom of the right HUD column (map + resources) in screen pixels.</summary>
    public static float RightColumnBottomPixels { get; private set; } = 300f;
    public const float LeftColumnWidth = 284f;
    /// <summary>The bottom bar in canvas units: left edge from the screen centre, width and height (EcoWorldHUD draws its background).</summary>
    public static float BarLeft { get; private set; } = -300f;
    public static float BarWidth { get; private set; } = 600f;
    public static float BarHeight { get; private set; } = 60f;
    /// <summary>The current objective line; the run's quest panel (EcoRunUI) shows it on top.</summary>
    public static string Objective { get; private set; } = "";
    private const float BarVitalsWidth = 196f, BarGap = 10f, StripChipWidth = 66f, StripYepWidth = 104f;
    internal const float CompactLeftWidth = 218f;
    private float uiScale = 1f;

    private const int BuilderSlotCount = 5;
    private static readonly string[] ToolNames = { "Vakum", "Tohum", "Geri dönüşüm", "Tarayıcı", "Eller", "Fener" };
    private static readonly string[] ToolIcons = { "tool_vacuum", "tool_seed", "tool_recycle", "tool_scanner", "tool_hand", "tool_flashlight" };
    private static readonly string[] ToolTips =
    {
        "Vakum [1]: atık toplar, su çeker, yangını söndürür ve bitkiyi sular. [Q] ile Su modunu seçip taşıdığın suyu gölete veya su deposuna aktar. Gölet yağmurda yavaşça dolar.",
        "Tohum aracı [2]: toprağa tohum eker; demir top modunda Teneke'yi sersemletir. [Q] mod, [R] tohum türü.",
        "Geri dönüşüm [3]: atığı yerinde işler, [R] ile gübre uygular.",
        "Tarayıcı [4]: neden, kalite ve bağlantı bilgisini gösterir; hasar vermez.",
        "Eller [5]: etkileşim, hasat ve balıkçılık.",
        "Fener [6]: seçiliyken sol tıkla ışığı aç veya kapat.",
    };
    private static readonly Color WaterColor = new Color32(138, 201, 219, 255);

    private PlayerVitals vitals;
    private EcoWorldClock worldClock;
    private Canvas canvas;
    private CanvasScaler scaler;
    private readonly EcoHudStyle hudStyle = new EcoHudStyle();
    private EcoUI.Card vitalsCard, resourcesCard, objectiveCard;
    // Vitals
    private readonly Image[] meterIcons = new Image[3], meterFills = new Image[3];
    private readonly RectTransform[] meterTracks = new RectTransform[3];
    private readonly RectTransform[] meterHits = new RectTransform[3];
    private readonly Text[] meterNames = new Text[3], meterValues = new Text[3];
    private RectTransform portraitRoot;
    private Image portrait;
    private Image weatherIcon, windIcon, clockIcon;
    private Text weatherText, windText;
    // Resources
    private static readonly (string icon, string name, string tip)[] Chips =
    {
        ("metal", "Metal", "Metal: inşa, tamir ve ekipman."), ("plastic", "Plastik", "Plastik: inşa, tohum ve filtre."),
        ("food", "Ürün", "Temiz ürün: pazarda takas ve siparişler."), ("compost", "Gübre", "Gübre: bitki bakımı, zararlı baskısını azaltır."),
        ("fish", "Temiz balık", "Temiz balık: en değerli takas ürünü."), ("fish_dirty", "Kirli balık", "Kirli balık gıda olmaz; organiğe işlenir."),
        ("filter", "Küçük filtre", "Küçük filtre: sersemlemiş Teneke'ye takılır."), ("ui_build", "Büyük filtre", "Büyük filtre: fabrikaya takılır."),
        ("scrap", "Ham atık", "Toplanmış metal/plastik atık; geri dönüştür."), ("organic", "Organik", "Organik kalıntı: üç birim bir gübre."),
    };
    private readonly Image[] chipIcons = new Image[10];
    private readonly Text[] chipValues = new Text[10], chipNames = new Text[10];
    private readonly GameObject[] chipHits = new GameObject[10];
    private readonly int[] lastResources = new int[Chips.Length];
    // Feedback (GDD v5 §21, "Geri bildirim 5"): a counter that changes punches, flashes green/red and lets a
    // "+N"/"−N" ghost rise; a counter that was short when the player tried to spend shakes red.
    private readonly Image[] chipFlashes = new Image[10];
    private readonly Text[] chipGhosts = new Text[10];
    private readonly float[] chipPulse = new float[10], chipGhostAge = new float[10], chipShake = new float[10];
    private readonly int[] chipDelta = new int[10];
    private static EcoQuestHUD current;
    private static readonly Color GainColor = new Color32(96, 214, 120, 255), LossColor = new Color32(240, 96, 80, 255);
    /// <summary>Shakes the counters the player was short of (0 metal, 1 plastic, 3 compost).</summary>
    public static void Shortage(bool metal, bool plastic, bool compost = false)
    {
        if (current == null) return;
        if (metal) current.chipShake[0] = 0.0001f;
        if (plastic) current.chipShake[1] = 0.0001f;
        if (compost) current.chipShake[3] = 0.0001f;
    }
    private bool resourcesReady;
    // Feedback (GDD v5 §21, "Geri bildirim 10"): the chosen tool slot's icon pops when the tool changes.
    private readonly float[] slotPop = { -1f, -1f, -1f, -1f, -1f, -1f, -1f, -1f };
    private readonly Vector2[] slotPopBase = new Vector2[8];
    private int lastSlot = -1; private bool lastSlotBuilding;
    private RectTransform resourceNotice;
    private Text resourceNoticeText;
    private float resourceNoticeUntil;
    private Image yepIcon, yepFill; private RectTransform yepTrack, yepHit; private Text yepText;
    // Top strip (world only): the counters move out of the resources card.
    private RectTransform resourceStrip, yepChip;
    private Image separatorA, separatorB;
    private int stripMask = -1, laidOutStripMask = -2;
    private bool laidOutChipVisible;
    private float laidOutLeftTop = -1f;
    // Objective
    private Text objective;
    private string fullObjective = "";
    private readonly TextGenerator objectiveMeasure = new TextGenerator();
    // Dock
    private RectTransform dock, modePanel, contextPanel, feedbackPanel, recoveryPanel;
    private readonly Image[] slotBg = new Image[PlayerWeaponSystem.ToolCount], slotIcon = new Image[PlayerWeaponSystem.ToolCount], slotMarker = new Image[PlayerWeaponSystem.ToolCount], slotKeyBg = new Image[PlayerWeaponSystem.ToolCount], slotCountBg = new Image[PlayerWeaponSystem.ToolCount];
    private readonly RectTransform[] slotRects = new RectTransform[PlayerWeaponSystem.ToolCount];
    private readonly Text[] slotTitles = new Text[PlayerWeaponSystem.ToolCount], slotCounts = new Text[PlayerWeaponSystem.ToolCount], slotKeys = new Text[PlayerWeaponSystem.ToolCount];
    private Image modeIcon;
    private Text mode, instructions, context, feedback, recovery;
    private Image contextBg, feedbackBg, recoveryBg;
    private float feedbackTop;
    private float refreshAt, objectiveAt;
    private float showControlsUntil;
    private bool controlsVisible;
    private int lastTutorialStep = -1;
    private int lastWidth, lastHeight;
    private float laidOutMapBottom = -1f;
    private bool buildingLayout, previousLegacyHud, dirty = true;
    private EcoUI.HudMode lastMode;

    private void Start()
    {
        if (weapons == null) weapons = FindFirstObjectByType<PlayerWeaponSystem>();
        vitals = weapons != null ? weapons.GetComponentInParent<PlayerVitals>() : null;
        if (vitals != null) { previousLegacyHud = vitals.showLegacyHUD; vitals.showLegacyHUD = false; }
        worldClock = EcoWorldClock.Current;
        hudStyle.Refresh(worldClock);
        canvas = EcoUI.CreateCanvas("EcoQuest HUD", 20, out scaler);
        BuildCards();
        BuildDock();
        if (!training) BuildStrip();
        foreach (var root in new[] { vitalsCard.root, resourcesCard.root, resourceNotice, objectiveCard.root, dock, modePanel, contextPanel, feedbackPanel, recoveryPanel })
            EcoUI.RegisterWorldLabelObstacle(root);
        EcoUI.LayoutChanged += MarkDirty;
        lastMode = EcoUI.Mode;
        ApplyLayout();
        EcoUI.SplitIntoPanelCanvases(canvas);
        if (weapons != null) weapons.Changed += OnInventoryChanged;
        if (!training)
        {
            var guide = GetComponent<EcoGuide>();
            if (guide == null) guide = gameObject.AddComponent<EcoGuide>();
            guide.Bind(canvas, hudStyle);
            if (GetComponent<EcoPlaytestLog>() == null) gameObject.AddComponent<EcoPlaytestLog>(); // GDD v4 §18 event log
        }
        Refresh();
    }

    private void MarkDirty() => dirty = true;

    private void BuildCards()
    {
        // Vitals: character energy, tool electricity, water tank and the day/weather strip.
        vitalsCard = new EcoUI.Card("vitals", canvas.transform, new Vector2(0, 1), new Vector2(0, 1), "energy", "DURUM",
            "Karakter enerjisi, araç elektriği ve su. Kartı daralt / genişlet.");
        hudStyle.Card(vitalsCard);
        var portraitMask = EcoUI.Panel("Portrait mask", vitalsCard.root, new Vector2(0, 1), new Vector2(0, 1), Color.white, false, EcoUI.Circle);
        portraitRoot = portraitMask.rectTransform;
        portraitMask.gameObject.AddComponent<Mask>().showMaskGraphic = false;
        portrait = EcoUI.Panel("Character portrait", portraitRoot, Vector2.zero, Vector2.zero, Color.white, false, EcoUI.PortraitSprite);
        EcoUI.Stretch(portrait.rectTransform); portrait.type = Image.Type.Simple; portrait.preserveAspect = true;
        portrait.enabled = EcoUI.PortraitSprite != null;
        string[] icons = { "energy", "electricity", "water" };
        string[] names = { "Karakter enerjisi", "Araç elektriği", "Temiz su" };
        string[] tips =
        {
            "Karakter enerjisi: hasar alınca azalır. Sıfırda 5 sn toparlanırsın (ölüm yok).",
            "Araç elektriği (EB): araçlar harcar; şarj istasyonundan dolar.",
            "Araç su tankı (SB): sulama ve söndürme. Kirli su tıkanma yapar.",
        };
        for (int i = 0; i < 3; i++)
        {
            meterIcons[i] = EcoUI.Icon("Meter icon " + i, vitalsCard.body, icons[i], new Vector2(0, 1), new Vector2(0, 1), 22f);
            meterNames[i] = EcoUI.Label("Meter name " + i, vitalsCard.body, names[i], 15, TextAnchor.MiddleLeft, EcoUI.Muted);
            meterValues[i] = EcoUI.Label("Meter value " + i, vitalsCard.body, "", 15, TextAnchor.MiddleRight, EcoUI.Ink, true);
            meterFills[i] = EcoUI.Meter("Meter " + i, vitalsCard.body, out meterTracks[i]);
            hudStyle.Tint(meterValues[i], Tone.Text);
            var track = meterTracks[i].GetComponent<Image>();
            track.sprite = null; track.type = Image.Type.Simple;
            meterFills[i].sprite = null; meterFills[i].type = Image.Type.Simple;
            hudStyle.Tint(track, Tone.Rule);
            var hit = EcoUI.Panel("Hit " + i, vitalsCard.body, new Vector2(0, 1), new Vector2(0, 1), Color.clear);
            meterHits[i] = hit.rectTransform;
            EcoUI.AddTooltip(hit.gameObject, tips[i]);
        }
        clockIcon = EcoUI.Icon("Clock", vitalsCard.body, "clock", new Vector2(0, 1), new Vector2(0, 1), 18f);
        weatherIcon = EcoUI.Icon("Weather", vitalsCard.body, "w_sun", new Vector2(0, 1), new Vector2(0, 1), 22f);
        weatherText = EcoUI.Label("Weather text", vitalsCard.body, "", 14, TextAnchor.MiddleLeft, EcoUI.Ink);
        windIcon = EcoUI.Icon("Wind", vitalsCard.body, "w_wind", new Vector2(0, 1), new Vector2(0, 1), 22f);
        windText = EcoUI.Label("Wind text", vitalsCard.body, "", 14, TextAnchor.MiddleRight, EcoUI.Ink, true);

        // Resources: icon chips in two columns plus the YEP progress bar.
        resourcesCard = new EcoUI.Card("resources", canvas.transform, new Vector2(1, 1), new Vector2(1, 1), "metal", "Kaynaklar",
            "Ortak stok: malzeme, ürün, filtre ve YEP. Kartı daralt / genişlet.");
        hudStyle.Card(resourcesCard);
        resourceNotice = hudStyle.Surface(EcoUI.Panel("Resource gain", canvas.transform, Vector2.one, Vector2.one, Color.white, false)).rectTransform;
        resourceNoticeText = EcoUI.Label("Gain", resourceNotice, "", 12, TextAnchor.MiddleRight, EcoUI.Ink, true);
        hudStyle.Tint(resourceNoticeText, Tone.Leaf);
        resourceNotice.gameObject.SetActive(false);
        for (int i = 0; i < Chips.Length; i++)
        {
            var hit = EcoUI.Panel("Chip " + i, resourcesCard.body, new Vector2(0, 1), new Vector2(0, 1), EcoUI.SurfaceRaised);
            chipHits[i] = hit.gameObject; EcoUI.AddTooltip(hit.gameObject, Chips[i].tip);
            chipIcons[i] = EcoUI.Icon("Icon", hit.transform, Chips[i].icon, new Vector2(0, 1), new Vector2(0, 1), 22f);
            chipValues[i] = EcoUI.Label("Value", hit.transform, "0", 16, TextAnchor.MiddleLeft, EcoUI.Ink, true);
            chipValues[i].verticalOverflow = VerticalWrapMode.Overflow; // a 16 px line is taller than the 17 px slot; Truncate drew nothing
            chipNames[i] = EcoUI.Label("Name", hit.transform, Chips[i].name, 11, TextAnchor.MiddleLeft, EcoUI.Muted);
            hudStyle.Tint(hit, Tone.Raised);
            hudStyle.Tint(chipValues[i], Tone.Text);
            hudStyle.Tint(chipNames[i], Tone.Muted);
            chipFlashes[i] = EcoUI.Panel("Flash", hit.transform, new Vector2(0, 1), new Vector2(0, 1), Color.clear, false);
            EcoUI.Stretch(chipFlashes[i].rectTransform); chipFlashes[i].raycastTarget = false;
            chipFlashes[i].transform.SetAsFirstSibling();
            chipGhosts[i] = EcoUI.Label("Delta", hit.transform, "", 14, TextAnchor.MiddleRight, GainColor, true);
            chipGhosts[i].raycastTarget = false; chipGhosts[i].horizontalOverflow = HorizontalWrapMode.Overflow;
            chipGhosts[i].verticalOverflow = VerticalWrapMode.Overflow;
            chipGhosts[i].gameObject.AddComponent<Outline>().effectColor = new Color(0f, 0f, 0f, 0.55f);
            chipGhosts[i].gameObject.SetActive(false);
            chipPulse[i] = chipGhostAge[i] = chipShake[i] = -1f;
        }
        current = this;
        yepIcon = EcoUI.Icon("YEP", resourcesCard.body, "yep", new Vector2(0, 1), new Vector2(0, 1), 24f);
        yepText = EcoUI.Label("YEP text", resourcesCard.body, "", 13, TextAnchor.MiddleLeft, EcoUI.Ink, true);
        yepFill = EcoUI.Meter("YEP meter", resourcesCard.body, out yepTrack);
        hudStyle.Tint(yepText, Tone.Text);
        hudStyle.Tint(yepTrack.GetComponent<Image>(), Tone.Rule);
        var yepHitImage = EcoUI.Panel("YEP hit", resourcesCard.body, new Vector2(0, 1), new Vector2(0, 1), Color.clear);
        yepHit = yepHitImage.rectTransform;
        yepHit.anchoredPosition = new Vector2(0, -170); yepHit.sizeDelta = new Vector2(280, 36);
        EcoUI.AddTooltip(yepHitImage.gameObject, "YEP: Yenilenebilir Enerji Puanı. Projeler ve bakım anları kalıcı YEP verir; her 40 YEP bir uzmanlık hakkı.");

        // Objective.
        objectiveCard = new EcoUI.Card("objective", canvas.transform, new Vector2(0.5f, 1), new Vector2(0.5f, 1), "poi_quest", "SIRADAKİ HEDEF",
            "Önerilen sonraki adım. Kartı daralt / genişlet.");
        hudStyle.Card(objectiveCard);
        // Keep the objective first among the card's labels for existing scene consumers which query the first Text.
        objective = EcoUI.Label("Current objective", objectiveCard.body, "", 15, TextAnchor.MiddleLeft, EcoUI.Ink, true);
        hudStyle.Tint(objective, Tone.Text);
        objective.transform.SetAsFirstSibling();
        var marker = EcoUI.Fill("Objective accent", objectiveCard.root, Color.white);
        EcoUI.Place(marker.rectTransform, new Vector2(2f, -7f), new Vector2(2f, 20f));
        hudStyle.Tint(marker, Tone.Amber);
    }

    /// <summary>Moves the counters and YEP into the top strip; the resources card stays for the training scenes.</summary>
    private void BuildStrip()
    {
        resourceStrip = EcoUI.Rect("Resource strip", canvas.transform, new Vector2(0, 1), new Vector2(0, 1));
        resourceStrip.SetSiblingIndex(0);
        for (int i = 0; i < Chips.Length; i++) { chipHits[i].transform.SetParent(resourceStrip, false); chipNames[i].gameObject.SetActive(false); }
        var chip = EcoUI.Panel("YEP chip", resourceStrip, new Vector2(0, 1), new Vector2(0, 1), Color.white);
        hudStyle.Tint(chip, Tone.Raised);
        yepChip = chip.rectTransform;
        yepIcon.transform.SetParent(yepChip, false); yepText.transform.SetParent(yepChip, false);
        yepTrack.SetParent(yepChip, false); yepHit.SetParent(yepChip, false);
        separatorA = EcoUI.Fill("Bar separator", canvas.transform, Color.white);
        separatorB = EcoUI.Fill("Bar separator", canvas.transform, Color.white);
        foreach (var separator in new[] { separatorA, separatorB })
        {
            var rt = separator.rectTransform; rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f); rt.pivot = new Vector2(0.5f, 0f);
            hudStyle.Tint(separator, Tone.Rule);
        }
        // The vitals sit in the bottom bar; the bar is their frame.
        vitalsCard.root.anchorMin = vitalsCard.root.anchorMax = new Vector2(0.5f, 0f);
        vitalsCard.root.pivot = Vector2.zero;
        objectiveCard.root.anchorMin = objectiveCard.root.anchorMax = objectiveCard.root.pivot = new Vector2(0f, 1f);
    }

    private void BuildDock()
    {
        dock = hudStyle.Surface(EcoUI.Panel("Toolbelt", canvas.transform, new Vector2(0.5f, 0), new Vector2(0.5f, 0), Color.white)).rectTransform;
        for (int i = 0; i < PlayerWeaponSystem.ToolCount; i++)
        {
            int index = i;
            slotBg[i] = EcoUI.Panel(ToolNames[i], dock, new Vector2(0, 1), new Vector2(0, 1), Color.clear);
            slotRects[i] = slotBg[i].rectTransform;
            var button = slotBg[i].gameObject.AddComponent<Button>(); button.transition = Selectable.Transition.None;
            button.onClick.AddListener(() => SelectSlot(index));
            EcoUI.AddTooltip(slotBg[i].gameObject, ToolTips[i]);
            slotMarker[i] = EcoUI.Fill("Selection", slotRects[i], EcoUI.Accent);
            hudStyle.Tint(slotMarker[i], Tone.Leaf);
            slotMarker[i].enabled = false;
            var key = EcoUI.Panel("Key", slotRects[i], new Vector2(0, 1), new Vector2(0, 1), new Color(0.12f, 0.14f, 0.075f, 0.94f), false, EcoUI.Circle);
            slotKeyBg[i] = key;
            EcoUI.Place(key.rectTransform, new Vector2(6, -6), new Vector2(20, 20));
            slotKeys[i] = EcoUI.Label("Key text", key.transform, (i + 1).ToString(), 12, TextAnchor.MiddleCenter, EcoUI.PaperInk, true);
            EcoUI.Layout(slotKeys[i], Vector2.zero, new Vector2(20, 20));
            slotIcon[i] = EcoUI.Icon("Icon", slotRects[i], ToolIcons[i], new Vector2(0.5f, 1), new Vector2(0.5f, 1), 40f);
            if (toolIcons != null && i < toolIcons.Length && toolIcons[i] != null) { slotIcon[i].sprite = toolIcons[i]; slotIcon[i].enabled = true; }
            slotCountBg[i] = EcoUI.Panel("Quantity badge", slotRects[i], new Vector2(0, 1), new Vector2(0, 1), Color.white, false);
            hudStyle.Tint(slotCountBg[i], Tone.Surface);
            slotTitles[i] = EcoUI.Label("Title", slotRects[i], ToolNames[i], 12, TextAnchor.MiddleCenter, EcoUI.Ink, true);
            slotCounts[i] = EcoUI.Label("Count", slotRects[i], "", 12, TextAnchor.MiddleCenter, EcoUI.PaperInk);
            hudStyle.Tint(slotTitles[i], Tone.Text);
            hudStyle.Tint(slotCounts[i], Tone.Text);
            hudStyle.Tint(slotKeys[i], Tone.Muted);
        }
        var modeBackground = hudStyle.Surface(EcoUI.Panel("Mode", canvas.transform, new Vector2(0.5f, 0), new Vector2(0.5f, 0), EcoUI.Surface, false));
        modePanel = modeBackground.rectTransform;
        modeIcon = EcoUI.Icon("Mode icon", modePanel, "tool_vacuum", new Vector2(0, 1), new Vector2(0, 1), 24f);
        mode = EcoUI.Label("Active tool", modePanel, "", 16, TextAnchor.MiddleLeft, EcoUI.Ink, true);
        hudStyle.Tint(mode, Tone.Text);
        FitOneLine(mode, 16);
        instructions = EcoUI.Label("Controls", modePanel, "", 13, TextAnchor.MiddleRight, EcoUI.Muted);
        hudStyle.Tint(instructions, Tone.Muted);
        FitOneLine(instructions, 13);
        contextBg = hudStyle.Surface(EcoUI.Panel("Context", canvas.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), EcoUI.Surface, false));
        contextPanel = contextBg.rectTransform;
        context = EcoUI.Label("Interaction", contextPanel, "", 16, TextAnchor.MiddleCenter, EcoUI.Ink);
        hudStyle.Tint(context, Tone.Text);
        feedbackBg = hudStyle.Surface(EcoUI.Panel("Feedback", canvas.transform, new Vector2(0.5f, 1), new Vector2(0.5f, 1), EcoUI.Surface, false));
        feedbackPanel = feedbackBg.rectTransform;
        feedback = EcoUI.Label("Notice", feedbackPanel, "", 16, TextAnchor.MiddleCenter, EcoUI.Accent, true);
        hudStyle.Tint(feedback, Tone.Leaf);
        recoveryBg = hudStyle.Surface(EcoUI.Panel("Recovery", canvas.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), EcoUI.Surface, false));
        recoveryPanel = recoveryBg.rectTransform;
        recovery = EcoUI.Label("Recovery status", recoveryPanel, "", 21, TextAnchor.MiddleCenter, EcoUI.Ink, true);
        hudStyle.Tint(recovery, Tone.Amber);
    }

    private void SelectSlot(int index)
    {
        if (weapons == null || index < 0 || index >= PlayerWeaponSystem.ToolCount) return;
        if (weapons.Builder != null && weapons.Builder.IsBuilding)
        {
            if (index >= BuilderSlotCount) return;
            weapons.Builder.Select(weapons.Builder.Page * BuilderSlotCount + index);
        }
        else weapons.SelectTool(index);
        Refresh();
    }

    private void AnimateSlot(int i)
    {
        if (i >= slotPop.Length || slotPop[i] < 0f || slotIcon[i] == null) return;
        var rect = slotIcon[i].rectTransform;
        slotPop[i] += Time.unscaledDeltaTime;
        float t = slotPop[i] / 0.32f;
        if (t >= 1f) { slotPop[i] = -1f; rect.localScale = Vector3.one; rect.anchoredPosition = slotPopBase[i]; return; }
        float scale = 1f + 0.35f * Mathf.Sin(t * Mathf.PI) * (1f - 0.4f * t);
        float grow = scale - 1f, size = rect.sizeDelta.x;
        rect.localScale = Vector3.one * scale;
        // The pivot is the top-left corner; shift so the icon grows about its centre and hops up a little.
        rect.anchoredPosition = slotPopBase[i] + new Vector2(-size * 0.5f * grow, size * 0.5f * grow + 4f * Mathf.Sin(t * Mathf.PI));
    }

    private void AnimateChip(int i)
    {
        float dt = Time.unscaledDeltaTime;
        float scale = 1f, shakeX = 0f, flash = 0f; Color tint = GainColor;
        if (chipPulse[i] >= 0f)
        {
            chipPulse[i] += dt;
            float t = chipPulse[i] / 0.35f;
            if (t >= 1f) chipPulse[i] = -1f;
            else { scale = 1f + 0.35f * Mathf.Sin(t * Mathf.PI) * (1f - t * 0.5f); flash = 1f - t; tint = chipDelta[i] > 0 ? GainColor : LossColor; }
        }
        if (chipShake[i] >= 0f)
        {
            chipShake[i] += dt;
            float t = chipShake[i] / 0.5f;
            if (t >= 1f) chipShake[i] = -1f;
            else { shakeX = Mathf.Sin(chipShake[i] * 70f) * 5f * (1f - t); flash = Mathf.Max(flash, 1f - t); tint = LossColor; }
        }
        // Icon and value grow about their own centres; positions match ApplyLayout.
        float grow = scale - 1f;
        chipIcons[i].rectTransform.localScale = Vector3.one * scale;
        chipIcons[i].rectTransform.anchoredPosition = new Vector2(4f - 11f * grow + shakeX, -4f + 11f * grow);
        chipValues[i].rectTransform.localScale = Vector3.one * (scale / EcoUI.RasterScale); // labels draw at the 2× raster
        chipValues[i].rectTransform.anchoredPosition = new Vector2(32f + shakeX, (training ? -1f : -6f) + 8.5f * grow);
        var text = hudStyle.ColorFor(Tone.Text);
        chipValues[i].color = flash > 0f ? Color.Lerp(text, tint, Mathf.Clamp01(flash * 1.4f)) : text;
        chipFlashes[i].color = new Color(tint.r, tint.g, tint.b, 0.35f * flash);
        var ghost = chipGhosts[i];
        if (chipGhostAge[i] >= 0f)
        {
            chipGhostAge[i] += dt;
            float g = chipGhostAge[i] / 1.1f;
            if (g >= 1f) { chipGhostAge[i] = -1f; ghost.gameObject.SetActive(false); return; }
            ghost.gameObject.SetActive(true);
            ghost.text = (chipDelta[i] > 0 ? "+" : "−") + Mathf.Abs(chipDelta[i]);
            var c = chipDelta[i] > 0 ? GainColor : LossColor;
            c.a = g < 0.6f ? 1f : 1f - (g - 0.6f) / 0.4f;
            ghost.color = c;
            float w = ((RectTransform)chipHits[i].transform).sizeDelta.x;
            float rise = 16f * (1f - (1f - g) * (1f - g));
            // In the top strip the ghost drops below the chip instead of leaving the screen.
            EcoUI.Layout(ghost, new Vector2(w - 60f, training ? -2f + rise : -30f - rise), new Vector2(54f, 18f));
        }
    }

    private void Update()
    {
        if (canvas == null) return;
        hudStyle.Refresh(worldClock);
        canvas.enabled = !EcoMarketUI.IsOpen && !EcoUI.ForeignWindowOpen;
        if (lastWidth != DisplayWidth || lastHeight != DisplayHeight || lastMode != EcoUI.Mode) dirty = true;
        if (Mathf.Abs(laidOutMapBottom - EcoWorldHUD.MapBottom) > 0.5f) dirty = true;
        if (!training && (laidOutChipVisible != EcoRunUI.ChipVisible || Mathf.Abs(laidOutLeftTop - EcoWorldHUD.LeftColumnTop) > 0.5f
            || laidOutStripMask != stripMask)) dirty = true;
        if (weapons == null) return;
        bool building = weapons.Builder != null && weapons.Builder.IsBuilding;
        if (buildingLayout != building) dirty = true;
        bool showControls = building || weapons.AutomaticCombatActive || Time.unscaledTime < showControlsUntil;
        if (controlsVisible != showControls) { controlsVisible = showControls; dirty = true; }
        if (dirty) ApplyLayout();
        int selected = building ? weapons.Builder.Selection % BuilderSlotCount : (int)weapons.Selected;
        Color raised = hudStyle.ColorFor(Tone.Raised);
        Color idle = training ? Color.Lerp(hudStyle.ColorFor(Tone.Surface), raised, 0.5f) : Color.clear;
        Color selectedSurface = training ? Color.Lerp(raised, hudStyle.ColorFor(building ? Tone.Amber : Tone.Leaf), 0.2f) : raised;
        if (selected != lastSlot && lastSlot >= 0 && building == lastSlotBuilding && selected >= 0 && selected < slotPop.Length && slotIcon[selected] != null)
        {
            if (slotPop[selected] < 0f) slotPopBase[selected] = slotIcon[selected].rectTransform.anchoredPosition;
            slotPop[selected] = 0f;
        }
        lastSlot = selected; lastSlotBuilding = building;
        for (int i = 0; i < PlayerWeaponSystem.ToolCount; i++)
        {
            bool showSlot = !building || i < BuilderSlotCount;
            if (slotRects[i].gameObject.activeSelf != showSlot) slotRects[i].gameObject.SetActive(showSlot);
            AnimateSlot(i);
            if (!showSlot) continue;
            bool active = selected == i;
            slotBg[i].color = active ? selectedSurface : idle;
            slotMarker[i].enabled = active;
            slotMarker[i].color = hudStyle.ColorFor(building ? Tone.Amber : Tone.Leaf);
            slotCountBg[i].gameObject.SetActive(building && !string.IsNullOrEmpty(slotCounts[i].text));
        }
        if (Time.unscaledTime >= refreshAt) { refreshAt = Time.unscaledTime + 0.1f; Refresh(); }
    }

    private void OnInventoryChanged() { objectiveAt = 0f; Refresh(); }

    private void Refresh()
    {
        if (weapons == null || canvas == null) return;
        worldClock = EcoWorldClock.Current;
        // Vitals
        float[] values = { vitals != null ? vitals.Energy : 100, weapons.Energy, weapons.Water };
        float[] maxima = { vitals != null ? vitals.maximumEnergy : 100, weapons.maximumEnergy, weapons.maximumWater };
        Color[] colors = { values[0] <= maxima[0] * 0.2f ? new Color32(221, 137, 103, 255) : hudStyle.ColorFor(Tone.Leaf),
            hudStyle.ColorFor(Tone.Amber), weapons.HasDirtyWater ? new Color32(196, 157, 101, 255) : WaterColor };
        meterNames[2].text = weapons.HasDirtyWater ? "Kirli su" : "Temiz su";
        EcoUI.SetIcon(meterIcons[2], weapons.HasDirtyWater ? "water_dirty" : "water");
        for (int i = 0; i < 3; i++)
        {
            EcoUI.SetMeter(meterFills[i], meterTracks[i], values[i] / Mathf.Max(1f, maxima[i]), colors[i]);
            meterValues[i].text = Mathf.CeilToInt(values[i]) + " / " + Mathf.CeilToInt(maxima[i]);
        }
        vitalsCard.summary.text = "<color=#" + EcoUI.Hex(colors[0]) + ">" + Mathf.CeilToInt(values[0]) + "</color>  ·  <color=#" + EcoUI.Hex(colors[1]) + ">"
            + Mathf.CeilToInt(values[1]) + " EB</color>  ·  <color=#" + EcoUI.Hex(colors[2]) + ">" + Mathf.CeilToInt(values[2]) + " SB</color>";
        if (worldClock != null)
        {
            EcoUI.SetIcon(weatherIcon, EcoIcons.Weather(worldClock));
            weatherText.text = "Gün " + worldClock.day + "  " + Mathf.FloorToInt(worldClock.hour).ToString("00") + ":" + Mathf.FloorToInt(worldClock.hour % 1f * 60f).ToString("00")
                + "  ·  " + worldClock.WeatherName;
            // GDD v4 Ö2: the first sunset of a game explains why panels stop and introduces the flashlight (once per save).
            if (!training && EcoWorldClock.IsDaylight(worldClock.hour) && worldClock.SecondsUntilSunset < 20f && EcoDiscoveries.Remember("hint.sunset"))
                weapons.ShowFeedback("Güneş batıyor · panel durur, batarya ve rüzgâr gece işi sürdürür · [6] fener");
            int wind = Mathf.RoundToInt(worldClock.windStrength * 100);
            windText.text = "%" + wind + (wind > 70 ? " güçlü" : wind < 25 ? " sakin" : "");
        }
        // Resources
        int[] counts =
        {
            weapons.Metal, weapons.Plastic, weapons.Food, weapons.Compost, weapons.CleanFish, weapons.DirtyFish, weapons.SmallFilters, weapons.LargeFilters,
            weapons.CollectedMetalScrap + weapons.CollectedPlasticScrap, weapons.CollectedOrganicWaste,
        };
        string resourceGain = null;
        int mask = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (i < 2 || counts[i] > 0) mask |= 1 << i; // metal and plastic always; the rest once the player has some
            chipValues[i].text = counts[i].ToString();
            int gain = counts[i] - lastResources[i];
            if (resourcesReady && gain > 0 && resourceGain == null) resourceGain = "+" + gain + " " + Chips[i].name;
            if (resourcesReady && gain != 0)
            {
                // Changes that come in quick succession add up in one ghost ("+2", then "+4").
                bool sameWay = chipGhostAge[i] >= 0f && chipGhostAge[i] < 0.6f && System.Math.Sign(chipDelta[i]) == System.Math.Sign(gain);
                chipDelta[i] = sameWay ? chipDelta[i] + gain : gain;
                chipPulse[i] = 0f; chipGhostAge[i] = 0f;
            }
            lastResources[i] = counts[i];
            AnimateChip(i);
        }
        resourcesReady = true;
        stripMask = mask;
        if (resourceGain != null)
        {
            resourceNoticeText.text = resourceGain;
            resourceNoticeUntil = Time.unscaledTime + 2.4f;
        }
        resourceNotice.gameObject.SetActive(training && !resourcesCard.body.gameObject.activeSelf
            && EcoUI.Mode != EcoUI.HudMode.Hidden && Time.unscaledTime < resourceNoticeUntil);
        if (weapons.Progression != null)
        {
            bool max = weapons.Progression.Level == EcoProgression.MaximumLevel;
            // GDD §7: YEP is a finite score (360); every 40 YEP is one specialisation right (9 in total).
            var progression = weapons.Progression;
            yepText.text = training ? "YEP " + progression.Experience + " / " + EcoProgression.MaximumExperience + "   ·   Hak " + progression.EarnedRights + " / 9"
                : "YEP " + progression.Experience;
            EcoUI.SetMeter(yepFill, yepTrack, max ? 1f : (progression.Experience % EcoProgression.PointsPerRight) / (float)EcoProgression.PointsPerRight, hudStyle.ColorFor(Tone.Amber));
        }
        // Tool belt
        slotCounts[0].text = Mathf.CeilToInt(weapons.Water).ToString();
        slotCounts[1].text = (weapons.MetalMode ? weapons.MetalAmmo : weapons.SeedCount(weapons.SelectedSeed)).ToString();
        slotCounts[2].text = (weapons.CollectedMetalScrap + weapons.CollectedPlasticScrap + weapons.CollectedOrganicWaste).ToString();
        slotCounts[3].text = ""; slotCounts[4].text = "";
        slotCounts[(int)PlayerWeaponSystem.Tool.Flashlight].text = weapons.FlashlightOn ? "Açık" : "Kapalı";
        string[] modes = { "Toplama", "Anti-vakum", "Su" };
        string[] modeIcons = { "tool_vacuum", "w_wind", "water" };
        var tool = weapons.Selected;
        mode.text = ToolNames[(int)tool] + (tool == PlayerWeaponSystem.Tool.Vacuum ? "  ·  " + modes[(int)weapons.Mode]
            : tool == PlayerWeaponSystem.Tool.SeedGun ? "  ·  " + (weapons.MetalMode ? "Demir top" : EcoCropCatalog.Get(weapons.SelectedSeed).Name + " · " + EcoCropCatalog.Get(weapons.SelectedSeed).Climate)
            : tool == PlayerWeaponSystem.Tool.Flashlight ? "  ·  " + (weapons.FlashlightOn ? "Açık" : "Kapalı") : "");
        EcoUI.SetIcon(modeIcon, tool == PlayerWeaponSystem.Tool.Vacuum ? modeIcons[(int)weapons.Mode] : tool == PlayerWeaponSystem.Tool.SeedGun && weapons.MetalMode ? "ammo" : ToolIcons[(int)tool]);
        string nextControls = weapons.AutomaticCombatActive ? "[Sol tık] Hedef değiştir · [Sağ tık] Saldırıyı bırak"
            : tool == PlayerWeaponSystem.Tool.Hands ? EcoKeys.Tag(EcoKeys.Action.Interact) + " Etkileşim"
            : tool == PlayerWeaponSystem.Tool.Flashlight ? "[Sol tık] Aç / kapat"
            : tool == PlayerWeaponSystem.Tool.Scanner ? "[Sol tık] Tara"
            : tool == PlayerWeaponSystem.Tool.Recycler ? "Basılı tut: dönüştür · Tıkla: saldır · " + EcoKeys.Tag(EcoKeys.Action.Rotate) + " Gübrele"
            : tool == PlayerWeaponSystem.Tool.Vacuum ? (weapons.Mode == PlayerWeaponSystem.VacuumMode.Water
                ? "Basılı tut: sula / su aktar · " : "Basılı tut: topla / su çek · ") + "Düşmana tıkla: saldır · " + EcoKeys.Tag(EcoKeys.Action.Mode) + " Mod"
            : tool == PlayerWeaponSystem.Tool.SeedGun && weapons.MetalMode ? "Düşmana tıkla: saldır · " + EcoKeys.Tag(EcoKeys.Action.Mode) + " Mod"
            : "[Sol tık] Kullan  ·  " + EcoKeys.Tag(EcoKeys.Action.Mode) + " Mod" + (tool == PlayerWeaponSystem.Tool.SeedGun && !weapons.MetalMode ? "  ·  " + EcoKeys.Tag(EcoKeys.Action.Rotate) + " Tohum" : "");
        // A fresh scan result is labelled where it was scanned; otherwise the hint for what the cursor is on.
        bool scanShown = tool == PlayerWeaponSystem.Tool.Scanner && !string.IsNullOrEmpty(weapons.LastScan) && Time.time - weapons.LastScanTime < 8f;
        context.text = scanShown ? weapons.LastScan : weapons.ContextHint();
        bool contextInWorld = scanShown || weapons.ContextAnchored;
        Vector3 contextTop = scanShown ? weapons.LastScanTop : weapons.ContextTop;
        bool building = weapons.Builder != null && weapons.Builder.IsBuilding;
        for (int i = 0; i < PlayerWeaponSystem.ToolCount; i++)
        {
            if (building && i >= BuilderSlotCount) continue;
            slotTitles[i].text = building ? weapons.Builder.SlotName(i) : ToolNames[i];
            EcoUI.AddTooltip(slotBg[i].gameObject, building ? weapons.Builder.SlotTip(i) : ToolTips[i]);
            if (building) { slotCounts[i].text = weapons.Builder.SlotCost(i); EcoUI.SetIcon(slotIcon[i], BuildIcon(weapons.Builder.Page * BuilderSlotCount + i)); }
            else if (toolIcons != null && i < toolIcons.Length && toolIcons[i] != null)
            {
                slotIcon[i].sprite = toolIcons[i]; slotIcon[i].enabled = true;
            }
            else EcoUI.SetIcon(slotIcon[i], ToolIcons[i]);
        }
        if (building)
        {
            mode.text = "İnşa  ·  " + weapons.Builder.SelectedName + "  ·  Sayfa " + (weapons.Builder.Page + 1) + "/" + weapons.Builder.PageCount;
            EcoUI.SetIcon(modeIcon, "ui_build");
            nextControls = "[Tab] Sayfa  ·  [Sol tık] Kur  ·  " + EcoKeys.Tag(EcoKeys.Action.Rotate) + " Döndür  ·  " + EcoKeys.Tag(EcoKeys.Action.Build) + " Çık";
            context.text = weapons.Builder.Status;
            contextInWorld = false; // the build status is about the ghost and the money, not a thing in the world
        }
        int tutorialStep = EcoEnergyTutorial.Current is { Active: true } tutorial ? tutorial.stage : -1;
        if (instructions.text != nextControls || (tutorialStep >= 0 && tutorialStep != lastTutorialStep))
        {
            instructions.text = nextControls;
            showControlsUntil = Time.unscaledTime + (lastTutorialStep < 0 && tutorialStep >= 0 ? 10f : 4.5f);
        }
        lastTutorialStep = tutorialStep;
        bool contextShown = !string.IsNullOrEmpty(context.text) && (training || EcoUI.Mode != EcoUI.HudMode.Hidden);
        // Feedback (GDD v5 §21, "Geri bildirim 12"): a hint about a thing is written above that thing in the world.
        if (contextShown && contextInWorld && !EcoUI.WorldCovered && !PlayerController.Paused) EcoContextLabel.Show(context.text, contextTop); else EcoContextLabel.Hide();
        SetVisible(contextBg, context, contextShown && !contextInWorld);
        FitContext();
        // Charging no longer holds a top-centre notice: it flipped between "şarj oluyor" and "elektrik bekleniyor" as the
        // supply came and went. The station's own world label ("[E] Şarjı bırak") and the tool energy bar tell it.
        feedback.text = Time.time < weapons.FeedbackUntil ? weapons.Feedback : "";
        SetVisible(feedbackBg, feedback, !string.IsNullOrEmpty(feedback.text));
        // Never under the region banner: both live at the top centre.
        feedbackPanel.anchoredPosition = new Vector2(feedbackPanel.anchoredPosition.x,
            -Mathf.Max(feedbackTop, EcoWorldHUD.BannerBottom + 8f, EcoFinale.CardBottomPixels / Mathf.Max(0.01f, uiScale) + 8f));
        bool recovering = vitals != null && vitals.IsRecovering;
        recovery.text = recovering ? "ENERJİ TOPLANIYOR\n" + vitals.RecoveryRemaining.ToString("0.0") + " saniye" : "";
        SetVisible(recoveryBg, recovery, recovering);
        if (!training && Time.unscaledTime >= objectiveAt) { objectiveAt = Time.unscaledTime + 0.5f; RefreshObjective(); }
    }

    /// <summary>One line that shrinks (down to 10 pt) instead of wrapping or running into its neighbour.</summary>
    private static void FitOneLine(Text text, int size)
    {
        text.horizontalOverflow = HorizontalWrapMode.Wrap; text.resizeTextForBestFit = true;
        text.resizeTextMaxSize = size * EcoUI.RasterScale; text.resizeTextMinSize = 10 * EcoUI.RasterScale;
    }

    private float contextMaxWidth = 460f, contextBottom;
    private string contextFitFor;

    // The hint card hugs its text: a one-line "[E] Hasat et" no longer sits in a 460×68 box.
    private void FitContext()
    {
        if (context == null || context.text == contextFitFor) return;
        contextFitFor = context.text;
        float width = Mathf.Min(contextMaxWidth, context.preferredWidth / EcoUI.RasterScale + 36f);
        EcoUI.Layout(context, new Vector2(14f, -6f), new Vector2(width - 28f, 60f));
        float textHeight = Mathf.Clamp(context.preferredHeight / EcoUI.RasterScale, 20f, 60f);
        EcoUI.Layout(context, new Vector2(14f, -6f), new Vector2(width - 28f, textHeight));
        float panelHeight = textHeight + 12f;
        EcoUI.Place(contextPanel, new Vector2(0f, contextBottom + panelHeight * 0.5f), new Vector2(width, panelHeight));
    }

    private static void FloatingText(Text text)
    {
        text.color = EcoUI.PaperInk;
        var outline = text.GetComponent<Outline>();
        if (outline == null) outline = text.gameObject.AddComponent<Outline>();
        outline.effectColor = new Color(0.035f, 0.055f, 0.025f, 0.85f);
        outline.effectDistance = new Vector2(2f, -2f);
    }

    private static void HudFrame(EcoUI.Card card, bool visible)
    {
        card.background.enabled = visible;
        card.background.raycastTarget = visible;
        card.rule.gameObject.SetActive(visible && !card.IsCollapsed);
    }

    private static void PlaceToggle(EcoUI.Card card, Vector2 position)
    {
        var toggleRect = (RectTransform)card.toggle.transform;
        toggleRect.anchorMin = toggleRect.anchorMax = new Vector2(1, 1);
        toggleRect.pivot = Vector2.one;
        EcoUI.Place(toggleRect, position, new Vector2(18f, 18f));
    }
    private static string BuildIcon(int index)
    {
        if (index == EcoBuildingCatalog.Entries.Length) return "electricity";
        if (index == EcoBuildingCatalog.Entries.Length + 1) return "water";
        if (index > EcoBuildingCatalog.Entries.Length + 1) return ""; // empty slot on the last page
        if (index < 0 || index >= EcoBuildingCatalog.Entries.Length) return "ui_build";
        return EcoBuildingCatalog.Entries[index].Id switch
        {
            "solar" => "poi_solar", "wind" => "poi_turbine", "battery" => "electricity", "charger" => "poi_charge", "intake" => "water",
            "purifier" => "filter", "tank" => "water_quality", "recycling" => "tool_recycle", "farm" => "seed", "hydro" => "poi_hydro", _ => "ui_build",
        };
    }

    private static Vector3? Nearest<T>(T[] items, System.Func<T, bool> valid, Vector3 from) where T : Component
    {
        Vector3? best = null; float bestDistance = float.MaxValue;
        foreach (var item in items)
        {
            if (!valid(item)) continue;
            float d = (item.transform.position - from).sqrMagnitude;
            if (d < bestDistance) { bestDistance = d; best = item.transform.position; }
        }
        return best;
    }

    private int seenFinished;
    private void RefreshObjective()
    {
        var enemies = FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None); int alive = 0;
        // Only nearby threats are an objective; enemies elsewhere on the map show on the map instead (GDD §4 first minutes).
        Vector3 here = weapons != null ? weapons.transform.position : Vector3.zero;
        for (int i = 0; i < enemies.Length; i++)
            if (enemies[i] != null && enemies[i].State != EnemyBrain.Behaviour.Dead && enemies[i].Health > 0f
                && (enemies[i].transform.position - here).sqrMagnitude < 30f * 30f) alive++;
        string text;
        // Each step says what to do and with which key; the guide marker (EcoGuide) shows where.
        Vector3? goal = null; string goalName = "";
        var finale = EcoFinale.Current; var readiness = EcoProjects.Current;
        var tutorial = EcoEnergyTutorial.Current;
        // A picked quest leads the card after the initial construction lesson has been learned.
        var tracked = EcoQuestBoard.Tracked(here);
        if (EcoQuestBoard.FinishedCount != seenFinished)
        {
            seenFinished = EcoQuestBoard.FinishedCount;
            weapons?.ShowFeedback("GÖREV TAMAMLANDI • " + EcoQuestBoard.LastFinished + " · " + EcoKeys.Tag(EcoKeys.Action.Quests) + " yan görevlerden yenisini seç");
        }
        // GDD §12: the endgame state outranks the early-game guidance.
        if (finale != null && finale.Won) text = "Final kazanıldı · serbest oyun: siparişler ve çevre";
        else if (finale != null && finale.Fighting) text = "Finali tamamla · Faz " + (finale.Phase + 1) + "/3";
        else if (tutorial != null && tutorial.Active)
        {
            text = tutorial.StepText;
            goal = tutorial.Target; goalName = tutorial.TargetName;
        }
        else if (tracked != null)
        {
            text = tracked.title + " · " + tracked.detail;
            goal = tracked.target; goalName = tracked.title;
        }
        else if (EcoRun.Current != null && EcoRun.Current.Active ? EcoRun.Current.FinaleOpen && (finale == null || !finale.Won)
            : readiness != null && readiness.Readiness >= EcoFinale.MinimumReadiness)
        {
            text = "Final hazır · buzul terminalinde " + EcoKeys.Tag(EcoKeys.Action.Finale);
            if (EcoGlacierStation.Current != null) { goal = EcoGlacierStation.Current.transform.position; goalName = "Buzul terminali"; }
        }
        else if (alive > 0)
        {
            text = "Yakında tehdit · " + alive + " çevresel tehdit (aracın uygun modunu kullan)";
            goal = Nearest(enemies, e => e != null && e.State != EnemyBrain.Behaviour.Dead && e.Health > 0f, here); goalName = "Tehdit";
        }
        else if (EcoStory.Current != null && !EcoStory.Current.intro)
        {
            text = "Mahalle çocuğuyla konuş · Şehir meydanı, " + EcoKeys.Tag(EcoKeys.Action.Interact);
            if (EcoStory.Current.Child != null) { goal = EcoStory.Current.Child.position; goalName = "Mahalle çocuğu"; }
        }
        else
        {
            var crops = FindObjectsByType<PlantedSeed>(FindObjectsSortMode.None); bool mature = false, living = false, thirsty = false;
            for (int i = 0; i < crops.Length; i++)
            {
                if (crops[i] == null || crops[i].IsWithered) continue;
                living = true; if (crops[i].IsMature) mature = true; if (crops[i].NeedsWater) thirsty = true;
            }
            var projects = EcoProjects.Current;
            int open = -1;
            // In a run the next step follows the valley's goals (required first); otherwise the first open project.
            if (projects != null && EcoRun.Current != null && EcoRun.Current.Active) open = EcoRun.Current.FocusProject(projects);
            else if (projects != null) for (int i = 0; i < projects.All.Count; i++) if (!projects.All[i].done) { open = i; break; }
            if (!living)
            {
                text = "Ekim alanına tohum ek · [2] tohum aracı, sol tık";
                // Built farms count, and so do the base's planting beds (the start has beds, not an EcoFarm).
                var farm = Nearest(FindObjectsByType<EcoFarm>(FindObjectsSortMode.None), f => f != null, here);
                var bed = Nearest(FindObjectsByType<PlantingSurface>(FindObjectsSortMode.None), s => s != null, here);
                goal = farm == null || (bed != null && (bed.Value - here).sqrMagnitude < (farm.Value - here).sqrMagnitude) ? bed : farm;
                goalName = "Ekim alanı";
            }
            else if (mature)
            {
                text = "Olgun bitkiyi hasat et · yanında " + EcoKeys.Tag(EcoKeys.Action.Interact);
                goal = Nearest(crops, c => c != null && c.IsMature, here); goalName = "Hasat";
            }
            else if (thirsty)
            {
                text = "Bitkini sula · yanında " + EcoKeys.Tag(EcoKeys.Action.Interact) + " ya da vakumla sol tık";
                goal = Nearest(crops, c => c != null && c.NeedsWater, here); goalName = "Susuz bitki";
            }
            // GDD v4 Ö3/Ö5: the open project is shown while crops grow (the first one is charged at the base station before
            // sunset) and no longer waits for harvested food; the step names the key, or the missing material and its source.
            else if (EcoHomeSaving.Current != null && EcoHomeSaving.Current.WantsObjective(out var savingText, out var savingGoal)) { text = savingText; goal = savingGoal; goalName = "Ev sayacı"; }
            else if (open >= 0) text = projects.Step(open, out goal, out goalName);
            else if (weapons.Food > 0) text = "Ekosistemi koru · " + EcoKeys.Tag(EcoKeys.Action.Quests) + " yan görevlerden bir iş seç";
            else
            {
                text = "Bitkin büyüyor · bu sırada atıkları [1] vakumla topla";
                goal = Nearest(FindObjectsByType<RecyclableResource>(FindObjectsSortMode.None), r => r != null, here); goalName = "Atık";
            }
        }
        EcoGuide.Target = goal; EcoGuide.Label = goalName;
        EcoPlaytestLog.Objective(text);
        Objective = text;
        if (fullObjective != text)
        {
            fullObjective = text;
            EcoUI.AddTooltip(objectiveCard.root.gameObject, fullObjective);
            dirty = true;
        }
    }

    private float ObjectiveWidth(string text, int fontSize)
    {
        var settings = objective.GetGenerationSettings(Vector2.zero);
        settings.fontSize = fontSize * EcoUI.RasterScale;
        settings.resizeTextForBestFit = false;
        settings.horizontalOverflow = HorizontalWrapMode.Overflow;
        return objectiveMeasure.GetPreferredWidth(text, settings) / (EcoUI.RasterScale * Mathf.Max(.01f, settings.scaleFactor));
    }

    private void FitObjective(Text label, float width, int maximumFont)
    {
        const int minimumFont = 12;
        string text = fullObjective.Replace('\n', ' ');
        int size = maximumFont;
        while (size > minimumFont && ObjectiveWidth(text, size) > width) size--;
        if (ObjectiveWidth(text, size) > width)
        {
            int start = 0, end = text.Length;
            while (start < end)
            {
                int middle = (start + end + 1) / 2;
                if (ObjectiveWidth(text.Substring(0, middle) + "…", size) <= width) start = middle;
                else end = middle - 1;
            }
            text = text.Substring(0, start).TrimEnd() + "…";
        }
        label.resizeTextForBestFit = false;
        label.horizontalOverflow = HorizontalWrapMode.Overflow;
        label.fontSize = size * EcoUI.RasterScale;
        label.text = text;
    }

    // ------------------------------------------------------------------ layout

    private void ApplyLayout()
    {
        dirty = false;
        lastWidth = DisplayWidth; lastHeight = DisplayHeight; lastMode = EcoUI.Mode;
        float scale = EcoUI.Scale(canvas);
        scaler.scaleFactor = scale; canvas.scaleFactor = scale; uiScale = scale;
        float width = lastWidth / scale, height = lastHeight / scale;
        const float margin = 16f;
        bool compact = width < 1250f;
        var hudMode = training ? EcoUI.HudMode.Full : EcoUI.Mode;
        bool hidden = hudMode == EcoUI.HudMode.Hidden, sade = hudMode == EcoUI.HudMode.Compact;
        float leftWidth = LeftColumnWidth, rightWidth = compact ? 250f : 276f;
        bool narrow = width - leftWidth - rightWidth - 4f * margin < 280f;

        const float vitalsWidth = CompactLeftWidth;
        vitalsCard.SetVisible(!hidden);
        vitalsCard.Layout(new Vector2(margin, -margin), vitalsWidth, 68f, forceExpanded: training);
        vitalsCard.toggle.gameObject.SetActive(!training);
        bool vitalsCollapsed = !training && vitalsCard.IsCollapsed;
        float vh = vitalsCollapsed ? 32f : 68f;
        vitalsCard.root.sizeDelta = new Vector2(vitalsWidth, vh);
        HudFrame(vitalsCard, true); vitalsCard.rule.gameObject.SetActive(false);
        vitalsCard.title.gameObject.SetActive(false); vitalsCard.icon.gameObject.SetActive(false);
        vitalsCard.summary.gameObject.SetActive(vitalsCollapsed);
        vitalsCard.summary.alignment = TextAnchor.MiddleLeft;
        EcoUI.Layout(vitalsCard.summary, new Vector2(40f, -6f), new Vector2(vitalsWidth - 68f, 20f));
        EcoUI.Place(vitalsCard.body, Vector2.zero, new Vector2(vitalsWidth, 68f));
        PlaceToggle(vitalsCard, new Vector2(-5f, -5f));
        bool hasPortrait = portrait.enabled && portrait.sprite != null;
        portraitRoot.gameObject.SetActive(hasPortrait);
        EcoUI.Place(portraitRoot, vitalsCollapsed ? new Vector2(5f, -3f) : new Vector2(8f, -12f),
            Vector2.one * (vitalsCollapsed ? 26f : 44f));
        float meterX = hasPortrait ? 59f : 8f;
        for (int i = 0; i < 3; i++)
        {
            float y = -9f - i * 17f;
            meterNames[i].gameObject.SetActive(false);
            meterValues[i].fontSize = 12 * EcoUI.RasterScale;
            EcoUI.LayoutIcon(meterIcons[i], new Vector2(meterX, y - 1f), 14f);
            EcoUI.Layout(meterValues[i], new Vector2(vitalsWidth - 78f, y), new Vector2(54f, 16f));
            EcoUI.Place(meterTracks[i], new Vector2(meterX + 20f, y - 7f), new Vector2(vitalsWidth - meterX - 105f, 3.5f));
            EcoUI.Place(meterHits[i], new Vector2(meterX - 2f, y), new Vector2(vitalsWidth - meterX - 23f, 16f));
        }
        // Day, time and weather moved to the map card (GDD §13, top right).
        weatherIcon.gameObject.SetActive(false); weatherText.gameObject.SetActive(false);
        windIcon.gameObject.SetActive(false); windText.gameObject.SetActive(false); clockIcon.gameObject.SetActive(false);
        VitalsBottom = hidden ? margin : margin + vh;

        // Resources card, under EcoWorldHUD's map card in the right column.
        bool showResources = !hidden;
        resourcesCard.SetVisible(showResources);
        laidOutMapBottom = EcoWorldHUD.MapBottom;
        float ry = training ? margin : EcoWorldHUD.MapBottom + 7f;
        float chipW = (rightWidth - 30f) * 0.5f;
        int trainingChip = 0;
        for (int i = 0; i < Chips.Length; i++)
        {
            var rt = (RectTransform)chipHits[i].transform;
            if (training)
            {
                rt.gameObject.SetActive(i == 0 || i == 1 || i == 6 || i == 8);
                if (!rt.gameObject.activeSelf) continue;
            }
            int rowSlot = training ? trainingChip++ : i;
            EcoUI.Place(rt, new Vector2(10f + (rowSlot % 2) * (chipW + 10f), -6f - (rowSlot / 2) * 32f), new Vector2(chipW, 30f));
            EcoUI.LayoutIcon(chipIcons[i], new Vector2(4f, -4f), 22f);
            EcoUI.Layout(chipValues[i], new Vector2(32f, -1f), new Vector2(chipW - 38f, 17f));
            EcoUI.Layout(chipNames[i], new Vector2(32f, -18f), new Vector2(chipW - 38f, 12f));
            FitOneLine(chipNames[i], 11);
        }
        float yy = -6f - 5 * 32f - 4f;
        EcoUI.LayoutIcon(yepIcon, new Vector2(10f, yy), 24f);
        EcoUI.Layout(yepText, new Vector2(40f, yy), new Vector2(rightWidth - 52f, 18f));
        EcoUI.Place(yepTrack, new Vector2(40f, yy - 21f), new Vector2(rightWidth - 52f, 6f));
        yepIcon.gameObject.SetActive(!training);
        yepText.gameObject.SetActive(!training);
        yepTrack.gameObject.SetActive(!training);
        // Sade mode starts these cards closed (EcoUI.StartsCollapsed) but the toggle still opens them; forcing them shut
        // here left the expand button doing nothing.
        bool resourceCompact = !training && (resourcesCard.IsCollapsed || ry + 240f > height - margin);
        resourcesCard.Layout(new Vector2(-margin, -ry), resourceCompact ? EcoWorldHUD.CompactMapWidth : rightWidth,
            resourceCompact ? 0f : training ? 72f : 206f, forceExpanded: training);
        resourcesCard.toggle.gameObject.SetActive(!training);
        resourcesCard.summary.gameObject.SetActive(false);
        HudFrame(resourcesCard, true);
        if (resourceCompact) resourcesCard.rule.gameObject.SetActive(false);
        PlaceToggle(resourcesCard, new Vector2(-3f, -6f));
        if (resourceCompact)
        {
            resourcesCard.body.gameObject.SetActive(false);
            resourcesCard.root.sizeDelta = new Vector2(EcoWorldHUD.CompactMapWidth, 34f);
        }
        EcoUI.Place(resourceNotice, new Vector2(-margin, -ry - 40f), new Vector2(EcoWorldHUD.CompactMapWidth, 26f));
        // The run chip (EcoRunUI) stacks under the right column: map, then resources.
        RightColumnBottomPixels = (hidden ? margin : ry + (resourcesCard.root.gameObject.activeSelf ? resourcesCard.root.sizeDelta.y : 0f)) * uiScale;
        EcoUI.Layout(resourceNoticeText, new Vector2(8f, -2f), new Vector2(EcoWorldHUD.CompactMapWidth - 18f, 20f));

        // A quest symbol and a short line, rather than a second window across the scene.
        objectiveCard.SetVisible(!hidden && !training);
        float objectiveMax = Mathf.Min(470f, narrow ? width - margin * 2f : width - leftWidth - rightWidth - 4f * margin);
        float objectiveWidth = Mathf.Min(objectiveMax, Mathf.Max(210f, ObjectiveWidth(fullObjective, 15) + 68f));
        float objectiveCenter = 0f;
        float objectiveTop = narrow ? Mathf.Max(VitalsBottom + 56f, EcoWorldHUD.MapBottom) + 12f : margin;
        objectiveCard.Layout(new Vector2(objectiveCenter, -objectiveTop), objectiveWidth, 50f, sade);
        bool objectiveCompact = sade || objectiveCard.IsCollapsed || narrow;
        float oh = objectiveCompact ? 30f : 38f;
        objectiveCard.root.sizeDelta = new Vector2(objectiveWidth, oh);
        HudFrame(objectiveCard, true); objectiveCard.rule.gameObject.SetActive(false); objectiveCard.title.gameObject.SetActive(false);
        EcoUI.LayoutIcon(objectiveCard.icon, new Vector2(9f, -(oh - 19f) * 0.5f), 19f);
        PlaceToggle(objectiveCard, new Vector2(-5f, -(oh - 18f) * 0.5f));
        objectiveCard.summary.gameObject.SetActive(objectiveCompact);
        objectiveCard.summary.alignment = TextAnchor.MiddleLeft; // next to the quest symbol, not pushed to the far edge
        EcoUI.Layout(objectiveCard.summary, new Vector2(35f, -4f), new Vector2(objectiveWidth - 61f, 22f));
        objectiveCard.body.gameObject.SetActive(!objectiveCompact);
        EcoUI.Place(objectiveCard.body, new Vector2(35f, -3f), new Vector2(objectiveWidth - 61f, 32f));
        EcoUI.Layout(objective, Vector2.zero, new Vector2(objectiveWidth - 61f, 32f));
        FitObjective(objectiveCompact ? objectiveCard.summary : objective, objectiveWidth - 65f, objectiveCompact ? 13 : 15);

        // Tool belt + mode line.
        buildingLayout = weapons != null && weapons.Builder != null && weapons.Builder.IsBuilding;
        int slotCount = buildingLayout ? BuilderSlotCount : PlayerWeaponSystem.ToolCount;
        const float slotGap = 4f, dockPadding = 4f;
        float normalDockWidth = PlayerWeaponSystem.ToolCount * (training ? 86f : 50f) + (PlayerWeaponSystem.ToolCount - 1) * slotGap + 2f * dockPadding;
        float dockWidth = Mathf.Min(buildingLayout ? 580f : normalDockWidth, width - 2f * margin);
        float slotHeight = buildingLayout ? 96f : training ? 75f : 53f;
        DockWidth = hidden ? 0f : dockWidth;
        dock.gameObject.SetActive(!hidden);
        EcoUI.Place(dock, new Vector2(0f, margin), new Vector2(dockWidth, slotHeight));
        float slotWidth = (dockWidth - (slotCount - 1) * slotGap - 2f * dockPadding) / slotCount;
        for (int i = 0; i < PlayerWeaponSystem.ToolCount; i++)
        {
            bool showSlot = i < slotCount;
            slotRects[i].gameObject.SetActive(showSlot);
            if (!showSlot) continue;
            EcoUI.Place(slotRects[i], new Vector2(dockPadding + i * (slotWidth + slotGap), -dockPadding), new Vector2(slotWidth, slotHeight - 2f * dockPadding));
            float iconSize = buildingLayout ? 38f : 27f;
            EcoUI.LayoutIcon(slotIcon[i], new Vector2((slotWidth - iconSize) * 0.5f, buildingLayout ? -7f : -9f), iconSize);
            slotKeyBg[i].color = buildingLayout ? hudStyle.ColorFor(Tone.Surface) : Color.clear;
            EcoUI.Place(slotKeyBg[i].rectTransform, new Vector2(1f, -1f), new Vector2(16f, 15f));
            EcoUI.Layout(slotKeys[i], Vector2.zero, new Vector2(16f, 15f));
            slotKeyBg[i].rectTransform.SetAsLastSibling();
            slotTitles[i].gameObject.SetActive(buildingLayout || training);
            EcoUI.Layout(slotTitles[i], new Vector2(4f, buildingLayout ? -49f : -35f), new Vector2(slotWidth - 8f, 18f));
            FitOneLine(slotTitles[i], 12);
            float countY = buildingLayout ? -68f : training ? -53f : -30f;
            EcoUI.Place(slotCountBg[i].rectTransform, new Vector2(5f, countY), new Vector2(slotWidth - 10f, 16f));
            slotCounts[i].alignment = buildingLayout ? TextAnchor.MiddleCenter : TextAnchor.MiddleRight;
            slotCounts[i].fontSize = (buildingLayout ? 12 : 10) * EcoUI.RasterScale;
            EcoUI.Layout(slotCounts[i], new Vector2(4f, countY), new Vector2(slotWidth - 8f, 14f));
            slotCounts[i].resizeTextForBestFit = buildingLayout;
            if (buildingLayout) FitOneLine(slotCounts[i], 12);
            EcoUI.Place(slotMarker[i].rectTransform, new Vector2(5f, -(slotHeight - 2f * dockPadding) + 2f), new Vector2(slotWidth - 10f, 2f));
        }
        modePanel.gameObject.SetActive(!hidden);
        bool showHint = controlsVisible && (!sade || buildingLayout);
        float modeHeight = showHint ? 43f : 28f;
        float modeWidth = Mathf.Min(buildingLayout ? 530f : showHint ? 398f : 230f, width - 2f * margin);
        EcoUI.Place(modePanel, new Vector2(0f, margin + slotHeight + 6f), new Vector2(modeWidth, modeHeight));
        EcoUI.LayoutIcon(modeIcon, new Vector2(7f, -5f), 18f);
        mode.alignment = TextAnchor.MiddleCenter;
        EcoUI.Layout(mode, new Vector2(27f, -3f), new Vector2(modeWidth - 47f, 22f));
        instructions.gameObject.SetActive(showHint);
        instructions.alignment = TextAnchor.MiddleCenter;
        EcoUI.Layout(instructions, new Vector2(8f, -23f), new Vector2(modeWidth - 16f, 16f));
        DockTop = hidden ? margin : margin + slotHeight + 6f + modeHeight;

        float contextWidth = Mathf.Min(460f, width - 2f * margin);
        contextMaxWidth = contextWidth; contextBottom = -height * 0.5f + DockTop + 10f; contextFitFor = null;
        FitContext();
        float feedbackWidth = Mathf.Min(520f, objectiveWidth + 80f);
        feedbackTop = training ? 149f : objectiveTop + oh + 10f;
        ObjectiveBottomPixels = hidden ? 0f : (objectiveTop + oh) * uiScale;
        EcoUI.Place(feedbackPanel, new Vector2(objectiveCenter, -feedbackTop), new Vector2(feedbackWidth, 56f));
        EcoUI.Layout(feedback, new Vector2(12f, -6f), new Vector2(feedbackWidth - 24f, 44f));
        EcoUI.Place(recoveryPanel, new Vector2(0f, 80f), new Vector2(Mathf.Min(460f, width - 2f * margin), 72f));
        EcoUI.Layout(recovery, new Vector2(14f, -8f), new Vector2(recoveryPanel.sizeDelta.x - 28f, 56f));
        if (!training) LayoutWorld(width, height, margin, hidden, sade, slotHeight, dockWidth);
    }

    /// <summary>The world layout (GDD v5 §21 "Geri bildirim 28"): one bottom bar with the meters, the belt and the named
    /// buttons; the counters in the top strip; the objective at the top left unless the run's quest panel carries it.</summary>
    private void LayoutWorld(float width, float height, float margin, bool hidden, bool sade, float slotHeight, float dockWidth)
    {
        // Bottom bar.
        float barH = Mathf.Max(slotHeight, 60f);
        float total = BarVitalsWidth + BarGap + dockWidth + BarGap + EcoWorldHUD.ActionsWidth;
        bool showVitals = total <= width - 2f * margin;
        if (!showVitals) total -= BarVitalsWidth + BarGap;
        float left = -total * 0.5f;
        BarLeft = left; BarWidth = hidden ? 0f : total; BarHeight = barH;
        DockWidth = hidden ? 0f : total;

        vitalsCard.SetVisible(!hidden && showVitals);
        float vw = BarVitalsWidth - 8f, vh = barH - 8f;
        vitalsCard.Layout(new Vector2(left + 4f, margin + 4f), vw, vh, forceExpanded: true);
        vitalsCard.root.sizeDelta = new Vector2(vw, vh);
        HudFrame(vitalsCard, false);
        vitalsCard.rule.gameObject.SetActive(false); vitalsCard.toggle.gameObject.SetActive(false);
        vitalsCard.title.gameObject.SetActive(false); vitalsCard.icon.gameObject.SetActive(false); vitalsCard.summary.gameObject.SetActive(false);
        EcoUI.Place(vitalsCard.body, Vector2.zero, new Vector2(vw, vh));
        bool hasPortrait = portrait.enabled && portrait.sprite != null;
        EcoUI.Place(portraitRoot, new Vector2(4f, -(vh - 42f) * 0.5f), Vector2.one * 42f);
        float meterX = hasPortrait ? 54f : 6f;
        for (int i = 0; i < 3; i++)
        {
            float y = -(vh - 45f) * 0.5f - i * 15f;
            EcoUI.LayoutIcon(meterIcons[i], new Vector2(meterX, y - 1f), 14f);
            meterValues[i].alignment = TextAnchor.MiddleRight;
            EcoUI.Layout(meterValues[i], new Vector2(vw - 66f, y), new Vector2(60f, 15f));
            EcoUI.Place(meterTracks[i], new Vector2(meterX + 20f, y - 6f), new Vector2(vw - meterX - 90f, 4f));
            EcoUI.Place(meterHits[i], new Vector2(meterX - 2f, y), new Vector2(vw - meterX, 15f));
        }

        float dockX = left + (showVitals ? BarVitalsWidth + BarGap : 0f) + dockWidth * 0.5f;
        EcoUI.Place(dock, new Vector2(dockX, margin + (barH - slotHeight) * 0.5f), new Vector2(dockWidth, slotHeight));
        dock.GetComponent<Image>().enabled = false; // the bar is the belt's frame
        separatorA.gameObject.SetActive(!hidden && showVitals);
        separatorB.gameObject.SetActive(!hidden);
        EcoUI.Place(separatorA.rectTransform, new Vector2(left + BarVitalsWidth + BarGap * 0.5f, margin + 10f), new Vector2(1f, barH - 20f));
        EcoUI.Place(separatorB.rectTransform, new Vector2(dockX + dockWidth * 0.5f + BarGap * 0.5f, margin + 10f), new Vector2(1f, barH - 20f));
        modePanel.anchoredPosition = new Vector2(dockX, margin + barH + 6f);
        DockTop = hidden ? margin : margin + barH + 6f + modePanel.sizeDelta.y;
        contextBottom = -height * 0.5f + DockTop + 10f; contextFitFor = null;
        FitContext();

        // Counters in the top strip, after the region chip; metal and plastic always, the rest once there are some.
        resourcesCard.SetVisible(false);
        resourceNotice.gameObject.SetActive(false);
        resourceStrip.gameObject.SetActive(!hidden);
        float x0 = EcoWorldHUD.RegionChipWidth + 28f;
        float room = Mathf.Max(0f, width - x0 - EcoWorldHUD.TopBarRightWidth - 8f);
        EcoUI.Place(resourceStrip, new Vector2(x0, -11f), new Vector2(room, 30f));
        float x = 0f;
        laidOutStripMask = stripMask;
        for (int i = 0; i < Chips.Length; i++)
        {
            var rt = (RectTransform)chipHits[i].transform;
            bool show = (stripMask >> i & 1) != 0 && x + StripChipWidth <= room - StripYepWidth - 6f;
            rt.gameObject.SetActive(show);
            if (!show) continue;
            EcoUI.Place(rt, new Vector2(x, 0f), new Vector2(StripChipWidth, 30f));
            EcoUI.LayoutIcon(chipIcons[i], new Vector2(4f, -4f), 22f);
            EcoUI.Layout(chipValues[i], new Vector2(32f, -6f), new Vector2(StripChipWidth - 34f, 17f));
            x += StripChipWidth + 6f;
        }
        EcoUI.Place(yepChip, new Vector2(x, 0f), new Vector2(StripYepWidth, 30f));
        EcoUI.LayoutIcon(yepIcon, new Vector2(4f, -4f), 22f);
        EcoUI.Layout(yepText, new Vector2(30f, -2f), new Vector2(StripYepWidth - 34f, 16f));
        EcoUI.Place(yepTrack, new Vector2(30f, -21f), new Vector2(StripYepWidth - 38f, 4f));
        EcoUI.Place(yepHit, Vector2.zero, new Vector2(StripYepWidth, 30f));
        RightColumnBottomPixels = EcoWorldHUD.MapBottom * uiScale;

        // Objective at the top left; in a run the quest panel (EcoRunUI) shows it with the goals instead.
        laidOutChipVisible = EcoRunUI.ChipVisible; laidOutLeftTop = EcoWorldHUD.LeftColumnTop;
        objectiveCard.SetVisible(!hidden && !EcoRunUI.ChipVisible);
        const float ow = 300f, oh = 48f;
        objectiveCard.Layout(new Vector2(margin, -EcoWorldHUD.LeftColumnTop), ow, oh, false, true);
        objectiveCard.root.sizeDelta = new Vector2(ow, oh);
        HudFrame(objectiveCard, true);
        objectiveCard.rule.gameObject.SetActive(false); objectiveCard.title.gameObject.SetActive(false);
        objectiveCard.summary.gameObject.SetActive(false); objectiveCard.toggle.gameObject.SetActive(false);
        EcoUI.LayoutIcon(objectiveCard.icon, new Vector2(11f, -14f), 20f);
        objectiveCard.body.gameObject.SetActive(true);
        EcoUI.Place(objectiveCard.body, new Vector2(40f, -6f), new Vector2(ow - 50f, 36f));
        EcoUI.Layout(objective, Vector2.zero, new Vector2(ow - 50f, 36f));
        objective.text = fullObjective;
        objective.horizontalOverflow = HorizontalWrapMode.Wrap; objective.resizeTextForBestFit = true;
        objective.resizeTextMinSize = 11 * EcoUI.RasterScale; objective.resizeTextMaxSize = 14 * EcoUI.RasterScale;

        // Notices at the top centre start under the strip.
        float stripBottom = EcoWorldHUD.TopBarBottom;
        ObjectiveBottomPixels = stripBottom * uiScale;
        feedbackTop = stripBottom + 10f;
        EcoUI.Place(feedbackPanel, new Vector2(0f, -feedbackTop), new Vector2(Mathf.Min(520f, width - 2f * margin), 56f));
        EcoUI.Layout(feedback, new Vector2(12f, -6f), new Vector2(feedbackPanel.sizeDelta.x - 24f, 44f));
        VitalsBottom = margin;
    }

    private int DisplayWidth => Mathf.Max(1, Mathf.RoundToInt(canvas.pixelRect.width));
    private int DisplayHeight => Mathf.Max(1, Mathf.RoundToInt(canvas.pixelRect.height));

    private static void SetVisible(Image background, Text text, bool visible)
    {
        if (background.gameObject.activeSelf != visible) background.gameObject.SetActive(visible);
    }

    private void OnDestroy()
    {
        EcoUI.LayoutChanged -= MarkDirty;
        if (weapons != null) weapons.Changed -= OnInventoryChanged;
        if (canvas != null) Destroy(canvas.gameObject);
        if (vitals != null) vitals.showLegacyHUD = previousLegacyHud;
    }
}
