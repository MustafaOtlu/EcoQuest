using System.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

[DefaultExecutionOrder(10)]
public sealed class EcoBuildController : MonoBehaviour
{
    public PlayerWeaponSystem weapons;
    public bool IsBuilding { get; private set; }
    public int Selection { get; private set; }
    public string Status { get; private set; } = "";
    public int Page => Selection / 5;
    public int PageCount => (EcoBuildingCatalog.Entries.Length + 6) / 5;
    public int CableIndex => EcoBuildingCatalog.Entries.Length;
    internal EcoPowerNode CableStart => cableStart;
    public int PipeIndex => CableIndex + 1;
    public EcoWaterNode.Fluid PipeFluid { get; private set; }
    public string SelectedName => Selection == CableIndex ? "Elektrik kablosu" : Selection == PipeIndex ? (PipeFluid == EcoWaterNode.Fluid.Clean ? "Temiz su borusu" : "Kirli su borusu") : EcoBuildingCatalog.Entries[Selection].Name;
    private GameObject preview;
    private Material previewMaterial;
    private EcoPowerNode cableStart;
    private EcoWaterNode pipeStart;
    private float yaw;
    private float shakeUntil = -1f;
    private Vector3 shownPosition; private bool shown;
    private const float Reach = 14f;
    public string SlotName(int slot)
    {
        int i = Page * 5 + slot;
        return i < CableIndex ? EcoBuildingCatalog.Entries[i].Name : i == CableIndex ? "Kablo" : i == PipeIndex ? "Su borusu" : "";
    }
    public string SlotCost(int slot)
    {
        int i = Page * 5 + slot;
        return i < CableIndex ? EcoBuildingCatalog.Entries[i].Metal + "M " + EcoBuildingCatalog.Entries[i].Plastic + "P" + (EcoDiscoveries.CanBuild(EcoBuildingCatalog.Entries[i].Id) ? "" : " • kilitli")
            : i == CableIndex ? "1M + 1P / m" : i == PipeIndex ? "2P / m" : "";
    }
    public string SlotTip(int slot)
    {
        int i = Page * 5 + slot;
        if (i == CableIndex) return "Kablo: üretici, batarya ve tüketiciyi aynı elektrik ağına bağlar. 1M + 1P / m.";
        if (i == PipeIndex) return "Su borusu: pompa, arıtma ve depoyu bağlar; " + EcoKeys.Tag(EcoKeys.Action.Mode) + " temiz/kirli su. 2P / m.";
        if (i >= CableIndex) return "";
        var entry = EcoBuildingCatalog.Entries[i];
        return entry.Name + ": " + EcoBuildingCatalog.Purpose(entry.Id) + " " + entry.Metal + "M " + entry.Plastic + "P."
            + (EcoDiscoveries.CanBuild(entry.Id) ? "" : " Kilitli: " + EcoDiscoveries.UnlockReason(entry.Id));
    }
    public void NextPage() => Select(((Page + 1) % PageCount) * 5);
    public void TogglePipeFluid() { PipeFluid = PipeFluid == EcoWaterNode.Fluid.Dirty ? EcoWaterNode.Fluid.Clean : EcoWaterNode.Fluid.Dirty; pipeStart = null; }

    public void SetBuildMode(bool active)
    {
        active &= weapons != null && weapons.CanOperate && !EcoUIFlow.WorldBlocked && !EcoMarketUI.BlocksGameplay;
        if (active == IsBuilding) return;
        IsBuilding = active; EcoUIFlow.SetBuild(active); cableStart = null; pipeStart = null;
        if (active) { weapons.StopCharging(); weapons.holder.Unequip(); Select(Selection); }
        else
        {
            if (preview != null) { preview.SetActive(false); Destroy(preview); }
            if (weapons != null) weapons.SelectTool((int)weapons.Selected);
            Status = "";
        }
    }
    public void Select(int index)
    {
        if (index < 0 || index > PipeIndex) return;
        Selection = index; cableStart = null; pipeStart = null;
        if (preview != null) { preview.SetActive(false); Destroy(preview); }
        if (!IsBuilding || index >= CableIndex) return;
        preview = EcoBuildingCatalog.CreateInstance(index, Vector3.zero, Quaternion.identity);
        if (preview == null) { Status = "Yapı modeli bulunamadı."; return; } preview.name = "Build preview";
        foreach (var behaviour in preview.GetComponentsInChildren<MonoBehaviour>()) behaviour.enabled = false;
        foreach (var collider in preview.GetComponentsInChildren<Collider>()) collider.enabled = false;
        foreach (var child in preview.GetComponentsInChildren<Transform>()) child.gameObject.layer = 2;
        if (previewMaterial == null)
        {
            previewMaterial = new Material(Shader.Find("Universal Render Pipeline/Unlit"));
            previewMaterial.SetFloat("_Surface", 1); previewMaterial.SetFloat("_ZWrite", 0);
            previewMaterial.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            previewMaterial.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            previewMaterial.renderQueue = 3000;
        }
        foreach (var renderer in preview.GetComponentsInChildren<Renderer>())
            renderer.sharedMaterials = Enumerable.Repeat(previewMaterial, renderer.sharedMaterials.Length).ToArray();
    }
    private void Update()
    {
        if (weapons == null) return;
        if (EcoUIFlow.WorldBlocked || EcoMarketUI.BlocksGameplay) { if (IsBuilding) SetBuildMode(false); return; }
        if (!weapons.CanOperate) { SetBuildMode(false); return; }
        if (!Application.isFocused || PlayerController.Paused) return;
        var keys = Keyboard.current; var mouse = Mouse.current;
        if (IsBuilding && keys != null && keys.escapeKey.wasPressedThisFrame) { EcoUIFlow.ConsumeEscape(); SetBuildMode(false); return; }
        // GDD §3: in build mode right click cancels the pending placement and never sends a walk order.
        if (IsBuilding && mouse != null && mouse.rightButton.wasPressedThisFrame)
        {
            if (cableStart != null || pipeStart != null) { cableStart = null; pipeStart = null; }
            else SetBuildMode(false);
            return;
        }
        if (keys != null && EcoKeys.Pressed(EcoKeys.Action.Build)) SetBuildMode(!IsBuilding);
        if (!IsBuilding) return;
        if (keys != null)
        {
            if (keys.tabKey.wasPressedThisFrame) NextPage();
            int offset = Page * 5;
            if (keys.digit1Key.wasPressedThisFrame) Select(offset);
            if (keys.digit2Key.wasPressedThisFrame) Select(offset + 1);
            if (keys.digit3Key.wasPressedThisFrame) Select(offset + 2);
            if (keys.digit4Key.wasPressedThisFrame) Select(offset + 3);
            if (keys.digit5Key.wasPressedThisFrame) Select(offset + 4);
            if (EcoKeys.Pressed(EcoKeys.Action.Mode) && Selection == PipeIndex) TogglePipeFluid();
            if (EcoKeys.Pressed(EcoKeys.Action.Rotate)) yaw = Mathf.Repeat(yaw + 90f, 360f);
        }
        if (!Aim(out var hit)) { if (preview != null) preview.SetActive(false); Status = "Fareyle düz bir zemine veya bağlantı noktasına işaret et. [Sağ tık/Esc] iptal"; return; }
        if (keys != null && EcoKeys.Pressed(EcoKeys.Action.Upgrade)) hit.collider.GetComponentInParent<EcoStructure>()?.Upgrade(weapons);
        if (keys != null && EcoKeys.Pressed(EcoKeys.Action.Toggle))
        {
            var structure = hit.collider.GetComponentInParent<EcoStructure>();
            if (structure != null) structure.Repair(weapons); else weapons.ShowFeedback("Tamir için yapının üstüne gel.");
        }
        if (keys != null && EcoKeys.Pressed(EcoKeys.Action.Dismantle))
        {
            if (Selection == CableIndex) RemoveCable(hit.collider.GetComponentInParent<EcoPowerNode>());
            else if (Selection == PipeIndex) RemovePipe(pipeStart, hit.collider.GetComponentInParent<EcoWaterNode>(), PipeFluid);
            else
            {
                var structure = hit.collider.GetComponentInParent<EcoStructure>();
                if (structure == null || !structure.Dismantle(weapons)) weapons.ShowFeedback("Yalnızca kurduğun yapıları sökebilirsin.");
            }
        }
        if (Selection == PipeIndex)
        {
            var node = hit.collider.GetComponentInParent<EcoWaterNode>();
            Status = (pipeStart == null ? "Önce suyun çıkacağı tesisi seç." : "Şimdi suyun gideceği tesisi seç. X: boruyu sök") + "\n" + EcoKeys.Tag(EcoKeys.Action.Mode) + " Temiz/kirli hat • " + SelectedName;
            var piped = hit.collider.GetComponentInParent<EcoStructure>();
            if (piped != null && piped.integrity < 99.5f) Status = piped.RepairHint + (piped.integrity <= 0f ? " • BOZUK" : "") + "\n" + Status;
            if (node == null && OnWater(hit)) Status = LakeNeedsNoPipe;
            if (node == null && mouse != null && mouse.leftButton.wasPressedThisFrame)
                weapons.ShowFeedback(OnWater(hit) ? LakeNeedsNoPipe : piped != null ? "Bu yapıya su borusu bağlanmaz." : "Boru için pompa, arıtma, depo veya tarlaya tıkla.");
            if (node != null && mouse != null && mouse.leftButton.wasPressedThisFrame)
            {
                if (pipeStart == null)
                {
                    if (Broken(node)) return;
                    // A purifier only gives clean water: the line switches itself instead of refusing the click.
                    if (!node.CanSend(PipeFluid) && node.CanSend(Other(PipeFluid))) PipeFluid = Other(PipeFluid);
                    if (node.CanSend(PipeFluid)) { pipeStart = node; EcoBuildFx.Sparks(node.SocketPosition, EcoBuildFx.SparkColor, 8); }
                    else weapons.ShowFeedback(node.kind == EcoWaterNode.Kind.Farm ? "Tarla su vermez; boruyu depodan tarlaya çek." : "Bu tesis seçili su türünü dışarı vermez.");
                }
                else
                {
                    var fluid = PipeFluid;
                    if (pipeStart != node && !node.CanReceive(fluid) && node.CanReceive(Other(fluid)) && pipeStart.CanSend(Other(fluid))) fluid = Other(fluid);
                    if (TryConnectPipe(pipeStart, node, fluid)) { pipeStart = null; PipeFluid = fluid; }
                }
            }
            return;
        }
        if (Selection == CableIndex)
        {
            var node = hit.collider.GetComponentInParent<EcoPowerNode>();
            Status = cableStart == null ? "İlk elektrik bağlantı noktasını seç." : "İkinci noktayı seç • X: aradaki kabloyu sök";
            var wired = hit.collider.GetComponentInParent<EcoStructure>();
            if (wired != null && wired.integrity < 99.5f) Status = wired.RepairHint + (wired.integrity <= 0f ? " • BOZUK" : "") + "\n" + Status;
            if (node != null && mouse != null && mouse.leftButton.wasPressedThisFrame)
            {
                if (cableStart == null && Broken(node)) return;
                if (cableStart == null) { cableStart = node; EcoBuildFx.Sparks(node.SocketPosition, EcoBuildFx.SparkColor, 8); }
                else if (TryConnect(cableStart, node)) cableStart = null;
            }
            return;
        }
        var position = Snap(hit.point) + Vector3.up * 0.03f; var rotation = Quaternion.Euler(0, yaw, 0);
        bool valid = CanPlace(Selection, position, rotation, out string reason);
        Status = reason;
        var targetStructure = hit.collider.GetComponentInParent<EcoStructure>();
        bool removable = targetStructure != null && targetStructure.playerBuilt;
        if (removable)
        {
            // Feedback (GDD v5 §21, "Geri bildirim 13"): pointing at your own building shows it red with what taking it
            // down gives back, instead of a red ghost on top of it.
            bool full = targetStructure.RefundOf(out int backMetal, out int backPlastic);
            string back = (backMetal > 0 ? " +" + backMetal + " metal" : "") + (backPlastic > 0 ? " +" + backPlastic + " plastik" : "");
            Status = EcoKeys.Tag(EcoKeys.Action.Dismantle) + " Sök •" + (back.Length > 0 ? back : " iade yok") + (full ? " (tam iade)" : " (yarısı)")
                + "\n" + targetStructure.RepairHint
                + (targetStructure.UpgradeHint.Length > 0 ? "\n" + targetStructure.UpgradeHint : "");
            EcoRemoveHighlight.Show(targetStructure.gameObject);
        }
        else if (targetStructure != null) Status = targetStructure.RepairHint + "\n" + targetStructure.UpgradeHint;
        bool click = mouse != null && mouse.leftButton.wasPressedThisFrame;
        // Clicking a spot that does not work shakes the red ghost and flashes it instead of doing nothing.
        if (!valid && click && targetStructure == null)
        {
            shakeUntil = Time.unscaledTime + 0.35f;
            var wanted = EcoBuildingCatalog.Entries[Selection];
            EcoQuestHUD.Shortage(weapons.Metal < wanted.Metal, weapons.Plastic < wanted.Plastic);
        }
        if (preview != null && removable) { preview.SetActive(false); shown = false; }
        else if (preview != null)
        {
            // The ghost glides between grid cells instead of jumping, so it reads as one object under the cursor.
            if (!preview.activeSelf || !shown) shownPosition = position;
            shown = true;
            shownPosition = Vector3.Lerp(shownPosition, position, 1f - Mathf.Exp(-22f * Time.unscaledDeltaTime));
            float shake = Mathf.Max(0f, shakeUntil - Time.unscaledTime) / 0.35f;
            var wobble = rotation * Vector3.right * (Mathf.Sin(Time.unscaledTime * 60f) * 0.18f * shake);
            preview.SetActive(true); preview.transform.SetPositionAndRotation(shownPosition + wobble, rotation);
            var color = valid ? new Color(0.2f, 0.9f, 0.4f, 0.5f) : new Color(0.95f, 0.15f, 0.1f, 0.5f);
            if (shake > 0f) color = Color.Lerp(color, new Color(1f, 0.35f, 0.25f, 0.85f), shake);
            else if (valid) color.a = 0.42f + 0.1f * Mathf.Sin(Time.unscaledTime * 5f);
            previewMaterial.SetColor("_BaseColor", color);
        }
        if (valid && click) TryPlace(Selection, position, rotation);
    }
    private static string LakeNeedsNoPipe => "Göle boru bağlanmaz: kıyıdaki pompa suyu kendisi çeker, arıtma da " + EcoKeys.Tag(EcoKeys.Action.Interact)
        + " ile göle kendisi döker.\nBoru sırası: pompa → arıtma → depo.";
    private static EcoWaterNode.Fluid Other(EcoWaterNode.Fluid fluid) => fluid == EcoWaterNode.Fluid.Clean ? EcoWaterNode.Fluid.Dirty : EcoWaterNode.Fluid.Clean;
    private static bool OnWater(RaycastHit hit)
    {
        if (hit.collider.GetComponentInParent<WeaponWaterSource>() != null || hit.collider.GetComponentInParent<EcoPondBasin>() != null) return true;
        foreach (var pond in FindObjectsByType<WeaponWaterSource>(FindObjectsSortMode.None))
            if (pond.shoreRadius > 0f && Vector3.ProjectOnPlane(hit.point - pond.transform.position, Vector3.up).magnitude < pond.shoreRadius) return true;
        return false;
    }
    /// <summary>Says why a broken structure takes no pipe or cable; true when it is broken.</summary>
    private bool Broken(Component part)
    {
        var structure = part != null ? part.GetComponentInParent<EcoStructure>() : null;
        if (structure == null || structure.integrity > 0f || EcoBuildingCatalog.Find(structure.buildingId) < 0) return false;
        weapons.ShowFeedback(structure.BrokenReason);
        return true;
    }
    private bool Aim(out RaycastHit nearest)
    {
        nearest = default;
        if (EcoIsoCamera.PointerOverUI() || !EcoIsoCamera.TryCursorRay(out var ray)) return false;
        float distance = float.PositiveInfinity;
        foreach (var hit in Physics.RaycastAll(ray, 400f, ~(1 << 2), QueryTriggerInteraction.Ignore))
            if (!hit.transform.IsChildOf(transform) && hit.distance < distance) { nearest = hit; distance = hit.distance; }
        return distance < float.PositiveInfinity;
    }
    public bool CanPlace(int index, Vector3 position, Quaternion rotation, out string reason)
    {
        reason = "Geçersiz yapı.";
        if (weapons == null || !weapons.CanOperate || index < 0 || index >= EcoBuildingCatalog.Entries.Length) return false;
        var entry = EcoBuildingCatalog.Entries[index];
        if (!EcoDiscoveries.CanBuild(entry.Id)) { reason = EcoDiscoveries.UnlockReason(entry.Id); return false; }
        if (entry.Id == "hydro" && EcoHydroSite.At(position) == null) { reason = "Hidroelektrik için doğal debi ve balık geçitli uygun kıyı alanı gerekli."; return false; }
        if (EcoStructure.Active.Count(s => s != null && s.buildingId == entry.Id) >= EcoBuildingCatalog.Limit(index, weapons.Progression.Level))
        { reason = "Bu seviyedeki yapı sınırına ulaştın."; return false; }
        if (Vector3.Distance(transform.position, position) > Reach) { reason = "Yapı çok uzakta."; return false; }
        if (weapons.Metal < entry.Metal || weapons.Plastic < entry.Plastic) { reason = "Malzeme gerekli: " + entry.Metal + " metal / " + entry.Plastic + " plastik"; return false; }
        if (entry.Id == "intake")
        {
            bool nearSource = FindObjectsByType<WeaponWaterSource>(FindObjectsSortMode.None).Any(s =>
                Vector3.Distance(position, s.GetComponentInChildren<Collider>() is Collider c ? c.bounds.ClosestPoint(position) : s.transform.position) <= 3f);
            if (!nearSource) { reason = "Pompa bir su kaynağının en fazla üç metre yakınına kurulmalı."; return false; }
        }
        rotation = Quaternion.Euler(0, rotation.eulerAngles.y, 0);
        for (int i = 0; i < 5; i++)
        {
            Vector3 corner = i == 0 ? Vector3.zero : rotation * new Vector3((i % 2 == 0 ? -1 : 1) * entry.Footprint.x * 0.45f, 0, (i <= 2 ? -1 : 1) * entry.Footprint.y * 0.45f);
            if (!Physics.Raycast(position + corner + Vector3.up * 0.4f, Vector3.down, out var floor, 0.7f, ~(1 << 2), QueryTriggerInteraction.Ignore)
                || floor.normal.y < 0.9f || Mathf.Abs(floor.point.y - (position.y - 0.03f)) > 0.12f
                || floor.collider.GetComponentInParent<EcoStructure>() != null
                || (!EcoGround.IsSoil(floor.collider) && floor.collider.GetComponent<PlantingSurface>() == null))
            {
                string surface = floor.collider != null ? EcoGround.SurfaceName(floor.collider) : "";
                reason = surface.Length > 0 ? surface : "Yapının tamamı düz, sağlam zeminde olmalı."; return false;
            }
        }
        var prefab = Resources.Load<GameObject>("EcoInfrastructure/" + entry.Prefab);
        if (prefab == null && entry.Id != "hydro") { reason = "Yapı modeli bulunamadı."; return false; }
        float height = prefab != null && prefab.TryGetComponent<BoxCollider>(out var box) ? box.size.y : 2f;
        foreach (var area in FindObjectsByType<EcoNoBuildZone>(FindObjectsSortMode.None))
            if (area.Contains(position, entry.Footprint * 0.5f)) { reason = "Yol, geçiş veya korunan habitat üzerine yapı kurulamaz."; return false; }
        foreach (var obstacle in Physics.OverlapBox(position + Vector3.up * (height * 0.5f + 0.03f), new Vector3(entry.Footprint.x * 0.48f, height * 0.5f, entry.Footprint.y * 0.48f), rotation, ~(1 << 2), QueryTriggerInteraction.Ignore))
            if (obstacle.GetComponentInParent<EcoStructure>() != null || (!EcoGround.IsSoil(obstacle) && obstacle.GetComponent<PlantingSurface>() == null))
            { reason = "Başka bir nesneyle veya oyuncuyla çakışıyor."; return false; }
        reason = "Sol tık: kur • R: döndür • T: tamir • X: sök";
        string warning = EcoRegion.PlacementWarning(entry.Id, position);
        if (warning.Length > 0) { reason += "\n" + warning; EcoDiscoveries.NotifyPlacementWarning(warning); }
        return true;
    }
    public bool TryPlace(int index, Vector3 position, Quaternion rotation)
    {
        if (!IsBuilding || !CanPlace(index, position, rotation, out string reason)) { weapons?.ShowFeedback("Buraya yapı kurulamıyor."); return false; }
        var entry = EcoBuildingCatalog.Entries[index];
        if (!weapons.TrySpendMaterials(entry.Metal, entry.Plastic)) return false;
        var go = EcoBuildingCatalog.CreateInstance(index, position, Quaternion.Euler(0, rotation.eulerAngles.y, 0));
        if (go == null) { weapons.ReturnMaterials(entry.Metal, entry.Plastic); return false; }
        var structure = go.GetComponent<EcoStructure>(); structure.playerBuilt = true; structure.builtAt = Time.time;
        if (go.TryGetComponent<EcoWaterNode>(out var water) && water.kind == EcoWaterNode.Kind.Intake) water.FindSource();
        EcoBuildFx.Placed(go, entry.Footprint, entry.Metal, entry.Plastic);
        weapons.ShowFeedback(entry.Name + " kuruldu." + (water != null ? " Su borusuyla bağla." : " Elektrik kablosuyla bağla.")
            + "\nYanlış yer mi? Üstüne gelip " + EcoKeys.Tag(EcoKeys.Action.Dismantle) + " • " + (int)EcoStructure.FullRefundSeconds + " sn içinde tam iade.");
        EcoDiscoveries.NotifySafePlacement(entry.Id, position); // a field milestone message, if any, comes last and stays visible
        return true;
    }
    private static Vector3 Snap(Vector3 position)
    {
        position.x = Mathf.Round(position.x / 2f) * 2f; position.z = Mathf.Round(position.z / 2f) * 2f;
        if (Physics.Raycast(position + Vector3.up * 2, Vector3.down, out var ground, 4, ~(1 << 2), QueryTriggerInteraction.Ignore)) position.y = ground.point.y;
        return position;
    }
    public bool TryConnect(EcoPowerNode a, EcoPowerNode b)
    {
        if (!IsBuilding || !weapons.CanOperate || a == null || b == null || a == b) return false;
        if (Broken(a) || Broken(b)) return false;
        if (!a.Operational || !b.Operational) { weapons.ShowFeedback("Bu nokta devre dışı."); return false; }
        if (EcoPowerCable.Active.Any(c => c != null && ((c.a == a && c.b == b) || (c.b == a && c.a == b)))) { weapons.ShowFeedback("Bu iki nokta zaten bağlı."); return false; }
        float length = Vector3.Distance(a.SocketPosition, b.SocketPosition);
        if (length > 15f || Vector3.Distance(transform.position, b.transform.position) > Reach) { weapons.ShowFeedback("Bağlantı mesafesi fazla."); return false; }
        int cost = Mathf.CeilToInt(length);
        if (!weapons.TrySpendMaterials(cost, cost)) { weapons.ShowFeedback("Kablo için " + cost + " metal ve plastik gerekiyor."); return false; }
        var go = new GameObject("Player power cable"); var link = go.AddComponent<EcoPowerCable>(); link.a = a; link.b = b; link.playerBuilt = true; link.materialCost = cost;
        var renderer = go.GetComponent<LineRenderer>(); renderer.sharedMaterial = Resources.Load<Material>("EcoInfrastructure/Cable"); renderer.startWidth = renderer.endWidth = 0.035f;
        EcoBuildFx.Laid(renderer, new Color32(255, 230, 90, 255), cost, cost, a.SocketPosition, b.SocketPosition);
        weapons.ShowFeedback("Elektrik hattı bağlandı."); return true;
    }
    private void RemoveCable(EcoPowerNode end)
    {
        var link = EcoPowerCable.Active.FirstOrDefault(c => c != null && c.playerBuilt && ((c.a == cableStart && c.b == end) || (c.b == cableStart && c.a == end)));
        if (link == null) { weapons.ShowFeedback("Önce kablonun ilk ucunu seç, sonra diğer uca bakıp X kullan."); return; }
        link.playerBuilt = false; link.connected = false; weapons.ReturnMaterials(link.materialCost / 2, link.materialCost / 2); Destroy(link.gameObject); cableStart = null;
    }
    public bool TryConnectPipe(EcoWaterNode from, EcoWaterNode to, EcoWaterNode.Fluid fluid)
    {
        if (IsBuilding && weapons.CanOperate && (Broken(from) || Broken(to))) return false;
        if (!IsBuilding || !weapons.CanOperate || from == null || to == null || from == to || !from.CanSend(fluid) || !to.CanReceive(fluid))
        {
            weapons?.ShowFeedback(to != null && to.kind == EcoWaterNode.Kind.Intake ? "Pompaya su girmez: boruya pompadan başla, arıtmaya bitir." : "Bu yönde veya bu su türüyle boru bağlanamaz.");
            return false;
        }
        if (EcoWaterPipe.Active.Any(p => p != null && p.from == from && p.to == to && p.fluid == fluid))
        { weapons.ShowFeedback("Bu su hattı zaten bağlı."); return false; }
        float length = Vector3.Distance(from.SocketPosition, to.SocketPosition);
        if (length > 15) { weapons.ShowFeedback("Boru en çok 15 m olur, bu iki tesis " + length.ToString("0") + " m aralıklı. Tesisi yakına kur."); return false; }
        if (Vector3.Distance(transform.position, to.transform.position) > Reach) { weapons.ShowFeedback("Gideceği tesise biraz yaklaş."); return false; }
        int cost = Mathf.CeilToInt(length) * 2;
        if (!weapons.TrySpendMaterials(0, cost)) { weapons.ShowFeedback("Boru için " + cost + " plastik gerekiyor."); return false; }
        var go = new GameObject("Player water pipe"); var pipe = go.AddComponent<EcoWaterPipe>();
        pipe.from = from; pipe.to = to; pipe.fluid = fluid; pipe.playerBuilt = true; pipe.materialCost = cost;
        var line = go.GetComponent<LineRenderer>(); line.sharedMaterial = Resources.Load<Material>("EcoInfrastructure/WaterPipe");
        line.startWidth = line.endWidth = 0.09f; line.numCapVertices = 3; line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        EcoBuildFx.Laid(line, fluid == EcoWaterNode.Fluid.Clean ? new Color32(110, 210, 255, 255) : new Color32(200, 140, 70, 255), 0, cost, from.SocketPosition, to.SocketPosition);
        weapons.ShowFeedback("Su hattı bağlandı. Akış: " + from.DisplayName + " → " + to.DisplayName); return true;
    }
    public bool RemovePipe(EcoWaterNode from, EcoWaterNode to, EcoWaterNode.Fluid fluid)
    {
        if (!IsBuilding || !weapons.CanOperate) return false;
        var pipe = EcoWaterPipe.Active.FirstOrDefault(p => p != null && p.playerBuilt && p.from == from && p.to == to && p.fluid == fluid);
        if (pipe == null) { weapons.ShowFeedback("Önce çıkış ucunu seç, sonra giriş ucuna bakıp X kullan."); return false; }
        pipe.playerBuilt = false; pipe.connected = false; weapons.ReturnMaterials(0, pipe.materialCost / 2); Destroy(pipe.gameObject); pipeStart = null; return true;
    }
    private void OnDisable() => SetBuildMode(false);
    private void OnDestroy() { if (preview != null) Destroy(preview); if (previewMaterial != null) Destroy(previewMaterial); }
}
