using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ChaosDonation
{
    /// <summary>
    /// 게임 안의 플레이어/카메라/상품을 찾는 곳.
    /// 게임 코드 분석 전이라 Unity 공통 구조로 찾습니다.
    /// (덤프로 실제 클래스 이름을 알게 되면 여기만 고치면 됩니다)
    /// </summary>
    internal class GameRefs
    {
        readonly Plugin plugin;
        Transform player;
        float nextPlayerSearch;
        readonly List<GameObject> productCache = new List<GameObject>();
        float productCacheTime = -999f;

        public string ProductMode { get; private set; } = "";

        public GameRefs(Plugin p) { plugin = p; }

        public Camera Cam => Camera.main;

        public Transform Player
        {
            get
            {
                if (player != null) return player;

                if (GameApi.Available && GameApi.Player != null) { player = GameApi.Player.transform; return player; }
                if (Time.unscaledTime < nextPlayerSearch) return null; // 못 찾았으면 1초 뒤에 다시 (매 프레임 맵 전체 검색 → 렉)
                nextPlayerSearch = Time.unscaledTime + 1f;

                var cc = UnityEngine.Object.FindObjectOfType<CharacterController>();
                if (cc != null) { player = cc.transform; return player; }

                GameObject tagged = null;
                try { tagged = GameObject.FindWithTag("Player"); } catch { }
                if (tagged != null) { player = tagged.transform; return player; }

                if (!GameApi.Available && Camera.main != null) player = Camera.main.transform.root; // 게임 함수 모드에서는 카메라를 플레이어로 착각하지 않게
                return player;
            }
        }

        string[] ProductNames()
        {
            return plugin.ProductTypes.Value
                .Split(',')
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();
        }

        public bool IsProduct(GameObject go)
        {
            var names = ProductNames();
            if (names.Length == 0) return go.GetComponent<Rigidbody>() != null;
            foreach (var mb in go.GetComponents<MonoBehaviour>())
                if (mb != null && Array.IndexOf(names, mb.GetType().Name) >= 0) return true;
            return false;
        }

        /// <summary>맵 전체 상품 목록 (3초 캐시)</summary>
        public List<GameObject> Products()
        {
            if (Time.unscaledTime - productCacheTime < 3f)
            {
                productCache.RemoveAll(g => g == null);
                return productCache;
            }
            productCacheTime = Time.unscaledTime;
            productCache.Clear();

            var names = ProductNames();
            var playerRoot = Player;

            if (GameApi.Available)
            {
                foreach (var prop in GameApi.AllProps())
                    if (prop != null) productCache.Add(prop.gameObject);
                ProductMode = "게임 PropObject";
                return productCache;
            }

            if (names.Length > 0)
            {
                var set = new HashSet<GameObject>();
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    if (Array.IndexOf(names, mb.GetType().Name) < 0) continue;
                    if (playerRoot != null && mb.transform.IsChildOf(playerRoot)) continue;
                    set.Add(mb.gameObject);
                }
                productCache.AddRange(set);
                ProductMode = "컴포넌트 이름(" + string.Join(",", names) + ")";
            }

            if (productCache.Count == 0)
            {
                foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
                {
                    if (rb == null) continue;
                    if (playerRoot != null && rb.transform.IsChildOf(playerRoot)) continue;
                    var cam = Cam;
                    if (cam != null && rb.transform.IsChildOf(cam.transform)) continue;
                    var col = rb.GetComponentInChildren<Collider>();
                    if (col == null) continue;
                    if (col.bounds.size.magnitude > 1.5f) continue; // 큰 물체(진열대, 카트 등)는 제외
                    productCache.Add(rb.gameObject);
                }
                ProductMode = "자동(작은 물리 물체)";
            }

            return productCache;
        }

        public List<GameObject> ProductsNear(Vector3 center, float radius)
        {
            float r2 = radius * radius;
            var result = new List<GameObject>();
            foreach (var g in Products())
            {
                if (g == null || !g.activeInHierarchy) continue;
                if ((g.transform.position - center).sqrMagnitude <= r2) result.Add(g);
            }
            return result;
        }

        /// <summary>플레이어가 들고 있는 물건 = 카메라/플레이어 밑에 붙어 있는 물리 물체·상품</summary>
        public List<GameObject> HeldObjects()
        {
            var result = new List<GameObject>();
            var seen = new HashSet<GameObject>();
            var roots = new List<Transform>();
            if (Cam != null) roots.Add(Cam.transform);
            if (Player != null && !roots.Contains(Player)) roots.Add(Player);

            foreach (var root in roots)
            {
                foreach (var t in root.GetComponentsInChildren<Transform>(false))
                {
                    if (t == root || t == Player) continue;
                    if (Cam != null && t == Cam.transform) continue;
                    var go = t.gameObject;
                    bool hasRb = go.GetComponent<Rigidbody>() != null;
                    if (!hasRb && !(ProductNames().Length > 0 && IsProduct(go))) continue;
                    // 이미 잡힌 부모가 있으면 자식은 건너뜀
                    bool parentSeen = false;
                    for (var p = t.parent; p != null; p = p.parent)
                        if (seen.Contains(p.gameObject)) { parentSeen = true; break; }
                    if (parentSeen) continue;
                    if (seen.Add(go)) result.Add(go);
                }
            }
            return result;
        }

        // ---------- 물리 도우미 ----------

        public static Rigidbody EnsurePhysics(GameObject go)
        {
            foreach (var mc in go.GetComponentsInChildren<MeshCollider>())
                if (!mc.convex) mc.convex = true; // 오목 메시는 물리 물체가 될 수 없음

            if (go.GetComponentInChildren<Collider>() == null) go.AddComponent<BoxCollider>();

            var rb = go.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = go.AddComponent<Rigidbody>();
                rb.mass = 0.5f;
            }
            rb.isKinematic = false;
            rb.useGravity = true;
            rb.WakeUp();
            return rb;
        }

        public static void Throw(GameObject go, Vector3 dir, float force)
        {
            var rb = EnsurePhysics(go);
            rb.AddForce(dir.normalized * force, ForceMode.VelocityChange);
            rb.AddTorque(UnityEngine.Random.insideUnitSphere * force, ForceMode.VelocityChange);
        }

        public static Vector3 RandomUpDir()
        {
            var d = UnityEngine.Random.insideUnitSphere;
            d.y = Mathf.Abs(d.y) + 0.8f;
            return d;
        }
    }
}
