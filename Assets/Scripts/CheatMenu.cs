using System.Collections;
using Cinemachine;
using UnityEngine;
using UnityEngine.SceneManagement;

// Debug and presentation menu, editor only.
//   F1 menu    F2 scene overview (Q/E switch scenes)    F4 slow motion
public class CheatMenu : MonoBehaviour
{
    [Header("Hotkeys")]
    [SerializeField] private KeyCode toggleKey = KeyCode.F1;
    [SerializeField] private KeyCode overviewKey = KeyCode.F2;
    // Scroll notches in from the full fit, which sees past the background's edges.
    [SerializeField] private int overviewZoomNotches = 8;
    [SerializeField] private KeyCode prevSceneKey = KeyCode.Q;
    [SerializeField] private KeyCode nextSceneKey = KeyCode.E;
    // The overview's Q/E tour, in this order.
    [SerializeField] private string[] overviewScenes = { "Start", "Right", "Finish", "Shop" };
    [SerializeField] private KeyCode slowMoKey = KeyCode.F4;

    // Everything is drawn through one scale, so it stays readable on a projector.
    [Header("Look")]
    [SerializeField, Range(1f, 2.5f)] private float uiScale = 1.4f;
    [SerializeField, Range(0.1f, 0.9f)] private float slowMoScale = 0.25f;

    // Drop every talisman, strength upgrade, bundle and ability asset in here.
    [Header("Grant")]
    [SerializeField] private ShopGood[] grantGoods;
    [SerializeField] private ActiveAbility[] grantAbilities;
    [SerializeField] private CheckpointDirectory checkpoints;

    private enum Tab { Show, Player, Boss, World }
    private static readonly string[] TabNames = { "Presentation", "Player", "Boss", "World" };

    private const int WindowId = 7421;
    private const float WindowWidth = 340f;
    private const string Legend = "F1 menu  F2 overview (Q/E scenes)  F4 slow-mo   |   MMB: teleport";

    // WINDOW STATE
    private bool isOpen;
    private Tab tab = Tab.Show;
    private Vector2 scrollPos;
    private Rect windowRect = new Rect(20, 20, WindowWidth, 600);

    // SHOW STATE
    private bool showBounds;
    private bool overview;
    private bool freezeInOverview;

    public static bool OverviewActive { get; private set; }

    private bool touring;
    private bool frozenByMenu;
    private float slowMo = 1f;
    private float zoomMult = 1f;
    private float baseDistance;
    private float baseFixedDelta;

    // PLAYER STATE
    private bool godMode;

    // BOSS STATE
    private float eclipsePreview;

    // CACHED REFERENCES, refreshed twice a second so OnGUI never searches
    private float nextRefresh;
    private GameObject player;
    private PlayerHealth ph;
    private PlayerCombat pc;
    private PlayerMovement pm;
    private PlayerState ps;
    private PlayerPhysicsData physics;
    private Camera cam;
    private CameraManager cameraManager;
    private CinemachineVirtualCamera vcam;
    private CinemachineFramingTransposer transposer;
    private CinemachineBrain brain;
    private bool brainWasEnabled;
    private CameraRoomBounds[] rooms;
    private KingHealth kingHealth;
    private KingBrain kingBrain;
    private SecretaryBirdHealth birdHealth;
    private SecretaryBirdBrain birdBrain;
    private KingEclipse eclipse;
    private int enemyCount;

    private GameManager GM => GameManager.Instance;

    // ── LIFECYCLE ─────────────────────────────────────────────────────────────

    private void Awake()
    {
        baseFixedDelta = Time.fixedDeltaTime;
        if (!Application.isEditor) enabled = false;
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;

        if (overview) SetOverview(false);
        OverviewActive = false;
        if (frozenByMenu) { TimeManager.Release(this); frozenByMenu = false; }

        // Slow motion must not outlive the menu.
        Time.fixedDeltaTime = baseFixedDelta;
        if (Time.timeScale > 0f) Time.timeScale = 1f;
    }

    private void Update()
    {
        RefreshRefs();

        if (Input.GetKeyDown(toggleKey)) ToggleMenu();
        if (Input.GetKeyDown(overviewKey)) SetOverview(!overview);
        if (overview && Input.GetKeyDown(prevSceneKey)) TourScene(-1);
        if (overview && Input.GetKeyDown(nextSceneKey)) TourScene(1);
        if (Input.GetKeyDown(slowMoKey)) slowMo = Mathf.Approximately(slowMo, 1f) ? slowMoScale : 1f;

        ApplySlowMo();

        // Heals only while alive, so dying on purpose still works with god mode on.
        if (godMode && ph != null && ph.CurrentHP > 0 && ph.CurrentHP < ph.MaxHP) ph.Heal(ph.MaxHP);

        // The scene it was filming is gone.
        if (overview && (cam == null || cameraManager == null)) SetOverview(false);
        if (overview) UpdateOverview();

        if (isOpen && Input.GetMouseButtonDown(2) && !MouseOverWindow()) TeleportToMouse();
    }

    private void ToggleMenu()
    {
        isOpen = !isOpen;

        // Closing hands the eclipse back. Left sticky, the slider silently stops health
        // from driving it for the rest of the session.
        if (!isOpen && eclipse != null) eclipse.StopPreview();
    }

    private void RefreshRefs()
    {
        if (Time.unscaledTime < nextRefresh) return;
        nextRefresh = Time.unscaledTime + 0.5f;

        player = GameObject.FindGameObjectWithTag("Player");
        if (player != null)
        {
            ph = player.GetComponent<PlayerHealth>();
            pc = player.GetComponent<PlayerCombat>();
            pm = player.GetComponent<PlayerMovement>();
            ps = player.GetComponent<PlayerState>();
        }

        if (physics == null)
        {
            PlayerPhysicsData[] all = Resources.FindObjectsOfTypeAll<PlayerPhysicsData>();
            if (all.Length > 0) physics = all[0];
        }

        if (cam == null) cam = Camera.main != null ? Camera.main : FindFirstObjectByType<Camera>();
        if (cameraManager == null) cameraManager = FindFirstObjectByType<CameraManager>();

        if (vcam == null)
        {
            vcam = FindFirstObjectByType<CinemachineVirtualCamera>();
            transposer = vcam != null ? vcam.GetCinemachineComponent<CinemachineFramingTransposer>() : null;
            if (transposer != null) baseDistance = transposer.m_CameraDistance;
        }

        if (showBounds) rooms = FindObjectsByType<CameraRoomBounds>(FindObjectsSortMode.None);

        // Bosses start inactive, so a plain search would not see them before the trigger.
        kingHealth = FindFirstObjectByType<KingHealth>(FindObjectsInactive.Include);
        kingBrain = FindFirstObjectByType<KingBrain>(FindObjectsInactive.Include);
        birdHealth = FindFirstObjectByType<SecretaryBirdHealth>(FindObjectsInactive.Include);
        birdBrain = FindFirstObjectByType<SecretaryBirdBrain>(FindObjectsInactive.Include);
        eclipse = FindFirstObjectByType<KingEclipse>();

        if (tab == Tab.World)
            enemyCount = FindObjectsByType<EnemyHealth>(FindObjectsSortMode.None).Length;
    }

    // ── TIME ──────────────────────────────────────────────────────────────────

    // TimeManager writes 1 back after every hitstop, so this is reapplied each frame.
    private void ApplySlowMo()
    {
        if (Time.timeScale <= 0f) return;

        float target = Mathf.Clamp(slowMo, 0.05f, 1f);
        if (!Mathf.Approximately(Time.timeScale, target)) Time.timeScale = target;

        Time.fixedDeltaTime = baseFixedDelta * Time.timeScale;
    }

    // ── CAMERA ────────────────────────────────────────────────────────────────

    private void SetOverview(bool on)
    {
        if (on == overview) return;

        if (on)
        {
            if (cam == null || cameraManager == null) return;

            brain = cam.GetComponent<CinemachineBrain>();
            brainWasEnabled = brain != null && brain.enabled;
            if (brain != null) brain.enabled = false;
            cameraManager.enabled = false;
            overview = true;
            OverviewActive = true;

            if (freezeInOverview) TimeManager.Freeze(gameObject);
            FitBounds(SceneBounds());

            for (int i = 0; i < overviewZoomNotches; i++) Zoom(1f);
        }
        else
        {
            overview = false;
            OverviewActive = false;
            TimeManager.Release(gameObject);

            if (brain != null) brain.enabled = brainWasEnabled;
            if (cameraManager != null) cameraManager.enabled = true;
        }
    }

    // Plain LoadScene, not GameManager.GoToScene: that writes the destination into the save.
    private void TourScene(int step)
    {
        int i = System.Array.IndexOf(overviewScenes, SceneManager.GetActiveScene().name);
        string next = overviewScenes[(i + step + overviewScenes.Length) % overviewScenes.Length];

        touring = true;
        SetOverview(false);

        // Held through the load, or the player gets a frame of WASD in the new scene.
        OverviewActive = true;
        SceneManager.LoadScene(next);
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (touring) StartCoroutine(ReopenOverview());
    }

    // A frame late, so the new scene's camera and player have run Start.
    private IEnumerator ReopenOverview()
    {
        yield return null;

        nextRefresh = 0f;
        RefreshRefs();
        SetOverview(true);
        touring = false;

        // A scene without a camera manager refuses the overview; input must not stay locked.
        if (!overview) OverviewActive = false;
    }

    // Arrow keys or WASD pan, scroll wheel zooms. Runs on unscaled time so it works frozen.
    private void UpdateOverview()
    {
        if (cam == null) return;
        Transform view = cam.transform;
        Vector3 pos = view.position;
        float planeZ = player != null ? player.transform.position.z : 0f;
        float dist = Mathf.Max(1f, Mathf.Abs(planeZ - pos.z));

        float x = (Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.D) ? 1f : 0f)
                - (Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.A) ? 1f : 0f);
        float y = (Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.W) ? 1f : 0f)
                - (Input.GetKey(KeyCode.DownArrow) || Input.GetKey(KeyCode.S) ? 1f : 0f);

        pos += new Vector3(x, y, 0f) * dist * 0.8f * Time.unscaledDeltaTime;
        view.position = pos;

        Zoom(Input.mouseScrollDelta.y);
    }

    // One notch moves a tenth of the way to the player's plane.
    private void Zoom(float notches)
    {
        Transform view = cam.transform;
        float planeZ = player != null ? player.transform.position.z : 0f;
        float dist = Mathf.Max(1f, Mathf.Abs(planeZ - view.position.z));

        view.position += view.forward * notches * dist * 0.1f;
    }

    // Perspective camera: how far back to see a box, from the field of view and aspect.
    private void FitBounds(Bounds b)
    {
        if (cam == null || b.size == Vector3.zero) return;

        float planeZ = player != null ? player.transform.position.z : b.center.z;
        float aspect = cam != null ? cam.aspect : 16f / 9f;
        float tanV = Mathf.Tan(cam.fieldOfView * Mathf.Deg2Rad * 0.5f);
        float tanH = tanV * aspect;

        float dist = Mathf.Max(b.extents.y / tanV, b.extents.x / tanH) * 1.1f;
        Vector3 forward = cam.transform.forward;
        Vector3 center = new Vector3(b.center.x, b.center.y, planeZ);

        cam.transform.position = center - forward * (dist / Mathf.Max(0.01f, Mathf.Abs(forward.z)));
    }

    // Static ground only. Dynamic bodies are the player and enemies, and a huge trigger
    // would stretch the frame for nothing.
    private Bounds SceneBounds()
    {
        bool any = false;
        Bounds b = new Bounds();

        foreach (Collider2D col in FindObjectsByType<Collider2D>(FindObjectsSortMode.None))
        {
            if (!col.enabled || col.isTrigger) continue;

            Rigidbody2D body = col.attachedRigidbody;
            if (body != null && body.bodyType == RigidbodyType2D.Dynamic) continue;

            Bounds cb = col.bounds;
            if (cb.size.x > 2000f || cb.size.y > 2000f) continue;

            if (!any) { b = cb; any = true; }
            else b.Encapsulate(cb);
        }

        if (any) return b;

        // No colliders, so fall back to whatever is drawn.
        foreach (SpriteRenderer sr in FindObjectsByType<SpriteRenderer>(FindObjectsSortMode.None))
        {
            if (!any) { b = sr.bounds; any = true; }
            else b.Encapsulate(sr.bounds);
        }

        return b;
    }

    private Bounds CurrentRoomBounds()
    {
        CameraRoomBounds room = cameraManager != null ? cameraManager.CurrentRoom : null;
        BoxCollider2D box = room != null ? room.GetComponent<BoxCollider2D>() : null;
        return box != null ? box.bounds : new Bounds();
    }

    // ── PLAYER HELPERS ────────────────────────────────────────────────────────

    private void TeleportTo(Vector3 world)
    {
        if (player == null) return;

        world.z = player.transform.position.z;
        player.transform.position = world;

        Rigidbody2D rb = player.GetComponent<Rigidbody2D>();
        if (rb != null) rb.linearVelocity = Vector2.zero;
    }

    private void TeleportToMouse()
    {
        if (player == null || cam == null) return;

        Vector3 mousePos = Input.mousePosition;
        mousePos.z = Mathf.Abs(cam.transform.position.z - player.transform.position.z);
        TeleportTo(cam.ScreenToWorldPoint(mousePos));
    }

    private bool MouseOverWindow()
    {
        if (!isOpen) return false;

        Vector2 gui = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y) / uiScale;
        return windowRect.Contains(gui);
    }

    // Heal to full first, so this sets an absolute level rather than subtracting from
    // wherever you happened to be. Damage is dealt through TakeDamage on purpose: it is
    // the same path the game uses, so it cannot drift from real behaviour.
    private void SetPercent(float percent)
    {
        if (ph == null) return;

        ph.Heal(ph.MaxHP);

        int target = Mathf.RoundToInt(ph.MaxHP * Mathf.Clamp01(percent));
        int loss = ph.CurrentHP - target;

        if (loss > 0) ph.TakeDamage(loss, ph.transform.position);
    }

    // ── ONGUI ─────────────────────────────────────────────────────────────────

    private void OnGUI()
    {
        GUI.matrix = Matrix4x4.identity;

        // World-space overlay is drawn in raw screen pixels, before the UI scale.
        if (showBounds && cam != null && Event.current.type == EventType.Repaint) DrawRoomBounds();

        float s = Mathf.Max(0.5f, uiScale);
        GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));

        if (isOpen)
        {
            float maxW = Screen.width / s;
            float maxH = Screen.height / s;

            windowRect.width = WindowWidth;
            windowRect.height = Mathf.Min(640f, maxH - 20f);
            windowRect.x = Mathf.Clamp(windowRect.x, 0f, Mathf.Max(0f, maxW - windowRect.width));
            windowRect.y = Mathf.Clamp(windowRect.y, 0f, Mathf.Max(0f, maxH - windowRect.height));

            windowRect = GUI.Window(WindowId, windowRect, DrawWindow, "Cheat Menu (F1)");
        }

        GUI.matrix = Matrix4x4.identity;
    }

    private void DrawWindow(int id)
    {
        tab = (Tab)GUILayout.Toolbar((int)tab, TabNames, GUILayout.Height(28));
        scrollPos = GUILayout.BeginScrollView(scrollPos);

        GameRunProfile run = GM != null ? GM.activeRun : null;

        if (tab == Tab.Show) DrawShow();
        else if (run == null) GUILayout.Label("No active run found. Load a save first.");
        else if (tab == Tab.Player) DrawPlayer(run);
        else if (tab == Tab.Boss) DrawBoss(run);
        else if (tab == Tab.World) DrawWorld();

        GUILayout.EndScrollView();

        GUILayout.Label(Legend);
        GUI.DragWindow(new Rect(0, 0, 10000, 20));
    }

    // ── SHOW TAB ──────────────────────────────────────────────────────────────

    private void DrawShow()
    {
        Section("Camera");

        if (Button(overview ? "Leave overview (F2)" : "Overview: whole scene (F2)")) SetOverview(!overview);

        if (overview)
        {
            GUILayout.BeginHorizontal();
            if (Button("Whole scene")) FitBounds(SceneBounds());
            if (Button("This room")) FitBounds(CurrentRoomBounds());
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (Button("< Prev scene (Q)")) TourScene(-1);
            if (Button("Next scene (E) >")) TourScene(1);
            GUILayout.EndHorizontal();

            freezeInOverview = GUILayout.Toggle(freezeInOverview, "Freeze game while in overview");
            GUILayout.Label("Arrows / WASD pan, scroll wheel zooms, Q / E switch scenes.");
        }
        else if (transposer != null)
        {
            float newZoom = Slider("Zoom out", zoomMult, 0.5f, 4f, "0.0");
            if (!Mathf.Approximately(newZoom, zoomMult))
            {
                zoomMult = newZoom;
                transposer.m_CameraDistance = baseDistance * zoomMult;
            }
            if (Button("Reset zoom"))
            {
                zoomMult = 1f;
                transposer.m_CameraDistance = baseDistance;
            }
        }

        showBounds = GUILayout.Toggle(showBounds, "Show room bounds (green = current room)");

        Section("Time");

        slowMo = Slider("Slow motion", slowMo, 0.1f, 1f, "0.00");
        GUILayout.BeginHorizontal();
        if (Button("Normal")) slowMo = 1f;
        if (Button($"{slowMoScale:0.00}x (F4)")) slowMo = slowMoScale;
        GUILayout.EndHorizontal();

        // Freeze is a counter. Freeze here, open the pause menu, close it: still frozen.
        if (Button(frozenByMenu ? "Release my freeze" : "Freeze game (as cheat menu)"))
        {
            if (frozenByMenu) TimeManager.Release(this);
            else TimeManager.Freeze(this);
            frozenByMenu = !frozenByMenu;
        }
        GUILayout.Label($"timeScale: {Time.timeScale:0.00}");

    }

    // ── PLAYER TAB ────────────────────────────────────────────────────────────

    private void DrawPlayer(GameRunProfile run)
    {
        Section("Health");

        if (ph != null)
        {
            GUILayout.Label($"HP: {ph.CurrentHP} / {ph.MaxHP}");

            GUILayout.BeginHorizontal();
            if (Button("Full heal")) ph.Heal(ph.MaxHP);
            if (Button("-25 HP")) ph.TakeDamage(25, ph.transform.position);
            GUILayout.EndHorizontal();

            godMode = GUILayout.Toggle(godMode, "God mode");

            // Shows lumen loss and the shade, without having to find something to die to.
            if (Button("Kill player (drops lumens)")) ph.TakeDamage(ph.MaxHP + 999, ph.transform.position);
        }
        else
        {
            GUILayout.Label("Player not found.");
        }

        if (ph != null && pc != null)
        {
            Section("Stability");

            GUILayout.Label($"Tier: {pc.CurrentStability}   " +
                            $"hitbox {pc.CurrentAttackScale:0.00}x   " +
                            $"cooldown {pc.CurrentCooldown:0.000}s");

            // Lands mid-band, so a stray hit does not tip it into the next tier.
            GUILayout.BeginHorizontal();
            if (Button("High")) SetPercent(1.00f);
            if (Button("Mid")) SetPercent(0.50f);
            if (Button("Low")) SetPercent(0.20f);
            GUILayout.EndHorizontal();
        }

        Section("Lumens");

        int typedLumens = IntField("Lumens", run.lumens);
        if (typedLumens != run.lumens) GM.AddLumens(typedLumens - run.lumens);

        GUILayout.BeginHorizontal();
        if (Button("+15")) GM.AddLumens(15);
        if (Button("-15")) GM.TakeLumens(15);
        if (Button("+500")) GM.AddLumens(500);
        GUILayout.EndHorizontal();

        Section("Abilities");

        bool dash = GUILayout.Toggle(run.isDashUnlocked, "Dash");
        bool doubleJump = GUILayout.Toggle(run.isDoubleJumpUnlocked, "Double jump");
        bool wallJump = GUILayout.Toggle(run.isWallJumpUnlocked, "Wall jump");

        if (dash != run.isDashUnlocked || doubleJump != run.isDoubleJumpUnlocked || wallJump != run.isWallJumpUnlocked)
        {
            run.isDashUnlocked = dash;
            run.isDoubleJumpUnlocked = doubleJump;
            run.isWallJumpUnlocked = wallJump;
            GM.MarkDirty();
        }

        Section("Grant");

        if (Button("Give one of everything"))
        {
            if (grantGoods != null)
                foreach (ShopGood g in grantGoods)
                    if (g != null && !g.SoldOut(run)) g.Purchase(run);

            if (grantAbilities != null)
                foreach (ActiveAbility a in grantAbilities)
                    if (a != null) run.AddAbility(a);

            GM.MarkDirty();
        }

        if (grantGoods != null)
        {
            foreach (ShopGood g in grantGoods)
            {
                if (g == null) continue;

                GUILayout.BeginHorizontal();
                GUILayout.Label($"{g.DisplayName} ({g.OwnedCount(run)})");

                GUI.enabled = !g.SoldOut(run);
                if (GUILayout.Button("+1", GUILayout.Width(44))) g.Purchase(run);
                GUI.enabled = true;

                GUILayout.EndHorizontal();
            }
        }

        if (grantAbilities != null)
        {
            foreach (ActiveAbility a in grantAbilities)
            {
                if (a == null) continue;

                GUILayout.BeginHorizontal();
                GUILayout.Label(a.abilityName);

                GUI.enabled = !run.OwnsAbility(a);
                if (GUILayout.Button("Give", GUILayout.Width(44))) run.AddAbility(a);
                GUI.enabled = true;

                GUILayout.EndHorizontal();
            }
        }

        // Typed on a design asset, derived into the rest. Read only, so a click cannot
        // rewrite the shared asset.
        if (physics != null)
        {
            Section("Movement numbers (derived)");

            GUILayout.Label($"Jump height {physics.jumpHeight:0.0}, time to apex {physics.jumpTimeToApex:0.00}s");
            GUILayout.Label($"-> gravity {physics.gravityStrength:0.0}, scale {physics.gravityScale:0.00}, jump force {physics.jumpForce:0.0}");
            GUILayout.Label($"Run speed {physics.runMaxSpeed:0.0}, dash speed {physics.dashSpeed:0.0}, dash time {physics.dashTime:0.00}s");
            GUILayout.Label($"Coyote {physics.coyoteTime:0.00}s, jump buffer {physics.jumpInputBufferTime:0.00}s");
        }
    }

    // ── BOSS TAB ──────────────────────────────────────────────────────────────

    private void DrawBoss(GameRunProfile run)
    {
        bool any = false;

        if (kingHealth != null)
        {
            any = true;
            Section("The King");

            GUILayout.Label($"HP {kingHealth.CurrentHP} / {kingHealth.MaxHP}" +
                            (kingBrain != null ? (kingBrain.Active ? "   (fighting)" : "   (idle)") : ""));

            GUILayout.BeginHorizontal();
            if (Button("HP 50%")) kingHealth.DebugSetHealth(kingHealth.MaxHP / 2);
            if (Button("HP 10%")) kingHealth.DebugSetHealth(Mathf.Max(1, kingHealth.MaxHP / 10));
            if (Button("Go to")) TeleportTo(kingHealth.transform.position + Vector3.up * 2f);
            GUILayout.EndHorizontal();

            BeatenRow(run, kingBrain != null ? kingBrain.BossId : null);
        }

        if (birdHealth != null)
        {
            any = true;
            Section("Secretary Bird");

            GUILayout.Label($"HP {birdHealth.CurrentHP} / {birdHealth.MaxHP}" +
                            (birdBrain != null ? (birdBrain.Active ? "   (fighting)" : "   (idle)") : ""));

            GUILayout.BeginHorizontal();
            if (Button("HP 50%")) HitBirdTo(birdHealth.MaxHP / 2);
            if (Button("HP 10%")) HitBirdTo(Mathf.Max(1, birdHealth.MaxHP / 10));
            if (Button("Go to")) TeleportTo(birdHealth.transform.position + Vector3.up * 2f);
            GUILayout.EndHorizontal();

            BeatenRow(run, birdBrain != null ? birdBrain.BossId : null);
        }

        if (eclipse != null)
        {
            any = true;
            Section("Eclipse");

            GUILayout.Label(eclipse.Previewing
                ? $"Progress  {eclipsePreview * 100f:0}%   (SLIDER - health ignored)"
                : $"Progress  {eclipse.Current * 100f:0}%   (health)");

            float moved = GUILayout.HorizontalSlider(eclipsePreview, 0f, 1f);

            // Only on an actual drag, or this would fight the health-driven value every frame.
            if (!Mathf.Approximately(moved, eclipsePreview))
            {
                eclipsePreview = moved;
                eclipse.Preview(moved);
            }

            if (Button("Hand back to health"))
            {
                eclipse.StopPreview();
                eclipsePreview = eclipse.Current;
            }
        }

        if (!any) GUILayout.Label("No boss in this scene.");

        Section("Defeated bosses (saved)");

        if (run.defeatedBosses.Count == 0) GUILayout.Label("None.");

        string remove = null;
        foreach (string id in run.defeatedBosses)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(id);
            if (GUILayout.Button("Clear", GUILayout.Width(60))) remove = id;
            GUILayout.EndHorizontal();
        }

        // Removed after the loop, because the set cannot change while it is enumerated.
        if (remove != null)
        {
            run.defeatedBosses.Remove(remove);
            GM.MarkDirty();
        }
    }

    private void HitBirdTo(int target)
    {
        int damage = birdHealth.CurrentHP - target;
        if (damage > 0) birdHealth.TakeDamage(damage, birdHealth.transform.position);
    }

    private void BeatenRow(GameRunProfile run, string bossId)
    {
        if (string.IsNullOrEmpty(bossId)) return;

        bool beaten = run.defeatedBosses.Contains(bossId);
        GUILayout.Label($"Saved as beaten: {(beaten ? "yes" : "no")}   ({bossId})");

        GUILayout.BeginHorizontal();
        if (Button("Mark beaten")) { run.defeatedBosses.Add(bossId); GM.MarkDirty(); }
        if (Button("Clear beaten")) { run.defeatedBosses.Remove(bossId); GM.MarkDirty(); }
        GUILayout.EndHorizontal();
    }

    // ── WORLD TAB ─────────────────────────────────────────────────────────────

    private void DrawWorld()
    {
        GameRunProfile run = GM.activeRun;

        Section("World state");

        GUILayout.Label($"Scene: {SceneManager.GetActiveScene().name}");
        GUILayout.Label($"Area: {run.currentArea}");

        CameraRoomBounds room = cameraManager != null ? cameraManager.CurrentRoom : null;
        GUILayout.Label($"Room: {(room != null ? room.name : "none")}");

        Section("Enemies");

        GUILayout.Label($"Enemies in scene: {enemyCount}");

        GUILayout.BeginHorizontal();
        if (Button("Kill all"))
        {
            foreach (EnemyHealth e in FindObjectsByType<EnemyHealth>(FindObjectsSortMode.None))
                e.TakeDamage(9999, e.transform.position);
        }
        if (Button("Respawn all")) WorldReset.ResetAll();
        GUILayout.EndHorizontal();

        Section("Teleport");

        if (Button("To checkpoint")) GM.GoToCheckpoint();
        GUILayout.Label("Middle click anywhere to teleport to the cursor.");

        Section("Checkpoints");

        if (checkpoints == null)
        {
            GUILayout.Label("Assign the Checkpoint Directory on the CheatMenu.");
        }
        else
        {
            if (Button("Discover all"))
            {
                foreach (CheckpointDirectory.Entry entry in checkpoints.All)
                    if (entry != null) run.openedCheckpoints.Add(entry.id);
                GM.MarkDirty();
            }

            // Travel also discovers, so the rest menu lists it afterwards.
            foreach (CheckpointDirectory.Entry entry in checkpoints.All)
            {
                if (entry == null) continue;
                if (Button($"Go to {entry.displayName} ({entry.scene})"))
                {
                    run.openedCheckpoints.Add(entry.id);
                    GM.TravelToCheckpoint(entry.scene, entry.id);
                }
            }
        }

        Section("Scene");

        if (Button("Reload current scene")) SceneManager.LoadScene(SceneManager.GetActiveScene().name);
    }

    // ── ROOM BOUNDS OVERLAY ───────────────────────────────────────────────────

    private void DrawRoomBounds()
    {
        if (rooms == null) return;

        float z = player != null ? player.transform.position.z : 0f;
        CameraRoomBounds current = cameraManager != null ? cameraManager.CurrentRoom : null;

        foreach (CameraRoomBounds room in rooms)
        {
            if (room == null) continue;

            bool isCurrent = room == current;
            Color color = isCurrent ? new Color(0.2f, 1f, 0.4f, 0.95f) : new Color(1f, 0.9f, 0.2f, 0.5f);

            BoxCollider2D box = room.GetComponent<BoxCollider2D>();
            if (box == null) continue;

            Bounds b = box.bounds;
            if (!WorldRect(b.min, b.max, z, out Rect r)) continue;

            Outline(r, isCurrent ? 3f : 1.5f, color);

            GUI.contentColor = color;
            GUI.Label(new Rect(r.x + 6f, r.y + 4f, 260f, 22f), room.name);
            GUI.contentColor = Color.white;

            // The edges the camera refuses to cross, drawn only for the room you are in.
            if (!isCurrent) continue;

            Color lockColor = new Color(1f, 0.3f, 0.3f, 0.9f);
            float midY = (b.min.y + b.max.y) * 0.5f;
            float midX = (b.min.x + b.max.x) * 0.5f;

            if (room.LockX)
            {
                Fill(new Rect(WorldToScreen(new Vector3(room.MinX, midY, z)).x - 1f, 0f, 2f, Screen.height), lockColor);
                Fill(new Rect(WorldToScreen(new Vector3(room.MaxX, midY, z)).x - 1f, 0f, 2f, Screen.height), lockColor);
            }
            if (room.LockY)
            {
                Fill(new Rect(0f, WorldToScreen(new Vector3(midX, room.MinY, z)).y - 1f, Screen.width, 2f), lockColor);
                Fill(new Rect(0f, WorldToScreen(new Vector3(midX, room.MaxY, z)).y - 1f, Screen.width, 2f), lockColor);
            }
        }
    }

    // GUI y runs down from the top, screen y runs up from the bottom.
    private Vector2 WorldToScreen(Vector3 world)
    {
        Vector3 p = cam.WorldToScreenPoint(world);
        return new Vector2(p.x, Screen.height - p.y);
    }

    private bool WorldRect(Vector3 min, Vector3 max, float z, out Rect rect)
    {
        Vector3 a = cam.WorldToScreenPoint(new Vector3(min.x, min.y, z));
        Vector3 b = cam.WorldToScreenPoint(new Vector3(max.x, max.y, z));
        rect = default;

        if (a.z <= 0f || b.z <= 0f) return false;

        float left = Mathf.Min(a.x, b.x);
        float right = Mathf.Max(a.x, b.x);
        float top = Screen.height - Mathf.Max(a.y, b.y);
        float bottom = Screen.height - Mathf.Min(a.y, b.y);

        rect = new Rect(left, top, right - left, bottom - top);
        return true;
    }

    private static void Fill(Rect r, Color c)
    {
        GUI.color = c;
        GUI.DrawTexture(r, Texture2D.whiteTexture);
        GUI.color = Color.white;
    }

    private static void Outline(Rect r, float t, Color c)
    {
        Fill(new Rect(r.x, r.y, r.width, t), c);
        Fill(new Rect(r.x, r.yMax - t, r.width, t), c);
        Fill(new Rect(r.x, r.y, t, r.height), c);
        Fill(new Rect(r.xMax - t, r.y, t, r.height), c);
    }

    // ── GUI HELPERS ───────────────────────────────────────────────────────────

    private void Section(string label)
    {
        GUILayout.Space(6);
        GUILayout.Label($"── {label} ──");
    }

    private bool Button(string label)
    {
        return GUILayout.Button(label, GUILayout.Height(26));
    }

    private float Slider(string label, float value, float min, float max, string format)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label($"{label} {value.ToString(format)}", GUILayout.Width(150));
        value = GUILayout.HorizontalSlider(value, min, max, GUILayout.ExpandWidth(true));
        GUILayout.EndHorizontal();
        return value;
    }

    private int IntField(string label, int value)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, GUILayout.Width(80));
        string input = GUILayout.TextField(value.ToString(), GUILayout.Width(80));
        GUILayout.EndHorizontal();

        // TryParse writes 0 on failure; returning it wiped lumens whenever the box was cleared.
        return int.TryParse(input, out int result) ? result : value;
    }
}