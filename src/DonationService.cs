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
    /// 치지직 후원 → 금액/랜덤박스 → 효과 → 멀티 라우팅 → EffectManager 대기열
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
            public string Effect;
            public string Label;
            public float Duration;
            public float DurationMax; // 0 이 아니면 Duration~DurationMax 초 사이 랜덤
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
        /// <summary>같이 하는 사람들 채널 (최대 4명 → 나 포함 5인 멀티)</summary>
        internal sealed class Partner
        {
            public string Id;
            public string Name;
            public volatile string Status = "";
        }
        public const int MaxPartners = 4;
        public List<Partner> Partners = new List<Partner>();

        // 예전 코드 호환: 첫 번째 상대
        public string PartnerChannelId => Partners.Count > 0 ? Partners[0].Id : "";
        public string PartnerName => Partners.Count > 0 ? Partners[0].Name : "상대";
        public string PartnersSignature => string.Join(",", Partners.Select(x => x.Id));
        public List<Rule> Rules = new List<Rule>();

        public volatile string MyStatus = "";
        /// <summary>상대들 연결 상태 한 줄 요약 (없으면 빈 문자열)</summary>
        public string PartnerStatus => string.Join("  /  ", Partners.Select(x => $"{x.Name}: {x.Status}"));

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
                var text = File.ReadAllText(path, Encoding.UTF8);
                var root = MiniJson.Parse(text);
                Role = (MiniJson.GetString(root, "role") ?? "auto").Trim().ToLowerInvariant();
                MyChannelId = (MiniJson.GetString(root, "chzzkChannelId") ?? "").Trim();
                var partners = new List<Partner>();
                if (MiniJson.Get(root, "partners") is List<object> plist)
                    foreach (var po in plist)
                    {
                        var pid = ExtractChannelId(MiniJson.GetString(po, "id"));
                        if (pid == null || partners.Any(x => x.Id == pid)) continue;
                        var pn = MiniJson.GetString(po, "name");
                        partners.Add(new Partner { Id = pid, Name = string.IsNullOrWhiteSpace(pn) ? $"상대{partners.Count + 1}" : pn.Trim() });
                    }
                // 예전 설정(상대 1명) 호환
                var legacy = ExtractChannelId(MiniJson.GetString(root, "partnerChannelId"));
                if (legacy != null && !partners.Any(x => x.Id == legacy))
                {
                    var ln = MiniJson.GetString(root, "partnerName");
                    partners.Insert(0, new Partner { Id = legacy, Name = string.IsNullOrWhiteSpace(ln) ? "상대" : ln.Trim() });
                }
                if (partners.Count > MaxPartners) partners = partners.Take(MaxPartners).ToList();
                Partners = partners;

                var modes = new Dictionary<string, string>();
                if (MiniJson.Get(root, "effectModes") is Dictionary<string, object> md)
                    foreach (var kv in md)
                        if (kv.Value is string mv && ValidMode(mv.Trim().ToLowerInvariant())) modes[kv.Key.Trim().ToLowerInvariant()] = mv.Trim().ToLowerInvariant();
                EffectModes = modes;

                var rules = new List<Rule>();
                if (MiniJson.Get(root, "rules") is List<object> list)
                    foreach (var o in list) rules.Add(ParseRule(o));
                Rules = rules;
                _loadedWrite = File.GetLastWriteTimeUtc(path);
                if (text.Contains("\"keyword\"")) StripKeywords(path, text);

                // 예전(v0.5 이하) 기본 금액표를 손대지 않고 쓰고 있으면 새 기본 금액표로 자동 교체 (채널·역할 유지, .bak 보관)
                if (IsOldDefaultRules(rules) && !_migrating)
                {
                    _migrating = true;
                    try
                    {
                        if (ResetRulesToDefault(out var merr)) { Plugin.Log.LogInfo("[ChaosDonation] 예전 기본 금액표 → 새 기본 금액표로 자동 교체"); return true; }
                        Plugin.Log.LogWarning("[ChaosDonation] 금액표 자동 교체 실패: " + merr);
                    }
                    finally { _migrating = false; }
                }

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

        // v0.9.3: 키워드 기능 없앰 → 예전 설정 파일에 남은 "keyword" 항목을 지움 (헷갈리지 않게)
        static readonly Regex KeywordPair = new Regex("\"keyword\"\\s*:\\s*(?:\"(?:[^\"\\\\]|\\\\.)*\"|null)\\s*,\\s*");
        static readonly Regex KeywordPairLast = new Regex(",\\s*\"keyword\"\\s*:\\s*(?:\"(?:[^\"\\\\]|\\\\.)*\"|null)");

        void StripKeywords(string path, string text)
        {
            try
            {
                var t = KeywordPairLast.Replace(KeywordPair.Replace(text, ""), "");
                if (t == text) return;
                MiniJson.Parse(t); // 형식이 깨지면 손대지 않음 (Parse 가 예외)
                File.WriteAllText(path, t, new UTF8Encoding(false));
                _loadedWrite = File.GetLastWriteTimeUtc(path);
                Plugin.Log.LogInfo("[ChaosDonation] 금액표에서 키워드 항목을 지웠어요 → 이제 금액이 정확히 맞을 때만 효과");
            }
            catch (Exception e) { Plugin.Log.LogWarning("[ChaosDonation] 키워드 항목 정리 건너뜀: " + e.Message); }
        }

        /// <summary>파일이 바뀌었으면 금액표만 다시 읽음 (채널/역할 변경은 게임 재시작 필요)</summary>
        public void ReloadIfChanged()
        {
            try
            {
                var path = ConfigFilePath;
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) == _loadedWrite) return;
                string mine = MyChannelId, partner = PartnersSignature;
                if (Load())
                {
                    if (mine != MyChannelId || partner != PartnersSignature)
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
                Effect = MiniJson.GetString(o, "effect"),
                Label = MiniJson.GetString(o, "label"),
                Duration = (float)MiniJson.GetLong(o, "duration"),
                DurationMax = (float)MiniJson.GetLong(o, "durationMax"),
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
        bool roleMismatchWarned;
        public void UpdateRole()
        {
            // 게임이 실제로 방장/참가자라고 알려 주면 그걸 따름 (설정에서 역할을 잘못 고정해 둬도 매장 효과가 사라지지 않게)
            string game = null;
            try
            {
                if (GameApi.Available)
                {
                    if (GameApi.IsHost) game = "host";
                    else if (GameApi.IsClient) game = "client";
                }
            }
            catch { }
            string r = game ?? (Role != "auto" ? Role : "solo");
            if (game != null && Role != "auto" && Role != game && !roleMismatchWarned)
            {
                roleMismatchWarned = true;
                Plugin.Log.LogWarning($"[ChaosDonation] 설정 역할은 {Role} 인데 게임에선 {game} → 게임 기준으로 동작");
            }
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
            Start();
        }

        /// <summary>게임 안 설정 화면에서 저장: 파일의 해당 항목만 바꿔 금액표 등은 그대로 둠</summary>
        public void SaveSettings(string role, string myId, IList<KeyValuePair<string, string>> partners)
        {
            var path = ConfigFilePath;
            var text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : DefaultConfig;
            text = SetJsonString(text, "role", role);
            text = SetJsonString(text, "chzzkChannelId", string.IsNullOrEmpty(myId) ? "여기에_내_치지직_채널ID" : myId);
            // 예전 단일 상대 항목은 비우고 partners 목록으로 저장
            text = SetJsonString(text, "partnerChannelId", "");
            text = SetJsonString(text, "partnerName", "");
            var arr = new StringBuilder("[");
            int n = 0;
            foreach (var kv in partners)
            {
                if (string.IsNullOrEmpty(kv.Key) || n >= MaxPartners) continue;
                if (n++ > 0) arr.Append(", ");
                var name = string.IsNullOrWhiteSpace(kv.Value) ? $"상대{n}" : kv.Value.Trim();
                arr.Append("{ \"id\": \"").Append(MiniJson.Escape(kv.Key)).Append("\", \"name\": \"").Append(MiniJson.Escape(name)).Append("\" }");
            }
            arr.Append(']');
            var reArr = new Regex("\"partners\"\\s*:\\s*\\[[^\\]]*\\]");
            if (reArr.IsMatch(text)) text = reArr.Replace(text, m => "\"partners\": " + arr, 1);
            else text = text.Insert(text.IndexOf('{') + 1, "\n  \"partners\": " + arr + ",");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            Load();
            Reconnect();
            Plugin.Log.LogInfo($"[ChaosDonation] 설정 저장: 역할={role}, 내 채널={myId}, 같이 하는 사람 {Partners.Count}명");
        }

        /// <summary>금액표(rules)만 모드 기본값으로 바꿈. 채널·역할 설정은 그대로</summary>
        public bool ResetRulesToDefault(out string error)
        {
            error = null;
            try
            {
                var path = ConfigFilePath;
                var text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : DefaultConfig;
                int a = text.IndexOf("\"rules\"", StringComparison.Ordinal);
                int z = text.LastIndexOf('}');
                int da = DefaultConfig.IndexOf("\"rules\"", StringComparison.Ordinal);
                int dz = DefaultConfig.LastIndexOf('}');
                if (a < 0 || z < a) { error = "설정 파일에서 rules 를 찾지 못했어요"; return false; }
                var next = text.Substring(0, a) + DefaultConfig.Substring(da, dz - da) + "}\n";
                MiniJson.Parse(next); // 깨진 JSON 이면 여기서 예외 → 저장 안 함
                var backup = path + ".bak";
                File.WriteAllText(backup, text, new UTF8Encoding(false));
                File.WriteAllText(path, next, new UTF8Encoding(false));
                Load();
                Plugin.Log.LogInfo($"[ChaosDonation] 금액표를 기본값으로 바꿈 (이전 파일: {backup})\n{Describe()}");
                return true;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        bool _migrating;
        static readonly long[] OldDefaultAmounts = { 1000, 1500, 2000, 2222, 2500, 3000, 3333, 4000, 5000, 7000, 8000, 10000, 15000, 30000, 50000 };
        static bool IsOldDefaultRules(List<Rule> rules)
        {
            var amounts = rules.Select(r => r.Amount).OrderBy(x => x).ToArray();
            return amounts.SequenceEqual(OldDefaultAmounts);
        }

        // ================= 효과별 실행 방식 =================
        // queue = 대기열(한 번에 하나씩) · stack = 바로 적용(같은 효과면 시간 합산) · clear = 바로 적용 + 대기열 비우기
        public static readonly Dictionary<string, string> DefaultModes = new Dictionary<string, string>
        {
            ["magnet"] = "queue", ["clean_fairy"] = "queue", ["tidy_helper"] = "queue", ["autopilot"] = "queue",
            ["slow"] = "stack", ["oil_hands"] = "stack", ["leaky_bag"] = "stack", ["prank"] = "stack",
            ["pickpocket"] = "stack", ["villain"] = "stack", ["villain_pro"] = "stack",
            ["chaos"] = "stack", ["chaos_plus"] = "stack",
            ["robot_vacuum"] = "stack", ["robot_vacuum_plus"] = "stack",
            ["store_reset"] = "clear",
        };
        public static bool ValidMode(string m) => m == "queue" || m == "stack" || m == "clear";
        public Dictionary<string, string> EffectModes = new Dictionary<string, string>();

        public string ModeOf(string effectId)
        {
            if (effectId != null && EffectModes.TryGetValue(effectId, out var m)) return m;
            return effectId != null && DefaultModes.TryGetValue(effectId, out var dm) ? dm : "stack";
        }

        /// <summary>조작판에서 저장: 파일의 effectModes 만 바꿈</summary>
        public void SaveModes(Dictionary<string, string> modes)
        {
            var path = ConfigFilePath;
            var text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : DefaultConfig;
            var obj = new StringBuilder("{");
            int n = 0;
            foreach (var kv in modes)
            {
                if (!ValidMode(kv.Value)) continue;
                if (n++ > 0) obj.Append(", ");
                obj.Append('"').Append(MiniJson.Escape(kv.Key)).Append("\": \"").Append(kv.Value).Append('"');
            }
            obj.Append('}');
            var re = new Regex("\"effectModes\"\\s*:\\s*\\{[^}]*\\}");
            if (re.IsMatch(text)) text = re.Replace(text, m => "\"effectModes\": " + obj, 1);
            else text = text.Insert(text.IndexOf('{') + 1, "\n  \"effectModes\": " + obj + ",");
            MiniJson.Parse(text);
            File.WriteAllText(path, text, new UTF8Encoding(false));
            Load();
            Plugin.Log.LogInfo("[ChaosDonation] 효과 실행 방식 저장: " + string.Join(", ", EffectModes.Select(kv => kv.Key + "=" + kv.Value)));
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
            Listen(MyChannelId, null);

            // 같이 하는 사람들 채널: 방장이면 매장 효과 실행, 참가자/혼자면 알림(자막)만
            foreach (var p in Partners)
            {
                p.Status = "";
                if (p.Id != MyChannelId) Listen(p.Id, p);
            }
        }

        private void Listen(string channelId, Partner partner)
        {
            var title = partner != null ? $"{partner.Name} 채널" : "내 채널";
            var client = new ChzzkChatClient(channelId);
            client.Log += msg => Plugin.Log.LogInfo($"[ChaosDonation] {title}: {msg}");
            client.StatusChanged += st =>
            {
                if (partner != null) partner.Status = st; else MyStatus = st;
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

        // ================= 금액 → 효과 =================
        // 금액이 정확히 같은 효과만 (메시지 내용은 상관없음). 금액표에 없는 금액이면 효과 없이 감사 알림만.

        public Rule PickRule(long amount)
        {
            return Rules.FirstOrDefault(r => r.Amount == amount);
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
            OnDonation(d, partner ? 1 : 0);
        }

        /// <summary>테스트용: n 번째(1부터) 같이 하는 사람 채널 후원, 0 = 내 채널</summary>
        public void OnDonation(Donation d, int partnerIndex)
        {
            if (partnerIndex <= 0) { OnDonation(d, (Partner)null); return; }
            var p = partnerIndex <= Partners.Count ? Partners[partnerIndex - 1] : new Partner { Id = "test", Name = $"상대{partnerIndex}" };
            OnDonation(d, p);
        }

        public void OnDonation(Donation d, Partner partnerInfo)
        {
            bool partner = partnerInfo != null;
            string PartnerName = partnerInfo?.Name ?? "상대";
            var who = partner ? $"[{PartnerName} 채널] " : "";
            string owner = partner ? PartnerName : "내";
            string tag = d.IsTest ? "[테스트] " : "";
            string boxText = "";
            // 같은 후원이면 어느 PC 에서 받아도 같은 값 → 랜덤박스 결과 일치, 방장 PC 에서 두 번 실행 방지
            string dkey = d.IsTest ? null : $"{d.ChannelId}|{d.MsgTime}|{d.Uid ?? d.Nickname}|{d.Amount}|{d.Message}";
            Plugin.Log.LogInfo($"[ChaosDonation] 💰 {who}{d.Nickname}  {d.Amount:N0}원  \"{d.Message}\"");

            var rule = PickRule(d.Amount);
            void FeedResult(string where) => _plugin.Feed($"{tag}{owner} 채널 · {d.Nickname} {d.Amount:N0}원 → {boxText}{rule.Label} · {where}");
            if (rule == null)
            {
                Plugin.Log.LogInfo("[ChaosDonation]    (금액표에 없는 금액 → 효과 없음)");
                _plugin.Feed($"{tag}{owner} 채널 · {d.Nickname} {d.Amount:N0}원 → 효과 없음 (감사 알림)");
                _plugin.Notice($"{who}{d.Nickname}님 {d.Amount:N0}원 후원 감사합니다!");
                return;
            }

            if (rule.Box != null)
            {
                var boxName = rule.Label;
                rule = OpenBox(rule, dkey);
                if (rule == null) return;
                Plugin.Log.LogInfo($"[ChaosDonation]    🎁 {boxName} 개봉! → {rule.Label}");
                boxText = $"🎁{boxName} → ";
            }
            if (string.IsNullOrEmpty(rule.Effect)) return;

            Plugin.Log.LogInfo($"[ChaosDonation]    → {rule.Label} ({rule.Effect})");
            bool isWorld = WorldEffects.Contains(rule.Effect);
            string summary = $"{tag}{owner} 채널 · {d.Nickname} {d.Amount:N0}원 → {boxText}{rule.Label}";

            switch (CurrentRole)
            {
                case "host":
                    if (!partner) { FeedResult("이 PC(방장)에서 실행"); Send(rule, d.Nickname, d.Message); return; }
                    // 상대 채널 후원: 매장 효과만 여기서 실행 (개인 효과는 상대 PC 가 실행)
                    if (isWorld)
                    {
                        if (!MarkHandled(dkey)) { Plugin.Log.LogInfo("[ChaosDonation]    ↪ 참가자 PC 가 먼저 보내서 이미 실행한 후원 → 건너뜀"); return; }
                        FeedResult("이 PC(방장)에서 매장 효과 실행");
                        Send(rule, $"{d.Nickname}@{PartnerName}", d.Message, PartnerName);
                        return;
                    }
                    Plugin.Log.LogInfo("[ChaosDonation]    ↪ 상대 캐릭터 효과 — 상대 PC 에서 실행됨");
                    if (d.IsTest)
                    {
                        // 테스트: 그 사람 PC 모드와 연결돼 있으면 그 PC 로 보내서 실제로 실행
                        var treq = MakeRequest(rule, d.Nickname, d.Message);
                        _plugin.MainThread.Enqueue(() =>
                        {
                            ulong peer = GameApi.Available ? GameApi.FindRemotePeerId(PartnerName) : 0UL;
                            if (peer != 0 && NetSync.SendEffect(peer, treq, null, summary))
                            {
                                FeedResult($"{PartnerName} PC 로 보내서 {PartnerName} 캐릭터에 실행");
                                SendNotice($"{rule.Label} ({PartnerName}에게)", d.Nickname);
                                return;
                            }
                            FeedResult($"{PartnerName} 캐릭터 효과 (테스트라 {PartnerName} PC 는 모름 — {PartnerName} PC 모드와 연결 안 됨)");
                            SendNotice($"{rule.Label} ({PartnerName}에게)", d.Nickname);
                        });
                        return;
                    }
                    FeedResult($"{PartnerName} PC 에서 {PartnerName} 캐릭터에 실행");
                    SendNotice($"{rule.Label} ({PartnerName}에게)", d.Nickname);
                    return;

                case "client":
                    if (partner)
                    {
                        // 방장·다른 참가자 채널 후원: 효과는 방장 PC / 그 사람 PC 가 실행, 여기는 알림만
                        FeedResult(isWorld ? "방장 PC 에서 매장 효과 실행" : $"{PartnerName} PC 에서 {PartnerName} 캐릭터에 실행");
                        SendNotice(isWorld ? rule.Label : $"{rule.Label} ({PartnerName}에게)", $"{d.Nickname}@{PartnerName}");
                        return;
                    }
                    if (!isWorld) { FeedResult("이 PC 에서 내 캐릭터에 실행"); Send(rule, d.Nickname, d.Message); return; }
                    // 매장 효과: 방장 PC 모드와 연결돼 있으면 방장 PC 로 보내서 실행 (테스트 포함)
                    var wreq = MakeRequest(rule, d.Nickname, d.Message);
                    _plugin.MainThread.Enqueue(() =>
                    {
                        if (NetSync.HostLinked && NetSync.SendEffect(GameApi.HostSteamId, wreq, dkey, summary))
                        {
                            Plugin.Log.LogInfo("[ChaosDonation]    ↪ 매장 효과 — 방장 PC 로 보냄");
                            FeedResult("방장 PC 로 보내서 매장 효과 실행");
                            SendNotice(rule.Label, d.Nickname);
                            return;
                        }
                        Plugin.Log.LogInfo("[ChaosDonation]    ↪ 매장 효과 — 방장 PC 모드와 연결 안 됨 (방장 PC 가 이 채널을 직접 듣고 있어야 실행)");
                        if (d.IsTest)
                        {
                            FeedResult("매장 효과 — 방장 PC 모드와 연결 안 돼서 테스트 전달 못 함");
                            _plugin.Notice($"{rule.Label}: 방장 PC 모드와 연결이 안 돼서 전달 못 했어요. 방장도 v{Plugin.PluginVersion} 이상인지 확인하세요 (조작판 '모드 통신' 표시)");
                            return;
                        }
                        FeedResult("방장 PC 에서 매장 효과 실행 (방장 PC 가 내 채널을 듣고 있어야 함)");
                        SendNotice(rule.Label, d.Nickname);
                    });
                    return;

                default:
                    if (partner)
                    {
                        // 멀티가 아닐 때 상대 채널 후원: 알림만
                        FeedResult("알림만 (지금 멀티 아님)");
                        SendNotice(rule.Label + $" ({PartnerName} 채널)", d.Nickname);
                        return;
                    }
                    FeedResult("이 PC 에서 실행");
                    Send(rule, d.Nickname, d.Message);
                    return;
            }
        }

        private void Send(Rule rule, string user, string message, string target = null)
        {
            _plugin.Pending.Enqueue(MakeRequest(rule, user, message, target));
        }

        private static EffectRequest MakeRequest(Rule rule, string user, string message, string target = null)
        {
            return new EffectRequest
            {
                id = rule.Effect,
                duration = rule.DurationMax > rule.Duration && rule.Duration > 0
                    ? (float)Math.Round(rule.Duration + new Random().NextDouble() * (rule.DurationMax - rule.Duration))
                    : rule.Duration,
                count = rule.Count,
                user = user,
                message = message ?? "",
                target = target,
            };
        }

        // ---------- 방장 PC: 같은 후원 두 번 실행 방지 (내가 들은 것 + 참가자 PC 가 보낸 것) ----------
        readonly Dictionary<string, DateTime> handled = new Dictionary<string, DateTime>();

        /// <summary>처음 보는 후원이면 true (테스트는 항상 true)</summary>
        bool MarkHandled(string key)
        {
            if (string.IsNullOrEmpty(key)) return true;
            lock (handled)
            {
                var now = DateTime.UtcNow;
                if (handled.Count > 200)
                    foreach (var k in handled.Where(kv => (now - kv.Value).TotalMinutes > 30).Select(kv => kv.Key).ToList()) handled.Remove(k);
                if (handled.ContainsKey(key)) return false;
                handled[key] = now;
                return true;
            }
        }

        /// <summary>다른 PC 모드가 보낸 효과 실행 요청 (메인 스레드)</summary>
        public void OnRemoteEffect(ulong from, bool iAmHost, EffectRequest req, string key, string summary)
        {
            req.id = (req.id ?? "").Trim().ToLowerInvariant();
            if (req.id == "notice" || !EffectManager.Labels.ContainsKey(req.id)) return;
            req.duration = float.IsNaN(req.duration) ? 0f : Math.Max(0f, Math.Min(req.duration, 600f));
            req.count = Math.Max(0, Math.Min(req.count, 100));
            string who = GameApi.RemotePlayerName(from);
            bool world = WorldEffects.Contains(req.id);
            if (iAmHost)
            {
                if (string.IsNullOrEmpty(who)) who = "참가자";
                if (!world) return; // 방장은 참가자의 매장 효과만 대신 실행 (개인 효과는 그 PC 가 실행)
                if (!MarkHandled(key)) { Plugin.Log.LogInfo($"[ChaosDonation] {who} PC 가 보낸 후원은 이미 실행함 (이 PC 도 그 채널을 들음) → 건너뜀"); return; }
                Plugin.Log.LogInfo($"[ChaosDonation] {who} PC 가 보낸 매장 효과 실행: {summary}");
                _plugin.Feed($"{summary} · {who} PC 가 보내서 이 PC(방장)에서 매장 효과 실행");
                req.user = string.IsNullOrEmpty(req.user) ? who : $"{req.user}@{who}";
                req.target = "#" + from; // 청소 요정 등은 그 사람 근처에서
                _plugin.Pending.Enqueue(req);
            }
            else
            {
                if (world) return; // 참가자 PC 는 매장 효과를 실행하지 않음
                Plugin.Log.LogInfo($"[ChaosDonation] 방장 PC 가 보낸 효과 실행: {summary}");
                _plugin.Feed($"{summary} · 방장 PC 조작판에서 보내서 이 PC 에서 내 캐릭터에 실행");
                _plugin.Pending.Enqueue(req);
            }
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
                var dur = r.DurationMax > r.Duration && r.Duration > 0 ? $" {r.Duration}~{r.DurationMax}초" : "";
                sb.AppendLine($"  {r.Amount,6}원  {r.Label} ({r.Effect ?? "랜덤박스"}){dur} {where}");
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
  ""partners"": [],
  ""rules"": [
    { ""amount"": 2000,   ""effect"": ""magnet"",            ""label"": ""자석"",        ""count"": 10 },
    { ""amount"": 3000,   ""effect"": ""clean_fairy"",       ""label"": ""청소 요정"",   ""count"": 20 },
    { ""amount"": 3500,   ""effect"": ""robot_vacuum"",      ""label"": ""로봇청소기"",  ""duration"": 10, ""durationMax"": 25 },
    { ""amount"": 5500,   ""effect"": ""robot_vacuum_plus"", ""label"": ""로봇청소기+"", ""duration"": 20, ""durationMax"": 50 },
    { ""amount"": 200000, ""effect"": ""store_reset"",       ""label"": ""매장 초기화"", ""duration"": 15 },

    { ""amount"": 5000, ""label"": ""방해 랜덤박스 1"", ""box"": [
      { ""effect"": ""slow"",      ""label"": ""이동속도 감소"", ""weight"": 25, ""duration"": 30 },
      { ""effect"": ""oil_hands"", ""label"": ""기름손"",        ""weight"": 25, ""duration"": 30 },
      { ""effect"": ""leaky_bag"", ""label"": ""구멍난 가방"",   ""weight"": 25, ""duration"": 30 },
      { ""effect"": ""prank"",     ""label"": ""나쁜 장난"",     ""weight"": 25, ""count"": 20 }
    ]},
    { ""amount"": 10000, ""label"": ""방해 랜덤박스 2"", ""box"": [
      { ""effect"": ""pickpocket"",  ""label"": ""소매치기"",    ""weight"": 25, ""duration"": 45 },
      { ""effect"": ""villain_pro"", ""label"": ""숙련된 진상"", ""weight"": 25, ""duration"": 30 },
      { ""effect"": ""chaos"",       ""label"": ""진상 무리"",   ""weight"": 25, ""duration"": 30 },
      { ""effect"": ""chaos_plus"",  ""label"": ""진상 무리+"",  ""weight"": 25, ""duration"": 45 }
    ]}
  ]
}
";
    }
}
