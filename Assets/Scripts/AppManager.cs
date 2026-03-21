using UnityEngine;
using System.Collections;

/// <summary>
/// Auto-bootstraps on Play — no manual scene setup needed.
/// </summary>
[DefaultExecutionOrder(-100)]
public class AppManager : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void AutoBoot()
    {
        if (FindAnyObjectByType<AppManager>() != null) return;
        var go = new GameObject("AppManager");
        go.AddComponent<AppManager>();
        DontDestroyOnLoad(go);
    }

    private WallBuilder    wallBuilder;
    private CameraController camCtrl;
    private GridSystem     grid;
    private FreehandDrawer freehandDrawer;

    // App mode
    private enum Mode { Draw, Move, Sketch, Navigate }
    private Mode mode = Mode.Draw;

    // GUI
    private GUIStyle styleTitle, styleModeBtn, styleModeActive,
                     styleActionBtn, styleHint, styleDangerBtn, styleRoomLabel,
                     styleExportText, styleExportArea;
    private Texture2D texRoomBg;
    private Texture2D texBg, texAccent, texRed, texGray;
    private bool stylesReady = false;

    // Export panel
    private bool    showExport   = false;
    private string  exportText   = "";
    private Vector2 exportScroll = Vector2.zero;

    // Responsive sizes (set in Awake based on DPI)
    private float btnH;
    private float fontSize;
    private float padding;

    // Exposed so WallBuilder can skip taps that land on UI panels
    public static float UITopHeight    { get; private set; }
    public static float UIBottomHeight { get; private set; }

    // Proposal button blocking — updated every OnGUI frame
    public static bool ProposalButtonActive { get; private set; }
    public static Rect ProposalButtonRect   { get; private set; }  // IMGUI coords (Y from top)

    void Awake()
    {
        // Scale UI for screen density
        float dpi = Screen.dpi > 0 ? Screen.dpi : 160f;
        float scale = dpi / 160f;
        btnH    = Mathf.Clamp(scale * 56f, 44f, 80f);
        fontSize = Mathf.Clamp(scale * 16f, 14f, 24f);
        padding  = Mathf.Clamp(scale * 12f, 8f, 20f);

        SetupScene();
    }

    void SetupScene()
    {
        // Grid
        grid = new GameObject("Grid").AddComponent<GridSystem>();
        grid.gridSize = 0.5f;

        // Camera
        var camGO = Camera.main != null ? Camera.main.gameObject : CreateCamera();
        camCtrl = camGO.GetComponent<CameraController>() ?? camGO.AddComponent<CameraController>();
        camCtrl.SetTopDown(true); // start top-down for drawing

        // Floor
        if (GameObject.Find("Floor") == null)
        {
            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "Floor";
            floor.transform.localScale = Vector3.one * 20f;
            Destroy(floor.GetComponent<Collider>());
            var mat = new Material(LitShader());
            mat.color = new Color(0.88f, 0.88f, 0.86f);
            floor.GetComponent<Renderer>().material = mat;
        }

        CreateGridOverlay();

        // Light
        if (FindAnyObjectByType<Light>() == null)
        {
            var lg = new GameObject("Sun");
            var sun = lg.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.2f;
            sun.color = new Color(1f, 0.95f, 0.85f);
            lg.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
        }

        // WallBuilder
        wallBuilder = new GameObject("WallBuilder").AddComponent<WallBuilder>();
        wallBuilder.grid = grid;
        wallBuilder.wallHeight = 3f;
        wallBuilder.wallThickness = 0.2f;
        wallBuilder.wallMaterial    = MakeMaterial(new Color(0.92f, 0.87f, 0.78f));
        wallBuilder.previewMaterial = MakeMaterial(new Color(0.4f, 0.72f, 1f));
        wallBuilder.IsActive = true; // start in draw mode

        // FreehandDrawer (Sketch mode)
        var fdGO = new GameObject("FreehandDrawer");
        freehandDrawer = fdGO.AddComponent<FreehandDrawer>();
        freehandDrawer.SetCamera(Camera.main);
        freehandDrawer.GridSize  = grid.gridSize;
        freehandDrawer.onConvert = OnSketchConvert;
        freehandDrawer.enabled   = false;

        StartCoroutine(SetMarkerColor());

        ApplyMode(Mode.Draw);
    }

    IEnumerator SetMarkerColor()
    {
        yield return null;
        var m = GameObject.Find("StartMarker");
        if (m != null)
            m.GetComponent<Renderer>().material = MakeMaterial(new Color(1f, 0.85f, 0f));
    }

    void ApplyMode(Mode m)
    {
        // Leaving sketch mode — restore 3D walls before changing anything else
        if (mode == Mode.Sketch && m != Mode.Sketch)
            wallBuilder.SetSketchView(false);

        mode = m;
        wallBuilder.IsActive   = (m == Mode.Draw || m == Mode.Move);
        wallBuilder.IsMoveMode = (m == Mode.Move);
        if (m != Mode.Move)     wallBuilder.CancelMove();
        if (m == Mode.Navigate) wallBuilder.StopPlacing();

        // In Draw/Sketch/Move modes single-finger touch belongs to the drawing tools,
        // not to the camera — block camera pan so the map doesn't drift while drawing.
        if (camCtrl != null)
            camCtrl.BlockSingleTouch = (m == Mode.Draw || m == Mode.Sketch || m == Mode.Move);

        bool isSketch = (m == Mode.Sketch);
        if (freehandDrawer != null)
        {
            freehandDrawer.enabled = isSketch;
            if (!isSketch) freehandDrawer.ClearStrokes();
        }

        // Entering sketch mode — hide 3D walls, show flat lines
        if (isSketch)
            wallBuilder.SetSketchView(true);
    }

    void OnSketchConvert(System.Collections.Generic.List<(Vector3 from, Vector3 to)> walls)
    {
        foreach (var (from, to) in walls)
            wallBuilder.AddWall(from, to);

        ApplyMode(Mode.Navigate);
        camCtrl.SetTopDown(false);
        exportText   = wallBuilder.GetPointsExport();
        showExport   = true;
        exportScroll = Vector2.zero;
    }

    // -------------------------------------------------------------------------
    // IMGUI
    // -------------------------------------------------------------------------
    void OnGUI()
    {
        EnsureStyles();

        float sw = Screen.width;
        float sh = Screen.height;
        float p  = padding;

        // Safe area insets — handles Dynamic Island, notch, home indicator
        Rect  safe       = Screen.safeArea;
        float safeTop    = sh - safe.yMax;   // pixels from top of screen to safe area
        float safeBottom = safe.yMin;        // pixels from bottom of screen to safe area

        // ── Top bar ──────────────────────────────────────────────────────────
        float topBarH    = safeTop + btnH + p * 2f;
        float bottomBarH = safeBottom + btnH * 2f + p * 3f;
        // Publish panel heights in Input-space (Y from bottom) for WallBuilder
        UITopHeight    = topBarH;
        UIBottomHeight = bottomBarH;
        DrawPanel(new Rect(0, 0, sw, topBarH));

        // 4 mode buttons — shifted below safe area / Dynamic Island
        float btnY = safeTop + p;
        float btnW = (sw - p * 5f) / 4f;

        if (GUI.Button(new Rect(p, btnY, btnW, btnH),
                       "✏  Рисовать",
                       mode == Mode.Draw ? styleModeActive : styleModeBtn))
        {
            ApplyMode(Mode.Draw);
            camCtrl.SetTopDown(true);
            showExport = false;
        }

        if (GUI.Button(new Rect(p * 2f + btnW, btnY, btnW, btnH),
                       "↔  Переместить",
                       mode == Mode.Move ? styleModeActive : styleModeBtn))
        {
            ApplyMode(Mode.Move);
            camCtrl.SetTopDown(true);
            showExport = false;
        }

        if (GUI.Button(new Rect(p * 3f + btnW * 2f, btnY, btnW, btnH),
                       "✍  Эскиз",
                       mode == Mode.Sketch ? styleModeActive : styleModeBtn))
        {
            ApplyMode(Mode.Sketch);
            camCtrl.SetTopDown(true);
            showExport = false;
        }

        if (GUI.Button(new Rect(p * 4f + btnW * 3f, btnY, btnW, btnH),
                       "🔭  Осмотр",
                       mode == Mode.Navigate ? styleModeActive : styleModeBtn))
        {
            ApplyMode(Mode.Navigate);
            exportText   = wallBuilder.GetPointsExport();
            showExport   = true;
            exportScroll = Vector2.zero;
        }

        // Convert button — visible only in Sketch mode when strokes exist
        if (mode == Mode.Sketch && freehandDrawer != null && freehandDrawer.StrokeCount > 0)
        {
            float cvW = sw * 0.55f;
            float cvH = btnH * 1.1f;
            float cvX = (sw - cvW) * 0.5f;
            float cvY = topBarH + p;
            if (GUI.Button(new Rect(cvX, cvY, cvW, cvH), "⚙  Конвертировать в 3D", styleModeActive))
                freehandDrawer.RequestConvert();
        }

        // ── Bottom bar ───────────────────────────────────────────────────────
        DrawPanel(new Rect(0, sh - bottomBarH, sw, bottomBarH));

        float y1 = sh - bottomBarH + p;
        float y2 = y1 + btnH + p;

        // View toggle
        float vBtnW = (sw - p * 3f) / 2f;

        bool td = camCtrl.IsTopDown;
        if (GUI.Button(new Rect(p, y1, vBtnW, btnH),
                       "📐  Вид сверху",
                       td ? styleModeActive : styleModeBtn))
        {
            camCtrl.SetTopDown(true);
        }
        if (GUI.Button(new Rect(p * 2f + vBtnW, y1, vBtnW, btnH),
                       "🏠  3D",
                       !td ? styleModeActive : styleModeBtn))
        {
            camCtrl.SetTopDown(false);
        }

        // Undo + Clear  (room count badge in Undo button)
        int   roomCount = wallBuilder.RoomDetector.Rooms.Count;
        string roomBadge = roomCount > 0 ? $"  🏠{roomCount}" : "";
        float aBtnW = (sw - p * 3f) / 2f;
        if (mode == Mode.Sketch)
        {
            int strokeCount = freehandDrawer != null ? freehandDrawer.StrokeCount : 0;
            if (GUI.Button(new Rect(p, y2, aBtnW, btnH),
                           $"↩  Отменить линию  ({strokeCount})",
                           styleActionBtn))
            {
                freehandDrawer?.UndoLastStroke();
            }
        }
        else
        {
            if (GUI.Button(new Rect(p, y2, aBtnW, btnH),
                           $"↩  Отменить  ({wallBuilder.WallCount}){roomBadge}",
                           styleActionBtn))
            {
                wallBuilder.Undo();
            }
        }

        if (GUI.Button(new Rect(p * 2f + aBtnW, y2, aBtnW, btnH),
                       "🗑  Очистить всё",
                       styleDangerBtn))
        {
            wallBuilder.Clear();
        }

        // ── Room-completion proposal button ──────────────────────────────────
        ProposalButtonActive = false;
        if (mode == Mode.Draw && wallBuilder.HasProposal)
        {
            float propW = Mathf.Min(sw * 0.55f, 320f);
            float propH = btnH * 1.1f;

            // Project the ghost-wall center from world space to screen space,
            // then convert from Input coords (Y=0 bottom) to IMGUI coords (Y=0 top).
            Vector3 worldCenter = wallBuilder.PropWorldCenter;
            Vector3 screenPt    = Camera.main.WorldToScreenPoint(worldCenter);
            float   guiX        = screenPt.x - propW * 0.5f;
            float   guiY        = sh - screenPt.y - propH * 0.5f;  // flip Y

            // Keep the button inside the drawable area
            guiX = Mathf.Clamp(guiX, p, sw - propW - p);
            guiY = Mathf.Clamp(guiY, topBarH + p, sh - bottomBarH - propH - p);

            var propRect = new Rect(guiX, guiY, propW, propH);
            ProposalButtonActive = true;
            ProposalButtonRect   = propRect;

            if (GUI.Button(propRect, "➕  Добавить стены", styleModeActive))
                wallBuilder.AcceptProposal();
        }

        // ── Room labels (world-space projected) ──────────────────────────────
        DrawRoomLabels();

        // ── Export panel ─────────────────────────────────────────────────────
        if (showExport)
            DrawExportPanel(sw, sh, topBarH, bottomBarH, p);

        // ── Hint label ───────────────────────────────────────────────────────
        if (mode == Mode.Draw)
        {
            if (camCtrl.IsTopDown)
            {
                // Orthogonal lock toggle — small button top-right of hint area
                bool ortho   = wallBuilder.OrthogonalLock;
                float oBtnW  = btnH * 2.4f;
                float oBtnH  = btnH * 0.72f;
                float oBtnX  = sw - oBtnW - p;
                float oBtnY  = topBarH + p * 0.5f;
                if (GUI.Button(new Rect(oBtnX, oBtnY, oBtnW, oBtnH),
                               ortho ? "📐 Орто ✓" : "📐 Орто",
                               ortho ? styleModeActive : styleModeBtn))
                    wallBuilder.OrthogonalLock = !ortho;

                // Real-time wall length while dragging
                float len = wallBuilder.PreviewLength;
                string lengthStr = len > 0.05f ? $"  {len:F2} м" : "";

                bool closing = wallBuilder.IsClosingSnap;
                string snapHint = closing
                    ? "🟢 Замкнуть контур!"
                    : wallBuilder.LastSnap switch
                    {
                        WallBuilder.SnapType.Endpoint  => "🟢 Привязка к точке стены",
                        WallBuilder.SnapType.Alignment => "🔵 Привязка к линии стены",
                        WallBuilder.SnapType.Angle     => ortho ? "🟡 Привязка к углу 90°" : "🟡 Привязка к углу 45°",
                        _                              => "⚪ Сетка 0.5 м",
                    };

                GUI.Label(new Rect(p, topBarH + p, sw - oBtnW - p * 3f, 60f),
                          $"Зажмите и тяните — нарисовать стену.{lengthStr}  {snapHint}",
                          styleHint);
            }
            else
            {
                GUI.Label(new Rect(p, topBarH + p, sw - p * 2f, 60f),
                          "Переключитесь в вид сверху для рисования.", styleHint);
            }
        }
        else if (mode == Mode.Move)
        {
            string hint = camCtrl.IsTopDown
                ? "Зажмите стену и перетащите.  Соседние стены подтянутся."
                : "Переключитесь в вид сверху для перемещения.";
            GUI.Label(new Rect(p, topBarH + p, sw - p * 2f, 60f), hint, styleHint);
        }
        else if (mode == Mode.Sketch)
        {
            int sc = freehandDrawer != null ? freehandDrawer.StrokeCount : 0;
            string hint = sc == 0
                ? "Рисуйте план квартиры пальцем.  Несколько штрихов — отдельные стены."
                : $"Штрихов: {sc}.  Нажмите «Конвертировать в 3D».";
            // Push label below convert button when it's showing
            float hintY = sc > 0 ? topBarH + btnH * 1.1f + p * 2.5f : topBarH + p;
            GUI.Label(new Rect(p, hintY, sw - p * 2f, 60f), hint, styleHint);
        }
        else
        {
            string hint = camCtrl.IsTopDown
                ? "1 палец — панорама.  Щипок — зум."
                : "1 палец — поворот.  2 пальца — зум/панорама.";
            GUI.Label(new Rect(p, topBarH + p, sw - p * 2f, 50f), hint, styleHint);
        }
    }

    void DrawExportPanel(float sw, float sh, float topH, float botH, float p)
    {
        float panelX = p;
        float panelY = topH + p * 2f;
        float panelW = sw - p * 2f;
        float panelH = sh - topH - botH - p * 4f;

        // Background
        GUI.color = new Color(0.05f, 0.08f, 0.14f, 0.97f);
        GUI.DrawTexture(new Rect(panelX, panelY, panelW, panelH), texBg);
        GUI.color = Color.white;

        float innerP = p;
        float titleH = btnH * 0.7f;

        // Title
        GUI.Label(new Rect(panelX + innerP, panelY + innerP, panelW - btnH - innerP * 2f, titleH),
                  "📋  Результат построения", styleTitle);

        // Close button
        if (GUI.Button(new Rect(panelX + panelW - btnH - innerP, panelY + innerP, btnH, titleH),
                       "✕", styleActionBtn))
        {
            showExport = false;
        }

        // Copy button
        float copyY = panelY + innerP + titleH + innerP * 0.5f;
        float copyH = btnH * 0.75f;
        if (GUI.Button(new Rect(panelX + innerP, copyY, panelW - innerP * 2f, copyH),
                       "📋  Копировать в буфер", styleActionBtn))
        {
            GUIUtility.systemCopyBuffer = exportText;
        }

        // Scrollable text area
        float textY = copyY + copyH + innerP * 0.5f;
        float textH = panelY + panelH - textY - innerP;
        var scrollRect  = new Rect(panelX + innerP, textY, panelW - innerP * 2f, textH);
        var contentRect = new Rect(0, 0, panelW - innerP * 2f - 20f,
                                   styleExportText.CalcHeight(new GUIContent(exportText),
                                                              panelW - innerP * 2f - 20f));
        exportScroll = GUI.BeginScrollView(scrollRect, exportScroll, contentRect);
        GUI.Label(new Rect(0, 0, contentRect.width, contentRect.height), exportText, styleExportText);
        GUI.EndScrollView();
    }

    void DrawRoomLabels()
    {
        var rooms = wallBuilder.RoomDetector.Rooms;
        if (rooms.Count == 0) return;

        var cam = Camera.main;
        if (cam == null) return;

        for (int i = 0; i < rooms.Count; i++)
        {
            var room = rooms[i];
            // Project room center (XZ plane) to screen
            var worldPos  = new Vector3(room.center.x, 0.05f, room.center.y);
            var screenPos = cam.WorldToScreenPoint(worldPos);
            if (screenPos.z <= 0) continue;  // behind camera

            // Convert to GUI coords (Y flipped)
            float gx = screenPos.x;
            float gy = Screen.height - screenPos.y;

            const float lw = 130f, lh = 44f;
            var labelRect = new Rect(gx - lw * 0.5f, gy - lh * 0.5f, lw, lh);

            // Background
            GUI.color = new Color(0f, 0f, 0f, 0.70f);
            GUI.DrawTexture(labelRect, texRoomBg);
            GUI.color = Color.white;

            string text = $"Комната {i + 1}\n{room.areaSqM:F1} м²";
            GUI.Label(labelRect, text, styleRoomLabel);
        }
    }

    void DrawPanel(Rect r)
    {
        GUI.color = new Color(0f, 0f, 0f, 0.82f);
        GUI.DrawTexture(r, texBg);
        GUI.color = Color.white;
    }

    void EnsureStyles()
    {
        if (stylesReady) return;
        stylesReady = true;

        texBg     = MakeTex(new Color(0.08f, 0.08f, 0.10f));
        texAccent = MakeTex(new Color(0.22f, 0.50f, 0.92f));
        texRed    = MakeTex(new Color(0.70f, 0.18f, 0.18f));
        texGray   = MakeTex(new Color(0.22f, 0.22f, 0.26f));
        texRoomBg = MakeTex(new Color(0.05f, 0.10f, 0.20f));

        int fs = Mathf.RoundToInt(fontSize);

        styleModeBtn = new GUIStyle(GUI.skin.button)
        {
            fontSize = fs,
            fontStyle = FontStyle.Bold,
            normal  = { textColor = new Color(0.8f, 0.8f, 0.8f), background = texGray },
            hover   = { textColor = Color.white, background = texGray },
            active  = { textColor = Color.white, background = texAccent },
        };

        styleModeActive = new GUIStyle(styleModeBtn)
        {
            normal = { textColor = Color.white, background = texAccent },
        };

        styleActionBtn = new GUIStyle(styleModeBtn)
        {
            normal = { textColor = Color.white, background = texGray },
        };

        styleDangerBtn = new GUIStyle(styleModeBtn)
        {
            normal = { textColor = Color.white, background = texRed },
        };

        styleTitle = new GUIStyle(GUI.skin.label)
        {
            fontSize  = fs + 2,
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter,
            normal    = { textColor = Color.white }
        };

        styleHint = new GUIStyle(GUI.skin.label)
        {
            fontSize  = Mathf.RoundToInt(fontSize * 0.85f),
            wordWrap  = true,
            alignment = TextAnchor.MiddleCenter,
            normal    = { textColor = new Color(0.75f, 0.80f, 0.88f) }
        };

        styleRoomLabel = new GUIStyle(GUI.skin.label)
        {
            fontSize  = Mathf.RoundToInt(fontSize * 0.82f),
            fontStyle = FontStyle.Bold,
            alignment = TextAnchor.MiddleCenter,
            wordWrap  = true,
            normal    = { textColor = new Color(0.85f, 0.95f, 1.00f) }
        };

        styleExportText = new GUIStyle(GUI.skin.label)
        {
            fontSize  = Mathf.RoundToInt(fontSize * 0.80f),
            fontStyle = FontStyle.Normal,
            alignment = TextAnchor.UpperLeft,
            wordWrap  = false,
            normal    = { textColor = new Color(0.85f, 0.95f, 0.80f) }
        };
    }

    // -------------------------------------------------------------------------
    // Scene helpers
    // -------------------------------------------------------------------------
    void CreateGridOverlay()
    {
        int cellPx = 64;
        var tex = new Texture2D(cellPx, cellPx, TextureFormat.RGBA32, false);
        var px  = new Color32[cellPx * cellPx];
        Color32 line = new Color32(100, 100, 100, 70);
        Color32 fill = new Color32(0, 0, 0, 0);
        for (int y = 0; y < cellPx; y++)
            for (int x = 0; x < cellPx; x++)
                px[y * cellPx + x] = (x < 1 || y < 1) ? line : fill;
        tex.SetPixels32(px);
        tex.Apply();
        tex.wrapMode = TextureWrapMode.Repeat;

        var gp = GameObject.CreatePrimitive(PrimitiveType.Plane);
        gp.name = "GridOverlay";
        gp.transform.localScale = Vector3.one * 20f;
        gp.transform.position   = new Vector3(0, 0.002f, 0);
        Destroy(gp.GetComponent<Collider>());

        Shader sh = Shader.Find("Universal Render Pipeline/Unlit")
                 ?? Shader.Find("Unlit/Transparent")
                 ?? Shader.Find("Sprites/Default");
        var mat = new Material(sh);
        mat.mainTexture      = tex;
        mat.mainTextureScale = new Vector2(400f, 400f);
        mat.SetFloat("_Surface", 1f);
        mat.SetInt("_SrcBlend", 5);
        mat.SetInt("_DstBlend", 10);
        mat.SetInt("_ZWrite", 0);
        mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        mat.renderQueue = 3000;
        gp.GetComponent<Renderer>().material = mat;
    }

    GameObject CreateCamera()
    {
        var go = new GameObject("Main Camera");
        go.tag = "MainCamera";
        var cam = go.AddComponent<Camera>();
        cam.clearFlags      = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.18f, 0.22f, 0.28f);
        return go;
    }

    Shader LitShader() =>
        Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");

    Material MakeMaterial(Color c)
    {
        var m = new Material(LitShader());
        m.color = c;
        return m;
    }

    Texture2D MakeTex(Color c)
    {
        var t = new Texture2D(2, 2);
        t.SetPixels(new[] { c, c, c, c });
        t.Apply();
        return t;
    }
}
