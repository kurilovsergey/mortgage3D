using System.Collections.Generic;
using UnityEngine;

public class WallBuilder : MonoBehaviour
{
    [Header("Wall Settings")]
    public float wallHeight    = 3f;
    public float wallThickness = 0.2f;

    [Header("Snapping")]
    public float angleSnapDeg     = 45f;
    public float endpointSnapDist = 0.8f;
    public float alignSnapDist    = 0.4f;  // perpendicular distance to trigger guide-line snap
    public float guideLineLength  = 25f;   // how far guide lines extend

    [Header("Materials")]
    public Material wallMaterial;
    public Material previewMaterial;

    [Header("References")]
    public GridSystem grid;

    public bool IsActive   { get; set; } = false;
    public bool IsMoveMode { get; set; } = false;

    /// When true, walls snap only to 0°/90° (no 45° diagonals).
    public bool OrthogonalLock { get; set; } = false;

    // ── room detection ────────────────────────────────────────────────────────
    public RoomDetector RoomDetector { get; } = new();

    // ── snap type ─────────────────────────────────────────────────────────────
    public enum SnapType { Grid, Angle, Endpoint, Alignment }
    public SnapType LastSnap { get; private set; } = SnapType.Grid;

    // Preview wall length exposed so AppManager can show it in the UI.
    public float PreviewLength { get; private set; } = 0f;

    // True when the current end-point is snapping to an existing endpoint
    // (i.e. the user is about to close / connect the contour).
    public bool IsClosingSnap { get; private set; } = false;

    // ── state ─────────────────────────────────────────────────────────────────
    private bool    placing    = false;
    private Vector3 startPoint;

    private GameObject previewWall;
    private GameObject startMarker;
    private GameObject snapIndicator;

    private readonly List<GameObject> walls      = new();
    private readonly List<Vector3>    snapPoints = new();

    // Each wall contributes 4 guide axes: (fwd, right) × (endpointA, endpointB)
    private struct GuideAxis { public Vector3 origin, dir; }
    private readonly List<GuideAxis> guideAxes = new();

    // The axis direction that was last used for alignment snap (used for guide highlight)
    private Vector3 lastAlignSnapDir = Vector3.zero;

    // LineRenderers for guide lines (pooled)
    private readonly List<LineRenderer> guideLinePool = new();
    private Material guideLineMat;

    // Sketch-view overlay lines (shown instead of 3D walls in Sketch mode)
    private readonly List<LineRenderer> _sketchLines = new();
    private Material _sketchLineMat;
    private bool     _sketchView = false;

    // ── room completion proposal ───────────────────────────────────────────────
    public bool HasProposal { get; private set; } = false;

    // Exposed so AppManager can project button to world space
    public Vector3 PropWorldCenter { get; private set; }

    private Vector3    _propF1, _propT1;   // first proposed wall
    private Vector3    _propF2, _propT2;   // second proposed wall (L-shape only)
    private bool       _propHasSecond;
    private GameObject _propGhostA;
    private GameObject _propGhostB;
    private Material   _propMat;

    // Room floor meshes
    private readonly List<GameObject> roomFloors = new();
    private static readonly Color[] RoomColors =
    {
        new(0.55f, 0.80f, 0.90f), // light blue
        new(0.60f, 0.85f, 0.65f), // light green
        new(1.00f, 0.85f, 0.50f), // light yellow
        new(0.95f, 0.65f, 0.60f), // light salmon
        new(0.80f, 0.65f, 0.90f), // light purple
        new(0.60f, 0.90f, 0.85f), // light cyan
        new(1.00f, 0.75f, 0.55f), // light orange
        new(0.75f, 0.90f, 0.60f), // light lime
    };

    private Camera cam;

    // ── move mode state ───────────────────────────────────────────────────────
    private bool     moveDragging    = false;
    private int      moveDragIdx     = -1;
    private Vector3  moveDragGrab;
    private Vector3  moveDragFromStart;
    private Vector3  moveDragToStart;
    private Material moveDragOrigMat;

    // Снимок соединений на момент начала drag — не обновляется каждый кадр
    private struct ConnectedWallState
    {
        public int     wallIdx;
        public Vector3 origFrom, origTo;
        public bool    fromToMovedFrom, fromToMovedTo;
        public bool    toToMovedFrom,   toToMovedTo;
    }
    private readonly List<ConnectedWallState> moveConnections = new();

    // ── lifecycle ─────────────────────────────────────────────────────────────
    void Awake()
    {
        cam = Camera.main;
        CreateMarkers();
        InitGuideLineMaterial();
    }

    void Update()
    {
        // Pulse the proposal ghost walls regardless of IsActive
        if (HasProposal && _propMat != null)
        {
            float t = 0.45f + 0.55f * Mathf.Abs(Mathf.Sin(Time.time * 3.5f));
            _propMat.color = Color.Lerp(new Color(0.15f, 0.55f, 1f), new Color(0.55f, 0.90f, 1f), t);
        }

        if (!IsActive)
        {
            CancelMove();
            SetGuideLineCount(0);
            return;
        }

        if (IsMoveMode)
        {
            HidePreview();
            HideMarkers();
            SetGuideLineCount(0);
            UpdateMoveInput();
        }
        else
        {
#if (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
            UpdateMobileInput();
#else
            UpdateDesktopInput();
#endif
        }

        if (Input.GetKey(KeyCode.LeftControl) && Input.GetKeyDown(KeyCode.Z))
            Undo();
    }

    // ── mobile: зажал → тянешь → отпустил = одна стена ──────────────────────
    void UpdateMobileInput()
    {
        if (Input.touchCount == 0)
        {
            if (!placing)
            {
                HidePreview();
                HideMarkers();
                SetGuideLineCount(0);
            }
            return;
        }

        Touch touch = Input.GetTouch(0);

        Vector3 touchRaw     = GetGroundPoint(touch.position);
        Vector3 touchSnapped = SmartSnap(touchRaw, placing ? startPoint : (Vector3?)null,
                                         out SnapType snapType);
        LastSnap = snapType;

        // Начало касания — ставим начальную точку
        if (touch.phase == TouchPhase.Began)
        {
            if (IsOverUIPanel(touch.position)) return;
            startPoint = touchSnapped;
            placing    = true;
            ClearProposal();
            MoveStartMarker(startPoint);
        }

        if (!placing) return;

        UpdateSnapIndicator(touchSnapped, snapType);
        UpdatePreview(startPoint, touchSnapped);
        UpdateGuideLines(touchRaw, snapType);

        // Конец касания — создаём стену если протянули достаточно
        if (touch.phase == TouchPhase.Ended || touch.phase == TouchPhase.Canceled)
        {
            float minDist = grid != null ? grid.gridSize * 0.4f : 0.1f;
            if (touch.phase == TouchPhase.Ended &&
                Vector3.Distance(startPoint, touchSnapped) >= minDist)
            {
                FinalizeWall(startPoint, touchSnapped);
            }

            placing = false;
            HidePreview();
            HideMarkers();
            SetGuideLineCount(0);
        }
    }

    // ── desktop: зажал мышь → тянешь → отпустил = одна стена ───────────────
    void UpdateDesktopInput()
    {
        Vector2 mouseScreen  = Input.mousePosition;
        Vector3 mouseRaw     = GetGroundPoint(mouseScreen);
        Vector3 mouseSnapped = SmartSnap(mouseRaw, placing ? startPoint : (Vector3?)null,
                                         out SnapType snapType);
        LastSnap = snapType;

        // Нажали кнопку мыши — ставим начальную точку
        if (Input.GetMouseButtonDown(0))
        {
            if (!IsOverUIPanel(mouseScreen))
            {
                startPoint = mouseSnapped;
                placing    = true;
                ClearProposal();
                MoveStartMarker(startPoint);
            }
        }

        if (!placing)
        {
            HidePreview();
            startMarker.SetActive(false);
            SetGuideLineCount(0);
            return;
        }

        UpdateSnapIndicator(mouseSnapped, snapType);
        UpdatePreview(startPoint, mouseSnapped);
        UpdateGuideLines(mouseRaw, snapType);

        // Отпустили кнопку — создаём стену если протянули достаточно
        if (Input.GetMouseButtonUp(0))
        {
            float minDist = grid != null ? grid.gridSize * 0.4f : 0.1f;
            if (Vector3.Distance(startPoint, mouseSnapped) >= minDist)
                FinalizeWall(startPoint, mouseSnapped);

            placing = false;
            HidePreview();
            HideMarkers();
            SetGuideLineCount(0);
        }
    }

    // ── move mode: зажал стену → тянешь → отпустил ───────────────────────────
    void UpdateMoveInput()
    {
        bool pressDown, pressUp;
        Vector2 screenPos;

#if (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
        if (Input.touchCount == 0) return;
        Touch touch = Input.GetTouch(0);
        screenPos = touch.position;
        pressDown = touch.phase == TouchPhase.Began;
        pressUp   = touch.phase == TouchPhase.Ended || touch.phase == TouchPhase.Canceled;
#else
        screenPos = Input.mousePosition;
        pressDown = Input.GetMouseButtonDown(0);
        pressUp   = Input.GetMouseButtonUp(0);
#endif

        if (IsOverUIPanel(screenPos)) { if (pressDown) CancelMove(); return; }

        Vector3 groundPos = GetGroundPoint(screenPos);

        if (pressDown)
        {
            int idx = FindNearestWall(groundPos);
            if (idx >= 0) StartWallDrag(idx, groundPos);
            else          CancelMove();
        }

        if (moveDragging)
        {
            DragWall(groundPos);
            if (pressUp) FinalizeWallDrag();
        }
    }

    // ── snapping ──────────────────────────────────────────────────────────────

    Vector3 SmartSnap(Vector3 raw, Vector3? fromPoint, out SnapType snapType)
    {
        // 1. Endpoint snap (highest priority).
        // Use a larger radius when placing so users can close rooms more easily.
        float   epRadius = placing ? endpointSnapDist * 1.6f : endpointSnapDist;
        float   bestEP   = epRadius;
        Vector3 epResult = Vector3.zero;
        bool    foundEP  = false;
        foreach (var sp in snapPoints)
        {
            float d = Vector3.Distance(raw, sp);
            if (d < bestEP) { bestEP = d; epResult = sp; foundEP = true; }
        }
        if (foundEP)
        {
            // IsClosingSnap = true when the snapped endpoint is different from startPoint
            // (i.e. user is connecting to an existing wall, potentially closing a room).
            IsClosingSnap = fromPoint.HasValue &&
                            Vector3.Distance(epResult, fromPoint.Value) > 0.05f;
            snapType = SnapType.Endpoint;
            return epResult;
        }
        IsClosingSnap = false;

        // 2. Alignment snap (guide-line axes)
        if (TryAlignSnap(raw, fromPoint, out Vector3 alignResult))
        {
            snapType = SnapType.Alignment;
            return alignResult;
        }

        // 3. Grid snap
        Vector3 gridSnapped = grid != null ? grid.Snap(raw) : raw;

        // 4. Angle snap (only while placing, locks wall direction to 45° multiples)
        if (fromPoint.HasValue)
        {
            Vector3 angleSnapped = AngleSnap(fromPoint.Value, gridSnapped);
            float   drift        = Vector3.Distance(gridSnapped, angleSnapped);
            if (drift < (grid != null ? grid.gridSize * 1.5f : 1f))
            {
                snapType = SnapType.Angle;
                return angleSnapped;
            }
        }

        snapType = SnapType.Grid;
        return gridSnapped;
    }

    // Project raw onto the nearest guide axis; accept if perp-distance < alignSnapDist.
    // When fromPoint is provided (wall is being drawn), only consider axes aligned with
    // the current drawing direction — prevents perpendicular guides from pulling the
    // end-point off the intended axis and making parallel walls uneven.
    bool TryAlignSnap(Vector3 raw, Vector3? fromPoint, out Vector3 result)
    {
        float   best  = alignSnapDist;
        result = Vector3.zero;
        bool found = false;
        lastAlignSnapDir = Vector3.zero;

        // Compute drawing direction for directional filtering
        Vector3 drawDir = Vector3.zero;
        bool    hasDrawDir = false;
        if (fromPoint.HasValue)
        {
            Vector3 d = raw - fromPoint.Value;
            d.y = 0f;
            if (d.magnitude > 0.3f) { drawDir = d.normalized; hasDrawDir = true; }
        }

        foreach (var axis in guideAxes)
        {
            // When we have a drawing direction, skip axes not aligned with it (dot < 0.7 ≈ 45°)
            if (hasDrawDir && Mathf.Abs(Vector3.Dot(drawDir, axis.dir)) < 0.7f)
                continue;

            // Perpendicular distance from raw to the infinite line
            Vector3 toRaw = raw - axis.origin;
            float   proj  = Vector3.Dot(toRaw, axis.dir);
            Vector3 foot  = axis.origin + axis.dir * proj; // closest point on line
            float   perp  = Vector3.Distance(raw, foot);

            if (perp < best)
            {
                best   = perp;
                // Snap to foot but keep grid-snapping along the axis direction
                float gridStep = grid != null ? grid.gridSize : 0.5f;
                float snappedProj = Mathf.Round(proj / gridStep) * gridStep;
                result = axis.origin + axis.dir * snappedProj;
                result.y = 0f;
                lastAlignSnapDir = axis.dir;
                found  = true;
            }
        }
        return found;
    }

    Vector3 AngleSnap(Vector3 from, Vector3 raw)
    {
        Vector3 dir = raw - from;
        float   len = new Vector2(dir.x, dir.z).magnitude;
        if (len < 0.01f) return raw;
        float angle    = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
        float step     = OrthogonalLock ? 90f : angleSnapDeg;
        float snapped  = Mathf.Round(angle / step) * step;
        float rad      = snapped * Mathf.Deg2Rad;
        return from + new Vector3(Mathf.Sin(rad), 0f, Mathf.Cos(rad)) * len;
    }

    void RegisterEndpoint(Vector3 p)
    {
        foreach (var s in snapPoints)
            if (Vector3.Distance(s, p) < 0.01f) return;
        snapPoints.Add(p);
    }

    void AddGuideAxes(Vector3 from, Vector3 to)
    {
        Vector3 fwd   = (to - from).normalized;
        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

        // For each endpoint, add an axis along the wall and one perpendicular
        foreach (var origin in new[] { from, to })
        {
            // Only add if no existing axis is already at this origin+direction (avoid duplicates)
            AddGuideAxisUnique(origin, fwd);
            AddGuideAxisUnique(origin, right);
        }
    }

    void AddGuideAxisUnique(Vector3 origin, Vector3 dir)
    {
        foreach (var a in guideAxes)
        {
            if (Vector3.Distance(a.origin, origin) < 0.01f &&
                (Vector3.Dot(a.dir, dir) > 0.999f || Vector3.Dot(a.dir, dir) < -0.999f))
                return; // already exists
        }
        guideAxes.Add(new GuideAxis { origin = origin, dir = dir });
    }

    void RemoveGuideAxesForWall(int wallIdx)
    {
        // Rebuild from remaining walls
        guideAxes.Clear();
        for (int i = 0; i < walls.Count; i++)
        {
            if (i == wallIdx) continue;
            var w  = walls[i];
            var wt = w.transform;
            float hl  = wt.localScale.z * 0.5f;
            Vector3 a = wt.position - wt.forward * hl;
            Vector3 b = wt.position + wt.forward * hl;
            a.y = b.y = 0f;
            AddGuideAxes(a, b);
        }
    }

    // ── guide line rendering ──────────────────────────────────────────────────

    void InitGuideLineMaterial()
    {
        // Build a 1-D dash texture: 8px on, 8px off, repeated
        var tex = new Texture2D(16, 1, TextureFormat.RGBA32, false);
        for (int x = 0; x < 16; x++)
            tex.SetPixel(x, 0, x < 8 ? Color.white : Color.clear);
        tex.Apply();
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Point;

        // Try shaders in order of preference for URP / built-in
        Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit")
                 ?? Shader.Find("Sprites/Default")
                 ?? Shader.Find("Unlit/Transparent");

        guideLineMat = new Material(sh);
        guideLineMat.mainTexture = tex;
        guideLineMat.color = Color.white;
    }

    LineRenderer GetPooledLine(int idx)
    {
        while (guideLinePool.Count <= idx)
        {
            var go = new GameObject("GuideLine");
            var lr = go.AddComponent<LineRenderer>();
            lr.material        = guideLineMat;
            lr.positionCount   = 2;
            lr.useWorldSpace   = true;
            lr.textureMode     = LineTextureMode.Tile;
            lr.numCapVertices  = 0;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows  = false;
            guideLinePool.Add(lr);
        }
        guideLinePool[idx].gameObject.SetActive(true);
        return guideLinePool[idx];
    }

    void SetGuideLineCount(int count)
    {
        for (int i = count; i < guideLinePool.Count; i++)
            guideLinePool[i].gameObject.SetActive(false);
    }

    void UpdateGuideLines(Vector3 hoverRaw, SnapType activeSnap)
    {
        if (!placing || guideAxes.Count == 0)
        {
            SetGuideLineCount(0);
            return;
        }

        int lineIdx = 0;

        foreach (var axis in guideAxes)
        {
            // Only draw guide if hover is roughly "near" this axis (avoid clutter)
            Vector3 toRaw = hoverRaw - axis.origin;
            float   perp  = Vector3.Distance(toRaw,
                                Vector3.Project(toRaw, axis.dir));
            if (perp > 8f) continue; // too far sideways — skip

            Vector3 start = (axis.origin - axis.dir * guideLineLength);
            Vector3 end   = (axis.origin + axis.dir * guideLineLength);
            start.y = end.y = 0.03f; // float above floor

            // Highlight any axis the cursor is close to — this shows "equal length" hints
            // for perpendicular axes (e.g. matching Wall 1 length while drawing Wall 3)
            // even when the directional filter prevents them from being the active snap.
            bool isActive = perp < alignSnapDist;

            var lr = GetPooledLine(lineIdx++);

            lr.SetPosition(0, start);
            lr.SetPosition(1, end);

            float width = isActive ? 0.10f : 0.06f;
            lr.startWidth = lr.endWidth = width;

            Color c = isActive
                ? new Color(0.25f, 0.80f, 1.00f, 0.95f)   // bright cyan when snapping
                : new Color(0.55f, 0.65f, 0.90f, 0.70f);  // gray-blue otherwise

            lr.startColor = lr.endColor = c;

            // Tile the dash texture along the line length
            float lineLen = guideLineLength * 2f;
            lr.material.mainTextureScale = new Vector2(lineLen / 2f, 1f);
        }

        SetGuideLineCount(lineIdx);
    }

    // ── preview & markers ─────────────────────────────────────────────────────

    void UpdatePreview(Vector3 from, Vector3 to)
    {
        if (previewWall == null)
        {
            previewWall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            previewWall.name = "WallPreview";
            Destroy(previewWall.GetComponent<Collider>());
            if (previewMaterial != null)
                previewWall.GetComponent<Renderer>().material = previewMaterial;
        }
        float dist = Vector3.Distance(from, to);
        PreviewLength = dist;
        if (dist < 0.05f) { previewWall.SetActive(false); return; }
        previewWall.SetActive(true);
        ApplyWallTransform(previewWall.transform, from, to);
    }

    void HidePreview() { if (previewWall != null) previewWall.SetActive(false); }

    void UpdateSnapIndicator(Vector3 pos, SnapType snapType)
    {
        snapIndicator.SetActive(true);
        snapIndicator.transform.position = pos + Vector3.up * 0.02f;

        Color c;
        float size;
        if (IsClosingSnap)
        {
            // Bright pulsing green ring — user is about to close / connect the room.
            float pulse = 0.5f + 0.5f * Mathf.Sin(Time.time * 8f);
            c    = Color.Lerp(new Color(0.0f, 1.0f, 0.4f), new Color(0.6f, 1.0f, 0.2f), pulse);
            size = 0.55f;
        }
        else
        {
            c = snapType switch
            {
                SnapType.Endpoint  => new Color(0.1f, 0.9f, 0.3f),
                SnapType.Angle     => new Color(1.0f, 0.8f, 0.1f),
                SnapType.Alignment => new Color(0.2f, 0.8f, 1.0f),
                _                  => new Color(0.9f, 0.9f, 0.9f),
            };
            size = (snapType == SnapType.Endpoint || snapType == SnapType.Alignment) ? 0.35f : 0.22f;
        }
        snapIndicator.transform.localScale = new Vector3(size, 0.04f, size);
        snapIndicator.GetComponent<Renderer>().material.color = c;
    }

    void HideMarkers()
    {
        startMarker.SetActive(false);
        snapIndicator.SetActive(false);
        IsClosingSnap = false;
        PreviewLength = 0f;
    }

    void MoveStartMarker(Vector3 pos)
    {
        startMarker.SetActive(true);
        startMarker.transform.position = pos + Vector3.up * 0.15f;
    }

    void CreateMarkers()
    {
        startMarker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        startMarker.name = "StartMarker";
        startMarker.transform.localScale = Vector3.one * 0.3f;
        Destroy(startMarker.GetComponent<Collider>());
        startMarker.GetComponent<Renderer>().material = QuickMat(new Color(1f, 0.85f, 0f));
        startMarker.SetActive(false);

        snapIndicator = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        snapIndicator.name = "SnapIndicator";
        snapIndicator.transform.localScale = new Vector3(0.22f, 0.04f, 0.22f);
        Destroy(snapIndicator.GetComponent<Collider>());
        snapIndicator.GetComponent<Renderer>().material = QuickMat(Color.white);
        snapIndicator.SetActive(false);
    }

    // ── wall creation ─────────────────────────────────────────────────────────

    void FinalizeWall(Vector3 from, Vector3 to)
    {
        RegisterEndpoint(from);
        RegisterEndpoint(to);
        AddGuideAxes(from, to);

        var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wall.name = "Wall";
        ApplyWallTransform(wall.transform, from, to);
        if (wallMaterial != null)
            wall.GetComponent<Renderer>().material = wallMaterial;
        walls.Add(wall);

        RoomDetector.Rebuild(walls);
        Debug.Log($"[RoomDetector] После добавления стены #{walls.Count}: найдено комнат = {RoomDetector.Rooms.Count}");
        UpdateRoomFloors();
        UpdateProposal();
    }

    // ── room floors ───────────────────────────────────────────────────────────

    void UpdateRoomFloors()
    {
        var rooms = RoomDetector.Rooms;

        // Resize pool
        while (roomFloors.Count < rooms.Count)
        {
            var go = new GameObject("RoomFloor");
            go.AddComponent<MeshFilter>();
            var mr = go.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows    = false;
            roomFloors.Add(go);
        }

        for (int i = 0; i < roomFloors.Count; i++)
        {
            if (i < rooms.Count)
            {
                roomFloors[i].SetActive(true);
                var mf   = roomFloors[i].GetComponent<MeshFilter>();
                var mr   = roomFloors[i].GetComponent<MeshRenderer>();
                mf.mesh  = BuildRoomMesh(rooms[i].polygon);
                mr.material = RoomFloorMaterial(i);
            }
            else
            {
                roomFloors[i].SetActive(false);
            }
        }
    }

    Mesh BuildRoomMesh(System.Collections.Generic.List<UnityEngine.Vector2> poly)
    {
        var tris     = RoomDetector.Triangulate(poly);
        var vertices = new Vector3[poly.Count];
        var uvs      = new Vector2[poly.Count];

        for (int i = 0; i < poly.Count; i++)
        {
            vertices[i] = new Vector3(poly[i].x, 0.005f, poly[i].y);
            uvs[i]      = poly[i] * 0.1f;
        }

        var mesh = new Mesh();
        mesh.vertices  = vertices;
        mesh.triangles = tris;
        mesh.uv        = uvs;
        mesh.RecalculateNormals();
        return mesh;
    }

    Material RoomFloorMaterial(int roomIndex)
    {
        Color col = RoomColors[roomIndex % RoomColors.Length];

        // Prefer URP Lit, fall back to Standard — opaque, double-sided
        var shader = Shader.Find("Universal Render Pipeline/Lit")
                  ?? Shader.Find("Standard");
        var mat = new Material(shader);
        mat.color = col;
        mat.SetInt("_Cull", 0); // Cull Off — visible from both sides (top and bottom)
        return mat;
    }

    void ApplyWallTransform(Transform t, Vector3 from, Vector3 to)
    {
        float len    = Vector3.Distance(from, to);
        t.position   = (from + to) * 0.5f + Vector3.up * (wallHeight * 0.5f);
        t.rotation   = Quaternion.LookRotation((to - from).normalized, Vector3.up);
        t.localScale = new Vector3(wallThickness, wallHeight, len);
    }

    // ── move mode helpers ─────────────────────────────────────────────────────

    (Vector3 from, Vector3 to) GetEndpoints(int idx)
    {
        var wt = walls[idx].transform;
        float hl = wt.localScale.z * 0.5f;
        Vector3 a = wt.position - wt.forward * hl;
        Vector3 b = wt.position + wt.forward * hl;
        a.y = b.y = 0f; // ApplyWallTransform ожидает координаты уровня пола
        return (a, b);
    }

    int FindNearestWall(Vector3 worldPos, float maxDist = 1.5f)
    {
        int   best  = -1;
        float bestD = maxDist;
        for (int i = 0; i < walls.Count; i++)
        {
            var (a, b) = GetEndpoints(i);
            float d = DistPointToSegment(worldPos, a, b);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    static float DistPointToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        p.y = a.y = b.y = 0f;
        Vector3 ab = b - a, ap = p - a;
        float denom = Vector3.Dot(ab, ab);
        if (denom < 0.0001f) return Vector3.Distance(p, a);
        float t = Mathf.Clamp01(Vector3.Dot(ap, ab) / denom);
        return Vector3.Distance(p, a + ab * t);
    }

    void StartWallDrag(int idx, Vector3 grabPoint)
    {
        CancelMove();
        moveDragIdx      = idx;
        moveDragging     = true;
        moveDragGrab     = grabPoint;
        (moveDragFromStart, moveDragToStart) = GetEndpoints(idx);
        HighlightWall(idx);

        // Один раз запомнить все соседние стены и их исходные точки
        moveConnections.Clear();
        for (int i = 0; i < walls.Count; i++)
        {
            if (i == idx) continue;
            var (a, b) = GetEndpoints(i);
            bool aF = Vector3.Distance(a, moveDragFromStart) < 0.05f;
            bool aT = Vector3.Distance(a, moveDragToStart)   < 0.05f;
            bool bF = Vector3.Distance(b, moveDragFromStart) < 0.05f;
            bool bT = Vector3.Distance(b, moveDragToStart)   < 0.05f;
            if (aF || aT || bF || bT)
                moveConnections.Add(new ConnectedWallState {
                    wallIdx = i, origFrom = a, origTo = b,
                    fromToMovedFrom = aF, fromToMovedTo = aT,
                    toToMovedFrom   = bF, toToMovedTo   = bT
                });
        }
    }

    void DragWall(Vector3 currentGround)
    {
        Vector3 rawDelta = currentGround - moveDragGrab;

        // Движение только перпендикулярно длине стены
        Vector3 wallDir = (moveDragToStart - moveDragFromStart).normalized;
        Vector3 perpDir = Vector3.Cross(Vector3.up, wallDir).normalized;
        Vector3 constrainedDelta = perpDir * Vector3.Dot(rawDelta, perpDir);

        Vector3 origCenter = (moveDragFromStart + moveDragToStart) * 0.5f;
        Vector3 newCenter  = grid != null ? grid.Snap(origCenter + constrainedDelta) : origCenter + constrainedDelta;
        // Повторная проекция после снаппинга — убирает drift вдоль стены
        Vector3 delta   = perpDir * Vector3.Dot(newCenter - origCenter, perpDir);
        Vector3 newFrom = moveDragFromStart + delta;
        Vector3 newTo   = moveDragToStart   + delta;

        // Перемещаем основную стену
        ApplyWallTransform(walls[moveDragIdx].transform, newFrom, newTo);

        // Обновляем соседние стены по снимку из StartWallDrag — без пересчёта каждый кадр
        foreach (var c in moveConnections)
        {
            Vector3 newA = c.origFrom;
            Vector3 newB = c.origTo;
            if      (c.fromToMovedFrom) newA = newFrom;
            else if (c.fromToMovedTo)   newA = newTo;
            if      (c.toToMovedFrom)   newB = newFrom;
            else if (c.toToMovedTo)     newB = newTo;
            if (Vector3.Distance(newA, newB) >= 0.05f)
                ApplyWallTransform(walls[c.wallIdx].transform, newA, newB);
        }
    }

    void FinalizeWallDrag()
    {
        moveDragging = false;
        RebuildSnapData();
        RoomDetector.Rebuild(walls);
        UpdateRoomFloors();
        // Highlight stays — пользователь видит какая стена была выбрана
    }

    public void CancelMove()
    {
        RestoreWallMaterial();
        moveDragging = false;
        moveDragIdx  = -1;
        moveConnections.Clear();
    }

    void HighlightWall(int idx)
    {
        if (idx < 0 || idx >= walls.Count) return;
        var r = walls[idx].GetComponent<Renderer>();
        moveDragOrigMat = r.material;
        r.material = QuickMat(new Color(0.30f, 0.72f, 1.00f));
    }

    void RestoreWallMaterial()
    {
        if (moveDragIdx < 0 || moveDragIdx >= walls.Count) return;
        if (moveDragOrigMat != null)
            walls[moveDragIdx].GetComponent<Renderer>().material = moveDragOrigMat;
        moveDragOrigMat = null;
    }

    void RebuildSnapData()
    {
        snapPoints.Clear();
        guideAxes.Clear();
        foreach (var w in walls)
        {
            var wt = w.transform;
            float hl = wt.localScale.z * 0.5f;
            Vector3 a = wt.position - wt.forward * hl;
            Vector3 b = wt.position + wt.forward * hl;
            a.y = b.y = 0f;
            RegisterEndpoint(a);
            RegisterEndpoint(b);
            AddGuideAxes(a, b);
        }
    }

    // ── input ─────────────────────────────────────────────────────────────────

    static bool IsOverUIPanel(Vector2 screenPos)
    {
        float sh = Screen.height;
        if (screenPos.y > sh - AppManager.UITopHeight) return true;
        if (screenPos.y < AppManager.UIBottomHeight)   return true;
        // Block taps that land on the floating proposal button
        if (AppManager.ProposalButtonActive)
        {
            // AppManager.ProposalButtonRect is in IMGUI coords (Y from top).
            // Input screenPos has Y from bottom — convert.
            Rect r = AppManager.ProposalButtonRect;
            float inputY = sh - screenPos.y;   // flip to IMGUI Y
            if (screenPos.x >= r.x && screenPos.x <= r.x + r.width &&
                inputY       >= r.y && inputY       <= r.y + r.height)
                return true;
        }
        return false;
    }

    Vector3 GetGroundPoint(Vector2 screenPos)
        => ScreenToGroundPoint(cam, screenPos);

    /// <summary>
    /// Projects a screen position onto the Y=0 ground plane.
    /// Returns Vector3.zero when the ray doesn't intersect (camera looking up/sideways).
    /// Exposed as public static so FreehandDrawer can reuse the same logic.
    /// </summary>
    public static Vector3 ScreenToGroundPoint(Camera c, Vector2 screenPos)
    {
        Ray ray = c.ScreenPointToRay(screenPos);
        if (ray.direction.y >= -0.0001f) return Vector3.zero;
        float t = -ray.origin.y / ray.direction.y;
        return ray.GetPoint(t);
    }

    // ── public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Programmatically adds a wall segment (used by the Sketch conversion pipeline).
    /// Silently ignored if the segment is shorter than the minimum wall length.
    /// </summary>
    public void AddWall(Vector3 from, Vector3 to)
    {
        float minDist = grid != null ? grid.gridSize * 0.4f : 0.1f;
        if (Vector3.Distance(from, to) < minDist) return;
        FinalizeWall(from, to);
    }

    public void StopPlacing()
    {
        placing = false;
        CancelMove();
        HidePreview();
        HideMarkers();
        SetGuideLineCount(0);
    }

    public void Undo()
    {
        // If currently drawing — cancel the in-progress wall and go back to idle
        if (placing)
        {
            StopPlacing();
            return;
        }

        CancelMove(); // снять подсветку перед удалением стены

        // Otherwise remove the last finalized wall
        if (walls.Count == 0) return;
        var last = walls[^1];

        Vector3 pos = last.transform.position;
        float   hl  = last.transform.localScale.z * 0.5f;
        Vector3 fwd = last.transform.forward;
        RemoveSnapPointIfUnused(pos - fwd * hl, walls.Count - 1);
        RemoveSnapPointIfUnused(pos + fwd * hl, walls.Count - 1);

        Destroy(last);
        walls.RemoveAt(walls.Count - 1);
        RemoveGuideAxesForWall(walls.Count);
        RoomDetector.Rebuild(walls);
        Debug.Log($"[RoomDetector] После Undo (стен: {walls.Count}): найдено комнат = {RoomDetector.Rooms.Count}");
        UpdateRoomFloors();
        UpdateProposal();
    }

    void RemoveSnapPointIfUnused(Vector3 p, int skipIdx)
    {
        for (int i = 0; i < walls.Count; i++)
        {
            if (i == skipIdx) continue;
            var w = walls[i]; var wt = w.transform;
            float hl = wt.localScale.z * 0.5f;
            Vector3 a = wt.position - wt.forward * hl;
            Vector3 b = wt.position + wt.forward * hl;
            if (Vector3.Distance(p, a) < 0.01f || Vector3.Distance(p, b) < 0.01f) return;
        }
        snapPoints.RemoveAll(s => Vector3.Distance(s, p) < 0.01f);
    }

    public void Clear()
    {
        CancelMove();
        foreach (var w in walls) Destroy(w);
        walls.Clear();
        snapPoints.Clear();
        guideAxes.Clear();
        RoomDetector.Rebuild(walls);
        Debug.Log("[RoomDetector] Clear: комнат = 0");
        UpdateRoomFloors();
        ClearProposal();
        StopPlacing();
    }

    public int WallCount => walls.Count;

    /// <summary>
    /// Switches between full 3D view and flat 2D sketch overlay.
    /// When on=true: hides wall meshes and room floors, draws thin lines at floor level.
    /// When on=false: restores all 3D geometry.
    /// </summary>
    public void SetSketchView(bool on)
    {
        if (_sketchView == on) return;
        _sketchView = on;

        if (on)
        {
            if (_sketchLineMat == null) _sketchLineMat = BuildSketchLineMat();

            foreach (var w in walls)
                if (w != null) w.GetComponent<Renderer>().enabled = false;

            foreach (var rf in roomFloors)
                if (rf != null) rf.SetActive(false);

            RebuildSketchLines();
        }
        else
        {
            foreach (var w in walls)
                if (w != null) w.GetComponent<Renderer>().enabled = true;

            foreach (var rf in roomFloors)
                if (rf != null) rf.SetActive(true);

            ClearSketchLines();
        }
    }

    void RebuildSketchLines()
    {
        ClearSketchLines();
        foreach (var w in walls)
        {
            if (w == null) continue;
            var (a, b) = GetEndpoints(walls.IndexOf(w));
            _sketchLines.Add(CreateSketchLine(a, b));
        }
    }

    void ClearSketchLines()
    {
        foreach (var lr in _sketchLines)
            if (lr != null) Destroy(lr.gameObject);
        _sketchLines.Clear();
    }

    LineRenderer CreateSketchLine(Vector3 a, Vector3 b)
    {
        var go = new GameObject("SketchWallLine");
        var lr = go.AddComponent<LineRenderer>();
        lr.material          = _sketchLineMat;
        lr.useWorldSpace     = true;
        lr.startWidth        = wallThickness;
        lr.endWidth          = wallThickness;
        lr.numCapVertices    = 4;
        lr.positionCount     = 2;
        lr.SetPosition(0, a + Vector3.up * 0.01f);
        lr.SetPosition(1, b + Vector3.up * 0.01f);
        lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        lr.receiveShadows    = false;
        return lr;
    }

    static Material BuildSketchLineMat()
    {
        var shader = Shader.Find("Universal Render Pipeline/Unlit")
                  ?? Shader.Find("Unlit/Color")
                  ?? Shader.Find("Sprites/Default");
        var mat = new Material(shader);
        mat.color = new Color(0.15f, 0.28f, 0.60f, 1f); // dark blue
        return mat;
    }

    public string GetPointsExport()
    {
        var rooms = RoomDetector.Rooms;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"=== Результат построения ===");
        sb.AppendLine($"Стен: {walls.Count}");
        sb.AppendLine($"Комнат: {rooms.Count}");
        sb.AppendLine();

        sb.AppendLine("--- Точки (X; Z) ---");
        for (int i = 0; i < snapPoints.Count; i++)
        {
            var p = snapPoints[i];
            sb.AppendLine($"T{i + 1}: ({p.x:F2}; {p.z:F2})");
        }

        sb.AppendLine();
        sb.AppendLine("--- Стены (начало -> конец) ---");
        const float pointMatchTol = 0.15f;
        for (int i = 0; i < walls.Count; i++)
        {
            var t  = walls[i].transform;
            float hl = t.localScale.z * 0.5f;
            Vector3 a = t.position - t.forward * hl;
            Vector3 b = t.position + t.forward * hl;
            float len = t.localScale.z;
            int ta = IndexOfPointNear(snapPoints, a, pointMatchTol);
            int tb = IndexOfPointNear(snapPoints, b, pointMatchTol);
            string labelA = ta >= 0 ? $"T{ta + 1}" : "?";
            string labelB = tb >= 0 ? $"T{tb + 1}" : "?";
            sb.AppendLine($"С{i + 1}: {labelA} -> {labelB}   ({a.x:F2}; {a.z:F2}) -> ({b.x:F2}; {b.z:F2})  [{len:F2} м]");
        }

        sb.AppendLine();
        sb.AppendLine("--- Комнаты ---");
        if (rooms.Count > 0)
        {
            for (int i = 0; i < rooms.Count; i++)
            {
                var r = rooms[i];
                sb.Append($"Комната {i + 1}: {r.areaSqM:F1} м²  [");
                for (int j = 0; j < r.polygon.Count; j++)
                {
                    if (j > 0) sb.Append(" -> ");
                    sb.Append($"({r.polygon[j].x:F2}; {r.polygon[j].y:F2})");
                }
                sb.AppendLine("]");
            }
        }
        else
        {
            sb.AppendLine("Нет замкнутых комнат");
        }

        return sb.ToString();
    }

    static int IndexOfPointNear(List<Vector3> points, Vector3 p, float tol)
    {
        float tolSq = tol * tol;
        for (int i = 0; i < points.Count; i++)
        {
            var q = points[i];
            float dx = q.x - p.x, dz = q.z - p.z;
            if (dx * dx + dz * dz <= tolSq)
                return i;
        }
        return -1;
    }

    Material QuickMat(Color c)
    {
        var m = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
        m.color = c;
        return m;
    }

    // ── room completion proposal ───────────────────────────────────────────────

    /// <summary>
    /// Accepts the current room-completion proposal and adds the proposed walls.
    /// </summary>
    public void AcceptProposal()
    {
        if (!HasProposal) return;

        Vector3 f1 = _propF1, t1 = _propT1;
        Vector3 f2 = _propF2, t2 = _propT2;
        bool    hasSecond = _propHasSecond;

        ClearProposal();

        FinalizeWall(f1, t1);
        if (hasSecond) FinalizeWall(f2, t2);
    }

    public void ClearProposal()
    {
        HasProposal = false;
        if (_propGhostA != null) { Destroy(_propGhostA); _propGhostA = null; }
        if (_propGhostB != null) { Destroy(_propGhostB); _propGhostB = null; }
    }

    /// <summary>
    /// Analyses the current wall graph for an open chain of 2 walls (L-shape)
    /// or 3 walls (U-shape) and, if found, creates blinking ghost walls showing
    /// the missing sides of the rectangle.
    /// </summary>
    void UpdateProposal()
    {
        ClearProposal();

        int n = walls.Count;
        if (n < 2) return;

        // ── Build endpoint clusters ────────────────────────────────────────────
        float snapR = endpointSnapDist * 0.9f;
        var   pts   = new List<Vector3>();
        var   epF   = new int[n];
        var   epT   = new int[n];

        int Cluster(Vector3 p)
        {
            for (int k = 0; k < pts.Count; k++)
                if (Vector3.Distance(pts[k], p) < snapR) return k;
            pts.Add(p);
            return pts.Count - 1;
        }

        for (int i = 0; i < n; i++)
        {
            var (f, t) = GetEndpoints(i);
            epF[i] = Cluster(f);
            epT[i] = Cluster(t);
        }

        int V      = pts.Count;
        var degree = new int[V];
        for (int i = 0; i < n; i++) { degree[epF[i]]++; degree[epT[i]]++; }

        // Need exactly 2 open ends (degree 1) — simple open chain
        var openEnds = new List<int>();
        for (int v = 0; v < V; v++)
            if (degree[v] == 1) openEnds.Add(v);

        if (openEnds.Count != 2) return;

        // ── Walk the chain from one open end to the other ─────────────────────
        // All interior vertices have degree 2, so the walk is unambiguous.
        var chain   = new List<int> { openEnds[0] };
        var visited = new HashSet<int> { openEnds[0] };

        while (true)
        {
            int cur  = chain[chain.Count - 1];
            int next = -1;
            for (int i = 0; i < n; i++)
            {
                int nb = -1;
                if (epF[i] == cur && !visited.Contains(epT[i])) nb = epT[i];
                else if (epT[i] == cur && !visited.Contains(epF[i])) nb = epF[i];
                if (nb >= 0) { next = nb; break; }
            }
            if (next < 0) break;
            chain.Add(next);
            visited.Add(next);
        }

        int chainWalls = chain.Count - 1;  // number of walls in the chain

        // ── L-shape: 2 walls → propose 2 walls to close a rectangle ──────────
        if (chainWalls == 2)
        {
            Vector3 A = pts[chain[0]];
            Vector3 B = pts[chain[1]];   // corner
            Vector3 C = pts[chain[2]];

            // Require near-90° angle at B (within 35°)
            Vector2 dBA = new Vector2(A.x - B.x, A.z - B.z).normalized;
            Vector2 dBC = new Vector2(C.x - B.x, C.z - B.z).normalized;
            float   dot = Vector2.Dot(dBA, dBC);
            if (Mathf.Abs(Mathf.Acos(Mathf.Clamp(dot, -1f, 1f)) * Mathf.Rad2Deg - 90f) > 35f)
                return;

            Vector3 D = A + C - B;
            D.y = 0f;

            _propF1 = C; _propT1 = D;
            _propF2 = D; _propT2 = A;
            _propHasSecond  = true;
            HasProposal     = true;
            // Center = midpoint of the two ghost walls combined
            PropWorldCenter = (_propF1 + _propT1 + _propF2 + _propT2) * 0.25f;
        }
        // ── U-shape: 3 walls → propose 1 closing wall ─────────────────────────
        else if (chainWalls == 3)
        {
            _propF1 = pts[chain[chain.Count - 1]];
            _propT1 = pts[chain[0]];
            _propHasSecond  = false;
            HasProposal     = true;
            PropWorldCenter = (_propF1 + _propT1) * 0.5f;
        }

        if (!HasProposal) return;

        // ── Build ghost wall material and objects ─────────────────────────────
        if (_propMat == null)
            _propMat = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));

        _propGhostA = CreateGhostWall(_propF1, _propT1);
        if (_propHasSecond)
            _propGhostB = CreateGhostWall(_propF2, _propT2);
    }

    GameObject CreateGhostWall(Vector3 from, Vector3 to)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = "ProposalWall";
        Destroy(go.GetComponent<Collider>());
        go.GetComponent<Renderer>().material = _propMat;
        ApplyWallTransform(go.transform, from, to);
        return go;
    }
}
