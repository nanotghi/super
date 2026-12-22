using System.Diagnostics;
using UnityEngine;

namespace ChaosDonation
{
    /// <summary>
    /// 렉 진단: 모드가 한 프레임에 쓴 시간과 게임 프레임 멈춤을 30초마다 로그로 요약 (눈에 띌 때만 기록).
    /// 모드 처리 시간은 작은데 게임 프레임이 멈추면 → 게임 자체(물리·통신) 부담.
    /// </summary>
    internal static class Perf
    {
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        public static long Now => Stopwatch.GetTimestamp();

        static double frameSectionMax;
        static string frameSectionName = "";
        static double sumMs, maxMs;
        static string maxWhere = "";
        static int frames, hitches;
        static double worstFrame;
        static float nextReport = 60f;

        /// <summary>이번 프레임에서 가장 오래 걸린 부분 기록</summary>
        public static void Note(string where, long t0)
        {
            double ms = (Now - t0) * MsPerTick;
            if (ms > frameSectionMax) { frameSectionMax = ms; frameSectionName = where; }
        }

        public static void EndFrame(long frameStart)
        {
            double ms = (Now - frameStart) * MsPerTick;
            sumMs += ms;
            frames++;
            if (ms > maxMs) { maxMs = ms; maxWhere = frameSectionName; }
            frameSectionMax = 0;
            frameSectionName = "";

            double dt = Time.unscaledDeltaTime * 1000.0;
            if (dt > worstFrame) worstFrame = dt;
            if (dt > 100.0) hitches++;

            float now = Time.unscaledTime;
            if (now < nextReport) return;
            nextReport = now + 30f;
            double avg = frames > 0 ? sumMs / frames : 0;
            if (maxMs >= 8 || avg >= 1 || hitches > 0)
                Plugin.Log.LogInfo($"[ChaosDonation] 성능(30초): 모드 처리 평균 {avg:0.00}ms/프레임, 최대 {maxMs:0.0}ms"
                                   + (string.IsNullOrEmpty(maxWhere) ? "" : $" ({maxWhere})")
                                   + $" · 게임 프레임 최대 {worstFrame:0}ms, 0.1초 넘게 멈춘 프레임 {hitches}번");
            sumMs = 0; maxMs = 0; maxWhere = ""; frames = 0; hitches = 0; worstFrame = 0;
        }
    }
}
