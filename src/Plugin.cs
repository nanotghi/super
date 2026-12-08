using System;
using System.Collections.Concurrent;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace ChaosDonation
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public partial class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "kr.chaosdonation.supermarketchaos";
        public const string PluginName = "ChaosDonation";
        public const string PluginVersion = "0.3.1";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        internal ConfigEntry<int> Port;
        internal ConfigEntry<string> ProductTypes;
        internal ConfigEntry<string> SpeedKeywords;
        internal ConfigEntry<float> SlowFactor;
        internal ConfigEntry<KeyCode> DumpKey;
        internal ConfigEntry<bool> ShowOverlay;
        internal ConfigEntry<float> OverlayY;

        // 백그라운드(HTTP) 스레드 → 메인 스레드로 넘기는 대기열
        internal readonly ConcurrentQueue<EffectRequest> Pending = new ConcurrentQueue<EffectRequest>();
        internal volatile string StatusJson = "{\"ok\":true}";

        CommandServer server;
        EffectManager effects;
        internal DonationService Donations;
        float nextReloadCheck;
        GUIStyle statusStyle;
        bool legacyInputOk = true;

        void Awake()
        {
            Instance = this;
            Log = Logger;

            Port = Config.Bind("Server", "Port", 8765,
                "후원 연결 프로그램이 명령을 보내는 로컬 포트");
            ProductTypes = Config.Bind("Game", "ProductComponentNames", "",
                "상품 오브젝트에 붙은 컴포넌트 이름 (쉼표로 구분). 비워 두면 '작은 물리 물체'를 상품으로 봅니다. F8 덤프에서 찾은 이름을 넣으면 정확해집니다.");
            SpeedKeywords = Config.Bind("Game", "SpeedFieldKeywords", "speed,walk,run,sprint,move",
                "플레이어 스크립트에서 이동속도로 볼 float 변수 이름에 들어가는 단어");
            SlowFactor = Config.Bind("Effects", "SlowFactor", 0.5f,
                "이동속도 감소 배율 (0.5 = 절반 속도)");
            DumpKey = Config.Bind("Debug", "DumpKey", KeyCode.F8,
                "게임 구조를 BepInEx/ChaosDonation_dump.txt 로 저장하는 키");
            ShowOverlay = Config.Bind("UI", "ShowOverlay", true,
                "화면에 후원 알림/남은 시간 표시");
            OverlayY = Config.Bind("UI", "OverlayTop", 0.25f,
                "오버레이 세로 위치 (0 = 맨 위, 1 = 맨 아래)");

            // 씬 전환이나 게임의 정리 코드에 지워지지 않는 전용 오브젝트
            var runnerGo = new GameObject("ChaosDonationRunner");
            DontDestroyOnLoad(runnerGo);
            runnerGo.hideFlags = HideFlags.HideAndDontSave;
            runnerGo.AddComponent<Runner>().P = this;

            GameApi.Init();
            effects = new EffectManager(this);

            // 치지직 후원 연결 (예전 Node connector 역할)
            Donations = new DonationService(this);
            Donations.Load();
            Log.LogInfo("[ChaosDonation] 금액표\n" + Donations.Describe());
            Donations.Start();

            server = new CommandServer(this);
            try
            {
                server.Start(Port.Value);
                Log.LogInfo($"[ChaosDonation] 명령 서버 시작: http://127.0.0.1:{Port.Value}/");
            }
            catch (Exception e)
            {
                Log.LogError("[ChaosDonation] 명령 서버 시작 실패 (포트 사용 중?): " + e);
            }
        }

        // 게임이 BepInEx 관리 오브젝트를 지워도 계속 돌도록 별도 Runner 오브젝트가 호출
        internal void DoUpdate()
        {
            while (Pending.TryDequeue(out var req))
            {
                try
                {
                    if (req.id == "__dump") Dumper.Dump(effects.Refs);
                    else effects.Start(req);
                }
                catch (Exception e)
                {
                    Log.LogError($"[ChaosDonation] 효과 '{req.id}' 실행 오류: {e}");
                }
            }

            effects.Tick();

            if (Time.unscaledTime >= nextReloadCheck)
            {
                nextReloadCheck = Time.unscaledTime + 2f;
                Donations.ReloadIfChanged();
            }
            StatusJson = effects.StatusJson();

            if (legacyInputOk)
            {
                try
                {
                    if (Input.GetKeyDown(DumpKey.Value)) Dumper.Dump(effects.Refs);
                }
                catch (InvalidOperationException)
                {
                    legacyInputOk = false;
                    Log.LogWarning($"[ChaosDonation] 이 게임은 키 입력을 못 읽습니다. 덤프는 브라우저에서 http://127.0.0.1:{Port.Value}/dump 를 여세요.");
                }
            }
        }

        internal void DoGUI()
        {
            if (!ShowOverlay.Value) return;
            effects.DrawOverlay(OverlayY.Value);

            if (statusStyle == null)
            {
                statusStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold };
                statusStyle.normal.textColor = new Color(0.55f, 1f, 0.6f);
            }
            var line = $"치지직({Donations.RoleName}): {Donations.MyStatus}";
            if (Donations.Role == "host") line += $"  /  {Donations.PartnerName}: {Donations.PartnerStatus}";
            float y = Screen.height * Mathf.Clamp01(OverlayY.Value) - 30f;
            var old = statusStyle.normal.textColor;
            statusStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
            GUI.Label(new Rect(22, y + 2, 1200, 28), line, statusStyle);
            statusStyle.normal.textColor = old;
            GUI.Label(new Rect(20, y, 1200, 28), line, statusStyle);
        }

        // 플러그인 오브젝트가 지워져도 서버/효과는 유지 (게임 종료 시에만 정리)
        internal void Shutdown()
        {
            server?.Stop();
            Donations?.Dispose();
            effects?.StopAll();
        }
    }

    internal sealed class Runner : MonoBehaviour
    {
        internal Plugin P;
        bool loggedAlive;

        void Update()
        {
            if (P == null) return;
            if (!loggedAlive) { loggedAlive = true; Plugin.Log.LogInfo("[ChaosDonation] Runner 동작 시작"); }
            P.DoUpdate();
        }

        void OnGUI() { P?.DoGUI(); }
        void OnApplicationQuit() { P?.Shutdown(); }
    }

    public partial class Plugin
    {
        /// <summary>화면에 알림만 표시 (아무 스레드에서나 호출 가능)</summary>
        internal void Notice(string text)
        {
            Pending.Enqueue(new EffectRequest { id = "notice", user = "알림", message = text });
        }
    }

    [Serializable]
    public class EffectRequest
    {
        public string id;
        public float duration;
        public int count;
        public string user;
        public string message;
    }
}
