using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ChaosDonation
{
    /// <summary>
    /// Supermarket Chaos 게임 코드(Assembly-CSharp)를 직접 호출하는 연결부.
    /// 게임 DLL 을 빌드에 참조하지 않기 위해 전부 리플렉션 + Harmony 로 접근합니다.
    /// (게임 업데이트로 이름이 바뀌면 Available=false 가 되고, EffectManager 는 물리 흉내 방식으로 돌아갑니다)
    ///
    /// 분석한 게임 구조 (2026-12 Steam 빌드):
    ///  - Player              : 로컬 플레이어. inventoryPropObjects(가방, 마지막 = 손에 든 것)
    ///  - PropObject          : 상품. IsPlacedOnShelf / CurrentShelfSlot / Throw(Vector3)
    ///  - ShelfSlot           : 진열칸. TryTakePlacedProp(prop, out msg)
    ///  - Core.EVENT          : TriggerGameInfoChanged(slot) → 정리 진행도 갱신
    ///  - Core.MULTIPLAYER    : 방장 권한 방식. 방장이 바꾼 뒤 NotifyHostWorldChanged(prop) → 참가자에게 동기화
    ///  - 게임 스킬 (Player 비공개 함수):
    ///      10 선반 확인(하이라이트)      ActivateShelfCheckSkill(duration)     + 레벨 "100" 이면 바라보면 자동 진열
    ///      11 같은 상품 찾기(하이라이트)  ActivateSameProductSearchSkill(dur)   + 레벨 "110" 이면 근처 자동 줍기
    ///      20 가방 정렬                   SortInventoryBySectionAndProduct()
    ///      21 자동 진열(던지면 진열)      ActivateAutoShelfPlacementSkill(dur)
    ///      30 같은 상품 끌어오기          RequestAdditionalSameProducts()
    /// </summary>
    internal static class GameApi
    {
        public static bool Available { get; private set; }

        // Harmony 패치로 조절하는 값
        public static float SpeedScale = 1f;      // Player.GetPlayerSpeed 결과 배율
        public static float ThrowScale = 1f;      // Player.GetThrowForce 결과 배율
        public static float ForceUpgradeSkillsUntil = -1f; // 이 시간까지 스킬 레벨 100/110 을 1 이상으로
        public static float AutopilotUntil = -1f;          // 오토파일럿: 이 시간까지 플레이어가 던진 물건을 맞는 선반에 진열
        static bool modThrowing;                           // 모드가 일부러 던진 것(기름손 등)은 제외
        static readonly List<KeyValuePair<Component, float>> autopilotQueue = new List<KeyValuePair<Component, float>>();

        static Type tPlayer, tProp, tShelf, tSlot, tCore, tPropRuntime, tData;
        static FieldInfo fCoreInstance, fInventory, fPickupDuration, fAdditionalCoroutine;
        static PropertyInfo pEvent, pMulti, pPropMgr, pLayoutId, pOnShelf, pCurrentSlot, pIsHost, pIsClient, pLocalSteamId, pHostSteamId;
        static FieldInfo fTransportPeers;
        static MethodInfo mThrow, mTakePlaced, mTriggerGameInfo, mNotifyWorld, mPrepareThrow, mCollectActive, mIsLoose;
        static MethodInfo mThrow2, mFreezeFloor;
        static PropertyInfo pIsHeld;
        // 멀티 동기화 묶어 보내기 (게임은 물건 하나 바뀔 때마다 메시지 하나 → 수백 개면 끊김)
        static FieldInfo fActiveCtx, fSuppressNotify;
        static PropertyInfo pRegistry;
        static MethodInfo mRegTryGetId, mAdvanceRevs, mBroadcastDelta, mRefreshThrownTracking, mCreditPlacement, mRefreshRemoteInv;
        static bool batchReady, batchBroken;
        static MethodInfo mThrowHeld, mShelfCheck, mSameSearch, mAutoPlace, mSortInv, mRequestSame;
        static MethodInfo mRebuildShelfCands, mCollectShelves, mAutoPlaceOnShelf;
        static MethodInfo mRefreshPresentation, mRefreshView, mSyncHeld, mMarkTransient;

        static Object cachedPlayer;
        static float nextPlayerSearch;
        static readonly HashSet<string> warned = new HashSet<string>();

        // ---------- 렉 줄이기: 자주 부르는 게임 값은 리플렉션 대신 미리 만든 함수로 ----------
        static Func<Component, bool> fastOnShelf, fastLoose;
        static MethodInfo mCanAccept;
        static FastInvokeHandler hCanAccept;
        static int mainThreadId = -1;
        static bool OnMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

        static void BuildFastAccessors()
        {
            try
            {
                var p = Expression.Parameter(typeof(Component), "p");
                var asProp = Expression.Convert(p, tProp);
                if (pOnShelf != null)
                    fastOnShelf = Expression.Lambda<Func<Component, bool>>(Expression.Property(asProp, pOnShelf), p).Compile();
                if (mIsLoose != null && mIsLoose.IsStatic && mIsLoose.ReturnType == typeof(bool))
                {
                    var ps = mIsLoose.GetParameters();
                    var args = new List<Expression> { asProp };
                    for (int i = 1; i < ps.Length; i++)
                        args.Add(ps[i].ParameterType == typeof(bool) ? (Expression)Expression.Constant(true) : Expression.Default(ps[i].ParameterType));
                    fastLoose = Expression.Lambda<Func<Component, bool>>(Expression.Call(mIsLoose, args), p).Compile();
                }
            }
            catch (Exception e)
            {
                fastOnShelf = null; fastLoose = null;
                Plugin.Log.LogWarning("[ChaosDonation] 빠른 상품 확인 준비 실패 → 기본 방식으로 동작: " + e.Message);
            }
            try
            {
                mCanAccept = AccessTools.Method(tPlayer, "CanShelfAcceptPropForSkill");
                if (mCanAccept != null) hCanAccept = MethodInvoker.GetHandler(mCanAccept);
            }
            catch (Exception e) { hCanAccept = null; Plugin.Log.LogWarning("[ChaosDonation] 선반 판정 함수 준비 실패 → 기본 방식: " + e.Message); }
        }

        // ================= 초기화 =================

        public static void Init()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            try
            {
                tPlayer = AccessTools.TypeByName("Player");
                tProp = AccessTools.TypeByName("PropObject");
                tShelf = AccessTools.TypeByName("Shelf");
                tSlot = AccessTools.TypeByName("ShelfSlot");
                tCore = AccessTools.TypeByName("Core");
                tPropRuntime = AccessTools.TypeByName("PropObjectRuntime");
                tData = AccessTools.TypeByName("DataManager");
                if (tPlayer == null || tProp == null || tCore == null || tSlot == null)
                {
                    Plugin.Log.LogWarning("[ChaosDonation] 게임 클래스를 찾지 못했습니다 → 물리 흉내 모드로 동작");
                    return;
                }

                fCoreInstance = AccessTools.Field(tCore, "Instance");
                pEvent = AccessTools.Property(tCore, "EVENT");
                pMulti = AccessTools.Property(tCore, "MULTIPLAYER");
                pPropMgr = AccessTools.Property(tCore, "PROP");

                pLayoutId = AccessTools.Property(tProp, "LayoutId");
                pOnShelf = AccessTools.Property(tProp, "IsPlacedOnShelf");
                pCurrentSlot = AccessTools.Property(tProp, "CurrentShelfSlot");
                mThrow = AccessTools.Method(tProp, "Throw", new[] { typeof(Vector3) });
                mThrow2 = AccessTools.Method(tProp, "Throw", new[] { typeof(Vector3), typeof(bool) });
                mFreezeFloor = AccessTools.Method(tProp, "FreezeFloorPlacement", Type.EmptyTypes);
                pIsHeld = AccessTools.Property(tProp, "IsHeld");

                mTakePlaced = AccessTools.Method(tSlot, "TryTakePlacedProp");
                mTriggerGameInfo = AccessTools.Method(AccessTools.TypeByName("EventManager"), "TriggerGameInfoChanged", new[] { tSlot });

                var tMulti = AccessTools.TypeByName("MultiplayerManager");
                pIsHost = AccessTools.Property(tMulti, "IsHost");
                pIsClient = AccessTools.Property(tMulti, "IsClient");
                pLocalSteamId = AccessTools.Property(tMulti, "LocalSteamId");
                pHostSteamId = AccessTools.Property(tMulti, "HostSteamId");
                fTransportPeers = AccessTools.Field(tMulti, "transportAuthorizedPeers");
                mNotifyWorld = AccessTools.Method(tMulti, "NotifyHostWorldChanged");
                mPrepareThrow = AccessTools.Method(tMulti, "PrepareAuthoritativeThrowCollision");
                InitBatchSync(tMulti);

                mCollectActive = AccessTools.Method(AccessTools.TypeByName("PropObjectManager"), "CollectActiveProps");
                if (tPropRuntime != null) mIsLoose = AccessTools.Method(tPropRuntime, "IsActiveLooseProp");

                fInventory = AccessTools.Field(tPlayer, "inventoryPropObjects");
                fPickupDuration = AccessTools.Field(tPlayer, "pickupDuration");
                fAdditionalCoroutine = AccessTools.Field(tPlayer, "additionalProductRequestCoroutine");
                mThrowHeld = AccessTools.Method(tPlayer, "ThrowHeldPropObject");
                mShelfCheck = AccessTools.Method(tPlayer, "ActivateShelfCheckSkill");
                mSameSearch = AccessTools.Method(tPlayer, "ActivateSameProductSearchSkill");
                mAutoPlace = AccessTools.Method(tPlayer, "ActivateAutoShelfPlacementSkill");
                mSortInv = AccessTools.Method(tPlayer, "SortInventoryBySectionAndProduct");
                mRequestSame = AccessTools.Method(tPlayer, "RequestAdditionalSameProducts");
                mRebuildShelfCands = AccessTools.Method(tPlayer, "RebuildShelfCheckCandidates");
                mCollectShelves = AccessTools.Method(tPlayer, "CollectMatchingShelvesForProp");
                mAutoPlaceOnShelf = AccessTools.Method(tPlayer, "TryAutoPlaceThrownPropObjectOnTouchedShelf");
                mRefreshPresentation = AccessTools.Method(tPlayer, "RefreshInventoryPresentation");
                mRefreshView = AccessTools.Method(tPlayer, "RefreshInventoryView");
                mSyncHeld = AccessTools.Method(tPlayer, "SyncHeldPropObject");
                mMarkTransient = AccessTools.Method(tPlayer, "MarkPropRegistryTransient");

                BuildFastAccessors();

                var harmony = new Harmony(Plugin.PluginGuid);
                if (tMulti != null) NetGuard.Install(harmony, tMulti); // 날아가는 물건 위치 전송 묶기 (멀티 끊김 방지)
                PatchPostfix(harmony, AccessTools.Method(tPlayer, "GetPlayerSpeed"), nameof(SpeedPostfix));
                PatchPostfix(harmony, AccessTools.Method(tPlayer, "GetThrowForce"), nameof(ThrowPostfix));
                var mThrowHeldTarget = AccessTools.Method(tPlayer, "ThrowHeldPropObject");
                if (mThrowHeldTarget != null)
                {
                    try
                    {
                        harmony.Patch(mThrowHeldTarget,
                            prefix: new HarmonyMethod(typeof(GameApi), nameof(ThrowHeldPrefix)),
                            postfix: new HarmonyMethod(typeof(GameApi), nameof(ThrowHeldPostfix)));
                    }
                    catch (Exception e) { Plugin.Log.LogWarning("[ChaosDonation] 던지기 패치 실패: " + e.Message); }
                }
                if (tData != null)
                    PatchPostfix(harmony, AccessTools.Method(tData, "GetSkillLevel", new[] { typeof(string) }), nameof(SkillLevelPostfix));
                // Player.GetPlayerSpeed 가 JIT 인라인되면 패치가 안 먹을 수 있어서 DataManager 쪽도 같이 패치 (중복 적용은 막음)
                if (tData != null)
                    PatchPostfix(harmony, AccessTools.Method(tData, "GetPlayerSpeed", new[] { typeof(bool) }), nameof(DataSpeedPostfix));

                Available = mThrow != null && mTakePlaced != null && pOnShelf != null && fInventory != null;
                Plugin.Log.LogInfo(Available
                    ? "[ChaosDonation] 게임 코드 연결 완료 (게임 함수 모드)"
                    : "[ChaosDonation] 게임 함수 일부를 찾지 못했습니다 → 물리 흉내 모드로 동작");

                // 개별 함수 점검 결과 (게임 업데이트 후 확인용)
                var missing = new List<string>();
                void Check(object o, string n) { if (o == null) missing.Add(n); }
                Check(mNotifyWorld, "NotifyHostWorldChanged"); Check(mTriggerGameInfo, "TriggerGameInfoChanged");
                Check(mThrowHeld, "ThrowHeldPropObject"); Check(mShelfCheck, "ActivateShelfCheckSkill");
                Check(mSameSearch, "ActivateSameProductSearchSkill"); Check(mAutoPlace, "ActivateAutoShelfPlacementSkill");
                Check(mRequestSame, "RequestAdditionalSameProducts"); Check(mAutoPlaceOnShelf, "TryAutoPlaceThrownPropObjectOnTouchedShelf");
                Check(mIsLoose, "PropObjectRuntime.IsActiveLooseProp");
                if (missing.Count > 0) Plugin.Log.LogWarning("[ChaosDonation] 못 찾은 게임 함수: " + string.Join(", ", missing));
            }
            catch (Exception e)
            {
                Available = false;
                Plugin.Log.LogError("[ChaosDonation] 게임 코드 연결 실패 → 물리 흉내 모드: " + e);
            }
        }

        static void PatchPostfix(Harmony h, MethodInfo target, string postfix)
        {
            if (target == null) { Plugin.Log.LogWarning("[ChaosDonation] 패치 대상 없음: " + postfix); return; }
            try { h.Patch(target, postfix: new HarmonyMethod(typeof(GameApi), postfix)); }
            catch (Exception e) { Plugin.Log.LogError($"[ChaosDonation] 패치 실패 {target.Name}: {e.Message}"); }
        }

        public static int SpeedCalls;      // 진단용: 속도 함수가 실제로 불린 횟수
        static bool dataSpeedApplied;
        static void DataSpeedPostfix(ref float __result)
        {
            SpeedCalls++;
            __result *= SpeedScale;
            dataSpeedApplied = true;
        }
        static void SpeedPostfix(ref float __result)
        {
            SpeedCalls++;
            if (dataSpeedApplied) { dataSpeedApplied = false; return; } // 이미 DataManager 에서 적용됨
            __result *= SpeedScale;
        }
        static void ThrowPostfix(ref float __result) { __result *= ThrowScale; }

        static void ThrowHeldPrefix(out Component __state)
        {
            __state = null;
            try { if (!modThrowing && Time.time < AutopilotUntil) __state = HeldProp(); } catch { }
        }

        static void ThrowHeldPostfix(Component __state)
        {
            if (__state == null) return;
            try
            {
                if (!InInventory(__state))
                    autopilotQueue.Add(new KeyValuePair<Component, float>(__state, Time.time + 0.35f));
            }
            catch { }
        }

        /// <summary>오토파일럿: 던진 물건을 잠깐 날아가게 둔 뒤 맞는 선반으로 진열. 매 틱 호출</summary>
        public static int ProcessAutopilot()
        {
            int placed = 0;
            for (int i = autopilotQueue.Count - 1; i >= 0; i--)
            {
                var kv = autopilotQueue[i];
                if (kv.Key == null) { autopilotQueue.RemoveAt(i); continue; }
                if (Time.time < kv.Value) continue;
                autopilotQueue.RemoveAt(i);
                try
                {
                    if (IsOnShelf(kv.Key) || InInventory(kv.Key)) continue;
                    if (PlaceOnCorrectShelf(kv.Key)) placed++;
                    else Plugin.Log.LogInfo("[ChaosDonation] 오토파일럿: 맞는 빈 선반을 못 찾음 → " + kv.Key.name);
                }
                catch (Exception e) { Plugin.Log.LogWarning("[ChaosDonation] 오토파일럿 진열 실패: " + e.Message); }
            }
            return placed;
        }
        static void SkillLevelPostfix(string skillID, ref int __result)
        {
            if (__result <= 0 && Time.time < ForceUpgradeSkillsUntil && (skillID == "100" || skillID == "110"))
                __result = 1;
        }

        // ================= 공통 =================

        static object Call(MethodInfo m, object target, params object[] args)
        {
            if (m == null) return null;
            try { return m.Invoke(target, args); }
            catch (Exception e)
            {
                var inner = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
                if (warned.Add(m.Name)) Plugin.Log.LogError($"[ChaosDonation] 게임 함수 {m.Name} 오류: {inner}");
                return null;
            }
        }

        static object Core => fCoreInstance?.GetValue(null);
        static object CoreGet(PropertyInfo p)
        {
            if (p == null || Core as Object == null) return null;
            try { return p.GetValue(null); } catch { return null; }
        }
        static object Multi => CoreGet(pMulti) is Object o && o != null ? o : null;
        internal static object MultiInstance => Multi;
        static object Events => CoreGet(pEvent) is Object o && o != null ? o : null;

        /// <summary>게임 자체 기능 '맵 초기화' (설정 메뉴의 맵 초기화와 같음). 멀티 중에는 게임이 막아 둠</summary>
        public static bool MapReset(out string error)
        {
            error = null;
            try
            {
                var tPolicy = AccessTools.TypeByName("MultiplayerPersistencePolicy");
                var pCan = tPolicy != null ? AccessTools.Property(tPolicy, "CanMutateAuthoritativeWorld") : null;
                if (pCan != null && !(bool)pCan.GetValue(null))
                {
                    error = "멀티 중에는 게임이 맵 초기화를 막아 둬요. 혼자 플레이로 들어가서 해 주세요";
                    return false;
                }
                var m = tData != null ? AccessTools.Method(tData, "CompleteResetToScatterState") : null;
                var data = tData != null ? UnityEngine.Object.FindObjectOfType(tData) : null;
                if (m == null || data == null) { error = "게임의 맵 초기화 기능을 찾지 못했어요 (게임 업데이트?)"; return false; }
                m.Invoke(data, null);
                Plugin.Log.LogInfo("[ChaosDonation] 게임 맵 초기화 실행");
                return true;
            }
            catch (Exception e) { error = e.InnerException?.Message ?? e.Message; return false; }
        }

        // ---------- 멀티 통신 보호: 매장 물건 조작을 초당 N 개로 제한 ----------
        // 물건 하나 옮길 때마다 게임도 자체 통신을 보냄 → 한꺼번에 수백 개면 Steam P2P 가 끊김(TransportUnavailable)
        public static float WorldOpsPerSecond = 15f;
        const float WorldOpsBurst = 25f;
        static float worldTokens = WorldOpsBurst, worldTokensAt;
        public static bool InMultiplayer => IsHost || IsClient;

        static void RefillWorld()
        {
            float now = Time.unscaledTime;
            // 통신이 밀리거나 날아다니는 물건이 너무 많으면 초당 2개로 천천히 (멈추지는 않음)
            bool relaxed = NetGuard.Relaxed;
            float rate = relaxed ? WorldOpsPerSecond : Mathf.Min(2f, WorldOpsPerSecond);
            worldTokens = Mathf.Min(relaxed ? WorldOpsBurst : 2f, worldTokens + (now - worldTokensAt) * rate);
            worldTokensAt = now;
        }

        /// <summary>지금 물건 조작을 해도 되는지 (혼자 플레이면 항상 true)</summary>
        public static bool HasWorldBudget { get { if (!InMultiplayer) return true; RefillWorld(); return worldTokens >= 1f; } }

        static bool TakeWorldBudget()
        {
            if (!InMultiplayer) return true;
            RefillWorld();
            if (worldTokens < 1f) return false;
            worldTokens -= 1f;
            return true;
        }

        /// <summary>멀티의 다른 사람 캐릭터 위치. name 과 스팀 닉네임이 맞으면 그 사람, 다른 사람이 한 명뿐이면 그 사람. "#스팀ID" 도 됨</summary>
        public static Transform FindRemotePlayer(string name) => FindRemoteView(name)?.transform;

        static Type tRemoteView;
        static PropertyInfo pRemoteName, pRemotePeer;

        static Object[] RemoteViews()
        {
            if (tRemoteView == null)
            {
                tRemoteView = AccessTools.TypeByName("RemotePlayerView");
                if (tRemoteView == null) return new Object[0];
                pRemoteName = AccessTools.Property(tRemoteView, "DisplayName");
                pRemotePeer = AccessTools.Property(tRemoteView, "PeerId");
            }
            // 맵 전체 검색은 무거워서 3초 캐시 (모드 통신 상태 표시가 1초마다 부르면 주기적으로 끊김)
            float now = Time.unscaledTime;
            bool stale = now - remoteViewsAt > 3f;
            if (!stale) foreach (var o in remoteViews) if (o == null) { stale = true; break; }
            if (stale)
            {
                remoteViewsAt = now;
                remoteViews = Object.FindObjectsOfType(tRemoteView) ?? new Object[0];
            }
            return remoteViews;
        }
        static Object[] remoteViews = new Object[0];
        static float remoteViewsAt = -100f;

        public static Component FindRemoteView(string name)
        {
            var views = RemoteViews();
            if (views.Length == 0) return null;
            if (name != null && name.StartsWith("#") && ulong.TryParse(name.Substring(1), out var wantId))
            {
                foreach (var o in views)
                    if (o is Component c && c != null && pRemotePeer != null && (ulong)pRemotePeer.GetValue(c) == wantId) return c;
                return null;
            }
            string Norm(string x) => (x ?? "").Replace(" ", "").ToLowerInvariant();
            var want = Norm(name);
            Component only = null; int count = 0;
            foreach (var o in views)
            {
                var c = o as Component;
                if (c == null || !c.gameObject.activeInHierarchy) continue;
                count++; only = c;
                var dn = Norm(pRemoteName?.GetValue(c) as string);
                if (want.Length > 0 && dn.Length > 0 && (dn.Contains(want) || want.Contains(dn))) return c;
            }
            return count == 1 ? only : null;
        }

        /// <summary>이름(또는 한 명뿐이면 그 사람)에 맞는 다른 사람의 스팀 ID (없으면 0)</summary>
        public static ulong FindRemotePeerId(string name)
        {
            var v = FindRemoteView(name);
            return v != null && pRemotePeer != null ? (ulong)pRemotePeer.GetValue(v) : 0UL;
        }

        /// <summary>스팀 ID 의 게임 속 닉네임 (모르면 빈 문자열)</summary>
        public static string RemotePlayerName(ulong peerId)
        {
            var v = FindRemoteView("#" + peerId);
            return v != null ? (pRemoteName?.GetValue(v) as string ?? "") : "";
        }

        public static ulong LocalSteamId => Multi is object m && pLocalSteamId != null ? (ulong)pLocalSteamId.GetValue(m) : 0UL;
        public static ulong HostSteamId => Multi is object m && pHostSteamId != null ? (ulong)pHostSteamId.GetValue(m) : 0UL;

        /// <summary>게임이 P2P 통신을 허락한 상대들 (방장 PC: 참가자 전부, 참가자 PC: 방장)</summary>
        public static List<ulong> TransportPeers()
        {
            var list = new List<ulong>();
            if (Multi is object m && fTransportPeers?.GetValue(m) is HashSet<ulong> hs) list.AddRange(hs);
            return list;
        }

        static bool ReadHost() => Multi is object m && pIsHost != null && (bool)pIsHost.GetValue(m);
        static bool ReadClient() => Multi is object m && pIsClient != null && (bool)pIsClient.GetValue(m);
        static int roleFrame = -1;
        static bool cachedHost, cachedClient;

        /// <summary>방장/참가자 여부는 한 프레임에 한 번만 게임에 물어봄 (물건 하나마다 묻던 것 → 렉)</summary>
        static void RoleCache()
        {
            int f = Time.frameCount;
            if (f == roleFrame) return;
            roleFrame = f;
            cachedHost = ReadHost();
            cachedClient = ReadClient();
        }
        public static bool IsHost { get { if (!OnMainThread) return ReadHost(); RoleCache(); return cachedHost; } }
        public static bool IsClient { get { if (!OnMainThread) return ReadClient(); RoleCache(); return cachedClient; } }

        /// <summary>로컬 플레이어 (멀티의 다른 사람은 RemotePlayerView 라서 Player 는 나 하나)</summary>
        public static Component Player
        {
            get
            {
                if (cachedPlayer == null && Time.unscaledTime >= nextPlayerSearch)
                {
                    nextPlayerSearch = Time.unscaledTime + 1f; // 메뉴 등 플레이어가 없을 때 매번 맵 전체 검색하지 않음
                    cachedPlayer = Object.FindObjectOfType(tPlayer);
                }
                return cachedPlayer as Component;
            }
        }

        static IList NewPropList() => (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tProp));
        static IList NewShelfList() => (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tShelf));

        public static Component PropOf(GameObject go) => go != null && tProp != null ? go.GetComponent(tProp) : null;

        public static string LayoutId(Component prop) => pLayoutId?.GetValue(prop) as string ?? prop.name;
        public static bool IsOnShelf(Component prop)
        {
            if (prop == null) return false;
            if (fastOnShelf != null) { try { return fastOnShelf(prop); } catch { } }
            return (bool)pOnShelf.GetValue(prop);
        }

        /// <summary>바닥에 굴러다니는(정리 안 된) 상품</summary>
        public static bool IsLoose(Component prop)
        {
            if (prop == null || !prop.gameObject.activeInHierarchy) return false;
            if (fastLoose != null) { try { return fastLoose(prop); } catch { } }
            if (mIsLoose != null) return Call(mIsLoose, null, prop, true) is bool b && b;
            return !IsOnShelf(prop) && !InInventory(prop);
        }

        // ================= 상품 목록 =================

        static readonly List<Component> propCache = new List<Component>();
        static float propCacheTime = -10f;
        static int propCleanFrame = -1;

        public static List<Component> AllProps()
        {
            if (Time.unscaledTime - propCacheTime < 1f)
            {
                if (propCleanFrame != Time.frameCount) { propCleanFrame = Time.frameCount; propCache.RemoveAll(p => p == null); }
                return propCache;
            }
            propCacheTime = Time.unscaledTime;
            propCache.Clear();

            var mgr = CoreGet(pPropMgr);
            if (mgr is Object mo && mo != null && mCollectActive != null)
            {
                var list = NewPropList();
                Call(mCollectActive, mgr, list);
                foreach (var o in list) if (o is Component c && c != null) propCache.Add(c);
            }
            if (propCache.Count == 0)
                foreach (var o in Object.FindObjectsOfType(tProp)) if (o is Component c) propCache.Add(c);
            return propCache;
        }

        public static IList Inventory(Component player = null)
        {
            player = player ?? Player;
            return player != null ? fInventory.GetValue(player) as IList : null;
        }

        public static bool InInventory(Component prop)
        {
            var inv = Inventory();
            return inv != null && inv.Contains(prop);
        }

        public static Component HeldProp()
        {
            var inv = Inventory();
            return inv != null && inv.Count > 0 ? inv[inv.Count - 1] as Component : null;
        }

        // ================= 월드 조작 (싱글/방장에서만 의미 있음) =================

        // 멀티 동기화는 한꺼번에 많이 보내면 Steam P2P 가 막힘(핑 폭증, TransportUnavailable)
        // → 대기열에 모아 두고 초당 NotifyPerSecond 개까지만 전송 (같은 물건은 한 번만)
        public static float NotifyPerSecond = 20f;
        static readonly List<Component> notifyQueue = new List<Component>();
        static readonly HashSet<Component> notifySet = new HashSet<Component>();
        static float notifyBudget;

        static void NotifyWorld(Component prop)
        {
            if (prop == null || Multi == null) return;
            if (notifySet.Add(prop)) notifyQueue.Add(prop);
        }

        public static int PendingSyncCount => notifyQueue.Count;
        public static int BatchesPerSecond = 8, BatchSize = 32; // 초당 8묶음 × 32개 = 초당 256개

        static void InitBatchSync(Type tMulti)
        {
            try
            {
                fActiveCtx = AccessTools.Field(tMulti, "activeMapContext");
                fSuppressNotify = AccessTools.Field(tMulti, "suppressHostWorldChangeNotifications");
                mAdvanceRevs = AccessTools.Method(tMulti, "TryAdvanceHostEntityRevisions");
                mBroadcastDelta = AccessTools.Method(tMulti, "BroadcastHostWorldDelta");
                mRefreshThrownTracking = AccessTools.Method(tMulti, "RefreshHostThrownPropTracking");
                mCreditPlacement = AccessTools.Method(tMulti, "TryCreditCorrectPlacement");
                mRefreshRemoteInv = AccessTools.Method(tMulti, "RefreshHostRemoteInventoryPresentation", Type.EmptyTypes);
                var tCtx = AccessTools.TypeByName("MultiplayerMapContext");
                pRegistry = tCtx != null ? AccessTools.Property(tCtx, "EntityRegistry") : null;
                var tReg = AccessTools.TypeByName("NetworkEntityRegistry");
                mRegTryGetId = tReg != null && tProp != null ? AccessTools.Method(tReg, "TryGetId", new[] { tProp, typeof(string).MakeByRefType() }) : null;
                batchReady = fActiveCtx != null && fSuppressNotify != null && mAdvanceRevs != null && mBroadcastDelta != null
                             && mRefreshThrownTracking != null && mCreditPlacement != null && mRefreshRemoteInv != null
                             && pRegistry != null && mRegTryGetId != null;
                if (!batchReady) Plugin.Log.LogWarning("[ChaosDonation] 멀티 동기화 묶어 보내기 함수를 일부 못 찾음 → 하나씩 보내기로 동작");
            }
            catch (Exception e) { batchReady = false; Plugin.Log.LogWarning("[ChaosDonation] 묶어 보내기 준비 실패: " + e.Message); }
        }

        /// <summary>게임의 NotifyHostWorldChanged 를 여러 물건에 한 번에 (변경 정보 메시지 하나로)</summary>
        static bool SendBatch(object m, List<Component> props)
        {
            var ctx = fActiveCtx.GetValue(m) as Object;
            if (ctx == null || (bool)fSuppressNotify.GetValue(m)) return true; // 게임이 지금 알림을 막아 둠 = 게임과 같게 무시
            var reg = pRegistry.GetValue(ctx);
            if (reg == null) return true;
            var ids = new List<string>(props.Count);
            var okProps = new List<Component>(props.Count);
            foreach (var p in props)
            {
                if (p == null) continue;
                var a = new object[] { p, null };
                if (mRegTryGetId.Invoke(reg, a) is bool found && found && a[1] is string id && id.Length > 0) { ids.Add(id); okProps.Add(p); }
                else Call(mNotifyWorld, m, p, 0UL); // 아직 등록 안 된 물건은 게임 방식대로 (등록 포함)
            }
            if (ids.Count == 0) return true;
            var adv = new object[] { ids, null };
            if (!(mAdvanceRevs.Invoke(m, adv) is bool advOk) || !advOk) return false;
            ulong me = LocalSteamId;
            for (int i = 0; i < okProps.Count; i++)
            {
                Call(mCreditPlacement, m, okProps[i], ids[i], me);
                Call(mRefreshThrownTracking, m, okProps[i]);
            }
            Call(mRefreshRemoteInv, m);
            Call(mBroadcastDelta, m, ids);
            return true;
        }

        /// <summary>매 프레임 호출: 대기 중인 동기화를 조금씩 보냄 (방장: 여러 개씩 묶어서)</summary>
        public static void FlushNotify()
        {
            if (notifyQueue.Count == 0) { notifyBudget = 0f; return; }
            var m = Multi;
            if (m == null || !IsHost) { notifyQueue.Clear(); notifySet.Clear(); return; } // 방장만 보냄 (게임 함수도 방장이 아니면 무시)
            float dt = Time.unscaledDeltaTime;
            if (batchReady && !batchBroken)
            {
                float bps = NetGuard.Congested ? 1f : BatchesPerSecond; // 통신이 밀리면 천천히
                int size = NetGuard.Congested ? 16 : BatchSize;
                notifyBudget = Mathf.Min(notifyBudget + bps * dt, 2f);
                while (notifyBudget >= 1f && notifyQueue.Count > 0)
                {
                    notifyBudget -= 1f;
                    int n = Mathf.Min(size, notifyQueue.Count);
                    var batch = notifyQueue.GetRange(0, n);
                    notifyQueue.RemoveRange(0, n);
                    foreach (var p in batch) notifySet.Remove(p);
                    batch.RemoveAll(p => p == null);
                    if (batch.Count == 0) continue;
                    bool ok;
                    try { ok = SendBatch(m, batch); }
                    catch (Exception e) { ok = false; Plugin.Log.LogWarning("[ChaosDonation] 묶어 보내기 오류: " + (e.InnerException?.Message ?? e.Message)); }
                    if (!ok)
                    {
                        batchBroken = true;
                        Plugin.Log.LogWarning("[ChaosDonation] 멀티 동기화 묶어 보내기 실패 → 이번 게임은 하나씩 보내기로");
                        for (int i = batch.Count - 1; i >= 0; i--) if (notifySet.Add(batch[i])) notifyQueue.Insert(0, batch[i]);
                        break;
                    }
                }
                return;
            }
            float nps = NetGuard.Congested ? Mathf.Min(5f, NotifyPerSecond) : NotifyPerSecond; // 통신이 밀리면 천천히
            notifyBudget = Mathf.Min(notifyBudget + nps * dt, 3f);
            while (notifyBudget >= 1f && notifyQueue.Count > 0)
            {
                var prop = notifyQueue[0];
                notifyQueue.RemoveAt(0);
                notifySet.Remove(prop);
                if (prop == null) continue;
                notifyBudget -= 1f;
                try { Call(mNotifyWorld, m, prop, 0UL); } catch { }
            }
        }

        /// <summary>선반에 진열된 상품을 빼서 던짐 → 진행도 감소 + 멀티 동기화</summary>
        public static bool ScatterFromShelf(Component prop, Vector3 velocity) => ScatterFromShelf(prop, velocity, null);

        /// <summary>launchAt 이 있으면 그 위치(선반 위 빈 공중)에서 출발 → 윗칸 선반 판에 막히지 않음</summary>
        public static bool ScatterFromShelf(Component prop, Vector3 velocity, Vector3? launchAt)
        {
            if (prop == null || !IsOnShelf(prop)) return false;
            var slot = pCurrentSlot.GetValue(prop) as Component;
            if (slot == null) return false;
            if (!TakeWorldBudget()) return false;

            var args = new object[] { prop, null };
            if (!(Call(mTakePlaced, slot, args) is bool ok) || !ok) return false;

            var m = Multi;
            if (m != null) Call(mPrepareThrow, m, prop, 0UL);
            Call(mThrow, prop, velocity);
            if (launchAt.HasValue)
            {
                prop.transform.position = launchAt.Value;
                var rb = prop.GetComponent<Rigidbody>();
                if (rb != null) { rb.position = launchAt.Value; rb.velocity = velocity; }
            }
            var ev = Events;
            if (ev != null) Call(mTriggerGameInfo, ev, slot);
            NotifyWorld(prop);
            return true;
        }

        /// <summary>
        /// 선반 칸에서 빼되 그 자리에 그대로 둠 → '정리 안 됨' 상태 (정리 개수에서 빠짐). 물리·날리기 없음.
        /// 멀티 동기화는 묶어서 보내고, 물건을 움직이지 않으니 초당 조작 수 제한도 받지 않음.
        /// </summary>
        public static bool UnshelveInPlace(Component prop)
        {
            if (prop == null || mFreezeFloor == null || !IsOnShelf(prop)) return false;
            var slot = pCurrentSlot.GetValue(prop) as Component;
            if (slot == null) return false;
            var t = prop.transform;
            var pos = t.position;
            var rot = t.rotation;
            var args = new object[] { prop, null };
            if (!(Call(mTakePlaced, slot, args) is bool ok) || !ok) return false;
            // 게임의 '바닥에 놓인 물건' 상태로: 선반에서 떼어 내고(부모 해제) 그 자리에 고정
            if (mThrow2 != null) Call(mThrow2, prop, Vector3.zero, false);
            else Call(mThrow, prop, Vector3.zero);
            t.SetPositionAndRotation(pos, rot);
            var rb = prop.GetComponent<Rigidbody>();
            if (rb != null && !rb.isKinematic) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
            Call(mFreezeFloor, prop);
            var ev = Events;
            if (ev != null) Call(mTriggerGameInfo, ev, slot);
            NotifyWorld(prop);
            return true;
        }

        public static bool IsHeld(Component prop) => prop != null && pIsHeld != null && pIsHeld.GetValue(prop) is bool b && b;

        /// <summary>선반 밖에 있는(제자리 고정 포함) 물건을 launchAt 에서 velocity 로 날림 (동기화 포함)</summary>
        public static bool FlingLoose(Component prop, Vector3 velocity, Vector3 launchAt)
        {
            if (prop == null || !prop.gameObject.activeInHierarchy || IsOnShelf(prop) || IsHeld(prop) || InInventory(prop)) return false;
            if (!TakeWorldBudget()) return false;
            var m = Multi;
            if (m != null) Call(mPrepareThrow, m, prop, 0UL);
            Call(mThrow, prop, velocity);
            prop.transform.position = launchAt;
            var rb = prop.GetComponent<Rigidbody>();
            if (rb != null) { rb.position = launchAt; rb.velocity = velocity; }
            NotifyWorld(prop);
            return true;
        }

        /// <summary>바닥에 있는 상품을 그 자리에서 튕겨 날림 (동기화 포함)</summary>
        public static bool KickLoose(Component prop, Vector3 velocity)
        {
            if (prop == null || IsOnShelf(prop) || InInventory(prop)) return false;
            if (!TakeWorldBudget()) return false;
            var m = Multi;
            if (m != null) Call(mPrepareThrow, m, prop, 0UL);
            Call(mThrow, prop, velocity);
            NotifyWorld(prop);
            return true;
        }

        /// <summary>바닥 상품을 다른 위치로 옮김 (동기화 포함)</summary>
        public static bool MoveLoose(Component prop, Vector3 position, Vector3 velocity)
        {
            if (prop == null || !TakeWorldBudget()) return false;
            prop.transform.position = position;
            Call(mThrow, prop, velocity);
            NotifyWorld(prop);
            return true;
        }

        /// <summary>바닥 상품을 맞는 선반에 진열 (게임의 자동 진열 함수 사용)</summary>
        public static bool PlaceOnCorrectShelf(Component prop)
        {
            var player = Player;
            if (player == null || prop == null || mAutoPlaceOnShelf == null) return false;
            if (mCanAccept == null)
            {
                // 예전 방식 (게임이 진열대를 매번 전부 찾음 → 느림)
                if (mCollectShelves == null || !TakeWorldBudget()) return false;
                Call(mRebuildShelfCands, player, prop);
                var shelves = NewShelfList();
                Call(mCollectShelves, player, prop, shelves);
                foreach (var shelf in shelves)
                    if (Call(mAutoPlaceOnShelf, player, prop, shelf) is bool ok && ok) return true;
                return false;
            }
            var cands = AcceptingShelves(prop);
            if (cands.Count == 0 || !TakeWorldBudget()) return false;
            // 가까운 맞는 선반부터
            var pos = prop.transform.position;
            var order = new List<Component>(cands.Count);
            foreach (var sh in cands) if (sh != null) order.Add(sh);
            order.Sort((a, b) => (a.transform.position - pos).sqrMagnitude.CompareTo((b.transform.position - pos).sqrMagnitude));
            foreach (var shelf in order)
                if (Call(mAutoPlaceOnShelf, player, prop, shelf) is bool ok && ok) return true;
            return false;
        }

        // 진열대 목록은 10초마다만 새로 찾음 (게임 함수는 물건 하나 진열할 때마다 맵 전체에서 찾아서 렉의 큰 원인)
        static Object[] shelfCache = new Object[0];
        static float shelfCacheAt = -100f;
        static readonly Dictionary<string, KeyValuePair<float, List<Component>>> acceptCache = new Dictionary<string, KeyValuePair<float, List<Component>>>();

        static Object[] Shelves()
        {
            float now = Time.unscaledTime;
            bool stale = shelfCache.Length == 0 || now - shelfCacheAt > 10f || shelfCache[0] == null;
            if (stale && now - shelfCacheAt > 0.5f)
            {
                shelfCacheAt = now;
                shelfCache = tShelf != null ? Object.FindObjectsOfType(tShelf) ?? new Object[0] : new Object[0];
                acceptCache.Clear();
            }
            return shelfCache;
        }

        static bool CanAccept(Component shelf, Component prop)
        {
            object r;
            if (hCanAccept != null) { try { r = hCanAccept(null, new object[] { shelf, prop }); } catch { r = Call(mCanAccept, null, shelf, prop); } }
            else r = Call(mCanAccept, null, shelf, prop);
            return r is bool b && b;
        }

        /// <summary>이 상품(같은 종류)을 받을 수 있는 선반들 (5초 캐시)</summary>
        static List<Component> AcceptingShelves(Component prop)
        {
            var shelves = Shelves();
            var id = LayoutId(prop) ?? "";
            float now = Time.unscaledTime;
            if (acceptCache.TryGetValue(id, out var c) && now - c.Key < 5f) return c.Value;
            var list = new List<Component>();
            foreach (var o in shelves)
                if (o is Component s && s != null && CanAccept(s, prop)) list.Add(s);
            acceptCache[id] = new KeyValuePair<float, List<Component>>(now, list);
            return list;
        }

        // ================= 플레이어 조작 (각자 자기 PC) =================

        /// <summary>손에 든 물건을 던짐. scale 로 힘 조절 (0.15 = 툭 떨어뜨림)</summary>
        public static bool ThrowHeld(float scale)
        {
            var player = Player;
            if (player == null || mThrowHeld == null || HeldProp() == null) return false;
            float old = ThrowScale;
            ThrowScale = scale;
            modThrowing = true;
            try { Call(mThrowHeld, player); }
            finally { ThrowScale = old; modThrowing = false; }
            return true;
        }

        /// <summary>가방(손에 든 것 제외)에서 물건 하나를 떨어뜨림. 참가자 PC 에서는 불가(가방이 방장 관리) → false</summary>
        public static bool DropFromBag()
        {
            var player = Player;
            var inv = Inventory(player);
            if (player == null || inv == null || inv.Count < 2 || IsClient) return false;

            int index = UnityEngine.Random.Range(0, inv.Count - 1); // 마지막(손에 든 것) 제외
            var prop = inv[index] as Component;
            if (prop == null) return false;
            inv.RemoveAt(index);
            Call(mMarkTransient, player, prop);

            var cam = Camera.main;
            var back = cam != null ? -cam.transform.forward : -player.transform.forward;
            prop.transform.position = player.transform.position + Vector3.up * 1.0f + back * 0.4f;
            Call(mThrow, prop, back * 1.5f + Vector3.up * 1f);

            Call(mSyncHeld, player);
            float dur = fPickupDuration != null ? (float)fPickupDuration.GetValue(player) : 0.2f;
            Call(mRefreshPresentation, player, dur, null);
            Call(mRefreshView, player, false, false, true);
            NotifyWorld(prop);
            return true;
        }

        static bool RunOnPlayer(MethodInfo m, params object[] args)
        {
            var p = Player;
            if (p == null || m == null) return false;
            Call(m, p, args);
            return true;
        }

        public static bool ShelfCheckSkill(float duration) => RunOnPlayer(mShelfCheck, duration);
        public static bool SameProductSearchSkill(float duration) => RunOnPlayer(mSameSearch, duration);
        public static bool AutoShelfPlacementSkill(float duration) => RunOnPlayer(mAutoPlace, duration);
        public static bool SortInventorySkill() => RunOnPlayer(mSortInv);

        /// <summary>게임의 "같은 상품 끌어오기" 스킬 (든 물건과 같은 바닥 상품을 가방으로). 실제로 시작됐으면 true</summary>
        public static bool RequestSameProductsSkill()
        {
            var p = Player;
            if (p == null || mRequestSame == null || HeldProp() == null) return false;
            Call(mRequestSame, p);
            return fAdditionalCoroutine == null || fAdditionalCoroutine.GetValue(p) != null;
        }
    }
}
