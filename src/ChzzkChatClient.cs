using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ChaosDonation
{
    public sealed class Donation
    {
        public string Nickname;
        public long Amount;
        public string Message;
        public string Type; // CHAT / VIDEO / MISSION ...
        public string Uid;
        public string MsgTime;
        public string ChannelId;
        public bool IsTest;

        public override string ToString() => $"{Nickname} {Amount:N0}원 \"{Message}\"";
    }

    /// <summary>
    /// 치지직 채팅 서버(비공식 WebSocket)에 읽기 전용으로 접속해서 후원 이벤트를 받습니다.
    /// 로그인/앱 등록이 필요 없습니다. 이벤트는 백그라운드 스레드에서 호출됩니다.
    /// </summary>
    public sealed class ChzzkChatClient : IDisposable
    {
        // 채팅 명령 코드
        private const int CmdPing = 0;
        private const int CmdPong = 10000;
        private const int CmdConnect = 100;
        private const int CmdConnected = 10100;
        private const int CmdChat = 93101;
        private const int CmdDonation = 93102;

        internal const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";

        private readonly string _channelId;
        private CancellationTokenSource _cts;

        public event Action<Donation> DonationReceived;
        public event Action<string> Log;
        public event Action<string> StatusChanged;

        public ChzzkChatClient(string channelId)
        {
            _channelId = channelId.Trim();
        }

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            Task.Run(() => RunLoop(token));
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { /* ignore */ }
            _cts = null;
        }

        private async Task RunLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TimeSpan wait = TimeSpan.FromSeconds(5);
                try
                {
                    bool live = await RunOnce(ct).ConfigureAwait(false);
                    if (!live) wait = TimeSpan.FromSeconds(30);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    Log?.Invoke("치지직 연결 오류: " + e.Message);
                    StatusChanged?.Invoke("연결 오류 (재시도 중)");
                }

                try { await Task.Delay(wait, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <returns>false = 방송 중이 아님(채팅 채널 없음)</returns>
        private async Task<bool> RunOnce(CancellationToken ct)
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            http.Timeout = TimeSpan.FromSeconds(15);

            // 1) 방송 상태 → chatChannelId
            var liveJson = await http.GetStringAsync(
                $"https://api.chzzk.naver.com/polling/v2/channels/{_channelId}/live-status").ConfigureAwait(false);
            var content = MiniJson.Get(MiniJson.Parse(liveJson), "content");
            var chatChannelId = MiniJson.GetString(content, "chatChannelId");
            if (string.IsNullOrEmpty(chatChannelId))
            {
                StatusChanged?.Invoke("방송 대기 중");
                return false;
            }

            // 2) 채팅 접속 토큰 (읽기 전용은 로그인 없이 발급됨)
            var tokenJson = await http.GetStringAsync(
                $"https://comm-api.game.naver.com/nng_main/v1/chats/access-token?channelId={chatChannelId}&chatType=STREAMING").ConfigureAwait(false);
            var accessToken = MiniJson.GetString(MiniJson.Get(MiniJson.Parse(tokenJson), "content"), "accessToken");
            if (string.IsNullOrEmpty(accessToken))
                throw new InvalidOperationException("채팅 accessToken 을 받지 못했습니다.");

            // 3) WebSocket 접속
            int sum = 0;
            foreach (var c in chatChannelId) sum += c;
            int server = Math.Abs(sum) % 9 + 1;

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("User-Agent", UserAgent);
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            await ws.ConnectAsync(new Uri($"wss://kr-ss{server}.chat.naver.com/chat"), ct).ConfigureAwait(false);

            var connectMsg =
                "{\"ver\":\"2\",\"cmd\":" + CmdConnect + ",\"svcid\":\"game\",\"cid\":\"" + MiniJson.Escape(chatChannelId) +
                "\",\"bdy\":{\"uid\":null,\"devType\":2001,\"accTkn\":\"" + MiniJson.Escape(accessToken) +
                "\",\"auth\":\"READ\"},\"tid\":1}";
            await SendText(ws, connectMsg, ct).ConfigureAwait(false);

            using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _ = PingLoop(ws, pingCts.Token);

            try
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var text = await ReceiveText(ws, ct).ConfigureAwait(false);
                    if (text == null) break; // 서버가 닫음
                    await HandleMessage(ws, text, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                pingCts.Cancel();
                StatusChanged?.Invoke("연결 끊김 (재접속 중)");
            }
            return true;
        }

        private async Task PingLoop(ClientWebSocket ws, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                    await SendText(ws, "{\"ver\":\"2\",\"cmd\":" + CmdPing + "}", ct).ConfigureAwait(false);
                }
            }
            catch { /* 연결 종료 시 무시 */ }
        }

        private async Task HandleMessage(ClientWebSocket ws, string text, CancellationToken ct)
        {
            object root;
            try { root = MiniJson.Parse(text); }
            catch { return; }

            int cmd = (int)MiniJson.GetLong(root, "cmd", -1);
            switch (cmd)
            {
                case CmdPing:
                    await SendText(ws, "{\"ver\":\"2\",\"cmd\":" + CmdPong + "}", ct).ConfigureAwait(false);
                    break;
                case CmdConnected:
                    StatusChanged?.Invoke("연결됨");
                    Log?.Invoke("치지직 채팅 연결 완료");
                    break;
                case CmdDonation:
                case CmdChat: // 일부 후원은 일반 채팅 명령으로도 내려옴 → payAmount 로 판별
                    var bdy = MiniJson.Get(root, "bdy");
                    if (bdy is List<object> list)
                    {
                        foreach (var item in list)
                            TryEmitDonation(item, cmd == CmdChat);
                    }
                    else if (bdy is Dictionary<string, object>)
                    {
                        TryEmitDonation(bdy, cmd == CmdChat);
                    }
                    break;
            }
        }

        private void TryEmitDonation(object item, bool fromChatCmd)
        {
            if (fromChatCmd)
            {
                // 일반 채팅 명령(93101)으로 온 것은 후원 타입(10)만
                long typeCode = MiniJson.GetLong(item, "msgTypeCode", MiniJson.GetLong(item, "messageTypeCode", -1));
                if (typeCode != 10) return;
            }
            var extras = ParseNested(MiniJson.Get(item, "extras"));
            long amount = MiniJson.GetLong(extras, "payAmount");
            if (amount <= 0) return;

            var profile = ParseNested(MiniJson.Get(item, "profile"));
            var nickname = MiniJson.GetString(profile, "nickname");
            bool anonymous = string.Equals(MiniJson.GetString(extras, "isAnonymous"), "true", StringComparison.OrdinalIgnoreCase);

            var donation = new Donation
            {
                Nickname = anonymous || string.IsNullOrEmpty(nickname) ? "익명의 후원자" : nickname,
                Amount = amount,
                Message = MiniJson.GetString(item, "msg") ?? MiniJson.GetString(item, "content") ?? "",
                Type = MiniJson.GetString(extras, "donationType") ?? "CHAT",
                Uid = MiniJson.GetString(item, "uid"),
                MsgTime = MiniJson.GetString(item, "msgTime") ?? MiniJson.GetString(item, "ctime") ?? "",
                ChannelId = _channelId,
            };
            DonationReceived?.Invoke(donation);
        }

        // profile / extras 는 JSON 문자열로 한번 더 감싸져 내려옵니다.
        private static object ParseNested(object v)
        {
            if (v is string s)
            {
                if (s.Length == 0 || s == "null") return null;
                try { return MiniJson.Parse(s); } catch { return null; }
            }
            return v;
        }

        // ClientWebSocket 은 동시 Send 를 허용하지 않으므로 잠금
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private async Task SendText(ClientWebSocket ws, string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private static async Task<string> ReceiveText(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
