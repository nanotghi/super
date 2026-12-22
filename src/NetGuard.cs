using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ChaosDonation
{
    /// <summary>
    /// 멀티 끊김 방지 (방장 PC).
    /// 게임은 날아가는 물건마다 위치를 참가자에게 초당 30번씩 보냄 → 물건 100개가 동시에 날면 초당 3,000개 메시지
    /// → Steam 보내기 대기열이 밀려 참가자 핑이 튀고 끊김.
    /// 1) 날아가는 물건 위치 전송을 참가자 1명당 초당 N개로 묶음 (물건이 많을수록 한 물건의 갱신 간격만 늘어남, 내려앉은 위치는 그대로 정확히 전송)
    /// 2) Steam 연결 상태(보내기 대기 시간·대기 중인 데이터)를 0.25초마다 확인 → 밀리기 시작하면 모드의 물건 조작을 잠깐 천천히
    /// 3) 동시에 날아다니는 물건이 너무 많으면 내려앉을 때까지 새로 날리는 걸 잠깐 미룸
    /// 효과 자체(개수·시간·종류)는 그대로, 보내는 속도만 조절.
    /// </summary>
    internal static class NetGuard
    {
        public static float PoseBudgetPerSecond = 400f; // 날아가는 물건 위치 메시지, 참가자 1명당 초당 최대
        public static int MaxFlyingItems = 100;         // 동시에 날아다니는 물건이 이보다 많으면 새로 날리기 잠깐 미룸
        const float CongestedQueueMs = 150f;            // 보내기 대기 시간이 이보다 길면 혼잡
        const int CongestedPendingBytes = 96 * 1024;    // 보내기 대기 데이터가 이보다 많으면 혼잡

        public static bool Congested { get; private set; }
        public static int FlyingItems { get; private set; }
        /// <summary>모드가 지금 물건을 마음껏 옮겨도 되는지 (아니면 초당 2개로 천천히)</summary>
        public static bool Relaxed => !Congested && FlyingItems < MaxFlyingItems;

        static bool patched;
        static FieldInfo fNextPose, fHostThrown;

        static bool steamTried, steamReady;
        static Type tIdent;
        static MethodInfo mSetId, mInfo;
        static FieldInfo fPing, fPendU, fPendR, fRate, fQueue, fQueueInner;

        static float nextCheck, congestedAt, lastClearAt, nextLog;
        static int minRate;
        // 30초 요약
        static int winMaxPing, winMaxFlying, winCongestions;
        static float winMaxQueueMs, winCongestedSeconds, nextSummary = 60f;

        // ================= 게임 함수 패치 =================

        public static void Install(Harmony harmony, Type tMulti)
        {
            try
            {
                fNextPose = AccessTools.Field(tMulti, "nextThrownPropPoseSendTime");
                fHostThrown = AccessTools.Field(tMulti, "hostThrownProps");
                var target = AccessTools.Method(tMulti, "SendHostThrownPropPosesIfDue");
                if (target == null || fNextPose == null)
                {
                    Plugin.Log.LogWarning("[ChaosDonation] 날아가는 물건 위치 전송 함수를 못 찾음 → 위치 전송 묶기 없이 동작");
                    return;
                }
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(NetGuard), nameof(PosePrefix)),
                    postfix: new HarmonyMethod(typeof(NetGuard), nameof(PosePostfix)));
                patched = true;
            }
            catch (Exception e) { Plugin.Log.LogWarning("[ChaosDonation] 위치 전송 묶기 준비 실패: " + e.Message); }
        }

        static void PosePrefix(object __instance, out float __state)
        {
            __state = 0f;
            try { __state = (float)fNextPose.GetValue(__instance); } catch { }
        }

        /// <summary>게임이 위치를 보냈으면 다음 전송 시각을 물건 수에 맞게 늦춤 (물건 수 × 횟수 ≤ 예산)</summary>
        static void PosePostfix(object __instance, float now, float __state)
        {
            try
            {
                float next = (float)fNextPose.GetValue(__instance);
                if (next == __state) return; // 이번엔 안 보냄
                int count = (fHostThrown?.GetValue(__instance) as ICollection)?.Count ?? 0;
                if (count > FlyingItems) FlyingItems = count;
                float budget = EffectiveBudget();
                float interval = Mathf.Max(1f / 30f, count / budget);
                if (Congested) interval = Mathf.Max(interval * 2f, 0.2f);
                fNextPose.SetValue(__instance, now + interval);
            }
            catch { }
        }

        static float EffectiveBudget()
        {
            float b = Mathf.Max(30f, PoseBudgetPerSecond);
            // Steam 이 재 본 보내기 속도가 낮으면 그만큼 더 줄임 (메시지 1개 ≈ 150바이트, 속도의 40% 까지만)
            if (minRate > 0) b = Mathf.Min(b, Mathf.Max(60f, minRate * 0.4f / 150f));
            return b;
        }

        // ================= Steam 연결 상태 =================

        static bool InitSteam()
        {
            if (steamTried) return steamReady;
            steamTried = true;
            try
            {
                var tMsgs = AccessTools.TypeByName("Steamworks.SteamNetworkingMessages");
                tIdent = AccessTools.TypeByName("Steamworks.SteamNetworkingIdentity");
                var tStatus = AccessTools.TypeByName("Steamworks.SteamNetConnectionRealTimeStatus_t");
                if (tMsgs == null || tIdent == null || tStatus == null) return false;
                mSetId = AccessTools.Method(tIdent, "SetSteamID64", new[] { typeof(ulong) });
                mInfo = AccessTools.Method(tMsgs, "GetSessionConnectionInfo");
                fPing = AccessTools.Field(tStatus, "m_nPing");
                fPendU = AccessTools.Field(tStatus, "m_cbPendingUnreliable");
                fPendR = AccessTools.Field(tStatus, "m_cbPendingReliable");
                fRate = AccessTools.Field(tStatus, "m_nSendRateBytesPerSecond");
                fQueue = AccessTools.Field(tStatus, "m_usecQueueTime"); // 옛 버전엔 없을 수 있음
                steamReady = mSetId != null && mInfo != null && fPing != null && fPendU != null && fPendR != null;
                if (!steamReady) Plugin.Log.LogWarning("[ChaosDonation] Steam 연결 상태 함수를 못 찾음 → 혼잡 감지 없이 동작 (위치 전송 묶기는 동작)");
            }
            catch (Exception e)
            {
                steamReady = false;
                Plugin.Log.LogWarning("[ChaosDonation] Steam 연결 상태 준비 실패: " + e.Message);
            }
            return steamReady;
        }

        static long ToLong(object v)
        {
            if (v == null) return 0;
            if (v is long l) return l;
            if (v is int i) return i;
            if (fQueueInner == null)
                foreach (var f in v.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    if (f.FieldType == typeof(long)) { fQueueInner = f; break; }
            return fQueueInner != null ? (long)fQueueInner.GetValue(v) : 0;
        }

        static bool Query(ulong peer, out int ping, out float queueMs, out int pending, out int rate)
        {
            ping = 0; queueMs = 0; pending = 0; rate = 0;
            object ident = Activator.CreateInstance(tIdent);
            mSetId.Invoke(ident, new object[] { peer });
            var args = new object[] { ident, null, null };
            var state = mInfo.Invoke(null, args);
            if (Convert.ToInt32(state) != 3 || args[2] == null) return false; // 3 = 연결됨
            var st = args[2];
            ping = (int)fPing.GetValue(st);
            pending = (int)fPendU.GetValue(st) + (int)fPendR.GetValue(st);
            rate = fRate != null ? (int)fRate.GetValue(st) : 0;
            if (fQueue != null) queueMs = ToLong(fQueue.GetValue(st)) / 1000f;
            else if (rate > 0) queueMs = pending * 1000f / rate;
            return true;
        }

        static object Multi => GameApi.MultiInstance;

        /// <summary>매 프레임 (메인 스레드). 방장 PC 에서만 의미 있음</summary>
        public static void Update()
        {
            bool host = false;
            try { host = GameApi.Available && GameApi.IsHost; } catch { }
            if (!host)
            {
                if (Congested) Congested = false;
                FlyingItems = 0;
                minRate = 0;
                return;
            }
            float now = Time.unscaledTime;
            if (now < nextCheck) return;
            nextCheck = now + 0.25f;

            try { FlyingItems = (fHostThrown?.GetValue(Multi) as ICollection)?.Count ?? 0; } catch { FlyingItems = 0; }
            if (FlyingItems > winMaxFlying) winMaxFlying = FlyingItems;

            if (InitSteam())
            {
                int worstPing = 0, worstPending = 0, lowRate = int.MaxValue;
                float worstQueue = 0f;
                ulong worstPeer = 0;
                try
                {
                    foreach (var peer in GameApi.TransportPeers())
                    {
                        if (!Query(peer, out var ping, out var q, out var pend, out var rate)) continue;
                        if (q > worstQueue || pend > worstPending) worstPeer = peer;
                        worstPing = Math.Max(worstPing, ping);
                        worstPending = Math.Max(worstPending, pend);
                        worstQueue = Mathf.Max(worstQueue, q);
                        if (rate > 0) lowRate = Math.Min(lowRate, rate);
                    }
                }
                catch (Exception e)
                {
                    steamReady = false; // 다시 시도하지 않음
                    Plugin.Log.LogWarning("[ChaosDonation] Steam 연결 상태 읽기 실패 → 혼잡 감지 끔: " + (e.InnerException?.Message ?? e.Message));
                }
                minRate = lowRate == int.MaxValue ? 0 : lowRate;
                if (worstPing > winMaxPing) winMaxPing = worstPing;
                if (worstQueue > winMaxQueueMs) winMaxQueueMs = worstQueue;

                bool bad = worstQueue > CongestedQueueMs || worstPending > CongestedPendingBytes;
                bool good = worstQueue < CongestedQueueMs * 0.4f && worstPending < CongestedPendingBytes / 3;
                if (bad)
                {
                    if (!Congested)
                    {
                        Congested = true;
                        congestedAt = now;
                        winCongestions++;
                        if (now >= nextLog)
                        {
                            nextLog = now + 10f;
                            string who = worstPeer != 0 ? GameApi.RemotePlayerName(worstPeer) : "";
                            Plugin.Log.LogInfo($"[ChaosDonation] 멀티 통신 밀림{(string.IsNullOrEmpty(who) ? "" : " (" + who + ")")}: 핑 {worstPing}ms, 보내기 대기 {worstQueue:0}ms / {worstPending / 1024}KB, 날아다니는 물건 {FlyingItems}개 → 끊기지 않게 물건 조작·위치 전송을 잠깐 천천히");
                        }
                    }
                    lastClearAt = -1f;
                }
                else if (Congested && good)
                {
                    if (lastClearAt < 0f) lastClearAt = now;
                    if (now - lastClearAt >= 1f) // 1초 동안 괜찮아야 풀림
                    {
                        Congested = false;
                        winCongestedSeconds += now - congestedAt;
                        Plugin.Log.LogInfo($"[ChaosDonation] 멀티 통신 회복 ({now - congestedAt:0.0}초) → 다시 원래 속도");
                    }
                }
            }

            if (now >= nextSummary)
            {
                if (Congested) { winCongestedSeconds += now - congestedAt; congestedAt = now; }
                if (winCongestions > 0 || winMaxQueueMs > 50f || winMaxFlying > 30)
                    Plugin.Log.LogInfo($"[ChaosDonation] 멀티 통신(30초): 최대 핑 {winMaxPing}ms, 최대 보내기 대기 {winMaxQueueMs:0}ms, 밀림 {winCongestions}번 ({winCongestedSeconds:0.0}초), 동시에 날아다닌 물건 최대 {winMaxFlying}개, 위치 전송 예산 초당 {EffectiveBudget():0}개{(patched ? "" : " (묶기 꺼짐)")}");
                nextSummary = now + 30f;
                winMaxPing = 0; winMaxFlying = 0; winCongestions = 0; winMaxQueueMs = 0f; winCongestedSeconds = 0f;
            }
        }

        /// <summary>화면·조작판 표시용 (혼잡할 때만)</summary>
        public static string StatusText => Congested ? "통신 밀림 → 천천히 동기화 중" : "";
    }
}
