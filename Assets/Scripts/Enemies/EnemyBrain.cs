using UnityEngine;

[RequireComponent(typeof(CharacterController))]
public sealed class EnemyBrain : MonoBehaviour
{
    public enum Species { Tin, Flame, Acid, Slime, Smoke }
    public enum Behaviour { Idle, Patrol, Chase, Attack, Return, Dead, Stunned }
    public Species species;
    public Animator animator;
    public GameObject projectilePrefab;
    public float maximumHealth = 70f, moveSpeed = 1.5f, chaseSpeed = 2.6f;
    public float detectionRange = 12f, attackRange = 6f, preferredRange = 4f, leashRange = 20f;
    public float damage = 10f, cooldown = 2f, windup = 0.5f, attackDuration = 1f, projectileSpeed = 7f;
    public float patrolRadius = 2f;
    public Behaviour State { get; private set; }
    internal float AttackAge => State == Behaviour.Attack ? Time.time - attackStarted : 0f;
    public float Health { get; private set; }
    public bool IsStunned => State != Behaviour.Dead && species == Species.Tin && Time.time < stunnedUntil;
    public float StunRemaining => IsStunned ? stunnedUntil - Time.time : 0;
    public bool FilterInstalled { get; private set; }
    private float stunnedUntil;
    private bool animationPausedByStun;
    private CharacterController motor;
    private EcoEnemyAppearance appearance;
    private EcoEnemyPath route;
    private Vector3 lastKnownPosition;
    private PlayerVitals player;
    public MonoBehaviour EcologyTarget => ecologyTarget != null && ecologyTarget.IsAlive ? ecologyTarget.Component : null;
    private EnemyEcoTarget ecologyTarget, attackEcologyTarget;
    private PlayerVitals attackPlayer;
    private bool chasingPlayer;
    private float nextEcologyDecision, provokedUntil = -1;
    private Vector3 home, patrolGoal;
    private float gravitySpeed, nextDecision, nextAttack, attackStarted, lastSeen;
    private bool delivered;
    private Vector3 knockbackVelocity;
    private static readonly int Speed = Animator.StringToHash("Speed");
    private static readonly int Attack = Animator.StringToHash("Attack");
    private bool Ranged => projectilePrefab != null;
    private Vector3 Eye => transform.position + Vector3.up * motor.height * 0.65f;

    private void Awake()
    {
        motor = GetComponent<CharacterController>();
        // Preserve small per-frame steps even when the runtime runs without a frame cap.
        motor.minMoveDistance = 0f;
        player = FindFirstObjectByType<PlayerVitals>();
        EcoNavigation.Ignore(gameObject); route = gameObject.AddComponent<EcoEnemyPath>();
        home = transform.position; Health = maximumHealth;
        gameObject.AddComponent<EnemyHealthBar>();
        if (animator == null) animator = GetComponentInChildren<Animator>();
        if (animator != null) animator.applyRootMotion = false;
        appearance = EcoEnemyAppearance.Install(this, motor);
        if (appearance != null && animator != null)
        {
            animator.enabled = false;
            animator = null;
        }
        State = Behaviour.Idle; nextDecision = Time.time + Random.Range(1f, 3f);
    }
    private void Start() { player = FindFirstObjectByType<PlayerVitals>(); }

    // ------------------------------------------------------------------ shot hitbox
    // GDD v5 §21 "Geri bildirim 18": the CharacterController is a thin walking capsule (the Tin's is 0.25 m wide inside a
    // 1.3 m body), so iron balls flew straight through the visible model. Shots test this wider capsule instead,
    // measured once from the rendered body.
    public static readonly System.Collections.Generic.List<EnemyBrain> Active = new System.Collections.Generic.List<EnemyBrain>();
    private float hitRadius = -1f, hitHeight;
    private void OnEnable() { if (!Active.Contains(this)) Active.Add(this); }
    private void OnDisable() { Active.Remove(this); }
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetActive() => Active.Clear();

    /// <summary>The upright capsule a projectile hits: base point, radius and height in world space.</summary>
    public void ShotCapsule(out Vector3 bottom, out float radius, out float height)
    {
        if (hitRadius < 0f)
        {
            hitRadius = motor != null ? motor.radius : 0.3f; hitHeight = motor != null ? motor.height : 1.4f;
            bool any = false; var b = new Bounds(transform.position, Vector3.zero);
            foreach (var r in GetComponentsInChildren<Renderer>())
            {
                if (!r.enabled || r is ParticleSystemRenderer || r.GetComponentInParent<Canvas>() != null) continue;
                if (!any) b = r.bounds; else b.Encapsulate(r.bounds); any = true;
            }
            if (any)
            {
                float scale = Mathf.Max(0.01f, transform.lossyScale.y);
                // Most of the silhouette, not its widest stray corner.
                float wide = (b.extents.x + b.extents.z) * 0.5f * 0.85f / Mathf.Max(0.01f, transform.lossyScale.x);
                hitRadius = Mathf.Clamp(Mathf.Max(hitRadius, wide), 0.2f, 1.2f);
                hitHeight = Mathf.Clamp(Mathf.Max(hitHeight, (b.max.y - transform.position.y) / scale), 0.5f, 4f);
            }
        }
        float s = transform.lossyScale.x;
        bottom = transform.position; radius = hitRadius * s; height = hitHeight * transform.lossyScale.y;
    }
    private void Update()
    {
        if (State == Behaviour.Dead) return;
        if (IsStunned)
        {
            State = Behaviour.Stunned;
            if (animator != null) { animator.SetFloat(Speed, 0); animator.speed = 0; }
            if (motor.isGrounded && gravitySpeed < 0) gravitySpeed = -2;
            gravitySpeed = Mathf.Max(-25, gravitySpeed - 20 * Time.deltaTime);
            motor.Move((knockbackVelocity + Vector3.up * gravitySpeed) * Time.deltaTime);
            knockbackVelocity = Vector3.MoveTowards(knockbackVelocity, Vector3.zero, 8 * Time.deltaTime);
            return;
        }
        if (animationPausedByStun) { animationPausedByStun = false; if (animator != null) animator.speed = 1; }
        if (State == Behaviour.Stunned) State = Behaviour.Chase;
        bool available = player != null && player.isActiveAndEnabled && !player.IsRecovering;
        float distance = available ? Vector3.Distance(transform.position, player.transform.position) : float.PositiveInfinity;
        bool visible = available && distance < detectionRange && CanSeePlayer();
        bool close = available && distance <= Mathf.Min(2.5f, detectionRange);
        if (visible || close) { lastSeen = Time.time; lastKnownPosition = player.transform.position; }
        bool pursuePlayer = available && (visible || close || Time.time < provokedUntil || (chasingPlayer && Time.time - lastSeen < 10f));
        Vector3 direction = Vector3.zero;
        float speed = moveSpeed;
        if (State == Behaviour.Attack)
        {
            if (attackEcologyTarget != null && attackEcologyTarget.IsAlive) Face(attackEcologyTarget.AimPoint(Eye) - Eye);
            else if (attackPlayer != null) Face(attackPlayer.transform.position - transform.position);
            float elapsed = Time.time - attackStarted;
            if (!delivered && elapsed >= windup)
            {
                delivered = true;
                if (attackEcologyTarget != null)
                {
                    if (attackEcologyTarget.IsAlive && Vector3.Distance(Eye, attackEcologyTarget.AimPoint(Eye)) <= attackRange + 0.3f
                        && attackEcologyTarget.VisibleFrom(Eye, transform)) DeliverAttack(attackEcologyTarget.AimPoint(Eye), attackEcologyTarget, null);
                }
                else if (attackPlayer != null && attackPlayer.isActiveAndEnabled && !attackPlayer.IsRecovering
                    && Vector3.Distance(transform.position, attackPlayer.transform.position) <= attackRange + 0.3f && CanSee(attackPlayer))
                    DeliverAttack(attackPlayer.AimPoint, null, attackPlayer);
            }
            if (elapsed >= attackDuration) State = Behaviour.Chase;
        }
        else if (State == Behaviour.Return)
        {
            direction = home - transform.position;
            if (Flat(direction).magnitude < 0.5f) { State = Behaviour.Idle; nextDecision = Time.time + 2f; }
        }
        else if (pursuePlayer)
        {
            if (Vector3.Distance(home, transform.position) > leashRange || Vector3.Distance(home, player.transform.position) > leashRange + 5f)
                State = Behaviour.Return;
            else
            {
                State = Behaviour.Chase;
                if (!chasingPlayer) EcoSound.Play(EcoSoundscape.Creature(species, "alert"), Eye);
                chasingPlayer = true; ecologyTarget = null;
                Vector3 toPlayer = Flat((visible ? player.transform.position : lastKnownPosition) - transform.position);
                Face(toPlayer);
                speed = chaseSpeed;
                if (visible && distance <= attackRange && Time.time >= nextAttack)
                {
                    BeginAttack(null, player);
                }
                else if (!visible || distance > (Ranged ? preferredRange : attackRange * 0.8f)) direction = toPlayer;
                else if (Ranged && distance < preferredRange * 0.65f) direction = -toPlayer;
            }
        }
        else if (FindEcologyTarget())
        {
            chasingPlayer = false; State = Behaviour.Chase; speed = chaseSpeed;
            Vector3 aim = ecologyTarget.AimPoint(Eye); Face(aim - Eye);
            bool canHit = Vector3.Distance(Eye, aim) <= attackRange && ecologyTarget.VisibleFrom(Eye, transform);
            if (canHit && Time.time >= nextAttack) BeginAttack(ecologyTarget, null);
            else if (!canHit) direction = ecologyTarget.ApproachPosition - transform.position;
        }
        else
        {
            chasingPlayer = false;
            if (State == Behaviour.Chase) State = Behaviour.Return;
            else if (Time.time >= nextDecision)
            {
                State = State == Behaviour.Patrol ? Behaviour.Idle : Behaviour.Patrol;
                Vector2 offset = Random.insideUnitCircle * patrolRadius;
                patrolGoal = home + new Vector3(offset.x, 0f, offset.y);
                nextDecision = Time.time + Random.Range(2f, 4f);
            }
            if (State == Behaviour.Patrol) direction = patrolGoal - transform.position;
        }
        direction = Flat(direction);
        if (direction.magnitude < 0.2f) direction = Vector3.zero;
        if (State != Behaviour.Attack && direction != Vector3.zero)
        {
            Vector3 goal = State == Behaviour.Return ? home : State == Behaviour.Patrol ? patrolGoal
                : !chasingPlayer && ecologyTarget != null ? ecologyTarget.ApproachPosition
                : available && Vector3.Dot(direction, player.transform.position - transform.position) > 0 ? (visible ? player.transform.position : lastKnownPosition)
                : transform.position + direction.normalized * 3;
            direction = Steer(route.Direction(goal, direction.normalized));
            if (State != Behaviour.Chase) Face(direction);
        }
        else direction = Vector3.zero;
        if (motor.isGrounded && gravitySpeed < 0f) gravitySpeed = -2f;
        gravitySpeed = Mathf.Max(-25f, gravitySpeed - 20f * Time.deltaTime);
        // Let a hit briefly overcome pursuit so a chasing enemy actually recoils.
        if (knockbackVelocity.sqrMagnitude > 0.01f) direction = Vector3.zero;
        motor.Move((direction * speed + knockbackVelocity + Vector3.up * gravitySpeed) * Time.deltaTime);
        knockbackVelocity = Vector3.MoveTowards(knockbackVelocity, Vector3.zero, 8f * Time.deltaTime);
        if (animator != null)
            animator.SetFloat(Speed, Mathf.Clamp01(Flat(motor.velocity).magnitude / Mathf.Max(0.01f, chaseSpeed)), 0.15f, Time.deltaTime);
    }
    private Vector3 Steer(Vector3 direction)
    {
        // Collision-aware local steering works on the current unbaked test scene.
        // Cover the body above step height, not only eye level, so low crates are avoided.
        Vector3 feet = transform.TransformPoint(motor.center - Vector3.up * (motor.height * 0.5f));
        Vector3 lowerProbe = feet + Vector3.up * (motor.stepOffset + motor.radius + 0.03f);
        for (int i = 0; i < 5; i++)
        {
            float angle = i == 0 ? 0 : (i % 2 == 0 ? -1 : 1) * ((i + 1) / 2) * 45f;
            Vector3 candidate = Quaternion.Euler(0, angle, 0) * direction;
            bool blocked = false;
            foreach (var hit in Physics.CapsuleCastAll(lowerProbe, Eye, motor.radius, candidate, motor.radius + 0.5f, ~0, QueryTriggerInteraction.Ignore))
                if (!hit.transform.IsChildOf(transform)) { blocked = true; break; }
            if (blocked) continue;
            Vector3 ahead = transform.position + candidate * (motor.radius + 0.5f) + Vector3.up * 0.5f;
            if (Physics.Raycast(ahead, Vector3.down, 1.2f, ~0, QueryTriggerInteraction.Ignore)) return candidate;
        }
        return Vector3.zero;
    }
    private bool FindEcologyTarget()
    {
        if (Vector3.Distance(home, transform.position) > leashRange) { ecologyTarget = null; State = Behaviour.Return; return false; }
        if (Time.time >= nextEcologyDecision)
        {
            nextEcologyDecision = Time.time + 1f;
            ecologyTarget = EnemyEcoTarget.Select(species, home, leashRange, transform.position, Eye, attackRange, transform);
        }
        bool found = ecologyTarget != null && ecologyTarget.IsAlive;
        if (found && EcoRaids.Active) EcoRaids.Report(ecologyTarget.Component, false);
        return found;
    }
    private void BeginAttack(EnemyEcoTarget target, PlayerVitals playerTarget)
    {
        attackEcologyTarget = target; attackPlayer = playerTarget;
        State = Behaviour.Attack; attackStarted = Time.time; delivered = false;
        nextAttack = Time.time + attackDuration + cooldown;
        if (animator != null) animator.SetTrigger(Attack);
        if (GetComponent<EcoFinaleActor>() != null) EcoSound.Play("boss.roar", Eye);
    }
    private bool CanSeePlayer() => CanSee(player);
    private bool CanSee(PlayerVitals target)
    {
        if (target == null) return false;
        Vector3 delta = target.AimPoint - Eye;
        foreach (var hit in Physics.RaycastAll(Eye, delta.normalized, delta.magnitude, ~0, QueryTriggerInteraction.Ignore))
            if (!hit.transform.IsChildOf(transform) && !hit.transform.IsChildOf(target.transform)) return false;
        return true;
    }
    private void Face(Vector3 direction)
    {
        direction = Flat(direction);
        if (direction.sqrMagnitude > 0.001f)
            transform.rotation = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(direction), 180f * Time.deltaTime);
    }
    private void DeliverAttack(Vector3 aim, EnemyEcoTarget target, PlayerVitals playerTarget)
    {
        EcoSound.Play(EcoSoundscape.Creature(species, "attack"), Eye);
        if (Ranged)
        {
            Vector3 direction = (aim - Eye).normalized;
            if (direction.sqrMagnitude < 0.0001f) direction = transform.forward; // aim == eye would make LookRotation warn every attack
            // Begin the sweep at the eye; spawning beyond the capsule can skip a nearby wall or target.
            var shot = Instantiate(projectilePrefab, Eye, Quaternion.LookRotation(direction));
            shot.GetComponent<EnemyProjectile>().Launch(transform, direction, projectileSpeed, damage, species == Species.Acid ? 2f : 0f, species);
        }
        else if (target != null) target.ApplyImpact(species, damage);
        else if (playerTarget != null) playerTarget.ReceiveHit(species == Species.Smoke ? 0f : damage, species == Species.Slime ? 1.5f : 0f, species == Species.Smoke ? 2.5f : 0f);
    }
    public void TakeDamage(float amount)
    {
        if (State == Behaviour.Dead || !EcoRegion.Valid(amount)) return;
        appearance?.Hit();
        float before = Health;
        Health = Mathf.Max(0f, Health - amount);
        ShowDamage(before - Health);
        if (Health > 0f)
        {
            // Continuous weapon damage must not cancel and restart the attack windup every frame.
            if (State != Behaviour.Attack && !IsStunned) State = Behaviour.Chase;
            lastSeen = Time.time;
            provokedUntil = Time.time + 10f;
            if (player != null) lastKnownPosition = player.transform.position;
            return;
        }
        Defeat();
    }
    /// <summary>Player-facing Turkish names (GDD §11 table) instead of the enum identifiers.</summary>
    public static string NameOf(Species kind) => kind switch
    {
        Species.Tin => "Teneke", Species.Flame => "Alev", Species.Smoke => "Duman", Species.Slime => "Salya", Species.Acid => "Asit bulutu", _ => kind.ToString(),
    };
    public string DisplayName => NameOf(species);
    public string StateName => State switch
    {
        Behaviour.Idle => "bekliyor", Behaviour.Patrol => "dolaşıyor", Behaviour.Chase => "takipte", Behaviour.Attack => "saldırıyor",
        Behaviour.Return => "geri dönüyor", Behaviour.Dead => "etkisiz", Behaviour.Stunned => "sersem", _ => State.ToString(),
    };
    public void StunFromMetal(float seconds = 4) // GDD §11: a 4 s opening to fit the small filter
    {
        if (species != Species.Tin || State == Behaviour.Dead || !EcoRegion.Valid(seconds)) return;
        stunnedUntil = Mathf.Max(stunnedUntil, Time.time + Mathf.Min(seconds, 5));
        if (!animationPausedByStun) EcoSound.Play("enemy.stun", transform.position);
        State = Behaviour.Stunned; delivered = true; nextAttack = Mathf.Max(nextAttack, stunnedUntil + 0.4f);
        animationPausedByStun = true;
        if (animator != null) { animator.ResetTrigger(Attack); animator.speed = 0; }
    }
    public bool InstallFilter(PlayerWeaponSystem user)
    {
        if (user == null || !user.CanOperate || !isActiveAndEnabled || State == Behaviour.Dead || FilterInstalled) return false;
        if (Vector3.Distance(user.transform.position, motor.bounds.ClosestPoint(user.transform.position)) > 3) return false;
        if (!IsStunned) { user.ShowFeedback("Teneke'yi önce demir topla sersemlet."); return false; }
        if (!user.UseAirFilter(false)) { user.ShowFeedback("Marketten küçük hava filtresi alman gerekiyor."); return false; }
        // GDD §7: enemy encounters never grant YEP (it is a finite achievement score); the reward is the cleaner region and loot.
        FilterInstalled = true; Health = 0; Defeat();
        user.ShowFeedback("Küçük filtre takıldı • Teneke kalıcı olarak etkisiz hale geldi"); return true;
    }
    // Damage numbers: a stream deals damage every frame, so it is gathered and shown a few times a second.
    private float shownDamage, nextDamageNumber;
    private void ShowDamage(float amount)
    {
        shownDamage += amount;
        if (Time.time < nextDamageNumber && Health > 0f) return;
        int whole = Mathf.CeilToInt(shownDamage);
        if (whole <= 0) return;
        nextDamageNumber = Time.time + 0.28f;
        shownDamage = 0f;
        EcoSound.Play(EcoSoundscape.Creature(species, "hurt"), transform.position);
        Vector3 top = motor != null ? motor.bounds.center + Vector3.up * (motor.bounds.extents.y + 0.35f) : transform.position + Vector3.up * 1.8f;
        EcoFloatingText.Show(top + Random.insideUnitSphere * 0.25f, "−" + whole, new Color32(255, 150, 90, 255), 0.8f, 0.7f, 26f);
        // A few sparks off the body in the creature's colour.
        Vector3 centre = motor != null ? motor.bounds.center : transform.position + Vector3.up;
        EcoLitterToss.Burst(centre, HitColor, 6, 1.6f, 0.12f, 0.25f);
    }
    private Color HitColor => species switch
    {
        Species.Flame => new Color32(255, 150, 60, 230), Species.Slime => new Color32(150, 220, 90, 230), Species.Tin => new Color32(220, 228, 236, 230),
        Species.Acid => new Color32(200, 240, 80, 230), _ => new Color32(190, 190, 200, 230),
    };

    private Vector3 defeatCentre;
    private void Defeat()
    {
        if (State == Behaviour.Dead) return;
        defeatCentre = motor.bounds.center;
        EcoSound.Play(EcoSoundscape.Creature(species, "die"), defeatCentre);
        State = Behaviour.Dead; motor.enabled = false;
        // A defeat puff: a ring on the ground and a burst off the body.
        Vector3 at = defeatCentre;
        EcoLitterToss.Burst(new Vector3(at.x, transform.position.y + 0.1f, at.z), HitColor, 18, 2.4f, 0.2f, 0.5f);
        for (int i = 0; i < 12; i++)
        {
            var v = Random.insideUnitSphere * 2f; v.y = Mathf.Abs(v.y) + 1.2f;
            EcoLitterToss.Puff(at, v, Random.Range(0.4f, 0.7f), Random.Range(0.15f, 0.28f), HitColor);
        }
        if (animator != null) animator.enabled = false;
        SpawnLoot();
        gameObject.AddComponent<EnemyDefeatMotion>();
    }

    private void SpawnLoot()
    {
        int metal = species == Species.Tin ? 6 : 0;
        int plastic = species == Species.Slime ? 5 : species == Species.Acid ? 3 : species == Species.Smoke ? 2 : species == Species.Flame ? 2 : 0;
        if (metal == 0 && plastic == 0) return;
        int pieces = metal > 0 ? 2 : 1;
        int metalPerPiece = metal > 0 ? Mathf.CeilToInt(metal / (float)pieces) : 0;
        for (int i = 0; i < pieces; i++)
        {
            // Loot pops out of the body and lands a step away (EnemyLootDrop flies it there).
            float angle = Random.value * Mathf.PI * 2f + i * Mathf.PI;
            Vector3 position = transform.position + Vector3.up * 0.18f + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * Random.Range(0.9f, 1.4f);
            if (Physics.Raycast(position + Vector3.up * 1.5f, Vector3.down, out var ground, 3f, ~(1 << 2), QueryTriggerInteraction.Ignore)) position.y = ground.point.y + 0.18f;
            var drop = EcoWorldArt.Spawn(metal > 0 ? "MetalScrap" : "PlasticScrap", position);
            if (drop == null) continue;
            drop.name = species + " loot";
            var amountMetal = Mathf.Min(metalPerPiece, Mathf.Max(0, metal - i * metalPerPiece));
            var amountPlastic = i == 0 ? plastic : 0;
            drop.AddComponent<EnemyLootDrop>().Initialize(position, amountMetal, amountPlastic, defeatCentre);
        }
    }
    public void ApplyKnockback(Vector3 direction, float force)
    {
        if (State == Behaviour.Dead || !motor.enabled || force <= 0f) return;
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.001f) return;
        knockbackVelocity += direction.normalized * Mathf.Clamp(force, 0f, 2.5f);
        knockbackVelocity = Vector3.ClampMagnitude(knockbackVelocity, 2.5f);
    }
    private static Vector3 Flat(Vector3 value) { value.y = 0f; return value; }
}
