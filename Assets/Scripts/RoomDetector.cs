using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Detects closed rooms by treating wall endpoints as a planar graph
/// and finding all bounded faces (interior polygons).
///
/// Algorithm: for each directed edge (u→v), rotate CCW around v from
/// direction v→u to find the next edge — this traces the face to the LEFT
/// of u→v. Faces with positive signed area are interior rooms.
/// </summary>
public class RoomDetector
{
    public class Room
    {
        public List<Vector2> polygon;   // XZ coordinates
        public Vector2       center;
        public float         areaSqM;   // square metres (1 unit = 1 m)
    }

    public List<Room> Rooms { get; private set; } = new();

    private readonly List<Vector2>              pts = new();
    private readonly Dictionary<int, List<int>> adj = new();

    // ── public API ────────────────────────────────────────────────────────────

    public void Rebuild(List<GameObject> walls)
    {
        pts.Clear();
        adj.Clear();
        Rooms.Clear();

        // Phase 1: collect all wall endpoints as graph nodes
        var rawSegs = new List<(int a, int b)>();
        foreach (var wall in walls)
        {
            var t  = wall.transform;
            float hl = t.localScale.z * 0.5f;
            int ai = GetOrAdd(new Vector2(t.position.x - t.forward.x * hl,
                                          t.position.z - t.forward.z * hl));
            int bi = GetOrAdd(new Vector2(t.position.x + t.forward.x * hl,
                                          t.position.z + t.forward.z * hl));
            if (ai != bi) rawSegs.Add((ai, bi));
        }

        if (pts.Count < 3) return;

        // Phase 2: split segments at T-junctions and build adjacency.
        // A T-junction exists when a vertex lies on the interior of a segment
        // (e.g. one wall's endpoint touches the middle of another wall).
        foreach (var (a, b) in rawSegs)
        {
            Vector2 pa = pts[a], pb = pts[b];
            Vector2 ab = pb - pa;
            float   abLen2 = ab.sqrMagnitude;
            if (abLen2 < 0.0001f) continue;

            // Find all points that project strictly onto this segment (not at endpoints)
            var splits = new List<(int idx, float t)>();
            for (int i = 0; i < pts.Count; i++)
            {
                if (i == a || i == b) continue;
                float   t    = Vector2.Dot(pts[i] - pa, ab) / abLen2;
                if (t < 0.01f || t > 0.99f) continue;          // outside or at endpoint
                Vector2 proj = pa + ab * t;
                if (Vector2.Distance(pts[i], proj) < 0.06f)    // within 6 cm of segment
                    splits.Add((i, t));
            }

            // Build edge chain: a → split0 → split1 → … → b
            splits.Sort((x, y) => x.t.CompareTo(y.t));
            var chain = new List<int>(splits.Count + 2) { a };
            foreach (var (idx, _) in splits) chain.Add(idx);
            chain.Add(b);

            for (int k = 0; k < chain.Count - 1; k++)
            {
                int u = chain[k], v = chain[k + 1];
                if (!adj[u].Contains(v)) adj[u].Add(v);
                if (!adj[v].Contains(u)) adj[v].Add(u);
            }
        }

        // Trace all faces (primary algorithm)
        var usedEdges = new HashSet<(int, int)>();
        for (int u = 0; u < pts.Count; u++)
        {
            foreach (int v in adj[u])
            {
                if (usedEdges.Contains((u, v))) continue;

                var face = TraceFace(u, v, usedEdges);
                if (face == null || face.Count < 3) continue;

                float area = SignedArea(face);
                if (area > 0.05f)   // positive = interior face (room)
                {
                    var poly   = new List<Vector2>(face.Count);
                    var center = Vector2.zero;
                    foreach (int idx in face) { poly.Add(pts[idx]); center += pts[idx]; }
                    center /= face.Count;
                    Rooms.Add(new Room { polygon = poly, center = center, areaSqM = area });
                }
            }
        }

        // Fallback: если по какой‑то причине основной обход граней
        // не нашёл ни одной комнаты (Rooms.Count == 0), пробуем
        // более простой перебор всех циклов в графе смежности.
        if (Rooms.Count == 0 && pts.Count >= 3)
        {
            DetectRoomsBySimpleCycles();
        }

        // На всякий случай убираем «комнаты», которые на самом деле
        // являются объединением нескольких меньших (их центры лежат
        // внутри крупного полигона).
        FilterCompositeRooms();
    }

    // ── face traversal ────────────────────────────────────────────────────────

    List<int> TraceFace(int startU, int startV, HashSet<(int, int)> used)
    {
        var face = new List<int>();
        int u = startU, v = startV;
        int maxIter = pts.Count * 2 + 10;

        do
        {
            if (used.Contains((u, v))) return null;
            used.Add((u, v));
            face.Add(u);

            int w = NextCCW(u, v);
            if (w < 0) return null;  // dead end
            u = v;
            v = w;
        }
        while ((u != startU || v != startV) && --maxIter > 0);

        return maxIter > 0 ? face : null;
    }

    /// <summary>
    /// From vertex v, having come from u, find the next vertex by rotating
    /// CCW from direction v→u. This traces the face to the LEFT of edge u→v.
    /// </summary>
    int NextCCW(int u, int v)
    {
        Vector2 refDir   = pts[u] - pts[v];          // direction v → u
        float   refAngle = Mathf.Atan2(refDir.y, refDir.x) * Mathf.Rad2Deg;

        int   best      = -1;
        float bestDist  = float.MaxValue;

        foreach (int w in adj[v])
        {
            Vector2 dir   = pts[w] - pts[v];
            float   angle = Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg;
            float   dist  = angle - refAngle;
            if (dist <= 0f) dist += 360f;   // normalize to (0°, 360°]

            if (dist < bestDist) { bestDist = dist; best = w; }
        }

        // If the only option is to go straight back and it's already used, bail
        if (best == u && adj[v].Count == 1) return -1;
        return best;
    }

    // ── geometry ──────────────────────────────────────────────────────────────

    /// <summary>Shoelace formula. Positive = CCW = interior face.</summary>
    float SignedArea(List<int> face)
    {
        float area = 0f;
        int   n    = face.Count;
        for (int i = 0; i < n; i++)
        {
            Vector2 a = pts[face[i]];
            Vector2 b = pts[face[(i + 1) % n]];
            area += a.x * b.y - b.x * a.y;
        }
        return area * 0.5f;
    }

    // Удаляем «комнаты», которые содержат в себе другие комнаты.
    // Для простых планировок это позволяет избавиться от ложных
    // больших циклов, охватывающих несколько реальных помещений.
    void FilterCompositeRooms()
    {
        int n = Rooms.Count;
        if (n <= 1) return;

        var keep = new bool[n];
        for (int i = 0; i < n; i++) keep[i] = true;

        for (int i = 0; i < n; i++)
        {
            if (!keep[i]) continue;

            for (int j = 0; j < n; j++)
            {
                if (i == j) continue;

                var big  = Rooms[i];
                var small = Rooms[j];

                if (big.areaSqM > small.areaSqM + 0.05f &&
                    PointInPolygon(small.center, big.polygon))
                {
                    // i‑тая «комната» покрывает j‑тую полностью —
                    // считаем её объединением нескольких помещений
                    // и убираем из списка.
                    keep[i] = false;
                    break;
                }
            }
        }

        // Проверяем, есть ли хоть одно «лишнее» помещение
        bool hasRemoved = false;
        for (int i = 0; i < n; i++)
        {
            if (!keep[i])
            {
                hasRemoved = true;
                break;
            }
        }

        // Пересобираем список с учётом маски keep[]
        if (!hasRemoved) return;

        var filtered = new List<Room>();
        for (int i = 0; i < n; i++)
        {
            if (keep[i]) filtered.Add(Rooms[i]);
        }
        Rooms = filtered;
    }

    // ── fallback: simple cycle enumeration ───────────────────────────────────

    void DetectRoomsBySimpleCycles()
    {
        // Сет для дедупликации одних и тех же циклов
        var seen = new HashSet<string>();
        int n = pts.Count;
        int maxLen = Mathf.Min(32, n * 4); // защитный лимит на длину цикла

        for (int start = 0; start < n; start++)
        {
            var path = new List<int>();
            DFSFindCycles(start, start, -1, path, seen, maxLen);
        }
    }

    void DFSFindCycles(int current, int target, int parent,
                       List<int> path, HashSet<string> seen, int maxLen)
    {
        path.Add(current);
        if (path.Count > maxLen)
        {
            path.RemoveAt(path.Count - 1);
            return;
        }

        foreach (int next in adj[current])
        {
            if (next == parent) continue;

            if (next == target && path.Count >= 3)
            {
                // Нашли цикл (path описывает петлю, замыкаемую в target)
                AddRoomFromCycle(path, seen);
                continue;
            }

            if (path.Contains(next)) continue; // только простые циклы

            DFSFindCycles(next, target, current, path, seen, maxLen);
        }

        path.RemoveAt(path.Count - 1);
    }

    void AddRoomFromCycle(List<int> cyclePath, HashSet<string> seen)
    {
        int count = cyclePath.Count;
        if (count < 3) return;

        // Нормализуем цикл (без явного повторения стартовой вершины в конце)
        // для дедупликации: выбираем минимальный индекс как старт
        int minIndex = 0;
        for (int i = 1; i < count; i++)
        {
            if (cyclePath[i] < cyclePath[minIndex]) minIndex = i;
        }

        var fwd = new System.Text.StringBuilder();
        var bwd = new System.Text.StringBuilder();
        for (int i = 0; i < count; i++)
        {
            int idxF = cyclePath[(minIndex + i) % count];
            int idxB = cyclePath[(minIndex - i + count) % count];
            fwd.Append(idxF).Append(',');
            bwd.Append(idxB).Append(',');
        }

        string key = System.String.CompareOrdinal(fwd.ToString(), bwd.ToString()) <= 0
            ? fwd.ToString()
            : bwd.ToString();

        if (seen.Contains(key)) return;
        seen.Add(key);

        // Посчитаем площадь и создадим комнату
        float area = SignedArea(cyclePath);
        float absArea = Mathf.Abs(area);
        if (absArea <= 0.05f) return;

        bool ccw = area > 0f;
        var poly = new List<Vector2>(count);
        Vector2 center = Vector2.zero;

        if (ccw)
        {
            for (int i = 0; i < count; i++)
            {
                Vector2 p = pts[cyclePath[i]];
                poly.Add(p);
                center += p;
            }
        }
        else
        {
            // Разворачиваем, чтобы обеспечить CCW‑ориентацию
            for (int i = count - 1; i >= 0; i--)
            {
                Vector2 p = pts[cyclePath[i]];
                poly.Add(p);
                center += p;
            }
        }

        center /= count;
        Rooms.Add(new Room { polygon = poly, center = center, areaSqM = absArea });
    }

    // ── triangulation (ear-clipping) ──────────────────────────────────────────

    /// <summary>
    /// Triangulates a simple CCW polygon using ear-clipping.
    /// Returns triangle indices into the polygon list.
    /// Winding is reversed so normals face UP (+Y) in Unity's XZ plane.
    /// </summary>
    public static int[] Triangulate(List<Vector2> poly)
    {
        int n = poly.Count;
        if (n < 3) return System.Array.Empty<int>();
        if (n == 3) return new[] { 0, 2, 1 }; // reversed for upward normal

        var idx    = new List<int>(n);
        for (int i = 0; i < n; i++) idx.Add(i);
        var result = new List<int>(n * 3);

        int maxIter = n * n;
        while (idx.Count > 3 && maxIter-- > 0)
        {
            bool earFound = false;
            int  cnt      = idx.Count;

            for (int i = 0; i < cnt; i++)
            {
                int pi = idx[(i - 1 + cnt) % cnt];
                int ci = idx[i];
                int ni = idx[(i + 1) % cnt];

                Vector2 a = poly[pi], b = poly[ci], c = poly[ni];

                // Convex vertex check for CCW polygon: cross > 0
                if (Cross(b - a, c - a) <= 0f) continue;

                // Ear check: no other vertex inside triangle a-b-c
                bool clean = true;
                for (int j = 0; j < cnt; j++)
                {
                    int ji = idx[j];
                    if (ji == pi || ji == ci || ji == ni) continue;
                    if (PointInTriangle(poly[ji], a, b, c)) { clean = false; break; }
                }

                if (clean)
                {
                    // Reversed winding (pi→ni→ci) so normal faces +Y in XZ plane
                    result.Add(pi); result.Add(ni); result.Add(ci);
                    idx.RemoveAt(i);
                    earFound = true;
                    break;
                }
            }
            if (!earFound) break; // degenerate polygon
        }

        if (idx.Count == 3)
        {
            result.Add(idx[0]); result.Add(idx[2]); result.Add(idx[1]);
        }

        return result.ToArray();
    }

    static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

    static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float d1 = Cross(b - a, p - a);
        float d2 = Cross(c - b, p - b);
        float d3 = Cross(a - c, p - c);
        bool  neg = d1 < 0 || d2 < 0 || d3 < 0;
        bool  pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    // Стандартный алгоритм «ray casting» для проверки точки внутри полигона.
    static bool PointInPolygon(Vector2 p, List<Vector2> poly)
    {
        bool inside = false;
        int  n      = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            Vector2 pi = poly[i];
            Vector2 pj = poly[j];

            bool intersect = ((pi.y > p.y) != (pj.y > p.y)) &&
                             (p.x < (pj.x - pi.x) * (p.y - pi.y) / (pj.y - pi.y + 1e-6f) + pi.x);
            if (intersect)
                inside = !inside;
        }
        return inside;
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    int GetOrAdd(Vector2 p)
    {
        // Round to 5 cm to avoid floating-point mismatches
        float rx = Mathf.Round(p.x * 20f) / 20f;
        float ry = Mathf.Round(p.y * 20f) / 20f;
        var   rp = new Vector2(rx, ry);

        for (int i = 0; i < pts.Count; i++)
            if (Vector2.Distance(pts[i], rp) < 0.01f) return i;

        int idx = pts.Count;
        pts.Add(rp);
        adj[idx] = new List<int>();
        return idx;
    }
}
