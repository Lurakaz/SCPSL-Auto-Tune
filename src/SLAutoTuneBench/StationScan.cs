using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using LabApi.Features.Wrappers;
using MapGeneration;
using UnityEngine;

namespace SLAutoTuneBench
{
    /// <summary>
    /// A fixed benchmark station: a room, the camera's floor point in it and the floor area the scene may use, all in
    /// room-local metres (rooms are only turned about the vertical axis, so the layout is the same however the map
    /// generator turned the room).
    /// </summary>
    internal sealed class StationDef
    {
        public string Label;
        public string RoomName;
        public float X, Y, Z;
        public float MinX, MaxX, MinZ, MaxZ;
        /// <summary>Room-local x,z pairs where the map generator may or may not place a structure (generator, pedestal).</summary>
        public float[] StructureSpots = new float[0];
        /// <summary>Close and lock the doors that lead out of the room, so the view never reaches a neighbouring room.</summary>
        public bool LockOuterDoors;
        /// <summary>Room-local x,z pairs of the room's doorways (a door there is locked too, whatever rooms it lists).</summary>
        public float[] ConnectorSpots = new float[0];

        /// <summary>
        /// HCZ: the ground floor of the MicroHID room. Every map has it; it has the most open flat floor of all HCZ
        /// rooms (no pit, ledge or railing) and the most lights, no armory and no random clutter. Its two doors to the
        /// corridors are locked shut, and the two spots where the map may place a generator or an SCP pedestal are
        /// kept empty (both are random per round).
        /// </summary>
        public static readonly StationDef MicroHid = new StationDef
        {
            Label = "hcz", RoomName = Settings.DefaultHczRoom, X = 0f, Y = 0f, Z = 0.25f,
            MinX = -7.3f, MaxX = 7.3f, MinZ = -7.3f, MaxZ = 7.3f,
            StructureSpots = new[] { 4.39f, -3.63f, -4.48f, 2.53f },
            LockOuterDoors = true,
            ConnectorSpots = new[] { -7.5f, 0f, 7.5f, 0f },
        };

        /// <summary>
        /// Surface: the helipad yard, the open flat area where MTF arrive, west of the landing pad (the helicopter's
        /// colliders stay out of the scene). The station used to be the player's spawn point there, which the game picks
        /// at random inside the yard on every spawn.
        /// </summary>
        public static readonly StationDef Surface = new StationDef
        {
            Label = "surface", RoomName = "Outside", X = 118f, Y = -5.50f, Z = -44f,
            MinX = 108.3f, MaxX = 128.5f, MinZ = -49.6f, MaxZ = -37.4f,
        };

        /// <summary>Any other HCZ room (settings override): its own centre and inner area, nothing else known.</summary>
        public static StationDef Generic(string roomName) => new StationDef
        {
            Label = "hcz", RoomName = roomName, X = 0f, Y = 0f, Z = 0f,
            MinX = -7.3f, MaxX = 7.3f, MinZ = -7.3f, MaxZ = 7.3f, LockOuterDoors = true,
        };
    }

    /// <summary>A walk-in lane: start, near death point and (if the floor allows) far death point (floor points, world space).</summary>
    internal struct Lane
    {
        public Vector3 Start, Near, Far;
        public bool HasFar;
    }

    /// <summary>A patrol segment (floor points, world space).</summary>
    internal struct Segment
    {
        public Vector3 A, B;
    }

    /// <summary>
    /// The scene of one station, built once per run from the real map by <see cref="StationScan"/>: every place an
    /// item, a grenade, a dummy or a body can be is a floor spot that was checked first. Same map, same layout.
    /// </summary>
    internal sealed class StationLayout
    {
        public string Label = "";
        public string RoomName = "";
        public Room Room;
        public Vector3 Floor;
        public int Cells, Floors, Walkable, Area;
        public float Shift;
        public readonly List<Vector3> Items = new List<Vector3>();
        public readonly List<float> ItemYaw = new List<float>();
        public readonly List<Vector3> Frags = new List<Vector3>();
        public readonly List<Vector3> Flashes = new List<Vector3>();
        public readonly List<Lane> Lanes = new List<Lane>();
        public readonly List<Segment> Patrols = new List<Segment>();
        public readonly List<Vector3> Holds = new List<Vector3>();
        public string Problem;
        public string Canonical = "";
        /// <summary>The scanned grid (cells along x, then z; floor heights, open floor connected to the camera).</summary>
        public int GridNX, GridNZ;
        public float[] GridH;
        public bool[] GridRegion;

        public string Counts() => string.Format(CultureInfo.InvariantCulture,
            "{0}-floor={1} {0}-items={2} {0}-frags={3} {0}-flashes={4} {0}-lanes={5} {0}-far={8} {0}-patrols={6} {0}-holds={7}",
            Label, Area, Items.Count, Frags.Count, Flashes.Count, Lanes.Count, Patrols.Count, Holds.Count, Lanes.Count(x => x.HasFar));
    }

    /// <summary>
    /// Builds a <see cref="StationLayout"/> from the real collision geometry around a station: a 0.25 m grid over the
    /// station's area, each cell checked for flat floor (a ray down) and standing room (a player-sized capsule), only
    /// the floor connected to the camera's own spot kept. The spots are then picked by fixed rules from that floor,
    /// in room-local coordinates, so the same map always gives the same spots. Nothing random is involved.
    /// </summary>
    internal static class StationScan
    {
        public const float Cell = 0.25f;
        private const float RayTop = 1.9f;          // rays start this far above the camera's floor
        private const float FloorTol = 0.12f;       // floor must be this level with the camera's floor
        private const float CapsuleLow = 0.45f, CapsuleHigh = 1.75f, CapsuleRadius = 0.30f;
        // No spot this close to a door. Door colliders are left out of every query below: a door may still be moving
        // when the scan runs (the scenario closes them all just before), so only this keep-out zone stands for doors.
        private const float DoorKeepOut = 2.0f;
        private const float StructureKeepOut = 1.6f;
        private const float EyeHeight = 1.6f;

        public const float ItemGap = 1.2f, LaneGap = 2.2f, LaneWalk = 2.0f, PatrolMin = 2.0f;
        public const int MaxItems = 40, MaxFrags = 8, MaxFlashes = 4, MaxLanes = 6, MaxPatrols = 8, MaxHolds = 6;
        public const int MinItems = 20, MinFrags = 4, MinFlashes = 2, MinLanes = 3, MinPatrols = 4, MinHolds = 3;

        public static int FloorMask, ObstacleMask, VisionMask;

        /// <summary>Layer masks by layer name: a name the game does not have is left out.</summary>
        public static void InitMasks()
        {
            FloorMask = Mask("Default", "Glass", "Fence");
            ObstacleMask = Mask("Default", "Glass", "Fence", "InvisibleCollider", "CCTV", "InteractableNoPlayerCollision", "OnlyWorldCollision", "Water");
            VisionMask = Mask("Default");
        }

        private static int Mask(params string[] names)
        {
            int m = 0;
            foreach (var n in names)
            {
                int l = LayerMask.NameToLayer(n);
                if (l >= 0 && l < 32) m |= 1 << l;
            }
            return m;
        }

        private sealed class Grid
        {
            public int NX, NZ;
            public float[] H;        // floor height (world y), NaN = no floor
            public bool[] Walk;      // floor with standing room
            public bool[] Region;    // walkable, away from doors and structures, connected to the camera
            public float[] Clear;    // metres to the nearest cell outside the region
            public bool[] Flat;      // the cell and its 8 neighbours are region and level within 2 cm
            public sbyte[] Vis;      // 0 unknown, 1 visible from the camera's eye, -1 not
            public float[] LX, LZ;   // room-local cell centre
            public int Camera = -1;
        }

        public static StationLayout Build(StationDef def, Room room, IList<Door> doors)
        {
            var L = new StationLayout { Label = def.Label, RoomName = def.RoomName, Room = room };
            var tf = room.Transform;
            Func<float, float, float, Vector3> W = (x, y, z) => tf.TransformPoint(new Vector3(x, y, z));
            var c = W(def.X, def.Y, def.Z);
            L.Floor = c;

            var g = new Grid();
            g.NX = (int)Math.Ceiling((def.MaxX - def.MinX) / Cell);
            g.NZ = (int)Math.Ceiling((def.MaxZ - def.MinZ) / Cell);
            int n = g.NX * g.NZ;
            g.H = new float[n]; g.Walk = new bool[n]; g.Region = new bool[n]; g.Clear = new float[n];
            g.Flat = new bool[n]; g.Vis = new sbyte[n]; g.LX = new float[n]; g.LZ = new float[n];
            L.Cells = n;

            // Door and structure keep-out zones (world x,z).
            var keepOut = new List<KeyValuePair<Vector3, float>>();
            foreach (var d in doors)
            {
                if (d == null) continue;
                Vector3 p;
                try { if (d.IsDestroyed) continue; p = d.Position; }
                catch { continue; }
                if (Math.Abs(p.y - c.y) <= 2.0f) keepOut.Add(new KeyValuePair<Vector3, float>(p, DoorKeepOut));
            }
            for (int i = 0; i + 1 < def.StructureSpots.Length; i += 2)
                keepOut.Add(new KeyValuePair<Vector3, float>(W(def.StructureSpots[i], def.Y, def.StructureSpots[i + 1]), StructureKeepOut));

            var down = new Vector3(0, -1, 0);
            for (int j = 0; j < g.NZ; j++)
            for (int i = 0; i < g.NX; i++)
            {
                int k = j * g.NX + i;
                float lx = def.MinX + (i + 0.5f) * Cell, lz = def.MinZ + (j + 0.5f) * Cell;
                g.LX[k] = lx; g.LZ[k] = lz;
                g.H[k] = float.NaN;
                var w = W(lx, def.Y, lz);
                RaycastHit hit;
                if (!Physics.Raycast(new Vector3(w.x, c.y + RayTop, w.z), down, out hit, RayTop + 0.7f, FloorMask, QueryTriggerInteraction.Ignore)) continue;
                if (hit.normal.y < 0.92f) continue;
                float h = hit.point.y;
                if (Math.Abs(h - c.y) > FloorTol) continue;
                g.H[k] = h;
                L.Floors++;
                if (Physics.CheckCapsule(new Vector3(w.x, h + CapsuleLow, w.z), new Vector3(w.x, h + CapsuleHigh, w.z), CapsuleRadius, ObstacleMask, QueryTriggerInteraction.Ignore)) continue;
                bool kept = true;
                foreach (var ko in keepOut)
                {
                    float dx = w.x - ko.Key.x, dz = w.z - ko.Key.z;
                    if (dx * dx + dz * dz < ko.Value * ko.Value) { kept = false; break; }
                }
                g.Walk[k] = kept;
                if (kept) L.Walkable++;
            }

            // The camera's own cell, or the nearest walkable one with room around it (within 3 m).
            int cam = CellOf(g, def, def.X, def.Z);
            if (cam < 0 || !g.Walk[cam])
            {
                int best = -1; float bd = float.MaxValue;
                for (int k = 0; k < n; k++)
                {
                    if (!g.Walk[k]) continue;
                    float dx = g.LX[k] - def.X, dz = g.LZ[k] - def.Z, d2 = dx * dx + dz * dz;
                    if (d2 > 9f || d2 >= bd) continue;
                    if (!AllWalk(g, k, 2)) continue;
                    best = k; bd = d2;
                }
                cam = best;
                if (cam < 0)
                {
                    L.Problem = $"no floor at the {def.Label} station";
                    return L;
                }
                L.Shift = (float)Math.Sqrt(bd);
                c = W(g.LX[cam], def.Y, g.LZ[cam]);
                c.y = g.H[cam];
                L.Floor = c;
            }
            else
            {
                c.y = g.H[cam];
                L.Floor = c;
            }
            g.Camera = cam;

            // Floor connected to the camera's cell (4-neighbours, level steps only).
            var q = new Queue<int>();
            g.Region[cam] = true;
            q.Enqueue(cam);
            while (q.Count > 0)
            {
                int k = q.Dequeue();
                int i = k % g.NX, j = k / g.NX;
                for (int s = 0; s < 4; s++)
                {
                    int ii = i + (s == 0 ? 1 : s == 1 ? -1 : 0), jj = j + (s == 2 ? 1 : s == 3 ? -1 : 0);
                    if (ii < 0 || jj < 0 || ii >= g.NX || jj >= g.NZ) continue;
                    int kk = jj * g.NX + ii;
                    if (g.Region[kk] || !g.Walk[kk] || Math.Abs(g.H[kk] - g.H[k]) > 0.05f) continue;
                    g.Region[kk] = true;
                    q.Enqueue(kk);
                }
            }
            for (int k = 0; k < n; k++) if (g.Region[k]) L.Area++;
            L.GridNX = g.NX; L.GridNZ = g.NZ; L.GridH = g.H; L.GridRegion = g.Region;

            Chamfer(g);
            for (int k = 0; k < n; k++)
            {
                if (!g.Region[k]) continue;
                int i = k % g.NX, j = k / g.NX;
                bool flat = i > 0 && j > 0 && i < g.NX - 1 && j < g.NZ - 1;
                for (int dj = -1; dj <= 1 && flat; dj++)
                for (int di = -1; di <= 1 && flat; di++)
                {
                    int kk = (j + dj) * g.NX + i + di;
                    if (!g.Region[kk] || Math.Abs(g.H[kk] - g.H[k]) > 0.02f) flat = false;
                }
                g.Flat[k] = flat;
            }

            var eye = new Vector3(c.x, c.y + EyeHeight, c.z);
            Func<int, bool> visible = k =>
            {
                if (g.Vis[k] == 0)
                {
                    var p = W(g.LX[k], def.Y, g.LZ[k]);
                    g.Vis[k] = (sbyte)(Physics.Linecast(eye, new Vector3(p.x, g.H[k] + 0.6f, p.z), VisionMask, QueryTriggerInteraction.Ignore) ? -1 : 1);
                }
                return g.Vis[k] > 0;
            };
            float cx = g.LX[cam], cz = g.LZ[cam];
            Func<int, float> dist = k => (float)Math.Sqrt((g.LX[k] - cx) * (g.LX[k] - cx) + (g.LZ[k] - cz) * (g.LZ[k] - cz));
            Func<int, double> angle = k =>
            {
                double a = Math.Atan2(g.LZ[k] - cz, g.LX[k] - cx);
                return a < 0 ? a + 2 * Math.PI : a;
            };
            Func<int, Vector3> floorAt = k =>
            {
                var p = W(g.LX[k], def.Y, g.LZ[k]);
                return new Vector3(p.x, g.H[k], p.z);
            };

            var canon = new StringBuilder();
            canon.Append(def.Label).Append(':').Append(def.RoomName).Append(" cam ").Append(Cm(cx)).Append(',').Append(Cm(cz));

            // ---- lanes: walk-ins towards the camera, each with a near and a far death point ----
            var lanes = PickLanes(g, def, cam, cx, cz, dist, visible);
            foreach (var ln in lanes)
            {
                bool far = ln[2] >= 0;
                L.Lanes.Add(new Lane { Start = floorAt(ln[0]), Near = floorAt(ln[1]), Far = far ? floorAt(ln[2]) : floorAt(ln[1]), HasFar = far });
                canon.Append(" lane ").Append(Key(g, ln[0])).Append('>').Append(far ? Key(g, ln[2]) : "-").Append('>').Append(Key(g, ln[1]));
            }
            var deathCells = lanes.SelectMany(x => new[] { x[1], x[2] }).Where(x => x >= 0).ToList();

            // ---- items: nearest flat, visible floor first, ring by ring, 1.2 m apart, away from death points ----
            var itemCand = Enumerable.Range(0, n)
                .Where(k => g.Region[k] && g.Flat[k] && g.Clear[k] >= 0.40f && dist(k) >= 1.6f && dist(k) <= 8.5f)
                .OrderBy(k => (int)(dist(k) / 0.75f)).ThenBy(k => angle(k)).ThenBy(k => k).ToList();
            var items = new List<int>();
            foreach (var k in itemCand)
            {
                if (items.Count >= MaxItems) break;
                if (items.Any(o => D(g, o, k) < ItemGap)) continue;
                if (deathCells.Any(o => D(g, o, k) < 1.0f)) continue;
                if (!visible(k)) continue;
                items.Add(k);
            }
            for (int i = 0; i < items.Count; i++)
            {
                L.Items.Add(floorAt(items[i]));
                L.ItemYaw.Add((float)((i * 137.508) % 360.0));
                canon.Append(" i ").Append(Key(g, items[i]));
            }

            // ---- grenades: spread out (farthest-point), frags 4-10 m away, flashbangs as far as the floor goes ----
            var frags = FarthestPoints(g, Enumerable.Range(0, n)
                .Where(k => g.Region[k] && g.Clear[k] >= 1.0f && dist(k) >= 4f && dist(k) <= 10f && visible(k))
                .OrderByDescending(k => g.Clear[k]).ThenBy(k => k).ToList(), MaxFrags, 2.0f);
            foreach (var k in frags) { L.Frags.Add(floorAt(k)); canon.Append(" f ").Append(Key(g, k)); }
            var flashes = FarthestPoints(g, Enumerable.Range(0, n)
                .Where(k => g.Region[k] && g.Clear[k] >= 0.75f && dist(k) >= 5f && dist(k) <= 14f && visible(k))
                .OrderByDescending(k => (int)(dist(k) / 0.5f)).ThenBy(k => k).ToList(), MaxFlashes, 2.0f);
            foreach (var k in flashes) { L.Flashes.Add(floorAt(k)); canon.Append(" x ").Append(Key(g, k)); }

            // ---- patrols: sideways segments 2-8 m out, 1.2 m apart, clear of the lanes ----
            foreach (var s in PickPatrols(g, def, cam, cx, cz, dist, visible, lanes))
            {
                L.Patrols.Add(new Segment { A = floorAt(s[0]), B = floorAt(s[1]) });
                canon.Append(" p ").Append(Key(g, s[0])).Append('-').Append(Key(g, s[1]));
            }

            // ---- holds: where the other station's dummies stand, 1.5-5 m from the camera ----
            var holds = new List<int>();
            foreach (var k in Enumerable.Range(0, n)
                .Where(k => g.Region[k] && g.Flat[k] && g.Clear[k] >= 0.6f && dist(k) >= 1.5f && dist(k) <= 5f)
                .OrderBy(k => (int)(dist(k) / 0.75f)).ThenBy(k => angle(k)).ThenBy(k => k))
            {
                if (holds.Count >= MaxHolds) break;
                if (holds.Any(o => D(g, o, k) < 1.3f)) continue;
                holds.Add(k);
            }
            foreach (var k in holds) { L.Holds.Add(floorAt(k)); canon.Append(" h ").Append(Key(g, k)); }

            L.Canonical = canon.ToString();
            if (L.Items.Count < MinItems || L.Frags.Count < MinFrags || L.Flashes.Count < MinFlashes || L.Lanes.Count < MinLanes
                || L.Patrols.Count < MinPatrols || L.Holds.Count < MinHolds)
                L.Problem = $"too little open floor at the {def.Label} station ({L.Counts()})";
            return L;
        }

        // ---- helpers ------------------------------------------------------------------------------------

        private static string Cm(float v) => ((int)Math.Round(v * 100f)).ToString(CultureInfo.InvariantCulture);

        /// <summary>Room-local cell centre in cm and floor height relative to the camera's floor in cm.</summary>
        private static string Key(Grid g, int k)
            => Cm(g.LX[k]) + "," + Cm(g.LZ[k]) + "," + Cm(g.H[k] - g.H[g.Camera]);

        private static float D(Grid g, int a, int b)
        {
            float dx = g.LX[a] - g.LX[b], dz = g.LZ[a] - g.LZ[b];
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        private static int CellOf(Grid g, StationDef def, float lx, float lz)
        {
            int i = (int)Math.Floor((lx - def.MinX) / Cell), j = (int)Math.Floor((lz - def.MinZ) / Cell);
            if (i < 0 || j < 0 || i >= g.NX || j >= g.NZ) return -1;
            return j * g.NX + i;
        }

        private static bool AllWalk(Grid g, int k, int r)
        {
            int i = k % g.NX, j = k / g.NX;
            for (int dj = -r; dj <= r; dj++)
            for (int di = -r; di <= r; di++)
            {
                int ii = i + di, jj = j + dj;
                if (ii < 0 || jj < 0 || ii >= g.NX || jj >= g.NZ || !g.Walk[jj * g.NX + ii]) return false;
            }
            return true;
        }

        /// <summary>Distance (metres) from each region cell to the nearest non-region cell or the grid edge (3-4 chamfer).</summary>
        private static void Chamfer(Grid g)
        {
            const float big = 1e9f, o = Cell, d = Cell * 1.41421356f;
            int nx = g.NX, nz = g.NZ;
            var a = g.Clear;
            for (int k = 0; k < a.Length; k++) a[k] = g.Region[k] ? big : 0f;
            Func<int, int, float> at = (i, j) => i < 0 || j < 0 || i >= nx || j >= nz ? 0f : a[j * nx + i];
            for (int j = 0; j < nz; j++)
            for (int i = 0; i < nx; i++)
            {
                int k = j * nx + i;
                if (a[k] == 0f) continue;
                float v = a[k];
                v = Math.Min(v, at(i - 1, j) + o);
                v = Math.Min(v, at(i, j - 1) + o);
                v = Math.Min(v, at(i - 1, j - 1) + d);
                v = Math.Min(v, at(i + 1, j - 1) + d);
                a[k] = v;
            }
            for (int j = nz - 1; j >= 0; j--)
            for (int i = nx - 1; i >= 0; i--)
            {
                int k = j * nx + i;
                if (a[k] == 0f) continue;
                float v = a[k];
                v = Math.Min(v, at(i + 1, j) + o);
                v = Math.Min(v, at(i, j + 1) + o);
                v = Math.Min(v, at(i + 1, j + 1) + d);
                v = Math.Min(v, at(i - 1, j + 1) + d);
                a[k] = v;
            }
        }

        /// <summary>Greedy farthest-point picks from an ordered candidate list (the first is the seed).</summary>
        private static List<int> FarthestPoints(Grid g, List<int> cand, int max, float minGap)
        {
            var picked = new List<int>();
            if (cand.Count == 0) return picked;
            picked.Add(cand[0]);
            var best = cand.Select(k => D(g, k, cand[0])).ToArray();
            while (picked.Count < max)
            {
                int bi = -1; float bd = -1;
                for (int i = 0; i < cand.Count; i++)
                    if (best[i] > bd) { bd = best[i]; bi = i; }
                if (bi < 0 || bd < minGap) break;
                picked.Add(cand[bi]);
                for (int i = 0; i < cand.Count; i++) best[i] = Math.Min(best[i], D(g, cand[i], cand[bi]));
            }
            return picked;
        }

        /// <summary>Walks from cell <paramref name="from"/> along (ux, uz) while the floor stays open; returns metres.</summary>
        private static float Run(Grid g, StationDef def, int from, double ux, double uz, float maxLen, float minClear)
        {
            float len = 0;
            for (float s = Cell; s <= maxLen + 1e-3f; s += Cell)
            {
                int k = CellOf(g, def, g.LX[from] + (float)(ux * s), g.LZ[from] + (float)(uz * s));
                if (k < 0 || !g.Region[k] || g.Clear[k] < minClear) break;
                len = s;
            }
            return len;
        }

        private static int Step(Grid g, StationDef def, int from, double ux, double uz, float s)
            => CellOf(g, def, g.LX[from] + (float)(ux * s), g.LZ[from] + (float)(uz * s));

        /// <summary>
        /// Lanes: end cells 1.8-5 m from the camera; from each, the longest straight run of open floor going away from
        /// the camera (within 70 degrees of straight away; the start at least 1.5 m farther from the camera than the
        /// end, so the walker comes closer). A lane has 2 m of walk at least. Where the floor allows (4.2 m), it also
        /// has a far death point 2.2 m behind the near one, so the lane's walker can alternate and two bodies never
        /// touch. Two-point lanes first, then the longest; 1.2 m from each other and death points 2 m apart.
        /// </summary>
        private static List<int[]> PickLanes(Grid g, StationDef def, int cam, float cx, float cz, Func<int, float> dist, Func<int, bool> visible)
        {
            var cand = new List<KeyValuePair<float, int[]>>();
            int n = g.NX * g.NZ;
            for (int k = 0; k < n; k++)
            {
                if (!g.Region[k] || !g.Flat[k] || g.Clear[k] < 0.6f) continue;
                float d = dist(k);
                if (d < 1.8f || d > 5.0f) continue;
                double rx = (g.LX[k] - cx) / d, rz = (g.LZ[k] - cz) / d;
                float bestScore = 0; int[] best = null;
                for (int a = 0; a < 36; a++)
                {
                    double th = a * Math.PI / 18, ux = Math.Cos(th), uz = Math.Sin(th);
                    if (ux * rx + uz * rz < Math.Cos(70 * Math.PI / 180)) continue;
                    float len = Run(g, def, k, ux, uz, 8f, 0.45f);
                    if (len < LaneWalk - 1e-3f) continue;
                    int start = Step(g, def, k, ux, uz, len);
                    if (start < 0 || dist(start) < d + 1.5f) continue;
                    int far = -1;
                    if (len >= LaneGap + LaneWalk - 1e-3f)
                    {
                        int f = Step(g, def, k, ux, uz, LaneGap);
                        if (f >= 0 && g.Flat[f] && g.Clear[f] >= 0.6f && visible(f)) far = f;
                    }
                    float score = len + (far >= 0 ? 100f : 0f);
                    if (score <= bestScore) continue;
                    bestScore = score;
                    best = new[] { start, k, far };
                }
                if (best != null && visible(k)) cand.Add(new KeyValuePair<float, int[]>(bestScore, best));
            }
            var picked = new List<int[]>();
            foreach (var kv in cand.OrderByDescending(x => x.Key).ThenBy(x => x.Value[1]))
            {
                if (picked.Count >= MaxLanes) break;
                var ln = kv.Value;
                bool ok = true;
                foreach (var p in picked)
                {
                    if (SegDist(g, ln[0], ln[1], p[0], p[1]) < 1.2f) { ok = false; break; }
                    foreach (int a in new[] { ln[1], ln[2] })
                    foreach (int b in new[] { p[1], p[2] })
                        if (a >= 0 && b >= 0 && D(g, a, b) < 2.0f) ok = false;
                    if (!ok) break;
                }
                if (ok) picked.Add(ln);
            }
            return picked;
        }

        /// <summary>
        /// Patrols: straight runs of open floor through cells 1.8-8 m from the camera, up to 2.5 m each side of the
        /// centre, at least 2 m long, in the direction where the floor runs longest (sideways first on a tie); longest
        /// first, 0.8 m from each other and 0.7 m from the death points (they may cross a lane: dummies pass through
        /// each other, and the walkers only use their lane part of the time).
        /// </summary>
        private static List<int[]> PickPatrols(Grid g, StationDef def, int cam, float cx, float cz, Func<int, float> dist, Func<int, bool> visible, List<int[]> lanes)
        {
            var cand = new List<KeyValuePair<float, int[]>>();
            int n = g.NX * g.NZ;
            for (int k = 0; k < n; k++)
            {
                if (!g.Region[k] || g.Clear[k] < 0.6f) continue;
                float d = dist(k);
                if (d < 1.8f || d > 8.0f) continue;
                double rx = (g.LX[k] - cx) / d, rz = (g.LZ[k] - cz) / d;
                float bestLen = 0; double bestRad = 2; int[] best = null;
                for (int j = 0; j < 8; j++)
                {
                    double th = j * Math.PI / 8, ux = Math.Cos(th), uz = Math.Sin(th);
                    float a = Run(g, def, k, -ux, -uz, 2.5f, 0.45f), b = Run(g, def, k, ux, uz, 2.5f, 0.45f);
                    if (a + b < PatrolMin - 1e-3f) continue;
                    double rad = Math.Abs(ux * rx + uz * rz);
                    if (a + b < bestLen - 1e-3f || (Math.Abs(a + b - bestLen) <= 1e-3f && rad >= bestRad)) continue;
                    int ka = Step(g, def, k, -ux, -uz, a), kb = Step(g, def, k, ux, uz, b);
                    if (ka < 0 || kb < 0) continue;
                    bestLen = a + b; bestRad = rad;
                    best = new[] { ka, kb, k };
                }
                if (best != null) cand.Add(new KeyValuePair<float, int[]>(bestLen, best));
            }
            var picked = new List<int[]>();
            foreach (var kv in cand.OrderByDescending(x => x.Key).ThenBy(x => x.Value[2]))
            {
                if (picked.Count >= MaxPatrols) break;
                var s = kv.Value;
                if (!visible(s[2])) continue;
                bool ok = true;
                foreach (var p in picked)
                    if (SegDist(g, s[0], s[1], p[0], p[1]) < 0.8f) { ok = false; break; }
                foreach (var ln in lanes)
                    foreach (int dp in new[] { ln[1], ln[2] })
                        if (ok && dp >= 0 && SegDist(g, s[0], s[1], dp, dp) < 0.7f) ok = false;
                if (ok) picked.Add(s);
            }
            return picked;
        }

        /// <summary>Shortest distance between segments a0-a1 and b0-b1 (room-local x,z).</summary>
        private static float SegDist(Grid g, int a0, int a1, int b0, int b1)
        {
            double ax = g.LX[a0], az = g.LZ[a0], bx = g.LX[a1], bz = g.LZ[a1];
            double cx = g.LX[b0], cz = g.LZ[b0], dx = g.LX[b1], dz = g.LZ[b1];
            if (Cross(ax, az, bx, bz, cx, cz) * Cross(ax, az, bx, bz, dx, dz) < 0 && Cross(cx, cz, dx, dz, ax, az) * Cross(cx, cz, dx, dz, bx, bz) < 0)
                return 0f;
            return (float)Math.Min(Math.Min(PtSeg(ax, az, cx, cz, dx, dz), PtSeg(bx, bz, cx, cz, dx, dz)),
                                   Math.Min(PtSeg(cx, cz, ax, az, bx, bz), PtSeg(dx, dz, ax, az, bx, bz)));
        }

        private static double Cross(double ax, double az, double bx, double bz, double px, double pz)
            => (bx - ax) * (pz - az) - (bz - az) * (px - ax);

        private static double PtSeg(double px, double pz, double ax, double az, double bx, double bz)
        {
            double vx = bx - ax, vz = bz - az, l2 = vx * vx + vz * vz;
            double t = l2 <= 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((px - ax) * vx + (pz - az) * vz) / l2));
            double qx = ax + t * vx - px, qz = az + t * vz - pz;
            return Math.Sqrt(qx * qx + qz * qz);
        }

        /// <summary>FNV-1a 64 of the canonical layouts: identical for identical scenes, 16 hex digits.</summary>
        public static string Fingerprint(params StationLayout[] layouts)
        {
            ulong h = 14695981039346656037UL;
            foreach (var l in layouts)
                foreach (char ch in (l?.Canonical ?? "-") + "|")
                {
                    h ^= ch;
                    h *= 1099511628211UL;
                }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }
    }
}
