using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

/// <summary>
/// Detects closed rooms from wall segments by:
/// 1) extracting wall centerline segments,
/// 2) splitting them at intersections / T-junctions / near-junctions,
/// 3) building a planar graph,
/// 4) extracting bounded faces,
/// 5) removing the outer face and duplicates.
/// 
/// Unity plane: XZ => internally stored as Vector2(X,Z)
/// 1 unit = 1 meter.
/// </summary>
public class RoomDetector
{
    public class Room
    {
        public List<Vector2> polygon;   // XZ coordinates
        public Vector2 center;
        public float areaSqM;
    }

    public List<Room> Rooms { get; private set; } = new();

    // -----------------------------
    // Tunables
    // -----------------------------
    const float SnapGrid = 0.05f;          // 5 cm coordinate snapping
    const float SamePointTol = 0.03f;      // 3 cm equality tolerance
    const float PointOnSegTol = 0.08f;     // 8 cm point-to-segment tolerance
    const float MinSegmentLen = 0.03f;     // ignore tiny segments
    const float MinRoomArea = 0.05f;       // ignore microscopic faces
    const float GeomEps = 1e-5f;
    const float ColinearGapTol = 0.6f;     // close gaps between colinear segment endpoints (e.g. T3–T4)

    // Graph data
    private readonly List<Vector2> pts = new();
    private readonly Dictionary<int, List<int>> adj = new();

    struct Segment2D
    {
        public Vector2 A;
        public Vector2 B;

        public Segment2D(Vector2 a, Vector2 b)
        {
            A = a;
            B = b;
        }
    }

    struct HalfEdge : IEquatable<HalfEdge>
    {
        public int From;
        public int To;

        public HalfEdge(int from, int to)
        {
            From = from;
            To = to;
        }

        public bool Equals(HalfEdge other) => From == other.From && To == other.To;
        public override bool Equals(object obj) => obj is HalfEdge other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(From, To);
    }

    // =========================================================
    // Public API
    // =========================================================

    public void Rebuild(List<GameObject> walls)
    {
        Rooms.Clear();
        pts.Clear();
        adj.Clear();

        if (walls == null || walls.Count == 0)
            return;

        var rawWalls = ExtractWallSegments(walls);
        if (rawWalls.Count == 0)
            return;

        var splitSegments = SplitWalls(rawWalls);
        if (splitSegments.Count == 0)
            return;

        BuildGraphFromSegments(splitSegments);
        CloseColinearGaps(splitSegments);

        if (pts.Count < 3)
            return;

        var faces = ExtractFaces();
        if (faces.Count == 0)
            return;

        foreach (var face in faces)
        {
            float signedArea = SignedArea(face);
            float absArea = Mathf.Abs(signedArea);

            if (absArea < MinRoomArea)
                continue;

            // The outer (unbounded) face is always traced CW → negative signed area.
            // Inner rooms are traced CCW → positive signed area.
            // Exclude the outer face by sign, not by max-area heuristic — the max-area
            // approach incorrectly drops the only room when there is a single rectangle
            // because the inner and outer faces have identical absolute areas.
            if (signedArea <= 0f)
                continue;

            var normalized = NormalizePolygon(face);
            if (normalized.Count < 3)
                continue;

            float finalArea = Mathf.Abs(SignedArea(normalized));
            if (finalArea < MinRoomArea)
                continue;

            Vector2 center = ComputeCentroidSimple(normalized);

            Rooms.Add(new Room
            {
                polygon = normalized,
                center = center,
                areaSqM = finalArea
            });
        }

        DeduplicateRoomsByPolygon();
    }

    // =========================================================
    // Phase 1: extract wall center lines
    // =========================================================

    private List<Segment2D> ExtractWallSegments(List<GameObject> walls)
    {
        var result = new List<Segment2D>();

        foreach (var wall in walls)
        {
            if (wall == null) continue;

            var t = wall.transform;
            float halfLen = t.localScale.z * 0.5f;

            Vector2 a = SnapPoint(new Vector2(
                t.position.x - t.forward.x * halfLen,
                t.position.z - t.forward.z * halfLen));

            Vector2 b = SnapPoint(new Vector2(
                t.position.x + t.forward.x * halfLen,
                t.position.z + t.forward.z * halfLen));

            if ((a - b).sqrMagnitude > MinSegmentLen * MinSegmentLen)
                result.Add(new Segment2D(a, b));
        }

        return result;
    }

    // =========================================================
    // Phase 2: split walls at all meaningful points
    // =========================================================

    private List<Segment2D> SplitWalls(List<Segment2D> walls)
    {
        var splitMap = new Dictionary<int, List<Vector2>>();

        for (int i = 0; i < walls.Count; i++)
            splitMap[i] = new List<Vector2> { walls[i].A, walls[i].B };

        for (int i = 0; i < walls.Count; i++)
        {
            for (int j = i + 1; j < walls.Count; j++)
            {
                var s1 = walls[i];
                var s2 = walls[j];

                // Proper intersections / touching / collinear overlaps
                foreach (var p in GetIntersectionPoints(s1, s2))
                {
                    AddUniquePoint(splitMap[i], p);
                    AddUniquePoint(splitMap[j], p);
                }

                // T-junctions and near-T-junctions: endpoints from one segment near the other
                TryAddEndpointAsSplit(s1.A, s2, splitMap[j]);
                TryAddEndpointAsSplit(s1.B, s2, splitMap[j]);
                TryAddEndpointAsSplit(s2.A, s1, splitMap[i]);
                TryAddEndpointAsSplit(s2.B, s1, splitMap[i]);
            }
        }

        var result = new List<Segment2D>();

        for (int i = 0; i < walls.Count; i++)
        {
            var seg = walls[i];
            var pointsOnWall = splitMap[i];

            pointsOnWall = MergeClosePoints(pointsOnWall);

            pointsOnWall.Sort((p1, p2) =>
                ParamOnSegment(seg, p1).CompareTo(ParamOnSegment(seg, p2)));

            for (int k = 0; k < pointsOnWall.Count - 1; k++)
            {
                Vector2 a = pointsOnWall[k];
                Vector2 b = pointsOnWall[k + 1];

                if ((a - b).magnitude > MinSegmentLen)
                    AddUniqueSegment(result, new Segment2D(a, b));
            }
        }

        return result;
    }

    private IEnumerable<Vector2> GetIntersectionPoints(Segment2D s1, Segment2D s2)
    {
        var result = new List<Vector2>();

        Vector2 p = s1.A;
        Vector2 r = s1.B - s1.A;
        Vector2 q = s2.A;
        Vector2 s = s2.B - s2.A;

        float rxs = Cross(r, s);
        float qpxr = Cross(q - p, r);

        // Collinear
        if (Mathf.Abs(rxs) < GeomEps && Mathf.Abs(qpxr) < GeomEps)
        {
            AddIfOnBoth(s1.A, s1, s2, result);
            AddIfOnBoth(s1.B, s1, s2, result);
            AddIfOnBoth(s2.A, s1, s2, result);
            AddIfOnBoth(s2.B, s1, s2, result);
            return result;
        }

        // Parallel non-collinear
        if (Mathf.Abs(rxs) < GeomEps)
            return result;

        float t = Cross(q - p, s) / rxs;
        float u = Cross(q - p, r) / rxs;

        if (t >= -GeomEps && t <= 1f + GeomEps && u >= -GeomEps && u <= 1f + GeomEps)
        {
            Vector2 inter = SnapPoint(p + t * r);
            AddUniquePoint(result, inter);
        }

        return result;
    }

    private void AddIfOnBoth(Vector2 p, Segment2D s1, Segment2D s2, List<Vector2> result)
    {
        if (PointNearSegment(p, s1, PointOnSegTol) && PointNearSegment(p, s2, PointOnSegTol))
            AddUniquePoint(result, SnapPoint(p));
    }

    private void TryAddEndpointAsSplit(Vector2 p, Segment2D s, List<Vector2> list)
    {
        if (PointNearSegment(p, s, PointOnSegTol))
            AddUniquePoint(list, SnapPoint(p));
    }

    private bool PointNearSegment(Vector2 p, Segment2D s, float tol)
    {
        Vector2 ab = s.B - s.A;
        float len2 = ab.sqrMagnitude;
        if (len2 < GeomEps) return false;

        float t = Vector2.Dot(p - s.A, ab) / len2;
        if (t < -0.001f || t > 1.001f) return false;

        Vector2 proj = s.A + t * ab;
        return Vector2.Distance(p, proj) <= tol;
    }

    private float ParamOnSegment(Segment2D s, Vector2 p)
    {
        Vector2 d = s.B - s.A;
        if (Mathf.Abs(d.x) >= Mathf.Abs(d.y))
            return Mathf.Abs(d.x) < GeomEps ? 0f : (p.x - s.A.x) / d.x;
        else
            return Mathf.Abs(d.y) < GeomEps ? 0f : (p.y - s.A.y) / d.y;
    }

    // =========================================================
    // Phase 3: build planar graph
    // =========================================================

    private void BuildGraphFromSegments(List<Segment2D> segs)
    {
        pts.Clear();
        adj.Clear();

        int GetIndex(Vector2 p)
        {
            for (int i = 0; i < pts.Count; i++)
            {
                if (Vector2.Distance(pts[i], p) <= SamePointTol)
                    return i;
            }

            int idx = pts.Count;
            pts.Add(p);
            adj[idx] = new List<int>();
            return idx;
        }

        foreach (var s in segs)
        {
            int a = GetIndex(s.A);
            int b = GetIndex(s.B);

            if (a == b) continue;

            if (!adj[a].Contains(b)) adj[a].Add(b);
            if (!adj[b].Contains(a)) adj[b].Add(a);
        }

        // Angular sort of neighbors around each vertex
        SortAdjacencyByAngle();
    }

    /// <summary>
    /// Closes gaps between colinear segment endpoints (e.g. T3–T4 when there is no wall between them).
    /// This allows the detector to find the "main" rectangle as a separate room from the L-shaped extension.
    /// </summary>
    private void CloseColinearGaps(List<Segment2D> segs)
    {
        for (int i = 0; i < segs.Count; i++)
        {
            for (int j = i + 1; j < segs.Count; j++)
            {
                var s1 = segs[i];
                var s2 = segs[j];
                Vector2 d1 = s1.B - s1.A;
                Vector2 d2 = s2.B - s2.A;
                if (d1.sqrMagnitude < GeomEps || d2.sqrMagnitude < GeomEps) continue;
                if (Mathf.Abs(Cross(d1, d2)) > 0.01f) continue;

                float gapBA = Vector2.Distance(s1.B, s2.A);
                float gapAB = Vector2.Distance(s1.A, s2.B);
                if (gapBA <= ColinearGapTol && gapBA > SamePointTol)
                {
                    int va = GetVertexIndex(s1.B);
                    int vb = GetVertexIndex(s2.A);
                    if (va >= 0 && vb >= 0 && va != vb)
                        AddGraphEdge(va, vb);
                }
                if (gapAB <= ColinearGapTol && gapAB > SamePointTol)
                {
                    int va = GetVertexIndex(s1.A);
                    int vb = GetVertexIndex(s2.B);
                    if (va >= 0 && vb >= 0 && va != vb)
                        AddGraphEdge(va, vb);
                }
            }
        }
        SortAdjacencyByAngle();
    }

    private int GetVertexIndex(Vector2 p)
    {
        for (int i = 0; i < pts.Count; i++)
        {
            if (Vector2.Distance(pts[i], p) <= SamePointTol)
                return i;
        }
        return -1;
    }

    private void AddGraphEdge(int a, int b)
    {
        if (a == b) return;
        if (!adj[a].Contains(b)) adj[a].Add(b);
        if (!adj[b].Contains(a)) adj[b].Add(a);
    }

    private void SortAdjacencyByAngle()
    {
        foreach (var kv in adj)
        {
            int from = kv.Key;
            kv.Value.Sort((i1, i2) =>
            {
                Vector2 d1 = pts[i1] - pts[from];
                Vector2 d2 = pts[i2] - pts[from];
                return Mathf.Atan2(d1.y, d1.x).CompareTo(Mathf.Atan2(d2.y, d2.x));
            });
        }
    }

    // =========================================================
    // Phase 4: extract faces
    // =========================================================

    private List<List<Vector2>> ExtractFaces()
    {
        var faces = new List<List<Vector2>>();
        var visited = new HashSet<HalfEdge>();

        for (int u = 0; u < pts.Count; u++)
        {
            if (!adj.ContainsKey(u)) continue;

            foreach (int v in adj[u])
            {
                var he = new HalfEdge(u, v);
                if (visited.Contains(he))
                    continue;

                var faceIdx = TraceFace(u, v, visited);
                if (faceIdx.Count < 3)
                    continue;

                var poly = new List<Vector2>(faceIdx.Count);
                foreach (int idx in faceIdx)
                    poly.Add(pts[idx]);

                float area = SignedArea(poly);
                if (Mathf.Abs(area) > MinRoomArea)
                    faces.Add(poly);
            }
        }

        return faces;
    }

    private List<int> TraceFace(int startU, int startV, HashSet<HalfEdge> visited)
    {
        var face = new List<int>();

        int u = startU;
        int v = startV;

        int maxIter = pts.Count * 4 + 20;
        int iter = 0;

        while (iter++ < maxIter)
        {
            var current = new HalfEdge(u, v);
            if (visited.Contains(current))
                break;

            visited.Add(current);
            face.Add(u);

            int next = NextFaceEdge(u, v);
            if (next < 0)
                break;

            u = v;
            v = next;

            if (u == startU && v == startV)
                break;
        }

        return face;
    }

    /// <summary>
    /// Standard face traversal step:
    /// at vertex v, coming from u, choose the previous neighbor
    /// in angular order around v. This walks one side of the face deterministically.
    /// </summary>
    private int NextFaceEdge(int u, int v)
    {
        if (!adj.TryGetValue(v, out var neighbors) || neighbors.Count == 0)
            return -1;

        int idx = neighbors.IndexOf(u);
        if (idx < 0)
            return -1;

        int nextIdx = (idx - 1 + neighbors.Count) % neighbors.Count;
        return neighbors[nextIdx];
    }

    // =========================================================
    // Geometry helpers
    // =========================================================

    private float SignedArea(List<Vector2> poly)
    {
        float area = 0f;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % n];
            area += a.x * b.y - b.x * a.y;
        }
        return area * 0.5f;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

    private Vector2 ComputeCentroidSimple(List<Vector2> poly)
    {
        Vector2 c = Vector2.zero;
        foreach (var p in poly) c += p;
        return c / Mathf.Max(1, poly.Count);
    }

    private Vector2 SnapPoint(Vector2 p)
    {
        float rx = Mathf.Round(p.x / SnapGrid) * SnapGrid;
        float ry = Mathf.Round(p.y / SnapGrid) * SnapGrid;
        return new Vector2(rx, ry);
    }

    // =========================================================
    // Polygon normalization / deduplication
    // =========================================================

    private List<Vector2> NormalizePolygon(List<Vector2> poly)
    {
        var p = RemoveConsecutiveDuplicates(poly);
        p = RemoveCollinear(p);

        if (p.Count < 3)
            return p;

        if (SignedArea(p) < 0f)
            p.Reverse();

        int start = 0;
        for (int i = 1; i < p.Count; i++)
        {
            if (p[i].x < p[start].x - 0.001f ||
                (Mathf.Abs(p[i].x - p[start].x) < 0.001f && p[i].y < p[start].y))
            {
                start = i;
            }
        }

        var rotated = new List<Vector2>(p.Count);
        for (int i = 0; i < p.Count; i++)
            rotated.Add(p[(start + i) % p.Count]);

        return rotated;
    }

    private List<Vector2> RemoveConsecutiveDuplicates(List<Vector2> poly)
    {
        var result = new List<Vector2>();
        foreach (var p in poly)
        {
            if (result.Count == 0 || Vector2.Distance(result[result.Count - 1], p) > SamePointTol)
                result.Add(p);
        }

        if (result.Count >= 2 && Vector2.Distance(result[0], result[result.Count - 1]) <= SamePointTol)
            result.RemoveAt(result.Count - 1);

        return result;
    }

    private List<Vector2> RemoveCollinear(List<Vector2> poly)
    {
        if (poly.Count < 3)
            return new List<Vector2>(poly);

        var result = new List<Vector2>();

        for (int i = 0; i < poly.Count; i++)
        {
            Vector2 prev = poly[(i - 1 + poly.Count) % poly.Count];
            Vector2 curr = poly[i];
            Vector2 next = poly[(i + 1) % poly.Count];

            float cross = Cross(curr - prev, next - curr);
            if (Mathf.Abs(cross) > 0.001f)
                result.Add(curr);
        }

        return result;
    }

    private void DeduplicateRoomsByPolygon()
    {
        var unique = new List<Room>();

        foreach (var room in Rooms)
        {
            bool exists = false;
            foreach (var other in unique)
            {
                if (PolygonsEqual(room.polygon, other.polygon))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
                unique.Add(room);
        }

        Rooms = unique;
    }

    private bool PolygonsEqual(List<Vector2> a, List<Vector2> b)
    {
        if (a.Count != b.Count)
            return false;

        for (int i = 0; i < a.Count; i++)
        {
            if (Vector2.Distance(a[i], b[i]) > SamePointTol)
                return false;
        }

        return true;
    }

    // =========================================================
    // Segment helpers
    // =========================================================

    private void AddUniquePoint(List<Vector2> list, Vector2 p)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (Vector2.Distance(list[i], p) <= SamePointTol)
                return;
        }
        list.Add(p);
    }

    private List<Vector2> MergeClosePoints(List<Vector2> points)
    {
        var result = new List<Vector2>();

        foreach (var p in points)
            AddUniquePoint(result, p);

        return result;
    }

    private void AddUniqueSegment(List<Segment2D> list, Segment2D s)
    {
        if ((s.A - s.B).magnitude <= MinSegmentLen)
            return;

        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            bool sameDir =
                Vector2.Distance(e.A, s.A) <= SamePointTol &&
                Vector2.Distance(e.B, s.B) <= SamePointTol;

            bool revDir =
                Vector2.Distance(e.A, s.B) <= SamePointTol &&
                Vector2.Distance(e.B, s.A) <= SamePointTol;

            if (sameDir || revDir)
                return;
        }

        list.Add(new Segment2D(SnapPoint(s.A), SnapPoint(s.B)));
    }

    // =========================================================
    // Triangulation
    // =========================================================

    /// <summary>
    /// Triangulates a simple CCW polygon using ear clipping.
    /// Returns triangle indices into the polygon list.
    /// Winding is reversed so normals face UP (+Y) in Unity's XZ plane.
    /// </summary>
    public static int[] Triangulate(List<Vector2> poly)
    {
        int n = poly.Count;
        if (n < 3) return Array.Empty<int>();
        if (n == 3) return new[] { 0, 2, 1 };

        var idx = new List<int>(n);
        for (int i = 0; i < n; i++) idx.Add(i);

        var result = new List<int>(n * 3);
        int maxIter = n * n;

        while (idx.Count > 3 && maxIter-- > 0)
        {
            bool earFound = false;
            int cnt = idx.Count;

            for (int i = 0; i < cnt; i++)
            {
                int pi = idx[(i - 1 + cnt) % cnt];
                int ci = idx[i];
                int ni = idx[(i + 1) % cnt];

                Vector2 a = poly[pi];
                Vector2 b = poly[ci];
                Vector2 c = poly[ni];

                if (CrossStatic(b - a, c - a) <= 0f)
                    continue;

                bool clean = true;
                for (int j = 0; j < cnt; j++)
                {
                    int ji = idx[j];
                    if (ji == pi || ji == ci || ji == ni)
                        continue;

                    if (PointInTriangle(poly[ji], a, b, c))
                    {
                        clean = false;
                        break;
                    }
                }

                if (clean)
                {
                    result.Add(pi);
                    result.Add(ni);
                    result.Add(ci);
                    idx.RemoveAt(i);
                    earFound = true;
                    break;
                }
            }

            if (!earFound)
                break;
        }

        if (idx.Count == 3)
        {
            result.Add(idx[0]);
            result.Add(idx[2]);
            result.Add(idx[1]);
        }

        return result.ToArray();
    }

    private static float CrossStatic(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

    private static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float d1 = CrossStatic(b - a, p - a);
        float d2 = CrossStatic(c - b, p - b);
        float d3 = CrossStatic(a - c, p - c);

        bool neg = d1 < 0 || d2 < 0 || d3 < 0;
        bool pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    // =========================================================
    // Optional debug helpers
    // =========================================================

    public string GetDebugReport()
    {
        var lines = new List<string>
        {
            $"Points: {pts.Count}",
            $"Rooms: {Rooms.Count}"
        };

        for (int i = 0; i < pts.Count; i++)
            lines.Add($"P{i}: ({pts[i].x:F2}; {pts[i].y:F2})");

        for (int i = 0; i < Rooms.Count; i++)
        {
            var r = Rooms[i];
            string contour = string.Join(" -> ", r.polygon.Select(p => $"({p.x:F2}; {p.y:F2})"));
            lines.Add($"Room {i + 1}: {r.areaSqM:F2} m² [{contour}]");
        }

        return string.Join("\n", lines);
    }
}