using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Converts raw freehand strokes (world-space XZ polylines) into clean wall segments.
///
/// Pipeline per stroke:
///   1. Ramer-Douglas-Peucker simplification (removes redundant collinear points)
///   2. Corner detection  →  split polyline into straight-line segments
///   3. Angle snap to nearest 45°
/// Then across all strokes:
///   4. Merge nearby endpoints (connects separately-drawn strokes)
///   5. Grid snap (0.5 m)
///   6. Filter too-short / duplicate segments
/// </summary>
public class SketchProcessor
{
    // ── tuneable parameters ────────────────────────────────────────────────────

    /// Ramer-Douglas-Peucker tolerance in world metres.
    /// Higher → more aggressive simplification (fewer key-points).
    public float RdpEpsilon = 0.15f;

    /// A bend is treated as a corner when the interior angle is less than
    /// (180° − CornerAngleThresh).  Default 30° → corner if bend > 30°.
    public float CornerAngleThresh = 30f;

    /// Snap wall directions to multiples of this angle.
    public float AngleSnapDeg = 45f;

    /// Endpoints closer than this (in metres) are merged into one.
    public float MergeEndpointDist = 0.6f;

    /// If the two open ends of an unfinished polygon are within this distance,
    /// they are snapped together to form a closed room automatically.
    public float AutoCloseThresh = 1.5f;

    /// Grid cell size — must match GridSystem.gridSize.
    public float GridSize = 0.5f;

    // ── main entry point ───────────────────────────────────────────────────────

    public List<(Vector3 from, Vector3 to)> Process(List<List<Vector3>> strokes)
    {
        var allSegments = new List<(Vector3, Vector3)>();

        foreach (var stroke in strokes)
        {
            if (stroke.Count < 2) continue;

            // 1. Simplify
            var simplified = RamerDouglasPeucker(stroke, RdpEpsilon);
            if (simplified.Count < 2) continue;

            // 2. Corner detection → segments
            var segments = ExtractSegments(simplified);

            // 3. Snap angles to 45° multiples
            var snapped = SnapAngles(segments);

            allSegments.AddRange(snapped);
        }

        if (allSegments.Count == 0) return allSegments;

        // 4. Merge nearby endpoints (connects strokes)
        allSegments = MergeEndpoints(allSegments, MergeEndpointDist);

        // 5. Auto-close: if the polygon has exactly 2 open ends close together, connect them
        allSegments = AutoClose(allSegments, AutoCloseThresh);

        // 6. Grid snap
        allSegments = GridSnapAll(allSegments, GridSize);

        // 7. Remove short / duplicate segments
        allSegments = FilterSegments(allSegments, GridSize * 0.4f);

        return allSegments;
    }

    // ── step 1: Ramer-Douglas-Peucker (iterative, XZ plane) ──────────────────

    List<Vector3> RamerDouglasPeucker(List<Vector3> points, float epsilon)
    {
        int n = points.Count;
        if (n <= 2) return new List<Vector3>(points);

        var keep = new bool[n];
        keep[0] = keep[n - 1] = true;

        var stack = new Stack<(int start, int end)>();
        stack.Push((0, n - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            float maxDist = 0f;
            int   maxIdx  = start;

            Vector3 a = points[start];
            Vector3 b = points[end];

            for (int i = start + 1; i < end; i++)
            {
                float d = PerpendicularDistXZ(points[i], a, b);
                if (d > maxDist) { maxDist = d; maxIdx = i; }
            }

            if (maxDist > epsilon)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var result = new List<Vector3>(n);
        for (int i = 0; i < n; i++)
            if (keep[i]) result.Add(points[i]);

        return result;
    }

    static float PerpendicularDistXZ(Vector3 p, Vector3 a, Vector3 b)
    {
        float ax = a.x, az = a.z;
        float bx = b.x, bz = b.z;
        float px = p.x, pz = p.z;

        float abx = bx - ax, abz = bz - az;
        float len = Mathf.Sqrt(abx * abx + abz * abz);
        if (len < 0.0001f) return Mathf.Sqrt((px - ax) * (px - ax) + (pz - az) * (pz - az));

        // |cross(ab, ap)| / |ab|
        float apx = px - ax, apz = pz - az;
        return Mathf.Abs(apx * abz - apz * abx) / len;
    }

    // ── step 2: corner detection → split into line segments ──────────────────

    List<(Vector3, Vector3)> ExtractSegments(List<Vector3> pts)
    {
        var segs = new List<(Vector3, Vector3)>();
        if (pts.Count < 2) return segs;

        int segStart = 0;
        for (int i = 1; i < pts.Count - 1; i++)
        {
            float angle = AngleBetweenXZ(pts[i - 1], pts[i], pts[i + 1]);
            // angle is the interior angle at pts[i]; sharp corner = small angle
            if (angle < (180f - CornerAngleThresh))
            {
                segs.Add((pts[segStart], pts[i]));
                segStart = i;
            }
        }
        segs.Add((pts[segStart], pts[pts.Count - 1]));
        return segs;
    }

    static float AngleBetweenXZ(Vector3 a, Vector3 b, Vector3 c)
    {
        float bax = a.x - b.x, baz = a.z - b.z;
        float bcx = c.x - b.x, bcz = c.z - b.z;
        float lenBA = Mathf.Sqrt(bax * bax + baz * baz);
        float lenBC = Mathf.Sqrt(bcx * bcx + bcz * bcz);
        if (lenBA < 0.0001f || lenBC < 0.0001f) return 180f;

        float dot = (bax * bcx + baz * bcz) / (lenBA * lenBC);
        dot = Mathf.Clamp(dot, -1f, 1f);
        return Mathf.Acos(dot) * Mathf.Rad2Deg;
    }

    // ── step 3: snap each segment's direction to nearest 45° ─────────────────

    List<(Vector3, Vector3)> SnapAngles(List<(Vector3 from, Vector3 to)> segs)
    {
        var result = new List<(Vector3, Vector3)>(segs.Count);
        foreach (var (from, to) in segs)
        {
            float dx  = to.x - from.x;
            float dz  = to.z - from.z;
            float len = Mathf.Sqrt(dx * dx + dz * dz);
            if (len < 0.001f) { result.Add((from, to)); continue; }

            float angle        = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
            float snappedAngle = Mathf.Round(angle / AngleSnapDeg) * AngleSnapDeg;
            float rad          = snappedAngle * Mathf.Deg2Rad;

            Vector3 snappedTo = new Vector3(
                from.x + Mathf.Sin(rad) * len,
                0f,
                from.z + Mathf.Cos(rad) * len);

            result.Add((from, snappedTo));
        }
        return result;
    }

    // ── step 4: merge nearby endpoints ────────────────────────────────────────

    List<(Vector3, Vector3)> MergeEndpoints(List<(Vector3 from, Vector3 to)> segs, float dist)
    {
        // Build a canonical list of unique endpoints (first-encountered wins)
        var canonical = new List<Vector3>();
        foreach (var (a, b) in segs)
        {
            AddCanonical(canonical, a, dist);
            AddCanonical(canonical, b, dist);
        }

        // Remap each segment endpoint to its canonical position
        var result = new List<(Vector3, Vector3)>(segs.Count);
        foreach (var (a, b) in segs)
        {
            Vector3 ca = FindNearest(canonical, a, dist);
            Vector3 cb = FindNearest(canonical, b, dist);
            result.Add((ca, cb));
        }
        return result;
    }

    static void AddCanonical(List<Vector3> list, Vector3 p, float dist)
    {
        foreach (var q in list)
            if (Dist2D(p, q) < dist) return;
        list.Add(p);
    }

    static Vector3 FindNearest(List<Vector3> list, Vector3 p, float dist)
    {
        float   best   = dist;
        Vector3 result = p;
        foreach (var q in list)
        {
            float d = Dist2D(p, q);
            if (d < best) { best = d; result = q; }
        }
        return result;
    }

    // ── step 5: grid snap ─────────────────────────────────────────────────────

    List<(Vector3, Vector3)> GridSnapAll(List<(Vector3, Vector3)> segs, float g)
    {
        var result = new List<(Vector3, Vector3)>(segs.Count);
        foreach (var (a, b) in segs)
            result.Add((GridSnap(a, g), GridSnap(b, g)));
        return result;
    }

    static Vector3 GridSnap(Vector3 p, float g) =>
        new Vector3(Mathf.Round(p.x / g) * g, 0f, Mathf.Round(p.z / g) * g);

    // ── step 6: filter degenerate / duplicate segments ────────────────────────

    List<(Vector3, Vector3)> FilterSegments(List<(Vector3, Vector3)> segs, float minLen)
    {
        var result = new List<(Vector3, Vector3)>();
        foreach (var (a, b) in segs)
        {
            if (Dist2D(a, b) < minLen) continue;

            bool dup = false;
            foreach (var (x, y) in result)
            {
                if ((Close(a, x) && Close(b, y)) || (Close(a, y) && Close(b, x)))
                { dup = true; break; }
            }
            if (!dup) result.Add((a, b));
        }
        return result;
    }

    // ── step 5: auto-close open polygon ──────────────────────────────────────

    /// Finds the two open endpoints of a near-closed polygon and connects them
    /// with a closing segment so the room has no gap.
    /// An "open end" is an endpoint that appears only once across all segments.
    List<(Vector3, Vector3)> AutoClose(List<(Vector3, Vector3)> segs, float thresh)
    {
        if (segs.Count < 2) return segs;

        // Count how many times each endpoint appears (merged with tolerance).
        var pts    = new List<Vector3>();
        var counts = new List<int>();

        void Tally(Vector3 p)
        {
            float tol = MergeEndpointDist * 0.5f;
            for (int i = 0; i < pts.Count; i++)
            {
                if (Dist2D(pts[i], p) < tol) { counts[i]++; return; }
            }
            pts.Add(p);
            counts.Add(1);
        }

        foreach (var (a, b) in segs) { Tally(a); Tally(b); }

        // Open ends appear exactly once (they connect to only one segment).
        var openEnds = new List<Vector3>();
        for (int i = 0; i < pts.Count; i++)
            if (counts[i] == 1) openEnds.Add(pts[i]);

        // Need exactly 2 open ends within the auto-close threshold.
        if (openEnds.Count != 2) return segs;
        if (Dist2D(openEnds[0], openEnds[1]) > thresh) return segs;

        // Add a straight closing segment between the two open ends.
        var result = new List<(Vector3, Vector3)>(segs) { (openEnds[0], openEnds[1]) };
        return result;
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    static float Dist2D(Vector3 a, Vector3 b)
    {
        float dx = a.x - b.x, dz = a.z - b.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    static bool Close(Vector3 a, Vector3 b, float tol = 0.01f) => Dist2D(a, b) < tol;
}
