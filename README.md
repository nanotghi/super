# Supermarket Chaos × 치지직 후원 연동 모드

치지직 후원이 들어오면 게임 안에서 효과(화면 흔들림, 물건 폭발, 저중력 등)가 실행되는 BepInEx 모드입니다.
게임 파일 없이 GitHub Actions 에서 빌드됩니다.

## 설치

1. **BepInEx 5 (x64)** 설치: https://github.com/BepInEx/BepInEx/releases 에서 `BepInEx_win_x64_5.4.x.zip` 을 받아
   게임 폴더(`Supermarket Chaos.exe` 가 있는 곳)에 압축 해제 → 게임 한 번 실행 후 종료
2. 이 저장소 **Actions → 최신 Build → Artifacts** 에서 `SupermarketChaosChzzk` 다운로드
   (또는 `v*` 태그 Release 의 zip) → 게임 폴더에 압축 해제
3. 게임을 한 번 실행하면 `BepInEx/config/com.nanotghi.supermarketchaos.chzzk.cfg` 가 생깁니다.
   `ChannelId` 에 치지직 채널 ID 입력
   (`https://chzzk.naver.com/` 뒤의 32자리 영문/숫자)
4. 방송을 켠 상태에서 게임 실행 → 좌상단에 `치지직: 연결됨` 표시 확인

## 후원 금액별 효과 설정

`Rules` 항목 (후원액 이하의 가장 큰 기준 하나가 적용됨):

```
1000=Shake | 5000=Explode | 10000=LowGravity+Explode | 30000=Flip+SlowMo
```

| 효과 | 내용 |
|---|---|
| `Shake` | 화면 흔들림 |
| `Explode` | 플레이어 앞 물건들이 폭발하듯 날아감 |
| `LowGravity` | 저중력 |
| `SlowMo` | 슬로우 모션 |
| `Flip` | 화면 뒤집기 |
| `Alert` | 알림만 표시 |

모든 후원은 화면 상단에 닉네임/금액/메시지 알림이 표시됩니다.
지속시간·세기는 cfg 의 `[Effect.*]` 섹션에서 조절합니다.

## 테스트

방송 없이 `F8`/`F9`/`F10`/`F11` = 1천/5천/1만/3만원 가짜 후원 (`TestHotkeys = false` 로 끄기).

## 게임 분석용 덤프 (게임 전용 효과 개발용)

- 게임 시작 시 `BepInEx/ChzzkDump/types.txt` 에 게임 클래스/메서드 이름 목록이 저장됩니다.
- 게임 플레이 중 `F7` 을 누르면 현재 씬의 오브젝트 구조가 `BepInEx/ChzzkDump/scene_시간.txt` 로 저장됩니다.
- 끄려면 cfg 의 `[Debug] DumpTypes = false`

## 문제 해결

- 로그: `BepInEx/LogOutput.log`
- 모드가 아예 안 뜨면 `BepInEx/config/BepInEx.cfg` 에서 `HideManagerGameObject = true` 로 변경
- 연결 방식은 치지직 웹 채팅과 같은 비공식 WebSocket 입니다. 치지직이 구조를 바꾸면 업데이트가 필요할 수 있습니다.

## 빌드

`main`/브랜치 push 마다 GitHub Actions 가 빌드합니다. `git tag v0.1.0 && git push --tags` 하면 Release 가 만들어집니다.

로컬 빌드: `dotnet build src/SupermarketChaosChzzk.csproj -c Release`
