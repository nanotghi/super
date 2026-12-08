using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BepInEx;

namespace ChaosDonation
{
    /// <summary>
    /// (예전 Node connector 의 역할을 모드 안으로 옮긴 것)
    /// 치지직 후원 → 금액/키워드/랜덤박스 → 효과 → 멀티 라우팅 → EffectManager 대기열
    ///
    /// 설정 파일: BepInEx/config/ChaosDonation.json (처음 실행 시 기본값으로 생성)
    ///
    /// 2인 멀티 (각자 자기 채널로 방송)
    ///  · 방장(host) PC 는 "내 채널 + 상대 채널" 을 둘 다 듣고, 참가자(client) PC 는 "내 채널" 만 듣습니다.
    ///  · 매장 효과(흩뿌리기, 진상, 로봇, 초기화)는 항상 방장 PC 에서 실행 (게임이 방장 기준으로 물건 위치를 맞춤)
    ///  · 개인 효과(이동속도, 기름손, 가방, 소매치기, 자석)는 후원 받은 사람 PC 에서 실행
    ///  · 다른 PC 에서 실행되는 효과는 알림(notice)만 표시. 포트포워딩 불필요.
    /// </summary>
    internal sealed class DonationService : IDisposable
    {
        public const string FileName = "ChaosDonation.json";

        // 매장 전체에 영향을 주는 효과 → 멀티에서는 방장 PC 에서만 실행
        public static readonly HashSet<string> WorldEffects = new HashSet<string>
        {
            "prank", "villain_pro", "villain", "chaos", "chaos_plus",
            "store_reset", "robot_vacuum", "robot_vacuum_plus", "clean_fairy",
        };

        internal sealed class Rule
        {
            public long Amount;
            public string Keyword;
            public string Effect;
            public string Label;
            public float Duration;
            public int Count;
            public double Weight = 1;
            public List<Rule> Box;
        }

        private readonly Plugin _plugin;
        private readonly List<ChzzkChatClient> _clients = new List<ChzzkChatClient>();
        private DateTime _loadedWrite;

        public string Role = "auto";             // 설정값: auto / solo / host / client
        public volatile string CurrentRole = "solo"; // 실제 적용 역할 (auto 면 게임 멀티 상태로 매 프레임 판단)
        public string MyChannelId = "";
        public string PartnerChannelId = "";
        public string PartnerName = "상대";
        public List<Rule> Rules = new List<Rule>();

        public volatile string MyStatus = "";
        public volatile string PartnerStatus = "";

        public static string ConfigFilePath => Path.Combine(Paths.ConfigPath, FileName);

        public DonationService(Plugin plugin)
        {
            _plugin = plugin;
        }

        // ================= 설정 =================

        public bool Load()
        {
            var path = ConfigFilePath;
            if (!File.Exists(path))
            {
                File.WriteAllText(path, DefaultConfig, new UTF8Encoding(false));
                Plugin.Log.LogWarning($"[ChaosDonation] 설정 파일을 만들었습니다: {path}  ← 치지직 채널 ID 를 넣어 주세요.");
            }

            try
            {
                var root = MiniJson.Parse(File.ReadAllText(path, Encoding.UTF8));
                Role = (MiniJson.GetString(root, "role") ?? "auto").Trim().ToLowerInvariant();
                MyChannelId = (MiniJson.GetString(root, "chzzkChannelId") ?? "").Trim();
                PartnerChannelId = (MiniJson.GetString(root, "partnerChannelId") ?? "").Trim();
                PartnerName = MiniJson.GetString(root, "partnerName") ?? "상대";

                var rules = new List<Rule>();
                if (MiniJson.Get(root, "rules") is List<object> list)
                    foreach (var o in list) rules.Add(ParseRule(o));
                Rules = rules;
                _loadedWrite = File.GetLastWriteTimeUtc(path);

                if (Role != "auto" && Role != "solo" && Role != "host" && Role != "client")
                {
                    Plugin.Log.LogError($"[ChaosDonation] role 은 \"auto\", \"solo\", \"host\", \"client\" 중 하나여야 합니다 (현재 \"{Role}\") → auto 로 동작");
                    Role = "auto";
                }
                if (Role != "auto") CurrentRole = Role;
                Plugin.Log.LogInfo($"[ChaosDonation] 설정 로드: 역할={RoleName}, 규칙 {Rules.Count}개");
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"[ChaosDonation] {FileName} 읽기 실패 (JSON 형식 확인): {e.Message}");
                return false;
            }
        }

        /// <summary>파일이 바뀌었으면 금액표만 다시 읽음 (채널/역할 변경은 게임 재시작 필요)</summary>
        public void ReloadIfChanged()
        {
            try
            {
                var path = ConfigFilePath;
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) == _loadedWrite) return;
                string mine = MyChannelId, partner = PartnerChannelId;
                if (Load())
                {
                    if (mine != MyChannelId || partner != PartnerChannelId)
                    {
                        Reconnect();
                        _plugin.Notice("치지직 채널 설정이 바뀌어 다시 연결합니다");
                    }
                    else _plugin.Notice("후원 설정을 다시 읽었습니다");
                }
                else
                {
                    _loadedWrite = File.GetLastWriteTimeUtc(path); // 오류난 파일을 계속 다시 읽지 않도록
                }
            }
            catch { /* 저장 중일 수 있음 */ }
        }

        private static Rule ParseRule(object o)
        {
            var r = new Rule
            {
                Amount = MiniJson.GetLong(o, "amount"),
                Keyword = MiniJson.GetString(o, "keyword"),
                Effect = MiniJson.GetString(o, "effect"),
                Label = MiniJson.GetString(o, "label"),
                Duration = (float)MiniJson.GetLong(o, "duration"),
                Count = (int)MiniJson.GetLong(o, "count"),
            };
            if (MiniJson.Get(o, "weight") is double w) r.Weight = w;
            if (MiniJson.Get(o, "box") is List<object> box)
                r.Box = box.Select(ParseRule).ToList();
            if (string.IsNullOrEmpty(r.Label))
                r.Label = r.Effect != null && EffectManager.Labels.TryGetValue(r.Effect, out var l) ? l : (r.Effect ?? "랜덤박스");
            return r;
        }

        public string RoleName
        {
            get
            {
                var r = CurrentRole;
                var n = r == "host" ? "방장" : r == "client" ? "참가자" : "혼자 플레이";
                return Role == "auto" ? n + "·자동" : n;
            }
        }

        /// <summary>메인 스레드에서 매 프레임 호출: role=auto 면 게임의 멀티 상태로 역할 결정</summary>
        public void UpdateRole()
        {
            if (Role != "auto") { CurrentRole = Role; return; }
            string r = "solo";
            try
            {
                if (GameApi.Available)
                {
                    if (GameApi.IsHost) r = "host";
                    else if (GameApi.IsClient) r = "client";
                }
            }
            catch { }
            if (r != CurrentRole)
            {
                Plugin.Log.LogInfo($"[ChaosDonation] 역할 자동 변경: {CurrentRole} → {r}");
                CurrentRole = r;
            }
        }

        public bool HasMyChannel => !IsBlank(MyChannelId);

        /// <summary>채널 주소/ID 아무거나 넣으면 32자리 채널 ID 만 뽑아냄 (없으면 null)</summary>
        public static string ExtractChannelId(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            var m = Regex.Match(input, "[0-9a-fA-F]{32}");
            return m.Success ? m.Value.ToLowerInvariant() : null;
        }

        /// <summary>연결 끊고 현재 설정으로 다시 연결</summary>
        public void Reconnect()
        {
            Dispose();
            MyStatus = "";
            PartnerStatus = "";
            Start();
        }

        /// <summary>게임 안 설정 화면에서 저장: 파일의 해당 항목만 바꿔 금액표 등은 그대로 둠</summary>
        public void SaveSettings(string role, string myId, string partnerId, string partnerName)
        {
            var path = ConfigFilePath;
            var text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : DefaultConfig;
            text = SetJsonString(text, "role", role);
            text = SetJsonString(text, "chzzkChannelId", string.IsNullOrEmpty(myId) ? "여기에_내_치지직_채널ID" : myId);
            text = SetJsonString(text, "partnerChannelId", string.IsNullOrEmpty(partnerId) ? "" : partnerId);
            text = SetJsonString(text, "partnerName", string.IsNullOrWhiteSpace(partnerName) ? "상대" : partnerName.Trim());
            File.WriteAllText(path, text, new UTF8Encoding(false));
            Load();
            Reconnect();
            Plugin.Log.LogInfo($"[ChaosDonation] 설정 저장: 역할={role}, 내 채널={myId}, 상대 채널={partnerId}");
        }

        static string SetJsonString(string json, string key, string value)
        {
            var esc = MiniJson.Escape(value ?? "");
            var re = new Regex("(\"" + Regex.Escape(key) + "\"\\s*:\\s*)\"(?:[^\"\\\\]|\\\\.)*\"");
            if (re.IsMatch(json)) return re.Replace(json, m => m.Groups[1].Value + "\"" + esc + "\"", 1);
            int brace = json.IndexOf('{');
            return json.Insert(brace + 1, $"\n  \"{key}\": \"{esc}\",");
        }

        internal sealed class ChannelInfo { public string Id, Name; public long Followers; public bool Live; }

        /// <summary>치지직 채널 이름으로 검색 (백그라운드 스레드)</summary>
        public static async Task<List<ChannelInfo>> SearchChannels(string keyword)
        {
            var result = new List<ChannelInfo>();
            using var http = new HttpClient();
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChzzkChatClient.UserAgent);
            http.Timeout = TimeSpan.FromSeconds(10);
            var json = await http.GetStringAsync(
                "https://api.chzzk.naver.com/service/v1/search/channels?keyword=" + Uri.EscapeDataString(keyword) + "&offset=0&size=8").ConfigureAwait(false);
            var data = MiniJson.Get(MiniJson.Get(MiniJson.Parse(json), "content"), "data") as List<object>;
            if (data == null) return result;
            foreach (var item in data)
            {
                var ch = MiniJson.Get(item, "channel") ?? item;
                var id = MiniJson.GetString(ch, "channelId");
                if (string.IsNullOrEmpty(id)) continue;
                result.Add(new ChannelInfo
                {
                    Id = id,
                    Name = MiniJson.GetString(ch, "channelName") ?? id,
                    Followers = MiniJson.GetLong(ch, "followerCount"),
                    Live = MiniJson.Get(ch, "openLive") is bool b && b,
                });
            }
            return result;
        }

        private static bool IsBlank(string id) => string.IsNullOrWhiteSpace(id) || id.Contains("여기에");

        // ================= 치지직 연결 =================

        public void Start()
        {
            if (IsBlank(MyChannelId))
            {
                MyStatus = "채널 ID 미설정";
                Plugin.Log.LogWarning($"[ChaosDonation] {ConfigFilePath} 의 chzzkChannelId 에 내 치지직 채널 ID 를 넣어 주세요. (chzzk.naver.com/ 뒤 32자리)");
                return;
            }
            Listen(MyChannelId, false);

            // 상대 채널: 방장이면 매장 효과 실행, 참가자/혼자면 알림(자막)만
            if (!IsBlank(PartnerChannelId)) Listen(PartnerChannelId, true);
            else if (Role == "host")
                Plugin.Log.LogWarning("[ChaosDonation] 방장은 상대 치지직 채널도 넣어야 상대 채널 후원을 받을 수 있습니다.");
        }

        private void Listen(string channelId, bool partner)
        {
            var title = partner ? $"{PartnerName} 채널" : "내 채널";
            var client = new ChzzkChatClient(channelId);
            client.Log += msg => Plugin.Log.LogInfo($"[ChaosDonation] {title}: {msg}");
            client.StatusChanged += s =>
            {
                if (partner) PartnerStatus = s; else MyStatus = s;
            };
            client.DonationReceived += d =>
            {
                try { OnDonation(d, partner); }
                catch (Exception e) { Plugin.Log.LogError("[ChaosDonation] 후원 처리 오류: " + e); }
            };
            client.Start();
            _clients.Add(client);
        }

        public void Dispose()
        {
            foreach (var c in _clients) c.Dispose();
            _clients.Clear();
        }

        // ================= 금액/키워드 → 효과 =================
        // 1) 후원 메시지에 키워드(!기름손 등)가 있고 금액이 그 효과 가격 이상이면 그 효과 (여러 개면 비싼 것)
        // 2) 아니면 금액이 정확히 같은 효과

        public Rule PickRule(long amount, string text)
        {
            var t = (text ?? "").ToLowerInvariant();
            var byKeyword = Rules
                .Where(r => !string.IsNullOrEmpty(r.Keyword) && t.Contains(r.Keyword.ToLowerInvariant()) && amount >= r.Amount)
                .OrderByDescending(r => r.Amount)
                .FirstOrDefault();
            return byKeyword ?? Rules.FirstOrDefault(r => r.Amount == amount);
        }

        /// <summary>같은 후원이면 두 PC 에서 같은 숫자가 나오는 난수 [0,1)</summary>
        public static double SeededRandom(string seedText)
        {
            unchecked
            {
                uint h = 1779033703u ^ (uint)seedText.Length;
                foreach (char c in seedText)
                {
                    h = (h ^ c) * 3432918353u;
                    h = (h << 13) | (h >> 19);
                }
                // mulberry32
                uint a = h + 0x6D2B79F5u;
                uint t = (a ^ (a >> 15)) * (1u | a);
                t = (t + (t ^ (t >> 7)) * (61u | t)) ^ t;
                return (t ^ (t >> 14)) / 4294967296.0;
            }
        }

        /// <summary>랜덤박스: weight(확률 비중)대로 하나 뽑기</summary>
        public static Rule OpenBox(Rule box, string seed)
        {
            var items = box.Box.Where(b => b.Weight > 0).ToList();
            if (items.Count == 0) return null;
            double total = items.Sum(b => b.Weight);
            double r = (seed != null ? SeededRandom(seed) : new Random().NextDouble()) * total;
            foreach (var b in items)
            {
                r -= b.Weight;
                if (r < 0) return b;
            }
            return items[items.Count - 1];
        }

        /// <summary>백그라운드 스레드에서 호출될 수 있음 (Unity API 사용 안 함)</summary>
        public void OnDonation(Donation d, bool partner)
        {
            var who = partner ? $"[{PartnerName} 채널] " : "";
            Plugin.Log.LogInfo($"[ChaosDonation] 💰 {who}{d.Nickname}  {d.Amount:N0}원  \"{d.Message}\"");

            var rule = PickRule(d.Amount, d.Message);
            if (rule == null)
            {
                Plugin.Log.LogInfo("[ChaosDonation]    (해당 금액/키워드 효과 없음)");
                _plugin.Notice($"{who}{d.Nickname}님 {d.Amount:N0}원 후원 감사합니다!");
                return;
            }

            if (rule.Box != null)
            {
                // 두 PC 가 같은 후원을 받으면 같은 값 → 랜덤박스 결과 일치
                var seed = d.IsTest ? null : $"{d.ChannelId}|{d.MsgTime}|{d.Uid ?? d.Nickname}|{d.Amount}|{d.Message}";
                var boxName = rule.Label;
                rule = OpenBox(rule, seed);
                if (rule == null) return;
                Plugin.Log.LogInfo($"[ChaosDonation]    🎁 {boxName} 개봉! → {rule.Label}");
            }
            if (string.IsNullOrEmpty(rule.Effect)) return;

            Plugin.Log.LogInfo($"[ChaosDonation]    → {rule.Label} ({rule.Effect})");
            bool isWorld = WorldEffects.Contains(rule.Effect);

            switch (CurrentRole)
            {
                case "host":
                    if (!partner) { Send(rule, d.Nickname, d.Message); return; }
                    // 상대 채널 후원: 매장 효과만 여기서 실행 (개인 효과는 상대 PC 가 실행)
                    if (isWorld) { Send(rule, $"{d.Nickname}@{PartnerName}", d.Message); return; }
                    Plugin.Log.LogInfo("[ChaosDonation]    ↪ 상대 캐릭터 효과 — 상대 PC 에서 실행됨");
                    SendNotice($"{rule.Label} ({PartnerName}에게)", d.Nickname);
                    return;

                case "client":
                    if (partner)
                    {
                        // 방장 채널 후원: 효과는 방장 PC 가 실행, 여기는 알림만
                        SendNotice(isWorld ? rule.Label : $"{rule.Label} ({PartnerName}에게)", $"{d.Nickname}@{PartnerName}");
                        return;
                    }
                    if (!isWorld) { Send(rule, d.Nickname, d.Message); return; }
                    Plugin.Log.LogInfo("[ChaosDonation]    ↪ 매장 효과 — 방장 PC 에서 실행됨");
                    SendNotice(rule.Label, d.Nickname);
                    return;

                default:
                    if (partner)
                    {
                        // 멀티가 아닐 때 상대 채널 후원: 알림만
                        SendNotice(rule.Label + $" ({PartnerName} 채널)", d.Nickname);
                        return;
                    }
                    Send(rule, d.Nickname, d.Message);
                    return;
            }
        }

        private void Send(Rule rule, string user, string message)
        {
            _plugin.Pending.Enqueue(new EffectRequest
            {
                id = rule.Effect,
                duration = rule.Duration,
                count = rule.Count,
                user = user,
                message = message ?? "",
            });
        }

        private void SendNotice(string text, string user)
        {
            _plugin.Pending.Enqueue(new EffectRequest { id = "notice", user = user, message = text });
        }

        /// <summary>금액표 요약 (로그용)</summary>
        public string Describe()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"역할: {RoleName}");
            foreach (var r in Rules.OrderBy(r => r.Amount))
            {
                var where = r.Effect == null ? "" : WorldEffects.Contains(r.Effect) ? "매장" : "개인";
                sb.AppendLine($"  {r.Amount,6}원  {r.Keyword,-8}  {r.Label} ({r.Effect ?? "랜덤박스"}) {where}");
                if (r.Box == null) continue;
                double total = r.Box.Sum(b => b.Weight);
                foreach (var b in r.Box)
                    sb.AppendLine($"                  └ {b.Label} {(b.Weight / total * 100).ToString("0.0", CultureInfo.InvariantCulture)}%  {(WorldEffects.Contains(b.Effect ?? "") ? "매장" : "개인")}");
            }
            return sb.ToString();
        }

        // ================= 기본 설정 파일 =================

        private const string DefaultConfig = @"{
  ""role"": ""auto"",
  ""chzzkChannelId"": ""여기에_내_치지직_채널ID"",
  ""partnerChannelId"": ,
  ""partnerName"": ""상대"",
  ""rules"": [
    { ""amount"": 1000,  ""keyword"": ""!속도"",     ""effect"": ""slow"",              ""label"": ""이동속도 감소"", ""duration"": 30 },
    { ""amount"": 1500,  ""keyword"": ""!자석"",     ""effect"": ""magnet"",            ""label"": ""자석"",         ""count"": 10 },
    { ""amount"": 2000,  ""keyword"": ""!기름손"",   ""effect"": ""oil_hands"",         ""label"": ""기름손"",       ""duration"": 30 },
    { ""amount"": 2500,  ""keyword"": ""!가방"",     ""effect"": ""leaky_bag"",         ""label"": ""구멍난 가방"",  ""duration"": 30 },
    { ""amount"": 3000,  ""keyword"": ""!장난"",     ""effect"": ""prank"",             ""label"": ""나쁜 장난"",    ""count"": 20 },
    { ""amount"": 4000,  ""keyword"": ""!로봇"",     ""effect"": ""robot_vacuum"",      ""label"": ""로봇청소기"",   ""duration"": 45 },
    { ""amount"": 5000,  ""keyword"": ""!소매치기"", ""effect"": ""pickpocket"",        ""label"": ""소매치기"",     ""duration"": 45 },
    { ""amount"": 7000,  ""keyword"": ""!진상"",     ""effect"": ""villain_pro"",       ""label"": ""숙련된 진상"",  ""duration"": 30 },
    { ""amount"": 8000,  ""keyword"": ""!빌런"",     ""effect"": ""villain"",           ""label"": ""빌런"",         ""duration"": 45 },
    { ""amount"": 10000, ""keyword"": ""!로봇+"",    ""effect"": ""robot_vacuum_plus"", ""label"": ""로봇청소기+"",  ""duration"": 90 },
    { ""amount"": 15000, ""keyword"": ""!난장판"",   ""effect"": ""chaos"",             ""label"": ""진상 무리"",    ""duration"": 30 },
    { ""amount"": 30000, ""keyword"": ""!난장판+"",  ""effect"": ""chaos_plus"",        ""label"": ""진상 무리+"",   ""duration"": 45 },
    { ""amount"": 50000, ""keyword"": ""!초기화"",   ""effect"": ""store_reset"",       ""label"": ""매장 초기화"",  ""duration"": 15 },

    { ""amount"": 3333, ""keyword"": ""!방해박스"", ""label"": ""방해 랜덤박스"", ""box"": [
      { ""effect"": ""oil_hands"",   ""label"": ""기름손"",        ""weight"": 30, ""duration"": 30 },
      { ""effect"": ""slow"",        ""label"": ""이동속도 감소"", ""weight"": 30, ""duration"": 30 },
      { ""effect"": ""prank"",       ""label"": ""나쁜 장난"",     ""weight"": 25, ""count"": 20 },
      { ""effect"": ""villain"",     ""label"": ""빌런"",          ""weight"": 14, ""duration"": 45 },
      { ""effect"": ""store_reset"", ""label"": ""매장 초기화"",   ""weight"": 1,  ""duration"": 15 }
    ]},
    { ""amount"": 2222, ""keyword"": ""!도움박스"", ""label"": ""도움 랜덤박스"", ""box"": [
      { ""effect"": ""magnet"",            ""label"": ""자석"",        ""weight"": 50, ""count"": 10 },
      { ""effect"": ""robot_vacuum"",      ""label"": ""로봇청소기"",  ""weight"": 40, ""duration"": 45 },
      { ""effect"": ""robot_vacuum_plus"", ""label"": ""로봇청소기+"", ""weight"": 10, ""duration"": 90 }
    ]}
  ]
}
";
    }
}
