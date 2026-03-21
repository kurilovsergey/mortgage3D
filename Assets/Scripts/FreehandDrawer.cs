using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Sketch mode: captures freehand touch/mouse strokes on the floor plane.
///
/// While drawing  — shows the raw finger path so the user gets instant feedback.
/// On finger lift — processes the stroke through SketchProcessor (RDP + corner
///                  detection + angle snap) and replaces the freehand curve with
///                  clean straight-line segments.  All strokes are re-evaluated
///                  together after each lift so nearby endpoints merge and a
///                  near-closed polygon is auto-closed.
///
/// On RequestConvert() — fires onConvert with the already-processed segments
///                        (no second processing pass needed).
/// </summary>
public class FreehandDrawer : MonoBehaviour
{
    // ── injected / public ─────────────────────────────────────────────────────

    public Action<List<(Vector3 from, Vector3 to)>> onConvert;
    public float GridSize = 0.5f;

    // ── state ─────────────────────────────────────────────────────────────────

    private Camera _cam;

    private bool          _drawing;
    private int           _drawingFingerId = -1;
    private List<Vector3> _currentStroke   = new();

    // Raw strokes as captured (used to re-process when Undo removes one).
    private readonly List<List<Vector3>> _rawStrokes = new();

    // Result of the last full SketchProcessor run across all raw strokes.
    private List<(Vector3 from, Vector3 to)> _processedSegments = new();

    // One LineRenderer per segment in _processedSegments (pooled).
    private readonly List<LineRenderer> _segmentRenderers = new();

    // Freehand preview renderer shown while the finger is down.
    private LineRenderer _activeRenderer;

    private Material _strokeMat;

    private const float MinSampleDist = 0.05f;

    // ── public API ────────────────────────────────────────────────────────────

    /// Total strokes committed (raw), plus 1 if currently drawing.
    public int StrokeCount => _rawStrokes.Count + (_drawing ? 1 : 0);

    public void SetCamera(Camera cam) => _cam = cam;

    /// Undo the last committed stroke (or cancel an in-progress one).
    public void UndoLastStroke()
    {
        if (_drawing)
        {
            _drawing = false;
            if (_activeRenderer != null) Destroy(_activeRenderer.gameObject);
            _activeRenderer = null;
            _currentStroke.Clear();
            _drawingFingerId = -1;
            return;
        }

        if (_rawStrokes.Count == 0) return;
        _rawStrokes.RemoveAt(_rawStrokes.Count - 1);
        RefreshDisplay();
    }

    /// Remove everything (called when leaving Sketch mode).
    public void ClearStrokes()
    {
        if (_drawing)
        {
            _drawing = false;
            if (_activeRenderer != null) Destroy(_activeRenderer.gameObject);
            _activeRenderer = null;
            _currentStroke.Clear();
            _drawingFingerId = -1;
        }

        ClearSegmentRenderers();
        _rawStrokes.Clear();
        _processedSegments.Clear();
    }

    /// Fire onConvert with the already-processed segments.
    public void RequestConvert()
    {
        FinishCurrentStroke();
        if (_processedSegments.Count == 0) return;

        var walls = new List<(Vector3, Vector3)>(_processedSegments);
        onConvert?.Invoke(walls);
        ClearStrokes();
    }

    // ── Unity lifecycle ───────────────────────────────────────────────────────

    void Awake()
    {
        _strokeMat = BuildStrokeMaterial();
    }

    void OnDisable()
    {
        FinishCurrentStroke();
    }

    void Update()
    {
#if (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
        HandleTouch();
#else
        HandleMouse();
#endif
    }

    // ── input handling ────────────────────────────────────────────────────────

    void HandleTouch()
    {
        if (_drawing)
        {
            Touch? activeTouch = null;
            for (int i = 0; i < Input.touchCount; i++)
            {
                if (Input.GetTouch(i).fingerId == _drawingFingerId)
                { activeTouch = Input.GetTouch(i); break; }
            }

            if (activeTouch == null)
            { FinishCurrentStroke(); _drawingFingerId = -1; return; }

            Touch t = activeTouch.Value;
            if (IsOverUI(t.position))
            { FinishCurrentStroke(); _drawingFingerId = -1; return; }

            switch (t.phase)
            {
                case TouchPhase.Moved:
                case TouchPhase.Stationary:
                    ExtendStroke(t.position);
                    break;
                case TouchPhase.Ended:
                case TouchPhase.Canceled:
                    FinishCurrentStroke();
                    _drawingFingerId = -1;
                    break;
            }
        }
        else
        {
            for (int i = 0; i < Input.touchCount; i++)
            {
                Touch t = Input.GetTouch(i);
                if (t.phase == TouchPhase.Began && !IsOverUI(t.position))
                {
                    _drawingFingerId = t.fingerId;
                    StartStroke(t.position);
                    break;
                }
            }
        }
    }

    void HandleMouse()
    {
        Vector2 mp = Input.mousePosition;

        if (Input.GetMouseButtonDown(0) && !IsOverUI(mp))
        { StartStroke(mp); return; }

        if (Input.GetMouseButton(0) && _drawing)
        { ExtendStroke(mp); return; }

        if (Input.GetMouseButtonUp(0) && _drawing)
            FinishCurrentStroke();
    }

    // ── stroke lifecycle ──────────────────────────────────────────────────────

    void StartStroke(Vector2 screenPos)
    {
        FinishCurrentStroke();

        Vector3 wp = ScreenToGround(screenPos);
        if (wp == Vector3.zero) return;

        _drawing = true;
        _currentStroke.Clear();
        _currentStroke.Add(wp);

        _activeRenderer = CreateLineRenderer();
        _activeRenderer.positionCount = 1;
        _activeRenderer.SetPosition(0, wp + Vector3.up * 0.02f);
    }

    void ExtendStroke(Vector2 screenPos)
    {
        if (!_drawing) return;

        Vector3 wp = ScreenToGround(screenPos);
        if (wp == Vector3.zero) return;

        if (_currentStroke.Count > 0 &&
            Vector3.Distance(wp, _currentStroke[_currentStroke.Count - 1]) > 20f)
            return;

        if (_currentStroke.Count > 0 &&
            Vector3.Distance(wp, _currentStroke[_currentStroke.Count - 1]) < MinSampleDist)
            return;

        _currentStroke.Add(wp);
        _activeRenderer.positionCount = _currentStroke.Count;
        _activeRenderer.SetPosition(_currentStroke.Count - 1, wp + Vector3.up * 0.02f);
    }

    void FinishCurrentStroke()
    {
        if (!_drawing) return;
        _drawing = false;

        // Destroy the freehand preview — straight segments will replace it.
        if (_activeRenderer != null) { Destroy(_activeRenderer.gameObject); _activeRenderer = null; }

        if (_currentStroke.Count >= 2)
        {
            _rawStrokes.Add(new List<Vector3>(_currentStroke));
            RefreshDisplay();
        }

        _currentStroke.Clear();
    }

    // ── display refresh ───────────────────────────────────────────────────────

    /// Re-process all raw strokes and update the straight-line renderers.
    void RefreshDisplay()
    {
        if (_rawStrokes.Count == 0)
        {
            ClearSegmentRenderers();
            _processedSegments.Clear();
            return;
        }

        var processor = new SketchProcessor { GridSize = GridSize };
        _processedSegments = processor.Process(_rawStrokes);

        // Grow or shrink the renderer pool to match segment count.
        while (_segmentRenderers.Count < _processedSegments.Count)
            _segmentRenderers.Add(CreateLineRenderer());

        for (int i = 0; i < _segmentRenderers.Count; i++)
        {
            if (i < _processedSegments.Count)
            {
                var (from, to) = _processedSegments[i];
                var lr = _segmentRenderers[i];
                lr.positionCount = 2;
                lr.SetPosition(0, from + Vector3.up * 0.02f);
                lr.SetPosition(1, to   + Vector3.up * 0.02f);
                lr.gameObject.SetActive(true);
            }
            else
            {
                _segmentRenderers[i].gameObject.SetActive(false);
            }
        }
    }

    void ClearSegmentRenderers()
    {
        foreach (var lr in _segmentRenderers)
            if (lr != null) Destroy(lr.gameObject);
        _segmentRenderers.Clear();
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    Vector3 ScreenToGround(Vector2 screenPos)
    {
        if (_cam == null) _cam = Camera.main;
        return WallBuilder.ScreenToGroundPoint(_cam, screenPos);
    }

    static bool IsOverUI(Vector2 screenPos)
    {
        float sh = Screen.height;
        return screenPos.y > sh - AppManager.UITopHeight
            || screenPos.y < AppManager.UIBottomHeight;
    }

    LineRenderer CreateLineRenderer()
    {
        var go = new GameObject("SketchStroke");
        var lr = go.AddComponent<LineRenderer>();
        lr.material          = _strokeMat;
        lr.useWorldSpace     = true;
        lr.startWidth        = 0.08f;
        lr.endWidth          = 0.08f;
        lr.numCapVertices    = 4;
        lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        lr.receiveShadows    = false;
        return lr;
    }

    static Material BuildStrokeMaterial()
    {
        var shader = Shader.Find("Universal Render Pipeline/Unlit")
                  ?? Shader.Find("Unlit/Color")
                  ?? Shader.Find("Sprites/Default");
        var mat = new Material(shader);
        mat.color = new Color(1f, 0.45f, 0.05f, 1f);
        return mat;
    }
}
