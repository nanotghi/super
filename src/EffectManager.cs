using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace ChaosDonation
{
    internal class ActiveEffect
    {
        public string Id;
        public string Label;
        public string User;
        public float EndTime;
        public float NextTick;
        public float Interval;
        public Action<ActiveEffect> OnTick;
        public Action<ActiveEffect> OnEnd;
        public object State;
        public bool FromQueue; // 대기열에서 꺼내 시작한 효과 (이게 끝나야 다음 대기열 효과 시작)
    }

    internal class EffectManager
    {
        // 효과 ID → 화면 이름 (스크린샷 메뉴 기준)
        public static readonly Dictionary<string, string> Labels = new Dictionary<string, string>
        {
            // 도움
            ["magnet"] = "자석",
            ["clean_fairy"] = "청소 요정",
            ["tidy_helper"] = "정리 보조+",
            ["autopilot"] = "오토파일럿",
            // 방해
            ["oil_hands"] = "기름손",
            ["leaky_bag"] = "구멍난 가방",
            ["prank"] = "나쁜 장난",
            ["slow"] = "이동속도 감소",
            // 로봇청소기
            ["robot_vacuum"] = "로봇청소기",
            ["robot_vacuum_plus"] = "로봇청소기+",
            // 진상
            ["villain_pro"] = "숙련된 진상",
            ["pickpocket"] = "소매치기",
            ["villain"] = "빌런",
            // 난장판
            ["chaos"] = "진상 무리",
            ["chaos_plus"] = "진상 무리+",
            // 초기화
            ["store_reset"] = "매장 초기화",
        };

        // 게임 내부 함수가 필요한 효과 (덤프 분석 후 2단계에서 구현)
        static readonly HashSet<string> NotReady = new HashSet<string>
        {
            "clean_fairy", "tidy_helper", "autopilot"
        };

        readonly Plugin plugin;
        public readonly GameRefs Refs;
        readonly List<ActiveEffect> active = new List<ActiveEffect>();
        readonly List<KeyValuePair<string, float>> toasts = new List<KeyValuePair<string, float>>();
        GUIStyle style;

        public EffectManager(Plugin p)
        {
            plugin = p;
            Refs = new GameRefs(p);
        }

        // ================= 시작 =================

        // ---------- 효과 대기열: 한 번에 하나씩 (한꺼번에 터지면 렉 + 멀티 끊김) ----------
        readonly Queue<EffectRequest> waiting = new Queue<EffectRequest>();
        float nextStartAt;
        public static float GapSeconds = 2f; // 효과 하나 끝나고 다음 효과까지 쉬는 시간
        public static float StoreResetBurstSeconds = 1.5f; // 매장 초기화: 이 시간 동안 나눠서 날림 (늘리면 렉↓)
        public int WaitingCount => waiting.Count;

        /// <summary>알림·참가자 PC 의 매장 효과(알림만)는 바로, 나머지는 대기열로</summary>
        public void Enqueue(EffectRequest r)
        {
            string id = (r.id ?? "").Trim().ToLowerInvariant();
            bool instant = id == "notice" || (GameApi.Available && GameApi.IsClient && DonationService.WorldEffects.Contains(id));
            string label = Labels.TryGetValue(id, out var l) ? l : id;
            string mode = plugin.Donations != null ? plugin.Donations.ModeOf(id) : "queue";
            if (mode == "clear")
            {
                // 매장 초기화 등: 기다리던 효과를 전부 취소하고 바로 실행
                int n = waiting.Count;
                waiting.Clear();
                if (n > 0)
                {
                    Toast($"{label}! 대기 중이던 효과 {n}개 취소");
                    plugin.Feed($"⏹ {label} 때문에 대기 중이던 효과 {n}개 취소");
                    Plugin.Log.LogInfo($"[ChaosDonation] {label}: 대기열 {n}개 비움");
                }
                Start(r);
                return;
            }
            if (instant || !QueueEffects || mode == "stack") { Start(r); return; } // 바로 적용 (같은 효과면 시간 합산)
            waiting.Enqueue(r);
            if (active.Count > 0 || waiting.Count > 1 || Time.time < nextStartAt)
            {
                Toast($"{(string.IsNullOrEmpty(r.user) ? "익명" : r.user)}님 → {label} (대기 {waiting.Count}번째)");
                Plugin.Log.LogInfo($"[ChaosDonation] 대기열에 추가: {label} (대기 {waiting.Count}개)");
            }
        }

        public static bool QueueEffects = true;

        void PumpQueue(float now)
        {
            // 대기열에서 시작한 효과가 돌고 있으면 기다림 (바로 적용 효과는 대기열을 막지 않음)
            if (active.Exists(a => a.FromQueue)) { nextStartAt = Mathf.Max(nextStartAt, now + GapSeconds); return; }
            if (waiting.Count == 0 || now < nextStartAt) return;
            var r = waiting.Dequeue();
            nextStartAt = now + GapSeconds; // 순간 효과(청소 요정 등)도 다음 효과까지 잠깐 쉼
            string id = (r.id ?? "").Trim().ToLowerInvariant();
            var before = new HashSet<ActiveEffect>(active);
            plugin.Feed($"▶ 대기열에서 시작: {(Labels.TryGetValue(id, out var ql) ? ql : id)} ({(string.IsNullOrEmpty(r.user) ? "익명" : r.user)}, 남은 대기 {waiting.Count}개)");
            Start(r);
            foreach (var a in active) if (!before.Contains(a) && a.Id == id) a.FromQueue = true;
        }

        public void Start(EffectRequest r)
        {
            string id = r.id.Trim().ToLowerInvariant();
            string label = Labels.TryGetValue(id, out var l) ? l : id;
            string user = string.IsNullOrEmpty(r.user) ? "익명" : r.user;
            float Dur(float def) => r.duration > 0 ? r.duration : def;
            int Cnt(int def) => r.count > 0 ? r.count : def;

            Plugin.Log.LogInfo($"[ChaosDonation] {user} → {label} ({id})");

            // 참가자 PC 는 매장(물건 배치)을 바꿀 권한이 없음 → 매장 효과는 방장 PC 에서만
            if (GameApi.Available && GameApi.IsClient && DonationService.WorldEffects.Contains(id))
            {
                Plugin.Log.LogInfo("[ChaosDonation]    ↪ 참가자 PC 라서 실행 안 함 (매장 효과는 방장 PC 담당)");
                Toast($"{label}: 매장 효과는 방장 PC에서 실행돼요");
                return;
            }

            // 다른 PC에서 실행되는 효과의 알림만 표시 (멀티)
            if (id == "notice")
            {
                Toast(r.user == "알림" ? r.message : $"{user}님 → {r.message}");
                return;
            }

            if (NotReady.Contains(id) && !GameApi.Available)
            {
                Toast($"{user}님 → {label} (아직 준비 중)");
                Plugin.Log.LogWarning($"[ChaosDonation] '{label}'은 게임 내부 함수가 필요해서 아직 미구현입니다. F8 덤프를 보내 주세요.");
                return;
            }

            if (Refs.Player == null)
            {
                Toast($"{user}님 → {label} (플레이어를 못 찾음)");
                return;
            }

            Toast($"{user}님 → {label}!");

            // 기본값은 플레이스쿼드 효과 설명 기준
            switch (id)
            {
                // 30초 동안 이동속도 절반
                case "slow":
                    if (GameApi.Available)
                    {
                        int calls0 = GameApi.SpeedCalls;
                        float checkAt = Time.time + 2f;
                        AddTimed(id, label, user, Dur(30), 0.5f,
                            e =>
                            {
                                GameApi.SpeedScale = plugin.SlowFactor.Value;
                                if (checkAt > 0 && Time.time >= checkAt)
                                {
                                    checkAt = -1;
                                    Plugin.Log.LogInfo($"[ChaosDonation] 이동속도 감소 진단: 2초간 속도 함수 호출 {GameApi.SpeedCalls - calls0}회, 배율 {GameApi.SpeedScale} (0회면 게임이 다른 방식으로 이동 중)");
                                }
                            },
                            e => GameApi.SpeedScale = 1f);
                    }
                    else StartSlow(id, label, user, Dur(30));
                    break;
                // 30초 동안 손이 미끄러워 들고 있는 물건을 종종 놓침
                case "oil_hands": AddTimed(id, label, user, Dur(30), 2f, e =>
                {
                    if (UnityEngine.Random.value >= 0.6f) return;
                    if (!GameApi.Available || !GameApi.ThrowHeld(0.15f)) DropHeld(1.5f);
                }); break;
                // 30초 동안 가방 속 물건이 무작위로 떨어짐 (임시: 든 물건 낙하)
                case "leaky_bag": AddTimed(id, label, user, Dur(30), 3f, e =>
                {
                    if (!GameApi.Available) { DropHeld(0.5f); return; }
                    // 가방 속 물건(든 것 제외)이 떨어짐. 참가자 PC 는 가방을 방장이 관리해서 든 물건을 대신 떨어뜨림
                    if (!GameApi.DropFromBag()) GameApi.ThrowHeld(0.15f);
                }); break;
                // 선반에 정리된 물건을 최대 20개 바닥에 흩뿌림
                case "prank":
                {
                    int n = Scatter(15f, Cnt(20), 4f);
                    Plugin.Log.LogInfo($"[ChaosDonation] 나쁜 장난: 물건 {n}개 날림");
                    if (n == 0) Toast("나쁜 장난: 주변에 날릴 물건이 없어요");
                    break;
                }
                // 든 물건과 같은 물건을 주변으로 끌어옴 (없으면 바닥의 무작위 물건)
                case "magnet":
                    // 게임의 '같은 상품 끌어오기' 스킬 → 안 되면(든 것 없음/같은 상품 없음) 바닥 물건을 앞으로
                    if (!(GameApi.Available && GameApi.RequestSameProductsSkill())) Magnet(Cnt(10));
                    break;
                // 바닥 물건 최대 20개를 맞는 선반에 자동 진열 (게임의 자동 진열 함수)
                case "clean_fairy": CleanFairy(Cnt(20), r.target, label, user); break;
                // 90초: 맞는 선반/같은 상품 하이라이트 + 바라보면 자동 진열 + 근처 같은 상품 자동 줍기 + 가방 정렬
                case "tidy_helper":
                {
                    float d = Dur(90);
                    GameApi.ForceUpgradeSkillsUntil = Mathf.Max(GameApi.ForceUpgradeSkillsUntil, Time.time + d);
                    GameApi.SortInventorySkill();
                    GameApi.ShelfCheckSkill(d);
                    GameApi.SameProductSearchSkill(d);
                    AddTimed(id, label, user, d, 9999f, null);
                    break;
                }
                // 45초: 던진 물건이 닿은 선반에 자동 진열 + 바라보면 자동 진열
                case "autopilot":
                {
                    float d = Dur(45);
                    GameApi.ForceUpgradeSkillsUntil = Mathf.Max(GameApi.ForceUpgradeSkillsUntil, Time.time + d);
                    GameApi.AutoShelfPlacementSkill(d);
                    GameApi.ShelfCheckSkill(d);
                    var ap = AddTimed(id, label, user, d, 0.1f, e => GameApi.ProcessAutopilot(),
                        e => { GameApi.AutopilotUntil = -1f; GameApi.ProcessAutopilot(); });
                    GameApi.AutopilotUntil = ap.EndTime;
                    break;
                }
                // 45초 / 90초 동안 정리를 도와주는 청소 로봇
                case "robot_vacuum": StartRobots(id, label, user, Dur(45), Cnt(1)); break;
                case "robot_vacuum_plus": StartRobots(id, label, user, Dur(90), Cnt(2)); break;
                // 30초 동안 숙련된 진상 듀오
                case "villain_pro": StartNpcs(id, label, user, Dur(30), 2, "숙련된 진상", new Color(0.8f, 0.15f, 0.15f), 3.2f, 1.2f, 4f, 10f); break;
                // 45초 동안 따라다니며 물건을 훔쳐 달아나는 소매치기
                case "pickpocket":
                    if (GameApi.Available) StartNpcs(id, label, user, Dur(45), 1, "소매치기", new Color(0.15f, 0.45f, 0.2f), 4.2f, 4f, 9f, 6f, thief: true);
                    else AddTimed(id, label, user, Dur(45), 4f, PickpocketTick);
                    break;
                // 45초 동안 정리한 물건을 바닥에 흩뿌리는 진상
                case "villain": StartNpcs(id, label, user, Dur(45), 1, "진상", new Color(0.9f, 0.5f, 0.1f), 2.4f, 1.5f, 4f, 12f); break;
                // 30초 / 45초 동안 진상 무리가 매장을 헤집음
                case "chaos": StartNpcs(id, label, user, Dur(30), 3, "진상", new Color(0.55f, 0.25f, 0.75f), 2.8f, 1.1f, 5f, 25f); break;
                case "chaos_plus": StartNpcs(id, label, user, Dur(45), 5, "진상", new Color(0.85f, 0.2f, 0.55f), 3.0f, 0.9f, 6f, 40f); break;
                // 15초 동안 물건의 비 → 진열된 물건이 모두 바닥으로
                case "store_reset": StartStoreReset(id, label, user, Dur(15)); break;
                default:
                    Toast($"알 수 없는 효과: {id}");
                    Plugin.Log.LogWarning($"[ChaosDonation] 알 수 없는 효과 ID: {id}");
                    break;
            }
        }

        ActiveEffect AddTimed(string id, string label, string user, float duration, float interval,
                              Action<ActiveEffect> tick, Action<ActiveEffect> end = null)
        {
            var existing = active.Find(a => a.Id == id);
            if (existing != null)
            {
                existing.EndTime += duration; // 같은 효과가 또 오면 시간 연장
                existing.User = user;
                return existing;
            }
            var e = new ActiveEffect
            {
                Id = id, Label = label, User = user,
                EndTime = Time.time + duration,
                NextTick = Time.time,
                Interval = interval,
                OnTick = tick, OnEnd = end
            };
            active.Add(e);
            return e;
        }

        // ================= 매 프레임 =================

        public void Tick()
        {
            float now = Time.time;
            long tq = Perf.Now;
            try { PumpQueue(now); } catch (Exception ex) { Plugin.Log.LogError("[ChaosDonation] 대기열 오류: " + ex); }
            Perf.Note("대기열에서 효과 시작", tq);
            long t0 = Perf.Now;
            try { TickMirrors(); } catch (Exception ex) { Plugin.Log.LogWarning("[ChaosDonation] 다른 PC 진상 표시 오류: " + ex.Message); }
            Perf.Note("다른 PC 진상 표시", t0);
            t0 = Perf.Now;
            try { CheckStrays(now); } catch (Exception ex) { Plugin.Log.LogWarning("[ChaosDonation] 매장 밖 물건 처리 오류: " + ex.Message); }
            Perf.Note("떨어진 물건 정리", t0);
            for (int i = active.Count - 1; i >= 0; i--)
            {
                var e = active[i];
                bool remove = false;
                try
                {
                    if (now >= e.NextTick)
                    {
                        e.NextTick = now + e.Interval;
                        long te = Perf.Now;
                        e.OnTick?.Invoke(e);
                        Perf.Note(e.Label, te);
                    }
                    if (now >= e.EndTime) remove = true;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"[ChaosDonation] '{e.Label}' 진행 중 오류: {ex}");
                    remove = true;
                }

                if (remove)
                {
                    active.RemoveAt(i);
                    try { e.OnEnd?.Invoke(e); } catch (Exception ex) { Plugin.Log.LogError(ex); }
                }
            }
        }

        public void StopAll()
        {
            foreach (var e in active)
                try { e.OnEnd?.Invoke(e); } catch { }
            active.Clear();
        }

        // ================= 효과 구현 =================

        int Scatter(float radius, int count, float force)
        {
            var p = Refs.Player;
            if (p == null) return 0;
            if (GameApi.Available)
            {
                // 선반에 진열된 상품만 → 선반에서 빼서 던짐 (정리 진행도 감소 + 멀티 동기화)
                var shelved = new List<Component>();
                float r2 = radius * radius;
                foreach (var prop in GameApi.AllProps())
                    if (prop != null && (prop.transform.position - p.position).sqrMagnitude <= r2 && GameApi.IsOnShelf(prop))
                        shelved.Add(prop);
                int done = 0;
                for (int i = 0; i < count && shelved.Count > 0; i++)
                {
                    int k = UnityEngine.Random.Range(0, shelved.Count);
                    var prop = shelved[k];
                    shelved.RemoveAt(k);
                    if (GameApi.ScatterFromShelf(prop, GameRefs.RandomUpDir().normalized * force)) done++;
                }
                // 근처 선반이 비어 있으면 바닥 물건이라도 사방으로 튕겨 냄 (아무 일도 안 일어나는 것 방지)
                if (done < count)
                {
                    var loose = new List<Component>();
                    foreach (var prop in GameApi.AllProps())
                        if (prop != null && (prop.transform.position - p.position).sqrMagnitude <= r2 && GameApi.IsLoose(prop))
                            loose.Add(prop);
                    while (done < count && loose.Count > 0)
                    {
                        int k = UnityEngine.Random.Range(0, loose.Count);
                        var prop = loose[k];
                        loose.RemoveAt(k);
                        if (GameApi.KickLoose(prop, GameRefs.RandomUpDir().normalized * force)) done++;
                    }
                }
                return done;
            }
            var list = Refs.ProductsNear(p.position, radius);
            int n = 0;
            for (int i = 0; i < count && list.Count > 0; i++)
            {
                int k = UnityEngine.Random.Range(0, list.Count);
                var go = list[k];
                list.RemoveAt(k);
                if (go == null) continue;
                GameRefs.Throw(go, GameRefs.RandomUpDir(), force);
                n++;
            }
            return n;
        }

        int DropHeld(float force)
        {
            var cam = Refs.Cam;
            Vector3 fwd = cam != null ? cam.transform.forward : (Refs.Player != null ? Refs.Player.forward : Vector3.forward);
            int n = 0;
            foreach (var go in Refs.HeldObjects())
            {
                go.transform.SetParent(null, true);
                GameRefs.Throw(go, fwd * 0.6f + Vector3.up * 0.4f, force);
                n++;
            }
            return n;
        }

        // 바닥에 굴러다니는(= 정리 안 된) 물건: 물리가 켜져 있는 상품
        static bool IsLoose(GameObject go)
        {
            if (GameApi.Available) return GameApi.IsLoose(GameApi.PropOf(go));
            var rb = go.GetComponent<Rigidbody>();
            return rb != null && !rb.isKinematic;
        }

        static string BaseName(GameObject go)
        {
            var n = go.name;
            int i = n.IndexOf('(');
            if (i > 0) n = n.Substring(0, i);
            return n.Trim();
        }

        // 플레이어 앞 바닥쪽 위치 (물건을 모아 둘 곳)
        Vector3 PileSpot()
        {
            var cam = Refs.Cam;
            var p = Refs.Player;
            Vector3 fwd = cam != null ? cam.transform.forward : p.forward;
            fwd.y = 0;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            var spot = p.position + fwd.normalized * 1.2f;
            return Floor(spot, 1.5f) + Vector3.up * 0.4f;
        }

        void BringToPlayer(GameObject go)
        {
            var spot = PileSpot() + new Vector3(UnityEngine.Random.Range(-0.4f, 0.4f), UnityEngine.Random.Range(0f, 0.5f), UnityEngine.Random.Range(-0.4f, 0.4f));
            if (GameApi.Available)
            {
                var prop = GameApi.PropOf(go);
                if (prop != null) { GameApi.MoveLoose(prop, spot, Vector3.zero); return; }
            }
            var rb = GameRefs.EnsurePhysics(go);
            rb.position = spot;
            go.transform.position = spot;
        }

        void Magnet(int count)
        {
            var p = Refs.Player;
            var loose = Refs.ProductsNear(p.position, 60f).FindAll(IsLoose);
            var held = Refs.HeldObjects();
            if (held.Count > 0)
            {
                var name = BaseName(held[0]);
                var same = loose.FindAll(g => BaseName(g) == name);
                if (same.Count > 0) loose = same;
            }
            for (int i = 0; i < count && loose.Count > 0; i++)
            {
                int k = UnityEngine.Random.Range(0, loose.Count);
                BringToPlayer(loose[k]);
                loose.RemoveAt(k);
            }
        }

        class FairyState { public List<Component> Loose; public int Index, Placed, Want, Tries; }

        /// <summary>바닥 물건을 맞는 선반에 진열. 한 프레임에 몇 개씩만 (한꺼번에 20개 → 순간 멈춤)</summary>
        void CleanFairy(int count, string target, string label, string user)
        {
            if (!GameApi.Available || Refs.Player == null) return;
            var running = active.Find(a => a.Id == "clean_fairy");
            if (running != null && running.State is FairyState fs0)
            {
                fs0.Want += count; // 진행 중이면 개수만 더함
                running.EndTime = Mathf.Max(running.EndTime, Time.time + 5f);
                return;
            }
            Vector3 center = Refs.Player.position;
            // 같이 하는 사람 채널 후원이면 그 사람 캐릭터 근처를 정리
            if (!string.IsNullOrEmpty(target))
            {
                var rp = GameApi.FindRemotePlayer(target);
                if (rp != null) center = rp.position;
                else Plugin.Log.LogInfo($"[ChaosDonation] 청소 요정: '{target}' 캐릭터를 못 찾아 방장 근처를 정리 (멀티 3명 이상이면 조작판 이름을 스팀 닉네임과 같게)");
            }
            var loose = new List<Component>();
            foreach (var prop in GameApi.AllProps())
                if (GameApi.IsLoose(prop)) loose.Add(prop);
            // 기준 캐릭터와 가까운 것부터
            loose.Sort((a, b) => (a.transform.position - center).sqrMagnitude.CompareTo((b.transform.position - center).sqrMagnitude));
            var st = new FairyState { Loose = loose, Want = count };
            var e = AddTimed("clean_fairy", label, user, 8f, 0f, ef =>
            {
                for (int k = 0; k < 3; k++) // 한 프레임에 3개까지
                {
                    if (st.Placed >= st.Want || st.Index >= st.Loose.Count || st.Tries >= 200) break;
                    if (GameApi.InMultiplayer && !GameApi.HasWorldBudget) break; // 멀티: 다음 프레임에
                    var prop = st.Loose[st.Index++];
                    st.Tries++;
                    if (prop == null || !GameApi.IsLoose(prop)) continue;
                    if (GameApi.PlaceOnCorrectShelf(prop)) st.Placed++;
                }
                if (st.Placed >= st.Want || st.Index >= st.Loose.Count || st.Tries >= 200) ef.EndTime = Time.time; // 다 했음
            }, ef =>
            {
                Plugin.Log.LogInfo($"[ChaosDonation] 청소 요정: {st.Placed}개 정리");
                Toast(st.Placed == 0 ? "청소 요정: 정리할 물건을 못 찾았어요" : $"청소 요정: {st.Placed}개 정리");
            });
            e.State = st;
        }

        void PickpocketTick(ActiveEffect e)
        {
            var p = Refs.Player;
            if (GameApi.Available)
            {
                // 든 물건을 낚아채 멀리 던짐, 없으면 근처 선반 물건 하나를 훔쳐 던짐
                if (!GameApi.ThrowHeld(2.2f)) Scatter(4f, 1, 9f);
                return;
            }
            var held = Refs.HeldObjects();
            GameObject target = null;
            if (held.Count > 0) { target = held[0]; target.transform.SetParent(null, true); }
            else
            {
                var near = Refs.ProductsNear(p.position, 4f);
                if (near.Count > 0) target = near[UnityEngine.Random.Range(0, near.Count)];
            }
            if (target == null) return;
            // 훔쳐서 멀리 던져버림
            var away = FlatRandom() * 1f + Vector3.up * 0.6f;
            GameRefs.Throw(target, away, 9f);
        }

        public static int StoreResetFlyPercent = 30; // 매장 초기화 때 하늘로 날릴 비율(%)
        public static int StoreResetFlyMax = 300;    // 하늘로 날릴 최대 개수

        /// <summary>
        /// 매장 초기화 (섞은 방식)
        /// 1) 시작하자마자 진열된 물건을 전부 선반 칸에서 뺌 (제자리, '정리 안 됨') → 정리 개수 바로 0
        /// 2) 그중 일부(기본 30%, 최대 300개)를 무작위로 골라 하늘로 날려 매장 바닥 아무 데나 떨굼
        /// 나머지는 선반 위 제자리에 그대로 → 하나씩 집어서 다시 꽂아야 정리 개수가 올라감
        /// </summary>
        void StartStoreReset(string id, string label, string user, float duration)
        {
            if (active.Exists(a => a.Id == id)) return; // 이미 진행 중이면 무시
            if (!GameApi.Available) { StartStoreResetLegacy(id, label, user, duration); return; }
            shelfPullUntil = float.MaxValue;

            var shelved = new List<Component>();
            foreach (var prop in GameApi.AllProps())
                if (prop != null && GameApi.IsOnShelf(prop)) shelved.Add(prop);
            for (int i = shelved.Count - 1; i > 0; i--) // 섞기 (날릴 물건이 매장 곳곳에서 고르게 나오게)
            {
                int j = UnityEngine.Random.Range(0, i + 1);
                var t = shelved[i]; shelved[i] = shelved[j]; shelved[j] = t;
            }
            SetStoreArea(shelved.ConvertAll(c => c.gameObject));
            int flyCount = Mathf.Clamp(Mathf.RoundToInt(shelved.Count * Mathf.Clamp(StoreResetFlyPercent, 0, 100) / 100f), 0, Mathf.Max(0, StoreResetFlyMax));
            float flingRate = Mathf.Max(10f, flyCount / Mathf.Max(0.3f, StoreResetBurstSeconds));
            float flingAcc = 0f;
            int idx = 0, unshelved = 0, flyIdx = 0, flung = 0;
            bool phase1Done = false;
            var flungList = new List<GameObject>();
            float hardEnd = Time.time + duration + 120f; // 아무리 늦어도 이때는 끝냄
            // 멀티 중에는 초당 조작 수 제한 때문에 날리기가 더 걸림 → 효과 시간을 그만큼 늘림
            if (GameApi.InMultiplayer) duration = Mathf.Max(duration, flyCount / Mathf.Max(1f, GameApi.WorldOpsPerSecond) + 5f);
            Plugin.Log.LogInfo($"[ChaosDonation] 매장 초기화 시작: 진열된 물건 {shelved.Count}개 전부 '정리 안 됨'으로 + 그중 {flyCount}개({StoreResetFlyPercent}%, 최대 {StoreResetFlyMax}개) 하늘로 · 매장 범위 {storeArea.size.x:0}x{storeArea.size.z:0}m");
            AddTimed(id, label, user, duration, 0f, e =>
            {
                // 1) 정리 상태 초기화: 한 프레임에 120개씩 선반 칸에서 뺌 (보통 0.1~0.3초 → 정리 개수 0)
                if (!phase1Done)
                {
                    for (int n = 0; n < 120 && idx < shelved.Count; n++)
                        if (GameApi.UnshelveInPlace(shelved[idx++])) unshelved++;
                    if (e.EndTime - Time.time < 0.5f) e.EndTime = Time.time + 0.5f;
                    if (idx < shelved.Count) return;
                    phase1Done = true;
                    Plugin.Log.LogInfo($"[ChaosDonation] 매장 초기화: {unshelved}개를 선반 칸에서 뺌 → 정리 개수 0 (참가자 화면은 몇 초 안에 따라옴)");
                    Toast($"매장 초기화! 정리된 물건 {unshelved}개가 전부 '정리 안 됨'");
                }
                // 2) 고른 물건을 하늘로 날림 (멀티는 초당 조작 수 제한·통신 상태에 맞춰 천천히)
                flingAcc = Mathf.Min(flingAcc + flingRate * Time.deltaTime, 120f); // 한 프레임 최대 120개
                int per = (int)flingAcc;
                flingAcc -= per;
                for (int n = 0; n < per && flyIdx < flyCount; n++)
                {
                    if (!GameApi.HasWorldBudget) break; // 멀티: 이번엔 여기까지
                    var prop = shelved[flyIdx++];
                    if (prop == null) continue;
                    var go = prop.gameObject;
                    // 선반 꼭대기보다 위에서 출발 (제자리에서 위로 날리면 윗칸 선반 판에 막힘) → 하늘로 솟았다가 매장 바닥 무작위 위치로
                    var gp = go.transform.position;
                    var launch = new Vector3(gp.x, Mathf.Max(gp.y, storeTopY) + UnityEngine.Random.Range(0.3f, 1.0f), gp.z);
                    var vel = ArcToRandomFloor(launch, UnityEngine.Random.Range(9f, 14f));
                    if (GameApi.FlingLoose(prop, vel, launch)) { flung++; TrackStray(go); flungList.Add(go); }
                }
                bool done = flyIdx >= flyCount;
                if (!done && e.EndTime - Time.time < 0.5f && Time.time < hardEnd) e.EndTime = Time.time + 0.5f;
                if (done && e.EndTime > Time.time + 2f) e.EndTime = Time.time + 2f; // 다 날렸으면 곧 끝
            }, e =>
            {
                // 효과가 끝나도 날아간 물건은 한동안 계속 지켜보며 선반·매장 밖에 멈춘 것을 바닥으로 내림
                float until = Time.time + (GameApi.InMultiplayer ? 90f : 30f);
                shelfPullUntil = Time.time + (GameApi.InMultiplayer ? 20f : 8f);
                strays.RemoveAll(kv => kv.Key == null);
                var tracked = new HashSet<GameObject>();
                for (int i = 0; i < strays.Count; i++)
                {
                    tracked.Add(strays[i].Key);
                    if (strays[i].Value < until) strays[i] = new KeyValuePair<GameObject, float>(strays[i].Key, until);
                }
                foreach (var g in flungList) if (g != null && !tracked.Contains(g)) strays.Add(new KeyValuePair<GameObject, float>(g, until));
                Plugin.Log.LogInfo($"[ChaosDonation] 매장 초기화 끝: {unshelved}개 '정리 안 됨', 그중 {flung}개 날림 (고른 {flyCount}개 중), 떨어진 물건 {until - Time.time:0}초 더 정리");
            });
        }

        /// <summary>예전 방식 (게임 함수를 못 찾았을 때만): 선반 물건을 전부 날림</summary>
        void StartStoreResetLegacy(string id, string label, string user, float duration)
        {
            shelfPullUntil = float.MaxValue;
            var all = new List<GameObject>();
            float nextScan = 0f;
            float flingRate = 10f, flingAcc = 0f; // 초당 날릴 개수 (1.5초 안에 다 날리게)
            int flung = 0;
            var flungList = new List<GameObject>();
            float hardEnd = Time.time + duration + 120f; // 아무리 늦어도 이때는 끝냄
            void Rescan()
            {
                all.Clear();
                foreach (var g in Refs.Products())
                    if (!GameApi.Available || GameApi.IsOnShelf(GameApi.PropOf(g))) all.Add(g);
                for (int i = all.Count - 1; i > 0; i--) // 섞기
                {
                    int j = UnityEngine.Random.Range(0, i + 1);
                    var t = all[i]; all[i] = all[j]; all[j] = t;
                }
                nextScan = Time.time + 1f;
                flingRate = Mathf.Max(10f, all.Count / Mathf.Max(0.3f, StoreResetBurstSeconds)); // 약 1.5초 안에 전부 날림
            }
            Rescan();
            SetStoreArea(all);
            // 멀티 중에는 초당 조작 수 제한 때문에 다 날리려면 더 걸림 → 효과 시간을 그만큼 늘림
            if (GameApi.Available && GameApi.InMultiplayer)
                duration = Mathf.Max(duration, all.Count / Mathf.Max(1f, GameApi.WorldOpsPerSecond) + 5f);
            Plugin.Log.LogInfo($"[ChaosDonation] 매장 초기화 시작: 선반 물건 {all.Count}개, 매장 범위 {storeArea.size.x:0}x{storeArea.size.z:0}m, 바닥 {storeFloorY:0.0} 출발 높이 {storeTopY:0.0}");
            const float interval = 0f; // 매 프레임 조금씩
            AddTimed(id, label, user, duration, interval, e =>
            {
                // 다 날렸으면 1초마다 다시 훑어서, 그 사이 다시 진열된 물건도 날림
                if (all.Count == 0 && Time.time >= nextScan) Rescan();
                // 아직 못 날린 물건이 남았으면 다 날릴 때까지 끝내지 않음 (멀티는 초당 조작 수 제한으로 늦어짐)
                if (all.Count > 0 && e.EndTime - Time.time < 0.5f && Time.time < hardEnd) e.EndTime = Time.time + 0.5f;
                flingAcc = Mathf.Min(flingAcc + flingRate * Time.deltaTime, 120f); // 한 프레임 최대 120개
                int perTick = (int)flingAcc;
                flingAcc -= perTick;
                for (int n = 0; n < perTick && all.Count > 0; n++)
                {
                    if (GameApi.Available && !GameApi.HasWorldBudget) break; // 멀티: 이번엔 여기까지
                    var go = all[all.Count - 1];
                    all.RemoveAt(all.Count - 1);
                    if (go == null || !go.activeInHierarchy) continue;
                    // 하늘로 높이 날림 (옆으로도 조금)
                    var vel = Vector3.up * UnityEngine.Random.Range(9f, 14f) + FlatRandom() * UnityEngine.Random.Range(2f, 5f);
                    if (GameApi.Available)
                    {
                        // 선반에서 빼서 날림 (동기화 포함) → 매장 밖으로 나가면 CheckStrays 가 안으로 다시 떨굼
                        // 선반 꼭대기보다 위에서 출발 (제자리에서 위로 날리면 윗칸 선반 판에 막힘)
                        var gp = go.transform.position;
                        var launch = new Vector3(gp.x, Mathf.Max(gp.y, storeTopY) + UnityEngine.Random.Range(0.3f, 1.0f), gp.z);
                        vel = ArcToRandomFloor(launch, vel.y); // 하늘로 솟았다가 매장 바닥 무작위 위치에 떨어지는 궤도
                        if (GameApi.ScatterFromShelf(GameApi.PropOf(go), vel, launch)) { flung++; TrackStray(go); flungList.Add(go); }
                        continue;
                    }
                    TrackStray(go); flungList.Add(go);
                    var rb = GameRefs.EnsurePhysics(go);
                    var up0 = go.transform.position; up0.y = Mathf.Max(up0.y, storeTopY + 0.5f);
                    rb.position = up0; go.transform.position = up0;
                    rb.AddForce(vel, ForceMode.VelocityChange);
                    rb.AddTorque(UnityEngine.Random.insideUnitSphere * 3f, ForceMode.VelocityChange);
                    flung++;
                }
            }, e =>
            {
                // 효과 시간이 끝나도 날아간 물건은 한동안 계속 지켜보며 선반·매장 밖에 멈춘 것을 바닥으로 내림
                float until = Time.time + (GameApi.InMultiplayer ? 90f : 30f);
                shelfPullUntil = Time.time + (GameApi.InMultiplayer ? 20f : 8f);
                strays.RemoveAll(kv => kv.Key == null);
                var tracked = new HashSet<GameObject>();
                for (int i = 0; i < strays.Count; i++)
                {
                    tracked.Add(strays[i].Key);
                    if (strays[i].Value < until) strays[i] = new KeyValuePair<GameObject, float>(strays[i].Key, until);
                }
                foreach (var g in flungList) if (g != null && !tracked.Contains(g)) strays.Add(new KeyValuePair<GameObject, float>(g, until));
                Plugin.Log.LogInfo($"[ChaosDonation] 매장 초기화 끝: 물건 {flung}개 날림 (남은 선반 물건 {all.Count}개), 떨어진 물건 {until - Time.time:0}초 더 정리");
            });
        }

        // ---------- 매장 밖으로 날아간 물건 → 매장 안 무작위 위치에 다시 떨굼 ----------
        Bounds storeArea;
        bool hasStoreArea;
        float storeFloorY, storeTopY;
        readonly List<KeyValuePair<GameObject, float>> strays = new List<KeyValuePair<GameObject, float>>();
        float nextStrayCheck;
        int strayCursor = -1, strayMovedTotal;
        float strayLogAt;
        float shelfPullUntil; // 이때까지는 날아가다 선반에 올라간 물건도 바닥으로 내림 (그 뒤엔 사람이 진열한 걸로 봄)

        string storeAreaScene = "";

        void SetStoreArea(List<GameObject> shelved)
        {
            var p = Refs.Player;
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            bool fromShelves = shelved.Count >= 20;
            if (!fromShelves)
            {
                // 진열된 물건이 거의 없음 (매장 초기화 직후·레벨 시작 등)
                if (hasStoreArea && storeAreaScene == scene) return; // 같은 맵이면 예전 범위 유지
                shelved = TrimmedProducts(); // 아니면 매장 물건 전체로 추정 (멀리 튄 것 제외)
            }
            storeFloorY = PlayerFloor().y;
            if (shelved.Count == 0 && p == null) { hasStoreArea = false; return; }
            var b = new Bounds(p != null ? p.position : shelved[0].transform.position, Vector3.zero);
            foreach (var g in shelved) if (g != null) b.Encapsulate(g.transform.position);
            storeTopY = fromShelves ? b.max.y + 0.4f : Mathf.Max(b.max.y + 0.4f, storeFloorY + 2.5f); // 가장 높이 진열된 물건 위 = 선반 꼭대기 근처
            b.Expand(new Vector3(2f, 0f, 2f)); // 선반 바깥 통로까지
            storeArea = b;
            hasStoreArea = true;
            storeAreaScene = scene;
        }

        /// <summary>매장 물건 전체에서 가장자리 5% 씩(멀리 튄 것)을 뺀 목록</summary>
        List<GameObject> TrimmedProducts()
        {
            var all = new List<GameObject>();
            foreach (var g in Refs.Products()) if (g != null && g.activeInHierarchy) all.Add(g);
            if (all.Count < 20) return all;
            var xs = all.ConvertAll(g => g.transform.position.x); xs.Sort();
            var zs = all.ConvertAll(g => g.transform.position.z); zs.Sort();
            int lo = all.Count / 20, hi = all.Count - 1 - all.Count / 20;
            float x0 = xs[lo], x1 = xs[hi], z0 = zs[lo], z1 = zs[hi];
            return all.FindAll(g => { var q = g.transform.position; return q.x >= x0 && q.x <= x1 && q.z >= z0 && q.z <= z1; });
        }

        void TrackStray(GameObject go)
        {
            if (go != null) strays.Add(new KeyValuePair<GameObject, float>(go, Time.time + (GameApi.InMultiplayer ? 90f : 25f))); // 한동안 지켜봄 (멀티는 처리가 느려서 더 길게)
        }

        bool OutsideStore(GameObject go)
        {
            var pos = go.transform.position;
            if (pos.y < storeFloorY - 3f) return true; // 바닥 밑으로 빠짐
            var rb = go.GetComponent<Rigidbody>();
            bool resting = rb == null || rb.isKinematic || rb.velocity.sqrMagnitude < 0.3f * 0.3f;
            // 멈췄는데 바닥보다 높음 = 선반 위·선반 꼭대기·지붕 위 → 바닥으로
            if (pos.y > storeFloorY + 0.25f) return resting;
            // 바닥 높이인데 매장 범위 밖
            return pos.x < storeArea.min.x - 1f || pos.x > storeArea.max.x + 1f
                || pos.z < storeArea.min.z - 1f || pos.z > storeArea.max.z + 1f;
        }

        // 같은 효과가 여러 번 쌓여도 로봇·진상 수는 여기까지 (시간만 늘어남)
        const int MaxBotsPerEffect = 6, MaxNpcsPerEffect = 10;

        /// <summary>start 에서 위로 vy 속도로 쏘아 올려 매장 바닥 무작위 지점에 떨어지는 속도</summary>
        Vector3 ArcToRandomFloor(Vector3 start, float vy)
        {
            var target = RandomPointInStore();
            float g = Mathf.Max(1f, -Physics.gravity.y);
            float drop = Mathf.Max(0f, start.y - storeFloorY);
            float t = (vy + Mathf.Sqrt(vy * vy + 2f * g * drop)) / g; // 착지까지 걸리는 시간
            var flat = target - start; flat.y = 0;
            var v = flat / Mathf.Max(0.1f, t);
            v.y = vy;
            return v;
        }

        Vector3 RandomPointInStore()
        {
            for (int i = 0; i < 30; i++)
            {
                var c = new Vector3(
                    UnityEngine.Random.Range(storeArea.min.x + 1f, storeArea.max.x - 1f),
                    storeFloorY + 2.2f,
                    UnityEngine.Random.Range(storeArea.min.z + 1f, storeArea.max.z - 1f));
                // 벽·선반 속이 아니고, 아래에 매장 바닥이 있는 곳
                if (Physics.CheckSphere(c, 0.35f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (!Physics.Raycast(c, Vector3.down, out var hit, 4f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (Mathf.Abs(hit.point.y - storeFloorY) > 0.15f) continue; // 선반 위가 아니라 바닥
                return hit.point + Vector3.up * 0.3f; // 바닥 바로 위에 내려놓음 (높이서 떨구면 선반으로 튈 수 있음)
            }
            var p = Refs.Player;
            return (p != null ? PlayerFloor() : storeArea.center) + Vector3.up * 0.3f + FlatRandom() * 1.5f;
        }

        void CheckStrays(float now)
        {
            if (strays.Count == 0 || now < nextStrayCheck || !hasStoreArea) return;
            nextStrayCheck = now + 0.25f;
            int moved = 0;
            int maxMoves = GameApi.Available && GameApi.InMultiplayer ? int.MaxValue : 40; // 멀티는 초당 조작 제한이 따로 있음
            int steps = Mathf.Min(strays.Count, 300); // 많으면 나눠서 살펴봄
            for (int step = 0; step < steps && strays.Count > 0 && moved < maxMoves; step++)
            {
                if (strayCursor < 0 || strayCursor >= strays.Count) strayCursor = strays.Count - 1;
                int i = strayCursor--;
                var go = strays[i].Key;
                if (go == null || !go.activeInHierarchy || now > strays[i].Value) { strays.RemoveAt(i); continue; }
                if (!OutsideStore(go)) continue;
                bool shelved = false;
                if (GameApi.Available)
                {
                    var prop = GameApi.PropOf(go);
                    if (prop == null || GameApi.InInventory(prop)) { strays.RemoveAt(i); continue; } // 사람이 집어 듦
                    shelved = GameApi.IsOnShelf(prop); // 날아가다 선반에 닿아 게임이 자동 진열한 물건
                    if (shelved && now > shelfPullUntil) { strays.RemoveAt(i); continue; } // 초기화 끝나고 한참 뒤 = 사람이 진열함
                }
                if (GameApi.Available && !GameApi.HasWorldBudget) break; // 멀티: 다음 차례에
                var to = RandomPointInStore();
                var rb = go.GetComponent<Rigidbody>();
                var v = Vector3.down * 1f;
                if (GameApi.Available)
                {
                    if (shelved) { if (!GameApi.ScatterFromShelf(GameApi.PropOf(go), v, to)) break; } // 선반에서 빼서 바닥으로
                    else if (!GameApi.MoveLoose(GameApi.PropOf(go), to, v)) break;
                }
                else go.transform.position = to;
                if (rb != null) { rb.position = to; rb.velocity = v; rb.angularVelocity = Vector3.zero; }
                moved++;
                // 다시 떨군 물건도 계속 지켜봄 (같은 기한)
            }
            // 로그는 5초마다 모아서 (0.25초마다 쓰면 로그 쓰기 자체가 렉)
            strayMovedTotal += moved;
            if (strayMovedTotal > 0 && (now >= strayLogAt || strays.Count == 0))
            {
                Plugin.Log.LogInfo($"[ChaosDonation] 선반 위·매장 밖에 멈춘 물건 {strayMovedTotal}개 → 매장 바닥 무작위 위치로");
                strayMovedTotal = 0;
                strayLogAt = now + 5f;
            }
        }

        // ---------- 이동속도 감소 ----------

        class SpeedField
        {
            public Component Comp;
            public FieldInfo Field;
            public float Original;
            public float Expected;
        }

        static readonly string[] SpeedExclude =
            { "rot", "look", "mouse", "sens", "anim", "cam", "fov", "bob", "zoom", "turn", "smooth", "head", "sway", "audio", "step" };

        void StartSlow(string id, string label, string user, float duration)
        {
            if (active.Exists(a => a.Id == id)) { AddTimed(id, label, user, duration, 0f, null); return; }

            var fields = FindSpeedFields(Refs.Player);
            if (fields.Count == 0)
            {
                Toast("이동속도 변수를 못 찾았어요 (F8 덤프 보내 주세요)");
                return;
            }
            Plugin.Log.LogInfo("[ChaosDonation] 속도 변수: " + string.Join(", ", fields.ConvertAll(f => f.Comp.GetType().Name + "." + f.Field.Name)));

            float factor = plugin.SlowFactor.Value;
            AddTimed(id, label, user, duration, 0f,
                e =>
                {
                    foreach (var f in fields)
                    {
                        if (f.Comp == null) continue;
                        float cur = (float)f.Field.GetValue(f.Comp);
                        if (Mathf.Abs(cur - f.Expected) > 0.0001f) f.Original = cur; // 게임이 값을 바꿨으면 새 원래값으로
                        f.Expected = f.Original * factor;
                        f.Field.SetValue(f.Comp, f.Expected);
                    }
                },
                e =>
                {
                    foreach (var f in fields)
                    {
                        if (f.Comp == null) continue;
                        float cur = (float)f.Field.GetValue(f.Comp);
                        if (Mathf.Abs(cur - f.Expected) < 0.0001f) f.Field.SetValue(f.Comp, f.Original);
                    }
                });
        }

        List<SpeedField> FindSpeedFields(Transform root)
        {
            var result = new List<SpeedField>();
            if (root == null) return result;
            var keys = plugin.SpeedKeywords.Value.ToLowerInvariant().Split(',');

            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                string asm = mb.GetType().Assembly.GetName().Name;
                if (asm.StartsWith("UnityEngine") || asm.StartsWith("Unity.") || asm.StartsWith("BepInEx") || asm == "ChaosDonation")
                    continue;

                for (var t = mb.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (f.FieldType != typeof(float) || f.IsInitOnly) continue;
                        string n = f.Name.ToLowerInvariant();
                        bool hit = false;
                        foreach (var k in keys) if (k.Trim().Length > 0 && n.Contains(k.Trim())) { hit = true; break; }
                        if (!hit) continue;
                        bool bad = false;
                        foreach (var x in SpeedExclude) if (n.Contains(x)) { bad = true; break; }
                        if (bad) continue;
                        float v = (float)f.GetValue(mb);
                        if (v <= 0f) continue;
                        result.Add(new SpeedField { Comp = mb, Field = f, Original = v, Expected = v });
                    }
                }
            }
            return result;
        }

        // ---------- 로봇청소기 ----------

        class Bot
        {
            public GameObject Go;
            public Vector3 Dir;
            public float TurnAt;
            public float NextPick;
            public float NextFloorCheck;
            public int Placed, Gathered;
            public ushort NetId; // 다른 PC 에 보낼 때 쓰는 번호
            public float NextNear, NextSeek; // 물건 찾기는 가끔만
        }

        void StartRobots(string id, string label, string user, float duration, int count)
        {
            var existing = active.Find(a => a.Id == id);
            List<Bot> bots;
            if (existing != null) bots = (List<Bot>)existing.State;
            else bots = new List<Bot>();

            // 이미 돌고 있으면 시간만 합산 (로봇 추가 소환 없음 → 렉/멀티 부담 방지)
            if (existing != null) { existing.EndTime += duration; existing.User = user; Toast($"{label} 시간 +{duration:0}초"); return; }
            for (int i = 0; i < count && bots.Count < MaxBotsPerEffect; i++) bots.Add(SpawnBot(SpawnPointNearPlayer()));

            var e = AddTimed(id, label, user, duration, 0.05f,
                ef => { foreach (var b in bots) MoveBot(b, 0.05f); },
                ef =>
                {
                    int placed = 0, gathered = 0;
                    foreach (var b in bots) { placed += b.Placed; gathered += b.Gathered; if (b.Go != null) UnityEngine.Object.Destroy(b.Go); }
                    bots.Clear();
                    Plugin.Log.LogInfo($"[ChaosDonation] {label} 끝: 선반에 {placed}개 정리, {gathered}개 모아 둠");
                    Toast($"{label}: 선반에 {placed}개 정리" + (gathered > 0 ? $", {gathered}개 모아 둠" : ""));
                });
            e.State = bots;
        }

        static Vector3 FlatRandom()
        {
            var v = UnityEngine.Random.insideUnitCircle.normalized;
            return new Vector3(v.x, 0f, v.y);
        }

        Bot SpawnBot(Vector3 pos)
        {
            var go = BuildBotVisual();
            go.transform.position = pos;
            return new Bot { Go = go, Dir = FlatRandom(), TurnAt = Time.time + UnityEngine.Random.Range(1.5f, 3.5f), NetId = NewNetId() };
        }

        /// <summary>로봇청소기 모양 (이 PC 로봇, 다른 PC 로봇 표시 공용)</summary>
        static GameObject BuildBotVisual()
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = "ChaosDonation_RobotVacuum";
            go.transform.localScale = new Vector3(0.6f, 0.06f, 0.6f);
            var col = go.GetComponent<Collider>();
            if (col != null) col.isTrigger = true; // 플레이어를 막지 않게

            var top = GameObject.CreatePrimitive(PrimitiveType.Cube); // 앞쪽 표시등
            UnityEngine.Object.Destroy(top.GetComponent<Collider>());
            top.transform.SetParent(go.transform, false);
            top.transform.localPosition = new Vector3(0f, 1.2f, 0.35f);
            top.transform.localScale = new Vector3(0.25f, 1.2f, 0.12f);

            Paint(go.GetComponent<Renderer>(), new Color(0.92f, 0.92f, 0.95f));
            Paint(top.GetComponent<Renderer>(), new Color(0.2f, 0.9f, 0.4f));
            return go;
        }

        static Shader litShader;
        static bool shaderSearched;
        static readonly Dictionary<int, Material> materialCache = new Dictionary<int, Material>();

        static void Paint(Renderer r, Color c)
        {
            if (r == null) return;
            Color32 c32 = c;
            int key = (c32.r << 24) | (c32.g << 16) | (c32.b << 8) | c32.a;
            if (!materialCache.TryGetValue(key, out var mat) || mat == null)
            {
                if (!shaderSearched)
                {
                    shaderSearched = true;
                    litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("HDRP/Lit") ?? Shader.Find("Standard");
                }
                mat = litShader != null ? new Material(litShader) : new Material(r.sharedMaterial);
                mat.color = c;
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
                materialCache[key] = mat;
            }
            r.sharedMaterial = mat;
        }

        /// <summary>플레이어 발밑 바닥 높이 (플레이어 몸 위치에서 아래로)</summary>
        Vector3 PlayerFloor()
        {
            var p = Refs.Player;
            return p == null ? Vector3.zero : Floor(p.position + Vector3.up * 0.3f, 0f);
        }

        /// <summary>플레이어 근처 바닥 (선반 위가 아니라 플레이어와 같은 높이의 바닥)</summary>
        Vector3 SpawnPointNearPlayer()
        {
            var f = PlayerFloor();
            for (int i = 0; i < 8; i++)
            {
                var c = Floor(f + FlatRandom() * UnityEngine.Random.Range(1.2f, 2.5f), 0.35f);
                if (Mathf.Abs(c.y - f.y) < 0.3f) return c;
            }
            return f;
        }

        static readonly RaycastHit[] floorHits = new RaycastHit[32];

        /// <summary>바닥 찾기: pos 에서 stepUp 만큼만 위로 올라간 곳에서 아래로 쏨 → 선반·물건 위로 기어오르지 않음</summary>
        Vector3 Floor(Vector3 pos, float stepUp = 0.35f)
        {
            int count = Physics.RaycastNonAlloc(pos + Vector3.up * stepUp, Vector3.down, floorHits, stepUp + 6f, ~0, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            Vector3 result = pos;
            var player = Refs.Player;
            for (int i = 0; i < count; i++)
            {
                var h = floorHits[i];
                if (player != null && h.transform.IsChildOf(player)) continue;
                if (h.rigidbody != null && !h.rigidbody.isKinematic) continue; // 굴러다니는 상품 위로는 안 올라감
                if (h.distance < best) { best = h.distance; result = h.point; }
            }
            return result + Vector3.up * 0.07f;
        }

        void MoveBot(Bot b, float dt)
        {
            if (b.Go == null) return;
            var p = Refs.Player;
            var pos = b.Go.transform.position;

            bool blocked = Physics.Raycast(pos + Vector3.up * 0.1f, b.Dir, 0.5f, ~0, QueryTriggerInteraction.Ignore);
            if (blocked || Time.time > b.TurnAt)
            {
                b.Dir = FlatRandom();
                b.TurnAt = Time.time + UnityEngine.Random.Range(1.5f, 3.5f);
            }
            if (p != null)
            {
                var toPlayer = p.position - pos; toPlayer.y = 0;
                if (toPlayer.magnitude > 12f) b.Dir = toPlayer.normalized; // 너무 멀어지면 플레이어 쪽으로
            }

            var next = Floor(pos + b.Dir * 2.5f * dt);
            // 턱(선반·물건 위)으로 올라가거나 낭떠러지로 떨어지려 하면 방향만 바꾸고 제자리
            if (Mathf.Abs(next.y - pos.y) > 0.25f)
            {
                b.Dir = FlatRandom();
                b.TurnAt = Time.time + UnityEngine.Random.Range(1.5f, 3.5f);
                next = pos;
            }
            // 어떤 이유로든 플레이어 바닥 높이와 크게 달라졌으면(공중·선반 위) 플레이어 옆으로 다시 내려놓음
            if (p != null && Time.time >= b.NextFloorCheck)
            {
                b.NextFloorCheck = Time.time + 1f;
                if (Mathf.Abs(next.y - PlayerFloor().y) > 0.6f) next = SpawnPointNearPlayer();
            }
            b.Go.transform.position = next;
            b.Go.transform.rotation = Quaternion.LookRotation(b.Dir, Vector3.up);

            // 청소 로봇: 바닥에 굴러다니는 물건을 주워 플레이어 앞으로 모아 줌
            // (정리 = 선반에 꽂기는 게임 함수가 필요해서 2단계에서)
            // 로봇 한 대당 0.4초에 1개씩만 (한꺼번에 옮기면 렉 + 멀티 동기화 폭주)
            if (Time.time >= b.NextPick && Time.time >= b.NextNear && GameApi.HasWorldBudget)
            {
                b.NextNear = Time.time + 0.2f; // 발밑 확인은 0.2초마다
                foreach (var go in Refs.Products())
                {
                    if (go == null || !go.activeInHierarchy || (go.transform.position - next).sqrMagnitude > 1f) continue;
                    if (!IsLoose(go)) continue;
                    // 맞는 선반에 진열 (게임 함수) → 안 되면 플레이어 앞으로 모아 줌
                    var prop = GameApi.Available ? GameApi.PropOf(go) : null;
                    if (prop != null && GameApi.PlaceOnCorrectShelf(prop)) b.Placed++;
                    else
                    {
                        if (p != null && (go.transform.position - p.position).sqrMagnitude < 2.5f * 2.5f) continue; // 이미 모아 둔 것
                        BringToPlayer(go);
                        b.Gathered++;
                    }
                    b.NextPick = Time.time + 0.4f;
                    break;
                }
            }

            // 근처에 줍을 게 없으면 가장 가까운 바닥 물건 쪽으로 이동
            if (Time.time > b.TurnAt - 1f && Time.time >= b.NextSeek)
            {
                b.NextSeek = Time.time + 1f; // 먼 물건 찾기는 1초에 한 번
                GameObject best = null; float bd = 15f * 15f;
                foreach (var go in Refs.Products())
                {
                    if (go == null || !go.activeInHierarchy) continue;
                    float d = (go.transform.position - next).sqrMagnitude;
                    if (d >= bd || d <= 1.5f) continue;
                    if (!IsLoose(go)) continue; // 더 가까운 후보일 때만 확인
                    bd = d; best = go;
                }
                if (best != null)
                {
                    var dir = best.transform.position - next; dir.y = 0;
                    if (dir.sqrMagnitude > 0.01f) b.Dir = dir.normalized;
                }
            }
        }

        // ================= 진상 NPC (모드가 만든 사람 모양 오브젝트) =================
        class Npc
        {
            public GameObject Go;
            public Transform Label;
            public float Speed, GrabEvery, Force, NextGrab, FloorY, LeaveAt = -1f;
            public Component Target;
            public bool Thief;
            public Vector3 Wander;
            public int Thrown;
            public string Name;
            public Color Shirt;
            public ushort NetId;
            public float NextSearch; // 선반 물건 찾기는 가끔만 (매 틱 전체 검색 → 렉)
        }

        static ushort lastNetId;
        static ushort NewNetId() { lastNetId++; if (lastNetId == 0) lastNetId = 1; return lastNetId; }

        static Font npcFont;

        Npc SpawnNpc(string name, Color shirt, float speed, float grabEvery, float force, bool thief = false)
        {
            if (!hasStoreArea || Time.time - storeAreaAt > 5f)
            {
                var shelved = new List<GameObject>();
                foreach (var g in Refs.Products())
                    if (!GameApi.Available || GameApi.IsOnShelf(GameApi.PropOf(g))) shelved.Add(g);
                SetStoreArea(shelved);
                storeAreaAt = Time.time;
            }
            var root = BuildNpcVisual(name, shirt, thief, out var label);

            // 플레이어에게서 조금 떨어진 매장 바닥에서 등장
            Vector3 at = RandomPointInStore();
            for (int i = 0; i < 8 && Refs.Player != null; i++)
            {
                var c = RandomPointInStore();
                var d = c - Refs.Player.position; d.y = 0;
                if (d.magnitude > 4f && d.magnitude < 14f) { at = c; break; }
            }
            at.y = storeFloorY;
            root.transform.position = at;
            return new Npc { Go = root, Label = label, Speed = speed, GrabEvery = grabEvery, Force = force, FloorY = storeFloorY, Thief = thief, NextGrab = Time.time + 1f,
                             Name = name, Shirt = shirt, NetId = NewNetId() };
        }

        /// <summary>진상 모양 (이 PC 진상, 다른 PC 진상 표시 공용). 충돌 없음.</summary>
        static GameObject BuildNpcVisual(string name, Color shirt, bool thief, out Transform label)
        {
            var root = new GameObject("ChaosDonation_Npc_" + name);
            void Part(PrimitiveType t, Vector3 pos, Vector3 scale, Color c)
            {
                var g = GameObject.CreatePrimitive(t);
                UnityEngine.Object.Destroy(g.GetComponent<Collider>()); // 플레이어·물건을 막지 않음
                g.transform.SetParent(root.transform, false);
                g.transform.localPosition = pos;
                g.transform.localScale = scale;
                Paint(g.GetComponent<Renderer>(), c);
            }
            var skin = new Color(1f, 0.82f, 0.66f);
            var pants = new Color(0.18f, 0.2f, 0.28f);
            Part(PrimitiveType.Capsule, new Vector3(-0.13f, 0.42f, 0f), new Vector3(0.2f, 0.42f, 0.2f), pants);  // 다리
            Part(PrimitiveType.Capsule, new Vector3(0.13f, 0.42f, 0f), new Vector3(0.2f, 0.42f, 0.2f), pants);
            Part(PrimitiveType.Capsule, new Vector3(0f, 1.15f, 0f), new Vector3(0.55f, 0.42f, 0.38f), shirt);    // 몸통
            Part(PrimitiveType.Capsule, new Vector3(-0.36f, 1.2f, 0.12f), new Vector3(0.14f, 0.3f, 0.14f), shirt); // 팔
            Part(PrimitiveType.Capsule, new Vector3(0.36f, 1.2f, 0.12f), new Vector3(0.14f, 0.3f, 0.14f), shirt);
            Part(PrimitiveType.Sphere, new Vector3(0f, 1.78f, 0f), new Vector3(0.42f, 0.42f, 0.42f), skin);      // 머리
            Part(PrimitiveType.Sphere, new Vector3(-0.09f, 1.82f, 0.19f), new Vector3(0.07f, 0.07f, 0.04f), Color.black); // 눈
            Part(PrimitiveType.Sphere, new Vector3(0.09f, 1.82f, 0.19f), new Vector3(0.07f, 0.07f, 0.04f), Color.black);
            var brow = new Color(0.15f, 0.1f, 0.05f);
            Part(PrimitiveType.Cube, new Vector3(-0.09f, 1.9f, 0.2f), new Vector3(0.12f, 0.025f, 0.02f), brow);    // 화난 눈썹
            Part(PrimitiveType.Cube, new Vector3(0.09f, 1.9f, 0.2f), new Vector3(0.12f, 0.025f, 0.02f), brow);
            root.transform.GetChild(8).localRotation = Quaternion.Euler(0, 0, -20f);
            root.transform.GetChild(9).localRotation = Quaternion.Euler(0, 0, 20f);
            Part(PrimitiveType.Cube, new Vector3(0f, 1.68f, 0.2f), new Vector3(0.14f, 0.03f, 0.02f), new Color(0.5f, 0.1f, 0.1f)); // 입
            if (thief) Part(PrimitiveType.Cube, new Vector3(0f, 1.8f, 0.21f), new Vector3(0.44f, 0.1f, 0.02f), Color.black); // 소매치기 복면

            // 머리 위 이름표
            label = null;
            try
            {
                if (npcFont == null) npcFont = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Arial" }, 48);
                var lg = new GameObject("Label");
                lg.transform.SetParent(root.transform, false);
                lg.transform.localPosition = new Vector3(0f, 2.25f, 0f);
                var tm = lg.AddComponent<TextMesh>();
                tm.font = npcFont; tm.text = name; tm.fontSize = 48; tm.characterSize = 0.05f;
                tm.anchor = TextAnchor.MiddleCenter; tm.alignment = TextAlignment.Center;
                tm.color = thief ? new Color(0.6f, 1f, 0.6f) : new Color(1f, 0.45f, 0.35f);
                lg.GetComponent<MeshRenderer>().material = npcFont.material;
                label = lg.transform;
            }
            catch (Exception ex) { Plugin.Log.LogWarning("[ChaosDonation] 진상 이름표 실패: " + ex.Message); }

            return root;
        }

        float storeAreaAt = -999f;

        void StartNpcs(string id, string label, string user, float duration, int count, string name, Color shirt,
                       float speed, float grabEvery, float force, float radius, bool thief = false)
        {
            var existing = active.Find(a => a.Id == id);
            List<Npc> npcs = existing != null ? (List<Npc>)existing.State : new List<Npc>();
            // 이미 돌고 있으면 시간만 합산 (진상 추가 등장 없음)
            if (existing != null) { existing.EndTime += duration; existing.User = user; Toast($"{label} 시간 +{duration:0}초"); return; }
            for (int i = 0; i < count && npcs.Count < MaxNpcsPerEffect; i++) npcs.Add(SpawnNpc(name, shirt, speed, grabEvery, force, thief));
            var e = AddTimed(id, label, user, duration, 0.05f,
                ef => { foreach (var n in npcs) MoveNpc(n, 0.05f, radius); },
                ef =>
                {
                    int thrown = 0;
                    foreach (var n in npcs) { thrown += n.Thrown; if (n.Go != null) UnityEngine.Object.Destroy(n.Go); }
                    npcs.Clear();
                    Plugin.Log.LogInfo($"[ChaosDonation] {label} 끝: 물건 {thrown}개 던짐");
                });
            e.State = npcs;
        }

        // ================= 다른 PC 에 진상·로봇 보이기 (NetSync) =================

        /// <summary>이 PC 가 움직이는 진상·로봇 목록 (다른 PC 로 보냄)</summary>
        public List<ProxyState> LocalProxies(ulong me)
        {
            var list = new List<ProxyState>();
            foreach (var e in active)
            {
                if (e.State is List<Npc> npcs)
                {
                    foreach (var n in npcs)
                    {
                        if (n.Go == null) continue;
                        var pos = n.Go.transform.position;
                        list.Add(new ProxyState
                        {
                            Owner = me, Id = n.NetId, Kind = 1, Name = n.Name, Shirt = n.Shirt, Thief = n.Thief,
                            Pos = new Vector3(pos.x, n.FloorY, pos.z), // 통통 튀는 건 받는 쪽에서 흉내
                            RotY = n.Go.transform.eulerAngles.y,
                        });
                    }
                }
                else if (e.State is List<Bot> bots)
                {
                    foreach (var b in bots)
                        if (b.Go != null)
                            list.Add(new ProxyState { Owner = me, Id = b.NetId, Kind = 2, Pos = b.Go.transform.position, RotY = b.Go.transform.eulerAngles.y });
                }
            }
            return list;
        }

        class Mirror
        {
            public GameObject Go;
            public Transform Label;
            public ulong Sender;     // 이 정보를 보내 준 PC
            public ProxyState State;
            public float LastSeen;
        }

        readonly Dictionary<string, Mirror> mirrors = new Dictionary<string, Mirror>();
        public int MirrorCount => mirrors.Count;

        /// <summary>방장 PC: 참가자 PC 의 진상(소매치기 등)을 다른 참가자에게도 전달 (받는 사람 자신의 것은 뺌)</summary>
        public void AddRelayedProxies(List<ProxyState> list, ulong exceptOwner)
        {
            foreach (var m in mirrors.Values)
                if (m.Go != null && m.State.Owner != exceptOwner) list.Add(m.State);
        }

        /// <summary>다른 PC 가 보낸 진상·로봇 목록으로 이 PC 화면의 모형을 맞춤</summary>
        public void ApplyRemoteProxies(ulong sender, List<ProxyState> list, ulong me)
        {
            float now = Time.time;
            var seen = new HashSet<string>();
            foreach (var st in list)
            {
                if (st.Owner == me) continue; // 내 진상이 돌아온 것
                var key = st.Owner + ":" + st.Id + ":" + st.Kind;
                seen.Add(key);
                if (!mirrors.TryGetValue(key, out var m) || m.Go == null)
                {
                    Transform label = null;
                    var go = st.Kind == 2 ? BuildBotVisual() : BuildNpcVisual(string.IsNullOrEmpty(st.Name) ? "진상" : st.Name, st.Shirt, st.Thief, out label);
                    go.name = "ChaosDonation_Mirror_" + key;
                    foreach (var c in go.GetComponentsInChildren<Collider>()) UnityEngine.Object.Destroy(c); // 보이기만
                    go.transform.position = st.Pos;
                    go.transform.rotation = Quaternion.Euler(0f, st.RotY, 0f);
                    m = new Mirror { Go = go, Label = label };
                    mirrors[key] = m;
                    if (mirrors.Count == 1) Plugin.Log.LogInfo("[ChaosDonation] 다른 PC 의 진상·로봇청소기 표시 시작");
                }
                m.Sender = sender; m.State = st; m.LastSeen = now;
            }
            List<string> gone = null;
            foreach (var kv in mirrors)
                if (kv.Value.Sender == sender && !seen.Contains(kv.Key)) (gone ??= new List<string>()).Add(kv.Key);
            if (gone != null) foreach (var k in gone) RemoveMirror(k);
        }

        void RemoveMirror(string key)
        {
            if (mirrors.TryGetValue(key, out var m) && m.Go != null) UnityEngine.Object.Destroy(m.Go);
            mirrors.Remove(key);
        }

        /// <summary>받은 위치로 부드럽게 따라가기 (초당 8번 받음)</summary>
        void TickMirrors()
        {
            if (mirrors.Count == 0) return;
            float now = Time.time, dt = Time.deltaTime;
            float k = 1f - Mathf.Exp(-10f * dt);
            var cam = Refs.Cam;
            List<string> dead = null;
            foreach (var kv in mirrors)
            {
                var m = kv.Value;
                if (m.Go == null || now - m.LastSeen > 2f) { (dead ??= new List<string>()).Add(kv.Key); continue; } // 통신 끊김
                var t = m.Go.transform;
                var target = m.State.Pos;
                var cur = t.position;
                if (m.State.Kind == 1)
                {
                    var flat = new Vector3(cur.x, target.y, cur.z);
                    var next = Vector3.Lerp(flat, target, k);
                    if ((target - flat).sqrMagnitude > 0.01f) next.y = target.y + Mathf.Abs(Mathf.Sin(now * 12f)) * 0.06f; // 걷는 느낌
                    t.position = next;
                }
                else t.position = Vector3.Lerp(cur, target, k);
                t.rotation = Quaternion.Slerp(t.rotation, Quaternion.Euler(0f, m.State.RotY, 0f), k);
                if (m.Label != null && cam != null) m.Label.rotation = Quaternion.LookRotation(m.Label.position - cam.transform.position);
            }
            if (dead != null) foreach (var key in dead) RemoveMirror(key);
        }

        Component PickShelfTarget(Vector3 from, float radius)
        {
            if (!GameApi.Available) return null;
            var p = Refs.Player;
            var center = p != null ? p.position : from;
            Component best = null; float bestScore = float.MaxValue;
            float r2 = radius * radius;
            foreach (var prop in GameApi.AllProps())
            {
                if (prop == null) continue;
                var pos = prop.transform.position;
                if ((pos - center).sqrMagnitude > r2) continue;
                // 가까운 것 위주 + 약간 랜덤
                float score = (pos - from).sqrMagnitude * UnityEngine.Random.Range(0.6f, 1.4f);
                if (score >= bestScore) continue;
                if (!GameApi.IsOnShelf(prop)) continue; // 진열 여부는 후보일 때만 확인
                bestScore = score; best = prop;
            }
            return best;
        }

        void MoveNpc(Npc n, float dt, float radius)
        {
            if (n.Go == null) return;
            var cam = Refs.Cam;
            if (n.Label != null && cam != null)
                n.Label.rotation = Quaternion.LookRotation(n.Label.position - cam.transform.position);

            var pos = n.Go.transform.position;
            var p = Refs.Player;
            Vector3 goal;

            if (n.Thief && p != null)
            {
                // 소매치기: 플레이어에게 달려가 든 물건을 낚아채 던지고 잠깐 도망
                if (n.LeaveAt > Time.time) goal = pos + n.Wander;
                else
                {
                    goal = p.position;
                    var d = goal - pos; d.y = 0;
                    if (d.magnitude < 1.3f && Time.time >= n.NextGrab)
                    {
                        bool stole = GameApi.Available && GameApi.ThrowHeld(2.2f);
                        if (!stole)
                        {
                            var t = PickShelfTarget(pos, 4f);
                            if (t != null) stole = GameApi.ScatterFromShelf(t, (FlatRandom() + Vector3.up * 0.6f) * n.Force);
                        }
                        if (stole) { n.Thrown++; Toast("소매치기가 물건을 훔쳐 던졌어요!"); }
                        n.NextGrab = Time.time + n.GrabEvery;
                        n.Wander = (pos - p.position).normalized; n.Wander.y = 0;
                        if (n.Wander.sqrMagnitude < 0.01f) n.Wander = FlatRandom();
                        n.Wander *= 3f;
                        n.LeaveAt = Time.time + 1.5f; // 1.5초 도망
                    }
                }
            }
            else
            {
                if (n.Target != null && !GameApi.IsOnShelf(n.Target)) n.Target = null;
                if (n.Target == null && Time.time >= n.NextSearch)
                {
                    n.Target = PickShelfTarget(pos, radius);
                    n.NextSearch = Time.time + (n.Target == null ? 1f : 0.25f); // 못 찾으면 1초 뒤에 다시
                }
                if (n.Target != null) goal = n.Target.transform.position;
                else
                {
                    // 선반이 비면 플레이어 근처를 어슬렁거리며 바닥 물건을 걷어참
                    if (Time.time >= n.LeaveAt) { n.Wander = FlatRandom() * 3f; n.LeaveAt = Time.time + 2f; }
                    goal = (p != null ? p.position : pos) + n.Wander;
                }

                var d = goal - pos; d.y = 0;
                if (Time.time >= n.NextGrab && d.magnitude < 1.4f && GameApi.HasWorldBudget)
                {
                    var away = pos - goal; away.y = 0; // 선반에서 통로 쪽(진상 쪽)으로 던짐
                    var dir = (away.normalized * 0.8f + FlatRandom() * 0.5f + Vector3.up * 0.7f).normalized;
                    bool ok = false;
                    if (n.Target != null) ok = GameApi.ScatterFromShelf(n.Target, dir * n.Force);
                    else if (GameApi.Available)
                        foreach (var prop in GameApi.AllProps())
                        {
                            if (prop == null || (prop.transform.position - pos).sqrMagnitude >= 2.5f * 2.5f) continue; // 거리 먼저 (싸게)
                            if (!GameApi.IsLoose(prop)) continue;
                            ok = GameApi.KickLoose(prop, dir * n.Force);
                            break;
                        }
                    if (ok) n.Thrown++;
                    n.Target = null;
                    n.NextGrab = Time.time + n.GrabEvery;
                }
            }

            // 이동 (바닥 높이 고정, 선반은 통과)
            var flat = goal - pos; flat.y = 0;
            float stop = n.Thief ? 0.9f : 1.0f;
            if (flat.magnitude > stop)
            {
                var step = flat.normalized * Mathf.Min(n.Speed * dt, flat.magnitude - stop);
                pos += step;
                n.Go.transform.rotation = Quaternion.Slerp(n.Go.transform.rotation, Quaternion.LookRotation(flat.normalized, Vector3.up), 0.25f);
                // 걷는 느낌: 살짝 통통
                pos.y = n.FloorY + Mathf.Abs(Mathf.Sin(Time.time * 12f)) * 0.06f;
            }
            else
            {
                pos.y = n.FloorY;
                if (flat.sqrMagnitude > 0.0001f)
                    n.Go.transform.rotation = Quaternion.Slerp(n.Go.transform.rotation, Quaternion.LookRotation(flat.normalized, Vector3.up), 0.25f);
            }
            n.Go.transform.position = pos;
        }

        // ================= 화면 표시 =================

        void Toast(string text)
        {
            toasts.Add(new KeyValuePair<string, float>(text, Time.unscaledTime + 5f));
            if (toasts.Count > 6) toasts.RemoveAt(0);
        }

        public void DrawOverlay(float top)
        {
            if (style == null)
            {
                style = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold };
                style.normal.textColor = Color.white;
            }

            float y = Screen.height * Mathf.Clamp01(top);
            toasts.RemoveAll(t => Time.unscaledTime > t.Value);
            foreach (var t in toasts) { Shadow(new Rect(20, y, 900, 32), t.Key, new Color(1f, 0.85f, 0.3f)); y += 30; }

            foreach (var e in active)
            {
                int left = Mathf.Max(0, Mathf.CeilToInt(e.EndTime - Time.time));
                Shadow(new Rect(20, y, 900, 32), $"▶ {e.Label}  {left}초  ({e.User})", Color.white);
                y += 30;
            }
            if (waiting.Count > 0)
            {
                Shadow(new Rect(20, y, 900, 32), $"⏳ 대기 중인 효과 {waiting.Count}개", new Color(0.7f, 0.85f, 1f));
                y += 30;
            }
        }

        void Shadow(Rect r, string text, Color c)
        {
            var old = style.normal.textColor;
            style.normal.textColor = new Color(0, 0, 0, 0.8f);
            GUI.Label(new Rect(r.x + 2, r.y + 2, r.width, r.height), text, style);
            style.normal.textColor = c;
            GUI.Label(r, text, style);
            style.normal.textColor = old;
        }

        public string StatusJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"playerFound\":").Append(Refs.Player != null ? "true" : "false");
            sb.Append(",\"active\":[");
            for (int i = 0; i < active.Count; i++)
            {
                var e = active[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":\"").Append(Esc(e.Id)).Append("\",\"user\":\"").Append(Esc(e.User))
                  .Append("\",\"remaining\":").Append(Mathf.Max(0, Mathf.CeilToInt(e.EndTime - Time.time))).Append('}');
            }
            sb.Append("],\"waiting\":[");
            int k = 0;
            foreach (var w in waiting)
            {
                if (k++ > 0) sb.Append(',');
                sb.Append("{\"id\":\"").Append(Esc(w.id)).Append("\",\"user\":\"").Append(Esc(w.user)).Append("\"}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
