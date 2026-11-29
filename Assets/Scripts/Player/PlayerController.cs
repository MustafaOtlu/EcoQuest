using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;

// GDD §3 isometric controls: WASD moves relative to the camera, right click walks along a NavMesh route,
// the mouse aims the selected tool, Esc pauses. The old first-person camera object is kept only as the
// weapon mount, so the existing tool models and effects keep working.
[RequireComponent(typeof(CharacterController), typeof(PlayerInput))]
public class PlayerController : MonoBehaviour
{
    [Header("Movement")]
    public float walkSpeed = 4.5f;
    public float runSpeed = 7f;
    public float gravity = -9.81f;
    public float turnSpeed = 720f;
    [Tooltip("Whole-character scale (model, capsule and tool together) so the hero reads clearly from the isometric camera.")]
    [Range(1f, 2f)] public float characterScale = 1.4f;
    [Header("Legacy camera objects (weapon mount)")]
    public GameObject thirdPersonCamera;
    public GameObject firstPersonCamera;
    public Animator characterAnimator;

    public static bool Paused => EcoUIFlow.Paused;
    public bool HasWalkOrder => hasPath || direct;

    private static readonly int SpeedParameter = Animator.StringToHash("Speed");
    // Ground speed of the in-place clips at scale 1, measured from the planted foot (Walking Male, Running Male).
    private const float WalkClipSpeed = 0.58f, RunClipSpeed = 2.15f;
    private const float EverydaySpeed = 3.5f, SprintSpeed = 5f;
    private CharacterController controller;
    private Vector3 lastGrounded;
    private bool hasGrounded;
    private PlayerVitals vitals;
    private PlayerWeaponSystem weapons;
    private EcoBuildController builder;
    private InputAction moveAction, sprintAction;
    private float verticalSpeed;
    private EcoIsoCamera isoCamera;
    // Feedback (GDD v5 §21, "Geri bildirim 10"): running kicks up dust at each stride, a sprint start and a hard stop
    // throw a puff, and landing after a drop rings the ground. Cosmetic only.
    private float stepLeft, strideLeft, airTime, lastPlanarSpeed;
    private bool runningFx, leftFoot;
    private static readonly Color FootDust = new Color32(176, 152, 112, 210); // warm earth, reads on grass and paths

    private NavMeshPath path;
    private bool hasPath, direct;
    private int corner;
    private Vector3 directTarget;
    private GameObject marker;
    private float markerUntil;
    private const float CursorIdleSeconds = 1.5f;
    private float cursorIdleUntil;

    private void Awake()
    {
        path = new NavMeshPath();
        transform.localScale = Vector3.one * characterScale;
        // Paces chosen to suit the clips (the scene's stored values are older): the run clip carries the everyday
        // pace at a little over its natural rate, Shift plays it faster still. At 5.3 and 8.3 m/s the feet slid badly.
        walkSpeed = EverydaySpeed; runSpeed = SprintSpeed;
        BuildIsometricCamera();
    }

    private void Start()
    {
        controller = GetComponent<CharacterController>();
        vitals = GetComponent<PlayerVitals>();
        var input = GetComponent<PlayerInput>();
        input.notificationBehavior = PlayerNotifications.InvokeCSharpEvents;
        input.SwitchCurrentActionMap("Player");
        moveAction = input.actions.FindAction("Player/Move", true);
        sprintAction = input.actions.FindAction("Player/Sprint", true);
        EcoKeys.AttachInput(moveAction, sprintAction);
        if (characterAnimator == null) characterAnimator = GetComponentInChildren<Animator>();
        if (characterAnimator != null) characterAnimator.applyRootMotion = false;
        weapons = GetComponentInChildren<PlayerWeaponSystem>(true);
        builder = GetComponent<EcoBuildController>();
        if (thirdPersonCamera != null) thirdPersonCamera.SetActive(false);
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    private void BuildIsometricCamera()
    {
        Camera legacy = firstPersonCamera != null ? firstPersonCamera.GetComponent<Camera>() : null;
        // Any other on-screen camera tagged MainCamera is a leftover (e.g. the scene's first-person "MainCam"):
        // it would render the whole frame a second time and make Camera.main ambiguous.
        foreach (var other in FindObjectsByType<Camera>(FindObjectsSortMode.None))
        {
            if (other == legacy || other.targetTexture != null || !other.CompareTag("MainCamera")) continue;
            if (legacy == null) legacy = other;
            else { other.enabled = false; other.gameObject.tag = "Untagged"; }
        }
        var go = new GameObject("EcoIso Camera", typeof(Camera), typeof(EcoIsoCamera));
        go.tag = "MainCamera";
        // EcoSound owns the only listener and keeps it on the player.
        var cam = go.GetComponent<Camera>();
        if (legacy != null) cam.CopyFrom(legacy);
        cam.orthographic = true; cam.orthographicSize = EcoIsoCamera.DefaultZoom; cam.nearClipPlane = 0.3f; cam.farClipPlane = 450f;
        cam.enabled = true;
        var data = cam.GetUniversalAdditionalCameraData();
        if (legacy != null)
        {
            var old = legacy.GetUniversalAdditionalCameraData();
            data.renderPostProcessing = old.renderPostProcessing;
            data.antialiasing = old.antialiasing;
            data.renderShadows = old.renderShadows;
            legacy.enabled = false;
            var listener = legacy.GetComponent<AudioListener>();
            if (listener != null) listener.enabled = false;
            legacy.gameObject.tag = "Untagged";
        }
        isoCamera = go.GetComponent<EcoIsoCamera>();
        isoCamera.target = transform;
        // The mount keeps the weapon holder in front of the chest instead of in front of a first-person eye.
        if (firstPersonCamera != null) firstPersonCamera.transform.localPosition = new Vector3(0.28f, 1.15f, 0.4f);
    }

    private void Update()
    {
        var keyboard = Keyboard.current;
        var mouse = Mouse.current;
        if (builder == null) builder = GetComponent<EcoBuildController>();
        bool buildBusy = builder != null && builder.IsBuilding;
        if (keyboard != null && keyboard.escapeKey.wasPressedThisFrame && !EcoUIFlow.EscapeConsumed && !EcoMarketUI.IsOpen && !EcoUIFlow.IsOpen && !buildBusy)
            SetPaused(!Paused);

        bool hasControl = !EcoUIFlow.InputBlocked && !EcoMarketUI.BlocksGameplay && !buildBusy && Application.isFocused
            && (vitals == null || !vitals.IsRecovering);

        // Build mode keeps WASD: the player walks the ghost to where it should go (only clicks belong to building).
        bool canWalk = !EcoUIFlow.InputBlocked && !EcoMarketUI.BlocksGameplay && Application.isFocused
            && (vitals == null || !vitals.IsRecovering);
        UpdateCursorVisibility(hasControl, mouse);
        Vector2 stick = canWalk && moveAction != null ? Vector2.ClampMagnitude(moveAction.ReadValue<Vector2>(), 1f) : Vector2.zero;
        Vector3 desired = Vector3.zero;
        if (isoCamera != null && stick.sqrMagnitude > 0.01f)
        {
            desired = isoCamera.FlatForward * stick.y + isoCamera.FlatRight * stick.x;
            CancelWalkOrder(); // WASD overrides any walk order (GDD §3)
        }
        else if (hasControl)
        {
            if (mouse != null && mouse.rightButton.wasPressedThisFrame && !buildBusy && !EcoIsoCamera.PointerOverUI())
                OrderWalk();
            desired = FollowWalkOrder();
        }

        float speed = sprintAction != null && sprintAction.IsPressed() ? runSpeed : walkSpeed;
        if (vitals != null) speed *= vitals.MovementMultiplier;
        Vector3 movement = KeepOutOfWater(desired * speed);

        // A selected combat target keeps the body facing it after the mouse button is released.
        // Movement remains camera-relative, so WASD can still dodge while using the tool.
        Vector3 aimPoint = default;
        // A lit flashlight follows the cursor while standing, so the beam goes where the player looks.
        bool lampAim = weapons != null && weapons.FlashlightOn && desired.sqrMagnitude < 0.01f;
        bool worldAim = hasControl && !buildBusy && mouse != null && !EcoIsoCamera.PointerOverUI();
        bool autoAim = worldAim && !mouse.rightButton.wasPressedThisFrame && weapons != null
            && weapons.TryGetAutoCombatAim(out aimPoint);
        bool aiming = autoAim || (worldAim && (EcoKeys.FireHeld(mouse) || lampAim)
            && EcoIsoCamera.TryCursorPoint(transform, out aimPoint));
        Vector3 face = aiming ? Vector3.ProjectOnPlane(aimPoint - transform.position, Vector3.up) : desired;
        // The body turns to the cursor as seen on screen, not to a wall or roof point behind it (see TryCursorHeading).
        if (aiming && !autoAim && EcoIsoCamera.TryCursorHeading(transform, out var heading)) face = heading;
        if (face.sqrMagnitude > 0.01f)
            transform.rotation = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(face.normalized), turnSpeed * Time.deltaTime);

        if (controller.isGrounded && verticalSpeed < 0f) verticalSpeed = -2f;
        verticalSpeed += gravity * Time.deltaTime;
        controller.Move((movement + Vector3.up * verticalSpeed) * Time.deltaTime);
        // Safety net: never fall out of the world through a seam; return to the last grounded spot.
        if (controller.isGrounded) { lastGrounded = transform.position; hasGrounded = true; }
        else if (hasGrounded && transform.position.y < lastGrounded.y - 40f) Teleport(lastGrounded + Vector3.up * 0.5f);

        UpdateFootFx();
        UpdateWeaponMount();
        UpdateMarker();

        if (characterAnimator != null)
        {
            Vector3 planar = controller.velocity; planar.y = 0f;
            float actual = planar.magnitude;
            // Match the feet to the ground: idle → walk clip up to its own pace, then the run clip, and past the run
            // clip's pace the clip itself plays faster instead of the feet sliding.
            float walkClip = WalkClipSpeed * characterScale, runClip = RunClipSpeed * characterScale;
            float blend = actual <= walkClip
                ? Mathf.InverseLerp(0f, walkClip, actual) * 0.5f
                : 0.5f + Mathf.InverseLerp(walkClip, runClip, actual) * 0.5f;
            characterAnimator.SetFloat(SpeedParameter, blend, 0.1f, Time.deltaTime);
            characterAnimator.speed = Mathf.Max(1f, actual / runClip);
        }
    }

    private void UpdateFootFx()
    {
        Vector3 planar = controller.velocity; planar.y = 0f;
        float speed = planar.magnitude, dt = Time.deltaTime;
        if (dt <= 0f) return;
        Vector3 feet = transform.position + Vector3.up * 0.05f;
        if (!controller.isGrounded) { airTime += dt; lastPlanarSpeed = speed; return; }
        if (airTime > 0.35f) EcoSound.Play("foot.land", feet);
        if (airTime > 0.35f) // landed after a drop: a ring of dust
            for (int i = 0; i < 14; i++)
            {
                float a = i * Mathf.PI * 2f / 14f;
                Dust(feet, new Vector3(Mathf.Cos(a), 0.15f, Mathf.Sin(a)) * 1.8f, 0.7f, 0.4f, FootDust);
            }
        airTime = 0f;
        bool running = speed > walkSpeed * 1.15f;
        Vector3 back = speed > 0.1f ? -planar / speed : -transform.forward;
        if (running && !runningFx)
        {
            // Sprint start: a kick of dust behind the heels.
            for (int i = 0; i < 7; i++)
                Dust(feet + Random.insideUnitSphere * 0.1f, (back * Random.Range(1f, 1.8f) + Random.insideUnitSphere * 0.4f) + Vector3.up * 0.5f,
                    Random.Range(0.6f, 0.9f), Random.Range(0.4f, 0.6f), FootDust);
            strideLeft = 0.2f;
        }
        else if (!running && runningFx && speed < walkSpeed * 0.5f && lastPlanarSpeed > walkSpeed)
        {
            // Hard stop out of a sprint: a skid puff in front of the feet.
            Vector3 ahead = -back;
            for (int i = 0; i < 6; i++)
                Dust(feet + ahead * 0.3f, (ahead * Random.Range(0.6f, 1.2f) + Random.insideUnitSphere * 0.4f) + Vector3.up * 0.4f,
                    Random.Range(0.55f, 0.85f), Random.Range(0.35f, 0.5f), FootDust);
        }
        if (running || speed < walkSpeed * 0.5f) runningFx = running;
        lastPlanarSpeed = speed;
        // Steps sound at any pace; the dust below is for running only.
        if (speed > 0.6f && (stepLeft -= speed * dt) <= 0f) { stepLeft = running ? 1.5f : 1.05f; EcoSound.Play(EcoSoundscape.Step(feet), feet, running ? 1f : 0.7f); }
        if (!running) return;
        // One small puff per stride, alternating feet.
        strideLeft -= speed * dt;
        if (strideLeft > 0f) return;
        strideLeft = 1.1f;
        leftFoot = !leftFoot;
        Vector3 foot = feet + transform.right * (leftFoot ? -0.12f : 0.12f);
        for (int i = 0; i < 4; i++)
            Dust(foot + Random.insideUnitSphere * 0.06f, back * Random.Range(0.3f, 0.7f) + Vector3.up * Random.Range(0.2f, 0.5f) + Random.insideUnitSphere * 0.15f,
                Random.Range(0.55f, 0.85f), Random.Range(0.3f, 0.45f), FootDust);
    }

    // Dust has its own soft particles: the shared effect sparks shrink fast and read as dots from the iso camera.
    private static ParticleSystem dust;
    private static void Dust(Vector3 position, Vector3 velocity, float life, float size, Color color)
    {
        if (dust == null)
        {
            dust = WeaponVisualEffects.CreateParticles("Foot dust", null, 240);
            var grow = dust.sizeOverLifetime;
            grow.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(new Keyframe(0f, 0.6f), new Keyframe(0.3f, 1f), new Keyframe(1f, 1.5f)));
            var fade = dust.colorOverLifetime;
            var gradient = new Gradient();
            gradient.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0.85f, 0f), new GradientAlphaKey(0.6f, 0.4f), new GradientAlphaKey(0f, 1f) });
            fade.color = gradient;
            var drag = dust.limitVelocityOverLifetime; drag.enabled = true; drag.limit = 0.2f; drag.dampen = 0.12f;
            dust.GetComponent<ParticleSystemRenderer>().maxParticleSize = 0.3f;
        }
        dust.Emit(new ParticleSystem.EmitParams { position = position, velocity = velocity, startLifetime = life, startSize = size * 2f, startColor = color }, 1); // the iso camera is far: puffs need body
    }

    // ------------------------------------------------------------------ walk orders

    private void OrderWalk()
    {
        if (!EcoIsoCamera.TryCursorHit(transform, out var hit))
        { Notify("Oraya yürünemez."); return; }
        // Clicking an object (enemy, building, tree) walks next to it instead of rejecting its steep side.
        Vector3 target = hit.point; float snap = 2.5f;
        if (!EcoGround.IsGround(hit.collider)) { var b = hit.collider.bounds; target = new Vector3(b.center.x, b.min.y, b.center.z); snap = 4f; }
        else if (hit.normal.y < 0.5f) { Notify("Oraya ulaşılamıyor."); return; }
        var navigation = EcoNavigation.Current;
        if (navigation != null && navigation.Ready)
        {
            if (!NavMesh.SamplePosition(target, out var goal, snap, NavMesh.AllAreas)
                || !NavMesh.SamplePosition(transform.position, out var start, 3f, NavMesh.AllAreas)
                || !NavMesh.CalculatePath(start.position, goal.position, NavMesh.AllAreas, path)
                || path.status != NavMeshPathStatus.PathComplete || path.corners.Length < 1)
            { Notify("Oraya ulaşılamıyor."); return; }
            hasPath = true; direct = false; corner = path.corners.Length > 1 ? 1 : 0;
            ShowMarker(goal.position);
        }
        else
        {
            CancelWalkOrder(); Notify("Yürüme rotası hazırlanıyor. Şimdilik WASD ile hareket et.");
        }
    }

    private Vector3 FollowWalkOrder()
    {
        if (hasPath)
        {
            var corners = path.corners;
            while (corner < corners.Length)
            {
                Vector3 to = corners[corner] - transform.position; to.y = 0f;
                if (to.magnitude > 0.45f) return to.normalized;
                corner++;
            }
            hasPath = false;
        }
        else if (direct)
        {
            Vector3 to = directTarget - transform.position; to.y = 0f;
            if (to.magnitude > 0.5f) return to.normalized;
            direct = false;
        }
        return Vector3.zero;
    }

    // Lakes and ponds have a solid surface collider (aiming, filling and fishing need it); the player stops at the shore
    // and slides along it instead of walking onto the water.
    private WeaponWaterSource[] waters;
    private float nextWaterScan;
    private Vector3 KeepOutOfWater(Vector3 movement)
    {
        if (movement.sqrMagnitude < 0.0001f) return movement;
        if (waters == null || Time.unscaledTime >= nextWaterScan) { waters = FindObjectsByType<WeaponWaterSource>(FindObjectsSortMode.None); nextWaterScan = Time.unscaledTime + 5f; }
        Vector3 next = transform.position + movement * Time.deltaTime * 4f;
        foreach (var water in waters)
        {
            if (water == null || water.shoreRadius < 2f) continue; // barrels and small taps are not bodies of water
            var b = new Bounds(water.transform.position, Vector3.zero); float radius = water.shoreRadius - 0.4f;
            Vector3 toNext = next - b.center; toNext.y = 0f;
            if (toNext.magnitude >= radius) continue;
            Vector3 outward = toNext.sqrMagnitude > 0.001f ? toNext.normalized : -movement.normalized;
            float inward = Vector3.Dot(movement, -outward);
            if (inward > 0f) movement += outward * inward; // drop the part heading into the water, keep sliding along the shore
        }
        return movement;
    }
    public void CancelWalkOrder() { hasPath = false; direct = false; }
    public void Teleport(Vector3 position)
    {
        CancelWalkOrder(); verticalSpeed = 0f;
        if (controller == null) controller = GetComponent<CharacterController>();
        controller.enabled = false; transform.position = position + Vector3.up * 0.1f; controller.enabled = true;
    }

    private void ShowMarker(Vector3 point)
    {
        if (marker == null)
        {
            marker = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            marker.name = "Walk Marker";
            Destroy(marker.GetComponent<Collider>());
            marker.transform.localScale = new Vector3(0.7f, 0.015f, 0.7f);
            var renderer = marker.GetComponent<Renderer>();
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            var block = new MaterialPropertyBlock();
            block.SetColor("_BaseColor", new Color(0.35f, 0.95f, 0.55f));
            renderer.SetPropertyBlock(block);
        }
        marker.transform.position = point + Vector3.up * 0.05f;
        marker.SetActive(true);
        markerUntil = Time.time + 1.2f;
    }

    // The OS pointer stays off the play field unless the mouse is in use; panels and pause always show it.
    private void UpdateCursorVisibility(bool hasControl, Mouse mouse)
    {
        bool mouseActive = mouse != null && (mouse.delta.ReadValue().sqrMagnitude > 0.5f || mouse.scroll.ReadValue().sqrMagnitude > 0f
            || mouse.leftButton.isPressed || mouse.rightButton.isPressed);
        if (mouseActive || !hasControl) cursorIdleUntil = Time.unscaledTime + CursorIdleSeconds;
        bool show = !hasControl || Time.unscaledTime < cursorIdleUntil;
        if (Cursor.visible != show) Cursor.visible = show;
    }

    private void UpdateMarker()
    {
        if (marker != null && marker.activeSelf && (Time.time > markerUntil || !HasWalkOrder)) marker.SetActive(false);
    }

    private void UpdateWeaponMount()
    {
        if (firstPersonCamera == null) return;
        if (weapons != null && weapons.holder != null && weapons.holder.IsHandMounted) return;
        Vector3 direction = transform.forward;
        if (!Paused && EcoIsoCamera.TryCursorPoint(transform, out var point))
        {
            Vector3 d = point - firstPersonCamera.transform.position;
            if (d.sqrMagnitude > 0.04f) direction = d.normalized;
        }
        firstPersonCamera.transform.rotation = Quaternion.LookRotation(direction, Vector3.up);
    }

    private void Notify(string message)
    {
        if (weapons == null) weapons = GetComponentInChildren<PlayerWeaponSystem>(true);
        if (weapons != null) weapons.ShowFeedback(message);
    }

    // ------------------------------------------------------------------ pause

    public static void SetPaused(bool paused)
    {
        EcoUIFlow.SetPaused(paused);
    }

    private void OnGUI()
    {
        if (!Paused || FindFirstObjectByType<EcoGameMenu>() != null) return;
        float width = 360f, height = 110f;
        var rect = new Rect((Screen.width - width) * 0.5f, (Screen.height - height) * 0.5f, width, height);
        GUI.Box(rect, "DURAKLATILDI");
        GUI.Label(new Rect(rect.x + 20f, rect.y + 36f, width - 40f, 24f), "Dünya durdu. Devam etmek için Esc.");
        if (EcoTheme.Press(new Rect(rect.x + 20f, rect.y + 66f, width - 40f, 30f), "Devam et")) SetPaused(false);
    }

    private void OnDisable()
    {
        if (Paused) SetPaused(false);
        if (marker != null) Destroy(marker);
        Cursor.visible = true;
    }
}
