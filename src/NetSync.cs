using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace ChaosDonation
{
    /// <summary>진상·로봇청소기 하나의 위치 (다른 PC 화면에도 보이게 보내는 정보)</summary>
    internal struct ProxyState
    {
        public ulong Owner;   // 이 진상을 실제로 움직이는 PC 의 스팀 ID
        public ushort Id;
        public byte Kind;     // 1 = 진상(사람 모양), 2 = 로봇청소기
        public string Name;
        public Color32 Shirt;
        public bool Thief;
        public Vector3 Pos;
        public float RotY;
    }

    /// <summary>
    /// 모드끼리 주고받는 통신. 게임과 같은 Steam P2P 연결을 쓰되 게임이 안 쓰는 채널(7번)만 씀 → 게임 통신과 안 섞임.
    /// · 진상·로봇청소기 위치 → 다른 PC 에도 똑같이 보이게
    /// · 참가자 PC 에 들어온 매장 효과(테스트 포함) → 방장 PC 가 실행
    /// · 방장 PC 조작판에서 참가자 이름으로 테스트한 개인 효과 → 참가자 PC 가 실행
    /// 상대 PC 에도 이 모드(0.9.2 이상)가 있어야 동작. 없으면 예전처럼 각자 따로 동작.
    /// </summary>
    internal static class NetSync
    {
        public const int Channel = 7; // 게임은 0~2 번 채널만 씀
        const byte Proto = 1, MsgHello = 1, MsgProxies = 2, MsgEffect = 3;
        const int FlagUnreliable = 1, FlagReliable = 8; // 게임과 같은 값 (k_nSteamNetworkingSend_*)
        const float LinkTimeout = 10f;

        static bool tried, ready;
        static Type tIdent;
        static MethodInfo mSend, mRecv, mSetId, mGetId, mFromPtr, mRelease;
        static FieldInfo fPeer, fSize, fData;
        static readonly IntPtr[] recvBuf = new IntPtr[32];
        static float disabledUntil, nextHello, nextProxies, nextStatus, multiSince = -1f;
        static readonly Dictionary<ulong, float> lastHello = new Dictionary<ulong, float>();
        static readonly Dictionary<ulong, string> peerVersion = new Dictionary<ulong, string>();
        static readonly Dictionary<ulong, float> lastNonEmpty = new Dictionary<ulong, float>();
        static readonly HashSet<ulong> warnedSilent = new HashSet<ulong>();
        static int sendFails;
        static float sendFailLogAt;
        static bool protoWarned;

        /// <summary>참가자 PC: 방장 PC 의 모드와 연결됨 (다른 스레드에서도 읽음)</summary>
        public static volatile bool HostLinked;
        /// <summary>조작판·화면 표시용 상태 문구</summary>
        public static volatile string Status = "";

        static void Log(string s) => Plugin.Log.LogInfo("[ChaosDonation] " + s);

        static bool Init()
        {
            if (tried) return ready;
            tried = true;
            try
            {
                var tMsgs = AccessTools.TypeByName("Steamworks.SteamNetworkingMessages");
                tIdent = AccessTools.TypeByName("Steamworks.SteamNetworkingIdentity");
                var tMsg = AccessTools.TypeByName("Steamworks.SteamNetworkingMessage_t");
                if (tMsgs == null || tIdent == null || tMsg == null)
                {
                    Plugin.Log.LogWarning("[ChaosDonation] Steam 통신 클래스를 못 찾음 → 다른 PC 와 모드 통신 불가 (진상 표시·효과 전달 안 됨)");
                    return false;
                }
                mSend = AccessTools.Method(tMsgs, "SendMessageToUser");
                mRecv = AccessTools.Method(tMsgs, "ReceiveMessagesOnChannel");
                mSetId = AccessTools.Method(tIdent, "SetSteamID64", new[] { typeof(ulong) });
                mGetId = AccessTools.Method(tIdent, "GetSteamID64", Type.EmptyTypes);
                mFromPtr = AccessTools.Method(tMsg, "FromIntPtr", new[] { typeof(IntPtr) });
                mRelease = AccessTools.Method(tMsg, "Release", new[] { typeof(IntPtr) });
                fPeer = AccessTools.Field(tMsg, "m_identityPeer");
                fSize = AccessTools.Field(tMsg, "m_cbSize");
                fData = AccessTools.Field(tMsg, "m_pData");
                ready = mSend != null && mRecv != null && mSetId != null && mGetId != null && mFromPtr != null
                        && mRelease != null && fPeer != null && fSize != null && fData != null;
                if (!ready) Plugin.Log.LogWarning("[ChaosDonation] Steam 통신 함수 일부를 못 찾음 → 다른 PC 와 모드 통신 불가");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("[ChaosDonation] Steam 통신 준비 실패: " + e.Message);
                ready = false;
            }
            return ready;
        }

        static void Disable(string what, Exception e)
        {
            disabledUntil = Time.unscaledTime + 30f;
            Plugin.Log.LogWarning($"[ChaosDonation] 모드 통신 {what} 오류 (30초 쉼): {e.InnerException?.Message ?? e.Message}");
        }

        public static bool IsLinked(ulong peer) =>
            peer != 0 && lastHello.TryGetValue(peer, out var t) && Time.unscaledTime - t < LinkTimeout;

        static void Reset()
        {
            lastHello.Clear(); peerVersion.Clear(); lastNonEmpty.Clear(); warnedSilent.Clear();
            HostLinked = false; Status = ""; multiSince = -1f;
        }

        /// <summary>매 프레임 (메인 스레드)</summary>
        public static void Update(Plugin plugin)
        {
            bool multi = false;
            try { multi = GameApi.Available && GameApi.InMultiplayer; } catch { }
            if (!multi) { if (multiSince >= 0f || lastHello.Count > 0) Reset(); return; }
            float now = Time.unscaledTime;
            if (multiSince < 0f) multiSince = now;
            if (now < disabledUntil || !Init()) return;

            ulong me = GameApi.LocalSteamId;
            if (me == 0) return;
            bool host = GameApi.IsHost;
            var peers = GameApi.TransportPeers();

            try { Poll(plugin, me, host, peers); }
            catch (Exception e) { Disable("받기", e); return; }

            if (now >= nextHello)
            {
                nextHello = now + 3f;
                foreach (var p in peers) SendHello(p);
                CheckSilentPeers(host, peers, now);
            }

            HostLinked = !host && IsLinked(GameApi.HostSteamId);

            if (now >= nextProxies)
            {
                nextProxies = now + (NetGuard.Congested ? 0.25f : 0.125f); // 초당 8번 (통신이 밀리면 4번)
                try { SendProxies(plugin, me, host, peers, now); }
                catch (Exception e) { Disable("진상 위치 보내기", e); return; }
            }

            if (now >= nextStatus) { nextStatus = now + 1f; UpdateStatus(host, peers); } // 닉네임 찾기가 무거워서 1초마다
        }

        static string NameOf(ulong peer)
        {
            var n = GameApi.RemotePlayerName(peer);
            return string.IsNullOrEmpty(n) ? peer.ToString() : n;
        }

        static void UpdateStatus(bool host, List<ulong> peers)
        {
            string s;
            if (host)
            {
                if (peers.Count == 0) s = "모드 통신: 참가자 없음";
                else
                {
                    var parts = new List<string>();
                    foreach (var p in peers)
                        parts.Add(IsLinked(p) ? $"{NameOf(p)} 연결됨(v{peerVersion[p]})" : $"{NameOf(p)} 응답 없음");
                    s = "모드 통신: " + string.Join(", ", parts);
                }
            }
            else
            {
                ulong h = GameApi.HostSteamId;
                s = IsLinked(h) ? $"모드 통신: 방장 PC 연결됨(v{peerVersion[h]})" : "모드 통신: 방장 PC 응답 없음";
            }
            Status = s;
        }

        static void CheckSilentPeers(bool host, List<ulong> peers, float now)
        {
            if (now - multiSince < 20f) return;
            foreach (var p in peers)
            {
                if (IsLinked(p) || warnedSilent.Contains(p)) continue;
                warnedSilent.Add(p);
                Plugin.Log.LogWarning(host
                    ? $"[ChaosDonation] 참가자 {NameOf(p)} PC 의 모드가 응답하지 않음 → 그 PC 에는 진상·로봇이 안 보이고 효과 전달도 안 됨 (참가자도 0.9.2 이상 설치 필요)"
                    : "[ChaosDonation] 방장 PC 의 모드가 응답하지 않음 → 진상·로봇이 안 보이고, 내 매장 효과는 방장 PC 가 내 채널을 듣고 있어야만 실행됨 (방장도 0.9.2 이상 설치 필요)");
            }
        }

        // ================= 보내기 =================

        static byte[] Build(byte type, Action<BinaryWriter> body)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write((byte)'C'); w.Write((byte)'D'); w.Write(Proto); w.Write(type);
                body?.Invoke(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        static bool Send(ulong to, byte[] packet, int flags)
        {
            if (to == 0 || !ready) return false;
            IntPtr ptr = IntPtr.Zero;
            try
            {
                object ident = Activator.CreateInstance(tIdent);
                mSetId.Invoke(ident, new object[] { to }); // 상자에 든 구조체를 그대로 고침
                ptr = Marshal.AllocHGlobal(packet.Length);
                Marshal.Copy(packet, 0, ptr, packet.Length);
                var res = mSend.Invoke(null, new object[] { ident, ptr, (uint)packet.Length, flags, Channel });
                bool ok = Convert.ToInt32(res) == 1; // k_EResultOK
                if (!ok)
                {
                    sendFails++;
                    if (Time.unscaledTime >= sendFailLogAt)
                    {
                        sendFailLogAt = Time.unscaledTime + 30f;
                        Plugin.Log.LogWarning($"[ChaosDonation] 모드 통신 보내기 실패: {res} (누적 {sendFails}번)");
                    }
                }
                return ok;
            }
            catch (Exception e) { Disable("보내기", e); return false; }
            finally { if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr); }
        }

        static void SendHello(ulong to) =>
            Send(to, Build(MsgHello, w => w.Write(Plugin.PluginVersion)), FlagReliable);

        static void SendProxies(Plugin plugin, ulong me, bool host, List<ulong> peers, float now)
        {
            var local = plugin.Effects.LocalProxies(me);
            foreach (var peer in peers)
            {
                if (!IsLinked(peer)) continue; // 모드 없는 PC 에는 안 보냄
                var list = new List<ProxyState>(local);
                if (host) plugin.Effects.AddRelayedProxies(list, peer); // 다른 참가자 PC 의 소매치기 등도 전달
                if (list.Count > 0) lastNonEmpty[peer] = now;
                else if (!lastNonEmpty.TryGetValue(peer, out var t) || now - t > 1f) continue; // 다 끝났다고 1초 동안만 알림
                if (list.Count > 64) list.RemoveRange(64, list.Count - 64);
                Send(peer, Build(MsgProxies, w =>
                {
                    w.Write((ushort)list.Count);
                    foreach (var e in list)
                    {
                        w.Write(e.Owner); w.Write(e.Id); w.Write(e.Kind);
                        if (e.Kind == 1)
                        {
                            w.Write(e.Name ?? "");
                            w.Write(e.Shirt.r); w.Write(e.Shirt.g); w.Write(e.Shirt.b);
                            w.Write(e.Thief);
                        }
                        w.Write(e.Pos.x); w.Write(e.Pos.y); w.Write(e.Pos.z);
                        w.Write((ushort)(Mathf.Repeat(e.RotY, 360f) / 360f * 65535f));
                    }
                }), FlagUnreliable);
            }
        }

        /// <summary>효과 실행 요청 보내기 (참가자→방장: 매장 효과, 방장→참가자: 개인 효과 테스트). 메인 스레드에서.</summary>
        public static bool SendEffect(ulong to, EffectRequest r, string key, string summary)
        {
            if (!ready || !IsLinked(to)) return false;
            return Send(to, Build(MsgEffect, w =>
            {
                w.Write(r.id ?? ""); w.Write(r.duration); w.Write(r.count);
                w.Write(r.user ?? ""); w.Write(r.message ?? "");
                w.Write(key ?? ""); w.Write(summary ?? "");
            }), FlagReliable);
        }

        // ================= 받기 =================

        static void Poll(Plugin plugin, ulong me, bool host, List<ulong> peers)
        {
            for (int round = 0; round < 4; round++)
            {
                Array.Clear(recvBuf, 0, recvBuf.Length);
                int n = (int)mRecv.Invoke(null, new object[] { Channel, recvBuf, recvBuf.Length });
                if (n <= 0) return;
                n = Math.Min(n, recvBuf.Length);
                for (int i = 0; i < n; i++)
                {
                    var ptr = recvBuf[i];
                    recvBuf[i] = IntPtr.Zero;
                    if (ptr == IntPtr.Zero) continue;
                    try { Handle(plugin, ptr, me, host, peers); }
                    catch (Exception e) { Plugin.Log.LogWarning("[ChaosDonation] 모드 통신 받은 내용 처리 실패: " + (e.InnerException?.Message ?? e.Message)); }
                    finally { try { mRelease.Invoke(null, new object[] { ptr }); } catch { } }
                }
                if (n < recvBuf.Length) return;
            }
        }

        static void Handle(Plugin plugin, IntPtr ptr, ulong me, bool host, List<ulong> peers)
        {
            object msg = mFromPtr.Invoke(null, new object[] { ptr });
            ulong from = (ulong)mGetId.Invoke(fPeer.GetValue(msg), null);
            int size = (int)fSize.GetValue(msg);
            var data = (IntPtr)fData.GetValue(msg);
            if (from == 0 || from == me || size < 4 || size > 65536 || data == IntPtr.Zero) return;
            if (!peers.Contains(from)) return; // 게임이 허락한 같은 방 사람만
            var buf = new byte[size];
            Marshal.Copy(data, buf, 0, size);
            using (var r = new BinaryReader(new MemoryStream(buf), Encoding.UTF8))
            {
                if (r.ReadByte() != (byte)'C' || r.ReadByte() != (byte)'D') return;
                byte proto = r.ReadByte(), type = r.ReadByte();
                if (proto != Proto)
                {
                    if (!protoWarned) { protoWarned = true; Plugin.Log.LogWarning("[ChaosDonation] 상대 PC 모드 버전이 달라 통신 못 함 → 모두 같은 버전으로 맞춰 주세요"); }
                    return;
                }
                float now = Time.unscaledTime;
                switch (type)
                {
                    case MsgHello:
                    {
                        string ver = r.ReadString();
                        bool was = IsLinked(from);
                        lastHello[from] = now;
                        peerVersion[from] = ver;
                        if (!was)
                        {
                            warnedSilent.Remove(from);
                            Log($"모드 통신 연결: {(host ? "참가자 " + NameOf(from) : "방장")} PC (v{ver}) → 진상·로봇청소기가 서로 보이고 효과 전달 가능");
                            SendHello(from); // 바로 답해서 상대도 빨리 연결
                        }
                        break;
                    }
                    case MsgProxies:
                    {
                        if (!IsLinked(from)) return;
                        int count = r.ReadUInt16();
                        var list = new List<ProxyState>(count);
                        for (int i = 0; i < count; i++)
                        {
                            var e = new ProxyState { Owner = r.ReadUInt64(), Id = r.ReadUInt16(), Kind = r.ReadByte() };
                            if (e.Kind == 1)
                            {
                                e.Name = r.ReadString();
                                e.Shirt = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), 255);
                                e.Thief = r.ReadBoolean();
                            }
                            e.Pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                            e.RotY = r.ReadUInt16() / 65535f * 360f;
                            if (!host && e.Owner == 0) e.Owner = from;
                            list.Add(e);
                        }
                        // 참가자가 보낸 건 그 참가자 것만 인정 (방장만 다른 사람 것을 전달할 수 있음)
                        if (host) for (int i = 0; i < list.Count; i++) { var e = list[i]; e.Owner = from; list[i] = e; }
                        plugin.Effects.ApplyRemoteProxies(from, list, me);
                        break;
                    }
                    case MsgEffect:
                    {
                        if (!IsLinked(from)) return;
                        var req = new EffectRequest
                        {
                            id = r.ReadString(), duration = r.ReadSingle(), count = r.ReadInt32(),
                            user = r.ReadString(), message = r.ReadString(),
                        };
                        string key = r.ReadString(), summary = r.ReadString();
                        plugin.Donations.OnRemoteEffect(from, host, req, key, summary);
                        break;
                    }
                }
            }
        }
    }
}
