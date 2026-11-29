using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

// Creates Assets/Scenes/EcoWorld.unity: a compact, GDD-shaped world map.
//  * MainScene is never modified. EcoWorld starts as a copy of it so the working player rig, weapons, enemies, HUD,
//    clock and mechanic stations stay wired; only the old scenery (terrain, houses, roads, lamps…) is dropped.
//  * No Unity Terrain: the ground is a chunked low-poly mesh with vertex colours (EcoQuest/LowPoly Vertex Lit) and
//    mesh colliders tagged EcoGround. Roads are spline ribbons (asphalt, kerbs, pavements, markings, crossings,
//    dirt trails, streams) that follow a smoothed height field, so the town reads as streets rather than a grid.
//  * Layout (150 × 150 m, authored on a 150 m frame and scaled by L): glacier north, windy hills + grove west,
//    town centre with a roundabout, industry east, sunny meadows and the starting base south, two lakes.
//  * Run from the menu: EcoQuest > Build EcoWorld map scene.
public static partial class BuildEcoWorldMap
{
    private const string SourceScene = "Assets/Scenes/MainScene.unity";
    private const string TargetScene = "Assets/Scenes/EcoWorld.unity";
    private const string Folder = "Assets/EcoWorld/";
    private const string ResFolder = "Assets/Resources/EcoWorld/";
    private const string NatureKitFolder = "Assets/3d_nature_nature_kit_nature_stylized_lowpoly_modular_cc0_kenney_0055";
    internal const string NatureTreeFolder = NatureKitFolder + "/Models/FBX format";
    // Playable edge length in metres. Every position below is authored for 150 m and multiplied by L.
    private const float Size = 150f;
    private const float L = Size / 150f;
    private static float Border = 25.5f;   // hills/forest outside the walls, visual only
    private static float Cell = 1.5f;      // ground mesh resolution
    private const float Pave = 1.6f;      // pavement width beside urban streets
    private const float LakeApproachPavementLength = 32f;
    private const int ChunkCells = 34;
    private const float Ground0 = 22f;
    private const float WaterY = 20.6f;
    private static Vector2 Base = new Vector2(75f * L, 16f * L);
    private static Vector2 Roundabout = new Vector2(75f * L, 80f * L);
    private static float RoundaboutR = 8f;
    private static Vector2 LakeA = new Vector2(24f * L, 30f * L);
    private static Vector2 LakeB = new Vector2(127f * L, 30f * L);
    private static float LakeAR = 11f, LakeBR = 10f;
    private static Vector2 StationPad = new Vector2(96f * L, 133f * L);
    // The tank farm in Fabrikalar; reserved before the town is built so no house lands among the tanks.
    private static Rect TankFarm = new Rect(102f * L, 86f * L, 14f, 15f);
    // GDD §9: level ground beside the Dağ Deresi mouth so the small hydro plant (6×6 m) can actually be placed.
    private static Vector2 HydroPad = new Vector2(6.5f * L, 24.5f * L);
    private static string MeshDir = Folder + "Meshes/";
    private static Vector2 P(float x, float z) => new Vector2(x * L, z * L);

    // ---------------------------------------------------------------- definitions

    private sealed class RegionDef
    {
        public string name, key, tagline;
        public EcoRegionInfo.Kind kind;
        public Vector2 center, size;
        public float air, water, soil, carbon, temperature, vegetation, habitat, wind = 1f, sun = 1f;
        public bool sensitive;
        public int priority, project = -1;
        public string[] features = new string[0];
        public Color color;
    }

    private enum RoadKind { Avenue, Street, Industrial, Country, Trail, Stream, DirtyStream, Ring }

    private sealed class RoadDef
    {
        public RoadKind kind; public Vector2[] points; public bool closed; public string name;
        public readonly List<Vector2> pos = new List<Vector2>();
        public readonly List<Vector2> tan = new List<Vector2>();
        public readonly List<float> dist = new List<float>();
        public bool[] junction, nearJunction, nearPaved, nearStreet;
        public Rect bounds;
        public float Width => kind switch
        {
            RoadKind.Avenue => 6f, RoadKind.Ring => 6f, RoadKind.Street => 4.4f, RoadKind.Industrial => 5.6f,
            RoadKind.Country => 4.4f, RoadKind.Trail => 2.4f, RoadKind.Stream => 2.6f, _ => 2.2f,
        };
        public bool Paved => kind == RoadKind.Avenue || kind == RoadKind.Street || kind == RoadKind.Industrial || kind == RoadKind.Country || kind == RoadKind.Ring;
        public bool Urban => kind == RoadKind.Avenue || kind == RoadKind.Street || kind == RoadKind.Ring;
        public bool Water => kind == RoadKind.Stream || kind == RoadKind.DirtyStream;
        public RoadDef(string name, RoadKind kind, params Vector2[] points) { this.name = name; this.kind = kind; this.points = points; }
    }

    private sealed class ModelSet
    {
        public readonly List<GameObject> models = new List<GameObject>();
        public readonly List<float> heights = new List<float>();
        public float average = 1f;
        public bool Any => models.Count > 0;
    }

    private static readonly List<RegionDef> Defs = new List<RegionDef>();
    private static readonly List<RoadDef> Roads = new List<RoadDef>();
    private static readonly List<Rect> KeepOut = new List<Rect>();
    private static System.Random rng;
    private static StringBuilder report;
    private static Transform worldRoot;
    private static readonly Dictionary<string, Transform> Groups = new Dictionary<string, Transform>();
    private static readonly Dictionary<string, Material> MaterialCache = new Dictionary<string, Material>();
    private static GameObject housePrefab, lampPrefab, polePrefab, solarPrefab;

    // Height grid (vertex heights of the ground mesh) and the smoothed field roads follow.
    private static int N;                 // cells per side
    private static float Origin;          // world x/z of vertex (0,0)
    private static float[,] heights, roadField, roadDistance;
    private static float stationPadHeight;

    private static RegionDef Def(EcoRegionInfo.Kind kind) => Defs.First(d => d.kind == kind);

    // Shown names are plain words for what the place is; `key` keeps each region's original name so saves, discoveries
    // and projects still find it. Starting values are set so the map's real-world readings (PM2.5, CO₂, dissolved
    // oxygen, soil organic matter, °C) fall in believable ranges for each kind of place on a mild late-spring day.
    // Temperatures differ by only a few degrees between neighbours (heat island in town and industry, cooler wooded
    // and windy ground); the glacier surface stays just below freezing.
    private static void DefineRegions()
    {
        Defs.Clear();
        Defs.Add(new RegionDef { name = "Buzul Dağı", key = "Buzul Bölgesi", kind = EcoRegionInfo.Kind.Glacier, center = P(75, 130), size = P(150, 40), project = 5,
            tagline = "Erime riski altındaki buzul. Dünya karbonu arttıkça buz çizgisi geri çekilir.", air = 2, water = 2, soil = 0, carbon = 6,
            temperature = -3f, vegetation = 0.05f, habitat = 0.4f, sensitive = true, wind = 1.4f, sun = 0.9f, color = new Color(0.72f, 0.90f, 1.00f),
            features = new[] { "İzleme istasyonu: dünya karbonunu ölçer", "Patika şehirden kuzeye çıkar", "Soğuk: ekime uygun değil" } });
        Defs.Add(new RegionDef { name = "Rüzgâr Tepeleri", key = "Rüzgârlı Tepeler", kind = EcoRegionInfo.Kind.Wind, center = P(22, 80), size = P(44, 60), project = -1,
            tagline = "Açık tepeler. Rüzgâr türbinleri için en verimli yer.", air = 6, water = 6, soil = 6, carbon = 8,
            temperature = 15f, vegetation = 0.65f, habitat = 0.8f, wind = 1.6f, sun = 0.95f, color = new Color(0.45f, 0.82f, 0.74f),
            features = new[] { "Rüzgâr türbini verimi yüksek", "Ormana komşu: türbini ağaçlardan uzak kur" } });
        Defs.Add(new RegionDef { name = "Orman", key = "Koruluk", kind = EcoRegionInfo.Kind.Grove, center = P(22, 99), size = P(40, 20), priority = 1, project = 2,
            tagline = "Zarar görmüş ağaçlar ve sessiz bir orman. Kuşlar geri dönmeyi bekliyor.", air = 8, water = 8, soil = 22, carbon = 14,
            temperature = 16f, vegetation = 0.34f, habitat = 0.28f, sensitive = true, wind = 0.7f, sun = 0.7f, color = new Color(0.36f, 0.66f, 0.36f),
            features = new[] { "Ağaç tohumu ekmek için ideal", "Hassas habitat: büyük tesis kurma", "Kuş ve kelebekler habitatla döner" } });
        Defs.Add(new RegionDef { name = "Şehir", key = "Şehir Merkezi", kind = EcoRegionInfo.Kind.City, center = P(75, 80), size = P(62, 60), project = 4,
            tagline = "Ev, pazar ve meydan. Güvenli hazırlık alanı; çocuklar burada büyüyor.", air = 20, water = 22, soil = 20, carbon = 28,
            temperature = 18.5f, vegetation = 0.25f, habitat = 0.3f, wind = 0.6f, sun = 0.85f, color = new Color(0.95f, 0.84f, 0.55f),
            features = new[] { "Ev ve mahalle çocuğu", "Göbekli kavşak ve meydan", "Çevresel tehdit oluşmaz" } });
        Defs.Add(new RegionDef { name = "Fabrikalar", key = "Sanayi Bölgesi", kind = EcoRegionInfo.Kind.Industry, center = P(128, 80), size = P(44, 60), project = 3,
            tagline = "Filtresiz fabrikalar. Hava ve karbon kirliliğinin ana kaynağı.", air = 66, water = 55, soil = 58, carbon = 58,
            temperature = 16f, vegetation = 0.10f, habitat = 0f, wind = 0.9f, sun = 0.7f, color = new Color(0.90f, 0.48f, 0.38f),
            features = new[] { "Fabrikalara büyük filtre takılabilir", "Kirli kanal Fabrika Gölü'ne akıyor", "Teneke ve Duman görülebilir" } });
        Defs.Add(new RegionDef { name = "Güneş Ovası", key = "Güneşli Çayır", kind = EcoRegionInfo.Kind.Sun, center = P(75, 25), size = P(62, 50), project = 0,
            tagline = "Geniş açık ova. İlk güneş üretimi ve küçük tarım için ideal.", air = 5, water = 8, soil = 10, carbon = 10,
            temperature = 20f, vegetation = 0.50f, habitat = 0.7f, wind = 0.8f, sun = 1.15f, color = new Color(1.00f, 0.84f, 0.38f),
            features = new[] { "Güneş paneli verimi yüksek", "Başlangıç üssü ve atölye", "Ilık: domates ve lahana" } });
        Defs.Add(new RegionDef { name = "Balık Gölü", key = "Batı Gölü", kind = EcoRegionInfo.Kind.Lake, center = P(22, 25), size = P(44, 50), project = -1,
            tagline = "Temiz tatlı su ve balık. Su sınırlıdır, aşırı avlama.", air = 4, water = 8, soil = 6, carbon = 6,
            temperature = 18f, vegetation = 0.70f, habitat = 0.85f, sensitive = true, wind = 1.1f, sun = 1f, color = new Color(0.45f, 0.74f, 1.00f),
            features = new[] { "Temiz su ve balıkçılık", "Doğal akış: küçük hidro kurulabilir", "Hassas kıyı" } });
        Defs.Add(new RegionDef { name = "Fabrika Gölü", key = "Doğu Gölü", kind = EcoRegionInfo.Kind.Lake, center = P(128, 25), size = P(44, 50), project = 1,
            tagline = "Fabrikaların atık kanalının döküldüğü göl. Giriş kapanmalı, su arıtılmalı.", air = 22, water = 64, soil = 35, carbon = 22,
            temperature = 18f, vegetation = 0.30f, habitat = 0.1f, wind = 1f, sun = 1f, color = new Color(0.58f, 0.62f, 0.40f),
            features = new[] { "Kirletici giriş kanalı", "Salya görülebilir", "Pompa + arıtma + depo ile göle temiz dönüş" } });
    }

    // Every street now ends on another road, leaves the map (the two boulevards run on into the hills) or, for the few
    // true dead ends, in a turning circle; side streets continue south to the lake roads and trails close their loops.
    private static void DefineRoads()
    {
        Roads.Clear();
        Vector2 V(float x, float z) => new Vector2(x * L, z * L);
        Roads.Add(new RoadDef("Ana Cadde (güney)", RoadKind.Avenue, V(75, 34), V(75, 40), V(74.6f, 52), V(75, 63), V(75, 72.4f)));
        Roads.Add(new RoadDef("Ana Cadde (kuzey)", RoadKind.Avenue, V(75, 87.6f), V(75.4f, 98), V(76.4f, 106), V(77.6f, 111)));
        Roads.Add(new RoadDef("Batı Bulvarı", RoadKind.Street, V(67.4f, 80), V(60, 80.4f), V(52, 81.5f), V(46, 83.2f), V(38, 86), V(29, 89.5f), V(20, 93.2f), V(12, 96.5f), V(4, 99.8f), V(-6, 103.6f), V(-18, 107f)));
        Roads.Add(new RoadDef("Doğu Bulvarı", RoadKind.Street, V(82.6f, 80), V(90, 79.6f), V(98, 79.4f), V(106, 79.6f), V(114, 80.2f), V(122, 81.2f), V(132, 81.6f), V(142, 80.6f), V(147, 80), V(158, 79.6f), V(172, 79.2f)));
        // Four side streets leave the main cross near the town edge in a pinwheel, each bending away at its own angle.
        // The quarters between them stay deep enough (25–30 m) for a front row and back lots, like a real small town.
        Roads.Add(new RoadDef("Çınar Sokak", RoadKind.Street, V(75.6f, 101.6f), V(68, 102), V(60, 103.2f), V(52, 105.2f), V(45, 107.6f)));
        Roads.Add(new RoadDef("Lale Sokak", RoadKind.Street, V(74.8f, 57.6f), V(82, 57.2f), V(90, 56), V(98, 53.6f), V(105, 50.6f), V(107.6f, 46f), V(106.4f, 39f), V(104.8f, 33.4f)));
        Roads.Add(new RoadDef("Okul Sokağı", RoadKind.Street, V(52, 81.5f), V(51.4f, 74), V(50, 66), V(48, 58), V(46, 51.6f), V(45, 44), V(44.4f, 38), V(44.6f, 33.6f)));
        Roads.Add(new RoadDef("Fırın Sokağı", RoadKind.Street, V(98, 79.4f), V(98.6f, 87), V(100, 95), V(102, 102), V(104, 108)));
        Roads.Add(new RoadDef("Batı Göl Yolu", RoadKind.Country, V(75, 34), V(66, 33.6f), V(56, 33), V(46, 33.4f), V(37.5f, 32.6f)));
        Roads.Add(new RoadDef("Doğu Göl Yolu", RoadKind.Country, V(75, 34), V(84, 33.6f), V(94, 33), V(104, 33.2f), V(114.5f, 32.4f)));
        // Runs 3.3 m clear of Fabrika A's corners and between the tank farm and the hall (it used to clip both).
        Roads.Add(new RoadDef("Fabrika Halkası", RoadKind.Industrial, V(118, 80.8f), V(117.65f, 86), V(117.65f, 93.1f), V(118.6f, 95.5f), V(121, 96.6f),
            V(124, 97f), V(132, 97f), V(137, 96.6f), V(139.4f, 95.5f), V(140.4f, 93.1f), V(140.6f, 86.4f), V(140.4f, 81.2f)));
        Roads.Add(new RoadDef("Depo Yolu", RoadKind.Industrial, V(124, 81.4f), V(124.4f, 72), V(127.4f, 64.4f), V(132.6f, 60.4f)));
        Roads.Add(new RoadDef("Buzul Patikası", RoadKind.Trail, V(77.6f, 110), V(81, 117), V(87, 124), V(91.6f, 128.6f))); // ends at the station door, not under it
        Roads.Add(new RoadDef("Türbin Patikası", RoadKind.Trail, V(29, 89.5f), V(26, 80), V(20.5f, 72), V(17, 64), V(21, 57.4f), V(30, 55.6f), V(40, 57.4f), V(45, 60.2f), V(48.6f, 61.2f)));
        Roads.Add(new RoadDef("Orman Patikası", RoadKind.Trail, V(20, 93.2f), V(17, 100), V(23.6f, 104.4f), V(32.4f, 101.6f), V(36.4f, 95.4f), V(37.4f, 86.4f)));
        Roads.Add(new RoadDef("Batı Kıyı Patikası", RoadKind.Trail, V(37.5f, 32.6f), V(36, 22), V(27, 16.4f), V(16, 18.6f), V(11.4f, 26)));
        Roads.Add(new RoadDef("Doğu Kıyı Patikası", RoadKind.Trail, V(114.5f, 32.4f), V(118.4f, 40.6f), V(126, 43.4f), V(132, 41.6f), V(131.6f, 50f), V(132.6f, 59f)));
        // A short gravel track joins the start base to the main avenue, so the first walk into town follows a road.
        // It runs right up to the scrap row of the station (it used to stop in the grass 5 m short of the base).
        Roads.Add(new RoadDef("Üs Patikası", RoadKind.Trail, V(75, 30.4f), V(77, 26.5f), V(78.6f, 22.8f), V(79.4f, 20.2f)));
        Roads.Add(new RoadDef("Dağ Deresi", RoadKind.Stream, V(-16, 47), V(-5, 42.6f), V(3, 37.4f), V(9, 33.4f), V(14.4f, 30.6f)));
        Roads.Add(new RoadDef("Kirli Kanal", RoadKind.DirtyStream, V(135.6f, 61.4f), V(137.6f, 52), V(137.2f, 44), V(136.2f, 37), V(135.4f, 31.4f)));
        var ring = new RoadDef("Göbekli Kavşak", RoadKind.Ring) { closed = true };
        var circle = new Vector2[24];
        for (int i = 0; i < circle.Length; i++)
        {
            float a = i * Mathf.PI * 2f / circle.Length;
            circle[i] = Roundabout + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * RoundaboutR;
        }
        ring.points = circle;
        Roads.Add(ring);
    }

    // ---------------------------------------------------------------- math helpers

    private static float Smooth(float a, float b, float v)
    {
        float t = Mathf.Clamp01((v - a) / (b - a));
        return t * t * (3f - 2f * t);
    }

    private static float Fbm(float x, float z, int octaves)
    {
        float sum = 0f, amp = 1f, norm = 0f, freq = 1f;
        for (int i = 0; i < octaves; i++)
        {
            sum += Mathf.PerlinNoise(x * freq + 37.2f * i, z * freq + 91.7f * i) * amp;
            norm += amp; amp *= 0.5f; freq *= 2f;
        }
        return sum / norm;
    }

    private static float RectMask(float x, float z, float cx, float cz, float hx, float hz, float feather)
    {
        float dx = Mathf.Max(Mathf.Abs(x - cx) - hx, 0f), dz = Mathf.Max(Mathf.Abs(z - cz) - hz, 0f);
        return 1f - Smooth(0f, feather, Mathf.Sqrt(dx * dx + dz * dz));
    }

    private static float CircleMask(float x, float z, Vector2 c, float radius, float feather)
        => 1f - Smooth(radius, radius + feather, Vector2.Distance(new Vector2(x, z), c));

    private static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(1e-5f, ab.sqrMagnitude));
        return Vector2.Distance(p, a + ab * t);
    }

    private static float Outside(float x, float z) => Mathf.Max(Mathf.Max(-x, x - Size), Mathf.Max(-z, z - Size));

    /// <summary>1 on a lake's flat shore terrace (outside the water), fading to 0 where the terrace meets the hills.</summary>
    private static float ShoreTerrace(float x, float z, Vector2 c, float r)
    {
        if (r <= 0f) return 0f;
        float d = Vector2.Distance(new Vector2(x, z), c);
        return Smooth(r * 0.9f, r * 1.1f, d) * (1f - Smooth(r * 2.15f, r * 2.6f, d));
    }

    private static float LakeShape(float h, float x, float z, Vector2 c, float r)
    {
        float d = Vector2.Distance(new Vector2(x, z), c);
        // GDD v5 §21 "Geri bildirim 19": a flat shore terrace all round the lake (out to about twice its radius), so a
        // pump, treatment plant or tank fits beside the water; it also keeps the rim dry above the water plane.
        float terrace = 1f - Smooth(r * 2.15f, r * 2.6f, d);
        h = Mathf.Lerp(h, Ground0 - 0.4f, terrace);
        float bowl = 1f - Smooth(r * 0.55f, r * 1.04f, d);
        float bottom = WaterY - 3.6f + (d / r) * 3f;
        return Mathf.Lerp(h, Mathf.Min(h, bottom), bowl);
    }

    private static float GlacierRise(float z) => Smooth((tileMode ? 104f : 110f) * L, 150f * L, z);

    /// <summary>Height before roads are cut in.</summary>
    private static float RawHeight(float x, float z)
    {
        if (tileMode) return TileRawHeight(x, z);
        float h = Ground0 + (Fbm(x * 0.035f, z * 0.035f, 3) - 0.5f) * 1.4f;
        // Rolling windy hills in the west (crests for turbines).
        float wm = RectMask(x, z, 22f * L, 74f * L, 16f * L, 18f * L, 12f);
        h += wm * Mathf.Max(0f, Fbm(x * 0.05f + 3f, z * 0.05f + 8f, 3) - 0.36f) * 10f;
        // The glacier plateau rises gently to the north.
        float g = GlacierRise(z);
        h += g * (5.5f + (Fbm(x * 0.07f, z * 0.07f, 3) - 0.5f) * 2.5f);
        // Hills and forest beyond the walls; high mountains behind the glacier.
        float outside = Outside(x, z);
        h += Smooth(-3f, 18f, outside) * (5f + Fbm(x * 0.05f + 5f, z * 0.05f, 3) * 16f);
        float north = Smooth(Size - 4f, Size + 22f, z);
        float ridge = 1f - Mathf.Abs(2f * Fbm(x * 0.03f + 11f, z * 0.03f + 5f, 4) - 1f);
        h += north * (14f + ridge * ridge * 36f);
        // Level building grounds.
        h = Mathf.Lerp(h, Ground0 + 0.3f, RectMask(x, z, 75f * L, 80f * L, 33f * L, 30f * L, 8f));
        h = Mathf.Lerp(h, Ground0 - 0.1f, RectMask(x, z, 128f * L, 80f * L, 21f * L, 25f * L, 8f));
        h = Mathf.Lerp(h, Ground0, RectMask(x, z, 75f * L, 30f * L, 26f * L, 22f * L, 10f) * 0.85f);
        h = Mathf.Lerp(h, Ground0, CircleMask(x, z, Base, 17f, 8f));
        h = Mathf.Lerp(h, stationPadHeight, CircleMask(x, z, StationPad, 6.5f, 5f));
        h = Mathf.Lerp(h, Ground0 - 0.4f, CircleMask(x, z, HydroPad, 4.6f, 2.5f));
        h = LakeShape(h, x, z, LakeA, LakeAR);
        h = LakeShape(h, x, z, LakeB, LakeBR);
        return h;
    }

    // ------------------------------------------------------------ height grid queries

    private static float VX(int i) => Origin + i * Cell;

    /// <summary>Exact height of the generated ground mesh (same triangle split as the mesh).</summary>
    private static float GroundY(float x, float z) => SampleGrid(heights, x, z);

    private static float SampleGrid(float[,] grid, float x, float z)
    {
        float gx = Mathf.Clamp((x - Origin) / Cell, 0f, N - 0.0001f), gz = Mathf.Clamp((z - Origin) / Cell, 0f, N - 0.0001f);
        int i = Mathf.FloorToInt(gx), j = Mathf.FloorToInt(gz);
        float u = gx - i, v = gz - j;
        float h00 = grid[i, j], h10 = grid[i + 1, j], h01 = grid[i, j + 1], h11 = grid[i + 1, j + 1];
        return v >= u ? h00 + (h11 - h01) * u + (h01 - h00) * v : h00 + (h10 - h00) * u + (h11 - h10) * v;
    }

    private static float Steepness(float x, float z)
    {
        const float e = 0.75f;
        float dx = (GroundY(x + e, z) - GroundY(x - e, z)) / (2f * e), dz = (GroundY(x, z + e) - GroundY(x, z - e)) / (2f * e);
        return Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)) * Mathf.Rad2Deg;
    }

    private static float RoadEdgeDistance(float x, float z, bool includeWater = true, bool includeTrails = true)
    {
        float best = float.MaxValue; var p = new Vector2(x, z);
        foreach (var road in Roads)
        {
            if (!includeWater && road.Water) continue;
            if (!includeTrails && road.kind == RoadKind.Trail) continue;
            float margin = road.Width * 0.5f + (road.Urban ? Pave + 0.4f : 0f);
            if (!road.bounds.Contains(p) && Distance(road.bounds, p) > best + margin) continue;
            for (int i = 0; i + 1 < road.pos.Count; i++)
                best = Mathf.Min(best, DistToSegment(p, road.pos[i], road.pos[i + 1]) - margin);
        }
        return best;
    }

    private static string NearestRoadName(Vector2 p)
    {
        float best = float.MaxValue; string name = "";
        foreach (var road in Roads)
            for (int i = 0; i + 1 < road.pos.Count; i++)
            {
                float d = DistToSegment(p, road.pos[i], road.pos[i + 1]) - road.Width * 0.5f - (road.Urban ? Pave + 0.4f : 0f);
                if (d < best) { best = d; name = road.name + "/" + road.kind + "/w" + road.Width; }
            }
        return name;
    }

    private static bool OnPavedRoad(Vector2 p)
    {
        foreach (var road in Roads)
        {
            if (!road.Paved || Distance(road.bounds, p) > 1f) continue;
            for (int i = 0; i + 1 < road.pos.Count; i++)
                if (DistToSegment(p, road.pos[i], road.pos[i + 1]) < road.Width * 0.5f + 0.3f) return true;
        }
        return false;
    }

    private static float Distance(Rect r, Vector2 p)
    {
        float dx = Mathf.Max(r.xMin - p.x, 0f, p.x - r.xMax), dz = Mathf.Max(r.yMin - p.y, 0f, p.y - r.yMax);
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    private static int RegionIndexAt(float x, float z)
    {
        int best = -1, bestPriority = int.MinValue;
        for (int i = 0; i < Defs.Count; i++)
        {
            var d = Defs[i];
            if (Mathf.Abs(x - d.center.x) > d.size.x * 0.5f || Mathf.Abs(z - d.center.y) > d.size.y * 0.5f) continue;
            if (d.priority > bestPriority) { best = i; bestPriority = d.priority; }
        }
        return best;
    }

    private static float F(float a, float b) => a + (float)rng.NextDouble() * (b - a);

    // ---------------------------------------------------------------- entry point

    private static bool silent;

    [MenuItem("EcoQuest/Build EcoWorld map scene")]
    public static void Build() { silent = false; BuildInternal(); }

    // Same build without any dialog (used by automation; overwrites EcoWorld.unity and saves open scenes).
    [MenuItem("EcoQuest/Build EcoWorld map scene (no prompts)")]
    public static void BuildSilent() { silent = true; BuildInternal(); }

    private static void BuildInternal()
    {
        if (!File.Exists(SourceScene))
        {
            EditorUtility.DisplayDialog("EcoWorld", "Kaynak sahne bulunamadı:\n" + SourceScene, "Tamam");
            return;
        }
        if (!silent && File.Exists(TargetScene) && !EditorUtility.DisplayDialog("EcoWorld",
            "Assets/Scenes/EcoWorld.unity zaten var. Yeniden oluşturulsun mu?\n(MainScene'e dokunulmaz; yalnız EcoWorld sahnesi yenilenir.)", "Yeniden oluştur", "İptal")) return;
        if (silent) EditorSceneManager.SaveOpenScenes();
        else if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

        report = new StringBuilder("EcoWorld oluşturma raporu\n");
        rng = new System.Random(20261020);
        KeepOut.Clear(); Groups.Clear(); MaterialCache.Clear();
        DefineRegions(); DefineRoads();
        try
        {
            Directory.CreateDirectory(Folder + "Materials"); Directory.CreateDirectory(Folder + "Meshes"); Directory.CreateDirectory(ResFolder);
            AssetDatabase.Refresh();
            Progress("Sahne kopyalanıyor", 0.02f);
            // Overwrite in place so the scene keeps its GUID (Build Settings and other references stay valid).
            if (File.Exists(TargetScene)) { File.Copy(SourceScene, TargetScene, true); AssetDatabase.ImportAsset(TargetScene, ImportAssetOptions.ForceUpdate); }
            else if (!AssetDatabase.CopyAsset(SourceScene, TargetScene)) throw new System.Exception("MainScene kopyalanamadı.");
            var scene = EditorSceneManager.OpenScene(TargetScene, OpenSceneMode.Single);

            Progress("Eski dekor ayıklanıyor", 0.06f);
            HarvestAndClean(scene);
            var daylight = GameObject.Find("Daylight")?.GetComponent<Light>();
            if (daylight != null) daylight.shadows = LightShadows.Soft;
            CleanGeneratedAssets();

            worldRoot = new GameObject("EcoWorld").transform;
            foreach (var groupName in new[] { "Ground", "Roads", "Regions", "Lakes", "City", "Industry", "Energy", "Glacier", "Vegetation", "Props", "Bounds" })
            {
                var t = new GameObject(groupName).transform; t.SetParent(worldRoot, false); Groups[groupName] = t;
            }

            Progress("Yükseklik ve yollar", 0.10f);
            ComputeHeights();
            Progress("Zemin", 0.22f);
            BuildGround();
            Progress("Yollar", 0.32f);
            BuildRoads();
            BuildBounds();
            Progress("Bölgeler", 0.40f);
            BuildRegions();
            Progress("Göller", 0.44f);
            BuildLakes();
            Progress("Şehir", 0.50f);
            BuildCity();
            Progress("Sanayi", 0.60f);
            BuildIndustry();
            RemoveHousesInIndustry();
            Progress("Enerji sahaları", 0.68f);
            BuildEnergy();
            Progress("Buzul", 0.74f);
            BuildGlacier();
            DetailBuildingFacades(worldRoot);
            Progress("Bitki örtüsü", 0.80f);
            BuildVegetation();
            BuildSigns();
            FixBuiltinMaterials();
            Progress("Başlangıç üssü ve arayüz", 0.90f);
            PlaceBase();
            Progress("Harita görüntüsü", 0.94f);
            BuildHud();
            new GameObject("Eco Orders").AddComponent<EcoOrders>();                 // GDD §8 order board ([O] at a market)
            new GameObject("Eco Projects").AddComponent<EcoProjects>();             // GDD §7 project log ([J]) and final readiness
            new GameObject("Eco Finale").AddComponent<EcoFinale>();                 // GDD §12 final encounter
            new GameObject("Eco World Save").AddComponent<EcoWorldSave>();          // GDD §14 world save (F5/F9 + autosave)
            new GameObject("Eco Audio").AddComponent<EcoAudio>();                   // GDD §15 procedural ambience + settings ([F2])
            new GameObject("Eco Specialization").AddComponent<EcoSpecialization>(); // GDD §7 specialisations ([K])
            RegisterInBuildSettings();

            report.AppendLine("Sahne: " + TargetScene);
            File.WriteAllText(Folder + "BuildReport.txt", report.ToString());
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets(); AssetDatabase.Refresh();
            Debug.Log("ECOWORLD_READY\n" + report);
            if (!silent) EditorUtility.DisplayDialog("EcoWorld hazır",
                "Assets/Scenes/EcoWorld.unity oluşturuldu.\n\nMainScene değiştirilmedi.\nRapor: Assets/EcoWorld/BuildReport.txt\n\nPlay'e basıp harita üzerinde test edebilirsin. [M] tuşu haritayı açar.", "Tamam");
        }
        catch (System.Exception ex)
        {
            Debug.LogError("EcoWorld oluşturulamadı: " + ex);
            if (!silent) EditorUtility.DisplayDialog("EcoWorld", "Hata: " + ex.Message + "\n\nAyrıntı Console'da. MainScene etkilenmedi.", "Tamam");
        }
        finally { EditorUtility.ClearProgressBar(); }
    }

    // ---------------------------------------------------------------- in-place update

    // Rebuilding the whole scene would throw away everything placed or tuned in EcoWorld.unity since the last build.
    // This rebuilds only the ground and road meshes from the definitions above, re-seats objects whose ground moved,
    // clears plants that would now stand on a road, applies the region names and starting data, and re-renders the map image.
    [MenuItem("EcoQuest/Update ground, roads and regions in place")]
    public static void UpdateInPlace()
    {
        var scene = SceneManager.GetActiveScene();
        var root = GameObject.Find("EcoWorld");
        if (scene.path != TargetScene || root == null) { Debug.LogError("Önce " + TargetScene + " sahnesini aç."); return; }
        report = new StringBuilder("EcoWorld yerinde güncelleme\n");
        rng = new System.Random(20261020);
        KeepOut.Clear(); Groups.Clear(); MaterialCache.Clear();
        DefineRegions(); DefineRoads();
        worldRoot = root.transform;
        foreach (Transform t in worldRoot) Groups[t.name] = t;
        try
        {
            Progress("Nesnelerin zemini ölçülüyor", 0.05f);
            var placed = new List<(Transform t, float ground)>();
            var oldGround = GroundColliders();
            foreach (var t in PlacedObjects(scene))
            {
                if (!RaycastGround(oldGround, t.position, out float y) || Mathf.Abs(t.position.y - y) > 1.5f) continue;
                placed.Add((t, y));
            }

            Progress("Zemin ve yollar", 0.2f);
            foreach (var name in new[] { "Ground", "Roads" })
                for (int i = Groups[name].childCount - 1; i >= 0; i--) Object.DestroyImmediate(Groups[name].GetChild(i).gameObject);
            ComputeHeights();
            BuildGround();
            BuildRoads(false);

            Progress("Yol üstündeki bitkiler", 0.6f);
            int cleared = 0;
            if (Groups.TryGetValue("Vegetation", out var vegetation))
                foreach (var plant in vegetation.GetComponentsInChildren<Transform>(true).Where(t => t.parent != null && t.parent.parent == vegetation).ToList())
                    if (plant != null && RoadEdgeDistance(plant.position.x, plant.position.z, false) < 0.8f) { Object.DestroyImmediate(plant.gameObject); cleared++; }

            Progress("Nesneler yeni zemine oturtuluyor", 0.7f);
            var newGround = GroundColliders();
            int moved = 0;
            foreach (var (t, before) in placed)
            {
                if (t == null || !RaycastGround(newGround, t.position, out float after)) continue;
                float delta = after - before;
                if (Mathf.Abs(delta) < 0.01f) continue;
                Undo.RecordObject(t, "Seat on ground"); t.position += Vector3.up * delta; RecordOverride(t); moved++;
            }

            Progress("Ayrıntı düzeltmeleri", 0.75f);
            TidyScene(scene, newGround);

            Progress("Bölgeler", 0.8f);
            ApplyRegionDefs();
            RenameTexts(scene);

            Progress("Harita görüntüsü", 0.9f);
            RenderMinimapLater();

            report.AppendLine("Yola denk gelen bitki: " + cleared + " kaldırıldı; zemini değişen nesne: " + moved + " yeniden oturtuldu");
            File.WriteAllText(Folder + "UpdateReport.txt", report.ToString());
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();
            Debug.Log("ECOWORLD_UPDATED\n" + report);
        }
        catch (System.Exception ex) { Debug.LogError("EcoWorld güncellenemedi: " + ex); }
        finally { EditorUtility.ClearProgressBar(); }
    }

    // The ground and road objects were just recreated; Unity 6 registers new renderers with the GPU-driven renderer on
    // a later editor frame, so a render in the same frame drew the map without ground or asphalt. Render a few frames on.
    private static void RenderMinimapLater(int frames = 3)
    {
        EditorApplication.CallbackFunction wait = null;
        wait = () =>
        {
            if (--frames > 0) { SceneView.RepaintAll(); return; }
            EditorApplication.update -= wait;
            var mapPath = ResFolder + "Minimap.png";
            File.WriteAllBytes(mapPath, RenderMinimap().EncodeToPNG());
            AssetDatabase.ImportAsset(mapPath, ImportAssetOptions.ForceUpdate);
            Debug.Log("ECOWORLD_MINIMAP_RENDERED");
        };
        EditorApplication.update += wait;
    }

    [MenuItem("EcoQuest/Re-render map image")]
    public static void RerenderMinimap() => RenderMinimapLater(1);

    private static List<Collider> GroundColliders()
        => Object.FindObjectsByType<EcoGround>(FindObjectsSortMode.None).SelectMany(g => g.GetComponents<Collider>()).Where(c => c != null && c.enabled).ToList();

    private static bool RaycastGround(List<Collider> colliders, Vector3 at, out float height)
    {
        height = 0f; bool any = false;
        var ray = new Ray(new Vector3(at.x, at.y + 60f, at.z), Vector3.down);
        foreach (var c in colliders)
            if (c.Raycast(ray, out var hit, 200f) && (!any || hit.point.y > height)) { height = hit.point.y; any = true; }
        return any;
    }

    // Objects that stand on the ground: the children of each content group (and of their sub-groups), plus the
    // scene's own root objects and their children (base, player, practice areas).
    private static IEnumerable<Transform> PlacedObjects(Scene scene)
    {
        foreach (var pair in Groups)
        {
            if (pair.Key == "Ground" || pair.Key == "Roads" || pair.Key == "Regions" || pair.Key == "Bounds") continue;
            foreach (Transform child in pair.Value)
            {
                // Sub-groups such as Vegetation/Trees hold the actual objects.
                bool container = child.GetComponent<Renderer>() == null && child.GetComponent<Collider>() == null && child.childCount > 3;
                if (container) foreach (Transform item in child) yield return item;
                else yield return child;
            }
        }
        foreach (var go in scene.GetRootGameObjects())
        {
            if (go == worldRoot.gameObject || go.GetComponent<Camera>() != null || go.GetComponent<Light>() != null) continue;
            yield return go.transform;
            foreach (Transform child in go.transform) yield return child;
        }
    }

    private static void ApplyRegionDefs()
    {
        foreach (var region in Object.FindObjectsByType<EcoRegion>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!region.TryGetComponent<EcoRegionInfo>(out var info))
            {
                // The base's two tutorial pockets.
                if (region.regionName.Contains("bahçe")) { region.regionName = "Üs"; region.key = "Üs bahçesi"; }
                else if (region.regionName.Contains("atölye")) { region.regionName = "Eski Atölye"; region.key = "Eski atölye sahası"; }
                RecordOverride(region);
                continue;
            }
            string id = string.IsNullOrEmpty(region.key) ? region.regionName : region.key;
            var def = Defs.FirstOrDefault(d => d.key == id || d.name == id);
            if (def == null) { report.AppendLine("UYARI: bölge eşleşmedi: " + id); continue; }
            region.regionName = def.name; region.key = def.key; region.gameObject.name = def.name;
            region.airPollution = def.air; region.waterPollution = def.water; region.soilPollution = def.soil; region.carbon = def.carbon;
            region.baseTemperature = def.temperature;
            info.tagline = def.tagline; info.features = def.features;
            RecordOverride(region); RecordOverride(info); RecordOverride(region.gameObject);
            report.AppendLine("Bölge: " + def.key + " → " + def.name + "  " + region.Temperature.ToString("0.0") + " °C, PM2.5 "
                + region.PM25.ToString("0") + " µg/m³ (AQI " + region.AQI + "), CO₂ " + region.CO2ppm.ToString("0") + " ppm, ÇO "
                + region.DissolvedOxygen.ToString("0.0") + " mg/L, organik madde %" + region.SoilOrganicMatter.ToString("0.0"));
        }
    }

    private static readonly (string from, string to)[] Renames =
    {
        ("Rüzgârlı tepeler", "Rüzgâr Tepeleri"), ("Rüzgârlı Tepeler", "Rüzgâr Tepeleri"), ("DOĞU  Sanayi", "DOĞU  Fabrikalar"),
        ("KUZEY  Buzul patikası", "KUZEY  Buzul Dağı"), ("KORULUK", "ORMAN"), ("Doğu Gölü", "Fabrika Gölü"), ("Doğu gölü", "Fabrika Gölü"),
        ("Batı Gölü", "Balık Gölü"), ("Batı gölü", "Balık Gölü"), ("Koruluk", "Orman"), ("koruluk", "orman"), ("Şehir Merkezi", "Şehir"),
        ("Güneşli Çayır", "Güneş Ovası"), ("Buzul Bölgesi", "Buzul Dağı"), ("Sanayi Bölgesi", "Fabrikalar"),
        ("DOĞU GÖLÜ", "FABRİKA GÖLÜ"), ("BATI GÖLÜ", "BALIK GÖLÜ"),
    };

    private static string Renamed(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var (from, to) in Renames) text = text.Replace(from, to);
        // Signs capitalised with the invariant culture kept a dotless/dotted small i ("SAĞLıK OCAĞı"); a word that is
        // upper case apart from i/ı is re-capitalised the Turkish way.
        return Regex.Replace(text, @"\p{L}+", m =>
        {
            string word = m.Value;
            if (word.Length < 2 || (word.IndexOf('ı') < 0 && word.IndexOf('i') < 0)) return word;
            foreach (char c in word) if (c != 'ı' && c != 'i' && char.IsLower(c)) return word;
            return EcoUI.Upper(word);
        });
    }

    private static void RenameTexts(Scene scene)
    {
        int changed = 0;
        foreach (var go in scene.GetRootGameObjects())
        {
            foreach (var text in go.GetComponentsInChildren<Text>(true))
            {
                string next = Renamed(text.text);
                if (next != text.text) { text.text = next; RecordOverride(text); changed++; }
            }
            foreach (var marker in go.GetComponentsInChildren<EcoMapMarker>(true))
            {
                string title = Renamed(marker.title), detail = Renamed(marker.detail);
                if (title != marker.title || detail != marker.detail) { marker.title = title; marker.detail = detail; RecordOverride(marker); changed++; }
            }
        }
        report.AppendLine("Ad değişikliği: " + changed + " tabela/işaret metni");
    }

    private static void Progress(string text, float value) => EditorUtility.DisplayProgressBar("EcoWorld", text, value);

    // The previous terrain build left large generated assets behind; they are no longer referenced.
    private static void CleanGeneratedAssets()
    {
        foreach (var path in new[] { Folder + "EcoWorldTerrain.asset", Folder + "Textures" })
            if (AssetDatabase.LoadMainAssetAtPath(path) != null || AssetDatabase.IsValidFolder(path)) AssetDatabase.DeleteAsset(path);
        foreach (var guid in AssetDatabase.FindAssets("t:TerrainLayer", new[] { Folder.TrimEnd('/') }))
            AssetDatabase.DeleteAsset(AssetDatabase.GUIDToAssetPath(guid));
        foreach (var guid in AssetDatabase.FindAssets("t:Mesh", new[] { Folder + "Meshes" }))
            AssetDatabase.DeleteAsset(AssetDatabase.GUIDToAssetPath(guid));
    }

    // ---------------------------------------------------------------- scene cleanup

    private static GameObject HarvestPrefab(GameObject groupObject)
    {
        if (groupObject == null) return null;
        var counts = new Dictionary<GameObject, int>();
        foreach (Transform child in groupObject.transform)
        {
            var root = PrefabUtility.GetNearestPrefabInstanceRoot(child.gameObject);
            if (root == null) continue;
            var source = PrefabUtility.GetCorrespondingObjectFromSource(root);
            if (source == null) continue;
            counts[source] = counts.TryGetValue(source, out int n) ? n + 1 : 1;
        }
        return counts.Count == 0 ? null : counts.OrderByDescending(pair => pair.Value).First().Key;
    }

    private static void HarvestAndClean(Scene scene)
    {
        var roots = scene.GetRootGameObjects();
        GameObject Find(System.Func<string, bool> match) { foreach (var r in roots) if (r != null && match(r.name)) return r; return null; }
        housePrefab = HarvestPrefab(Find(n => n.Contains("Evler")));
        lampPrefab = HarvestPrefab(Find(n => n.Contains("Lamba")));
        polePrefab = HarvestPrefab(Find(n => n.Contains("Diregi")));
        solarPrefab = HarvestPrefab(Find(n => n.Contains("Dizisi")));
        report.AppendLine("Eski haritadan alınan prefablar (kopyalanmadı, yalnız yeniden kullanıldı): ev=" + Name(housePrefab)
            + ", lamba=" + Name(lampPrefab) + ", direk=" + Name(polePrefab) + ", güneş dizisi=" + Name(solarPrefab));

        bool alanExists = roots.Any(r => r != null && r.name == "alan");
        var keepNames = new HashSet<string> { "alan", "Enemys", "Player", "Cam's", "Daylight" };
        foreach (var root in roots)
        {
            if (root == null) continue;
            string n = root.name;
            // Root-level starter copies (the live ones sit inside "alan") and old-map scenery would otherwise stay as buried or far-away strays.
            bool stray = alanExists && (n == "Eco Field Station" || n == "PowerStarter" || n == "Rock" || n == "WaterIntake" || n.StartsWith("WindTurbine"));
            bool remove = stray || n.Contains("Evler") || n.Contains("Yollar") || n.Contains("Lamba") || n.Contains("Diregi") || n.Contains("Dizisi")
                || n == "Gecici" || (n.Contains("lge1") && root.transform.childCount == 0);
            if (!remove && !keepNames.Contains(n)) remove = IsPureScenery(root);
            if (remove) { report.AppendLine("  silindi (kopyada): " + n); Object.DestroyImmediate(root); }
            else report.AppendLine("  korundu: " + n);
        }
        // Any terrain left inside kept groups would cover the new ground mesh.
        foreach (var terrain in Object.FindObjectsByType<Terrain>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            report.AppendLine("  arazi kaldırıldı: " + terrain.name);
            Object.DestroyImmediate(terrain.gameObject);
        }
    }

    private static string Name(Object o) => o != null ? o.name : "yok";

    private static bool IsPureScenery(GameObject root)
    {
        if (root.GetComponentInChildren<global::LowPolyWater.LowPolyWater>(true) != null) return true;
        if (root.GetComponentsInChildren<MonoBehaviour>(true).Length > 0) return false;
        if (root.GetComponentInChildren<Camera>(true) != null || root.GetComponentInChildren<Light>(true) != null) return false;
        if (root.GetComponentInChildren<Terrain>(true) != null) return true;
        var source = PrefabUtility.GetCorrespondingObjectFromSource(root);
        if (source != null && AssetDatabase.GetAssetPath(source).StartsWith("Assets/Resources/")) return false;
        return root.GetComponentInChildren<Renderer>(true) != null;
    }

    // ---------------------------------------------------------------- materials & primitives

    private static Material Mat(string name, Color color, float smooth = 0.2f, float metal = 0f, bool transparent = false, Color? emission = null)
    {
        if (MaterialCache.TryGetValue(name, out var cached) && cached != null) return cached;
        string path = Folder + "Materials/" + name + ".mat";
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (m == null)
        {
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Standard");
            m = new Material(shader);
            AssetDatabase.CreateAsset(m, path);
        }
        m.SetColor("_BaseColor", color); m.SetColor("_Color", color);
        m.SetFloat("_Smoothness", smooth); m.SetFloat("_Metallic", metal);
        if (transparent)
        {
            m.SetFloat("_Surface", 1f); m.SetFloat("_Blend", 0f); m.SetFloat("_ZWrite", 0f);
            m.SetFloat("_SrcBlend", 5f); m.SetFloat("_DstBlend", 10f);
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT"); m.renderQueue = 3000; m.SetOverrideTag("RenderType", "Transparent");
        }
        if (emission.HasValue)
        {
            m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", emission.Value);
            m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
        }
        EditorUtility.SetDirty(m);
        MaterialCache[name] = m;
        return m;
    }

    /// <summary>Vertex-coloured material for ground and road meshes.</summary>
    private static Material VertexMat(string name, bool flat, float smoothness)
    {
        if (MaterialCache.TryGetValue(name, out var cached) && cached != null) return cached;
        string path = Folder + "Materials/" + name + ".mat";
        var shader = Shader.Find("EcoQuest/LowPoly Vertex Lit");
        if (shader == null) throw new System.Exception("EcoQuest/LowPoly Vertex Lit shader bulunamadı (Assets/Shaders/EcoLowPoly.shader).");
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (m == null) { m = new Material(shader); AssetDatabase.CreateAsset(m, path); }
        m.shader = shader;
        m.SetFloat("_FlatShading", flat ? 1f : 0f); m.SetFloat("_Smoothness", smoothness); m.SetFloat("_ShadeContrast", 0.32f);
        m.SetFloat("_PollutionStrength", 0f);
        m.enableInstancing = true;
        EditorUtility.SetDirty(m);
        MaterialCache[name] = m;
        return m;
    }

    private static Material SmokeMaterial()
    {
        string path = Folder + "Materials/EcoWorldSmoke.mat";
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (m == null)
        {
            var shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            m = new Material(shader);
            AssetDatabase.CreateAsset(m, path);
        }
        var tex = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Resources/EcoEnvironment/SoftParticle.asset");
        if (tex != null) m.SetTexture("_BaseMap", tex);
        m.SetColor("_BaseColor", Color.white);
        m.SetFloat("_Surface", 1f); m.SetFloat("_ZWrite", 0f); m.SetFloat("_SrcBlend", 5f); m.SetFloat("_DstBlend", 10f);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT"); m.renderQueue = 3000;
        EditorUtility.SetDirty(m);
        return m;
    }

    private static GameObject Prim(PrimitiveType type, string name, Transform parent, Vector3 localPos, Vector3 scale, Material material, bool collider = false)
    {
        var go = GameObject.CreatePrimitive(type); go.name = name;
        go.transform.SetParent(parent, false); go.transform.localPosition = localPos; go.transform.localScale = scale;
        if (!collider) Object.DestroyImmediate(go.GetComponent<Collider>());
        if (material != null) go.GetComponent<Renderer>().sharedMaterial = material;
        return go;
    }

    private static Transform Group(string name, Transform parent)
    {
        var t = new GameObject(name).transform; t.SetParent(parent, false); return t;
    }

    private static Text WorldLabel(Transform parent, string content, Vector3 localPosition, float scale = 0.006f, int fontSize = 36)
    {
        var go = new GameObject("Eco sign", typeof(RectTransform), typeof(Canvas), typeof(WorldSpaceLabel));
        go.transform.SetParent(parent, false); go.transform.localPosition = localPosition; go.transform.localScale = Vector3.one * scale;
        go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
        var caption = new GameObject("Caption", typeof(RectTransform), typeof(Text)); caption.transform.SetParent(go.transform, false);
        caption.GetComponent<RectTransform>().sizeDelta = new Vector2(1000, 160);
        var text = caption.GetComponent<Text>();
        text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); text.fontSize = fontSize;
        text.alignment = TextAnchor.MiddleCenter; text.color = new Color(1f, 0.92f, 0.65f); text.text = content; text.raycastTarget = false;
        return text;
    }

    private static ParticleSystem MakeSmoke(Transform parent, Vector3 localPos, float scale, bool snow = false)
    {
        var go = new GameObject(snow ? "Snowfall" : "Smoke"); go.transform.SetParent(parent, false); go.transform.localPosition = localPos;
        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        var main = ps.main; main.simulationSpace = ParticleSystemSimulationSpace.World;
        var emission = ps.emission; var shape = ps.shape;
        if (snow)
        {
            main.startLifetime = 14f; main.startSpeed = 0.5f; main.startSize = new ParticleSystem.MinMaxCurve(0.16f, 0.36f);
            main.maxParticles = 700; main.gravityModifier = 0.05f; main.startColor = new Color(1f, 1f, 1f, 0.85f);
            emission.rateOverTime = 50f;
            shape.shapeType = ParticleSystemShapeType.Box; shape.scale = new Vector3(Size * 0.95f, 2f, 40f * L);
        }
        else
        {
            main.startLifetime = 6f; main.startSpeed = 2.2f; main.startSize = new ParticleSystem.MinMaxCurve(2.2f * scale, 3.4f * scale);
            main.maxParticles = 140; main.startColor = new Color(0.12f, 0.1f, 0.08f, 0.8f);
            emission.rateOverTime = 9f;
            shape.shapeType = ParticleSystemShapeType.Cone; shape.angle = 12f; shape.radius = 0.8f; shape.rotation = new Vector3(-90f, 0f, 0f);
            var size = ps.sizeOverLifetime; size.enabled = true; size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.4f, 1f, 1.8f));
        }
        var colors = ps.colorOverLifetime; colors.enabled = true;
        var gradient = new Gradient();
        gradient.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
            new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.12f), new GradientAlphaKey(0f, 1f) });
        colors.color = gradient;
        go.GetComponent<ParticleSystemRenderer>().sharedMaterial = SmokeMaterial();
        return ps;
    }

    // ---------------------------------------------------------------- heights & road field

    private static void PrepareRoadField()
    {
        N = Mathf.RoundToInt((Size + 2f * Border) / Cell);
        Origin = -Border;
        stationPadHeight = Ground0 + GlacierRise(StationPad.y) * 5.5f;
        heights = new float[N + 1, N + 1];
        for (int i = 0; i <= N; i++)
            for (int j = 0; j <= N; j++)
                heights[i, j] = RawHeight(VX(i), VX(j));

        // Roads follow a blurred copy of the land so crossing roads share one height and slopes stay gentle.
        roadField = (float[,])heights.Clone();
        for (int pass = 0; pass < 4; pass++) roadField = Blur(roadField, 3);
        // The blur drags the low lake bowl into the shore road's field, and the road grading then tilts the flat shore
        // terrace down towards the water: keep the field on the terrace itself (GDD v5 §21 "Geri bildirim 19").
        for (int i = 0; i <= N; i++)
            for (int j = 0; j <= N; j++)
            {
                float x = VX(i), z = VX(j);
                roadField[i, j] = Mathf.Lerp(roadField[i, j], Ground0 - 0.4f, Mathf.Max(ShoreTerrace(x, z, LakeA, LakeAR), ShoreTerrace(x, z, LakeB, LakeBR)));
            }
        if (tileMode) PinRoadField();

        foreach (var road in Roads) SampleRoad(road);
    }

    private static void ComputeHeights()
    {
        PrepareRoadField();
        MarkJunctions();

        // Cut roads and stream beds into the ground.
        roadDistance = new float[N + 1, N + 1];
        for (int i = 0; i <= N; i++)
            for (int j = 0; j <= N; j++)
            {
                float x = VX(i), z = VX(j);
                var p = new Vector2(x, z);
                float bestPaved = float.MaxValue, bestTrail = float.MaxValue, bestWater = float.MaxValue, waterWidth = 1f;
                foreach (var road in Roads)
                {
                    if (Distance(road.bounds, p) > 8f) continue;
                    float d = float.MaxValue;
                    for (int k = 0; k + 1 < road.pos.Count; k++) d = Mathf.Min(d, DistToSegment(p, road.pos[k], road.pos[k + 1]));
                    float edge = d - road.Width * 0.5f;
                    if (road.Water) { if (edge < bestWater) { bestWater = edge; waterWidth = road.Width; } }
                    else if (road.kind == RoadKind.Trail) bestTrail = Mathf.Min(bestTrail, edge);
                    else bestPaved = Mathf.Min(bestPaved, edge - (road.Urban ? Pave + 0.1f : 0.4f));
                }
                float field = roadField[i, j];
                float h = heights[i, j];
                // Fully level for one grid cell past the edge: a 1.5 m triangle that straddles the kerb would otherwise
                // interpolate up the hillside and cut jagged teeth into the asphalt.
                // Under the carriageway itself the ground sits a little lower still, so curvature between grid
                // points never reaches the asphalt.
                if (bestPaved < 6f) h = Mathf.Lerp(h, field - Mathf.Lerp(0.03f, 0.2f, 1f - Smooth(-0.5f, Cell, bestPaved)), 1f - Smooth(Cell, 6f, bestPaved));
                if (bestTrail < 4f) h = Mathf.Lerp(h, field - Mathf.Lerp(0.03f, 0.12f, 1f - Smooth(-0.3f, Cell * 0.8f, bestTrail)), 1f - Smooth(Cell * 0.8f, 4f, bestTrail));
                if (bestWater < 3.5f)
                {
                    float bed = field - 1.0f;
                    h = Mathf.Lerp(h, Mathf.Min(h, bed), 1f - Smooth(-waterWidth * 0.2f, 3.5f, bestWater));
                }
                heights[i, j] = h;
                roadDistance[i, j] = Mathf.Min(bestPaved, bestTrail + 0.4f);
            }
        report.AppendLine("Zemin ızgarası: " + (N + 1) + "×" + (N + 1) + " köşe, hücre " + Cell + " m, oynanabilir alan " + Size + "×" + Size + " m");
    }

    private static float[,] Blur(float[,] src, int radius)
    {
        int n = src.GetLength(0);
        var tmp = new float[n, n]; var dst = new float[n, n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float s = 0f; int c = 0;
                for (int k = -radius; k <= radius; k++) { int ii = Mathf.Clamp(i + k, 0, n - 1); s += src[ii, j]; c++; }
                tmp[i, j] = s / c;
            }
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                float s = 0f; int c = 0;
                for (int k = -radius; k <= radius; k++) { int jj = Mathf.Clamp(j + k, 0, n - 1); s += tmp[i, jj]; c++; }
                dst[i, j] = s / c;
            }
        return dst;
    }

    private static Vector2 CatmullRom(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
    {
        float t2 = t * t, t3 = t2 * t;
        return 0.5f * (2f * p1 + (-p0 + p2) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
    }

    private static void SampleRoad(RoadDef road)
    {
        road.pos.Clear(); road.tan.Clear(); road.dist.Clear();
        var pts = road.points; int count = pts.Length;
        int segments = road.closed ? count : count - 1;
        Vector2 Pt(int k) => road.closed ? pts[(k % count + count) % count] : pts[Mathf.Clamp(k, 0, count - 1)];
        const float step = 0.7f;
        for (int s = 0; s < segments; s++)
        {
            Vector2 a = Pt(s - 1), b = Pt(s), c = Pt(s + 1), d = Pt(s + 2);
            if (!road.closed && s == 0) a = b - (c - b);
            if (!road.closed && s == segments - 1) d = c + (c - b);
            int steps = Mathf.Max(2, Mathf.CeilToInt(Vector2.Distance(b, c) / step));
            for (int k = 0; k < steps; k++) road.pos.Add(CatmullRom(a, b, c, d, k / (float)steps));
        }
        if (!road.closed) road.pos.Add(pts[count - 1]);
        else road.pos.Add(road.pos[0]);
        float total = 0f;
        for (int i = 0; i < road.pos.Count; i++)
        {
            if (i > 0) total += Vector2.Distance(road.pos[i - 1], road.pos[i]);
            road.dist.Add(total);
            Vector2 prev = road.pos[Mathf.Max(0, i - 1)], next = road.pos[Mathf.Min(road.pos.Count - 1, i + 1)];
            if (road.closed && i == 0) prev = road.pos[road.pos.Count - 2];
            if (road.closed && i == road.pos.Count - 1) next = road.pos[1];
            road.tan.Add((next - prev).normalized);
        }
        float minX = road.pos.Min(p => p.x), maxX = road.pos.Max(p => p.x), minZ = road.pos.Min(p => p.y), maxZ = road.pos.Max(p => p.y);
        float pad = road.Width * 0.5f + 3f;
        road.bounds = Rect.MinMaxRect(minX - pad, minZ - pad, maxX + pad, maxZ + pad);
    }

    // A sample is in a junction when it lies on another paved road; markings, kerbs and pavements stop there.
    private static void MarkJunctions()
    {
        foreach (var road in Roads)
        {
            road.junction = new bool[road.pos.Count];
            road.nearJunction = new bool[road.pos.Count];
            road.nearPaved = new bool[road.pos.Count];
            road.nearStreet = new bool[road.pos.Count];
            if (road.Water) continue;
            for (int i = 0; i < road.pos.Count; i++)
            {
                var p = road.pos[i];
                foreach (var other in Roads)
                {
                    if (other == road || other.Water || !other.Paved && !road.Paved) continue;
                    if (Distance(other.bounds, p) > 6f) continue;
                    float d = float.MaxValue;
                    for (int k = 0; k + 1 < other.pos.Count; k++) d = Mathf.Min(d, DistToSegment(p, other.pos[k], other.pos[k + 1]));
                    float half = other.Width * 0.5f;
                    if (d < half + 0.6f && other.Paved) road.junction[i] = true;
                    // Pavements stop where the crossing street's pavement begins (a little beyond its kerb).
                    if (d < half + (other.Urban ? Pave : 0.7f) + (road.Urban ? Pave : 0.4f))
                    {
                        road.nearJunction[i] = true;
                        if (other.Paved && road.Paved) road.nearStreet[i] = true; // a dirt path crossing keeps the pavement whole
                        if (other.Paved && other.kind != RoadKind.Ring && road.Paved) road.nearPaved[i] = true;
                    }
                }
            }
        }
    }

    // ---------------------------------------------------------------- ground mesh

    private static readonly Color GrassA = new Color(0.31f, 0.53f, 0.21f), GrassB = new Color(0.42f, 0.62f, 0.25f);
    private static readonly Color GrassDark = new Color(0.22f, 0.40f, 0.18f), DryGrass = new Color(0.62f, 0.60f, 0.33f);
    private static readonly Color Dirt = new Color(0.52f, 0.40f, 0.27f), Sand = new Color(0.86f, 0.78f, 0.56f);
    private static readonly Color Rock = new Color(0.52f, 0.52f, 0.54f), Snow = new Color(0.93f, 0.96f, 1.0f), Ice = new Color(0.76f, 0.89f, 0.97f);
    private static readonly Color IndustrialGround = new Color(0.48f, 0.44f, 0.37f), Lawn = new Color(0.42f, 0.65f, 0.30f), Mud = new Color(0.40f, 0.36f, 0.24f);

    private static Color GroundColor(int i, int j)
    {
        float x = VX(i), z = VX(j), h = heights[i, j];
        float n1 = Fbm(x * 0.08f, z * 0.08f, 3), n2 = Fbm(x * 0.21f + 4f, z * 0.21f + 9f, 2);
        Color c = Color.Lerp(GrassA, GrassB, Smooth(0.35f, 0.7f, n1));
        c = Color.Lerp(c, GrassDark, Smooth(0.55f, 0.8f, n2) * 0.4f);

        int ri = RegionIndexAt(x, z);
        var kind = ri >= 0 ? Defs[ri].kind : (EcoRegionInfo.Kind)(-1);
        if (kind == EcoRegionInfo.Kind.Sun) c = Color.Lerp(c, DryGrass, 0.15f + 0.3f * Smooth(0.45f, 0.8f, n1));
        // Bare, trodden soil shows through in small patches, as on any real meadow.
        float worn = Smooth(0.62f, 0.78f, Fbm(x * 0.13f + 17f, z * 0.13f + 3f, 3));
        if (kind != EcoRegionInfo.Kind.Glacier) c = Color.Lerp(c, Color.Lerp(Dirt, GrassDark, 0.35f), worn * 0.45f);
        if (kind == EcoRegionInfo.Kind.City) c = Color.Lerp(c, Lawn, 0.6f);
        if (kind == EcoRegionInfo.Kind.Grove) c = Color.Lerp(c, Color.Lerp(GrassDark, Dirt, 0.35f), 0.55f);
        if (kind == EcoRegionInfo.Kind.Industry)
        {
            float industry = RectMask(x, z, IndustryCenter.x, IndustryCenter.y, IndustryHalf.x, IndustryHalf.y, 6f);
            c = Color.Lerp(c, Color.Lerp(IndustrialGround, Dirt, n2), industry * 0.85f);
        }
        // The east lake shore is muddy, the west one sandy.
        float da = Vector2.Distance(new Vector2(x, z), LakeA), db = Vector2.Distance(new Vector2(x, z), LakeB);
        c = Color.Lerp(c, Sand, (1f - Smooth(LakeAR * 1.0f, LakeAR * 1.35f, da)) * 0.9f);
        c = Color.Lerp(c, Mud, (1f - Smooth(LakeBR * 1.0f, LakeBR * 1.45f, db)) * 0.9f);
        if (h < WaterY - 0.2f) c = Color.Lerp(c, new Color(0.30f, 0.33f, 0.26f), 0.7f);

        // Glacier: snow fields, rocky outcrops on slopes, blue ice in hollows.
        float glacier = GlacierRise(z + (n1 - 0.5f) * 8f);
        float steep = SlopeAt(i, j);
        c = Color.Lerp(c, Color.Lerp(Snow, Ice, Smooth(0.5f, 0.8f, n2) * 0.6f), Smooth(0.35f, 0.75f, glacier));
        float outside = Outside(x, z);
        c = Color.Lerp(c, GrassDark, Smooth(0f, 6f, outside) * 0.7f);
        c = Color.Lerp(c, Rock, Smooth(24f, 40f, steep) * 0.85f);
        c = Color.Lerp(c, Snow, Smooth(38f, 52f, h) * 0.9f);

        // Verges: worn grass and gravel along roads.
        float rd = roadDistance[i, j];
        c = Color.Lerp(c, Color.Lerp(c, Dirt, 0.45f), 1f - Smooth(-0.5f, 2.5f, rd));
        // Hand-painted variation: a tiny per-vertex jitter breaks up flat colour without looking noisy.
        float jitter = (Mathf.PerlinNoise(x * 0.9f, z * 0.9f) - 0.5f) * 0.06f;
        var final = new Color(Mathf.Clamp01(c.r + jitter), Mathf.Clamp01(c.g + jitter), Mathf.Clamp01(c.b + jitter * 0.6f), 1f);
        return tileMode ? TileSeamColor(x, z, final) : final;
    }

    private static float SlopeAt(int i, int j)
    {
        int i0 = Mathf.Max(0, i - 1), i1 = Mathf.Min(N, i + 1), j0 = Mathf.Max(0, j - 1), j1 = Mathf.Min(N, j + 1);
        float dx = (heights[i1, j] - heights[i0, j]) / ((i1 - i0) * Cell), dz = (heights[i, j1] - heights[i, j0]) / ((j1 - j0) * Cell);
        return Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)) * Mathf.Rad2Deg;
    }

    private static Vector3 NormalAt(int i, int j)
    {
        int i0 = Mathf.Max(0, i - 1), i1 = Mathf.Min(N, i + 1), j0 = Mathf.Max(0, j - 1), j1 = Mathf.Min(N, j + 1);
        float dx = (heights[i1, j] - heights[i0, j]) / ((i1 - i0) * Cell), dz = (heights[i, j1] - heights[i, j0]) / ((j1 - j0) * Cell);
        return new Vector3(-dx, 1f, -dz).normalized;
    }

    private static void BuildGround()
    {
        var material = VertexMat("EcoGround", true, 0.04f);
        SetDetail(material, 3.2f, 0.9f);
        material.SetFloat("_PollutionStrength", 1f); // polluted regions fade the ground (EcoPollutionField)
        if (!tileMode)
        {
            var field = Groups["Ground"].gameObject.GetComponent<EcoPollutionField>();
            if (field == null) field = Groups["Ground"].gameObject.AddComponent<EcoPollutionField>();
            field.area = new Rect(0f, 0f, Size, Size);
        }
        var colors = new Color[N + 1, N + 1];
        for (int i = 0; i <= N; i++) for (int j = 0; j <= N; j++) colors[i, j] = GroundColor(i, j);
        int chunks = Mathf.CeilToInt(N / (float)ChunkCells);
        for (int cx = 0; cx < chunks; cx++)
            for (int cz = 0; cz < chunks; cz++)
            {
                if (tileMode && !TileOwnsChunk(cx, cz)) continue;
                int i0 = cx * ChunkCells, j0 = cz * ChunkCells, i1 = Mathf.Min(N, i0 + ChunkCells), j1 = Mathf.Min(N, j0 + ChunkCells);
                int w = i1 - i0 + 1, d = j1 - j0 + 1;
                var vertices = new Vector3[w * d]; var normals = new Vector3[w * d]; var vcolors = new Color[w * d];
                for (int a = 0; a < w; a++)
                    for (int b = 0; b < d; b++)
                    {
                        int i = i0 + a, j = j0 + b, k = a * d + b;
                        vertices[k] = new Vector3(VX(i), heights[i, j], VX(j));
                        normals[k] = NormalAt(i, j); vcolors[k] = colors[i, j];
                    }
                var triangles = new int[(w - 1) * (d - 1) * 6]; int t = 0;
                for (int a = 0; a < w - 1; a++)
                    for (int b = 0; b < d - 1; b++)
                    {
                        int v00 = a * d + b, v10 = (a + 1) * d + b, v01 = a * d + b + 1, v11 = (a + 1) * d + b + 1;
                        triangles[t++] = v00; triangles[t++] = v01; triangles[t++] = v11;
                        triangles[t++] = v00; triangles[t++] = v11; triangles[t++] = v10;
                    }
                var mesh = new Mesh { name = "EcoGround_" + cx + "_" + cz };
                mesh.vertices = vertices; mesh.normals = normals; mesh.colors = vcolors; mesh.triangles = triangles;
                mesh.RecalculateBounds();
                AssetDatabase.CreateAsset(mesh, MeshDir + "" + mesh.name + ".asset");
                var go = new GameObject("Ground " + cx + "," + cz, typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
                go.transform.SetParent(Groups["Ground"], false);
                go.GetComponent<MeshFilter>().sharedMesh = mesh;
                go.GetComponent<MeshRenderer>().sharedMaterial = material;
                go.GetComponent<MeshCollider>().sharedMesh = mesh;
                go.isStatic = true;
                var ground = go.AddComponent<EcoGround>(); ground.surface = EcoGround.Surface.Soil; ground.mapRect = new Rect(0f, 0f, Size, Size);
            }
        report.AppendLine("Zemin: Unity Terrain yerine " + (chunks * chunks) + " parça alçak poligon mesh (köşe renkli, MeshCollider)");
    }

    // ---------------------------------------------------------------- roads

    private sealed class MeshBuilder
    {
        public readonly List<Vector3> v = new List<Vector3>();
        public readonly List<Color> c = new List<Color>();
        public readonly List<int> t = new List<int>();
        // a-b is one long edge, c-d the opposite one (b and d one step further along). The winding is chosen so the
        // face looks towards `facing` (up for road surfaces, sideways for kerb faces).
        public void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color ca, Color cb, Color ccol, Color cd, Vector3 facing)
        {
            int i = v.Count;
            v.Add(a); v.Add(b); v.Add(cc); v.Add(d); c.Add(ca); c.Add(cb); c.Add(ccol); c.Add(cd);
            Vector3 normal = Vector3.Cross(b - a, d - a);
            if (normal.sqrMagnitude < 1e-10f) normal = Vector3.Cross(d - a, cc - a);
            if (Vector3.Dot(normal, facing) >= 0f) { t.Add(i); t.Add(i + 1); t.Add(i + 3); t.Add(i); t.Add(i + 3); t.Add(i + 2); }
            else { t.Add(i); t.Add(i + 3); t.Add(i + 1); t.Add(i); t.Add(i + 2); t.Add(i + 3); }
        }
        public void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color ca, Color cb, Color ccol, Color cd) => Quad(a, b, cc, d, ca, cb, ccol, cd, Vector3.up);
        public void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color col) => Quad(a, b, cc, d, col, col, col, col, Vector3.up);
        public void Quad(Vector3 a, Vector3 b, Vector3 cc, Vector3 d, Color col, Vector3 facing) => Quad(a, b, cc, d, col, col, col, col, facing);
        public Mesh ToMesh(string name)
        {
            var mesh = new Mesh { name = name, indexFormat = v.Count > 65000 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16 };
            mesh.SetVertices(v); mesh.SetColors(c); mesh.SetTriangles(t, 0);
            mesh.RecalculateNormals(); mesh.RecalculateBounds();
            return mesh;
        }
    }

    private static Vector3 RoadPoint(Vector2 p, float lift) => new Vector3(p.x, SampleGrid(roadField, p.x, p.y) - 0.02f + lift, p.y);

    private static readonly Color Asphalt = new Color(0.25f, 0.26f, 0.28f), AsphaltLight = new Color(0.31f, 0.32f, 0.33f);
    private static readonly Color Paint = new Color(0.93f, 0.92f, 0.86f), PaintYellow = new Color(0.95f, 0.78f, 0.28f);
    private static readonly Color Pavement = new Color(0.70f, 0.69f, 0.65f), Kerb = new Color(0.56f, 0.56f, 0.55f);
    private static readonly Color Gravel = new Color(0.55f, 0.52f, 0.46f), TrailDirt = new Color(0.58f, 0.46f, 0.31f), TrailDark = new Color(0.47f, 0.37f, 0.25f);

    private static void BuildRoads(bool island = true)
    {
        var roadMat = VertexMat("EcoRoad", false, 0.18f);
        SetDetail(roadMat, 1.6f, 0.35f);
        var waterClean = Mat("StreamClean", new Color(0.30f, 0.66f, 0.80f, 0.78f), 0.9f, 0f, true);
        var waterDirty = Mat("StreamDirty", new Color(0.38f, 0.40f, 0.20f, 0.88f), 0.6f, 0f, true);
        int paved = 0, trails = 0;
        CollectCrossings();
        foreach (var road in Roads)
        {
            var group = Group(road.name, Groups["Roads"]);
            if (road.Water) { BuildStream(road, group, road.kind == RoadKind.Stream ? waterClean : waterDirty); continue; }
            var surface = new MeshBuilder(); var details = new MeshBuilder();
            float hw = road.Width * 0.5f;
            int count = road.pos.Count;
            for (int i = 0; i + 1 < count; i++)
            {
                Vector2 p0 = road.pos[i], p1 = road.pos[i + 1];
                Vector2 n0 = new Vector2(-road.tan[i].y, road.tan[i].x), n1 = new Vector2(-road.tan[i + 1].y, road.tan[i + 1].x);
                if (road.kind == RoadKind.Trail)
                {
                    if (OnPavedRoad(p0) && OnPavedRoad(p1)) continue; // the asphalt carries on through; no dirt painted over it
                    // Dirt track: irregular edges, two worn wheel ruts, colour noise.
                    float e0 = (Mathf.PerlinNoise(road.dist[i] * 0.35f, 3.1f) - 0.5f) * 0.7f, e1 = (Mathf.PerlinNoise(road.dist[i + 1] * 0.35f, 3.1f) - 0.5f) * 0.7f;
                    float f0 = (Mathf.PerlinNoise(road.dist[i] * 0.35f, 8.7f) - 0.5f) * 0.7f, f1 = (Mathf.PerlinNoise(road.dist[i + 1] * 0.35f, 8.7f) - 0.5f) * 0.7f;
                    Color a = Color.Lerp(TrailDirt, TrailDark, Mathf.PerlinNoise(road.dist[i] * 0.2f, 1f)), b = Color.Lerp(TrailDirt, TrailDark, Mathf.PerlinNoise(road.dist[i + 1] * 0.2f, 1f));
                    surface.Quad(RoadPoint(p0 + n0 * (hw + e0), 0.03f), RoadPoint(p1 + n1 * (hw + e1), 0.03f),
                        RoadPoint(p0 - n0 * (hw + f0), 0.03f), RoadPoint(p1 - n1 * (hw + f1), 0.03f), a, b, a, b);
                    foreach (float s in new[] { -0.45f, 0.45f })
                        details.Quad(RoadPoint(p0 + n0 * (s * hw + 0.16f), 0.045f), RoadPoint(p1 + n1 * (s * hw + 0.16f), 0.045f),
                            RoadPoint(p0 + n0 * (s * hw - 0.16f), 0.045f), RoadPoint(p1 + n1 * (s * hw - 0.16f), 0.045f), TrailDark);
                    continue;
                }
                // Gravel shoulder under the asphalt, then the asphalt itself.
                float shoulder = road.Urban ? 0f : 0.7f;
                if (shoulder > 0f)
                    foreach (float side in new[] { -1f, 1f })
                        surface.Quad(RoadPoint(p0 + n0 * side * (hw + shoulder), 0.025f), RoadPoint(p1 + n1 * side * (hw + shoulder), 0.025f),
                            RoadPoint(p0 + n0 * side * (hw - 0.2f), 0.025f), RoadPoint(p1 + n1 * side * (hw - 0.2f), 0.025f), Gravel);
                float tone0 = Mathf.PerlinNoise(p0.x * 0.15f, p0.y * 0.15f), tone1 = Mathf.PerlinNoise(p1.x * 0.15f, p1.y * 0.15f);
                Color c0 = Color.Lerp(Asphalt, AsphaltLight, tone0), c1 = Color.Lerp(Asphalt, AsphaltLight, tone1);
                if (road.kind == RoadKind.Industrial) { c0 = Color.Lerp(c0, Dirt, 0.18f); c1 = Color.Lerp(c1, Dirt, 0.18f); }
                // Four strips across the width follow the land's curvature; one wide quad cut chords through hill crests.
                const int strips = 4;
                for (int sIdx = 0; sIdx < strips; sIdx++)
                {
                    float u0 = hw - 2f * hw * sIdx / strips, u1 = hw - 2f * hw * (sIdx + 1) / strips;
                    surface.Quad(RoadPoint(p0 + n0 * u0, 0.05f), RoadPoint(p1 + n1 * u0, 0.05f), RoadPoint(p0 + n0 * u1, 0.05f), RoadPoint(p1 + n1 * u1, 0.05f), c0, c1, c0, c1);
                }

                // No lane paint on a zebra crossing, whichever road the crossing belongs to.
                bool skip = road.nearJunction[i] || road.nearJunction[i + 1] || OnCrossing(p0) || OnCrossing(p1) || OnCrossing((p0 + p1) * 0.5f);
                bool inside = road.junction[i] || road.junction[i + 1];
                // Centre line: dashed on streets, double yellow on the avenue, none on the ring (one-way).
                if (!skip && road.kind != RoadKind.Ring)
                {
                    float mid = (road.dist[i] + road.dist[i + 1]) * 0.5f;
                    if (road.kind == RoadKind.Avenue)
                        foreach (float s in new[] { -0.14f, 0.14f })
                            details.Quad(RoadPoint(p0 + n0 * (s + 0.06f), 0.065f), RoadPoint(p1 + n1 * (s + 0.06f), 0.065f),
                                RoadPoint(p0 + n0 * (s - 0.06f), 0.065f), RoadPoint(p1 + n1 * (s - 0.06f), 0.065f), PaintYellow);
                    else if (Mathf.Repeat(mid, 5f) < 2.6f)
                        details.Quad(RoadPoint(p0 + n0 * 0.07f, 0.065f), RoadPoint(p1 + n1 * 0.07f, 0.065f),
                            RoadPoint(p0 - n0 * 0.07f, 0.065f), RoadPoint(p1 - n1 * 0.07f, 0.065f), Paint);
                }
                // Edge lines on country roads.
                if (!skip && road.kind == RoadKind.Country)
                    foreach (float s in new[] { -1f, 1f })
                    {
                        float o = s * (hw - 0.25f);
                        details.Quad(RoadPoint(p0 + n0 * (o + 0.06f), 0.065f), RoadPoint(p1 + n1 * (o + 0.06f), 0.065f),
                            RoadPoint(p0 + n0 * (o - 0.06f), 0.065f), RoadPoint(p1 + n1 * (o - 0.06f), 0.065f), Paint);
                    }
                // Urban streets: kerb faces and pavements, broken at junctions.
                if (road.Urban && !inside)
                {
                    bool outerOnly = road.kind == RoadKind.Ring; // the island side of the ring gets its own kerb
                    foreach (float s in new[] { -1f, 1f })
                    {
                        if (road.nearStreet[i] && road.nearStreet[i + 1]) continue;
                        if (outerOnly && s > 0f) continue;
                        Vector2 e0 = p0 + n0 * s * hw, e1 = p1 + n1 * s * hw;
                        Vector2 o0 = p0 + n0 * s * (hw + Pave), o1 = p1 + n1 * s * (hw + Pave);
                        // Vertical kerb face from the asphalt up to the pavement.
                        Vector3 k0 = RoadPoint(e0, 0.05f), k1 = RoadPoint(e1, 0.05f);
                        Vector3 t0 = k0 + Vector3.up * 0.12f, t1 = k1 + Vector3.up * 0.12f;
                        Vector3 inward = new Vector3(-n0.x * s, 0f, -n0.y * s); // the kerb face looks at the carriageway
                        details.Quad(k0, k1, t0, t1, Kerb, inward);
                        details.Quad(t0, t1, RoadPoint(o0, 0.17f), RoadPoint(o1, 0.17f), Pavement);
                    }
                }
            }
            foreach (var crossing in Crossings)
                if (crossing.road == road) AddCrossing(details, road, crossing.k, crossing.dir, hw);

            var mesh = surface.ToMesh(road.name.Replace(" ", "_") + "_surface");
            AssetDatabase.CreateAsset(mesh, MeshDir + "Road_" + Roads.IndexOf(road) + "_surface.asset");
            var go = new GameObject("Surface", typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
            go.transform.SetParent(group, false);
            go.GetComponent<MeshFilter>().sharedMesh = mesh; go.GetComponent<MeshRenderer>().sharedMaterial = roadMat;
            go.GetComponent<MeshCollider>().sharedMesh = mesh;
            go.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            go.isStatic = true;
            go.AddComponent<EcoGround>().surface = EcoGround.Surface.Road;
            if (details.v.Count > 0)
            {
                var dm = details.ToMesh(road.name.Replace(" ", "_") + "_details");
                AssetDatabase.CreateAsset(dm, MeshDir + "Road_" + Roads.IndexOf(road) + "_details.asset");
                var dgo = new GameObject("Markings", typeof(MeshFilter), typeof(MeshRenderer));
                dgo.transform.SetParent(group, false);
                dgo.GetComponent<MeshFilter>().sharedMesh = dm; dgo.GetComponent<MeshRenderer>().sharedMaterial = roadMat;
                dgo.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                dgo.isStatic = true;
            }
            if (road.kind == RoadKind.Trail) trails++; else paved++;
        }
        int junctions = BuildJunctions(roadMat);
        CompleteUrbanPavements(Groups["Roads"], roadMat);
        if (island) BuildRoundaboutIsland();
        report.AppendLine("Kavşak: " + junctions + " birleşik kavşak (dolgu asfalt + kavisli köşe kaldırımı), çıkmazlarda dönüş cebi");
        report.AppendLine("Yollar: " + paved + " asfalt yol (bordür, kaldırım, şerit, yaya geçidi), " + trails + " toprak patika, 2 dere; ızgara yok");
    }

    [MenuItem("EcoQuest/Complete urban pavements in place")]
    public static void CompleteUrbanPavements()
    {
        var scene = SceneManager.GetActiveScene();
        var world = scene.GetRootGameObjects().FirstOrDefault(go => go.name == "EcoWorld");
        var roads = world != null ? world.transform.Find("Roads") : null;
        var material = AssetDatabase.LoadAssetAtPath<Material>(Folder + "Materials/EcoRoad.mat");
        if (EditorApplication.isPlayingOrWillChangePlaymode || scene.path != TargetScene || roads == null || material == null)
            throw new System.InvalidOperationException("EcoWorld sahnesini düzenleme modunda aç.");

        DefineRoads();
        PrepareRoadField();
        CompleteUrbanPavements(roads, material);
        EditorSceneManager.MarkSceneDirty(scene);
        Physics.SyncTransforms();
    }

    private static void CompleteUrbanPavements(Transform roads, Material material)
    {
        const string groupName = "Kaldırımlar";
        var group = roads.Find(groupName);
        var occupied = new List<PavementFootprint>();
        var existing = new MeshBuilder();
        var fill = new MeshBuilder();

        // Read the live mesh footprints. Junction asphalt and existing corners take precedence over a new strip.
        // The old Markings mesh mixes paint and pavement, so copy only pavement faces into a walkable collider.
        foreach (var filter in roads.GetComponentsInChildren<MeshFilter>())
        {
            if (group != null && filter.transform.IsChildOf(group)) continue;
            if (!filter.TryGetComponent<MeshRenderer>(out var renderer) || !renderer.enabled || filter.sharedMesh == null) continue;
            var ground = filter.GetComponent<EcoGround>();
            bool asphalt = ground != null && ground.surface == EcoGround.Surface.Road;
            bool corner = ground != null && ground.surface == EcoGround.Surface.Plaza;
            bool markings = filter.name == "Markings";
            if (!asphalt && !corner && !markings) continue;
            var mesh = filter.sharedMesh;
            var positions = mesh.vertices;
            var colors = mesh.colors32;
            var indices = mesh.triangles;
            var matrix = roads.worldToLocalMatrix * filter.transform.localToWorldMatrix;
            for (int i = 0; i < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                bool HasColor(Color32 color) => colors.Length == positions.Length &&
                    MatchesRoadColor(colors[a], color) && MatchesRoadColor(colors[b], color) && MatchesRoadColor(colors[c], color);
                if (markings && !HasColor(Pavement) || asphalt && HasColor(Gravel)) continue;
                var p = matrix.MultiplyPoint3x4(positions[a]);
                var q = matrix.MultiplyPoint3x4(positions[b]);
                var r = matrix.MultiplyPoint3x4(positions[c]);
                AddPavementFootprint(occupied, p, q, r);
                if (markings) AddPavementFace(existing, new[] { p, q, r });
            }
        }

        foreach (var road in Roads)
        {
            if (!road.Urban && road.kind != RoadKind.Country) continue;
            var route = roads.Find(road.name);
            if (route == null || route.Find("Surface") == null) continue;
            float limit = road.Urban ? float.PositiveInfinity : tileMode ? 0f : LakeApproachPavementLength;
            float halfWidth = road.Width * 0.5f;
            var matrix = roads.worldToLocalMatrix * route.localToWorldMatrix;
            for (int i = 0; i + 1 < road.pos.Count && road.dist[i] < limit; i++)
            {
                float t = Mathf.InverseLerp(road.dist[i], road.dist[i + 1], limit);
                Vector2 start = road.pos[i], end = Vector2.Lerp(road.pos[i], road.pos[i + 1], t);
                if (Outside(end.x, end.y) > -0.5f) continue;
                Vector2 firstNormal = Perp(road.tan[i]);
                Vector2 lastNormal = Perp(Vector2.Lerp(road.tan[i], road.tan[i + 1], t).normalized);
                for (int side = -1; side <= 1; side += 2)
                {
                    if (road.kind == RoadKind.Ring && side > 0) continue;
                    Vector3 At(Vector2 point) => matrix.MultiplyPoint3x4(RoadPoint(point, 0.17f));
                    var strip = new List<Vector3>
                    {
                        At(start + firstNormal * side * halfWidth),
                        At(end + lastNormal * side * halfWidth),
                        At(end + lastNormal * side * (halfWidth + Pave)),
                        At(start + firstNormal * side * (halfWidth + Pave))
                    };
                    var bounds = PavementBounds(strip);
                    var pieces = new List<List<Vector3>> { strip };
                    foreach (var footprint in occupied)
                    {
                        if (pieces.Count == 0) break;
                        if (bounds.Overlaps(footprint.bounds)) SubtractPavementFootprint(pieces, footprint);
                    }
                    foreach (var piece in pieces)
                    {
                        AddPavementFace(fill, piece);
                        var inward = strip[0] + strip[1] - strip[2] - strip[3];
                        inward.y = 0f;
                        for (int j = 0; j < piece.Count; j++)
                        {
                            Vector3 a = piece[j], b = piece[(j + 1) % piece.Count];
                            if (Mathf.Abs(PavementSide(strip[0], strip[1], a)) > 0.0001f
                                || Mathf.Abs(PavementSide(strip[0], strip[1], b)) > 0.0001f
                                || (a - b).sqrMagnitude < 0.0001f) continue;
                            Vector3 drop = Vector3.up * 0.12f;
                            fill.Quad(a - drop, b - drop, a, b, Kerb, inward);
                        }
                        for (int j = 1; j + 1 < piece.Count; j++) AddPavementFootprint(occupied, piece[0], piece[j], piece[j + 1]);
                    }
                }
            }
        }

        if (group == null) group = Group(groupName, roads);
        SetPavementMesh(group, "Tamamlanan kaldırımlar", "UrbanPavementFill", fill, material);
        SetPavementMesh(group, "Mevcut kaldırım zemini", "UrbanPavementCollision", existing, null);
    }

    private sealed class PavementFootprint
    {
        public Vector3[] points;
        public Rect bounds;
    }

    private static bool MatchesRoadColor(Color32 stored, Color32 expected)
        => Mathf.Abs(stored.r - expected.r) <= 1 && Mathf.Abs(stored.g - expected.g) <= 1
            && Mathf.Abs(stored.b - expected.b) <= 1;

    private static float PavementSide(Vector3 a, Vector3 b, Vector3 point)
        => (b.x - a.x) * (point.z - a.z) - (b.z - a.z) * (point.x - a.x);

    private static Rect PavementBounds(IReadOnlyList<Vector3> points)
    {
        float left = points[0].x, right = left, bottom = points[0].z, top = bottom;
        foreach (var point in points)
        {
            left = Mathf.Min(left, point.x);
            right = Mathf.Max(right, point.x);
            bottom = Mathf.Min(bottom, point.z);
            top = Mathf.Max(top, point.z);
        }
        return Rect.MinMaxRect(left, bottom, right, top);
    }

    private static void AddPavementFootprint(List<PavementFootprint> footprints, Vector3 a, Vector3 b, Vector3 c)
    {
        float winding = PavementSide(a, b, c);
        if (Mathf.Abs(winding) < 0.0001f) return;
        var points = winding > 0f ? new[] { a, b, c } : new[] { a, c, b };
        footprints.Add(new PavementFootprint { points = points, bounds = PavementBounds(points) });
    }

    private static List<Vector3> ClipPavement(List<Vector3> polygon, Vector3 a, Vector3 b, float sign)
    {
        var clipped = new List<Vector3>(polygon.Count + 1);
        Vector3 previous = polygon[polygon.Count - 1];
        float previousSide = PavementSide(a, b, previous) * sign;
        foreach (var point in polygon)
        {
            float side = PavementSide(a, b, point) * sign;
            if ((previousSide < 0f) != (side < 0f))
                clipped.Add(Vector3.LerpUnclamped(previous, point, previousSide / (previousSide - side)));
            if (side >= 0f) clipped.Add(point);
            previous = point;
            previousSide = side;
        }
        return clipped;
    }

    // A triangle removes only the overlapping part of a strip, so a junction cannot erase the opposite sidewalk.
    private static void SubtractPavementFootprint(List<List<Vector3>> pieces, PavementFootprint footprint)
    {
        for (int i = pieces.Count - 1; i >= 0; i--)
        {
            var inside = pieces[i];
            if (!PavementBounds(inside).Overlaps(footprint.bounds)) continue;
            var outside = new List<List<Vector3>>(3);
            for (int edge = 0; edge < 3 && inside.Count >= 3; edge++)
            {
                Vector3 a = footprint.points[edge], b = footprint.points[(edge + 1) % 3];
                var rest = ClipPavement(inside, a, b, -1f);
                if (rest.Count >= 3) outside.Add(rest);
                inside = ClipPavement(inside, a, b, 1f);
            }
            if (inside.Count < 3) continue;
            float area = 0f;
            for (int j = 1; j + 1 < inside.Count; j++) area += PavementSide(inside[0], inside[j], inside[j + 1]);
            if (Mathf.Abs(area) < 0.0001f) continue;
            pieces.RemoveAt(i);
            pieces.AddRange(outside);
        }
    }

    private static void AddPavementFace(MeshBuilder builder, IReadOnlyList<Vector3> face)
    {
        for (int i = 1; i + 1 < face.Count; i++)
        {
            float winding = PavementSide(face[0], face[i], face[i + 1]);
            if (Mathf.Abs(winding) < 0.0001f) continue;
            int index = builder.v.Count;
            builder.v.Add(face[0]);
            builder.v.Add(face[i]);
            builder.v.Add(face[i + 1]);
            builder.c.Add(Pavement);
            builder.c.Add(Pavement);
            builder.c.Add(Pavement);
            builder.t.Add(index);
            builder.t.Add(index + (winding > 0f ? 2 : 1));
            builder.t.Add(index + (winding > 0f ? 1 : 2));
        }
    }

    private static void SetPavementMesh(Transform parent, string name, string meshName, MeshBuilder builder, Material material)
    {
        var child = parent.Find(name);
        if (builder.t.Count == 0)
        {
            if (child != null) child.gameObject.SetActive(false);
            return;
        }
        var generated = builder.ToMesh(meshName);
        string path = MeshDir + "" + meshName + ".asset";
        var asset = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (asset == null)
        {
            asset = generated;
            AssetDatabase.CreateAsset(asset, path);
        }
        else
        {
            EditorUtility.CopySerialized(generated, asset);
            Object.DestroyImmediate(generated);
            EditorUtility.SetDirty(asset);
        }
        if (child == null)
        {
            child = Group(name, parent);
            child.gameObject.AddComponent<EcoGround>().surface = EcoGround.Surface.Plaza;
            child.gameObject.AddComponent<MeshCollider>();
            if (material != null)
            {
                child.gameObject.AddComponent<MeshFilter>();
                child.gameObject.AddComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            child.gameObject.isStatic = true;
        }
        child.gameObject.SetActive(true);
        var collider = child.GetComponent<MeshCollider>();
        collider.sharedMesh = null;
        collider.sharedMesh = asset;
        if (material != null)
        {
            child.GetComponent<MeshFilter>().sharedMesh = asset;
            child.GetComponent<MeshRenderer>().sharedMaterial = material;
        }
    }

    private sealed class Crossing { public RoadDef road; public int k, dir; public Vector2 start, along, across; public float halfWidth; }
    private static readonly List<Crossing> Crossings = new List<Crossing>();

    // Zebra crossings where an urban street meets a junction, collected before any paint so lane lines of every road
    // can stop at them (a yellow centre line ran straight through the crossing at the town entrance).
    private static void CollectCrossings()
    {
        Crossings.Clear();
        foreach (var road in Roads)
        {
            if (!road.Urban || road.kind == RoadKind.Ring || road.Water) continue;
            for (int i = 1; i < road.pos.Count; i++)
            {
                if (road.nearJunction[i] == road.nearJunction[i - 1]) continue;
                int k = road.nearJunction[i] ? i - 1 : i; // first sample outside the junction
                int dir = road.nearJunction[i] ? -1 : 1;
                // Zebras only where people actually cross: the main avenue and the roundabout. A zebra on every
                // leg of every side street made each junction look like a separate, pasted-in piece.
                if (road.kind != RoadKind.Avenue && Vector2.Distance(road.pos[k], Roundabout) >= RoundaboutR + 9f) continue;
                Vector2 t = road.tan[k];
                Crossings.Add(new Crossing
                {
                    road = road, k = k, dir = dir, start = road.pos[k] - t * dir * 0.2f, along = -t * dir,
                    across = new Vector2(-t.y, t.x), halfWidth = road.Width * 0.5f
                });
            }
        }
        // A second junction just beyond the roundabout gave each arm two zebras a few metres apart; keep the one
        // nearer the roundabout.
        Crossings.Sort((a, b) => Vector2.Distance(a.start, Roundabout).CompareTo(Vector2.Distance(b.start, Roundabout)));
        for (int i = Crossings.Count - 1; i > 0; i--)
            for (int j = 0; j < i; j++)
                if (Crossings[j].road == Crossings[i].road && Vector2.Distance(Crossings[j].start, Crossings[i].start) < 6f) { Crossings.RemoveAt(i); break; }
    }

    private static bool OnCrossing(Vector2 p)
    {
        foreach (var c in Crossings)
        {
            Vector2 d = p - c.start;
            float along = Vector2.Dot(d, c.along), across = Vector2.Dot(d, c.across);
            if (along > -0.6f && along < 2.0f && Mathf.Abs(across) < c.halfWidth + 0.4f) return true;
        }
        return false;
    }

    private static void AddCrossing(MeshBuilder mb, RoadDef road, int k, int dir, float hw)
    {
        Vector2 t = road.tan[k], n = new Vector2(-t.y, t.x);
        Vector2 center = road.pos[k] - t * dir * 0.2f;
        for (float s = -hw + 0.45f; s < hw - 0.3f; s += 0.9f)
        {
            Vector2 a = center + n * s, b = center + n * (s + 0.45f);
            Vector2 f = t * 1.4f * -dir;
            mb.Quad(RoadPoint(a, 0.066f), RoadPoint(a + f, 0.066f), RoadPoint(b, 0.066f), RoadPoint(b + f, 0.066f), Paint);
        }
    }

    // Grass blades / asphalt grain from a grey detail map (Assets/Shaders/GroundDetail.png, made from the TinyTexturePack
    // grass textures). The ground keeps its painted region colours; the detail only adds texture.
    private static void SetDetail(Material material, float tile, float strength)
    {
        var detail = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/Shaders/GroundDetail.png");
        if (detail == null) return;
        material.SetTexture("_DetailTex", detail); material.SetFloat("_DetailScale", tile); material.SetFloat("_DetailStrength", strength);
        EditorUtility.SetDirty(material);
    }

    private sealed class Leg { public RoadDef road; public Vector2 p, d, centre; public float hw; }

    private static Vector2 Perp(Vector2 v) => new Vector2(-v.y, v.x);

    // Where paved roads meet, the separate road strips are joined into one piece: an asphalt fill covering the whole
    // crossing and kerbed pavement corners that curve from one street into the next. Paved dead ends get a turning circle.
    private static int BuildJunctions(Material roadMat)
    {
        var legs = new List<Leg>();
        foreach (var road in Roads)
        {
            if (!road.Paved || road.kind == RoadKind.Ring) continue;
            for (int i = 1; i < road.pos.Count; i++)
            {
                if (road.nearPaved[i] == road.nearPaved[i - 1]) continue;
                int k = road.nearPaved[i] ? i - 1 : i;           // last sample of open road before the crossing
                Vector2 away = road.nearPaved[i] ? -road.tan[k] : road.tan[k];
                // The middle of this road's stretch inside the crossing stands in for the crossing's centre.
                int a = road.nearPaved[i] ? i : i - 1, b = a, step = road.nearPaved[i] ? 1 : -1;
                while (b + step >= 0 && b + step < road.pos.Count && road.nearPaved[b + step]) b += step;
                legs.Add(new Leg { road = road, p = road.pos[k], d = away.normalized, hw = road.Width * 0.5f, centre = road.pos[(a + b) / 2] });
            }
        }
        // Legs that meet at the same crossing share (nearly) the same centre. Comparing leg ends instead chained
        // neighbouring junctions along a street into one huge piece.
        var cluster = Enumerable.Range(0, legs.Count).ToArray();
        int Find(int a) { while (cluster[a] != a) a = cluster[a] = cluster[cluster[a]]; return a; }
        for (int a = 0; a < legs.Count; a++)
            for (int b = a + 1; b < legs.Count; b++)
                if (Vector2.Distance(legs[a].centre, legs[b].centre) < 8f) cluster[Find(a)] = Find(b);

        var group = Group("Kavşaklar", Groups["Roads"]);
        var fill = new MeshBuilder(); var kerbs = new MeshBuilder();
        int count = 0;
        foreach (var set in Enumerable.Range(0, legs.Count).GroupBy(Find))
        {
            var members = set.Select(i => legs[i]).ToList();
            if (members.Count < 2) continue;
            if (members.Any(l => Vector2.Distance(l.p, Roundabout) < RoundaboutR + 8f)) continue; // the roundabout has its own island
            members.Sort((a, b) => Mathf.Atan2(a.d.y, a.d.x).CompareTo(Mathf.Atan2(b.d.y, b.d.x)));
            Vector2 centre = Vector2.zero; foreach (var l in members) centre += l.p; centre /= members.Count;
            if (members.Any(l => Vector2.Distance(l.p, centre) > 14f)) { report.AppendLine("UYARI: kavşak çok geniş, atlandı @" + centre); continue; }
            var outline = new List<Vector2>();
            for (int m = 0; m < members.Count; m++)
            {
                var a = members[m]; var b = members[(m + 1) % members.Count];
                Vector2 right = a.p - Perp(a.d) * a.hw, left = a.p + Perp(a.d) * a.hw;
                outline.Add(right); outline.Add(left);
                // Corner from this leg's left kerb to the next leg's right kerb.
                Vector2 to = b.p - Perp(b.d) * b.hw;
                var corner = CornerCurve(left, a.d, to, b.d);
                outline.AddRange(corner.Skip(1).Take(corner.Count - 2));
                if (a.road.Urban || b.road.Urban) AddCornerPavement(kerbs, corner, centre);
            }
            Vector3 c3 = RoadPoint(centre, 0.044f);
            for (int v = 0; v < outline.Count; v++)
            {
                Vector2 p0 = outline[v], p1 = outline[(v + 1) % outline.Count];
                int baseIndex = fill.v.Count;
                fill.v.Add(c3); fill.v.Add(RoadPoint(p0, 0.044f)); fill.v.Add(RoadPoint(p1, 0.044f));
                fill.c.Add(AsphaltTone(centre)); fill.c.Add(AsphaltTone(p0)); fill.c.Add(AsphaltTone(p1));
                // Wind so the face points up whichever way the outline runs.
                bool ccw = (p0.x - centre.x) * (p1.y - centre.y) - (p0.y - centre.y) * (p1.x - centre.x) > 0f;
                if (ccw) { fill.t.Add(baseIndex); fill.t.Add(baseIndex + 2); fill.t.Add(baseIndex + 1); }
                else { fill.t.Add(baseIndex); fill.t.Add(baseIndex + 1); fill.t.Add(baseIndex + 2); }
            }
            count++;
        }
        // Turning circles at paved dead ends inside the map.
        int caps = 0;
        foreach (var road in Roads)
        {
            if (!road.Paved || road.closed) continue;
            foreach (int end in new[] { 0, road.pos.Count - 1 })
            {
                Vector2 p = road.pos[end];
                if (road.nearJunction[end] || Outside(p.x, p.y) > -2f || tileMode && NearTileEdge(p)) continue;
                if (Roads.Any(o => o != road && !o.Water && o.Paved && o.pos.Any(q => Vector2.Distance(q, p) < o.Width * 0.5f + road.Width))) continue;
                Vector2 dir = end == 0 ? -road.tan[0] : road.tan[end];
                AddTurningCircle(fill, kerbs, p + dir * 1.2f, road.Width * 0.5f + 1.6f, road.Urban);
                caps++;
            }
        }
        if (fill.v.Count > 0) JunctionObject(group, fill, "Junction_fill", "Asphalt", roadMat, EcoGround.Surface.Road);
        if (kerbs.v.Count > 0) JunctionObject(group, kerbs, "Junction_kerbs", "Corners", roadMat, EcoGround.Surface.Plaza);
        report.AppendLine("Dönüş cebi: " + caps);
        return count;
    }

    private static Color AsphaltTone(Vector2 p) => Color.Lerp(Asphalt, AsphaltLight, Mathf.PerlinNoise(p.x * 0.15f, p.y * 0.15f));

    private static void JunctionObject(Transform parent, MeshBuilder mb, string meshName, string objectName, Material material, EcoGround.Surface surface)
    {
        var mesh = mb.ToMesh(meshName);
        AssetDatabase.CreateAsset(mesh, MeshDir + "" + meshName + ".asset");
        var go = new GameObject(objectName, typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
        go.transform.SetParent(parent, false);
        go.GetComponent<MeshFilter>().sharedMesh = mesh; go.GetComponent<MeshRenderer>().sharedMaterial = material;
        go.GetComponent<MeshCollider>().sharedMesh = mesh;
        go.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        go.isStatic = true;
        go.AddComponent<EcoGround>().surface = surface;
    }

    // Quadratic curve between two kerb ends; the control point is where the two kerb lines meet, so the corner hugs
    // both streets. Nearly straight-through pairs (or lines meeting on the wrong side) get a straight edge.
    private static List<Vector2> CornerCurve(Vector2 from, Vector2 dirFrom, Vector2 to, Vector2 dirTo)
    {
        var points = new List<Vector2>();
        Vector2 control = (from + to) * 0.5f;
        float denom = dirFrom.x * dirTo.y - dirFrom.y * dirTo.x;
        if (Mathf.Abs(denom) > 0.15f)
        {
            Vector2 w = to - from;
            float t = (w.x * dirTo.y - w.y * dirTo.x) / denom;   // meeting point = from + dirFrom * t
            float u = (w.x * dirFrom.y - w.y * dirFrom.x) / denom; // meeting point = to + dirTo * u
            if (t < 0.5f && u < 0.5f && t > -12f && u > -12f) control = from + dirFrom * t;
        }
        int steps = Mathf.Clamp(Mathf.CeilToInt(Vector2.Distance(from, to) / 0.8f), 2, 16);
        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            points.Add((1 - t) * (1 - t) * from + 2 * (1 - t) * t * control + t * t * to);
        }
        return points;
    }

    private static void AddCornerPavement(MeshBuilder mb, List<Vector2> curve, Vector2 centre)
    {
        Vector2 Outward(int i)
        {
            Vector2 a = curve[Mathf.Max(0, i - 1)], b = curve[Mathf.Min(curve.Count - 1, i + 1)];
            Vector2 n = Perp((b - a).normalized);
            return Vector2.Dot(n, curve[i] - centre) < 0f ? -n : n;
        }
        for (int i = 0; i + 1 < curve.Count; i++)
        {
            Vector2 a = curve[i], b = curve[i + 1], na = Outward(i), nb = Outward(i + 1);
            Vector3 k0 = RoadPoint(a, 0.05f), k1 = RoadPoint(b, 0.05f);
            Vector3 t0 = k0 + Vector3.up * 0.12f, t1 = k1 + Vector3.up * 0.12f;
            Vector2 mid = (na + nb).normalized;
            mb.Quad(k0, k1, t0, t1, Kerb, new Vector3(-mid.x, 0f, -mid.y)); // the kerb face looks at the carriageway
            mb.Quad(t0, t1, RoadPoint(a + na * Pave, 0.17f), RoadPoint(b + nb * Pave, 0.17f), Pavement);
        }
    }

    private static void AddTurningCircle(MeshBuilder fill, MeshBuilder kerbs, Vector2 centre, float radius, bool pavement)
    {
        const int seg = 28;
        Vector3 c = RoadPoint(centre, 0.044f);
        Color col = AsphaltTone(centre);
        for (int s = 0; s < seg; s++)
        {
            float a0 = s * Mathf.PI * 2f / seg, a1 = (s + 1) * Mathf.PI * 2f / seg;
            Vector2 d0 = new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)), d1 = new Vector2(Mathf.Cos(a1), Mathf.Sin(a1));
            int i = fill.v.Count;
            fill.v.Add(c); fill.v.Add(RoadPoint(centre + d1 * radius, 0.044f)); fill.v.Add(RoadPoint(centre + d0 * radius, 0.044f));
            fill.c.Add(col); fill.c.Add(AsphaltTone(centre + d1 * radius)); fill.c.Add(AsphaltTone(centre + d0 * radius));
            fill.t.Add(i); fill.t.Add(i + 1); fill.t.Add(i + 2);
            if (!pavement) continue;
            Vector3 k0 = RoadPoint(centre + d0 * radius, 0.05f), k1 = RoadPoint(centre + d1 * radius, 0.05f);
            Vector3 t0 = k0 + Vector3.up * 0.12f, t1 = k1 + Vector3.up * 0.12f;
            Vector2 mid = (d0 + d1).normalized;
            kerbs.Quad(k0, k1, t0, t1, Kerb, new Vector3(-mid.x, 0f, -mid.y));
            kerbs.Quad(t0, t1, RoadPoint(centre + d0 * (radius + Pave), 0.17f), RoadPoint(centre + d1 * (radius + Pave), 0.17f), Pavement);
        }
    }

    private static void BuildStream(RoadDef road, Transform group, Material water)
    {
        var mb = new MeshBuilder(); float hw = road.Width * 0.5f;
        for (int i = 0; i + 1 < road.pos.Count; i++)
        {
            Vector2 p0 = road.pos[i], p1 = road.pos[i + 1];
            Vector2 n0 = new Vector2(-road.tan[i].y, road.tan[i].x), n1 = new Vector2(-road.tan[i + 1].y, road.tan[i + 1].x);
            float y0 = Mathf.Max(WaterY, SampleGrid(roadField, p0.x, p0.y) - 0.55f), y1 = Mathf.Max(WaterY, SampleGrid(roadField, p1.x, p1.y) - 0.55f);
            mb.Quad(new Vector3(p0.x + n0.x * hw, y0, p0.y + n0.y * hw), new Vector3(p1.x + n1.x * hw, y1, p1.y + n1.y * hw),
                new Vector3(p0.x - n0.x * hw, y0, p0.y - n0.y * hw), new Vector3(p1.x - n1.x * hw, y1, p1.y - n1.y * hw), Color.white);
        }
        var mesh = mb.ToMesh(road.name.Replace(" ", "_"));
        AssetDatabase.CreateAsset(mesh, MeshDir + "Stream_" + Roads.IndexOf(road) + ".asset");
        var go = new GameObject("Water", typeof(MeshFilter), typeof(MeshRenderer));
        go.transform.SetParent(group, false);
        go.GetComponent<MeshFilter>().sharedMesh = mesh; go.GetComponent<MeshRenderer>().sharedMaterial = water;
        go.GetComponent<MeshRenderer>().shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        // Pebbles along the banks.
        for (int i = 4; i < road.pos.Count; i += 6)
        {
            Vector2 n = new Vector2(-road.tan[i].y, road.tan[i].x) * (hw + F(0.2f, 0.7f)) * (rng.NextDouble() < 0.5 ? -1f : 1f);
            Vector2 p = road.pos[i] + n;
            if (Outside(p.x, p.y) > 2f) continue;
            var stone = Prim(PrimitiveType.Sphere, "Pebble", group, new Vector3(p.x, GroundY(p.x, p.y) + 0.05f, p.y),
                new Vector3(F(0.3f, 0.6f), F(0.15f, 0.25f), F(0.3f, 0.6f)), Mat("StreamPebble", new Color(0.55f, 0.55f, 0.52f), 0.2f));
            stone.transform.rotation = Quaternion.Euler(0f, F(0f, 360f), 0f);
        }
    }

    private static void BuildRoundaboutIsland()
    {
        var plaza = Group("Meydan", Groups["City"]);
        float y = SampleGrid(roadField, Roundabout.x, Roundabout.y) - 0.02f;
        plaza.position = new Vector3(Roundabout.x, y, Roundabout.y);
        float inner = RoundaboutR - 3.2f;
        var mb = new MeshBuilder();
        const int seg = 40;
        for (int s = 0; s < seg; s++)
        {
            float a0 = s * Mathf.PI * 2f / seg, a1 = (s + 1) * Mathf.PI * 2f / seg;
            Vector3 d0 = new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)), d1 = new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1));
            Vector3 up = Vector3.up * 0.2f;
            // Kerb face, stone rim, lawn.
            mb.Quad(d1 * inner + Vector3.up * 0.05f, d0 * inner + Vector3.up * 0.05f, d1 * inner + up, d0 * inner + up, Kerb, (d0 + d1) * 0.5f);
            mb.Quad(d1 * inner + up, d0 * inner + up, d1 * (inner - 0.9f) + up, d0 * (inner - 0.9f) + up, Pavement);
            mb.Quad(d1 * (inner - 0.9f) + up, d0 * (inner - 0.9f) + up, Vector3.up * 0.22f, Vector3.up * 0.22f, Lawn, Lawn, GrassB, GrassB);
        }
        var mesh = mb.ToMesh("Roundabout_island");
        AssetDatabase.CreateAsset(mesh, MeshDir + "Roundabout_island.asset");
        var island = new GameObject("Island", typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
        island.transform.SetParent(plaza, false);
        island.GetComponent<MeshFilter>().sharedMesh = mesh; island.GetComponent<MeshRenderer>().sharedMaterial = VertexMat("EcoRoad", false, 0.18f);
        island.GetComponent<MeshCollider>().sharedMesh = mesh;
        island.AddComponent<EcoGround>().surface = EcoGround.Surface.Plaza;
        Prim(PrimitiveType.Cylinder, "Fountain basin", plaza, new Vector3(0f, 0.45f, 0f), new Vector3(3.4f, 0.3f, 3.4f), Mat("FountainStone", new Color(0.72f, 0.71f, 0.68f), 0.2f), true);
        Prim(PrimitiveType.Cylinder, "Fountain water", plaza, new Vector3(0f, 0.74f, 0f), new Vector3(3.0f, 0.04f, 3.0f), Mat("FountainWater", new Color(0.35f, 0.75f, 0.85f, 0.8f), 0.9f, 0f, true));
        Prim(PrimitiveType.Cylinder, "Fountain column", plaza, new Vector3(0f, 1.3f, 0f), new Vector3(0.5f, 0.8f, 0.5f), Mat("FountainStone", new Color(0.72f, 0.71f, 0.68f), 0.2f));
        WorldLabel(plaza, "ŞEHİR MEYDANI", new Vector3(0f, 3.4f, 0f), 0.008f);
        EcoMapMarker.Add(plaza.gameObject, "region_city", "Şehir Meydanı", "Göbekli kavşak ve çeşme. Bütün bulvarlar buradan dağılır.", EcoMapMarker.Category.Service);
        KeepOut.Add(new Rect(Roundabout.x - RoundaboutR - 5f, Roundabout.y - RoundaboutR - 5f, (RoundaboutR + 5f) * 2f, (RoundaboutR + 5f) * 2f));
    }

    private static void BuildBounds()
    {
        var root = Groups["Bounds"];
        const float h = 30f, t = 2f;
        var walls = new[]
        {
            (new Vector3(Size * 0.5f, Ground0, -t * 0.5f), new Vector3(Size + 2f * t, h, t)),
            (new Vector3(Size * 0.5f, Ground0, Size + t * 0.5f), new Vector3(Size + 2f * t, h, t)),
            (new Vector3(-t * 0.5f, Ground0, Size * 0.5f), new Vector3(t, h, Size)),
            (new Vector3(Size + t * 0.5f, Ground0, Size * 0.5f), new Vector3(t, h, Size)),
        };
        int k = 0;
        foreach (var (center, size) in walls)
        {
            var wall = new GameObject("Map edge " + k++, typeof(BoxCollider)); wall.transform.SetParent(root, false);
            wall.transform.position = center; wall.GetComponent<BoxCollider>().size = size;
        }
    }

    // ---------------------------------------------------------------- regions

    private static void BuildRegions()
    {
        foreach (var def in Defs)
        {
            var go = new GameObject(def.name); go.transform.SetParent(Groups["Regions"], false);
            go.transform.position = new Vector3(def.center.x, GroundY(def.center.x, def.center.y), def.center.y);
            var region = go.AddComponent<EcoRegion>();
            region.regionName = def.name; region.key = def.key; region.size = def.size; region.priority = def.priority;
            region.airPollution = def.air; region.waterPollution = def.water; region.soilPollution = def.soil; region.carbon = def.carbon;
            region.baseTemperature = def.temperature; region.vegetation = def.vegetation; region.sensitiveHabitat = def.sensitive;
            var habitat = go.AddComponent<EcoHabitat>(); habitat.recovery = def.habitat;
            var info = go.AddComponent<EcoRegionInfo>(); info.kind = def.kind; info.tagline = def.tagline; info.mapColor = def.color;
            info.projectIndex = def.project; info.windExposure = def.wind; info.sunExposure = def.sun; info.features = def.features;
            report.AppendLine("Bölge: " + def.name + " merkez=" + def.center + " boyut=" + def.size
                + " hava=" + def.air + " su=" + def.water + " toprak=" + def.soil + " karbon=" + def.carbon);
        }
    }

    // ---------------------------------------------------------------- lakes

    private static Mesh DiscMesh(string name, float radius, int rings, int segments)
    {
        var vertices = new List<Vector3> { Vector3.zero };
        var uvs = new List<Vector2> { new Vector2(0.5f, 0.5f) };
        for (int ring = 1; ring <= rings; ring++)
        {
            float rr = radius * ring / rings;
            for (int s = 0; s < segments; s++)
            {
                float a = s * Mathf.PI * 2f / segments;
                vertices.Add(new Vector3(Mathf.Cos(a) * rr, 0f, Mathf.Sin(a) * rr));
                uvs.Add(new Vector2(0.5f + Mathf.Cos(a) * rr / (2f * radius), 0.5f + Mathf.Sin(a) * rr / (2f * radius)));
            }
        }
        var triangles = new List<int>();
        for (int s = 0; s < segments; s++)
        {
            int cur = 1 + s, next = 1 + (s + 1) % segments;
            triangles.Add(0); triangles.Add(next); triangles.Add(cur);
        }
        for (int ring = 1; ring < rings; ring++)
            for (int s = 0; s < segments; s++)
            {
                int inner = 1 + (ring - 1) * segments, outer = 1 + ring * segments;
                int i0 = inner + s, i1 = inner + (s + 1) % segments, o0 = outer + s, o1 = outer + (s + 1) % segments;
                triangles.Add(i0); triangles.Add(i1); triangles.Add(o1);
                triangles.Add(i0); triangles.Add(o1); triangles.Add(o0);
            }
        var mesh = new Mesh { name = name };
        mesh.SetVertices(vertices); mesh.SetUVs(0, uvs); mesh.SetTriangles(triangles, 0);
        mesh.RecalculateNormals(); mesh.RecalculateBounds();
        AssetDatabase.CreateAsset(mesh, MeshDir + "" + name + ".asset");
        return mesh;
    }

    private static Material WaterMaterial(string name, Color color)
    {
        string path = Folder + "Materials/" + name + ".mat";
        var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (existing != null) return existing;
        var source = AssetDatabase.LoadAssetAtPath<Material>("Assets/LowPolyWater_Pack/Materials/LowPolyWaterMaterial.mat");
        Material m;
        if (source != null) m = new Material(source);
        else m = Mat(name + "_fallback", color, 0.9f, 0f, true);
        if (source != null)
        {
            m.SetColor("_BaseColor", color);
            AssetDatabase.CreateAsset(m, path);
        }
        return m;
    }

    private static void BuildLakes()
    {
        BuildLake("Balık Gölü", LakeA, LakeAR, false, new Vector2(1f, 0.25f));
        BuildLake("Fabrika Gölü", LakeB, LakeBR, true, new Vector2(-1f, 0.25f));
    }

    private static void BuildLake(string name, Vector2 center, float radius, bool polluted, Vector2 dockDirection)
    {
        var root = Group(name, Groups["Lakes"]);
        root.position = new Vector3(center.x, WaterY, center.y);

        var surface = new GameObject("Water surface"); surface.transform.SetParent(root, false);
        var filter = surface.AddComponent<MeshFilter>(); filter.sharedMesh = DiscMesh(name.Replace(" ", "") + "_Disc", radius * 1.18f, 12, 44);
        var renderer = surface.AddComponent<MeshRenderer>();
        var clean = new Color(0.30f, 0.74f, 0.82f, 0.62f); var dirty = new Color(0.36f, 0.40f, 0.17f, 0.82f);
        renderer.sharedMaterial = WaterMaterial(polluted ? "EcoLakeDirty" : "EcoLakeClean", polluted ? dirty : clean);
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        var wave = surface.AddComponent<global::LowPolyWater.LowPolyWater>();
        wave.waveHeight = 0.07f; wave.waveFrequency = 0.25f; wave.waveLength = 4f;
        var tint = surface.AddComponent<EcoLakeTint>(); tint.target = renderer; tint.clean = clean; tint.dirty = dirty;

        // Interaction volume: sits 0.7 m under the surface so the player can wade in and the vacuum / fishing rod can target it.
        var source = new GameObject("Water source"); source.transform.SetParent(root, false);
        source.transform.localPosition = new Vector3(0f, -0.75f, 0f);
        // Covers the open water up to near the shore so filling and fishing work from the bank (E reaches 3 m).
        var box = source.AddComponent<BoxCollider>(); box.size = new Vector3(radius * 1.9f, 0.1f, radius * 1.9f);
        var water = source.AddComponent<WeaponWaterSource>(); water.useRegionalQuality = true; water.cleanWater = !polluted; water.shoreRadius = radius;
        var fishing = source.AddComponent<EcoFishingSpot>(); fishing.population = polluted ? 3f : 8f;

        // Wooden dock reaching into the lake from the road side.
        Vector2 dir = dockDirection.normalized;
        float shore = radius * 0.9f;
        Vector2 start = center + dir * shore;
        float yaw = Mathf.Atan2(-dir.x, -dir.y) * Mathf.Rad2Deg; // plank length axis (local z) points into the lake
        var dock = Group("Dock", root); dock.position = new Vector3(start.x, WaterY + 0.55f, start.y);
        dock.rotation = Quaternion.Euler(0f, yaw, 0f);
        var wood = Mat("DockWood", new Color(0.42f, 0.29f, 0.17f), 0.1f);
        Prim(PrimitiveType.Cube, "Planks", dock, new Vector3(0f, 0f, 3.4f), new Vector3(2f, 0.2f, 7f), wood, true);
        for (int i = 0; i < 3; i++)
        {
            Prim(PrimitiveType.Cylinder, "Post", dock, new Vector3(-0.9f, -1.4f, 1.0f + i * 2.6f), new Vector3(0.28f, 1.6f, 0.28f), wood);
            Prim(PrimitiveType.Cylinder, "Post", dock, new Vector3(0.9f, -1.4f, 1.0f + i * 2.6f), new Vector3(0.28f, 1.6f, 0.28f), wood);
        }
        WorldLabel(dock, polluted ? "FABRİKA GÖLÜ\nKirli • Arıtma gerekiyor" : "BALIK GÖLÜ\nTemiz su • [5] Eller → [E] Balık tut", new Vector3(0f, 2.6f, 1f), 0.008f);
        EcoMapMarker.Add(dock.gameObject, "poi_fishing", polluted ? "Doğu iskelesi" : "Batı iskelesi",
            polluted ? "Balıklar kirli; temiz balık için önce gölü canlandır." : "Temiz balık tutulabilir. Nüfus 4'e inince av durur.", EcoMapMarker.Category.Water);
        if (polluted)
        {
            // GDD §7/§18: the lake project needs a real polluted inlet on the east shore that the player must close.
            Vector2 ip = InletPoint;
            var inlet = new GameObject("Kirletici giriş"); inlet.transform.SetParent(root, true);
            inlet.transform.position = new Vector3(ip.x, Mathf.Max(GroundY(ip.x, ip.y), WaterY) + 0.05f, ip.y);
            var inletComponent = inlet.AddComponent<EcoPollutionInlet>(); inletComponent.CreateVisual();
            WorldLabel(inlet.transform, "KİRLETİCİ GİRİŞ\n[E] Sızıntıyı kapat • 10M + 5P", new Vector3(0f, 2.6f, 0f), 0.008f);
        }
        else
        {
            // GDD §9: small hydro may only stand on a natural-flow site with a fish pass (the mountain stream mouth).
            Vector2 hp = HydroPad;
            KeepOut.Add(new Rect(hp.x - 5f, hp.y - 5f, 10f, 10f));
            var site = new GameObject("Doğal akış alanı (hidro)"); site.transform.SetParent(root, true);
            site.transform.position = new Vector3(hp.x, Mathf.Max(GroundY(hp.x, hp.y), WaterY) + 0.05f, hp.y);
            var hydro = site.AddComponent<EcoHydroSite>(); hydro.radius = 8f;
            WorldLabel(site.transform, "DOĞAL AKIŞ ALANI\nKüçük hidro santrali burada kurulabilir", new Vector3(0f, 2.6f, 0f), 0.008f);
        }
        KeepOut.Add(new Rect(center.x - radius * 1.2f, center.y - radius * 1.2f, radius * 2.4f, radius * 2.4f));
        report.AppendLine("Göl: " + name + " " + (polluted ? "(kirli)" : "(temiz)") + " merkez=" + center + " yarıçap=" + radius);
    }

    // ---------------------------------------------------------------- models

    private static ModelSet BuildSet(string[] include, string[] exclude, params string[] folders)
    {
        var set = new ModelSet();
        var valid = folders.Where(AssetDatabase.IsValidFolder).ToArray();
        if (valid.Length == 0) return set;
        foreach (var guid in AssetDatabase.FindAssets("t:GameObject", valid))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            if (!include.Any(k => n.Contains(k)) || exclude.Any(k => n.Contains(k))) continue;
            var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (go == null || go.GetComponentInChildren<MeshRenderer>(true) == null) continue;
            float natural = NaturalHeight(go);
            if (natural < 0.05f) continue;
            set.models.Add(go); set.heights.Add(natural);
        }
        if (set.Any) set.average = set.heights.Average();
        return set;
    }

    private static float NaturalHeight(GameObject model)
    {
        var temp = (GameObject)PrefabUtility.InstantiatePrefab(model);
        if (temp == null) return 0f;
        temp.transform.position = Vector3.zero; temp.transform.rotation = Quaternion.identity; temp.transform.localScale = Vector3.one;
        float h = TryBounds(temp, out var b) ? b.size.y : 0f;
        Object.DestroyImmediate(temp);
        return h;
    }

    private static bool TryBounds(GameObject go, out Bounds bounds)
    {
        bounds = new Bounds(go.transform.position, Vector3.zero); bool found = false;
        foreach (var r in go.GetComponentsInChildren<Renderer>())
        {
            if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
            if (!found) { bounds = r.bounds; found = true; } else bounds.Encapsulate(r.bounds);
        }
        return found;
    }

    private static string[] KenneyFolders() => new[]
    {
        NatureKitFolder,
        "Assets/3d_nature_mini_forest_kit_nature_stylized_lowpoly_modular_cc0_kenney_0031",
    };

    private static ModelSet BuildLeafyTrees(bool street = false)
    {
        var excluded = new List<string> { "palm", "pine", "plateau", "fall", "blocks", "detailed" };
        if (street) excluded.AddRange(new[] { "cone", "tall" });
        return BuildSet(new[] { "tree_" }, excluded.ToArray(), NatureTreeFolder);
    }

    // Instantiates a model/prefab standing on `pos`, scaled uniformly to fit the given limits, then rotated by yaw about its own centre.
    private static GameObject SpawnModel(GameObject model, Transform parent, Vector3 pos, float yaw, float targetHeight,
        float maxWidth = 0f, float maxDepth = 0f, bool addCollider = false, bool onlyShrink = false)
    {
        var go = (GameObject)PrefabUtility.InstantiatePrefab(model, parent);
        if (go == null) return null;
        go.transform.position = pos; go.transform.rotation = Quaternion.identity; go.transform.localScale = Vector3.one;
        if (!TryBounds(go, out var b)) { Object.DestroyImmediate(go); return null; }
        float s = float.MaxValue;
        if (targetHeight > 0f && b.size.y > 0.001f) s = Mathf.Min(s, targetHeight / b.size.y);
        if (maxWidth > 0f && b.size.x > 0.001f) s = Mathf.Min(s, maxWidth / b.size.x);
        if (maxDepth > 0f && b.size.z > 0.001f) s = Mathf.Min(s, maxDepth / b.size.z);
        if (s == float.MaxValue) s = 1f;
        if (onlyShrink) s = Mathf.Min(1f, s);
        go.transform.localScale = Vector3.one * s;
        TryBounds(go, out b);
        go.transform.position += new Vector3(pos.x - b.center.x, pos.y - b.min.y, pos.z - b.center.z);
        TryBounds(go, out b);
        if (addCollider && go.GetComponentInChildren<Collider>() == null)
        {
            var box = go.AddComponent<BoxCollider>();
            box.center = go.transform.InverseTransformPoint(b.center);
            box.size = new Vector3(b.size.x / s, b.size.y / s, b.size.z / s);
        }
        if (Mathf.Abs(yaw) > 0.01f) go.transform.RotateAround(b.center, Vector3.up, yaw);
        return go;
    }

    private static GameObject FindZiplerModel(params string[] keys)
    {
        foreach (string root in new[] { "Assets/Zipler ve Modeller", "Assets/Modeller" })
        {
            if (!AssetDatabase.IsValidFolder(root)) continue;
            foreach (var sub in AssetDatabase.GetSubFolders(root))
            {
                string leaf = Path.GetFileName(sub).ToLowerInvariant();
                if (!keys.Any(k => leaf.Contains(k))) continue;
                GameObject best = null; int bestScore = -1;
                foreach (var guid in AssetDatabase.FindAssets("t:GameObject", new[] { sub }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    var go = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (go == null) continue;
                    int renderers = go.GetComponentsInChildren<MeshRenderer>(true).Length;
                    if (renderers == 0) continue;
                    int score = renderers + (path.EndsWith(".prefab") ? 1000 : 0);
                    if (score > bestScore) { best = go; bestScore = score; }
                }
                if (best != null) { report.AppendLine("Model [" + string.Join("/", keys) + "] = " + AssetDatabase.GetAssetPath(best)); return best; }
            }
        }
        report.AppendLine("Model bulunamadı [" + string.Join("/", keys) + "] -> yedek (basit) yapı kullanıldı");
        return null;
    }

    // ---------------------------------------------------------------- city

    private static bool Overlaps(Rect r) => KeepOut.Any(k => k.Overlaps(r));

    private static void BuildCity()
    {
        var root = Groups["City"];
        var apartment = FindZiplerModel("apartman");
        var modern = FindZiplerModel("modern");
        var traffic = FindZiplerModel("trafik");
        var bin = FindZiplerModel("cop");
        // The old map's "Lamba" group is mostly traffic lights; only a real lamp model replaces the procedural one.
        var lamp = lampPrefab != null && lampPrefab.name.ToLowerInvariant().Contains("lamp") ? lampPrefab : FindZiplerModel("lamba");
        KeepOut.Add(TankFarm);
        var city = Def(EcoRegionInfo.Kind.City);
        var cityRect = new Rect(city.center - city.size * 0.5f, city.size);
        // Houses may spill a little past the district edge (village outskirts) but never onto the glacier slope.
        var houseRect = Rect.MinMaxRect(cityRect.xMin - 5f, cityRect.yMin - 4f, cityRect.xMax + 4f, cityRect.yMax - 1f);
        // A town tile must stay inside its 50 m square: its neighbours change from run to run.
        if (tileMode) houseRect = Rect.MinMaxRect(cityRect.xMin + 1.5f, cityRect.yMin + 1.5f, cityRect.xMax - 1.5f, cityRect.yMax - 1.5f);

        // Civic buildings stand on the first plot of each main road out of the roundabout, facing their street.
        var civic = new (GameObject model, string name, string road, Vector2 side, bool fromEnd, float height, string icon, string detail)[]
        {
            // The Meshy market/clinic exports read as flat slabs from the iso camera; procedural buildings keep clear silhouettes.
            (null, "Mahalle Pazarı", "Batı Bulvarı", Vector2.up, false, 6f, "poi_market", "Ürün satışı ve günlük paketler. Siparişler [O] pazarın yanında."),
            (null, "Ev", "Ana Cadde (kuzey)", Vector2.right, false, 6.5f, "poi_home", "Mahalle çocuğunun evi. Bakım anları burada başlar."),
            // The bookstore asset bakes a white ground plate into its texture; a procedural civic hall reads cleaner.
            (null, "Kütüphane", "Doğu Bulvarı", Vector2.down, false, 7f, "poi_project", "Öğrenme kartları ve proje günlüğü [J]."),
            (null, "Sağlık Ocağı", "Ana Cadde (güney)", Vector2.left, true, 8f, "poi_station", "Kirli hava çocukların sağlığını etkiler."),
        };
        foreach (var plot in civic)
        {
            var road = Roads.First(r => r.name == plot.road);
            float along = plot.fromEnd ? road.dist[road.dist.Count - 1] - CivicAlong : CivicAlong;
            int k = road.dist.FindIndex(d => d >= along);
            Vector2 n = new Vector2(-road.tan[k].y, road.tan[k].x);
            float side = Vector2.Dot(n, plot.side) >= 0f ? 1f : -1f;
            const float depth = 7.5f;
            Vector2 c = road.pos[k] + n * side * (road.Width * 0.5f + Pave + 1.2f + depth * 0.5f);
            Vector2 face = -n * side;
            float yaw = Mathf.Atan2(-face.x, -face.y) * Mathf.Rad2Deg;
            var pos = new Vector3(c.x, GroundY(c.x, c.y), c.y);
            GameObject built = plot.model != null ? SpawnModel(plot.model, root, pos, yaw, plot.height, 9f, depth, true) : null;
            if (built == null) built = plot.name == "Ev" ? HomeBuilding(root, pos, yaw) : plot.name == "Kütüphane" ? CivicHall(root, pos, yaw)
                : plot.name == "Mahalle Pazarı" ? MarketHall(root, pos, yaw) : plot.name == "Sağlık Ocağı" ? Clinic(root, pos, yaw) : ProceduralBuilding(root, pos, yaw, 8.5f, depth, plot.height);
            built.name = plot.name;
            if (TryBounds(built, out var top))
                WorldLabel(built.transform, EcoUI.Upper(plot.name), built.transform.InverseTransformPoint(new Vector3(top.center.x, top.max.y + 1.2f, top.center.z)), 0.009f / Mathf.Max(0.01f, built.transform.lossyScale.x));
            EcoMapMarker.Add(built, plot.icon, plot.name, plot.detail, EcoMapMarker.Category.Service, plot.name == "Ev");
            if (plot.name == "Ev")
            {
                var door = new GameObject("Eco Home door").transform; door.SetParent(built.transform, true);
                Vector2 front = c + face * (depth * 0.5f + 1.1f); door.position = new Vector3(front.x, GroundY(front.x, front.y), front.y);
            }
            if (TryBounds(built, out var bounds)) KeepOut.Add(new Rect(bounds.min.x - 0.8f, bounds.min.z - 0.8f, bounds.size.x + 1.6f, bounds.size.z + 1.6f));
        }

        // Houses and apartments line every urban street, fronts towards the road.
        int placed = 0, rejectArea = 0, rejectRoad = 0, rejectOverlap = 0;
        foreach (var road in Roads.Where(r => r.kind == RoadKind.Avenue || r.kind == RoadKind.Street))
        {
            for (float along = 3.5f; along < road.dist[road.dist.Count - 1] - 2f; along += F(7f, 8.5f))
            {
                int k = road.dist.FindIndex(d => d >= along);
                if (k < 0 || road.junction[k]) continue;
                Vector2 p = road.pos[k], t = road.tan[k], n = new Vector2(-t.y, t.x);
                foreach (float side in new[] { -1f, 1f })
                {
                    float centreDist = Vector2.Distance(p, Roundabout);
                    bool tall = centreDist < 26f;
                    float width = tall ? F(8f, 9.5f) : F(5.5f, 7f), depth = tall ? F(7.5f, 9f) : F(5.5f, 6.5f);
                    // A town tile is a third of the old district: smaller lots, low houses only.
                    if (tileMode) { tall = false; width = F(4.2f, 5.2f); depth = F(4f, 4.8f); }
                    Vector2 c = p + n * side * (road.Width * 0.5f + Pave + 1.2f + depth * 0.5f);
                    if (!houseRect.Contains(c) || Vector2.Distance(c, Roundabout) < RoundaboutR + (tileMode ? 3.5f : 9f)) { rejectArea++; continue; }
                    // On curves the nearest kerb is a little closer than the setback measured along the normal.
                    if (RoadEdgeDistance(c.x, c.y, true, true) < depth * 0.5f - 0.6f) { rejectRoad++; continue; }
                    float reach = Mathf.Max(width, depth) * 0.5f;
                    var footprint = new Rect(c.x - reach, c.y - reach, reach * 2f, reach * 2f);
                    if (Overlaps(footprint)) { rejectOverlap++; continue; }
                    Vector2 face = -n * side; // from the house towards the road
                    float yaw = Mathf.Atan2(-face.x, -face.y) * Mathf.Rad2Deg;
                    var pos = new Vector3(c.x, GroundY(c.x, c.y), c.y);
                    GameObject model; float height; bool shrinkOnly = false;
                    if (tall) { model = apartment; height = F(10f, 15f); }
                    else if (housePrefab != null && rng.NextDouble() < 0.5) { model = housePrefab; height = 0f; shrinkOnly = true; }
                    else { model = modern != null ? modern : housePrefab; height = F(5f, 7f); shrinkOnly = model == housePrefab; }
                    GameObject built = model != null ? SpawnModel(model, root, pos, yaw, height, width, depth, true, shrinkOnly) : null;
                    if (built == null) built = ProceduralBuilding(root, pos, yaw, width, depth, tall ? F(8f, 13f) : F(4.5f, 6.5f));
                    built.name = "Building " + placed;
                    if (TryBounds(built, out var bounds)) KeepOut.Add(new Rect(bounds.min.x - 0.8f, bounds.min.z - 0.8f, bounds.size.x + 1.6f, bounds.size.z + 1.6f));
                    else KeepOut.Add(footprint);
                    placed++;
                }
            }
        }
        report.AppendLine("Şehir: göbekli kavşak, 4 kamu yapısı, sokak kenarlarına " + placed + " bina (ızgara blok yok; elenen aday: alan "
            + rejectArea + ", yol " + rejectRoad + ", çakışma " + rejectOverlap + ")");

        // Infill: the second row of smaller houses inside each block, each facing its nearest street (as real lots do).
        int infill = 0, inNear = 0, inFar = 0, inOverlap = 0;
        var urban = Roads.Where(r => r.Urban).ToList();
        float lot = tileMode ? 1.6f : 3f;
        for (float x = houseRect.xMin + 2f; x < houseRect.xMax - 2f; x += lot)
            for (float z = houseRect.yMin + 2f; z < houseRect.yMax - 2f; z += lot)
            {
                var c = new Vector2(x + F(-1f, 1f) * lot / 3f, z + F(-1f, 1f) * lot / 3f);
                if (Vector2.Distance(c, Roundabout) < RoundaboutR + (tileMode ? 3.5f : 9f)) continue;
                float w = tileMode ? F(3.8f, 4.6f) : F(5f, 6.5f), d = tileMode ? F(3.6f, 4.4f) : F(5f, 6f), reach = Mathf.Max(w, d) * 0.5f + (tileMode ? 0.1f : 0.4f);
                float edge = RoadEdgeDistance(c.x, c.y, true, true);
                if (edge < reach) { inNear++; continue; }
                if (edge > 13f) { inFar++; continue; }
                if (Overlaps(new Rect(c.x - reach, c.y - reach, reach * 2f, reach * 2f))) { inOverlap++; continue; }
                Vector2 nearest = c; float bestD = float.MaxValue;
                foreach (var r in urban)
                    foreach (var q in r.pos) { float dd = (q - c).sqrMagnitude; if (dd < bestD) { bestD = dd; nearest = q; } }
                Vector2 face = (nearest - c).normalized;
                float yaw = Mathf.Atan2(-face.x, -face.y) * Mathf.Rad2Deg;
                yaw = Mathf.Round(yaw / 15f) * 15f; // lots are surveyed in neat angles
                var pos = new Vector3(c.x, GroundY(c.x, c.y), c.y);
                var model = housePrefab != null && rng.NextDouble() < 0.5 ? housePrefab : modern;
                GameObject built = model != null ? SpawnModel(model, root, pos, yaw, F(4.5f, 6f), w, d, true, model == housePrefab) : null;
                if (built == null) built = ProceduralBuilding(root, pos, yaw, w, d, F(4f, 6f));
                built.name = "House " + infill;
                if (TryBounds(built, out var bounds)) KeepOut.Add(new Rect(bounds.min.x - 1f, bounds.min.z - 1f, bounds.size.x + 2f, bounds.size.z + 2f));
                else KeepOut.Add(new Rect(c.x - reach, c.y - reach, reach * 2f, reach * 2f));
                infill++;
            }
        report.AppendLine("Şehir: " + infill + " iç parsel evi (en yakın sokağa bakar; elenen: yola yakın " + inNear + ", uzak " + inFar + ", çakışma " + inOverlap + ", KeepOut " + KeepOut.Count + ")");

        // Street trees stand on the outer edge of the avenue and boulevard pavements.
        var streetTrees = BuildLeafyTrees(street: true);
        int planted = 0;
        if (streetTrees.Any)
            foreach (var road in Roads.Where(r => r.kind == RoadKind.Avenue || r.name.Contains("Bulvar")))
                for (float along = 11.5f; along < road.dist[road.dist.Count - 1] - 3f; along += 13f)
                {
                    int k = road.dist.FindIndex(d => d >= along);
                    if (k < 0 || road.nearJunction[k]) continue;
                    Vector2 n = new Vector2(-road.tan[k].y, road.tan[k].x);
                    foreach (float side in new[] { -1f, 1f })
                    {
                        Vector2 p = road.pos[k] + n * side * (road.Width * 0.5f + 1.45f);
                        if (!houseRect.Contains(p) || Overlaps(new Rect(p.x - 0.6f, p.y - 0.6f, 1.2f, 1.2f))) continue;
                        int idx = rng.Next(streetTrees.models.Count);
                        var holder = new GameObject("Street tree"); holder.transform.SetParent(root, false);
                        holder.transform.position = new Vector3(p.x, SampleGrid(roadField, p.x, p.y) + 0.15f, p.y);
                        if (SpawnModel(streetTrees.models[idx], holder.transform, holder.transform.position, F(0f, 360f), F(3.6f, 4.6f), 2.6f, 2.6f) == null)
                        { Object.DestroyImmediate(holder); continue; }
                        var trunk = holder.AddComponent<CapsuleCollider>(); trunk.radius = 0.25f; trunk.height = 2.5f; trunk.center = Vector3.up * 1.25f;
                        planted++;
                    }
                }
        report.AppendLine("Şehir: " + planted + " cadde ağacı");
        if (traffic != null)
            foreach (var o in new[] { new Vector2(-9f, -12.5f), new Vector2(12.5f, -9f), new Vector2(9f, 12.5f), new Vector2(-12.5f, 9f) })
            {
                var p = Roundabout + o;
                SpawnModel(traffic, root, new Vector3(p.x, GroundY(p.x, p.y) + 0.17f, p.y), 0f, 3.6f, 0f, 0f, true);
            }
        if (bin != null)
            foreach (var o in new[] { new Vector2(-14f, -5f), new Vector2(14f, 5f), new Vector2(5f, 14f) })
            {
                var p = Roundabout + o;
                if (RoadEdgeDistance(p.x, p.y) < -1.8f) continue;
                SpawnModel(bin, root, new Vector3(p.x, GroundY(p.x, p.y) + 0.17f, p.y), F(0f, 360f), 0.9f, 0f, 0f, true);
            }
        // Small pocket parks fill the gaps between the crescents and the boulevards.
        var benchMat = Mat("BenchWood", new Color(0.55f, 0.36f, 0.2f), 0.1f);
        int benches = 0;
        for (int i = 0; i < 160 && benches < 10; i++)
        {
            Vector2 c = new Vector2(F(cityRect.xMin + 4f, cityRect.xMax - 4f), F(cityRect.yMin + 4f, cityRect.yMax - 4f));
            if (RoadEdgeDistance(c.x, c.y) < 0.6f || Overlaps(new Rect(c.x - 1.5f, c.y - 1.5f, 3f, 3f))) continue;
            var bench = Group("Bench", root); bench.position = new Vector3(c.x, GroundY(c.x, c.y), c.y);
            bench.rotation = FaceNearestRoad(c);
            Prim(PrimitiveType.Cube, "Seat", bench, new Vector3(0f, 0.45f, 0f), new Vector3(1.6f, 0.08f, 0.45f), benchMat, true);
            Prim(PrimitiveType.Cube, "Back", bench, new Vector3(0f, 0.75f, 0.2f), new Vector3(1.6f, 0.4f, 0.06f), benchMat);
            Prim(PrimitiveType.Cube, "Leg", bench, new Vector3(-0.65f, 0.22f, 0f), new Vector3(0.08f, 0.44f, 0.4f), Mat("LampMetal", new Color(0.18f, 0.2f, 0.22f), 0.4f, 0.6f));
            Prim(PrimitiveType.Cube, "Leg", bench, new Vector3(0.65f, 0.22f, 0f), new Vector3(0.08f, 0.44f, 0.4f), Mat("LampMetal", new Color(0.18f, 0.2f, 0.22f), 0.4f, 0.6f));
            KeepOut.Add(new Rect(c.x - 1.2f, c.y - 1.2f, 2.4f, 2.4f));
            benches++;
        }
        int lamps = AddCityStreetLamps(root, Groups["Roads"], lamp);
        report.AppendLine("Şehir: " + lamps + " sokak lambası");
    }

    // The child's home: a warm-coloured two-storey house with a garden fence (kept procedural so it is recognisable).
    private static GameObject HomeBuilding(Transform parent, Vector3 pos, float yaw)
    {
        var root = Group("Ev", parent); root.position = pos; root.rotation = Quaternion.Euler(0f, yaw, 0f);
        var wall = Mat("HomeWall", new Color(0.95f, 0.86f, 0.68f), 0.1f);
        var roof = Mat("HomeRoof", new Color(0.78f, 0.33f, 0.25f), 0.15f);
        var trim = Mat("HomeTrim", new Color(0.98f, 0.97f, 0.94f), 0.2f);
        Prim(PrimitiveType.Cube, "Body", root, new Vector3(0f, 2.6f, 0f), new Vector3(8f, 5.2f, 7f), wall, true);
        var r1 = Prim(PrimitiveType.Cube, "Roof L", root, new Vector3(0f, 6.1f, -1.9f), new Vector3(8.8f, 0.3f, 4.6f), roof);
        r1.transform.localRotation = Quaternion.Euler(-32f, 0f, 0f);
        var r2 = Prim(PrimitiveType.Cube, "Roof R", root, new Vector3(0f, 6.1f, 1.9f), new Vector3(8.8f, 0.3f, 4.6f), roof);
        r2.transform.localRotation = Quaternion.Euler(32f, 0f, 0f);
        Prim(PrimitiveType.Cube, "Door", root, new Vector3(0f, 1.15f, -3.53f), new Vector3(1.3f, 2.3f, 0.1f), Mat("HomeDoor", new Color(0.30f, 0.45f, 0.36f), 0.2f));
        var glow = Mat("HomeWindow", new Color(1f, 0.92f, 0.7f), 0.6f, 0f, false, new Color(1f, 0.8f, 0.5f) * 0.6f);
        foreach (float x in new[] { -2.6f, 2.6f })
        {
            Prim(PrimitiveType.Cube, "Window", root, new Vector3(x, 1.6f, -3.53f), new Vector3(1.4f, 1.2f, 0.1f), glow);
            Prim(PrimitiveType.Cube, "Window up", root, new Vector3(x, 4.0f, -3.53f), new Vector3(1.4f, 1.1f, 0.1f), glow);
            Prim(PrimitiveType.Cube, "Sill", root, new Vector3(x, 0.95f, -3.6f), new Vector3(1.6f, 0.12f, 0.2f), trim);
            Prim(PrimitiveType.Cube, "Flower box", root, new Vector3(x, 3.35f, -3.68f), new Vector3(1.5f, 0.3f, 0.3f), Mat("FlowerBox", new Color(0.86f, 0.38f, 0.48f), 0.2f));
        }
        Prim(PrimitiveType.Cube, "Chimney", root, new Vector3(2.4f, 7f, 1.2f), new Vector3(0.8f, 1.6f, 0.8f), Mat("HomeChimney", new Color(0.55f, 0.32f, 0.26f), 0.1f));
        return root.gameObject;
    }

    // A small civic hall (library): pale stone, a portico of columns and a green roof, front facing local -z.
    private static GameObject CivicHall(Transform parent, Vector3 pos, float yaw)
    {
        var root = Group("Kütüphane", parent); root.position = pos; root.rotation = Quaternion.Euler(0f, yaw, 0f);
        var stone = Mat("HallStone", new Color(0.88f, 0.85f, 0.78f), 0.15f);
        var roof = Mat("HallRoof", new Color(0.30f, 0.52f, 0.42f), 0.2f);
        var glass = Mat("BuildingGlass", new Color(0.35f, 0.5f, 0.6f), 0.85f, 0.2f);
        Prim(PrimitiveType.Cube, "Plinth", root, new Vector3(0f, 0.2f, 0.3f), new Vector3(9f, 0.4f, 7.6f), stone, true);
        Prim(PrimitiveType.Cube, "Hall", root, new Vector3(0f, 2.6f, 1f), new Vector3(8f, 4.6f, 5.6f), stone, true);
        Prim(PrimitiveType.Cube, "Roof", root, new Vector3(0f, 5.1f, 0.4f), new Vector3(8.8f, 0.5f, 7.2f), roof);
        Prim(PrimitiveType.Cube, "Pediment", root, new Vector3(0f, 5.65f, -2.7f), new Vector3(6.2f, 0.7f, 0.6f), stone);
        for (int i = 0; i < 4; i++)
            Prim(PrimitiveType.Cylinder, "Column", root, new Vector3(-2.7f + i * 1.8f, 2.6f, -2.6f), new Vector3(0.5f, 2.3f, 0.5f), stone);
        Prim(PrimitiveType.Cube, "Door", root, new Vector3(0f, 1.5f, -1.83f), new Vector3(1.5f, 2.4f, 0.1f), Mat("HallDoor", new Color(0.36f, 0.24f, 0.16f), 0.2f));
        foreach (float x in new[] { -2.6f, 2.6f })
            Prim(PrimitiveType.Cube, "Window", root, new Vector3(x, 2.8f, -1.83f), new Vector3(1.4f, 1.8f, 0.1f), glass);
        return root.gameObject;
    }

    // Neighbourhood market: open-fronted hall with a striped awning and produce crates.
    private static GameObject MarketHall(Transform parent, Vector3 pos, float yaw)
    {
        var root = Group("Mahalle Pazarı", parent); root.position = pos; root.rotation = Quaternion.Euler(0f, yaw, 0f);
        var wall = Mat("MarketWall", new Color(0.93f, 0.88f, 0.76f), 0.1f);
        var roof = Mat("MarketRoof", new Color(0.36f, 0.30f, 0.26f), 0.15f);
        Prim(PrimitiveType.Cube, "Hall", root, new Vector3(0f, 2.2f, 1.2f), new Vector3(8f, 4.4f, 5f), wall, true);
        Prim(PrimitiveType.Cube, "Roof", root, new Vector3(0f, 4.6f, 1.2f), new Vector3(8.6f, 0.4f, 5.6f), roof);
        for (int i = 0; i < 8; i++)
        {
            var stripe = Prim(PrimitiveType.Cube, "Awning", root, new Vector3(-3.5f + i * 1f, 3.3f, -2.1f), new Vector3(1f, 0.12f, 2.2f),
                Mat(i % 2 == 0 ? "AwningRed" : "AwningWhite", i % 2 == 0 ? new Color(0.86f, 0.30f, 0.27f) : new Color(0.97f, 0.95f, 0.9f), 0.2f));
            stripe.transform.localRotation = Quaternion.Euler(-18f, 0f, 0f);
        }
        var crate = Mat("CrateWood", new Color(0.62f, 0.44f, 0.26f), 0.1f);
        Color[] produce = { new Color(0.47f, 0.72f, 0.3f), new Color(0.95f, 0.55f, 0.2f), new Color(0.86f, 0.25f, 0.22f) };
        for (int i = 0; i < 3; i++)
        {
            Prim(PrimitiveType.Cube, "Crate", root, new Vector3(-2.4f + i * 2.4f, 0.45f, -2.2f), new Vector3(1.6f, 0.9f, 1f), crate, true);
            Prim(PrimitiveType.Cube, "Produce", root, new Vector3(-2.4f + i * 2.4f, 0.95f, -2.2f), new Vector3(1.4f, 0.18f, 0.85f), Mat("Produce" + i, produce[i], 0.3f));
        }
        Prim(PrimitiveType.Cube, "Counter", root, new Vector3(0f, 0.6f, -1.25f), new Vector3(7.6f, 1.2f, 0.4f), Mat("MarketCounter", new Color(0.44f, 0.30f, 0.18f), 0.1f), true);
        return root.gameObject;
    }

    // Health centre: white walls, a teal band and a green cross sign above the entrance.
    private static GameObject Clinic(Transform parent, Vector3 pos, float yaw)
    {
        var root = Group("Sağlık Ocağı", parent); root.position = pos; root.rotation = Quaternion.Euler(0f, yaw, 0f);
        var white = Mat("ClinicWall", new Color(0.95f, 0.96f, 0.95f), 0.2f);
        var teal = Mat("ClinicBand", new Color(0.24f, 0.62f, 0.62f), 0.2f);
        var green = Mat("ClinicCross", new Color(0.28f, 0.78f, 0.47f), 0.3f, 0f, false, new Color(0.2f, 0.7f, 0.4f) * 0.6f);
        var glass = Mat("BuildingGlass", new Color(0.35f, 0.5f, 0.6f), 0.85f, 0.2f);
        Prim(PrimitiveType.Cube, "Body", root, new Vector3(0f, 2.4f, 0.6f), new Vector3(8f, 4.8f, 6f), white, true);
        Prim(PrimitiveType.Cube, "Band", root, new Vector3(0f, 4.55f, 0.6f), new Vector3(8.1f, 0.5f, 6.1f), teal);
        Prim(PrimitiveType.Cube, "Roof", root, new Vector3(0f, 4.95f, 0.6f), new Vector3(8.4f, 0.3f, 6.4f), Mat("BuildingRoof", new Color(0.22f, 0.24f, 0.26f), 0.1f));
        Prim(PrimitiveType.Cube, "Canopy", root, new Vector3(0f, 2.7f, -3.0f), new Vector3(3.6f, 0.2f, 1.6f), teal);
        Prim(PrimitiveType.Cube, "Door", root, new Vector3(0f, 1.2f, -2.43f), new Vector3(1.8f, 2.4f, 0.1f), glass);
        foreach (float x in new[] { -2.8f, 2.8f }) Prim(PrimitiveType.Cube, "Window", root, new Vector3(x, 2.6f, -2.43f), new Vector3(1.6f, 1.4f, 0.1f), glass);
        Prim(PrimitiveType.Cube, "Cross V", root, new Vector3(0f, 3.75f, -2.5f), new Vector3(0.45f, 1.3f, 0.12f), green);
        Prim(PrimitiveType.Cube, "Cross H", root, new Vector3(0f, 3.75f, -2.5f), new Vector3(1.3f, 0.45f, 0.12f), green);
        return root.gameObject;
    }

    [MenuItem("EcoQuest/World/Complete city street lighting")]
    public static void CompleteCityStreetLighting()
    {
        var world = GameObject.Find("EcoWorld");
        if (EditorApplication.isPlayingOrWillChangePlaymode || SceneManager.GetActiveScene().path != TargetScene || world == null)
            throw new System.InvalidOperationException("Open EcoWorld in Edit Mode.");

        var city = world.transform.Find("City");
        var roads = world.transform.Find("Roads");
        if (city == null || roads == null) throw new System.InvalidOperationException("The city and roads groups are required.");

        report = new StringBuilder();
        DefineRegions();
        DefineRoads();
        foreach (var road in Roads) SampleRoad(road);
        MarkJunctions();
        CollectCrossings();

        var original = city.Cast<Transform>().FirstOrDefault(t => IsStreetLamp(t) && PrefabUtility.IsPartOfPrefabInstance(t));
        var model = original != null ? PrefabUtility.GetCorrespondingObjectFromSource(original.gameObject) : FindZiplerModel("lamba");
        int added = AddCityStreetLamps(city, roads, model);
        EditorSceneManager.MarkSceneDirty(world.scene);
        Debug.Log("EcoWorld: " + added + " street lamps added.");
    }

    private static bool IsStreetLamp(Transform item)
        => item.name == "Street lamp" || item.name.IndexOf("street+lamp", System.StringComparison.OrdinalIgnoreCase) >= 0
            || item.name.IndexOf("street lamp 3d", System.StringComparison.OrdinalIgnoreCase) >= 0;

    private static int AddCityStreetLamps(Transform city, Transform roads, GameObject model)
    {
        const float spacing = 7.5f;
        const float minimumGap = 4.5f;
        var cityDef = Def(EcoRegionInfo.Kind.City);
        var district = new Rect(cityDef.center - cityDef.size * 0.5f, cityDef.size);
        var litArea = Rect.MinMaxRect(district.xMin, 31f * L, district.xMax, district.yMax);
        var positions = city.Cast<Transform>().Where(IsStreetLamp)
            .Select(t => new Vector2(t.position.x, t.position.z)).ToList();
        var trees = city.Cast<Transform>().Where(t => t.name == "Street tree")
            .Select(t => new Vector2(t.position.x, t.position.z)).ToArray();
        var pavements = roads.GetComponentsInChildren<EcoGround>()
            .Where(g => g.surface == EcoGround.Surface.Plaza)
            .SelectMany(g => g.GetComponents<Collider>()).Where(c => c.enabled).ToList();
        Physics.SyncTransforms();

        int added = 0;
        foreach (var road in Roads.Where(r => r.Urban || r.kind == RoadKind.Country))
        {
            float end = road.dist[road.dist.Count - 1];
            if (road.kind == RoadKind.Country) end = Mathf.Min(end, LakeApproachPavementLength);
            bool ring = road.kind == RoadKind.Ring;
            float preferredSide = ring ? -1f : 1f;
            for (float along = 3.5f; along < end - 1.5f; along += spacing)
            {
                int index = road.dist.FindIndex(d => d >= along);
                if (index < 0 || road.junction[index] || OnCrossing(road.pos[index])) continue;
                Vector2 normal = new Vector2(-road.tan[index].y, road.tan[index].x);
                Vector2 offset = normal * (road.Width * 0.5f + 0.72f);
                Vector2 outer = road.pos[index] - offset;
                Vector2 opposite = road.pos[index] + offset;
                if (positions.Any(p => (p - outer).sqrMagnitude < minimumGap * minimumGap
                    || (!ring && (p - opposite).sqrMagnitude < minimumGap * minimumGap))) continue;

                for (int attempt = 0; attempt < (ring ? 1 : 2); attempt++)
                {
                    float side = attempt == 0 ? preferredSide : -preferredSide;
                    Vector2 point = side < 0f ? outer : opposite;
                    if (!litArea.Contains(point) || trees.Any(p => (p - point).sqrMagnitude < 1.4f * 1.4f)) continue;

                    var position = new Vector3(point.x, Ground0, point.y);
                    if (!RaycastGround(pavements, position, out float sidewalkHeight)) continue;
                    position.y = sidewalkHeight + 0.01f;
                    var obstacles = Physics.OverlapBox(position + Vector3.up * 1.7f,
                        new Vector3(0.26f, 1.65f, 0.26f), Quaternion.identity, ~(1 << 2), QueryTriggerInteraction.Ignore);
                    if (obstacles.Any(c => !EcoGround.IsGround(c))) continue;

                    PlaceLamp(city, model, position, Mathf.Atan2(-normal.x * side, -normal.y * side) * Mathf.Rad2Deg);
                    positions.Add(point);
                    if (!ring) preferredSide = -side;
                    added++;
                    break;
                }
            }
        }
        return added;
    }

    private static void PlaceLamp(Transform parent, GameObject lampModel, Vector3 pos, float yaw)
    {
        if (lampModel != null && SpawnModel(lampModel, parent, pos, yaw, 3.8f, 0f, 0f, false, false) != null) return;
        var lamp = Group("Street lamp", parent); lamp.position = pos; lamp.rotation = Quaternion.Euler(0f, yaw, 0f); lamp.localScale = Vector3.one * 0.72f;
        var metal = Mat("LampMetal", new Color(0.18f, 0.2f, 0.22f), 0.4f, 0.6f);
        Prim(PrimitiveType.Cylinder, "Pole", lamp, new Vector3(0f, 2.6f, 0f), new Vector3(0.14f, 2.6f, 0.14f), metal);
        Prim(PrimitiveType.Cube, "Arm", lamp, new Vector3(0f, 5.1f, -0.5f), new Vector3(0.12f, 0.1f, 1.2f), metal);
        Prim(PrimitiveType.Cube, "Lamp head", lamp, new Vector3(0f, 5.0f, -1.0f), new Vector3(0.35f, 0.14f, 0.7f),
            Mat("LampGlow", new Color(1f, 0.93f, 0.7f), 0.2f, 0f, false, new Color(1f, 0.85f, 0.5f) * 1.4f));
    }

    private static GameObject ProceduralBuilding(Transform parent, Vector3 pos, float yaw, float w, float d, float h)
    {
        var tint = new Color(F(0.62f, 0.86f), F(0.58f, 0.78f), F(0.52f, 0.72f));
        var root = Group("Building", parent); root.position = pos; root.rotation = Quaternion.Euler(0f, yaw, 0f);
        Prim(PrimitiveType.Cube, "Body", root, new Vector3(0f, h * 0.5f, 0f), new Vector3(w, h, d), Mat("BuildingWall" + rng.Next(4), tint, 0.1f), true);
        Prim(PrimitiveType.Cube, "Roof", root, new Vector3(0f, h + 0.2f, 0f), new Vector3(w + 0.6f, 0.4f, d + 0.6f), Mat("BuildingRoof", new Color(0.22f, 0.24f, 0.26f), 0.1f));
        var glass = Mat("BuildingGlass", new Color(0.35f, 0.5f, 0.6f), 0.85f, 0.2f);
        int floors = Mathf.Max(1, Mathf.FloorToInt(h / 3.4f));
        for (int f = 0; f < floors; f++)
            Prim(PrimitiveType.Cube, "Windows", root, new Vector3(0f, 1.8f + f * 3.4f, -d * 0.5f - 0.03f), new Vector3(w * 0.82f, 1.5f, 0.08f), glass);
        Prim(PrimitiveType.Cube, "Entrance", root, new Vector3(0f, 1.1f, -d * 0.5f - 0.05f), new Vector3(1.4f, 2.2f, 0.1f), Mat("BuildingDoor", new Color(0.3f, 0.24f, 0.2f), 0.2f));
        return root.gameObject;
    }

    // ---------------------------------------------------------------- industry

    private static void BuildIndustry()
    {
        var root = Groups["Industry"];
        BuildFactory(root, "Fabrika A", P(129, 88.6f), 0f, new Vector3(16f, 9f, 9f), 2, true);
        BuildFactory(root, "Fabrika B", P(130, 104.4f), 0f, new Vector3(18f, 8f, 7f), 2, true);
        BuildFactory(root, "Depo C", P(114, 70), 90f, new Vector3(14f, 6f, 9f), 1, false);
        BuildFactory(root, "Depo D", P(140, 70.6f), 0f, new Vector3(12f, 6f, 9f), 1, false);

        var tankMat = Mat("TankSteel", new Color(0.62f, 0.66f, 0.68f), 0.5f, 0.5f);
        var tanks = Group("Tank farm", root);
        for (int i = 0; i < 4; i++)
        {
            float x = 106f * L + (i % 2) * 6f, z = 90f * L + (i / 2) * 6.5f; // clear of Fabrika Halkası
            var t = Prim(PrimitiveType.Cylinder, "Tank", tanks, new Vector3(x, GroundY(x, z) + 2.6f, z), new Vector3(4.6f, 2.6f, 4.6f), tankMat, true);
            Prim(PrimitiveType.Cylinder, "Tank cap", t.transform, new Vector3(0f, 1.02f, 0f), new Vector3(0.9f, 0.04f, 0.9f), Mat("TankCap", new Color(0.3f, 0.33f, 0.35f), 0.3f, 0.5f));
        }
        KeepOut.Add(TankFarm);

        var yard = Group("Container yard", root);
        Color[] colors = { new Color(0.75f, 0.25f, 0.2f), new Color(0.2f, 0.4f, 0.6f), new Color(0.8f, 0.6f, 0.2f), new Color(0.25f, 0.5f, 0.35f) };
        for (int i = 0; i < 10; i++)
        {
            float x = 127f * L + (i % 2) * 2.2f - 1.1f, z = 66f * L + (i / 2) * 5f - 10f;
            if (RoadEdgeDistance(x, z) < 1.4f) continue;
            int stack = 1 + rng.Next(3);
            for (int s = 0; s < stack; s++)
                Prim(PrimitiveType.Cube, "Container", yard, new Vector3(x, GroundY(x, z) + 0.9f + s * 1.8f, z), new Vector3(1.8f, 1.75f, 4.2f),
                    Mat("Container" + (i % 4), colors[i % 4], 0.3f, 0.3f), true);
        }

        // Dumped waste by the depot road: gives the recycler something to do in the worst region.
        var junk = Group("Dump site", root);
        int dumped = 0;
        foreach (var name in new[] { "MetalScrap", "PlasticScrap", "OpenBox", "StorageBarrel", "SupplyBox" })
        {
            var prefab = Resources.Load<GameObject>("EcoArt/" + name);
            if (prefab == null) continue;
            for (int i = 0; i < 5; i++)
            {
                float x = F(108f * L, 120f * L), z = F(56f * L, 64f * L);
                if (RoadEdgeDistance(x, z) < 1.5f) continue;
                var item = (GameObject)PrefabUtility.InstantiatePrefab(prefab, junk);
                item.transform.position = new Vector3(x, GroundY(x, z) + 0.05f, z); item.transform.rotation = Quaternion.Euler(0f, F(0f, 360f), 0f);
                dumped++;
            }
        }
        if (dumped > 0) EcoMapMarker.Add(junk.gameObject, "scrap", "Atık sahası", "Geri dönüşüm aracıyla metal ve plastik topla.", EcoMapMarker.Category.Industry);

        // Outfall pipe where the polluted canal starts.
        var pipe = Group("Atık su çıkışı", root);
        Vector2 o = P(135.6f, 62.6f);
        pipe.position = new Vector3(o.x, GroundY(o.x, o.y) + 0.6f, o.y);
        var steel = Mat("PipeSteel", new Color(0.45f, 0.48f, 0.5f), 0.4f, 0.5f);
        var pipeBody = Prim(PrimitiveType.Cylinder, "Pipe", pipe, Vector3.zero, new Vector3(1.1f, 1.6f, 1.1f), steel, true);
        pipeBody.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        EcoMapMarker.Add(pipe.gameObject, "poi_inlet", "Atık su çıkışı", "Fabrikaların kirli suyu bu kanalla Fabrika Gölü'ne iniyor.", EcoMapMarker.Category.Danger);
        report.AppendLine("Sanayi: 2 işlevsel (filtre takılabilir) + 2 depo, tanklar, konteynerler, atık sahası, kirli kanal");
    }

    private static void BuildFactory(Transform parent, string name, Vector2 xz, float yaw, Vector3 size, int chimneys, bool functional)
    {
        var root = Group(name, parent);
        root.position = new Vector3(xz.x, GroundY(xz.x, xz.y), xz.y); root.rotation = Quaternion.Euler(0f, yaw, 0f);
        var concrete = Mat("FactoryConcrete", new Color(0.55f, 0.57f, 0.57f), 0.1f);
        var roofMat = Mat("FactoryRoof", new Color(0.17f, 0.2f, 0.22f), 0.15f);
        var brick = Mat("FactoryBrick", new Color(0.55f, 0.27f, 0.2f), 0.05f);
        var red = Mat("FactoryRed", new Color(0.78f, 0.2f, 0.17f), 0.1f);
        var glass = Mat("FactoryGlass", new Color(0.45f, 0.6f, 0.68f), 0.85f, 0.2f);
        Prim(PrimitiveType.Cube, "Hall", root, new Vector3(0f, size.y * 0.5f, 0f), size, concrete);
        // Saw-tooth roof reads as industry from the isometric view.
        int teeth = Mathf.Max(2, Mathf.RoundToInt(size.x / 4f));
        for (int i = 0; i < teeth; i++)
        {
            float x = -size.x * 0.5f + (i + 0.5f) * size.x / teeth;
            var tooth = Prim(PrimitiveType.Cube, "Roof tooth", root, new Vector3(x, size.y + 0.9f, 0f), new Vector3(size.x / teeth * 0.98f, 0.25f, size.z * 1.02f), roofMat);
            tooth.transform.localRotation = Quaternion.Euler(0f, 0f, 22f);
        }
        Prim(PrimitiveType.Cube, "Gate", root, new Vector3(0f, 1.7f, -size.z * 0.5f - 0.03f), new Vector3(4f, 3.4f, 0.2f), roofMat);
        for (int i = 0; i < 4; i++)
            Prim(PrimitiveType.Cube, "Window", root, new Vector3(-size.x * 0.36f + i * size.x * 0.24f, size.y * 0.68f, -size.z * 0.5f - 0.03f), new Vector3(2.2f, 1.2f, 0.12f), glass);
        ParticleSystem firstSmoke = null;
        for (int c = 0; c < chimneys; c++)
        {
            float cx = size.x * 0.5f - 2.5f - c * 3.6f, cz = size.z * 0.5f - 1.8f, ch = size.y + 8f + c * 2.5f;
            Prim(PrimitiveType.Cylinder, "Chimney", root, new Vector3(cx, ch * 0.5f, cz), new Vector3(1.6f, ch * 0.5f, 1.6f), brick);
            Prim(PrimitiveType.Cylinder, "Chimney band", root, new Vector3(cx, ch - 0.9f, cz), new Vector3(1.75f, 0.45f, 1.75f), red);
            Prim(PrimitiveType.Cylinder, "Chimney band", root, new Vector3(cx, ch - 3f, cz), new Vector3(1.75f, 0.45f, 1.75f), red);
            var smoke = MakeSmoke(root, new Vector3(cx, ch + 0.4f, cz), 0.6f);
            if (firstSmoke == null) firstSmoke = smoke;
        }
        var box = root.gameObject.AddComponent<BoxCollider>(); box.center = new Vector3(0f, size.y * 0.5f, 0f); box.size = size;
        if (functional)
        {
            var filter = Prim(PrimitiveType.Cylinder, "Installed air filter", root, new Vector3(-size.x * 0.5f - 1.6f, 2f, -size.z * 0.2f),
                new Vector3(2.2f, 2f, 2.2f), Mat("FactoryFilter", new Color(0.2f, 0.62f, 0.4f), 0.3f, 0.3f));
            var factory = root.gameObject.AddComponent<EcoFactory>();
            factory.filterVisual = filter; factory.smoke = firstSmoke;
            filter.SetActive(false);
            WorldLabel(root, "FABRİKA\n[E] Büyük filtre tak", new Vector3(0f, size.y * 0.55f + 1.5f, -size.z * 0.5f - 1.5f), 0.009f);
        }
        else
        {
            WorldLabel(root, "ESKİ DEPO\nTerk edilmiş", new Vector3(0f, size.y * 0.5f + 1.5f, -size.z * 0.5f - 1.5f), 0.008f);
            EcoMapMarker.Add(root.gameObject, "region_industry", name, "Terk edilmiş depo.", EcoMapMarker.Category.Industry);
        }
        KeepOut.Add(new Rect(xz.x - size.x * 0.5f - 4f, xz.y - size.z * 0.5f - 3f, size.x + 8f, size.z + 6f));
    }

    // ---------------------------------------------------------------- energy (wind + solar)

    private static void BuildEnergy()
    {
        var root = Groups["Energy"];
        // Wind farm: the highest crests of the windy hills (outside the grove), at least 15 m apart.
        var wind = Def(EcoRegionInfo.Kind.Wind);
        var grove = Def(EcoRegionInfo.Kind.Grove);
        var groveRect = new Rect(grove.center - grove.size * 0.5f, grove.size);
        var candidates = new List<(Vector2 p, float h)>();
        for (float x = wind.center.x - wind.size.x * 0.5f + 5f; x < wind.center.x + wind.size.x * 0.5f - 5f; x += 3f)
            for (float z = wind.center.y - wind.size.y * 0.5f + 5f; z < wind.center.y + wind.size.y * 0.5f - 4f; z += 3f)
            {
                if (groveRect.Contains(new Vector2(x, z)) || RoadEdgeDistance(x, z) < 6f || Steepness(x, z) > 18f) continue;
                candidates.Add((new Vector2(x, z), GroundY(x, z)));
            }
        var chosen = new List<Vector2>();
        foreach (var c in candidates.OrderByDescending(cand => cand.h))
        {
            if (chosen.Count >= 4) break;
            if (chosen.All(o => Vector2.Distance(o, c.p) >= 15f)) chosen.Add(c.p);
        }
        var farm = Group("Wind farm", root);
        foreach (var p in chosen) BuildTurbine(farm, p);
        if (chosen.Count > 0)
        {
            var centre = new Vector2(chosen.Average(p => p.x), chosen.Average(p => p.y));
            var anchor = new GameObject("Rüzgâr çiftliği"); anchor.transform.SetParent(farm, false);
            anchor.transform.position = new Vector3(centre.x, GroundY(centre.x, centre.y), centre.y);
            EcoMapMarker.Add(anchor, "poi_turbine", "Rüzgâr çiftliği", "Eski türbinler. Bölgenin rüzgârı türbin kurmak için güçlü.", EcoMapMarker.Category.Energy, true);
        }
        report.AppendLine("Rüzgâr çiftliği: " + chosen.Count + " dekoratif türbin (rüzgâra göre döner, enerji üretmez)");

        BuildSolarField(root, new Rect(49f * L, 38.5f * L, 13f, 10f), "Batı güneş tarlası");
        BuildSolarField(root, new Rect(88f * L, 38.5f * L, 13f, 10f), "Doğu güneş tarlası");

        // Power line from the wind farm along the west boulevard into town.
        {
            var road = Roads.First(r => r.name == "Batı Bulvarı");
            var poles = new List<Vector3>();
            for (float along = 2f; along < road.dist[road.dist.Count - 1]; along += 12f)
            {
                int k = road.dist.FindIndex(d => d >= along);
                if (k < 0) break;
                Vector2 n = new Vector2(-road.tan[k].y, road.tan[k].x);
                Vector2 p = road.pos[k] - n * (road.Width * 0.5f + 3.4f);
                if (Def(EcoRegionInfo.Kind.City).center.x - Def(EcoRegionInfo.Kind.City).size.x * 0.5f < p.x) continue; // not inside town
                var pos = new Vector3(p.x, GroundY(p.x, p.y), p.y);
                float yaw = Mathf.Atan2(road.tan[k].x, road.tan[k].y) * Mathf.Rad2Deg + 90f;
                GameObject pole = polePrefab != null ? SpawnModel(polePrefab, root, pos, yaw, 6.5f, 0f, 0f, true) : null;
                if (pole == null) pole = ProceduralPole(root, pos, yaw - 90f);
                poles.Add(pos + Vector3.up * 6.1f);
            }
            var lineMat = Mat("PowerLine", new Color(0.05f, 0.05f, 0.06f), 0.1f);
            var wires = Group("Power lines", root);
            for (int i = 0; i + 1 < poles.Count; i++)
            {
                if (Vector3.Distance(poles[i], poles[i + 1]) > 26f) continue;
                Wire(wires, "Wire", poles[i], poles[i + 1], lineMat);
            }
            ConnectPowerLine(root);
        }
    }

    private static GameObject ProceduralPole(Transform parent, Vector3 pos, float yaw)
    {
        var pole = Group("Power pole", parent); pole.position = pos; pole.rotation = Quaternion.Euler(0f, yaw, 0f);
        var wood = Mat("PoleWood", new Color(0.36f, 0.26f, 0.17f), 0.1f);
        Prim(PrimitiveType.Cylinder, "Pole", pole, new Vector3(0f, 3.3f, 0f), new Vector3(0.2f, 3.3f, 0.2f), wood, true);
        Prim(PrimitiveType.Cube, "Crossarm", pole, new Vector3(0f, 6.0f, 0f), new Vector3(0.14f, 0.14f, 2.0f), wood);
        return pole.gameObject;
    }

    private static void BuildTurbine(Transform parent, Vector2 p)
    {
        var root = Group("Wind turbine", parent);
        root.position = new Vector3(p.x, GroundY(p.x, p.y) - 0.2f, p.y);
        root.rotation = Quaternion.Euler(0f, F(-15f, 15f) - 90f, 0f); // rotor faces the prevailing western wind
        root.localScale = Vector3.one * 0.45f; // compact map: ~15 m towers
        var white = Mat("TurbineWhite", new Color(0.93f, 0.94f, 0.92f), 0.35f);
        Prim(PrimitiveType.Cylinder, "Tower", root, new Vector3(0f, 17f, 0f), new Vector3(1.5f, 17f, 1.5f), white);
        var capsule = root.gameObject.AddComponent<CapsuleCollider>(); capsule.center = new Vector3(0f, 17f, 0f); capsule.radius = 1.2f; capsule.height = 34f;
        Prim(PrimitiveType.Cube, "Nacelle", root, new Vector3(0f, 34.6f, -0.4f), new Vector3(2.2f, 2.4f, 5.6f), white);
        var rotor = new GameObject("Rotor").transform; rotor.SetParent(root, false); rotor.localPosition = new Vector3(0f, 34.6f, 2.9f);
        Prim(PrimitiveType.Sphere, "Hub", rotor, Vector3.zero, new Vector3(1.8f, 1.8f, 1.8f), white);
        var bladeMat = Mat("TurbineBlade", new Color(0.96f, 0.96f, 0.95f), 0.3f);
        for (int i = 0; i < 3; i++)
        {
            var arm = new GameObject("Blade " + i).transform; arm.SetParent(rotor, false); arm.localRotation = Quaternion.Euler(0f, 0f, i * 120f);
            Prim(PrimitiveType.Cube, "Blade", arm, new Vector3(0f, 7.6f, 0f), new Vector3(0.7f, 15f, 0.22f), bladeMat);
            Prim(PrimitiveType.Cube, "Tip", arm, new Vector3(0f, 14.2f, 0.02f), new Vector3(0.72f, 1.6f, 0.24f), Mat("TurbineTip", new Color(0.85f, 0.2f, 0.18f), 0.3f));
        }
        var spin = rotor.gameObject.AddComponent<EcoDecorRotor>(); spin.axis = Vector3.forward; spin.degreesPerSecond = 150f;
        KeepOut.Add(new Rect(p.x - 4f, p.y - 4f, 8f, 8f));
    }

    private static void BuildSolarField(Transform parent, Rect area, string title)
    {
        var field = Group(title, parent);
        int placed = 0;
        if (solarPrefab != null)
        {
            var probe = SpawnModel(solarPrefab, field, new Vector3(area.center.x, GroundY(area.center.x, area.center.y), area.center.y), 0f, 0f, 0f, 0f, false, false);
            if (probe != null && TryBounds(probe, out var pb) && pb.size.x < 20f && pb.size.z < 20f && pb.size.x > 0.5f && pb.size.z > 0.5f)
            {
                float sx = pb.size.x + 1.0f, sz = pb.size.z + 2f;
                Object.DestroyImmediate(probe);
                for (float z = area.yMin + sz * 0.5f; z < area.yMax - sz * 0.4f && placed < 16; z += sz)
                    for (float x = area.xMin + sx * 0.5f; x < area.xMax - sx * 0.4f && placed < 16; x += sx)
                    {
                        var g = SpawnModel(solarPrefab, field, new Vector3(x, GroundY(x, z), z), 0f, 0f, 0f, 0f, true, false);
                        if (g != null) placed++;
                    }
            }
            else if (probe != null) Object.DestroyImmediate(probe);
        }
        if (placed == 0)
        {
            var frame = Mat("SolarFrame", new Color(0.7f, 0.74f, 0.78f), 0.5f, 0.6f);
            var cell = Mat("SolarCell", new Color(0.05f, 0.13f, 0.32f), 0.8f, 0.35f);
            for (float z = area.yMin + 2f; z < area.yMax - 1f; z += 4.5f)
            {
                var row = Group("Solar row", field);
                float baseY = GroundY(area.center.x, z);
                row.position = new Vector3(area.xMin + 1f, baseY, z);
                int count = Mathf.FloorToInt((area.width - 2f) / 3.4f);
                for (int i = 0; i < count; i++)
                {
                    float x = 1.7f + i * 3.4f;
                    var panel = Prim(PrimitiveType.Cube, "Panel", row, new Vector3(x, 1.2f, 0f), new Vector3(3.1f, 0.08f, 2.0f), cell);
                    panel.transform.localRotation = Quaternion.Euler(-28f, 0f, 0f);
                    Prim(PrimitiveType.Cube, "Frame", row, new Vector3(x, 1.18f, 0f), new Vector3(3.2f, 0.05f, 2.1f), frame).transform.localRotation = Quaternion.Euler(-28f, 0f, 0f);
                    Prim(PrimitiveType.Cylinder, "Post", row, new Vector3(x, 0.6f, 0.15f), new Vector3(0.12f, 0.6f, 0.12f), frame);
                }
                var col = row.gameObject.AddComponent<BoxCollider>(); col.center = new Vector3(count * 1.7f, 0.9f, 0f); col.size = new Vector3(count * 3.4f, 1.8f, 2.2f);
                placed++;
            }
        }
        var anchor = new GameObject("Marker"); anchor.transform.SetParent(field, false);
        anchor.transform.position = new Vector3(area.center.x, GroundY(area.center.x, area.center.y), area.center.y);
        EcoMapMarker.Add(anchor, "poi_solar", title, "Eski panel dizisi. Kendi güneş panelini [B] ile çayıra kurabilirsin.", EcoMapMarker.Category.Energy);
        // Retain the authored panel IDs so an older save can still resolve its cable endpoints.
        field.gameObject.SetActive(false);
        report.AppendLine(title + ": eski kayıtlar için devre dışı (" + placed + " panel)");
    }

    // ---------------------------------------------------------------- glacier

    private static void BuildGlacier()
    {
        var root = Groups["Glacier"];
        // The glacier tongue: broad, low ice floes half-buried in snow, with crevassed seracs on top. Each piece is an
        // irregular faceted prism (unit size, centred pivot) so EcoGlacierMelt can lower it in place as carbon rises.
        var iceMat = VertexMat("EcoIce", true, 0.55f);
        var iceMeshes = Enumerable.Range(0, 5).Select(IceMesh).ToArray();
        var blocks = new List<Transform>();
        var tongue = new List<Vector2>();
        GameObject IcePiece(string name, Vector3 pos, Vector3 size)
        {
            var go = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
            go.transform.SetParent(root, false); go.transform.position = pos; go.transform.localScale = size;
            var mesh = iceMeshes[rng.Next(iceMeshes.Length)];
            go.GetComponent<MeshFilter>().sharedMesh = mesh; go.GetComponent<MeshRenderer>().sharedMaterial = iceMat;
            var col = go.GetComponent<MeshCollider>(); col.sharedMesh = mesh; col.convex = true;
            go.transform.rotation = Quaternion.Euler(F(-3f, 3f), F(0f, 360f), F(-3f, 3f));
            return go;
        }
        for (int i = 0; i < 140 && tongue.Count < 15; i++)
        {
            float x = F(10f, Size - 10f), z = F(GlacierFloeStart, Size - 6f);
            var p = new Vector2(x, z);
            if (RoadEdgeDistance(x, z) < 6f || Vector2.Distance(p, StationPad) < 13f || tongue.Any(o => Vector2.Distance(o, p) < 12f)) continue;
            tongue.Add(p);
            float ground = GroundY(x, z), w = F(7f, 12f), d = F(6f, 10f), hgt = F(1.4f, 2.8f);
            var slab = IcePiece("Ice floe", new Vector3(x, ground + hgt * 0.2f, z), new Vector3(w, hgt, d));
            blocks.Add(slab.transform);
            int seracs = 1 + rng.Next(3);
            for (int s = 0; s < seracs; s++)
            {
                float hh = F(2.2f, 5f);
                var serac = IcePiece("Serac", slab.transform.position + new Vector3(F(-w * 0.28f, w * 0.28f), hgt * 0.35f + hh * 0.35f, F(-d * 0.28f, d * 0.28f)),
                    new Vector3(F(1.6f, 3f), hh, F(1.6f, 3f)));
                serac.transform.rotation = Quaternion.Euler(F(-7f, 7f), F(0f, 360f), F(-7f, 7f));
                blocks.Add(serac.transform);
            }
        }
        var melt = root.gameObject.AddComponent<EcoGlacierMelt>(); melt.ice = blocks;
        var meltAnchor = new GameObject("Erime çizgisi"); meltAnchor.transform.SetParent(root, false);
        meltAnchor.transform.position = new Vector3(Size * 0.35f, GroundY(Size * 0.35f, 128f * L), 128f * L);
        EcoMapMarker.Add(meltAnchor, "poi_glacier", "Buzul dili", "Buz kütleleri dünya karbonuna göre erir veya toparlanır.", EcoMapMarker.Category.Research);

        // Research station at the end of the trail (the ground is levelled under it in RawHeight).
        float gy = GroundY(StationPad.x, StationPad.y);
        var cabin = Group("Glacier research station", root); cabin.position = new Vector3(StationPad.x, gy, StationPad.y); cabin.localScale = Vector3.one * 0.8f;
        cabin.rotation = Quaternion.Euler(0f, -30f, 0f);
        var wall = Mat("CabinWall", new Color(0.72f, 0.28f, 0.22f), 0.1f);
        Prim(PrimitiveType.Cube, "Foundation", cabin, new Vector3(0f, -0.8f, 0f), new Vector3(9f, 3f, 7f), Mat("CabinStone", new Color(0.4f, 0.4f, 0.42f), 0.1f));
        Prim(PrimitiveType.Cube, "Cabin", cabin, new Vector3(0f, 2.2f, 0f), new Vector3(8f, 3.4f, 6f), wall, true);
        Prim(PrimitiveType.Cube, "Roof", cabin, new Vector3(0f, 4.2f, 0f), new Vector3(8.8f, 0.5f, 6.8f), Mat("CabinSnowRoof", new Color(0.93f, 0.96f, 0.98f), 0.1f));
        Prim(PrimitiveType.Cube, "Window", cabin, new Vector3(-1.8f, 2.4f, -3.03f), new Vector3(1.8f, 1.2f, 0.1f), Mat("CabinGlow", new Color(1f, 0.9f, 0.6f), 0.5f, 0f, false, new Color(1f, 0.8f, 0.45f)));
        Prim(PrimitiveType.Cube, "Door", cabin, new Vector3(2f, 1.8f, -3.03f), new Vector3(1.3f, 2.4f, 0.1f), Mat("CabinDoor", new Color(0.25f, 0.18f, 0.12f), 0.1f));
        Prim(PrimitiveType.Cylinder, "Antenna", cabin, new Vector3(3f, 6.5f, 2f), new Vector3(0.12f, 2.2f, 0.12f), Mat("LampMetal", new Color(0.18f, 0.2f, 0.22f), 0.4f, 0.6f));
        WorldLabel(cabin, "BUZUL İZLEME İSTASYONU\nKarbon ayak izi arttıkça buzullar erir", new Vector3(0f, 6.4f, -2f), 0.01f);
        cabin.gameObject.AddComponent<EcoGlacierStation>(); // [E] switches it on; carbon below its threshold keeps the melt line back
        KeepOut.Add(new Rect(StationPad.x - 6f, StationPad.y - 5f, 12f, 10f));

        MakeSmoke(root, new Vector3(Size * 0.5f, 46f, 132f * L), 1f, true);
        report.AppendLine("Buzul: " + blocks.Count + " buz bloğu (karbonla küçülür), izleme istasyonu, kar yağışı");
    }

    // Irregular faceted ice prism in a unit box centred on the origin: snowy top, blue flanks, deep-blue base.
    private static Mesh IceMesh(int seed)
    {
        var r = new System.Random(9100 + seed * 31);
        float Rf(float a, float b) => a + (float)r.NextDouble() * (b - a);
        int sides = 6 + r.Next(3);
        var bottom = new Vector3[sides]; var top = new Vector3[sides];
        float phase = Rf(0f, 1f);
        for (int s = 0; s < sides; s++)
        {
            float a = (s + phase + Rf(-0.2f, 0.2f)) / sides * Mathf.PI * 2f, rad = Rf(0.38f, 0.5f);
            bottom[s] = new Vector3(Mathf.Cos(a) * rad, -0.5f, Mathf.Sin(a) * rad);
            float shrink = Rf(0.62f, 0.86f);
            top[s] = new Vector3(bottom[s].x * shrink + Rf(-0.05f, 0.05f), Rf(0.32f, 0.5f), bottom[s].z * shrink + Rf(-0.05f, 0.05f));
        }
        var mb = new MeshBuilder();
        Color snowTop = new Color(0.93f, 0.97f, 1f), iceSide = new Color(0.58f, 0.80f, 0.93f), iceDeep = new Color(0.36f, 0.60f, 0.82f);
        var crown = new Vector3(Rf(-0.06f, 0.06f), 0.5f, Rf(-0.06f, 0.06f));
        for (int s = 0; s < sides; s++)
        {
            int n = (s + 1) % sides;
            Vector3 outward = ((bottom[s] + bottom[n]) * 0.5f); outward.y = 0f;
            mb.Quad(bottom[s], bottom[n], top[s], top[n], iceDeep, iceDeep, iceSide, iceSide, outward);
            mb.Quad(top[s], top[n], crown, crown, snowTop, snowTop, snowTop, snowTop, Vector3.up);
        }
        var mesh = mb.ToMesh("IceFloe_" + seed);
        AssetDatabase.CreateAsset(mesh, MeshDir + "IceFloe_" + seed + ".asset");
        return mesh;
    }

    // ---------------------------------------------------------------- vegetation

    private static void BuildVegetation()
    {
        var root = Groups["Vegetation"];
        var leafy = BuildLeafyTrees();
        var pines = BuildSet(new[] { "tree_pine" }, new[] { "fall" }, NatureTreeFolder);
        var dead = BuildSet(new[] { "stump" }, new[] { "tile", "log" }, NatureTreeFolder);
        // Cliff and bridge tiles also carry "rock"/"stone" in their names; on their own they read as grass cubes and slabs.
        var rocks = BuildSet(new[] { "rock", "stone" }, new[] { "stepping", "path", "crystal", "tile", "cliff", "bridge" }, KenneyFolders());
        var plants = BuildSet(new[] { "bush", "flower", "plant", "mushroom" }, new[] { "tile", "pot" }, KenneyFolders());
        report.AppendLine("Bitki modelleri: yapraklı=" + leafy.models.Count + " çam=" + pines.models.Count + " kuru=" + dead.models.Count + " kaya=" + rocks.models.Count + " bitki=" + plants.models.Count);

        var trees = Group("Trees", root); var stones = Group("Rocks", root); var small = Group("Plants", root); var forest = Group("Border forest", root);
        var heritageCount = new Dictionary<int, int>();
        int treeCount = 0, rockCount = 0, plantCount = 0, borderCount = 0, treeRejectPlant = 0, treeRejectSlope = 0;
        var glacierDef = Defs.FirstOrDefault(d => d.kind == EcoRegionInfo.Kind.Glacier);
        float glacierStart = glacierDef != null ? glacierDef.center.y - glacierDef.size.y * 0.5f : 1000f;

        for (float x = 3f; x < Size - 3f && treeCount < 360; x += 3.5f)
            for (float z = 3f; z < Size - 3f && treeCount < 360; z += 3.5f)
            {
                float px = x + F(-1.8f, 1.8f), pz = z + F(-1.8f, 1.8f);
                if (!CanPlant(px, pz, 2.2f)) { treeRejectPlant++; continue; }
                float h = GroundY(px, pz);
                if (h < WaterY + 1f || Steepness(px, pz) > 26f) { treeRejectSlope++; continue; }
                int ri = RegionIndexAt(px, pz);
                float density = ri < 0 ? 0f : Defs[ri].kind switch
                {
                    EcoRegionInfo.Kind.Grove => 0.6f, EcoRegionInfo.Kind.Wind => 0.16f, EcoRegionInfo.Kind.Sun => 0.09f,
                    EcoRegionInfo.Kind.Industry => 0.03f, EcoRegionInfo.Kind.City => 0.12f,
                    EcoRegionInfo.Kind.Glacier => pz < glacierStart + 10f ? 0.24f : 0f,
                    EcoRegionInfo.Kind.Lake => Defs[ri].water < 30f ? 0.38f : 0.14f, _ => 0f,
                };
                float edge = tileMode ? 99f : Mathf.Min(Mathf.Min(px, pz), Mathf.Min(Size - px, Size - pz));
                density += (1f - Smooth(0f, 10f, edge)) * 0.3f;
                density *= 0.4f + 1.6f * Fbm(px * 0.07f, pz * 0.07f, 3);
                if (rng.NextDouble() > density) continue;
                bool isGrove = ri >= 0 && Defs[ri].kind == EcoRegionInfo.Kind.Grove;
                // The damaged grove: a third of the trees are dead or burnt, so the project has a visible "before".
                if (isGrove && dead.Any && rng.NextDouble() < 0.33)
                {
                    int idx = rng.Next(dead.models.Count);
                    var snag = SpawnModel(dead.models[idx], trees, new Vector3(px, h, pz), F(0f, 360f), F(2f, 4f), 3.5f, 3.5f, false);
                    if (snag != null) { snag.name = "Damaged tree"; treeCount++; }
                    continue;
                }
                bool pine = pz > glacierStart - 6f || edge < 8f || rng.NextDouble() < (isGrove ? 0.35 : 0.12);
                bool heritage = ri >= 0 && Defs[ri].kind != EcoRegionInfo.Kind.Industry && Defs[ri].kind != EcoRegionInfo.Kind.Glacier
                    && (!heritageCount.ContainsKey(ri) || heritageCount[ri] < 3) && edge > 10f;
                var tree = PlaceTree(trees, new Vector3(px, h, pz), pine ? pines : leafy, pine ? leafy : pines, pine, heritage);
                if (tree == null) continue;
                treeCount++;
                if (heritage) heritageCount[ri] = heritageCount.TryGetValue(ri, out int c) ? c + 1 : 1;
            }

        // Every healthy region needs at least three living trees so birds and butterflies can return.
        for (int regionIndex = 0; regionIndex < Defs.Count; regionIndex++)
        {
            var def = Defs[regionIndex];
            if (def.kind == EcoRegionInfo.Kind.Industry || def.kind == EcoRegionInfo.Kind.Glacier || def.kind == EcoRegionInfo.Kind.City) continue;
            int have = heritageCount.TryGetValue(regionIndex, out int existing) ? existing : 0;
            for (int attempt = 0; attempt < 400 && have < 3; attempt++)
            {
                float tx = def.center.x + F(-def.size.x * 0.45f, def.size.x * 0.45f), tz = def.center.y + F(-def.size.y * 0.45f, def.size.y * 0.45f);
                if (RegionIndexAt(tx, tz) != regionIndex || !CanPlant(tx, tz, 3f)) continue;
                float ty = GroundY(tx, tz);
                if (ty < WaterY + 1.5f || Steepness(tx, tz) > 20f) continue;
                if (PlaceTree(trees, new Vector3(tx, ty, tz), leafy, pines, false, true) == null) continue;
                have++; treeCount++;
            }
        }

        // A dense forest on the hills beyond the walls hides the map edge.
        if (!tileMode || TileIsBorder)
        for (float x = -Border + 2f; x < Size + Border - 2f; x += 3.2f)
            for (float z = -Border + 2f; z < Size + Border - 2f; z += 3.2f)
            {
                float px = x + F(-1.4f, 1.4f), pz = z + F(-1.4f, 1.4f);
                float outside = Outside(px, pz);
                if (outside < 1.5f || pz > Size + 6f) continue;
                if (rng.NextDouble() > 0.55f) continue;
                float h = GroundY(px, pz);
                var set = pines.Any && rng.NextDouble() < 0.7 ? pines : leafy;
                if (!set.Any) continue;
                int idx = rng.Next(set.models.Count);
                var t = SpawnModel(set.models[idx], forest, new Vector3(px, h - 0.1f, pz), F(0f, 360f), F(6f, 10f), 0f, 0f, false);
                if (t != null) { t.isStatic = true; borderCount++; }
            }

        for (float x = 4f; x < Size - 4f && rockCount < 110; x += 5f)
            for (float z = 4f; z < Size - 4f && rockCount < 110; z += 5f)
            {
                float px = x + F(-2f, 2f), pz = z + F(-2f, 2f);
                if (!CanPlant(px, pz, 1.6f)) continue;
                float h = GroundY(px, pz);
                if (h < WaterY - 1f) continue;
                int ri = RegionIndexAt(px, pz);
                float edge = tileMode ? 99f : Mathf.Min(Mathf.Min(px, pz), Mathf.Min(Size - px, Size - pz));
                float prob = ri < 0 ? 0f : Defs[ri].kind switch
                {
                    EcoRegionInfo.Kind.Glacier => 0.14f, EcoRegionInfo.Kind.Wind => 0.08f, EcoRegionInfo.Kind.Lake => 0.08f, EcoRegionInfo.Kind.Grove => 0.06f,
                    EcoRegionInfo.Kind.Industry => 0.03f, EcoRegionInfo.Kind.Sun => 0.02f, _ => 0.004f,
                };
                prob += (1f - Smooth(0f, 10f, edge)) * 0.15f;
                if (rng.NextDouble() > prob) continue;
                float size = ri >= 0 && Defs[ri].kind == EcoRegionInfo.Kind.Glacier ? F(0.9f, 2.4f) : F(0.4f, 1.4f);
                GameObject rock;
                if (rocks.Any)
                {
                    int idx = rng.Next(rocks.models.Count);
                    float target = Mathf.Clamp(size * rocks.heights[idx] / rocks.average, size * 0.6f, size * 1.7f);
                    rock = SpawnModel(rocks.models[idx], stones, new Vector3(px, h - 0.1f, pz), F(0f, 360f), target, 0f, 0f, true);
                }
                else
                {
                    rock = Prim(PrimitiveType.Sphere, "Rock", stones, new Vector3(px, h + size * 0.25f, pz), new Vector3(size * 1.3f, size * 0.8f, size), Mat("ProcRock", new Color(0.46f, 0.45f, 0.46f), 0.1f), true);
                    rock.transform.rotation = Quaternion.Euler(F(-10f, 10f), F(0f, 360f), F(-10f, 10f));
                }
                if (rock != null) rockCount++;
            }

        if (plants.Any)
            for (float x = 4f; x < Size - 4f && plantCount < 160; x += 3.5f)
                for (float z = 4f; z < Size - 4f && plantCount < 160; z += 3.5f)
                {
                    float px = x + F(-1.5f, 1.5f), pz = z + F(-1.5f, 1.5f);
                    int ri = RegionIndexAt(px, pz);
                    if (ri < 0 || !CanPlant(px, pz, 0.8f, true)) continue;
                    var kind = Defs[ri].kind;
                    float chance = kind == EcoRegionInfo.Kind.Sun ? 0.1f : kind == EcoRegionInfo.Kind.Wind ? 0.08f : kind == EcoRegionInfo.Kind.City ? 0.07f
                        : kind == EcoRegionInfo.Kind.Lake && Defs[ri].water < 30f ? 0.12f : kind == EcoRegionInfo.Kind.Grove ? 0.06f : 0f;
                    if (rng.NextDouble() > chance) continue;
                    float h = GroundY(px, pz);
                    if (h < WaterY + 0.6f || Steepness(px, pz) > 20f) continue;
                    int idx = rng.Next(plants.models.Count);
                    var plant = SpawnModel(plants.models[idx], small, new Vector3(px, h, pz), F(0f, 360f), F(0.4f, 0.9f) * plants.heights[idx] / plants.average, 0f, 0f, false);
                    if (plant != null) plantCount++;
                }
        report.AppendLine("Ağaç adayları: yer uygun değil " + treeRejectPlant + ", eğim/su " + treeRejectSlope);
        report.AppendLine("Bitki örtüsü: " + treeCount + " ağaç, " + borderCount + " sınır ormanı ağacı, " + rockCount + " kaya, " + plantCount + " küçük bitki. "
            + "EcoVegetation (kuş/kelebek için canlı ağaç) yalnız bölge başına en çok 3 ağaçta; diğerleri dekor.");
    }

    private static bool CanPlant(float x, float z, float roadMargin, bool allowCity = false)
    {
        if (tileMode ? !InTile(x, z, 2f) : x < 2f || z < 2f || x > Size - 2f || z > Size - 2f) return false;
        if (RoadEdgeDistance(x, z) < roadMargin) return false;
        if (Vector2.Distance(new Vector2(x, z), Base) < 20f) return false;
        var p = new Vector2(x, z);
        if (!allowCity && Vector2.Distance(p, Roundabout) < RoundaboutR + 6f) return false;
        foreach (var r in KeepOut) if (r.Contains(p)) return false;
        return true;
    }

    private static GameObject PlaceTree(Transform parent, Vector3 pos, ModelSet primary, ModelSet fallback, bool pine, bool heritage)
    {
        var set = primary.Any ? primary : fallback;
        float baseHeight = pine ? F(5f, 8f) : F(4f, 6.5f);
        var holder = new GameObject(pine ? "Pine" : "Tree"); holder.transform.SetParent(parent, false); holder.transform.position = pos;
        GameObject inst = null; float target = baseHeight;
        if (set.Any)
        {
            int idx = rng.Next(set.models.Count);
            target = Mathf.Clamp(baseHeight * set.heights[idx] / set.average, baseHeight * 0.6f, baseHeight * 1.6f);
            inst = SpawnModel(set.models[idx], holder.transform, pos, F(0f, 360f), target, 0f, 0f, false);
        }
        if (inst == null)
        {
            var trunk = Mat("ProcTrunk", new Color(0.36f, 0.25f, 0.15f), 0.05f);
            var leaf = Mat(pine ? "ProcPine" : "ProcLeaf", pine ? new Color(0.13f, 0.34f, 0.2f) : new Color(0.28f, 0.52f, 0.2f), 0.05f);
            Prim(PrimitiveType.Cylinder, "Trunk", holder.transform, new Vector3(0f, baseHeight * 0.2f, 0f), new Vector3(0.45f, baseHeight * 0.2f, 0.45f), trunk);
            if (pine)
                for (int i = 0; i < 3; i++)
                {
                    float k = 1f - i * 0.28f;
                    var tier = Prim(PrimitiveType.Sphere, "Tier", holder.transform, Vector3.zero, new Vector3(baseHeight * 0.42f * k, baseHeight * 0.34f, baseHeight * 0.42f * k), leaf);
                    tier.transform.position = pos + new Vector3(0f, baseHeight * (0.38f + i * 0.2f), 0f);
                }
            else
            {
                var crown = Prim(PrimitiveType.Sphere, "Crown", holder.transform, Vector3.zero, new Vector3(baseHeight * 0.7f, baseHeight * 0.6f, baseHeight * 0.7f), leaf);
                crown.transform.position = pos + new Vector3(0f, baseHeight * 0.68f, 0f);
            }
        }
        var capsule = holder.AddComponent<CapsuleCollider>();
        capsule.radius = 0.35f * Mathf.Clamp(target / 7f, 0.6f, 1.4f); capsule.height = Mathf.Min(target, 3.5f); capsule.center = new Vector3(0f, capsule.height * 0.5f, 0f);
        if (heritage)
        {
            var vegetation = holder.AddComponent<EcoVegetation>();
            vegetation.foliage = holder.GetComponentsInChildren<Renderer>();
            holder.name += " (canlı ağaç)";
        }
        KeepOut.Add(new Rect(pos.x - 1f, pos.z - 1f, 2f, 2f));
        return holder;
    }

    // ---------------------------------------------------------------- signs

    // Kenney/asset-pack prefabs ship with the built-in "Standard" shader, which renders magenta in URP.
    // Make URP Lit copies (colour + main texture carried over) and assign them to the scene instances only;
    // the original prefab materials are never touched.
    private static void FixBuiltinMaterials()
    {
        var urp = Shader.Find("Universal Render Pipeline/Lit");
        if (urp == null || worldRoot == null) return;
        var map = new Dictionary<Material, Material>();
        int fixedCount = 0;
        foreach (var renderer in worldRoot.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer is ParticleSystemRenderer || renderer is TrailRenderer || renderer is LineRenderer) continue;
            var shared = renderer.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < shared.Length; i++)
            {
                var source = shared[i];
                if (source == null || source.shader == null) continue;
                string shaderName = source.shader.name;
                if (shaderName != "Standard" && shaderName != "Hidden/InternalErrorShader" && shaderName != "Standard (Specular setup)") continue;
                if (!map.TryGetValue(source, out var replacement))
                {
                    string safe = string.Concat(source.name.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
                    string path = Folder + "Materials/URP_" + safe + ".mat";
                    replacement = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (replacement == null)
                    {
                        replacement = new Material(urp) { name = "URP_" + safe };
                        AssetDatabase.CreateAsset(replacement, path);
                    }
                    Color color = source.HasProperty("_Color") ? source.GetColor("_Color") : Color.white;
                    replacement.SetColor("_BaseColor", color);
                    if (source.HasProperty("_MainTex") && source.GetTexture("_MainTex") != null)
                        replacement.SetTexture("_BaseMap", source.GetTexture("_MainTex"));
                    replacement.SetFloat("_Smoothness", 0.15f); replacement.SetFloat("_Metallic", 0f);
                    EditorUtility.SetDirty(replacement);
                    map[source] = replacement;
                }
                shared[i] = replacement; changed = true;
            }
            if (changed) { renderer.sharedMaterials = shared; fixedCount++; }
        }
        report.AppendLine("Malzeme düzeltme: " + fixedCount + " renderer URP Lit'e çevrildi (" + map.Count + " malzeme).");
        RestyleNatureMaterials();
        ApplyFolderTextures();
    }

    // Meshy/Tripo exports (market, clinic…) import white: their baked texture sits next to the FBX as *_texture.png.
    private static void ApplyFolderTextures()
    {
        var urp = Shader.Find("Universal Render Pipeline/Lit");
        var byFolder = new Dictionary<string, Material>();
        int count = 0;
        foreach (var renderer in worldRoot.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer is ParticleSystemRenderer || renderer is LineRenderer) continue;
            var source = PrefabUtility.GetCorrespondingObjectFromOriginalSource(renderer.gameObject);
            string path = source != null ? AssetDatabase.GetAssetPath(source) : "";
            if (!path.Contains("Zipler ve Modeller") && !path.Contains("/Modeller/")) continue;
            var shared = renderer.sharedMaterials;
            if (shared.Any(m => m != null && m.HasProperty("_BaseMap") && m.GetTexture("_BaseMap") != null)) continue;
            string folder = Path.GetDirectoryName(path).Replace('\\', '/');
            if (!byFolder.TryGetValue(folder, out var material))
            {
                material = null;
                string texPath = Directory.GetFiles(folder, "*_texture.png").Select(f => f.Replace('\\', '/')).FirstOrDefault();
                if (texPath != null)
                {
                    string matPath = Folder + "Materials/Tex_" + string.Concat(Path.GetFileName(folder).Where(char.IsLetterOrDigit)) + ".mat";
                    material = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                    if (material == null) { material = new Material(urp); AssetDatabase.CreateAsset(material, matPath); }
                    material.SetTexture("_BaseMap", AssetDatabase.LoadAssetAtPath<Texture2D>(texPath));
                    material.SetColor("_BaseColor", Color.white); material.SetFloat("_Smoothness", 0.2f); material.SetFloat("_Metallic", 0f);
                    EditorUtility.SetDirty(material);
                }
                byFolder[folder] = material;
            }
            if (material == null) continue;
            for (int i = 0; i < shared.Length; i++) shared[i] = material;
            renderer.sharedMaterials = shared; count++;
        }
        report.AppendLine("Model dokuları: " + count + " renderer klasöründeki *_texture.png ile boyandı");
    }

    // The Kenney nature kits import with washed-out teal leaves and salmon bark. Scene instances get a curated
    // palette that matches the ground colours (prefab assets stay untouched).
    private static readonly (string key, Color color, float smooth)[] NaturePalette =
    {
        ("leafsdark", new Color(0.20f, 0.42f, 0.22f), 0.1f), ("leafsgreen", new Color(0.35f, 0.58f, 0.24f), 0.1f),
        ("leafsfall", new Color(0.86f, 0.52f, 0.20f), 0.1f), ("leafslight", new Color(0.50f, 0.70f, 0.30f), 0.1f),
        ("leafs", new Color(0.40f, 0.62f, 0.27f), 0.1f), ("woodbarkdark", new Color(0.30f, 0.21f, 0.14f), 0.05f),
        ("woodbark", new Color(0.45f, 0.31f, 0.19f), 0.05f), ("woodinner", new Color(0.78f, 0.62f, 0.42f), 0.05f),
        ("wooddark", new Color(0.30f, 0.22f, 0.15f), 0.05f), ("wood", new Color(0.50f, 0.36f, 0.22f), 0.05f),
        ("stonedark", new Color(0.38f, 0.39f, 0.41f), 0.1f), ("stone", new Color(0.58f, 0.58f, 0.60f), 0.1f),
        ("grass", new Color(0.42f, 0.64f, 0.28f), 0.05f), ("dirtdark", new Color(0.36f, 0.27f, 0.19f), 0.05f),
        ("dirt", new Color(0.50f, 0.38f, 0.26f), 0.05f), ("water", new Color(0.40f, 0.70f, 0.85f), 0.8f),
        ("colorred", new Color(0.86f, 0.33f, 0.33f), 0.15f), ("coloryellow", new Color(0.96f, 0.80f, 0.35f), 0.15f),
        ("colorpurple", new Color(0.62f, 0.47f, 0.86f), 0.15f), ("colorwhite", new Color(0.95f, 0.95f, 0.94f), 0.15f),
        ("colorblue", new Color(0.35f, 0.55f, 0.86f), 0.15f), ("colororange", new Color(0.92f, 0.55f, 0.25f), 0.15f),
    };

    private static void RestyleNatureMaterials()
    {
        int count = ApplyNaturePalette(worldRoot.GetComponentsInChildren<Renderer>(true));
        report.AppendLine("Doğa paleti: " + count + " renderer (yaprak, kabuk, taş, çimen) oyunun renklerine uyarlandı");
    }

    internal static int ApplyNaturePalette(IEnumerable<Renderer> renderers)
    {
        var urp = Shader.Find("Universal Render Pipeline/Lit");
        var cache = new Dictionary<string, Material>();
        int count = 0;
        foreach (var renderer in renderers)
        {
            if (renderer is ParticleSystemRenderer || renderer is LineRenderer || renderer is TrailRenderer) continue;
            var shared = renderer.sharedMaterials; bool changed = false;
            for (int i = 0; i < shared.Length; i++)
            {
                if (shared[i] == null) continue;
                string n = shared[i].name.ToLowerInvariant().Replace("urp_", "").Replace(" (instance)", "").Trim();
                if (n.StartsWith("nature_")) continue;
                foreach (var entry in NaturePalette)
                {
                    if (!n.StartsWith(entry.key)) continue;
                    if (!cache.TryGetValue(entry.key, out var m))
                    {
                        string path = Folder + "Materials/Nature_" + entry.key + ".mat";
                        m = AssetDatabase.LoadAssetAtPath<Material>(path);
                        if (m == null) { m = new Material(urp); AssetDatabase.CreateAsset(m, path); }
                        m.SetColor("_BaseColor", entry.color); m.SetFloat("_Smoothness", entry.smooth); m.SetFloat("_Metallic", 0f);
                        m.enableInstancing = true; EditorUtility.SetDirty(m);
                        cache[entry.key] = m;
                    }
                    shared[i] = m; changed = true; break;
                }
            }
            if (changed) { renderer.sharedMaterials = shared; count++; }
        }
        return count;
    }

    private static void BuildSigns()
    {
        var root = Groups["Props"];
        AddSignpost(root, P(82.2f, 30f), "BAŞLANGIÇ KAVŞAĞI",
            new[]
            {
                "KUZEY  Şehir  " + Mathf.RoundToInt(Roundabout.y - Base.y) + " m",
                "BATI  Temiz göl  " + Mathf.RoundToInt(Vector2.Distance(Base, LakeA)) + " m",
                "DOĞU  Kirli göl  " + Mathf.RoundToInt(Vector2.Distance(Base, LakeB)) + " m",
                "KUZEY  Buzul  " + Mathf.RoundToInt(StationPad.y - Base.y) + " m",
            });
        AddSignpost(root, P(82.6f, 64f), "ŞEHİR GİRİŞİ", new[] { "BATI  Rüzgâr Tepeleri", "DOĞU  Fabrikalar", "KUZEY  Buzul Dağı" });
        AddSignpost(root, P(40f, 89.6f), "ORMAN", new[] { "Hassas habitat", "Ağaç dik, yangını söndür" });
        AddSignpost(root, P(83.4f, 111.6f), "BUZUL PATİKASI", new[] { "İzleme istasyonu " + Mathf.RoundToInt(Vector2.Distance(P(83.4f, 111.6f), StationPad)) + " m" });
    }

    private static void AddSignpost(Transform parent, Vector2 xz, string title, string[] lines)
    {
        var sign = Group("Signpost", parent); sign.position = new Vector3(xz.x, GroundY(xz.x, xz.y), xz.y);
        var wood = Mat("SignWood", new Color(0.4f, 0.28f, 0.16f), 0.1f);
        Prim(PrimitiveType.Cylinder, "Post", sign, new Vector3(0f, 1.8f, 0f), new Vector3(0.22f, 1.8f, 0.22f), wood, true);
        var board = Prim(PrimitiveType.Cube, "Board", sign, new Vector3(0f, 3.2f, 0f), new Vector3(3.6f, 1.5f + lines.Length * 0.15f, 0.12f), Mat("SignBoard", new Color(0.12f, 0.2f, 0.18f), 0.1f));
        var caption = WorldLabel(sign, title + "\n" + string.Join("\n", lines), new Vector3(0f, 3.25f, -0.2f), 0.0042f, 34);
        caption.GetComponentInParent<WorldSpaceLabel>().BindSignboard(board.transform);
    }

    // ---------------------------------------------------------------- base & HUD

    private static void PlaceBase()
    {
        GameObject alan = null, enemies = null;
        foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects())
        {
            if (root.name == "alan") alan = root;
            else if (root.name == "Enemys") enemies = root;
        }
        if (alan == null) { report.AppendLine("UYARI: 'alan' grubu bulunamadı; oyuncu taşınamadı."); return; }
        Vector3 before = alan.transform.position;
        alan.transform.position = new Vector3(Base.x, GroundY(Base.x, Base.y) + 0.1f, Base.y);
        // The tutorial pockets inside the mechanic station keep priority over the big regions around them, but they are
        // small and named for what they are: the grove project must find the real grove, not a starter patch.
        foreach (var region in alan.GetComponentsInChildren<EcoRegion>(true))
        {
            region.priority = 5;
            region.size = new Vector2(Mathf.Min(region.size.x, 14f), Mathf.Min(region.size.y, 14f));
            if (region.regionName.Contains("koruluk") || region.regionName.Contains("Koruluk") || region.regionName.Contains("bahçe"))
            { region.regionName = "Üs"; region.key = "Üs bahçesi"; }
            else if (region.regionName.Contains("sanayi") || region.regionName.Contains("Sanayi") || region.regionName.Contains("atölye"))
            { region.regionName = "Eski Atölye"; region.key = "Eski atölye sahası"; }
            // The flat 10 m "condition sample" mats read as stickers on the new ground; the HUD shows the state instead.
            if (region.groundVisual != null) { region.groundVisual.enabled = false; RecordOverride(region.groundVisual); region.groundVisual = null; }
            RecordOverride(region);
        }
        // The station's flat turf plate is a dark square on the new ground; the mesh ground already covers it.
        foreach (var renderer in alan.GetComponentsInChildren<MeshRenderer>(true))
            if (renderer.name == "Ground cover") { renderer.enabled = false; RecordOverride(renderer); }
        foreach (var source in alan.GetComponentsInChildren<WeaponWaterSource>(true)) RoundPond(source);
        report.AppendLine("Başlangıç: 'alan' grubu (oyuncu, istasyon, deneme fabrikası/yangın/kirli su) " + Base + " konumuna taşındı; deneme bölgeleri 14×14 m'ye küçültüldü");
        // Enemy placement markers were authored around the old start point; keep their offsets from the base.
        if (enemies != null)
        {
            enemies.transform.position += alan.transform.position - before;
            report.AppendLine("Düşman başlangıç noktaları 'alan' ile aynı miktarda kaydırıldı: " + (alan.transform.position - before));
        }
        foreach (var market in alan.GetComponentsInChildren<EcoMarket>(true))
            EcoMapMarker.Add(market.gameObject, "poi_market", "Atölye tezgâhı", "Alışveriş, ürün satışı ve araç geliştirmeleri [E].", EcoMapMarker.Category.Service, true);

        // Click-to-move and enemy pathing need a NavMesh volume that covers the whole map.
        var nav = Object.FindFirstObjectByType<EcoNavigation>();
        if (nav == null) nav = new GameObject("Eco navigation").AddComponent<EcoNavigation>();
        nav.transform.SetPositionAndRotation(new Vector3(Size * 0.5f, Ground0, Size * 0.5f), Quaternion.identity);
        nav.worldSize = new Vector3(Size, 40f, Size);
        EditorUtility.SetDirty(nav);
        report.AppendLine("Gezinme (NavMesh) hacmi: " + nav.worldSize + " @ " + nav.transform.position);
    }

    // Changes to objects inside a prefab instance ("alan") only survive the scene save when recorded as overrides.
    private static void RecordOverride(Object target)
    {
        EditorUtility.SetDirty(target);
        if (PrefabUtility.IsPartOfPrefabInstance(target)) PrefabUtility.RecordPrefabInstancePropertyModifications(target);
    }

    // The square starter ponds (clean pond at the base, polluted water at the old workshop) become round ponds with a
    // stone rim; the flat 4×4 m water plate read as a placeholder tile. Runs once per pond.
    private static void RoundPond(WeaponWaterSource source)
    {
        bool dirty = source.name.Contains("polluted");
        if (!dirty && !source.name.Contains("pond") || source.transform.Find("Pond visual") != null) return;
        var flat = source.GetComponent<MeshRenderer>();
        if (flat != null) { flat.enabled = false; RecordOverride(flat); }
        var pond = Group("Pond visual", source.transform);
        pond.localPosition = Vector3.zero; pond.localRotation = Quaternion.identity;
        pond.localScale = new Vector3(1f / Mathf.Max(0.01f, source.transform.lossyScale.x), 1f, 1f / Mathf.Max(0.01f, source.transform.lossyScale.z));
        var water = new GameObject("Water", typeof(MeshFilter), typeof(MeshRenderer)); water.transform.SetParent(pond, false);
        water.transform.localPosition = new Vector3(0f, 0.05f, 0f);
        // Re-creating the disc asset would orphan the mesh the other pond already uses.
        water.GetComponent<MeshFilter>().sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(MeshDir + "StarterPond_Disc.asset") ?? DiscMesh("StarterPond_Disc", 2.3f, 4, 20);
        water.GetComponent<MeshRenderer>().sharedMaterial = dirty
            ? WaterMaterial("EcoLakeDirty", new Color(0.42f, 0.46f, 0.24f, 0.78f))
            : WaterMaterial("EcoLakeClean", new Color(0.30f, 0.74f, 0.82f, 0.62f));
        for (int i = 0; i < 12; i++)
        {
            float a = i * Mathf.PI * 2f / 12f;
            var stone = Prim(PrimitiveType.Sphere, "Rim stone", pond, new Vector3(Mathf.Cos(a) * 2.45f, 0.05f, Mathf.Sin(a) * 2.45f),
                new Vector3(F(0.45f, 0.7f), F(0.2f, 0.32f), F(0.45f, 0.7f)), Mat(dirty ? "MudStone" : "StreamPebble", dirty ? new Color(0.40f, 0.37f, 0.30f) : new Color(0.55f, 0.55f, 0.52f), 0.2f));
            stone.transform.rotation = Quaternion.Euler(0f, F(0f, 360f), 0f);
        }
        if (!dirty) EcoMapMarker.Add(pond.gameObject, "poi_fishing", "Üs göleti", "Temiz su doldurma ve deneme balıkçılığı.", EcoMapMarker.Category.Water);
    }

    // Benches look at the street they stand beside instead of a random direction.
    private static Quaternion FaceNearestRoad(Vector2 c)
    {
        Vector2 best = Vector2.up; float closest = float.MaxValue;
        for (int i = 0; i < 16; i++)
        {
            float a = i * Mathf.PI / 8f; var d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
            float edge = RoadEdgeDistance(c.x + d.x * 3f, c.y + d.y * 3f, false, false);
            if (edge < closest) { closest = edge; best = d; }
        }
        return Quaternion.LookRotation(new Vector3(-best.x, 0f, -best.y)); // the seat faces local -z, the backrest +z
    }

    // A town house that landed inside a depot or factory hall (Depo C swallowed one) is removed.
    private static int RemoveHousesInIndustry()
    {
        if (!Groups.TryGetValue("City", out var city) || !Groups.TryGetValue("Industry", out var industry)) return 0;
        var halls = new List<Bounds>();
        // Only the halls themselves: the dump site and container yard are loose groups whose bounds cover open ground.
        foreach (Transform t in industry)
            if ((t.name.StartsWith("Fabrika") || t.name.StartsWith("Depo")) && TryBounds(t.gameObject, out var b)) halls.Add(b);
        int removed = 0;
        foreach (var house in city.Cast<Transform>().Where(t => t.name.StartsWith("Building") || t.name.StartsWith("House")).ToList())
        {
            if (!TryBounds(house.gameObject, out var b)) continue;
            bool inside = halls.Any(h => b.min.x + 0.6f < h.max.x && b.max.x - 0.6f > h.min.x && b.min.z + 0.6f < h.max.z && b.max.z - 0.6f > h.min.z);
            if (!inside) continue;
            Object.DestroyImmediate(house.gameObject); removed++;
        }
        return removed;
    }

    // Kenney cliff and bridge tiles were picked up as "rocks" and lay about as grass cubes and bridge slabs; each one
    // becomes a real rock from the same group, seated on the ground.
    private static int ReplaceTileRocks(List<Collider> ground)
    {
        if (!Groups.TryGetValue("Vegetation", out var vegetation)) return 0;
        var rocks = vegetation.Find("Rocks");
        if (rocks == null) return 0;
        bool Tile(Transform t) => t.GetComponentsInChildren<MeshFilter>(true).Any(f => f.sharedMesh != null && (f.sharedMesh.name.Contains("cliff") || f.sharedMesh.name.Contains("bridge")));
        var all = rocks.Cast<Transform>().ToList();
        var good = all.Where(t => !Tile(t)).ToList();
        var bad = all.Where(Tile).ToList();
        if (good.Count == 0) return 0;
        foreach (var tile in bad)
        {
            var pick = good[rng.Next(good.Count)];
            float lift = RaycastGround(ground, pick.position, out float under) ? pick.position.y - under : 0f;
            var copy = Object.Instantiate(pick.gameObject, rocks).transform; copy.name = pick.name;
            float y = RaycastGround(ground, tile.position, out float at) ? at : tile.position.y;
            copy.position = new Vector3(tile.position.x, y + lift, tile.position.z);
            copy.rotation = Quaternion.Euler(0f, F(0f, 360f), 0f);
            Object.DestroyImmediate(tile.gameObject);
        }
        return bad.Count;
    }

    private static void Wire(Transform parent, string name, Vector3 a, Vector3 b, Material material)
    {
        var go = new GameObject(name); go.transform.SetParent(parent, false);
        var line = go.AddComponent<LineRenderer>(); line.useWorldSpace = true; line.widthMultiplier = 0.04f;
        line.sharedMaterial = material; line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.positionCount = 7;
        for (int k = 0; k < 7; k++)
        {
            float t = k / 6f;
            var p = Vector3.Lerp(a, b, t);
            p.y -= Mathf.Sin(t * Mathf.PI) * Mathf.Min(0.6f, Vector3.Distance(a, b) * 0.05f);
            line.SetPosition(k, p);
        }
    }

    // The power line along the west boulevard stopped in open grass at both ends. Its west end now runs (over extra
    // poles when the gap is long) to the nearest wind turbine, and its east end into the nearest house of the town.
    private static void ConnectPowerLine(Transform energy)
    {
        var wires = energy.Find("Power lines"); var farm = energy.Find("Wind farm");
        if (wires == null || farm == null || wires.Find("Turbine link") != null) return;
        var poles = energy.Cast<Transform>().Where(t => t.name.Contains("pole")).OrderBy(t => t.position.x).ToList();
        var turbines = farm.Cast<Transform>().Where(t => t.name == "Wind turbine").ToList();
        if (poles.Count == 0 || turbines.Count == 0) return;
        var existing = wires.GetComponentInChildren<LineRenderer>();
        var material = existing != null ? existing.sharedMaterial : Mat("PowerLine", new Color(0.05f, 0.05f, 0.06f), 0.1f);
        const float top = 6.1f;

        var west = poles[0];
        var turbine = turbines.OrderBy(t => Vector3.Distance(t.position, west.position)).First();
        Vector2 from = new Vector2(west.position.x, west.position.z), to = new Vector2(turbine.position.x, turbine.position.z);
        int spans = Mathf.Max(1, Mathf.CeilToInt(Vector2.Distance(from, to) / 12f));
        Vector3 last = west.position + Vector3.up * top;
        for (int s = 1; s < spans; s++)
        {
            Vector2 p = Vector2.Lerp(from, to, s / (float)spans);
            // Step sideways off a road or path.
            Vector2 side = Perp((to - from).normalized);
            for (int tries = 0; tries < 8 && RoadEdgeDistance(p.x, p.y) < 1.5f; tries++) p += side * 1f;
            var pole = Object.Instantiate(west.gameObject, energy).transform; pole.name = west.name;
            pole.position = new Vector3(p.x, GroundY(p.x, p.y), p.y);
            pole.rotation = Quaternion.Euler(0f, Mathf.Atan2(to.x - from.x, to.y - from.y) * Mathf.Rad2Deg + 90f, 0f);
            ClearPlantsAround(p, 1.6f);
            KeepOut.Add(new Rect(p.x - 1f, p.y - 1f, 2f, 2f));
            var next = pole.position + Vector3.up * top;
            Wire(wires, "Turbine link", last, next, material);
            last = next;
        }
        Vector3 toward = new Vector3(last.x - turbine.position.x, 0f, last.z - turbine.position.z).normalized;
        Wire(wires, "Turbine link", last, turbine.position + Vector3.up * 4f + toward * 0.4f, material);

        if (!Groups.TryGetValue("City", out var city)) return;
        var east = poles[poles.Count - 1];
        Vector3 eastTop = east.position + Vector3.up * top;
        Bounds house = default; float nearest = 25f;
        foreach (Transform t in city)
        {
            if (!(t.name.StartsWith("Building") || t.name.StartsWith("House") || t.name == "Ev") || !TryBounds(t.gameObject, out var b)) continue;
            float d = Vector3.Distance(b.ClosestPoint(eastTop), eastTop);
            if (d < nearest) { nearest = d; house = b; }
        }
        if (nearest >= 25f) return;
        Vector3 wall = house.ClosestPoint(eastTop);
        wall.y = Mathf.Min(house.max.y - 0.6f, house.min.y + 4.5f);
        Wire(wires, "Town link", eastTop, wall, material);
    }

    private static void ClearPlantsAround(Vector2 p, float radius)
    {
        if (!Groups.TryGetValue("Vegetation", out var vegetation)) return;
        foreach (var plant in vegetation.GetComponentsInChildren<Transform>(true).Where(t => t.parent != null && t.parent.parent == vegetation).ToList())
            if (plant != null && Vector2.Distance(new Vector2(plant.position.x, plant.position.z), p) < radius) Object.DestroyImmediate(plant.gameObject);
    }

    // Detail fixes that the in-place update applies to an existing scene; a fresh build makes the same things right
    // where they are created.
    private static void TidyScene(Scene scene, List<Collider> ground)
    {
        int rocks = ReplaceTileRocks(ground);
        int houses = RemoveHousesInIndustry();
        int benches = 0;
        if (Groups.TryGetValue("City", out var city))
            foreach (Transform bench in city)
                if (bench.name == "Bench") { bench.rotation = FaceNearestRoad(new Vector2(bench.position.x, bench.position.z)); benches++; }
        int ponds = 0;
        foreach (var go in scene.GetRootGameObjects())
            foreach (var source in go.GetComponentsInChildren<WeaponWaterSource>(true))
            {
                bool had = source.transform.Find("Pond visual") != null;
                RoundPond(source);
                if (!had && source.transform.Find("Pond visual") != null) ponds++;
            }
        if (Groups.TryGetValue("Energy", out var energy)) ConnectPowerLine(energy);
        report.AppendLine("Toparlama: " + rocks + " uçurum/köprü parçası kayayla değişti, " + houses + " fabrikaya gömülü ev kaldırıldı, "
            + benches + " bank yola döndürüldü, " + ponds + " kare gölet yuvarlandı, elektrik hattı türbine ve şehre bağlandı");
    }

    private static void BuildHud()
    {
        var spritePath = ResFolder + "UIPanel.png";
        File.WriteAllBytes(spritePath, MakeRoundedPng(40, 11));
        AssetDatabase.ImportAsset(spritePath);
        var importer = (TextureImporter)AssetImporter.GetAtPath(spritePath);
        importer.textureType = TextureImporterType.Sprite; importer.spriteImportMode = SpriteImportMode.Single;
        importer.spriteBorder = new Vector4(11, 11, 11, 11); importer.spritePixelsPerUnit = 100f;
        importer.alphaIsTransparency = true; importer.mipmapEnabled = false; importer.filterMode = FilterMode.Bilinear;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        importer.SaveAndReimport();
        var panel = AssetDatabase.LoadAssetAtPath<Sprite>(spritePath);

        var mapPath = ResFolder + "Minimap.png";
        File.WriteAllBytes(mapPath, RenderMinimap().EncodeToPNG());
        AssetDatabase.ImportAsset(mapPath);
        var mapImporter = (TextureImporter)AssetImporter.GetAtPath(mapPath);
        mapImporter.textureType = TextureImporterType.Default; mapImporter.mipmapEnabled = true; mapImporter.wrapMode = TextureWrapMode.Clamp;
        mapImporter.filterMode = FilterMode.Trilinear; mapImporter.textureCompression = TextureImporterCompression.Uncompressed;
        mapImporter.maxTextureSize = 2048; mapImporter.sRGBTexture = true;
        mapImporter.SaveAndReimport();
        var minimap = AssetDatabase.LoadAssetAtPath<Texture2D>(mapPath);

        var go = new GameObject("EcoWorld HUD");
        var hud = go.AddComponent<EcoWorldHUD>();
        hud.minimapTexture = minimap; hud.panelSprite = panel; hud.worldOrigin = Vector2.zero; hud.worldSize = new Vector2(Size, Size);

        // Give the existing HUD the same rounded panels (these are its optional artwork slots).
        var existing = Object.FindFirstObjectByType<EcoQuestHUD>();
        if (existing != null)
        {
            existing.panelSprite = panel; existing.slotSprite = panel;
            EditorUtility.SetDirty(existing);
            if (PrefabUtility.IsPartOfPrefabInstance(existing)) PrefabUtility.RecordPrefabInstancePropertyModifications(existing);
        }
        report.AppendLine("Arayüz: EcoWorldHUD eklendi (harita: üstten gerçek render " + minimap.width + " px)");
    }

    private static byte[] MakeRoundedPng(int s, int r)
    {
        var tex = new Texture2D(s, s, TextureFormat.RGBA32, false);
        for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                float cx = Mathf.Clamp(x + 0.5f, r, s - r), cy = Mathf.Clamp(y + 0.5f, r, s - r);
                float d = Mathf.Sqrt((x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy));
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(r - d + 0.5f)));
            }
        tex.Apply();
        var bytes = tex.EncodeToPNG(); Object.DestroyImmediate(tex);
        return bytes;
    }

    // Top-down orthographic render of the finished map (labels and particles hidden), lightly graded so it reads as a
    // printed map rather than a screenshot: warmer paper tone, crisper contrast.
    private static Texture2D RenderMinimap()
    {
        const int n = 1536;
        var hidden = new List<Behaviour>();
        foreach (var canvas in Object.FindObjectsByType<Canvas>(FindObjectsSortMode.None)) if (canvas.enabled) { canvas.enabled = false; hidden.Add(canvas); }
        var hiddenRenderers = new List<Renderer>();
        foreach (var ps in Object.FindObjectsByType<ParticleSystemRenderer>(FindObjectsSortMode.None)) if (ps.enabled) { ps.enabled = false; hiddenRenderers.Add(ps); }
        bool fog = RenderSettings.fog; RenderSettings.fog = false;
        Light sun = Object.FindObjectsByType<Light>(FindObjectsSortMode.None).FirstOrDefault(l => l.type == LightType.Directional);
        Quaternion sunRotation = sun != null ? sun.transform.rotation : Quaternion.identity;
        float sunIntensity = sun != null ? sun.intensity : 1f;
        if (sun != null) { sun.transform.rotation = Quaternion.Euler(58f, -35f, 0f); sun.intensity = Mathf.Max(1f, sunIntensity); }

        var camGo = new GameObject("Minimap camera");
        var cam = camGo.AddComponent<Camera>();
        cam.orthographic = true; cam.orthographicSize = Size * 0.5f;
        cam.transform.SetPositionAndRotation(new Vector3(Size * 0.5f, 220f, Size * 0.5f), Quaternion.Euler(90f, 0f, 0f));
        cam.nearClipPlane = 1f; cam.farClipPlane = 400f; cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.2f, 0.3f, 0.22f); cam.aspect = 1f;
        var rt = new RenderTexture(n, n, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 4 };
        cam.targetTexture = rt;
        Texture2D tex;
        // Right after a script reload shaders compile asynchronously and draw nothing; the ground and asphalt (custom
        // shaders) were missing from the map image. Compile them synchronously for this one render.
        bool async = ShaderUtil.allowAsyncCompilation; ShaderUtil.allowAsyncCompilation = false;
        try
        {
            cam.Render();
            var previous = RenderTexture.active; RenderTexture.active = rt;
            tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, n, n), 0, 0); tex.Apply();
            RenderTexture.active = previous;
        }
        finally
        {
            cam.targetTexture = null; Object.DestroyImmediate(camGo); rt.Release(); Object.DestroyImmediate(rt);
            foreach (var b in hidden) if (b != null) b.enabled = true;
            foreach (var r in hiddenRenderers) if (r != null) r.enabled = true;
            RenderSettings.fog = fog;
            ShaderUtil.allowAsyncCompilation = async;
            if (sun != null) { sun.transform.rotation = sunRotation; sun.intensity = sunIntensity; }
        }
        var pixels = tex.GetPixels();
        float brightness = 0f;
        for (int i = 0; i < pixels.Length; i += 97) brightness += pixels[i].grayscale;
        brightness /= pixels.Length / 97f;
        if (brightness < 0.03f) { report.AppendLine("UYARI: harita render'ı boş geldi; boyalı harita kullanıldı"); return PaintedMinimap(); }
        var paper = new Color(0.98f, 0.95f, 0.86f);
        for (int i = 0; i < pixels.Length; i++)
        {
            var c = pixels[i];
            float l = c.grayscale;
            c = Color.Lerp(new Color(l, l, l), c, 1.12f);                // a touch more saturation
            c = new Color(Mathf.Pow(c.r, 0.92f), Mathf.Pow(c.g, 0.92f), Mathf.Pow(c.b, 0.92f)); // lift shadows
            c = Color.Lerp(c, c * paper, 0.35f); c.a = 1f;
            pixels[i] = c;
        }
        tex.SetPixels(pixels); tex.Apply();
        return tex;
    }

    // Fallback when the camera cannot render in this editor session: paint the ground colours directly.
    private static Texture2D PaintedMinimap()
    {
        const int n = 512;
        var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
        var pixels = new Color[n * n];
        for (int iz = 0; iz < n; iz++)
            for (int ix = 0; ix < n; ix++)
            {
                float x = (ix + 0.5f) / n * Size, z = (iz + 0.5f) / n * Size;
                int i = Mathf.Clamp(Mathf.RoundToInt((x - Origin) / Cell), 0, N), j = Mathf.Clamp(Mathf.RoundToInt((z - Origin) / Cell), 0, N);
                var c = GroundColor(i, j);
                if (GroundY(x, z) < WaterY) c = Vector2.Distance(new Vector2(x, z), LakeB) < 20f ? new Color(0.40f, 0.44f, 0.24f) : new Color(0.30f, 0.62f, 0.78f);
                if (RoadEdgeDistance(x, z, false) < 0f) c = new Color(0.3f, 0.3f, 0.32f);
                c.a = 1f; pixels[iz * n + ix] = c;
            }
        tex.SetPixels(pixels); tex.Apply();
        return tex;
    }

    private static void RegisterInBuildSettings()
    {
        var scenes = EditorBuildSettings.scenes.ToList();
        int index = scenes.FindIndex(s => s.path == TargetScene);
        // Re-create the entry so its GUID matches the scene asset. Unity keeps a cached GUID when a path is replaced
        // in one assignment, so the entry is removed first and then inserted again at the same position.
        if (index >= 0)
        {
            bool enabled = scenes[index].enabled; scenes.RemoveAt(index);
            EditorBuildSettings.scenes = scenes.ToArray();
            scenes.Insert(index, new EditorBuildSettingsScene(TargetScene, enabled));
            EditorBuildSettings.scenes = scenes.ToArray(); return;
        }
        scenes.Add(new EditorBuildSettingsScene(TargetScene, true));
        EditorBuildSettings.scenes = scenes.ToArray();
        report.AppendLine("Build Settings: EcoWorld sahnesi listeye eklendi (diğer sahnelerin sırası değişmedi).");
    }
}
