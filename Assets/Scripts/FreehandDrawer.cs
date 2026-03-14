using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Sketch mode: captures freehand touch/mouse strokes on the floor plane,
/// draws them as orange LineRenderers, and on RequestConvert() runs
/// SketchProcessor and hands the result to the onConvert callback.
/// </summary>
public class FreehandDrawer : MonoBehaviour
{
    // ── injected / public ─────────────────────────────────────────────────────

    /// Called when conversion is done.  Receives the list of wall segments.
    public Action<List<(Vector3 from, Vector3 to)>> onConvert;

    /// GridSize injected by AppManager to match WallBuilder / GridSystem.
    public float GridSize = 0.5f;

    // ── state ─────────────────────────────────────────────────────────────────

    private Camera _cam;

    private bool          _drawing;
    private List<Vector3> _currentStroke = new();

    private readonly List<List<Vector3>> _strokes       = new();
    private readonly List<LineRenderer>  _lineRenderers = new();
    private LineRenderer                 _activeRenderer;

    private Material _strokeMat;

    /// Minimum world-space distance between sampled points (avoids point spam).
    private const float MinSampleDist = 0.05f;

    // ── public API ────────────────────────────────────────────────────────────

    public int StrokeCount => _strokes.Count + (_drawing ? 1 : 0);

    public void SetCamera(Camera cam) => _cam = cam;

    /// Remove all drawn strokes (called when leaving Sketch mode).
    public void ClearStrokes()
    {
        FinishCurrentStroke();
        foreach (var lr in _lineRenderers)
            if (lr != null) Destroy(lr.gameObject);
        _lineRenderers.Clear();
        _strokes.Clear();
    }

    /// Commit any in-progress stroke, run the recognition pipeline, fire callback.
    public void RequestConvert()
    {
        FinishCurrentStroke();
        if (_strokes.Count == 0) return;

        var processor = new SketchProcessor { GridSize = GridSize };
        var walls = processor.Process(_strokes);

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
        // Commit any half-drawn stroke so it's not lost when re-enabled.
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
        if (Input.touchCount == 0)
        {
            FinishCurrentStroke();
            return;
        }

        // Multi-touch (e.g. pinch-zoom) — stop drawing, don't interfere
        if (Input.touchCount > 1)
        {
            FinishCurrentStroke();
            return;
        }

        Touch t = Input.GetTouch(0);

        if (IsOverUI(t.position))
        {
            FinishCurrentStroke();
            return;
        }

        switch (t.phase)
        {
            case TouchPhase.Began:
                StartStroke(t.position);
                break;
            case TouchPhase.Moved:
            case TouchPhase.Stationary:
                ExtendStroke(t.position);
                break;
            case TouchPhase.Ended:
            case TouchPhase.Canceled:
                FinishCurrentStroke();
                break;
        }
    }

    void HandleMouse()
    {
        Vector2 mp = Input.mousePosition;

        if (Input.GetMouseButtonDown(0) && !IsOverUI(mp))
        {
            StartStroke(mp);
            return;
        }

        if (Input.GetMouseButton(0) && _drawing)
        {
            ExtendStroke(mp);
            return;
        }

        if (Input.GetMouseButtonUp(0) && _drawing)
        {
            FinishCurrentStroke();
        }
    }

    // ── stroke lifecycle ──────────────────────────────────────────────────────

    void StartStroke(Vector2 screenPos)
    {
        Vector3 wp = ScreenToGround(screenPos);
        if (wp == Vector3.zero) return;   // ray missed the floor plane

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

        // Sanity-check: if somehow a wildly wrong point arrives, ignore it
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

        if (_currentStroke.Count >= 2)
        {
            _strokes.Add(new List<Vector3>(_currentStroke));
            _lineRenderers.Add(_activeRenderer);
        }
        else
        {
            if (_activeRenderer != null) Destroy(_activeRenderer.gameObject);
        }

        _currentStroke.Clear();
        _activeRenderer = null;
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
        // Try URP unlit first, fall back to legacy
        var shader = Shader.Find("Universal Render Pipeline/Unlit")
                  ?? Shader.Find("Unlit/Color")
                  ?? Shader.Find("Sprites/Default");
        var mat = new Material(shader);
        mat.color = new Color(1f, 0.45f, 0.05f, 1f);   // vivid orange
        return mat;
    }
}
