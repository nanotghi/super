using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace ChaosDonation
{
    /// <summary>
    /// 멀티 최대 인원 늘리기 (기본 게임은 4명).
    /// 게임이 4명을 검사하는 곳:
    ///   · GameMapCatalog.TryGetMaxMultiplayerPlayers — 맵 데이터의 최대 인원 (4 넘으면 거부) → Steam 로비 인원 제한
    ///   · MultiplayerPayloadCodec.WriteRoster / TryReadRoster — 방장이 보내는 참가자 명단 (5명이면 읽기 실패)
    ///   · MultiplayerPayloadCodec.WritePlayerStats / TryReadPlayerStats — 점수·핑 표
    /// 엔딩 화면 명단과 왼쪽 위 점수판은 UI 칸이 4개라 그대로 둠 (5번째 사람은 거기에만 안 보임).
    ///
    /// ⚠ 모든 참가자가 같은 MaxPlayers 로 모드를 깔아야 합니다.
    ///   인원이 다르면 게임이 "로비 인원 제한이 맞지 않음" 으로 입장을 막습니다 (안전장치).
    /// </summary>
    internal static class PlayerLimit
    {
        public static int Max = 4;
        static int replaced;

        public static void Init(int max)
        {
            if (max <= 4) return; // 기본값: 게임 그대로
            Max = Mathf.Clamp(max, 5, 8);
            try
            {
                var h = new Harmony(Plugin.PluginGuid + ".players");

                var tCatalog = AccessTools.TypeByName("GameMapCatalog");
                var mMax = tCatalog != null ? AccessTools.Method(tCatalog, "TryGetMaxMultiplayerPlayers") : null;
                if (mMax == null) { Plugin.Log.LogWarning("[ChaosDonation] 인원 늘리기 실패: GameMapCatalog.TryGetMaxMultiplayerPlayers 없음"); return; }
                h.Patch(mMax, postfix: new HarmonyMethod(typeof(PlayerLimit), nameof(MaxPostfix)));

                var tCodec = AccessTools.TypeByName("MultiplayerPayloadCodec");
                var transpiler = new HarmonyMethod(typeof(PlayerLimit), nameof(Transpiler));
                foreach (var name in new[] { "WriteRoster", "TryReadRoster", "WritePlayerStats", "TryReadPlayerStats" })
                {
                    var m = tCodec != null ? AccessTools.Method(tCodec, name) : null;
                    if (m == null) { Plugin.Log.LogWarning("[ChaosDonation] 인원 늘리기: 함수 없음 " + name); continue; }
                    int before = replaced;
                    foreach (var target in WithLambdas(m))
                        h.Patch(target, transpiler: transpiler);
                    if (replaced == before) Plugin.Log.LogWarning($"[ChaosDonation] 인원 늘리기: {name} 에서 4명 제한을 못 찾음 (게임 업데이트?)");
                }
                Plugin.Log.LogInfo($"[ChaosDonation] 멀티 최대 인원 {Max}명으로 변경 (제한 {replaced}곳 수정). 모든 참가자가 같은 설정이어야 합니다.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("[ChaosDonation] 인원 늘리기 실패 → 게임 기본 4명: " + e);
            }
        }

        static void MaxPostfix(ref bool __result, ref int maxPlayers)
        {
            if (__result) maxPlayers = Max;
        }

        /// <summary>함수 본체 + 그 안에서 만드는 람다(delegate) 함수들</summary>
        static IEnumerable<MethodBase> WithLambdas(MethodInfo m)
        {
            yield return m;
            List<CodeInstruction> body;
            try { body = PatchProcessor.GetOriginalInstructions(m); }
            catch { yield break; }
            foreach (var ci in body)
                if (ci.opcode == OpCodes.Ldftn && ci.operand is MethodInfo lambda && lambda.DeclaringType != null
                    && (lambda.DeclaringType == m.DeclaringType || lambda.DeclaringType.DeclaringType == m.DeclaringType))
                    yield return lambda;
        }

        /// <summary>이 함수들 안의 숫자 4(= 최대 인원)를 Max 로 바꿈</summary>
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldc_I4_4)
                {
                    ci.opcode = OpCodes.Ldc_I4;
                    ci.operand = Max;
                    replaced++;
                }
                yield return ci;
            }
        }
    }
}
