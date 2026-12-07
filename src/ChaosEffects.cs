using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace SupermarketChaosChzzk
{
    /// <summary>
    /// 게임 코드에 의존하지 않고 Unity API 만으로 동작하는 범용 효과들.
    /// (게임 전용 효과는 게임 코드 분석 후 Harmony 로 추가)
    /// </summary>
    public sealed class ChaosEffects : MonoBehaviour
    {
        public static readonly string[] Known = { "Shake", "Explode", "LowGravity", "SlowMo", "Flip" };

        internal ManualLogSource Log;
        internal PluginSettings Settings;

        // 화면 알림
        private readonly Queue<string> _alerts = new Queue<string>();
        private string _currentAlert;
        private float _alertUntil;
        private GUIStyle _alertStyle;
        internal string Status = "시작 중";

        // 타이머 (unscaled time 기준)
        private float _shakeUntil, _flipUntil, _gravityUntil, _slowUntil;
        private float _shakeIntensity;

        // 원래 값
        private Vector3? _originalGravity;
        private float? _originalTimeScale;
        private float _appliedTimeScale = -1f;

        // 카메라 렌더링 직전 변형 / 직후 복구
        private Camera _modCam;
        private Vector3 _savedPos;
        private Quaternion _savedRot;

        private void OnEnable()
        {
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            RenderPipelineManager.endCameraRendering += OnEndCamera;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            RenderPipelineManager.endCameraRendering -= OnEndCamera;
            RestoreGravity();
            RestoreTimeScale();
        }

        public void ShowAlert(string text)
        {
            _alerts.Enqueue(text);
        }

        public void Trigger(string effect)
        {
            float now = Time.unscaledTime;
            switch (effect.ToLowerInvariant())
            {
                case "shake":
                    _shakeUntil = Mathf.Max(_shakeUntil, now + Settings.ShakeDuration.Value);
                    _shakeIntensity = Settings.ShakeIntensity.Value;
                    break;
                case "explode":
                    Explode();
                    break;
                case "lowgravity":
                    if (_originalGravity == null) _originalGravity = Physics.gravity;
                    Physics.gravity = _originalGravity.Value * Settings.LowGravityScale.Value;
                    _gravityUntil = Mathf.Max(_gravityUntil, now + Settings.LowGravityDuration.Value);
                    break;
                case "slowmo":
                    if (_originalTimeScale == null) _originalTimeScale = Time.timeScale > 0f ? Time.timeScale : 1f;
                    _appliedTimeScale = _originalTimeScale.Value * Settings.SlowMoScale.Value;
                    Time.timeScale = _appliedTimeScale;
                    _slowUntil = Mathf.Max(_slowUntil, now + Settings.SlowMoDuration.Value);
                    break;
                case "flip":
                    _flipUntil = Mathf.Max(_flipUntil, now + Settings.FlipDuration.Value);
                    break;
                case "alert":
                case "none":
                    break;
                default:
                    Log.LogWarning($"알 수 없는 효과: {effect} (사용 가능: {string.Join(", ", Known)})");
                    break;
            }
        }

        private void Explode()
        {
            var cam = Camera.main;
            if (cam == null) { Log.LogWarning("Explode: 메인 카메라를 찾지 못했습니다."); return; }

            var origin = cam.transform.position + cam.transform.forward * 1.5f;
            float radius = Settings.ExplodeRadius.Value;
            float force = Settings.ExplodeForce.Value;
            int hit = 0;

            foreach (var rb in FindObjectsOfType<Rigidbody>())
            {
                if (rb == null || rb.isKinematic) continue;
                // 플레이어(카메라의 부모) 는 제외
                if (cam.transform.IsChildOf(rb.transform)) continue;
                if ((rb.position - origin).sqrMagnitude > radius * radius) continue;

                rb.WakeUp();
                rb.AddExplosionForce(force, origin, radius, 1.0f, ForceMode.VelocityChange);
                hit++;
            }
            Log.LogInfo($"Explode: 물체 {hit}개 날림");
        }

        private void Update()
        {
            float now = Time.unscaledTime;

            if (_originalGravity != null && now >= _gravityUntil) RestoreGravity();
            if (_originalTimeScale != null && now >= _slowUntil) RestoreTimeScale();

            if (_currentAlert != null && now >= _alertUntil) _currentAlert = null;
            if (_currentAlert == null && _alerts.Count > 0)
            {
                _currentAlert = _alerts.Dequeue();
                _alertUntil = now + Settings.AlertDuration.Value;
            }
        }

        private void RestoreGravity()
        {
            if (_originalGravity == null) return;
            Physics.gravity = _originalGravity.Value;
            _originalGravity = null;
        }

        private void RestoreTimeScale()
        {
            if (_originalTimeScale == null) return;
            // 게임이 일시정지 등으로 timeScale 을 바꿨다면 건드리지 않음
            if (Mathf.Approximately(Time.timeScale, _appliedTimeScale))
                Time.timeScale = _originalTimeScale.Value;
            _originalTimeScale = null;
            _appliedTimeScale = -1f;
        }

        private void OnBeginCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (cam != Camera.main) return;
            float now = Time.unscaledTime;
            bool shake = now < _shakeUntil;
            bool flip = now < _flipUntil;
            if (!shake && !flip) return;

            _modCam = cam;
            var t = cam.transform;
            _savedPos = t.position;
            _savedRot = t.rotation;

            if (shake)
            {
                float fade = Mathf.Clamp01((_shakeUntil - now) / 0.5f);
                t.position += UnityEngine.Random.insideUnitSphere * (_shakeIntensity * fade);
            }
            if (flip)
                t.rotation = t.rotation * Quaternion.Euler(0f, 0f, 180f);
        }

        private void OnEndCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (_modCam == null || cam != _modCam) return;
            cam.transform.SetPositionAndRotation(_savedPos, _savedRot);
            _modCam = null;
        }

        private void OnGUI()
        {
            if (_alertStyle == null)
            {
                _alertStyle = new GUIStyle(GUI.skin.box)
                {
                    fontSize = 28,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = true,
                    richText = true,
                };
                _alertStyle.normal.textColor = Color.white;
            }

            if (Settings.ShowStatus.Value)
            {
                GUI.Label(new Rect(10, 10, 400, 24), "치지직: " + Status);
            }

            if (_currentAlert != null)
            {
                float w = Mathf.Min(Screen.width * 0.7f, 900f);
                var rect = new Rect((Screen.width - w) / 2f, Screen.height * 0.12f, w, 110f);
                GUI.Box(rect, _currentAlert, _alertStyle);
            }
        }
    }
}
