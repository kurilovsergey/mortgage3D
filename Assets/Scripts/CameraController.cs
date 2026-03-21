using UnityEngine;

/// <summary>
/// Touch: 1 finger drag = orbit (3D) / pan (2D), 2 fingers = pinch zoom + pan.
/// Mouse (editor): RMB = orbit, MMB = pan, scroll = zoom.
/// </summary>
public class CameraController : MonoBehaviour
{
    [Header("Limits")]
    public float minZoom = 2f;
    public float maxZoom = 60f;

    [Header("Sensitivity")]
    public float orbitSensitivity  = 0.25f;  // degrees per pixel
    public float panSensitivity    = 0.012f; // world units per pixel per unit of distance
    public float zoomSensitivity   = 0.04f;  // fraction of distance per pixel
    public float rotateSensitivity = 1.0f;   // multiplier for two-finger rotate

    /// When true, single-finger touch does not pan/orbit the camera.
    /// Set this while WallBuilder or FreehandDrawer are actively receiving input.
    public bool BlockSingleTouch { get; set; } = false;

    private float distance = 18f;
    private float pitch    = 50f;
    private float yaw      = 30f;
    private Vector3 pivot  = Vector3.zero;
    private bool topDown   = false;

    // Mouse state
    private Vector3 prevMouse;

    // Touch state
    private float   prevPinchDist;
    private Vector2 prevTouchCenter;
    private float   prevTouchAngle;
    private bool    wasMultiTouch = false;

    void Start() => Apply();

    void LateUpdate()
    {
#if UNITY_IOS || UNITY_ANDROID
        HandleTouch();
#else
        HandleMouse();
#endif
        Apply();
    }

    // -------------------------------------------------------------------------
    // Touch
    // -------------------------------------------------------------------------
    void HandleTouch()
    {
        int count = Input.touchCount;

        if (count == 1 && !wasMultiTouch && !BlockSingleTouch)
        {
            Touch t = Input.GetTouch(0);
            if (t.phase == TouchPhase.Moved)
            {
                Vector2 delta = t.deltaPosition;
                if (topDown)
                    PanByPixels(delta);
                else
                    OrbitByPixels(delta);
            }
        }
        else if (count >= 2)
        {
            Touch t0 = Input.GetTouch(0);
            Touch t1 = Input.GetTouch(1);

            Vector2 pos0 = t0.position;
            Vector2 pos1 = t1.position;
            float   currDist   = Vector2.Distance(pos0, pos1);
            Vector2 currCenter = (pos0 + pos1) * 0.5f;

            Vector2 fingerVec    = pos1 - pos0;
            float   currAngle    = Mathf.Atan2(fingerVec.y, fingerVec.x) * Mathf.Rad2Deg;

            bool justStarted = t0.phase == TouchPhase.Began || t1.phase == TouchPhase.Began;
            if (justStarted)
            {
                prevPinchDist   = currDist;
                prevTouchCenter = currCenter;
                prevTouchAngle  = currAngle;
            }
            else
            {
                // Pinch zoom
                float pinchDelta = currDist - prevPinchDist;
                distance = Mathf.Clamp(distance - pinchDelta * zoomSensitivity * distance * 0.1f,
                                       minZoom, maxZoom);

                // Two-finger pan
                Vector2 panDelta = currCenter - prevTouchCenter;
                PanByPixels(panDelta);

                // Two-finger rotate (twist)
                float angleDelta = Mathf.DeltaAngle(prevTouchAngle, currAngle);
                yaw -= angleDelta * rotateSensitivity;

                prevPinchDist   = currDist;
                prevTouchCenter = currCenter;
                prevTouchAngle  = currAngle;
            }

            wasMultiTouch = true;
        }

        if (count == 0)
            wasMultiTouch = false;
        if (count == 1 && wasMultiTouch && Input.GetTouch(0).phase == TouchPhase.Began)
            wasMultiTouch = false;
    }

    // -------------------------------------------------------------------------
    // Mouse (editor / desktop fallback)
    // -------------------------------------------------------------------------
    void HandleMouse()
    {
        float scroll = Input.GetAxis("Mouse ScrollWheel");
        distance = Mathf.Clamp(distance - scroll * distance * 0.3f, minZoom, maxZoom);

        Vector3 delta = Input.mousePosition - prevMouse;

        if (Input.GetMouseButton(1) && !topDown)
            OrbitByPixels(delta);

        if (Input.GetMouseButton(2) || (Input.GetMouseButton(1) && topDown))
            PanByPixels(delta);

        prevMouse = Input.mousePosition;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------
    void OrbitByPixels(Vector2 pixels)
    {
        yaw   += pixels.x * orbitSensitivity;
        pitch -= pixels.y * orbitSensitivity;
        pitch  = Mathf.Clamp(pitch, 5f, 88f);
    }

    void PanByPixels(Vector2 pixels)
    {
        float scale = panSensitivity * distance;
        if (topDown)
        {
            // transform.right и transform.up лежат в XZ плоскости при виде сверху
            // и автоматически учитывают текущий yaw
            pivot += transform.right * (-pixels.x * scale);
            pivot += transform.up   * (-pixels.y * scale);
        }
        else
        {
            pivot += transform.right * (-pixels.x * scale);
            Vector3 forward = new Vector3(transform.forward.x, 0, transform.forward.z).normalized;
            pivot += forward * (-pixels.y * scale);
        }
    }

    void Apply()
    {
        if (topDown)
        {
            transform.position = pivot + Vector3.up * distance;
            transform.rotation = Quaternion.Euler(90f, yaw, 0f);
        }
        else
        {
            var rot = Quaternion.Euler(pitch, yaw, 0f);
            transform.position = pivot + rot * (Vector3.back * distance);
            transform.LookAt(pivot, Vector3.up);
        }
    }

    public void SetTopDown(bool value)
    {
        topDown = value;
        if (value) { yaw = 0f; }
        else       { pitch = 50f; yaw = 30f; }
        Apply();
    }

    public bool IsTopDown => topDown;
}
