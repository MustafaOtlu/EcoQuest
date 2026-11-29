using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

// GDD §12 final. [F] next to the terminal (glacier station, once active) starts the encounter when readiness >= 50 %,
// the terminal holds >= 40 EB / 30 SB and the vehicle carries >= 40 EB / 15 SB / 5 iron balls. Three focus orbs
// (heat -> smoke -> core) must be balanced in order; the monster only adds pressure and can never end the fight.
// Losing (recovery) removes every transient actor and resets the progress; the world is untouched and [F] retries.
public sealed class EcoFinale : MonoBehaviour
{
    public const float MinimumReadiness = 0.5f;
    public const float TerminalEnergyCap = 120f, TerminalWaterCap = 60f, BalanceSeconds = 4f, TerminalReach = 9f;
    public static EcoFinale Current { get; private set; }
    /// <summary>Bottom of the finale card in screen pixels (0 when none); the HUD feedback line stacks below it.</summary>
    public static float CardBottomPixels { get; private set; }

    public bool Won { get; private set; }
    public bool Fighting => encounter != null;
    public int Phase { get; private set; }
    public Transform EncounterRoot => encounter;
    // Saved by reflection (EcoSaveIdentity "EcoFinale" private state).
    private float terminalEnergy, terminalWater;
    public float TerminalEnergy { get => terminalEnergy; private set => terminalEnergy = value; }
    public float TerminalWater { get => terminalWater; private set => terminalWater = value; }
    public float RequiredWater => 12f * RequirementScale;
    public int RequiredMetalHits => Mathf.Max(1, Mathf.CeilToInt(5f * RequirementScale));
    public bool OutageActive => Time.time < outageUntil;
    private float RequirementScale => readiness >= 0.999f ? 0.75f : 1f;
    public Vector3 TerminalPosition => EcoGlacierStation.Current != null ? EcoGlacierStation.Current.transform.position : transform.position;

    private Transform encounter;
    private EnemyBrain boss;
    private readonly EcoFinaleFocus[] foci = new EcoFinaleFocus[3];
    private PlayerWeaponSystem weapons;
    private PlayerVitals vitals;
    private bool wasRecovering, airTransferred;
    private float readiness, bossRespawn, nextHint, nextRefresh;
    private float messageUntil;
    private string message = "";
    private GUIStyle big, small;
    private float nextOutage, outageUntil, nextDrought, nextSmog, pressureFree;
    private readonly Dictionary<EcoPowerNode, Vector2> saved = new Dictionary<EcoPowerNode, Vector2>();

    private void Awake() { Current = this; }
    private void OnDestroy() { if (Current == this) { Current = null; CardBottomPixels = 0f; } EndOutage(); }

    // ------------------------------------------------------------------ pressure (one at a time, spaced)

    private void UpdatePressure()
    {
        if (!Fighting) { nextDrought = nextSmog = 0f; return; }
        if (nextDrought <= 0f) { nextDrought = Time.time + 55f; nextSmog = Time.time + 75f; }
        if (Time.time < pressureFree || OutageActive) return;
        if (Time.time >= nextDrought)
        {
            nextDrought = Time.time + 60f; pressureFree = Time.time + 12f;
            foreach (var node in FindObjectsByType<EcoWaterNode>(FindObjectsSortMode.None))
                // GDD §12: a drought wave takes at most 20 % of the open reserve; a closed tank halves that loss.
                if (node.kind == EcoWaterNode.Kind.Tank) node.cleanWater *= 0.9f;
                else if (node.kind == EcoWaterNode.Kind.Purifier) node.cleanWater *= 0.8f;
            Say("Kuraklık! Açık rezervden %20, kapalı depodan %10 temiz su buharlaştı.", 6f);
        }
        else if (Time.time >= nextSmog)
        {
            nextSmog = Time.time + 60f; pressureFree = Time.time + 12f;
            foreach (var region in FindObjectsByType<EcoRegion>(FindObjectsSortMode.None))
            { float guard = 1f - 0.6f * region.vegetation; region.AddPollution(10f * guard, 8f * guard, 6f * guard, 5f * guard, EcoCarbonFootprint.Source.Finale); }
            Say("Duman dalgası! Bölgelerde kirlilik arttı; bitki örtüsü etkiyi azaltır.", 6f);
        }
    }

    private void UpdateOutage()
    {
        if (!Fighting) { EndOutage(); nextOutage = 0f; return; }
        if (nextOutage <= 0f) nextOutage = Time.time + 35f;
        if (!OutageActive && saved.Count > 0) EndOutage();
        if (Time.time < nextOutage || OutageActive || Time.time < pressureFree) return;
        nextOutage = Time.time + 45f; outageUntil = Time.time + 12f; pressureFree = outageUntil + 3f;
        foreach (var node in FindObjectsByType<EcoPowerNode>(FindObjectsSortMode.None))
        {
            if (node.kind != EcoPowerNode.Kind.Solar && node.kind != EcoPowerNode.Kind.Wind) continue;
            saved[node] = new Vector2(node.solarExposure, node.windExposure);
            node.solarExposure = 0f; node.windExposure = 0f;
        }
        Say("İklim Canavarı enerji hatlarını kesti! Batarya ve depolama devrede olmalı (12 sn).", 6f);
    }

    private void EndOutage()
    {
        foreach (var pair in saved) if (pair.Key != null) { pair.Key.solarExposure = pair.Value.x; pair.Key.windExposure = pair.Value.y; }
        saved.Clear(); outageUntil = 0f;
    }

    // ------------------------------------------------------------------ state

    [System.Serializable] public sealed class ReserveState { public float energy, water; }
    /// <summary>Save hook (EcoWorldSave global hooks): the terminal reserve survives save/load.</summary>
    public ReserveState CaptureState() => new ReserveState { energy = terminalEnergy, water = terminalWater };
    public void RestoreState(ReserveState state)
    {
        if (state == null) return;
        terminalEnergy = Mathf.Clamp(state.energy, 0f, TerminalEnergyCap); terminalWater = Mathf.Clamp(state.water, 0f, TerminalWaterCap);
    }

    public void RestoreState(bool won)
    {
        EndOutage();
        Won = won;
        ClearEncounter();
    }

    private void ClearEncounter()
    {
        if (encounter != null) Destroy(encounter.gameObject);
        encounter = null; boss = null; Phase = 0; airTransferred = false;
        for (int i = 0; i < foci.Length; i++) foci[i] = null;
    }

    private void Update()
    {
        // A message hidden behind the survey would expire unseen (e.g. the win text); hold its timer meanwhile.
        if (EcoSurvey.Current != null && EcoSurvey.Current.IsOpen && Time.unscaledTime <= messageUntil) messageUntil += Time.unscaledDeltaTime;
        UpdateOutage();
        UpdatePressure();
        if (Won) return;
        if (weapons == null) weapons = FindFirstObjectByType<PlayerWeaponSystem>();
        if (vitals == null) vitals = FindFirstObjectByType<PlayerVitals>();
        if (Fighting) { UpdateFight(); return; }
        var keyboard = Keyboard.current;
        if (keyboard != null && EcoKeys.Pressed(EcoKeys.Action.Finale) && !EcoUIFlow.InputBlocked && !EcoMarketUI.BlocksGameplay) TryBegin();
    }

    private void TryBegin()
    {
        var projects = EcoProjects.Current;
        if (projects == null || weapons == null) return;
        var station = EcoGlacierStation.Current;
        if (station == null || !station.Active) { Say("Final terminali buzul istasyonunda: önce istasyonu çalıştır " + EcoKeys.Tag(EcoKeys.Action.Interact) + "."); return; }
        if ((weapons.transform.position - TerminalPosition).sqrMagnitude > TerminalReach * TerminalReach) { Say("Final için buzul terminaline yaklaş ve " + EcoKeys.Tag(EcoKeys.Action.Finale) + "'ye bas."); return; }
        var run = EcoRun.Current;
        bool inRun = run != null && run.Active;
        if (inRun && !run.FinaleOpen) { Say(run.Ended ? "Bu vadinin run'ı bitti; fırtına artık gelmeyecek." : "Fırtına " + EcoRun.Days + ". gün gelir. Şimdi gün " + run.RunDay + ": hedeflerine çalış."); return; }
        if (!inRun && projects.Readiness < MinimumReadiness) { Say("Final için hazırlık yetersiz: en az " + Mathf.CeilToInt(MinimumReadiness * projects.All.Count) + " proje bitmeli (" + EcoKeys.Tag(EcoKeys.Action.Journal) + " günlük)."); return; }
        if (TerminalEnergy < 40f || TerminalWater < 30f)
        { Say("Terminal rezervi yetersiz: " + TerminalEnergy.ToString("0") + "/40 EB, " + TerminalWater.ToString("0") + "/30 SB. Terminalde " + EcoKeys.Tag(EcoKeys.Action.Interact) + " ile araçtan rezerv yükle.", 7f); return; }
        if (weapons.Energy < 40f || weapons.Water < 15f || weapons.MetalAmmo < 5)
        { Say("Araç hazır değil: en az 40 EB (" + weapons.Energy.ToString("0") + "), 15 SB (" + weapons.Water.ToString("0") + "), 5 demir top (" + weapons.MetalAmmo + ").", 7f); return; }
        Begin(StormLevel(projects));
    }

    /// <summary>0.5 (strong monster) .. 1 (weak). In a run the storm feeds on what pollution is left in the valley;
    /// outside a run the old project readiness still decides.</summary>
    private static float StormLevel(EcoProjects projects)
    {
        var run = EcoRun.Current;
        if (run != null && run.Active) return Mathf.Lerp(0.5f, 1f, Mathf.InverseLerp(25f, 85f, EcoRun.ValleyHealth()));
        return projects.Readiness;
    }

    private void Begin(float level)
    {
        EnemyBrain template = null;
        foreach (var e in FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None)) if (e != null && e.State != EnemyBrain.Behaviour.Dead) { template = e; break; }
        if (template == null) { Say("Final varlığı için çevresel tehdit şablonu bulunamadı; zafer verilmedi. Haritayı yeniden kur.", 8f); return; }
        EcoWorldSave.Current?.SaveBeforeFinale(); // pre-final snapshot; saving is deferred while the fight runs
        readiness = level; Phase = 0; airTransferred = false;
        encounter = new GameObject("Finale encounter (temporary)").transform;
        encounter.position = TerminalPosition;
        for (int i = 0; i < 3; i++)
        {
            Vector3 position = OpenFocusSpot(i * 120f + 30f);
            var go = new GameObject("Focus " + i); go.transform.SetParent(encounter, true); go.transform.position = position;
            foci[i] = go.AddComponent<EcoFinaleFocus>(); foci[i].Initialize(this, i);
        }
        SpawnBoss(template);
        RefreshFoci();
        wasRecovering = vitals != null && vitals.IsRecovering;
        pressureFree = Time.time + 10f; nextOutage = nextDrought = nextSmog = 0f;
        Say("İklim Canavarı uyandı! Odakları sırayla dengele: ısı (temiz su) → duman (anti-vakum) → çekirdek (demir top + terminalde E).", 9f);
    }

    /// <summary>A focus must be visible and reachable by spray and shots: search around the preferred bearing for ground
    /// with nothing but terrain within 2.5 m (no trees, rocks or buildings in front of the orb).</summary>
    private Vector3 OpenFocusSpot(float preferredDegrees)
    {
        Vector3 fallback = Vector3.zero; bool hasFallback = false;
        for (int step = 0; step < 24; step++)
        {
            float degrees = preferredDegrees + (step % 2 == 0 ? 1 : -1) * ((step + 1) / 2) * 10f;
            for (float radius = 12f; radius >= 9f; radius -= 1.5f)
            {
                Vector3 p = TerminalPosition + new Vector3(Mathf.Cos(degrees * Mathf.Deg2Rad), 0f, Mathf.Sin(degrees * Mathf.Deg2Rad)) * radius;
                if (!Physics.Raycast(p + Vector3.up * 50f, Vector3.down, out var hit, 150f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (!hasFallback) { fallback = hit.point; hasFallback = true; }
                if (!EcoGround.IsGround(hit.collider) || hit.normal.y < 0.85f) continue;
                bool clear = true;
                foreach (var c in Physics.OverlapSphere(hit.point + Vector3.up * 1.6f, 2.5f, ~0, QueryTriggerInteraction.Ignore))
                    if (!EcoGround.IsGround(c) && c.GetComponentInParent<PlayerController>() == null) { clear = false; break; }
                if (clear) return hit.point;
            }
        }
        return hasFallback ? fallback : TerminalPosition + Vector3.forward * 12f;
    }

    private void SpawnBoss(EnemyBrain template)
    {
        var go = template.gameObject; bool was = go.activeSelf; go.SetActive(false);
        var clone = Instantiate(go); go.SetActive(was);
        clone.name = "İklim Canavarı"; clone.transform.localScale = Vector3.one * 2.5f;
        clone.transform.SetParent(encounter, true);
        var actor = clone.AddComponent<EcoFinaleActor>(); actor.Initialize(this);
        Vector3 pos = TerminalPosition + new Vector3(0f, 0f, 16f);
        if (UnityEngine.AI.NavMesh.SamplePosition(pos, out var near, 14f, UnityEngine.AI.NavMesh.AllAreas)) pos = near.position;
        clone.transform.position = pos;
        boss = clone.GetComponent<EnemyBrain>();
        float weak = Mathf.Clamp01(readiness); // 0.5 .. 1
        boss.maximumHealth = Mathf.Lerp(1800f, 700f, weak);
        boss.damage = Mathf.Lerp(22f, 10f, weak);
        boss.moveSpeed = 2f; boss.chaseSpeed = 3.2f; boss.cooldown = 1.6f;
        boss.detectionRange = 60f; boss.leashRange = 120f; boss.attackRange = 8f;
        clone.SetActive(true);
    }

    private void UpdateFight()
    {
        bool recovering = vitals != null && vitals.IsRecovering;
        if (recovering && !wasRecovering) { Fail("Yenildin! Final sıfırlandı, dünya duruyor. Rezervi tazele ve " + EcoKeys.Tag(EcoKeys.Action.Finale) + " ile tekrar dene."); return; }
        wasRecovering = recovering;
        // The monster is pressure, not the objective: if it falls it simply returns after a pause.
        if (boss == null || boss.State == EnemyBrain.Behaviour.Dead)
        {
            if (bossRespawn <= 0f) bossRespawn = Time.time + 20f;
            else if (Time.time >= bossRespawn)
            {
                bossRespawn = 0f; EnemyBrain template = null;
                foreach (var e in FindObjectsByType<EnemyBrain>(FindObjectsSortMode.None)) if (e != null && e.State != EnemyBrain.Behaviour.Dead && e.GetComponentInParent<EcoFinaleActor>() == null) { template = e; break; }
                if (template != null) SpawnBoss(template);
            }
        }
        if (Phase > 2) return;
        var focus = foci[Phase];
        if (focus == null) { Fail("Odak kayboldu; final sıfırlandı."); return; }
        if (Phase == 0) Hold(focus, focus.WaterReceived >= RequiredWater);
        else if (Phase == 1)
        {
            if (!airTransferred && focus.AirSeconds >= 3f)
            {
                if (TerminalEnergy >= 20f) { TerminalEnergy -= 20f; airTransferred = true; Say("Anti-vakum tamam • terminalden 20 EB aktarıldı. Dengeyi koru.", 4f); }
                else if (Time.time >= nextHint) { nextHint = Time.time + 5f; Say("Terminalde 20 EB yok! Rezerv yükle " + EcoKeys.Tag(EcoKeys.Action.Interact) + ".", 4f); }
            }
            Hold(focus, airTransferred);
        }
        if (Time.unscaledTime >= nextRefresh) { nextRefresh = Time.unscaledTime + 0.25f; RefreshFoci(); }
    }

    private void Hold(EcoFinaleFocus focus, bool ok)
    {
        focus.Held = ok ? Mathf.Min(BalanceSeconds, focus.Held + Time.deltaTime) : 0f;
        if (focus.Held >= BalanceSeconds) Balance(focus);
    }

    private void Balance(EcoFinaleFocus focus)
    {
        focus.Balanced = true; Phase++;
        EcoSound.Play("finale.phase");
        RefreshFoci();
        if (Phase > 2) { Win(); return; }
        Say("Odak dengelendi! Sıradaki: " + foci[Phase].name + ".", 5f);
    }

    private void RefreshFoci() { foreach (var f in foci) if (f != null) f.RefreshVisual(); }

    private void Fail(string reason)
    {
        EcoSound.Play("event.lose");
        ClearEncounter();
        Say(reason, 9f);
    }

    private void Win()
    {
        ClearEncounter();
        Won = true;
        EcoRun.Current?.FinaleWon();
        Say("İklim Canavarı yatıştı! Yerleşim ve çocuk nefes alıyor. KAZANDIN!\nSerbest oyun sürüyor: siparişler, çevre ve yerleşim seninle.", 25f);
        EcoWorldSave.Current?.RequestAutosave();
    }

    /// <summary>[E] at the terminal: finish the core phase when armour is open, otherwise load reserve from the vehicle.</summary>
    public bool TryInteractAtTerminal(PlayerWeaponSystem w)
    {
        if (w == null || Won) return false;
        var station = EcoGlacierStation.Current;
        if (station == null || !station.Active) return false;
        if ((w.transform.position - TerminalPosition).sqrMagnitude > TerminalReach * TerminalReach) return false;
        if (Fighting && Phase == 2 && foci[2] != null && foci[2].MetalHits >= RequiredMetalHits) { Balance(foci[2]); return true; }
        float energy = Mathf.Min(20f, w.Energy, TerminalEnergyCap - TerminalEnergy);
        float water = Mathf.Min(10f, w.Water, TerminalWaterCap - TerminalWater);
        bool movedEnergy = energy >= 1f && w.TrySpendElectricity(energy);
        bool movedWater = water >= 1f && w.TryTakeCleanWater(water);
        if (movedEnergy) TerminalEnergy += energy;
        if (movedWater) TerminalWater += water;
        w.ShowFeedback(movedEnergy || movedWater
            ? "Terminal rezervi: " + TerminalEnergy.ToString("0") + "/120 EB • " + TerminalWater.ToString("0") + "/60 SB"
            : "Rezerv aktarılamadı: terminal dolu ya da araçta yeterli elektrik/temiz su yok (" + TerminalEnergy.ToString("0") + "/120 EB, " + TerminalWater.ToString("0") + "/60 SB).");
        return true;
    }

    private void Say(string text, float seconds = 6f) { message = text; messageUntil = Time.unscaledTime + seconds; }

    // ------------------------------------------------------------------ HUD

    private void OnGUI()
    {
        if (EcoUI.ForeignWindowOpen || EcoWorldHUD.OverlayOpen) { CardBottomPixels = 0f; return; }
        EcoTheme.Begin();
        if (big == null)
        {
            big = new GUIStyle(EcoTheme.Subtitle) { alignment = TextAnchor.MiddleCenter };
            small = new GUIStyle(EcoTheme.Muted) { alignment = TextAnchor.MiddleLeft, wordWrap = true, clipping = TextClipping.Clip };
        }
        float pixels = Screen.width / Mathf.Max(1f, EcoTheme.Width); // theme units -> screen pixels
        float w = EcoTheme.Width, y = EcoQuestHUD.ObjectiveBottomPixels / pixels + 10f, cardBottom = 0f;
        var projects = EcoProjects.Current;
        if (Fighting) { y = DrawFightCard(w, y) + 10f; cardBottom = y; }
        else if (!Won && projects != null && !EcoMarketUI.IsOpen && EcoGlacierStation.Current != null && EcoGlacierStation.Current.Active
            && weapons != null && (weapons.transform.position - TerminalPosition).sqrMagnitude < TerminalReach * TerminalReach)
        { y = DrawReadyCard(w, y, projects) + 10f; cardBottom = y; }
        if (Event.current.type == EventType.Repaint) CardBottomPixels = cardBottom * pixels;
        if (Time.unscaledTime <= messageUntil && message.Length > 0 && !(EcoSurvey.Current != null && EcoSurvey.Current.IsOpen))
        {
            float mw = Mathf.Min(720f, w - 40f), mh = big.CalcHeight(new GUIContent(message), mw - 48f) + 44f;
            var rect = new Rect((w - mw) * 0.5f, Mathf.Max(y, EcoTheme.Height * 0.16f), mw, mh);
            EcoTheme.Panel(rect);
            if (Fighting) Fill(new Rect(rect.x + 24f, rect.yMax - 18f, rect.width - 48f, 2f), EcoSettings.Bad);
            GUI.Label(new Rect(rect.x + 24f, rect.y + 22f, rect.width - 48f, rect.height - 44f), message, big);
        }
        EcoTheme.End();
    }

    /// <summary>Top-centre card: monster pressure bar, three phase pips and the active focus' progress.</summary>
    private float DrawFightCard(float w, float y)
    {
        float cw = Mathf.Min(560f, w - 40f);
        var focus = Phase <= 2 ? foci[Phase] : null;
        string focusText = focus != null ? "FAZ " + (Phase + 1) + "/3 · " + focus.Goal : "";
        float goalHeight = focus != null ? Mathf.Max(24f, small.CalcHeight(new GUIContent(focusText), cw - 48f)) : 0f;
        var card = new Rect((w - cw) * 0.5f, y, cw, focus != null ? 164f + goalHeight : 136f);
        EcoTheme.Panel(card);
        EcoTheme.Icon(new Rect(card.x + 22f, card.y + 24f, 30f, 30f), "poi_enemy");
        GUI.Label(new Rect(card.x + 62f, card.y + 22f, 174f, 30f), "İklim Canavarı", EcoTheme.Subtitle);
        float health = boss != null && boss.State != EnemyBrain.Behaviour.Dead ? Mathf.Clamp01(boss.Health / boss.maximumHealth) : 0f;
        var bar = new Rect(card.x + 248f, card.y + 30f, card.width - 272f, 10f);
        Fill(bar, EcoUI.Track); Fill(new Rect(bar.x, bar.y, bar.width * health, bar.height), EcoSettings.Bad);
        GUI.Label(new Rect(bar.x, bar.y + 16f, bar.width, 30f), health > 0f ? "baskı · yenmek zorunlu değil" : "geri dönüyor…", small);
        float pip = (card.width - 64f) / 3f;
        for (int i = 0; i < 3; i++)
        {
            var r = new Rect(card.x + 24f + i * (pip + 8f), card.y + 82f, pip, 32f);
            bool done = i < Phase, now = i == Phase;
            Color c = done ? new Color(0.25f, 0.9f, 0.45f) : now ? EcoFinaleFocus.ColorOf(i) : new Color(0.3f, 0.34f, 0.4f);
            Fill(r, new Color(c.r, c.g, c.b, now ? 0.28f : 0.14f));
            Fill(new Rect(r.x, r.yMax - 3f, r.width, 3f), c);
            EcoTheme.Icon(new Rect(r.x + 6f, r.y + 4f, 22f, 22f), done ? "ui_check" : EcoFinaleFocus.Icons[i]);
            GUI.Label(new Rect(r.x + 34f, r.y + 3f, r.width - 38f, 24f), EcoFinaleFocus.NameOf(i), small);
        }
        if (focus != null)
        {
            var p = new Rect(card.x + 24f, card.y + 126f, card.width - 48f, 8f);
            Fill(p, EcoUI.Track); Fill(new Rect(p.x, p.y, p.width * Mathf.Clamp01(focus.Progress), p.height), EcoFinaleFocus.ColorOf(Phase));
            GUI.Label(new Rect(p.x, p.y + 16f, p.width, goalHeight), focusText, small);
        }
        return card.yMax;
    }

    /// <summary>Checklist shown near the terminal so the player sees exactly which start condition is missing.</summary>
    private float DrawReadyCard(float w, float y, EcoProjects projects)
    {
        float cw = Mathf.Min(520f, w - 40f);
        string heading = "Final terminali · " + EcoKeys.Tag(EcoKeys.Action.Finale) + " başlat";
        var run = EcoRun.Current;
        bool inRun = run != null && run.Active;
        string readiness = inRun ? (run.FinaleOpen ? "Fırtına gecesi · canavarın gücü vadideki kirliliğe bağlı (sağlık %" + EcoRun.ValleyHealth().ToString("0") + ")"
                : "Fırtına " + EcoRun.Days + ". gün · şimdi gün " + run.RunDay)
            : "Hazırlık %" + Mathf.RoundToInt(projects.Readiness * 100f) + " / %50";
        string reserves = "Terminal " + TerminalEnergy.ToString("0") + "/40 EB · " + TerminalWater.ToString("0") + "/30 SB  (" + EcoKeys.Tag(EcoKeys.Action.Interact) + " yükle)";
        string vehicle = "Araç " + weapons.Energy.ToString("0") + "/40 EB · " + weapons.Water.ToString("0") + "/15 SB · " + weapons.MetalAmmo + "/5 top";
        float headingHeight = Mathf.Max(30f, EcoTheme.Subtitle.CalcHeight(new GUIContent(heading), cw - 84f));
        float start = 22f + headingHeight + 12f;
        float height = start + ReadyRowHeight(cw, readiness) + ReadyRowHeight(cw, reserves) + ReadyRowHeight(cw, vehicle) + 16f + 22f;
        var card = new Rect((w - cw) * 0.5f, y, cw, height);
        EcoTheme.Panel(card);
        EcoTheme.Icon(new Rect(card.x + 22f, card.y + 24f, 30f, 30f), "poi_finale");
        GUI.Label(new Rect(card.x + 62f, card.y + 22f, card.width - 84f, headingHeight), heading, EcoTheme.Subtitle);
        start = Row(card, start, "level", readiness, inRun ? run.FinaleOpen : projects.Readiness >= MinimumReadiness);
        start = Row(card, start, "electricity", reserves, TerminalEnergy >= 40f && TerminalWater >= 30f);
        Row(card, start, "ammo", vehicle, weapons.Energy >= 40f && weapons.Water >= 15f && weapons.MetalAmmo >= 5);
        return card.yMax;
    }

    private float ReadyRowHeight(float width, string text)
        => Mathf.Max(26f, small.CalcHeight(new GUIContent(text), width - 112f));

    private float Row(Rect card, float offset, string icon, string text, bool ok)
    {
        float y = card.y + offset, height = ReadyRowHeight(card.width, text);
        EcoTheme.Icon(new Rect(card.x + 24f, y + 2f, 22f, 22f), icon);
        GUI.Label(new Rect(card.x + 60f, y, card.width - 112f, height), text, small);
        EcoTheme.Icon(new Rect(card.xMax - 46f, y + 2f, 22f, 22f), ok ? "ui_check" : "ui_cross");
        return offset + height + 8f;
    }

    private static void Fill(Rect rect, Color color)
    {
        var prev = GUI.color; GUI.color = color;
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = prev;
    }
}
