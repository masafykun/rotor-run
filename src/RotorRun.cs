using System.Collections.Generic;
using UnityEngine;

// ROTOR RUN — a neon tilt-deck where the maze is ALIVE. You TILT the whole reactor deck (one input:
// lean it) and GRAVITY rolls a heavy chrome marble across an OPEN deck studded with spinning ROTOR
// blades (turbine bars pinned on glowing hubs). There are no serpentine walls here — the hazards
// MOVE, so the skill is TIMING: read each blade's sweep, feather the tilt, and thread the marble
// through the gaps to the green EXIT gate, then drop onto a denser, faster deck — endlessly. A clock
// ticks; reach the exit to bank a TIME SURGE. Getting clipped by a blade is a pinball KNOCKBACK
// (lose combo + a little time, but you keep rolling) — only the clock can truly end the run.
//
// This studio's identity for the tilt-maze family, and what sets ROTOR RUN apart from GYRO MAZE
// (static walled serpentine + pip line): the core is threading MOVING blades, not navigating fixed
// walls. Hooks:
//   * THREAD: skim a spinning blade *close* without touching it and you THREAD it — a rising
//     pentatonic run + combo multiplier. Closer, braver lines pay more (skim-close-is-fuel).
//   * CELL CHAIN: energy cells sit in the pockets between rotors; grabbing them feeds the same
//     rising pentatonic chain and multiplier (x8 cap). Full sweep of a deck = PERFECT DECK bonus.
//   * FEVER GYRE: a streak of clean exits with no blade-hits ignites FEVER — score x2, deck and
//     marble bloom gold — and it dies the instant a blade clips you. Pure risk / reward.
//
// 100% code-generated so it renders reliably in WebGL with engine-code stripping disabled:
//   NO Rigidbody / NO colliders anywhere. The marble is pure Transform-driven; gravity is the real
//   world-down projected onto the tilted deck plane, and every collision is arithmetic (circle vs
//   rim wall; circle vs rotating blade SEGMENT; circle vs hub POST; circle vs cell/exit). Blades are
//   spun by their transform and hit-tested by point-to-segment distance. The default scene
//   camera/light are stripped and rebuilt so we never double-light. Juice supplies strip-safe FX/BGM.
public class RotorRun : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__RotorRun");
        go.AddComponent<RotorRun>();
        DontDestroyOnLoad(go);
    }

    // ---- tuning ----
    const float HX = 8.6f, HZ = 8.6f;      // deck half-extents (local XZ)
    const float WT = 0.30f;                // rim wall half-thickness
    const float MR = 0.46f;                // marble radius
    const float GACCEL = 42f;              // gravity magnitude used for in-plane accel
    const float MAXTILT = 18f * Mathf.Deg2Rad;
    const float TILT_LERP = 8.5f;
    const float FRICTION = 1.25f;          // rolling resistance -> terminal ~10 u/s
    const float VMAX = 16f;
    const float RESTITUTION = 0.30f;
    const float BLADE_HW = 0.24f;          // blade half-width (collision)
    const float HUB_R = 0.42f;             // solid pivot post radius
    const float THREAD_BAND = 0.60f;       // near-miss skim band beyond a blade
    const float CELL_R = 0.55f;            // cell grab radius
    const float EXIT_R = 1.20f;            // exit gate radius
    const float TIME_START = 24f;
    const float TIME_CAP = 30f;
    const float MAX_DT = 0.04f;

    static readonly float[] PENTA = { 523.25f, 587.33f, 659.25f, 783.99f, 880f, 1046.5f, 1174.66f, 1318.5f, 1568f };

    enum State { Play, Exit, Over }
    State state = State.Play;

    // ---------------------------------------------------------------- entities
    class Wall { public float x1, z1, x2, z2; }
    class Rotor
    {
        public float px, pz, L, omega, theta;   // pivot, arm half-length, angular speed(signed rad/s), angle
        public bool armed = true;                // ready to award a THREAD
        public Transform pivotTr;                // rotates around Y
        public Material bladeMat, tipMat, hubMat;
    }
    class Cell { public float x, z; public bool taken; public Transform tr; public Material mat; }

    readonly List<Wall> walls = new List<Wall>();
    readonly List<Rotor> rotors = new List<Rotor>();
    readonly List<Cell> cells = new List<Cell>();
    readonly List<Transform> deckKids = new List<Transform>();

    // ---------------------------------------------------------------- scene refs
    Transform cam; Camera camComp;
    Transform boardRoot;                   // tilts; parent of rim/rotors/cells/exit/marble
    Transform marblePos, marbleMesh;
    Material marbleMat, glowRingMat, exitCoreMat;
    Transform glowRing, exitTr;
    Light sun;
    TextMesh hudScore, hudBest, hudDeck, comboText, banner, dbg, hint, threadText;
    Transform timeBarFill, timeBarBG, feverTint;
    Material timeFillMat, feverTintMat;

    // ---------------------------------------------------------------- run state
    float bx, bz, vx, vz;
    float pitch, roll;
    int   deck = 1, gridN = 2;
    int   score, best, comboC, comboMax;
    float mult = 1f;
    float timeLeft = TIME_START;
    float deckTime;
    int   cellsOnDeck, cellsGot;
    int   cleanChain; bool hitThisDeck;
    bool  fever; float feverFlash;
    float hitCd;                            // invuln after a blade clip
    float animT;
    Vector2 startPos, exitPos;

    // input
    Vector2 tiltTarget;
    bool ptrDown; Vector2 ptrOrigin;
    bool attract = true;

    // camera / hud
    Vector3 camVel; float halfH = 6f, halfW = 9f, hudScale = 1f;
    const float FOV = 46f;
    bool showDbg; float fps; float bannerTimer, overTimer, threadTimer;
    System.Random rng = new System.Random(20260704);

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("rotorrun_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildSky();
        boardRoot = new GameObject("Deck").transform;
        BuildMarble();
        BuildHud();
        NewGame();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic, float smooth, float emi)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emi > 0f && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.95f, 0.97f, 1f);
        sun.intensity = 1.12f;
        sun.transform.rotation = Quaternion.Euler(52f, -28f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.30f, 0.40f, 0.62f);
        RenderSettings.ambientEquatorColor = new Color(0.16f, 0.22f, 0.38f);
        RenderSettings.ambientGroundColor  = new Color(0.03f, 0.05f, 0.10f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.07f, 0.14f);
        RenderSettings.fogStartDistance = 30f;
        RenderSettings.fogEndDistance = 90f;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.04f, 0.05f, 0.11f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 220f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 17f, -14f);
        cam.LookAt(new Vector3(0f, 0f, 0.5f));
    }

    void BuildSky()
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q); q.name = "Sky";
        var m = MatUnlit(Color.white); m.mainTexture = MakeSkyTex();
        q.GetComponent<Renderer>().sharedMaterial = m;
        q.transform.SetParent(cam, false);
        q.transform.localPosition = new Vector3(0f, 0f, 170f);
        q.transform.localScale = new Vector3(520f, 320f, 1f);
    }

    static Texture2D MakeSkyTex()
    {
        int W = 64, Hh = 256;
        var t = new Texture2D(W, Hh, TextureFormat.RGBA32, false);
        var top = new Color(0.02f, 0.03f, 0.09f);
        var mid = new Color(0.06f, 0.09f, 0.20f);
        var hor = new Color(0.16f, 0.09f, 0.26f);
        for (int y = 0; y < Hh; y++)
        {
            float f = y / (float)(Hh - 1);
            Color c = f < 0.4f ? Color.Lerp(hor, mid, f / 0.4f) : Color.Lerp(mid, top, (f - 0.4f) / 0.6f);
            for (int x = 0; x < W; x++) t.SetPixel(x, y, c);
        }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    static Texture2D _discTex;
    static Texture2D DiscTex()
    {
        if (_discTex != null) return _discTex;
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float a = Mathf.Clamp01(1f - d); a *= a;
                t.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        _discTex = t; return t;
    }

    static Texture2D _ringTex;
    static Texture2D RingTex()
    {
        if (_ringTex != null) return _ringTex;
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float ring = Mathf.Exp(-((d - 0.82f) * (d - 0.82f)) / 0.012f);
                t.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(ring)));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        _ringTex = t; return t;
    }

    // ===================================================================== marble
    void BuildMarble()
    {
        marblePos = new GameObject("MarblePos").transform;
        marblePos.SetParent(boardRoot, false);

        marbleMesh = GameObject.CreatePrimitive(PrimitiveType.Sphere).transform;
        NoCollide(marbleMesh.gameObject);
        marbleMesh.SetParent(marblePos, false);
        marbleMesh.localScale = Vector3.one * (MR * 2f);
        marbleMat = Mat(new Color(0.85f, 0.90f, 1f), 0.9f, 0.85f, 0.15f);
        marbleMesh.GetComponent<Renderer>().sharedMaterial = marbleMat;

        var g = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(g); g.name = "GlowRing";
        glowRingMat = MatUnlit(new Color(0.5f, 0.85f, 1f, 0.85f)); glowRingMat.mainTexture = DiscTex();
        g.GetComponent<Renderer>().sharedMaterial = glowRingMat;
        glowRing = g.transform;
        glowRing.SetParent(marblePos, false);
        glowRing.localRotation = Quaternion.Euler(90f, 0f, 0f);
        glowRing.localPosition = new Vector3(0f, -MR + 0.02f, 0f);
        glowRing.localScale = Vector3.one * (MR * 3.6f);
    }

    // ===================================================================== deck build
    void ClearDeck()
    {
        foreach (var t in deckKids) if (t != null) Destroy(t.gameObject);
        deckKids.Clear();
        walls.Clear(); rotors.Clear(); cells.Clear();
    }

    void BuildFloor()
    {
        var f = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(f);
        f.name = "Floor";
        f.transform.SetParent(boardRoot, false);
        f.transform.localScale = new Vector3(HX * 2f + 1.2f, 0.5f, HZ * 2f + 1.2f);
        f.transform.localPosition = new Vector3(0f, -0.25f - MR, 0f);
        f.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.09f, 0.13f, 0.22f), 0.1f, 0.35f, 0.0f);
        deckKids.Add(f.transform);

        var gridMat = MatUnlit(new Color(0.16f, 0.34f, 0.5f, 0.5f));
        int lines = 8;
        for (int i = 1; i < lines; i++)
        {
            float u = Mathf.Lerp(-HX, HX, i / (float)lines);
            AddInlay(new Vector3(u, 0.001f - MR + 0.25f, 0f), new Vector3(0.04f, HZ * 2f, 1f), gridMat);
            float w = Mathf.Lerp(-HZ, HZ, i / (float)lines);
            AddInlay(new Vector3(0f, 0.001f - MR + 0.25f, w), new Vector3(HX * 2f, 0.04f, 1f), gridMat);
        }
    }

    void AddInlay(Vector3 lp, Vector3 scale, Material m)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q);
        q.transform.SetParent(boardRoot, false);
        q.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        q.transform.localPosition = lp;
        q.transform.localScale = scale;
        q.GetComponent<Renderer>().sharedMaterial = m;
        deckKids.Add(q.transform);
    }

    void AddWall(float x1, float z1, float x2, float z2, Material m)
    {
        walls.Add(new Wall { x1 = x1, z1 = z1, x2 = x2, z2 = z2 });
        var c = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(c);
        c.transform.SetParent(boardRoot, false);
        bool horiz = Mathf.Abs(x2 - x1) >= Mathf.Abs(z2 - z1);
        float len = Vector2.Distance(new Vector2(x1, z1), new Vector2(x2, z2));
        float cx = (x1 + x2) * 0.5f, cz = (z1 + z2) * 0.5f;
        if (horiz) c.transform.localScale = new Vector3(len + WT * 2f, 0.9f, WT * 2f);
        else       c.transform.localScale = new Vector3(WT * 2f, 0.9f, len + WT * 2f);
        c.transform.localPosition = new Vector3(cx, 0.2f, cz);
        c.GetComponent<Renderer>().sharedMaterial = m;
        deckKids.Add(c.transform);
    }

    void AddRotor(float px, float pz, float L, float omega, float phase)
    {
        var r = new Rotor { px = px, pz = pz, L = L, omega = omega, theta = phase };
        rotors.Add(r);

        var pivot = new GameObject("Rotor").transform;
        pivot.SetParent(boardRoot, false);
        pivot.localPosition = new Vector3(px, 0f, pz);
        pivot.localRotation = Quaternion.Euler(0f, phase * Mathf.Rad2Deg, 0f);
        r.pivotTr = pivot;
        deckKids.Add(pivot);

        // the sweeping blade bar (through the pivot)
        var blade = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(blade);
        blade.name = "Blade";
        blade.transform.SetParent(pivot, false);
        blade.transform.localScale = new Vector3(L * 2f, 0.62f, BLADE_HW * 2f);
        blade.transform.localPosition = new Vector3(0f, 0.40f, 0f);
        r.bladeMat = Mat(new Color(1f, 0.34f, 0.16f), 0.35f, 0.55f, 1.5f);
        blade.GetComponent<Renderer>().sharedMaterial = r.bladeMat;

        // bright tips so the leading edges of the sweep read clearly
        for (int s = -1; s <= 1; s += 2)
        {
            var tip = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(tip);
            tip.transform.SetParent(pivot, false);
            tip.transform.localScale = new Vector3(BLADE_HW * 1.9f, 0.7f, BLADE_HW * 2.8f);
            tip.transform.localPosition = new Vector3(s * (L - BLADE_HW * 0.4f), 0.40f, 0f);
            r.tipMat = Mat(new Color(1f, 0.85f, 0.3f), 0.3f, 0.6f, 2.0f);
            tip.GetComponent<Renderer>().sharedMaterial = r.tipMat;
        }

        // solid hub post
        var hub = GameObject.CreatePrimitive(PrimitiveType.Cylinder); NoCollide(hub);
        hub.transform.SetParent(pivot, false);
        hub.transform.localScale = new Vector3(HUB_R * 2f, 0.4f, HUB_R * 2f);
        hub.transform.localPosition = new Vector3(0f, 0.2f, 0f);
        r.hubMat = Mat(new Color(0.55f, 0.62f, 0.78f), 0.85f, 0.7f, 0.15f);
        hub.GetComponent<Renderer>().sharedMaterial = r.hubMat;

        // glow ring on the floor marking the swept danger circle
        var ring = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(ring);
        ring.transform.SetParent(boardRoot, false);
        ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        ring.transform.localPosition = new Vector3(px, -MR + 0.03f, pz);
        ring.transform.localScale = Vector3.one * (L * 2.3f);
        var rm = MatUnlit(new Color(1f, 0.4f, 0.2f, 0.5f)); rm.mainTexture = RingTex();
        ring.GetComponent<Renderer>().sharedMaterial = rm;
        deckKids.Add(ring.transform);
    }

    void AddCell(float x, float z)
    {
        var p = new Cell { x = x, z = z };
        cells.Add(p);
        var o = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(o);
        o.transform.SetParent(boardRoot, false);
        o.transform.localScale = new Vector3(0.42f, 0.5f, 0.42f);
        o.transform.localPosition = new Vector3(x, 0.2f, z);
        p.mat = Mat(new Color(0.35f, 0.95f, 1f), 0.4f, 0.7f, 1.7f);
        o.GetComponent<Renderer>().sharedMaterial = p.mat;
        p.tr = o.transform;
        deckKids.Add(o.transform);
    }

    void AddExit(float x, float z)
    {
        exitPos = new Vector2(x, z);
        // recessed green vault
        var well = GameObject.CreatePrimitive(PrimitiveType.Cylinder); NoCollide(well);
        well.transform.SetParent(boardRoot, false);
        well.transform.localScale = new Vector3(EXIT_R * 2f, 0.5f, EXIT_R * 2f);
        well.transform.localPosition = new Vector3(x, -MR - 0.26f, z);
        well.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.03f, 0.16f, 0.07f), 0.1f, 0.4f, 0f);
        deckKids.Add(well.transform);

        var rim = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(rim);
        rim.transform.SetParent(boardRoot, false);
        rim.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        rim.transform.localPosition = new Vector3(x, -MR + 0.03f, z);
        rim.transform.localScale = Vector3.one * (EXIT_R * 2.9f);
        var rimM = MatUnlit(new Color(0.3f, 1f, 0.5f)); rimM.mainTexture = RingTex();
        rim.GetComponent<Renderer>().sharedMaterial = rimM;
        deckKids.Add(rim.transform);

        var core = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(core);
        core.transform.SetParent(boardRoot, false);
        core.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        core.transform.localPosition = new Vector3(x, -MR + 0.05f, z);
        core.transform.localScale = Vector3.one * (EXIT_R * 1.5f);
        exitCoreMat = MatUnlit(new Color(0.55f, 1f, 0.7f, 0.9f)); exitCoreMat.mainTexture = DiscTex();
        core.GetComponent<Renderer>().sharedMaterial = exitCoreMat;
        exitTr = core.transform;
        deckKids.Add(core.transform);
    }

    void GenerateDeck()
    {
        ClearDeck();
        BuildFloor();

        var wallMat = Mat(new Color(0.18f, 0.55f, 0.95f), 0.25f, 0.6f, 0.7f);
        AddWall(-HX, HZ, HX, HZ, wallMat);
        AddWall(-HX, -HZ, HX, -HZ, wallMat);
        AddWall(-HX, -HZ, -HX, HZ, wallMat);
        AddWall(HX, -HZ, HX, HZ, wallMat);

        // start (front) & exit (back), both clear of the rotor lattice
        startPos = new Vector2(0f, -HZ + 1.6f);

        // rotor lattice across the inner region
        gridN = Mathf.Clamp(1 + deck, 2, 3);
        float INX = HX - 2.2f, INZ = HZ - 3.2f;
        float cellSizeX = (INX * 2f) / gridN;
        float cellSizeZ = (INZ * 2f) / gridN;
        float L = Mathf.Min(cellSizeX, cellSizeZ) * 0.42f;
        float baseOmega = (55f + deck * 10f) * Mathf.Deg2Rad;

        for (int i = 0; i < gridN; i++)
            for (int j = 0; j < gridN; j++)
            {
                float px = -INX + (i + 0.5f) * cellSizeX;
                float pz = -INZ + (j + 0.5f) * cellSizeZ;
                float sign = ((i + j) % 2 == 0) ? 1f : -1f;
                float spd = baseOmega * Mathf.Lerp(0.85f, 1.25f, (float)rng.NextDouble());
                float phase = ((i * 41 + j * 67) % 360) * Mathf.Deg2Rad;
                AddRotor(px, pz, L, sign * spd, phase);
            }

        // cells in the pockets between rotors (the safe lattice holes) + entry & pre-exit lanes
        for (int i = 0; i < gridN - 1; i++)
            for (int j = 0; j < gridN - 1; j++)
            {
                float cx = -INX + (i + 1) * cellSizeX;
                float cz = -INZ + (j + 1) * cellSizeZ;
                AddCell(cx, cz);
            }
        // a couple on the entry lane and the exit lane so the whole route is dotted
        AddCell(0f, -INZ - 0.6f);
        AddCell(0f, INZ + 0.7f);

        cellsOnDeck = cells.Count;
        cellsGot = 0;

        AddExit(0f, HZ - 1.4f);
    }

    // ===================================================================== HUD
    void BuildHud()
    {
        hudScore = MakeText(TextAnchor.UpperLeft, 34, new Color(1f, 1f, 1f));
        hudBest  = MakeText(TextAnchor.UpperRight, 26, new Color(0.7f, 0.85f, 1f));
        hudDeck  = MakeText(TextAnchor.UpperLeft, 22, new Color(0.6f, 0.95f, 0.8f));
        comboText = MakeText(TextAnchor.MiddleCenter, 40, new Color(0.5f, 0.95f, 1f));
        threadText = MakeText(TextAnchor.MiddleCenter, 30, new Color(1f, 0.85f, 0.3f));
        threadText.gameObject.SetActive(false);
        banner   = MakeText(TextAnchor.MiddleCenter, 46, new Color(1f, 1f, 1f));
        hint     = MakeText(TextAnchor.LowerCenter, 22, new Color(0.8f, 0.88f, 1f));
        dbg      = MakeText(TextAnchor.UpperLeft, 16, new Color(0.6f, 1f, 0.7f));
        dbg.gameObject.SetActive(false);

        timeBarBG = MakeQuad(new Color(0.1f, 0.12f, 0.2f, 0.85f));
        timeFillMat = MatUnlit(new Color(0.3f, 0.95f, 1f, 0.95f));
        var fill = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(fill);
        fill.name = "TimeFill";
        fill.GetComponent<Renderer>().sharedMaterial = timeFillMat;
        fill.transform.SetParent(cam, false);
        timeBarFill = fill.transform;

        var ft = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(ft);
        ft.name = "FeverTint";
        feverTint = ft.transform;
        feverTint.SetParent(cam, false);
        feverTint.localPosition = new Vector3(0f, 0f, 6.2f);
        feverTint.localScale = new Vector3(40f, 26f, 1f);
        feverTintMat = MatUnlit(new Color(1f, 0.7f, 0.2f, 0f));
        ft.GetComponent<Renderer>().sharedMaterial = feverTintMat;
    }

    TextMesh MakeText(TextAnchor anchor, int size, Color col)
    {
        var go = new GameObject("T_" + anchor + "_" + size);
        go.transform.SetParent(cam, false);
        var tm = go.AddComponent<TextMesh>();
        tm.anchor = anchor; tm.alignment = TextAlignment.Center;
        tm.fontSize = size; tm.characterSize = 0.02f; tm.color = col;
        tm.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (tm.font == null) tm.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        var mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = tm.font != null ? tm.font.material : mr.sharedMaterial;
        return tm;
    }

    Transform MakeQuad(Color c)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = MatUnlit(c);
        q.transform.SetParent(cam, false);
        return q.transform;
    }

    // ===================================================================== game flow
    void NewGame()
    {
        deck = 1; score = 0; comboC = 0; comboMax = 0; mult = 1f;
        timeLeft = TIME_START; cleanChain = 0; fever = false; hitThisDeck = false;
        rng = new System.Random(9173 + TickSeed());
        GenerateDeck();
        SpawnMarbleAtStart();
        state = State.Play;
        bannerTimer = 0f; overTimer = 0f; hitCd = 0f;
    }

    int TickSeed()
    {
        return (score * 131 + deck * 977 + Mathf.RoundToInt(Time.realtimeSinceStartup * 1000f)) & 0x7fffff;
    }

    void SpawnMarbleAtStart()
    {
        bx = startPos.x; bz = startPos.y; vx = 0f; vz = 0f;
        pitch = 0f; roll = 0f; tiltTarget = Vector2.zero;
        deckTime = 0f; hitCd = 0f;
        marblePos.localPosition = new Vector3(bx, 0f, bz);
        marbleMesh.localPosition = Vector3.zero;
        marbleMesh.localScale = Vector3.one * (MR * 2f);
    }

    void NextDeck()
    {
        deck++;
        if (!hitThisDeck) { cleanChain++; if (cleanChain >= 3) fever = true; }
        else { cleanChain = 0; fever = false; }
        hitThisDeck = false;

        int perfect = (cellsGot >= cellsOnDeck && cellsOnDeck > 0) ? 1 : 0;
        float speedBonus = Mathf.Clamp01(1f - deckTime / 16f);
        float refill = Mathf.Max(4.5f, 9.5f - deck * 0.3f) + speedBonus * 4.5f;
        timeLeft = Mathf.Min(TIME_CAP, timeLeft + refill);

        int exitScore = Mathf.RoundToInt((120 + Mathf.RoundToInt(speedBonus * 120f)) * mult) * (fever ? 2 : 1);
        int perfScore = perfect == 1 ? Mathf.RoundToInt(150 * mult) * (fever ? 2 : 1) : 0;
        score += exitScore + perfScore;

        ShowBanner(perfect == 1 ? "PERFECT DECK" : "EXIT!");
        Juice.Score(ExitWorld());
        Juice.Shake(0.3f);

        GenerateDeck();
        SpawnMarbleAtStart();
        state = State.Play;
    }

    Vector3 ExitWorld() => boardRoot.TransformPoint(new Vector3(exitPos.x, 0f, exitPos.y));
    Vector3 MarbleWorld() => marblePos != null ? marblePos.position : Vector3.zero;

    void Die()
    {
        if (state == State.Over) return;
        state = State.Over;
        overTimer = 0f;
        if (score > best) { best = score; PlayerPrefs.SetInt("rotorrun_best", best); PlayerPrefs.Save(); }
        ShowBanner("TIME UP");
        Juice.Lose();
    }

    void ShowBanner(string s) { banner.text = s; bannerTimer = 1.1f; }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(1e-4f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadInput();
        AdvanceRotors(dt);   // blades keep spinning in every state so the deck feels alive

        if (state == State.Play)
        {
            deckTime += dt;
            timeLeft -= dt;
            if (hitCd > 0f) hitCd -= dt;
            if (timeLeft <= 0f) { timeLeft = 0f; Die(); }
            else StepMarble(dt);
        }
        else if (state == State.Exit)
        {
            animT += dt;
            marbleMesh.localPosition = new Vector3(0f, -animT * 5f, 0f);
            marbleMesh.localScale = Vector3.one * Mathf.Max(0.05f, (MR * 2f) * (1f - animT * 1.5f));
            marbleMesh.Rotate(new Vector3(0f, 900f, 0f) * dt, Space.Self);
            EaseTilt(dt);
            if (animT > 0.5f) NextDeck();
        }
        else if (state == State.Over)
        {
            overTimer += dt;
            EaseTilt(dt);
            if (attract && overTimer > 1.6f) NewGame();
        }

        UpdateVisualsAndHud(dt);
    }

    void AdvanceRotors(float dt)
    {
        for (int i = 0; i < rotors.Count; i++)
        {
            var r = rotors[i];
            r.theta += r.omega * dt;
            if (r.pivotTr != null) r.pivotTr.localRotation = Quaternion.Euler(0f, r.theta * Mathf.Rad2Deg, 0f);
        }
    }

    void ReadInput()
    {
        Vector2 t = Vector2.zero;
        bool any = false;

        float kx = 0f, kz = 0f;
        if (Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.A)) kx -= 1f;
        if (Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.D)) kx += 1f;
        if (Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.W)) kz += 1f;
        if (Input.GetKey(KeyCode.DownArrow) || Input.GetKey(KeyCode.S)) kz -= 1f;
        if (kx != 0f || kz != 0f) { t = new Vector2(kx, kz).normalized; any = true; }

        ptrDown = Input.GetMouseButton(0);
        if (Input.GetMouseButtonDown(0)) { ptrOrigin = (Vector2)Input.mousePosition; if (attract && state != State.Over) attract = false; }
        if (ptrDown)
        {
            Vector2 cur = (Vector2)Input.mousePosition;
            Vector2 d = (cur - ptrOrigin) / (Screen.height * 0.16f);
            if (d.sqrMagnitude > 0.02f) { t = Vector2.ClampMagnitude(d, 1f); any = true; }
        }

        if (any) { if (attract) attract = false; tiltTarget = t; }
        else if (!attract) tiltTarget = Vector2.zero;

        if (state == State.Over && !attract)
        {
            if (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Space) ||
                Input.GetMouseButtonDown(0) || Input.GetKeyDown(KeyCode.Return))
                NewGame();
        }
    }

    // autopilot: steer toward nearest cell (else the exit) and shove away from nearby blades/hubs
    void AutoSteer()
    {
        Vector2 pos = new Vector2(bx, bz);
        Vector2 tgt = exitPos;
        float bestD = float.MaxValue;
        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i]; if (c.taken) continue;
            float d = Vector2.Distance(pos, new Vector2(c.x, c.z));
            if (d < bestD) { bestD = d; tgt = new Vector2(c.x, c.z); }
        }
        Vector2 vel = new Vector2(vx, vz);
        Vector2 desired = (tgt - pos) - vel * 0.55f;

        for (int i = 0; i < rotors.Count; i++)
        {
            var r = rotors[i];
            float cx, cz;
            BladeClosest(r, bx, bz, out cx, out cz);
            Vector2 bp = new Vector2(cx, cz);
            float d = Vector2.Distance(pos, bp);
            float avoid = MR + BLADE_HW + 1.3f;
            if (d < avoid && d > 0.01f) desired += (pos - bp).normalized * (avoid - d) * 1.6f;
            // hub avoidance
            Vector2 hp = new Vector2(r.px, r.pz);
            float hd = Vector2.Distance(pos, hp);
            float ha = MR + HUB_R + 0.5f;
            if (hd < ha && hd > 0.01f) desired += (pos - hp).normalized * (ha - hd) * 1.2f;
        }
        tiltTarget = Vector2.ClampMagnitude(desired * 0.5f, 1f);
    }

    // ===================================================================== physics
    void StepMarble(float dt)
    {
        if (attract) AutoSteer();

        Vector2 tt = tiltTarget;
        float pitchTgt = tt.y * MAXTILT;
        float rollTgt  = -tt.x * MAXTILT;
        pitch = Mathf.Lerp(pitch, pitchTgt, 1f - Mathf.Exp(-TILT_LERP * dt));
        roll  = Mathf.Lerp(roll, rollTgt, 1f - Mathf.Exp(-TILT_LERP * dt));
        boardRoot.localRotation = Quaternion.Euler(pitch * Mathf.Rad2Deg, 0f, roll * Mathf.Rad2Deg);

        Vector3 n = boardRoot.up;
        Vector3 gWorld = Vector3.down * GACCEL;
        Vector3 gPlane = gWorld - Vector3.Dot(gWorld, n) * n;
        Vector3 gLocal = boardRoot.InverseTransformDirection(gPlane);

        vx += gLocal.x * dt;
        vz += gLocal.z * dt;
        float damp = Mathf.Exp(-FRICTION * dt);
        vx *= damp; vz *= damp;
        float sp = Mathf.Sqrt(vx * vx + vz * vz);
        if (sp > VMAX) { vx *= VMAX / sp; vz *= VMAX / sp; }

        bx += vx * dt;
        bz += vz * dt;

        ResolveWalls();
        ResolveRotors(sp);

        Vector2 pos = new Vector2(bx, bz);

        // cells
        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            if (c.taken) continue;
            if (Vector2.Distance(pos, new Vector2(c.x, c.z)) < CELL_R + MR)
            {
                c.taken = true; if (c.tr) c.tr.gameObject.SetActive(false);
                cellsGot++;
                Chain(11, c.tr != null ? c.tr.position : MarbleWorld(), new Color(0.4f, 0.95f, 1f), false);
            }
        }

        // exit
        if (Vector2.Distance(pos, exitPos) < EXIT_R - MR * 0.3f)
        {
            state = State.Exit; animT = 0f;
        }
    }

    // shared combo/score/audio for cells and threads (rising pentatonic run)
    void Chain(int baseScore, Vector3 fxPos, Color col, bool thread)
    {
        comboC++; comboMax = Mathf.Max(comboMax, comboC);
        mult = Mathf.Clamp(1f + comboC * 0.25f, 1f, 8f);
        int gain = Mathf.RoundToInt(baseScore * mult) * (fever ? 2 : 1);
        score += gain;
        int step = Mathf.Clamp(comboC - 1, 0, PENTA.Length - 1);
        Juice.Blip(PENTA[step], thread ? 0.07f : 0.09f, thread ? 0.5f : 0.4f);
        Juice.Pop(fxPos, col, thread ? 6 : 8);
        if (thread)
        {
            threadText.text = "THREAD +" + gain;
            threadTimer = 0.6f;
            Juice.Shake(0.05f);
        }
    }

    void HitBlade(float nx, float nz)
    {
        hitCd = 0.45f;
        hitThisDeck = true; fever = false; cleanChain = 0;
        comboC = 0; mult = 1f;
        timeLeft = Mathf.Max(0f, timeLeft - 2f);
        // pinball knockback out along the blade normal
        float kick = 9f;
        vx = nx * kick; vz = nz * kick;
        bx += nx * 0.06f; bz += nz * 0.06f;
        Juice.Hit();
        Juice.Shake(0.35f);
        Juice.Pop(MarbleWorld(), new Color(1f, 0.35f, 0.2f), 14);
    }

    // closest point on a rotor's blade segment to (qx,qz), in board-local coords
    void BladeClosest(Rotor r, float qx, float qz, out float cx, out float cz)
    {
        Vector3 dir = r.pivotTr != null ? (r.pivotTr.localRotation * Vector3.right)
                                        : new Vector3(Mathf.Cos(r.theta), 0f, Mathf.Sin(r.theta));
        float dx = dir.x, dz = dir.z;
        float ax = r.px - dx * r.L, az = r.pz - dz * r.L;   // one tip
        float ex = r.px + dx * r.L, ez = r.pz + dz * r.L;   // other tip
        float sx = ex - ax, sz = ez - az;
        float segLen2 = sx * sx + sz * sz;
        float t = segLen2 > 1e-6f ? ((qx - ax) * sx + (qz - az) * sz) / segLen2 : 0f;
        t = Mathf.Clamp01(t);
        cx = ax + sx * t; cz = az + sz * t;
    }

    void ResolveRotors(float sp)
    {
        for (int i = 0; i < rotors.Count; i++)
        {
            var r = rotors[i];

            // solid hub post (always collides, like a pillar)
            float hdx = bx - r.px, hdz = bz - r.pz;
            float hd = Mathf.Sqrt(hdx * hdx + hdz * hdz);
            float minH = MR + HUB_R;
            if (hd < minH)
            {
                float nx = hd > 1e-4f ? hdx / hd : 0f, nz = hd > 1e-4f ? hdz / hd : 1f;
                float push = minH - hd;
                bx += nx * push; bz += nz * push;
                float vn = vx * nx + vz * nz;
                if (vn < 0f) { vx -= (1f + RESTITUTION) * vn * nx; vz -= (1f + RESTITUTION) * vn * nz; }
            }

            // sweeping blade
            float cx, cz; BladeClosest(r, bx, bz, out cx, out cz);
            float bdx = bx - cx, bdz = bz - cz;
            float bd = Mathf.Sqrt(bdx * bdx + bdz * bdz);
            float hitD = MR + BLADE_HW;

            if (hitCd <= 0f && bd < hitD)
            {
                float nx = bd > 1e-4f ? bdx / bd : 0f, nz = bd > 1e-4f ? bdz / bd : 1f;
                HitBlade(nx, nz);
                r.armed = false;
                return;   // one hit per step; knockback dominates
            }
            else if (bd < hitD + THREAD_BAND)
            {
                // near-miss skim: award once per approach, and only while actually rolling
                if (r.armed && hitCd <= 0f && sp > 3f)
                {
                    r.armed = false;
                    Vector3 mid = boardRoot.TransformPoint(new Vector3(cx, 0.2f, cz));
                    Chain(14, mid, new Color(1f, 0.85f, 0.3f), true);
                }
            }
            else
            {
                r.armed = true;   // left the band -> ready to thread again
            }
        }
    }

    void EaseTilt(float dt)
    {
        pitch = Mathf.Lerp(pitch, 0f, 1f - Mathf.Exp(-TILT_LERP * dt));
        roll  = Mathf.Lerp(roll, 0f, 1f - Mathf.Exp(-TILT_LERP * dt));
        boardRoot.localRotation = Quaternion.Euler(pitch * Mathf.Rad2Deg, 0f, roll * Mathf.Rad2Deg);
    }

    void ResolveWalls()
    {
        for (int it = 0; it < 2; it++)
        {
            foreach (var w in walls)
            {
                float cx, cz;
                if (Mathf.Abs(w.x2 - w.x1) >= Mathf.Abs(w.z2 - w.z1))
                { cx = Mathf.Clamp(bx, Mathf.Min(w.x1, w.x2), Mathf.Max(w.x1, w.x2)); cz = w.z1; }
                else
                { cx = w.x1; cz = Mathf.Clamp(bz, Mathf.Min(w.z1, w.z2), Mathf.Max(w.z1, w.z2)); }
                float dx = bx - cx, dz = bz - cz;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                float minD = MR + WT;
                if (d < minD)
                {
                    float nx, nz;
                    if (d > 1e-4f) { nx = dx / d; nz = dz / d; } else { nx = 0f; nz = 1f; }
                    float push = minD - d;
                    bx += nx * push; bz += nz * push;
                    float vn = vx * nx + vz * nz;
                    if (vn < 0f) { vx -= (1f + RESTITUTION) * vn * nx; vz -= (1f + RESTITUTION) * vn * nz; }
                }
            }
        }
        bx = Mathf.Clamp(bx, -HX + MR, HX - MR);
        bz = Mathf.Clamp(bz, -HZ + MR, HZ - MR);
    }

    // ===================================================================== visuals + hud
    void UpdateVisualsAndHud(float dt)
    {
        if (marblePos != null) marblePos.localPosition = new Vector3(bx, 0f, bz);
        if (state == State.Play && marbleMesh != null)
        {
            Vector3 mv = new Vector3(vx, 0f, vz);
            float sp = mv.magnitude;
            if (sp > 0.05f)
            {
                Vector3 axis = Vector3.Cross(Vector3.up, mv.normalized);
                marbleMesh.Rotate(axis, sp * dt / MR * Mathf.Rad2Deg, Space.World);
            }
        }

        float pulse = 0.6f + 0.4f * Mathf.Sin(Time.time * 4f);
        if (exitCoreMat != null) exitCoreMat.color = new Color(0.55f, 1f, 0.7f, 0.5f + 0.4f * pulse);

        // marble tint: fever gold, invuln red flash, else chrome
        if (marbleMat != null && marbleMat.HasProperty("_EmissionColor"))
        {
            Color baseC;
            if (hitCd > 0f) baseC = new Color(1f, 0.3f, 0.25f) * (0.4f + 0.6f * Mathf.PingPong(Time.time * 14f, 1f));
            else if (fever) baseC = new Color(1f, 0.82f, 0.35f) * 0.7f;
            else baseC = new Color(0.85f, 0.90f, 1f) * 0.15f;
            marbleMat.SetColor("_EmissionColor", baseC);
        }
        if (glowRingMat != null)
            glowRingMat.color = fever ? new Color(1f, 0.8f, 0.3f, 0.9f) : new Color(0.5f, 0.85f, 1f, 0.8f);

        feverFlash = Mathf.Lerp(feverFlash, fever ? 0.13f : 0f, dt * 4f);
        if (feverTintMat != null) feverTintMat.color = new Color(1f, 0.7f, 0.2f, feverFlash);

        if (threadTimer > 0f) threadTimer -= dt;

        FrameCamera(dt);
        LayoutHud();
    }

    void FrameCamera(float dt)
    {
        float aspect = (Screen.height > 0) ? (float)Screen.width / Screen.height : 1.6f;
        const float boardHalf = 10.6f;
        float vHalf = FOV * 0.5f * Mathf.Deg2Rad;
        float hHalf = Mathf.Atan(Mathf.Tan(vHalf) * Mathf.Max(0.2f, aspect));
        float Rwidth  = boardHalf / Mathf.Max(0.02f, Mathf.Tan(hHalf));
        float Rheight = boardHalf / Mathf.Max(0.02f, Mathf.Tan(vHalf)) * 0.92f;
        float R = Mathf.Max(Rwidth, Rheight) * 1.14f;

        const float pitchCam = 50f * Mathf.Deg2Rad;
        float height = R * Mathf.Sin(pitchCam);
        float back   = R * Mathf.Cos(pitchCam);

        Vector3 look = boardRoot.position + new Vector3(0f, 0f, 0.5f);
        Vector3 target = look + new Vector3(0f, height, -back);
        cam.position = Vector3.SmoothDamp(cam.position, target, ref camVel, 0.25f, 400f, dt);
        cam.LookAt(look);

        RenderSettings.fogStartDistance = R * 0.55f;
        RenderSettings.fogEndDistance   = R * 2.1f;

        float hz = 6.2f;
        halfH = Mathf.Tan(vHalf) * hz;
        halfW = halfH * aspect;
        hudScale = Mathf.Clamp(halfH / 5.4f, 0.9f, 1.25f);
    }

    void LayoutHud()
    {
        float pad = 0.5f * hudScale;
        Place(hudScore, new Vector3(-halfW + pad, halfH - pad, 6.2f), 34);
        Place(hudBest,  new Vector3(halfW - pad, halfH - pad, 6.2f), 26);
        Place(hudDeck,  new Vector3(-halfW + pad, halfH - pad * 2.3f, 6.2f), 22);
        Place(comboText, new Vector3(0f, -halfH * 0.30f, 6.2f), 40);
        Place(threadText, new Vector3(0f, -halfH * 0.52f, 6.2f), 30);
        Place(banner, new Vector3(0f, halfH * 0.14f, 6.1f), 46);
        Place(hint, new Vector3(0f, -halfH + pad * 1.1f, 6.2f), 22);
        Place(dbg, new Vector3(-halfW + pad, halfH - pad * 3.6f, 6.0f), 16);

        bool portrait = halfW < halfH;

        hudScore.text = "SCORE " + score;
        hudBest.text = "BEST " + best;
        hudDeck.text = "DECK " + deck + (fever ? "   FEVER x2" : "");
        hudDeck.color = fever ? new Color(1f, 0.85f, 0.35f) : new Color(0.6f, 0.95f, 0.8f);

        if (state == State.Play && comboC >= 2)
        {
            comboText.text = "CHAIN x" + comboC + "  (" + mult.ToString("0.0") + "x)";
            comboText.gameObject.SetActive(true);
        }
        else comboText.gameObject.SetActive(false);

        threadText.gameObject.SetActive(threadTimer > 0f && state == State.Play);

        if (bannerTimer > 0f) { bannerTimer -= Time.deltaTime; banner.gameObject.SetActive(true); }
        else if (state != State.Over) banner.gameObject.SetActive(false);

        if (state == State.Over)
        {
            banner.gameObject.SetActive(true);
            banner.text = portrait ? ("TIME UP\nSCORE " + score + "\nBEST " + best + "\nTAP / R")
                                   : ("TIME UP   SCORE " + score + "   BEST " + best + "   (TAP / R)");
            banner.fontSize = portrait ? 34 : 40;
            hint.gameObject.SetActive(false);
        }
        else
        {
            banner.fontSize = 46;
            hint.gameObject.SetActive(true);
            hint.text = attract ? "DEMO — press a key / tap to play"
                                : (portrait ? "TILT — thread the blades to the GOAL"
                                            : "TILT the deck (arrows / drag / WASD) — thread the spinning blades to the green EXIT");
        }

        float barW = halfW * 1.3f;
        float barH = 0.28f * hudScale;
        float barY = halfH - pad * 3.0f;
        if (timeBarBG != null)
        {
            timeBarBG.localPosition = new Vector3(0f, barY, 6.15f);
            timeBarBG.localScale = new Vector3(barW + 0.14f, barH + 0.1f, 1f);
        }
        if (timeBarFill != null)
        {
            float f = Mathf.Clamp01(timeLeft / TIME_CAP);
            timeBarFill.localScale = new Vector3(Mathf.Max(0.001f, barW * f), barH, 1f);
            timeBarFill.localPosition = new Vector3(-barW * 0.5f + barW * f * 0.5f, barY, 6.14f);
            Color low = new Color(1f, 0.3f, 0.25f), ok = new Color(0.3f, 0.95f, 1f);
            timeFillMat.color = Color.Lerp(low, ok, Mathf.Clamp01((timeLeft - 3f) / 6f));
        }

        if (showDbg)
        {
            dbg.text = string.Format(
                "fps {0:0}\nstate {1}  attract {2}\ndeck {3} grid {4} rotors {5}\nbx {6:0.0} bz {7:0.0}\nvx {8:0.0} vz {9:0.0} sp {10:0.0}\npitch {11:0.0} roll {12:0.0}\ntilt {13:0.00},{14:0.00}\ntime {15:0.0} hitCd {16:0.00}\ncombo {17} mult {18:0.0}\ncells {19}/{20} chain {21} fever {22}",
                fps, state, attract, deck, gridN, rotors.Count, bx, bz, vx, vz,
                Mathf.Sqrt(vx * vx + vz * vz), pitch * Mathf.Rad2Deg, roll * Mathf.Rad2Deg,
                tiltTarget.x, tiltTarget.y, timeLeft, hitCd, comboC, mult,
                cellsGot, cellsOnDeck, cleanChain, fever);
        }
    }

    void Place(TextMesh t, Vector3 lp, int size)
    {
        t.transform.localPosition = lp;
        t.transform.localRotation = Quaternion.identity;
        t.fontSize = size;
        t.characterSize = 0.026f * hudScale;
    }
}
