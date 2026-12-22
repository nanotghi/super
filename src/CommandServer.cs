using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;

namespace ChaosDonation
{
    /// <summary>
    /// 127.0.0.1 에서만 받는 작은 HTTP 서버.
    ///   POST /effect   {"id":"oil_hands","duration":20,"user":"닉네임"}
    ///   GET  /effect?id=prank&count=10&user=테스트   (브라우저 테스트용)
    ///   GET  /status   현재 걸린 효과
    ///   GET  /donate?amount=3000&message=!장난[&partner=1]   후원 테스트 (금액표/랜덤박스/멀티 라우팅 포함)
    ///   GET  /dump     게임 구조 덤프 파일 생성
    /// </summary>
    internal class CommandServer
    {
        readonly Plugin plugin;
        HttpListener listener;
        Thread thread;
        volatile bool running;

        public CommandServer(Plugin p) { plugin = p; }

        public void Start(int port)
        {
            listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
            listener.Prefixes.Add("http://localhost:" + port + "/");
            listener.Start();
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "ChaosDonationServer" };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener?.Stop(); listener?.Close(); } catch { }
        }

        void Loop()
        {
            while (running)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch
                {
                    if (!running) break;
                    continue;
                }

                try { Handle(ctx); }
                catch (Exception e)
                {
                    Plugin.Log.LogError("[ChaosDonation] 요청 처리 오류: " + e);
                    Respond(ctx, 500, "{\"ok\":false}");
                }
            }
        }

        void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            string path = req.Url.AbsolutePath.TrimEnd('/').ToLowerInvariant();
            if (path != "/status" && path != "" && path != "/favicon.ico" && path != "/api/state")
                Plugin.Log.LogInfo($"[ChaosDonation] 요청 받음: {req.HttpMethod} {Uri.UnescapeDataString(req.Url.PathAndQuery)}");

            if (req.HttpMethod == "OPTIONS") { Respond(ctx, 204, ""); return; }

            if (path == "/effect")
            {
                EffectRequest r;
                if (req.HttpMethod == "POST")
                {
                    string body;
                    using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                    r = JsonUtility.FromJson<EffectRequest>(body);
                }
                else
                {
                    var q = ParseQuery(req.Url.Query);
                    r = new EffectRequest
                    {
                        id = q["id"],
                        user = q["user"] ?? "테스트",
                        message = q["message"] ?? ""
                    };
                    float.TryParse(q["duration"], NumberStyles.Float, CultureInfo.InvariantCulture, out r.duration);
                    int.TryParse(q["count"], out r.count);
                }

                if (r == null || string.IsNullOrEmpty(r.id))
                {
                    Respond(ctx, 400, "{\"ok\":false,\"error\":\"id가 필요합니다\"}");
                    return;
                }

                plugin.Pending.Enqueue(r);
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/donate")
            {
                // 후원이 들어온 것처럼 테스트: /donate?amount=3000&message=!장난&partner=1
                var q = ParseQuery(req.Url.Query);
                long.TryParse(q["amount"], out var amount);
                var d = new Donation
                {
                    Nickname = q["user"] ?? "테스트",
                    Amount = amount,
                    Message = q["message"] ?? "",
                    IsTest = true,
                    ChannelId = "test",
                };
                // partner=1..4 → n 번째 같이 하는 사람 채널 (true = 1)
                int pi = 0;
                if (q["partner"] == "true") pi = 1; else int.TryParse(q["partner"], out pi);
                plugin.Donations.OnDonation(d, pi);
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/dump")
            {
                plugin.Pending.Enqueue(new EffectRequest { id = "__dump" });
                Respond(ctx, 200, "{\"ok\":true,\"file\":\"BepInEx/ChaosDonation_dump.txt\"}");
            }
            else if (path == "" || path == "/panel")
            {
                Respond(ctx, 200, WebPanel.Html, "text/html; charset=utf-8");
            }
            else if (path == "/api/state")
            {
                Respond(ctx, 200, WebPanel.StateJson(plugin));
            }
            else if (path == "/api/search")
            {
                var q = ParseQuery(req.Url.Query)["q"];
                try
                {
                    var items = DonationService.SearchChannels(q ?? "").GetAwaiter().GetResult();
                    var sb = new StringBuilder("{\"ok\":true,\"items\":[");
                    for (int i = 0; i < items.Count; i++)
                    {
                        var c = items[i];
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"id\":\"").Append(MiniJson.Escape(c.Id)).Append("\",\"name\":\"").Append(MiniJson.Escape(c.Name))
                          .Append("\",\"followers\":").Append(c.Followers).Append(",\"live\":").Append(c.Live ? "true" : "false").Append('}');
                    }
                    sb.Append("]}");
                    Respond(ctx, 200, sb.ToString());
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning("[ChaosDonation] 채널 검색 실패: " + e.Message);
                    Respond(ctx, 200, "{\"ok\":false,\"error\":\"" + MiniJson.Escape(e.Message) + "\"}");
                }
            }
            else if (path == "/api/settings" && req.HttpMethod == "POST")
            {
                string body;
                using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                var f = ParseQuery(body);
                var my = DonationService.ExtractChannelId(f["my"]);
                var partners = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>();
                for (int i = 1; i <= DonationService.MaxPartners; i++)
                {
                    var pid = DonationService.ExtractChannelId(f["p" + i]);
                    if (pid != null) partners.Add(new System.Collections.Generic.KeyValuePair<string, string>(pid, f["n" + i] ?? ""));
                }
                var role = (f["role"] ?? "auto").ToLowerInvariant();
                if (role != "auto" && role != "solo" && role != "host" && role != "client") role = "auto";
                if (my == null) { Respond(ctx, 200, "{\"ok\":false,\"error\":\"내 채널 ID 를 확인해 주세요\"}"); return; }
                plugin.MainThread.Enqueue(() =>
                {
                    plugin.Donations.SaveSettings(role, my, partners);
                    plugin.Notice("치지직 설정을 저장했어요 (브라우저). 연결 중...");
                });
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/api/reset-rules" && req.HttpMethod == "POST")
            {
                plugin.MainThread.Enqueue(() =>
                {
                    if (plugin.Donations.ResetRulesToDefault(out var err)) plugin.Notice("금액표를 모드 기본값으로 바꿨어요");
                    else plugin.Notice("금액표 바꾸기 실패: " + err);
                });
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/api/modes" && req.HttpMethod == "POST")
            {
                string body;
                using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                var f = ParseQuery(body);
                var modes = new System.Collections.Generic.Dictionary<string, string>();
                foreach (var kv in f)
                {
                    var id = (kv.Key ?? "").Trim().ToLowerInvariant();
                    if (EffectManager.Labels.ContainsKey(id) && DonationService.ValidMode(kv.Value)) modes[id] = kv.Value.Trim().ToLowerInvariant();
                }
                plugin.MainThread.Enqueue(() =>
                {
                    try { plugin.Donations.SaveModes(modes); plugin.Notice("효과 실행 방식을 저장했어요"); }
                    catch (Exception e) { plugin.Notice("실행 방식 저장 실패: " + e.Message); }
                });
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/api/reset-fly" && req.HttpMethod == "POST")
            {
                string body;
                using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = sr.ReadToEnd();
                var f = ParseQuery(body);
                if (!int.TryParse(f["percent"], out var pct) || !int.TryParse(f["max"], out var max))
                {
                    Respond(ctx, 200, "{\"ok\":false,\"error\":\"숫자를 확인해 주세요\"}");
                    return;
                }
                plugin.MainThread.Enqueue(() =>
                {
                    plugin.SetResetFly(pct, max);
                    plugin.Notice($"매장 초기화: 진열된 물건 전부 '정리 안 됨' + 그중 {EffectManager.StoreResetFlyPercent}% (최대 {EffectManager.StoreResetFlyMax}개) 날리기로 저장");
                });
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/api/map-reset" && req.HttpMethod == "POST")
            {
                plugin.MainThread.Enqueue(() =>
                {
                    if (GameApi.MapReset(out var err)) plugin.Notice("맵 초기화를 시작했어요 (레벨·진행도 처음으로)");
                    else plugin.Notice("맵 초기화 실패: " + err);
                });
                Respond(ctx, 200, "{\"ok\":true}");
            }
            else if (path == "/status")
            {
                Respond(ctx, 200, plugin.StatusJson);
            }
            else
            {
                Respond(ctx, 404, "{\"ok\":false}");
            }
        }

        // HttpListener 의 QueryString 은 시스템 인코딩으로 풀어서 한글이 깨질 수 있음 → UTF-8 로 직접 해석
        sealed class Query : System.Collections.Generic.Dictionary<string, string>
        {
            public Query() : base(StringComparer.OrdinalIgnoreCase) { }
            public new string this[string key] => TryGetValue(key, out var v) ? v : null; // 없으면 null
        }

        static Query ParseQuery(string query)
        {
            var d = new Query();
            if (string.IsNullOrEmpty(query)) return d;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                if (part.Length == 0) continue;
                int eq = part.IndexOf('=');
                string k = eq < 0 ? part : part.Substring(0, eq);
                string v = eq < 0 ? "" : part.Substring(eq + 1);
                ((System.Collections.Generic.Dictionary<string, string>)d)[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
            }
            return d;
        }

        static void Respond(HttpListenerContext ctx, int code, string json, string contentType = "application/json; charset=utf-8")
        {
            try
            {
                var res = ctx.Response;
                res.StatusCode = code;
                res.AddHeader("Access-Control-Allow-Origin", "*");
                res.AddHeader("Access-Control-Allow-Headers", "Content-Type");
                res.ContentType = contentType;
                res.AddHeader("Cache-Control", "no-store");
                var bytes = Encoding.UTF8.GetBytes(json);
                res.ContentLength64 = bytes.Length;
                if (bytes.Length > 0) res.OutputStream.Write(bytes, 0, bytes.Length);
                res.OutputStream.Close();
            }
            catch { }
        }
    }
}
