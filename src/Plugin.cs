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
        public const string PluginVersion = "0.9.6";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        internal ConfigEntry<int> Port;
        internal ConfigEntry<string> ProductTypes;
        internal ConfigEntry<string> SpeedKeywords;
        internal ConfigEntry<float> SlowFactor;
        internal ConfigEntry<KeyCode> DumpKey;
        internal ConfigEntry<KeyCode> TestMenuKey;
        internal ConfigEntry<KeyCode> PopupKey;
        internal ConfigEntry<bool> OpenPopupWhenUnset;
        internal bool TestMenuOpen;
        Vector2 testMenuScroll;
        internal ConfigEntry<bool> ShowOverlay;
        internal ConfigEntry<int> MaxPlayers;
        internal ConfigEntry<float> StoreResetBurst;
        internal ConfigEntry<int> StoreResetFlyPercent, StoreResetFlyMax;
        internal ConfigEntry<float> PosesPerSecond;
        internal ConfigEntry<int> MaxFlying;
        float nextStatusAt;
        internal ConfigEntry<float> WorldOpsPerSecond, EffectGap;
        internal ConfigEntry<bool> QueueEffects;
        internal ConfigEntry<float> OverlayY;

        // 백그라운드(HTTP) 스레드 → 메인 스레드로 넘기는 대기열
        internal readonly ConcurrentQueue<EffectRequest> Pending = new ConcurrentQueue<EffectRequest>();
        internal volatile string StatusJson = "{\"ok\":true}";
        // 후원 기록 (모든 채널) — 조작판에 보여 줌. 백그라운드 스레드에서도 씀
        readonly object feedLock = new object();
        readonly List<string> feed = new List<string>();
        internal void Feed(string text)
        {
            lock (feedLock)
            {
                feed.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
                if (feed.Count > 100) feed.RemoveAt(0);
            }
        }
        internal List<string> FeedSnapshot() { lock (feedLock) return new List<string>(feed); }

        internal readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>(); // 브라우저 조작판 → 메인 스레드

        CommandServer server;
        EffectManager effects;
        internal EffectManager Effects => effects;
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
            MaxPlayers = Config.Bind("Multiplayer", "MaxPlayers", 4,
                "멀티 최대 인원. 4 = 게임 기본. 5 로 바꾸면 5인 멀티 (모든 참가자가 같은 값이어야 입장 가능, 게임 재시작 필요)");
            WorldOpsPerSecond = Config.Bind("Multiplayer", "WorldOpsPerSecond", 20f,
                "멀티 중 후원 효과가 매장 물건을 옮기는 최대 개수(초당). 너무 크면 Steam P2P 가 끊김(TransportUnavailable). 끊기면 낮추기");
            GameApi.WorldOpsPerSecond = Mathf.Clamp(WorldOpsPerSecond.Value, 2f, 200f);
            PosesPerSecond = Config.Bind("Multiplayer", "ThrownPropPosesPerSecond", 400f,
                "방장 PC 가 날아가는 물건 위치를 참가자 1명에게 보내는 초당 최대 메시지 수 (게임 기본은 물건마다 초당 30번이라 물건이 많이 날면 끊김). 물건이 많을수록 한 물건의 갱신 간격만 늘어나고, 내려앉은 위치는 정확히 전송. 참가자 핑이 튀면 낮추기");
            NetGuard.PoseBudgetPerSecond = Mathf.Clamp(PosesPerSecond.Value, 30f, 3000f);
            MaxFlying = Config.Bind("Multiplayer", "MaxFlyingItems", 100,
                "방장 PC 에서 동시에 날아다니는 물건이 이 수를 넘으면, 내려앉을 때까지 모드가 새로 날리는 속도를 잠깐 늦춤 (멈추지는 않음)");
            NetGuard.MaxFlyingItems = Mathf.Clamp(MaxFlying.Value, 10, 2000);
            QueueEffects = Config.Bind("Effects", "QueueEffects", true,
                "후원 효과를 한 번에 하나씩 차례대로 실행 (끄면 들어오는 즉시 겹쳐서 실행)");
            EffectGap = Config.Bind("Effects", "EffectGapSeconds", 2f,
                "효과 하나가 끝나고 다음 효과가 시작될 때까지 쉬는 시간(초)");
            EffectManager.QueueEffects = QueueEffects.Value;
            EffectManager.GapSeconds = Mathf.Clamp(EffectGap.Value, 0f, 60f);
            StoreResetBurst = Config.Bind("Performance", "StoreResetBurstSeconds", 1.5f,
                "매장 초기화 때 선반 물건을 이 시간(초)에 걸쳐 나눠서 날림. 늘리면 렉이 줄고, 줄이면 더 한꺼번에 날아감");
            EffectManager.StoreResetBurstSeconds = Mathf.Clamp(StoreResetBurst.Value, 0.3f, 10f);
            StoreResetFlyPercent = Config.Bind("Effects", "StoreResetFlyPercent", 30,
                "매장 초기화: 시작하자마자 진열된 물건이 전부 '정리 안 됨'(정리 개수 0)이 되고, 그중 이 비율(%)만 하늘로 날아감. 나머지는 선반 위 제자리. 100 = 전부 날림");
            StoreResetFlyMax = Config.Bind("Effects", "StoreResetFlyMax", 300,
                "매장 초기화 때 하늘로 날릴 최대 개수 (많을수록 멀티 통신 부담)");
            ApplyResetFly();
            SlowFactor = Config.Bind("Effects", "SlowFactor", 0.5f,
                "이동속도 감소 배율 (0.5 = 절반 속도)");
            PopupKey = Config.Bind("UI", "PopupKey", KeyCode.F9,
                "조작판(설정·효과·후원 흉내)을 별도 팝업 창으로 여는 키");
            OpenPopupWhenUnset = Config.Bind("UI", "OpenPopupWhenUnset", true,
                "치지직 채널이 아직 설정 안 됐으면 게임 시작 때 조작판 팝업을 한 번 자동으로 띄움");
            TestMenuKey = Config.Bind("Debug", "TestMenuKey", KeyCode.F10,
                "게임 안 메뉴(예전 F9 메뉴)를 여닫는 키");
            if (TestMenuKey.Value == PopupKey.Value) TestMenuKey.Value = KeyCode.F10; // 예전 설정(F9) 이 남아 있으면 겹치지 않게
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
            PlayerLimit.Init(MaxPlayers.Value);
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
        void ApplyResetFly()
        {
            EffectManager.StoreResetFlyPercent = Mathf.Clamp(StoreResetFlyPercent.Value, 0, 100);
            EffectManager.StoreResetFlyMax = Mathf.Clamp(StoreResetFlyMax.Value, 0, 5000);
        }

        /// <summary>조작판에서 매장 초기화 날리기 비율 저장 (메인 스레드)</summary>
        internal void SetResetFly(int percent, int max)
        {
            StoreResetFlyPercent.Value = Mathf.Clamp(percent, 0, 100);
            StoreResetFlyMax.Value = Mathf.Clamp(max, 0, 5000);
            Config.Save();
            ApplyResetFly();
            Log.LogInfo($"[ChaosDonation] 매장 초기화 날리기: {EffectManager.StoreResetFlyPercent}% (최대 {EffectManager.StoreResetFlyMax}개)");
        }

        internal void DoUpdate()
        {
            long perfStart = Perf.Now;
            while (MainThread.TryDequeue(out var act))
            {
                try { act(); }
                catch (Exception e) { Log.LogError("[ChaosDonation] 조작판 요청 처리 오류: " + e); }
            }
            while (Pending.TryDequeue(out var req))
            {
                long t = Perf.Now;
                try
                {
                    if (req.id == "__dump") Dumper.Dump(effects.Refs);
                    else effects.Enqueue(req);
                }
                catch (Exception e)
                {
                    Log.LogError($"[ChaosDonation] 효과 '{req.id}' 실행 오류: {e}");
                }
                Perf.Note("효과 시작 " + req.id, t);
            }

            Donations.UpdateRole();
            MaybeAutoPopup();
            long tg = Perf.Now;
            try { NetGuard.Update(); } catch (Exception e) { Log.LogWarning("[ChaosDonation] 멀티 통신 확인 오류: " + e.Message); }
            Perf.Note("멀티 통신 확인", tg);
            effects.Tick();
            long tn = Perf.Now;
            try { NetSync.Update(this); } catch (Exception e) { Log.LogWarning("[ChaosDonation] 모드 통신 오류: " + e.Message); }
            Perf.Note("모드 통신", tn);
            tn = Perf.Now;
            GameApi.FlushNotify();
            Perf.Note("멀티 동기화", tn);

            if (Time.unscaledTime >= nextReloadCheck)
            {
                nextReloadCheck = Time.unscaledTime + 2f;
                Donations.ReloadIfChanged();
            }
            if (Time.unscaledTime >= nextStatusAt) // 조작판은 1초마다 읽음 → 매 프레임 만들 필요 없음
            {
                nextStatusAt = Time.unscaledTime + 0.25f;
                StatusJson = effects.StatusJson();
            }
            Perf.EndFrame(perfStart);
        }

        internal void DoGUI()
        {
            // 키 입력은 IMGUI 이벤트로 읽음 (게임이 새 Input System 만 써도 동작)
            var ev = Event.current;
            if (ev != null && ev.type == EventType.KeyDown)
            {
                if (ev.keyCode == PopupKey.Value) { OpenPopup(); ev.Use(); }
                else if (ev.keyCode == TestMenuKey.Value) { SetTestMenu(!TestMenuOpen); ev.Use(); }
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
                : $"치지직: 채널 미설정 — {PopupKey.Value} 를 눌러 조작판에서 설정하세요";
            if (!string.IsNullOrEmpty(Donations.PartnerStatus)) line += $"  /  {Donations.PartnerStatus}";
            var net = NetSync.Status;
            if (!string.IsNullOrEmpty(net)) line += "  /  " + net;
            var guard = NetGuard.StatusText;
            if (!string.IsNullOrEmpty(guard)) line += "  /  " + guard;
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
            ("2,000원 자석", 2000, ""), ("3,000원 청소 요정", 3000, ""), ("3,500원 로봇청소기", 3500, ""),
            ("5,500원 로봇청소기+", 5500, ""), ("5,000원 방해 랜덤박스 1", 5000, ""), ("10,000원 방해 랜덤박스 2", 10000, ""),
        };

        int menuTab = 1;
        string inMy = "", inRole = "auto", searchText = "", searchStatus = "";
        readonly string[] inPartner = { "", "", "", "" };
        readonly string[] inPartnerName = { "", "", "", "" };

        int FirstEmptyPartnerSlot()
        {
            for (int i = 0; i < inPartner.Length; i++) if (string.IsNullOrWhiteSpace(inPartner[i])) return i;
            return inPartner.Length - 1;
        }
        volatile List<DonationService.ChannelInfo> searchResults;

        static string Paste()
        {
            try { return GUIUtility.systemCopyBuffer ?? ""; } catch { return ""; }
        }

        void DrawSettings(float w)
        {
            var help = new GUIStyle(GUI.skin.label) { wordWrap = true, fontSize = 12 };
            help.normal.textColor = new Color(0.8f, 0.85f, 0.9f);

            if (GUILayout.Button($"조작판 팝업 창으로 열기 ({PopupKey.Value})", GUILayout.Height(28))) OpenPopup();
            GUILayout.Label($"상태: 내 채널 {Donations.MyStatus}" + (string.IsNullOrEmpty(Donations.PartnerStatus) ? "" : $" / {Donations.PartnerStatus}"));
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
                    GUILayout.Label($"{c.Name}{(c.Live ? " [방송중]" : "")}  (팔로워 {c.Followers:N0})", help, GUILayout.Width(w - 250));
                    if (GUILayout.Button("내 채널", GUILayout.Width(70))) inMy = c.Id;
                    if (GUILayout.Button("같이 하는 사람", GUILayout.Width(110))) { int k = FirstEmptyPartnerSlot(); inPartner[k] = c.Id; inPartnerName[k] = c.Name; }
                    GUILayout.EndHorizontal();
                }

            // ---- 같이 하는 사람들 ----
            GUILayout.Space(6);
            GUILayout.Label($"■ 같이 하는 사람 채널 (멀티일 때, 최대 {DonationService.MaxPartners}명)");
            GUILayout.Label("혼자 하면 비워 두세요. 모두가 '나를 뺀 나머지 사람' 채널을 넣으면 됩니다.", help);
            for (int i = 0; i < inPartner.Length; i++)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label($"{i + 1}.", GUILayout.Width(18));
                inPartner[i] = GUILayout.TextField(inPartner[i] ?? "", GUILayout.Height(24));
                inPartnerName[i] = GUILayout.TextField(inPartnerName[i] ?? "", GUILayout.Width(90), GUILayout.Height(24));
                if (GUILayout.Button("붙여넣기", GUILayout.Width(70), GUILayout.Height(24))) inPartner[i] = Paste();
                if (GUILayout.Button("×", GUILayout.Width(26), GUILayout.Height(24))) { inPartner[i] = ""; inPartnerName[i] = ""; }
                GUILayout.EndHorizontal();
                if (!string.IsNullOrWhiteSpace(inPartner[i])) ShowIdCheck(inPartner[i], help);
            }
            GUILayout.Label("왼쪽 칸: 채널 주소/ID · 오른쪽 칸: 이름(알림에 표시)", help);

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
                var partners = new List<KeyValuePair<string, string>>();
                int bad = -1;
                for (int i = 0; i < inPartner.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(inPartner[i])) continue;
                    var pid = DonationService.ExtractChannelId(inPartner[i]);
                    if (pid == null) { bad = i; break; }
                    partners.Add(new KeyValuePair<string, string>(pid, inPartnerName[i]));
                }
                if (my == null) Notice("내 채널 주소(또는 ID)를 확인해 주세요");
                else if (bad >= 0) Notice($"{bad + 1}번 같이 하는 사람 채널 주소(또는 ID)를 확인해 주세요");
                else
                {
                    try
                    {
                        Donations.SaveSettings(inRole, my, partners);
                        inMy = my;
                        FillPartnerInputs();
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

        void FillPartnerInputs()
        {
            for (int i = 0; i < inPartner.Length; i++)
            {
                var p = i < Donations.Partners.Count ? Donations.Partners[i] : null;
                inPartner[i] = p?.Id ?? "";
                inPartnerName[i] = p?.Name ?? "";
            }
        }

        float lastPopup = -10f;
        bool autoPopupDone;

        /// <summary>조작판을 브라우저 '앱 창'(주소창 없는 팝업)으로 엶. Edge → Chrome → 기본 브라우저 순</summary>
        internal void OpenPopup()
        {
            if (Time.unscaledTime - lastPopup < 1.5f) return; // 연타 방지
            lastPopup = Time.unscaledTime;
            var url = $"http://127.0.0.1:{Port.Value}/";
            Notice("조작판 창을 여는 중... (안 보이면 작업표시줄 확인)");
            System.Threading.Tasks.Task.Run(() =>
            {
                string args = $"--app={url} --window-size=1150,900 --new-window";
                foreach (var exe in new[] { "msedge", "chrome" })
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = true });
                        Log.LogInfo($"[ChaosDonation] 조작판 팝업 열기 ({exe})");
                        return;
                    }
                    catch { }
                }
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                    Log.LogInfo("[ChaosDonation] 조작판 열기 (기본 브라우저)");
                }
                catch (Exception e)
                {
                    Log.LogWarning("[ChaosDonation] 조작판 창을 못 열었어요. 브라우저에서 직접 " + url + " 를 여세요: " + e.Message);
                }
            });
        }

        /// <summary>채널이 아직 없으면 게임 시작 후 한 번 자동으로 팝업</summary>
        internal void MaybeAutoPopup()
        {
            if (autoPopupDone || Time.unscaledTime < 8f) return;
            autoPopupDone = true;
            if (OpenPopupWhenUnset.Value && !Donations.HasMyChannel) OpenPopup();
        }

        internal void SetTestMenu(bool open)
        {
            TestMenuOpen = open;
            if (open)
            {
                // 설정 칸을 현재 값으로 채움
                inMy = Donations.HasMyChannel ? Donations.MyChannelId : "";
                FillPartnerInputs();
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
        public string target; // 같이 하는 사람 채널 후원이면 그 사람 이름 (그 사람 캐릭터 근처에 적용)
    }
}
