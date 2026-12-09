using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
        public const string PluginVersion = "0.4.1";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        internal ConfigEntry<int> Port;
        internal ConfigEntry<string> ProductTypes;
        internal ConfigEntry<string> SpeedKeywords;
        internal ConfigEntry<float> SlowFactor;
        internal ConfigEntry<KeyCode> DumpKey;
        internal ConfigEntry<KeyCode> TestMenuKey;
        internal bool TestMenuOpen;
        Vector2 testMenuScroll;
        internal ConfigEntry<bool> ShowOverlay;
        internal ConfigEntry<float> OverlayY;

        // 백그라운드(HTTP) 스레드 → 메인 스레드로 넘기는 대기열
        internal readonly ConcurrentQueue<EffectRequest> Pending = new ConcurrentQueue<EffectRequest>();
        internal volatile string StatusJson = "{\"ok\":true}";
        internal readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>(); // 브라우저 조작판 → 메인 스레드

        CommandServer server;
        EffectManager effects;
        internal DonationService Donations;
        float nextReloadCheck;
        GUIStyle statusStyle;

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
            TestMenuKey = Config.Bind("Debug", "TestMenuKey", KeyCode.F9,
                "게임 안 테스트 메뉴를 여닫는 키 (효과/후원을 버튼으로 바로 실행)");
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
                Log.LogInfo($"[ChaosDonation] 명령 서버 시작 — 브라우저 조작판: http://127.0.0.1:{Port.Value}/");
            }
            catch (Exception e)
            {
                Log.LogError("[ChaosDonation] 명령 서버 시작 실패 (포트 사용 중?): " + e);
            }
        }

        void OnDestroy()
        {
            Log?.LogInfo("[ChaosDonation] 게임이 BepInEx 관리 오브젝트를 지움 → 별도 Runner 로 계속 동작");
        }

        // 게임이 BepInEx 관리 오브젝트를 지워도 계속 돌도록 별도 Runner 오브젝트가 호출
        internal void DoUpdate()
        {
            while (MainThread.TryDequeue(out var act))
            {
                try { act(); }
                catch (Exception e) { Log.LogError("[ChaosDonation] 조작판 요청 처리 오류: " + e); }
            }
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

            Donations.UpdateRole();
            effects.Tick();
            GameApi.FlushNotify();

            if (Time.unscaledTime >= nextReloadCheck)
            {
                nextReloadCheck = Time.unscaledTime + 2f;
                Donations.ReloadIfChanged();
            }
            StatusJson = effects.StatusJson();
        }

        internal void DoGUI()
        {
            // 키 입력은 IMGUI 이벤트로 읽음 (게임이 새 Input System 만 써도 동작)
            var ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if (ev.keyCode == TestMenuKey.Value) { SetTestMenu(!TestMenuOpen); ev.Use(); }
                else if (ev.keyCode == DumpKey.Value) { Pending.Enqueue(new EffectRequest { id = "__dump" }); ev.Use(); }
            }
            if (TestMenuOpen) DrawTestMenu();

            if (!ShowOverlay.Value) return;
            effects.DrawOverlay(OverlayY.Value);

            if (statusStyle == null)
            {
                statusStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold };
                statusStyle.normal.textColor = new Color(0.55f, 1f, 0.6f);
            }
            var line = Donations.HasMyChannel
                ? $"치지직({Donations.RoleName}): {Donations.MyStatus}"
                : $"치지직: 채널 미설정 — {TestMenuKey.Value} 또는 브라우저 http://127.0.0.1:{Port.Value} 에서 설정하세요";
            if (!string.IsNullOrEmpty(Donations.PartnerStatus)) line += $"  /  {Donations.PartnerName}: {Donations.PartnerStatus}";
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

    public partial class Plugin
    {
        static readonly (string label, long amount, string message)[] TestDonations =
        {
            ("후원 1,000원", 1000, ""), ("후원 3,000원", 3000, ""), ("후원 5,000원 !장난", 5000, "!장난"),
            ("방해 랜덤박스 3,333원", 3333, ""), ("도움 랜덤박스 2,222원", 2222, ""), ("후원 3,500원 (효과 없음)", 3500, ""),
        };

        int menuTab = 1;
        string inMy = "", inPartner = "", inPartnerName = "", inRole = "auto", searchText = "", searchStatus = "";
        volatile List<DonationService.ChannelInfo> searchResults;

        static string Paste()
        {
            try { return GUIUtility.systemCopyBuffer ?? ""; } catch { return ""; }
        }

        void DrawSettings(float w)
        {
            var help = new GUIStyle(GUI.skin.label) { wordWrap = true, fontSize = 12 };
            help.normal.textColor = new Color(0.8f, 0.85f, 0.9f);

            GUILayout.Label($"마우스가 불편하면 브라우저로: http://127.0.0.1:{Port.Value}/", help);
            GUILayout.Label($"상태: 내 채널 {Donations.MyStatus}" + (string.IsNullOrEmpty(Donations.PartnerStatus) ? "" : $" / 상대 {Donations.PartnerStatus}"));
            GUILayout.Space(6);

            // ---- 내 채널 ----
            GUILayout.Label("■ 내 치지직 채널");
            GUILayout.Label("치지직에서 내 채널 주소를 복사한 뒤 [붙여넣기] (주소 그대로 넣어도 됩니다)", help);
            GUILayout.BeginHorizontal();
            inMy = GUILayout.TextField(inMy ?? "", GUILayout.Height(26));
            if (GUILayout.Button("붙여넣기", GUILayout.Width(80), GUILayout.Height(26))) inMy = Paste();
            GUILayout.EndHorizontal();
            ShowIdCheck(inMy, help);

            // ---- 이름으로 찾기 ----
            GUILayout.Space(6);
            GUILayout.Label("■ 채널 이름으로 찾기", help);
            GUILayout.BeginHorizontal();
            searchText = GUILayout.TextField(searchText ?? "", GUILayout.Height(26));
            if (GUILayout.Button("붙여넣기", GUILayout.Width(80), GUILayout.Height(26))) searchText = Paste();
            if (GUILayout.Button("검색", GUILayout.Width(60), GUILayout.Height(26)) && !string.IsNullOrWhiteSpace(searchText))
            {
                var kw = searchText.Trim();
                searchStatus = "검색 중...";
                searchResults = null;
                System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        var r = await DonationService.SearchChannels(kw);
                        searchResults = r;
                        searchStatus = r.Count == 0 ? "검색 결과가 없어요" : "";
                    }
                    catch (Exception e) { searchStatus = "검색 실패: " + e.Message; }
                });
            }
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(searchStatus)) GUILayout.Label(searchStatus, help);
            var results = searchResults;
            if (results != null)
                foreach (var c in results)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"{c.Name}{(c.Live ? " [방송중]" : "")}  (팔로워 {c.Followers:N0})", help, GUILayout.Width(w - 200));
                    if (GUILayout.Button("내 채널", GUILayout.Width(70))) inMy = c.Id;
                    if (GUILayout.Button("상대", GUILayout.Width(60))) { inPartner = c.Id; inPartnerName = c.Name; }
                    GUILayout.EndHorizontal();
                }

            // ---- 상대 채널 ----
            GUILayout.Space(6);
            GUILayout.Label("■ 같이 하는 사람 채널 (2인 멀티일 때만)");
            GUILayout.Label("혼자 하면 비워 두세요. 두 사람 모두 서로의 채널을 넣으면 됩니다.", help);
            GUILayout.BeginHorizontal();
            inPartner = GUILayout.TextField(inPartner ?? "", GUILayout.Height(26));
            if (GUILayout.Button("붙여넣기", GUILayout.Width(80), GUILayout.Height(26))) inPartner = Paste();
            if (GUILayout.Button("지우기", GUILayout.Width(60), GUILayout.Height(26))) { inPartner = ""; inPartnerName = ""; }
            GUILayout.EndHorizontal();
            if (!string.IsNullOrWhiteSpace(inPartner)) ShowIdCheck(inPartner, help);
            GUILayout.BeginHorizontal();
            GUILayout.Label("상대 이름", GUILayout.Width(70));
            inPartnerName = GUILayout.TextField(inPartnerName ?? "", GUILayout.Height(24));
            GUILayout.EndHorizontal();

            // ---- 역할 ----
            GUILayout.Space(6);
            GUILayout.Label("■ 역할");
            var roles = new[] { "auto", "solo", "host", "client" };
            int ri = Math.Max(0, Array.IndexOf(roles, inRole));
            ri = GUILayout.Toolbar(ri, new[] { "자동(추천)", "혼자", "방장", "참가자" }, GUILayout.Height(26));
            inRole = roles[ri];
            GUILayout.Label("자동: 게임에서 방을 만들면 방장, 들어가면 참가자로 알아서 바뀝니다.  지금: " + Donations.RoleName, help);

            // ---- 저장 ----
            GUILayout.Space(10);
            if (GUILayout.Button("저장하고 연결", GUILayout.Height(38)))
            {
                var my = DonationService.ExtractChannelId(inMy);
                var partner = DonationService.ExtractChannelId(inPartner);
                if (my == null) Notice("내 채널 주소(또는 ID)를 확인해 주세요");
                else if (!string.IsNullOrWhiteSpace(inPartner) && partner == null) Notice("상대 채널 주소(또는 ID)를 확인해 주세요");
                else
                {
                    try
                    {
                        Donations.SaveSettings(inRole, my, partner ?? "", inPartnerName);
                        inMy = my; inPartner = partner ?? "";
                        Notice("치지직 설정을 저장했어요. 연결 중...");
                    }
                    catch (Exception e)
                    {
                        Log.LogError("[ChaosDonation] 설정 저장 실패: " + e);
                        Notice("설정 저장 실패 — 로그를 확인해 주세요");
                    }
                }
            }
            GUILayout.Label("방송이 꺼져 있으면 '방송 대기 중'으로 나오고, 방송을 켜면 30초 안에 자동으로 연결됩니다.", help);
        }

        static void ShowIdCheck(string input, GUIStyle help)
        {
            if (string.IsNullOrWhiteSpace(input)) return;
            var id = DonationService.ExtractChannelId(input);
            GUILayout.Label(id != null ? "○ 채널 ID 확인: " + id : "× 채널 ID(32자리)를 찾을 수 없어요", help);
        }

        internal void SetTestMenu(bool open)
        {
            TestMenuOpen = open;
            if (open)
            {
                // 설정 칸을 현재 값으로 채움
                inMy = Donations.HasMyChannel ? Donations.MyChannelId : "";
                inPartner = Donations.PartnerChannelId ?? "";
                inPartnerName = Donations.PartnerName ?? "";
                inRole = Donations.Role;
                if (!Donations.HasMyChannel) menuTab = 0;
            }
            if (!open)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
        }

        void DrawTestMenu()
        {
            float w = 540f, h = Mathf.Min(Screen.height - 80f, 820f);
            var area = new Rect(Screen.width - w - 30f, 60f, w, h);
            GUI.Box(area, "");
            GUILayout.BeginArea(new Rect(area.x + 10, area.y + 10, w - 20, h - 20));
            GUILayout.Label($"<b>ChaosDonation</b>  v{PluginVersion}   ({TestMenuKey.Value} 로 닫기)", new GUIStyle(GUI.skin.label) { richText = true, fontSize = 16 });
            menuTab = GUILayout.Toolbar(menuTab, new[] { "치지직 설정", "효과 테스트" }, GUILayout.Height(30));
            testMenuScroll = GUILayout.BeginScrollView(testMenuScroll);
            if (menuTab == 0) { DrawSettings(w); GUILayout.EndScrollView(); GUILayout.EndArea(); return; }

            GUILayout.Label("■ 효과 바로 실행 (기본 시간)");
            int col = 0;
            GUILayout.BeginHorizontal();
            foreach (var kv in EffectManager.Labels)
            {
                if (GUILayout.Button($"{kv.Value}\n<size=11>{kv.Key}</size>", new GUIStyle(GUI.skin.button) { richText = true }, GUILayout.Height(44), GUILayout.Width((w - 50) / 3f)))
                    Pending.Enqueue(new EffectRequest { id = kv.Key, user = "테스트" });
                if (++col % 3 == 0) { GUILayout.EndHorizontal(); GUILayout.BeginHorizontal(); }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(10);
            GUILayout.Label("■ 후원 흉내 (금액표·랜덤박스·멀티 라우팅 적용)");
            foreach (var t in TestDonations)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("내 채널: " + t.label, GUILayout.Height(30)))
                    Donations.OnDonation(new Donation { Nickname = "테스트", Amount = t.amount, Message = t.message, IsTest = true, ChannelId = "test" }, false);
                if (Donations.CurrentRole == "host" && GUILayout.Button("상대 채널", GUILayout.Height(30), GUILayout.Width(90)))
                    Donations.OnDonation(new Donation { Nickname = "테스트", Amount = t.amount, Message = t.message, IsTest = true, ChannelId = "test" }, true);
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(10);
            if (GUILayout.Button("게임 구조 덤프 저장 (F8)", GUILayout.Height(30)))
                Pending.Enqueue(new EffectRequest { id = "__dump" });

            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }
    }

    internal sealed class Runner : MonoBehaviour
    {
        internal Plugin P;
        bool loggedAlive;

        void Update()
        {
            // 주의: P 는 Unity 컴포넌트라 게임이 BepInEx 관리 오브젝트를 지우면 'P == null' 이 true 가 됨
            //       → C# 참조로만 검사해야 계속 동작함 (참가자 PC 에서 효과가 안 되던 원인)
            if (ReferenceEquals(P, null)) return;
            if (!loggedAlive) { loggedAlive = true; Plugin.Log.LogInfo("[ChaosDonation] Runner 동작 시작"); }
            P.DoUpdate();
        }

        void OnGUI() { if (!ReferenceEquals(P, null)) P.DoGUI(); }

        // 메뉴가 열려 있으면 게임이 커서를 잠가도 매 프레임 다시 풀어 줌
        void LateUpdate()
        {
            if (!ReferenceEquals(P, null) && P.TestMenuOpen)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }
        void OnApplicationQuit() { if (!ReferenceEquals(P, null)) P.Shutdown(); }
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
