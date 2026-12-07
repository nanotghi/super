using System;
using System.Collections.Concurrent;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace SupermarketChaosChzzk
{
    internal sealed class PluginSettings
    {
        public ConfigEntry<string> ChannelId;
        public ConfigEntry<string> Rules;
        public ConfigEntry<bool> ShowStatus;
        public ConfigEntry<bool> TestHotkeys;
        public ConfigEntry<float> AlertDuration;
        public ConfigEntry<bool> DumpTypes;

        public ConfigEntry<float> ShakeDuration, ShakeIntensity;
        public ConfigEntry<float> ExplodeForce, ExplodeRadius;
        public ConfigEntry<float> LowGravityDuration, LowGravityScale;
        public ConfigEntry<float> SlowMoDuration, SlowMoScale;
        public ConfigEntry<float> FlipDuration;

        public PluginSettings(ConfigFile c)
        {
            ChannelId = c.Bind("Chzzk", "ChannelId", "",
                "치지직 채널 ID (https://chzzk.naver.com/<여기 32자리>)");
            Rules = c.Bind("Chzzk", "Rules",
                "1000=Shake | 5000=Explode | 10000=LowGravity+Explode | 30000=Flip+SlowMo",
                "후원 금액별 효과. '최소금액=효과+효과 | ...' 형식. 후원액 이하의 가장 큰 기준이 적용됩니다.\n" +
                "사용 가능 효과: Shake, Explode, LowGravity, SlowMo, Flip, Alert(알림만)");
            ShowStatus = c.Bind("General", "ShowStatus", true, "화면 좌상단에 치지직 연결 상태 표시");
            TestHotkeys = c.Bind("General", "TestHotkeys", true,
                "F8/F9/F10/F11 로 1천/5천/1만/3만원 가짜 후원 테스트");
            AlertDuration = c.Bind("General", "AlertDuration", 5f, "후원 알림 표시 시간(초)");
            DumpTypes = c.Bind("Debug", "DumpTypes", true,
                "게임 시작 시 BepInEx/ChzzkDump/types.txt 에 게임 클래스 목록 저장 (게임 전용 효과 개발용). F7 = 현재 씬 덤프");

            ShakeDuration = c.Bind("Effect.Shake", "Duration", 3f, "초");
            ShakeIntensity = c.Bind("Effect.Shake", "Intensity", 0.15f, "흔들림 세기(미터)");
            ExplodeForce = c.Bind("Effect.Explode", "Force", 8f, "폭발 속도 변화량");
            ExplodeRadius = c.Bind("Effect.Explode", "Radius", 8f, "폭발 반경(미터)");
            LowGravityDuration = c.Bind("Effect.LowGravity", "Duration", 20f, "초");
            LowGravityScale = c.Bind("Effect.LowGravity", "Scale", 0.15f, "중력 배율");
            SlowMoDuration = c.Bind("Effect.SlowMo", "Duration", 10f, "초(실제 시간)");
            SlowMoScale = c.Bind("Effect.SlowMo", "Scale", 0.4f, "시간 배율");
            FlipDuration = c.Bind("Effect.Flip", "Duration", 10f, "초");
        }
    }

    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.nanotghi.supermarketchaos.chzzk";
        public const string Name = "Supermarket Chaos Chzzk";
        public const string Version = "0.1.0";

        private PluginSettings _settings;
        private DonationRules _rules;
        private ChzzkChatClient _client;
        private ChaosEffects _effects;
        private readonly ConcurrentQueue<Action> _mainThread = new ConcurrentQueue<Action>();
        private bool _hotkeysBroken;

        private void Awake()
        {
            _settings = new PluginSettings(Config);
            ReloadRules();
            _settings.Rules.SettingChanged += (_, __) => ReloadRules();

            // 씬 전환에도 유지되는 별도 오브젝트에 효과 컴포넌트 부착
            var go = new GameObject("ChzzkChaosEffects");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            _effects = go.AddComponent<ChaosEffects>();
            _effects.Log = Logger;
            _effects.Settings = _settings;

            var channelId = _settings.ChannelId.Value?.Trim();
            if (string.IsNullOrEmpty(channelId))
            {
                _effects.Status = "채널 ID 미설정 (BepInEx/config 확인)";
                Logger.LogWarning("ChannelId 가 비어 있습니다. BepInEx/config/" + Guid + ".cfg 에 입력하세요.");
            }
            else
            {
                _client = new ChzzkChatClient(channelId);
                _client.Log += msg => _mainThread.Enqueue(() => Logger.LogInfo(msg));
                _client.StatusChanged += s => _mainThread.Enqueue(() => _effects.Status = s);
                _client.DonationReceived += d => _mainThread.Enqueue(() => HandleDonation(d));
                _client.Start();
            }

            if (_settings.DumpTypes.Value) GameDumper.DumpTypes(Logger);

            Logger.LogInfo($"{Name} {Version} 로드 완료");
        }

        private void ReloadRules()
        {
            _rules = DonationRules.Parse(_settings.Rules.Value, w => Logger.LogWarning(w));
            foreach (var r in _rules.Rules)
                Logger.LogInfo($"규칙: {r.MinAmount:N0}원 이상 → {string.Join(" + ", r.Effects)}");
        }

        private void HandleDonation(Donation d)
        {
            var effects = _rules.Match(d.Amount);
            Logger.LogInfo($"후원: {d} → {(effects.Length == 0 ? "(효과 없음)" : string.Join(" + ", effects))}");

            var msg = string.IsNullOrEmpty(d.Message) ? "" : "\n" + d.Message;
            _effects.ShowAlert($"<b>{d.Nickname}</b> 님 {d.Amount:N0}원 후원!{msg}");

            foreach (var e in effects)
            {
                try { _effects.Trigger(e); }
                catch (Exception ex) { Logger.LogError($"효과 '{e}' 실행 실패: {ex}"); }
            }
        }

        private void Update()
        {
            while (_mainThread.TryDequeue(out var a))
            {
                try { a(); }
                catch (Exception ex) { Logger.LogError(ex); }
            }

            if (_settings.TestHotkeys.Value && !_hotkeysBroken)
            {
                try
                {
                    if (Input.GetKeyDown(KeyCode.F8)) FakeDonation(1000);
                    if (Input.GetKeyDown(KeyCode.F9)) FakeDonation(5000);
                    if (Input.GetKeyDown(KeyCode.F10)) FakeDonation(10000);
                    if (Input.GetKeyDown(KeyCode.F11)) FakeDonation(30000);
                    if (Input.GetKeyDown(KeyCode.F7) && _settings.DumpTypes.Value)
                    {
                        var path = GameDumper.DumpScene(Logger);
                        if (path != null) _effects.ShowAlert("씬 덤프 저장됨\n" + System.IO.Path.GetFileName(path));
                    }
                }
                catch (InvalidOperationException)
                {
                    // 게임이 새 Input System 만 쓰는 경우 구형 Input 사용 불가
                    _hotkeysBroken = true;
                    Logger.LogWarning("이 게임에서는 테스트 단축키(구형 Input)를 사용할 수 없습니다.");
                }
            }
        }

        private void FakeDonation(long amount)
        {
            HandleDonation(new Donation { Nickname = "테스트", Amount = amount, Message = "테스트 후원입니다", IsTest = true });
        }

        private void OnDestroy()
        {
            _client?.Dispose();
        }
    }
}
