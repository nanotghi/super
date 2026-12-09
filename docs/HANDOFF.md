# 인수인계: Supermarket Chaos 치지직 후원 모드 (ChaosDonation)

## 현재 상태 (v0.4.0) — 아래 v0.2 내용보다 우선

- Node connector 없음. 치지직 연결·금액표·라우팅이 모두 모드 안 (`src/DonationService.cs`, `src/ChzzkChatClient.cs`)
- 게임 코드 분석 후 게임 함수 사용 (`src/GameApi.cs`, Harmony + AccessTools 리플렉션). 게임 DLL/디컴파일 코드는 저장소에 넣지 않음
- 설정은 게임 안 F9 → `치지직 설정` (주소 붙여넣기 → 32자리 ID 추출, `api.chzzk.naver.com/service/v1/search/channels` 이름 검색, 저장 즉시 재연결)
- 역할 `auto`(기본): `MultiplayerManager.IsHost/IsClient` 로 매 프레임 판단. 두 사람 모두 상대 채널을 넣는 대칭 설정
- 라우팅: 매장 효과(`DonationService.WorldEffects`)는 방장 PC, 개인 효과는 후원 받은 PC. 참가자 PC 는 매장 효과 실행 안 함 (게임이 방장 권한 방식), 방장 채널 후원은 자막만
- 멀티 동기화 `NotifyHostWorldChanged` 는 대기열 + 초당 20개 제한 (`GameApi.FlushNotify`). 한꺼번에 보내면 Steam P2P `TransportUnavailable`
- 게임이 BepInEx 관리 오브젝트를 지우는 경우가 있어 별도 `Runner` 오브젝트로 Update/OnGUI 를 돌림. Plugin 참조는 `ReferenceEquals` 로만 null 검사 (Unity `==` 는 파괴된 컴포넌트를 null 로 봄)
- 아직 미확인: 참가자 PC 이동속도 감소(진단 로그 추가됨), 매장 초기화의 참가자 반영 속도, 채널 이름 검색 API
- 남은 일: 진상/소매치기 NPC 모습, 채팅 손님 기능, (선택) 치지직 공식 Open API 모드

---

## (기록) v0.2 시점 인수인계

다른 Claude 대화에서 이 작업을 이어받기 위한 문서입니다. 이 폴더의 코드가 그 대화의 최종 결과물입니다.

## 목표

- 게임: **Supermarket Chaos** (Steam, Unity Mono). Crowd Control 쪽 안내에 BepInEx 6 / Unity Mono 모드로 연동한다고 나와 있음 → 개조 가능한 게임.
- 참고 서비스: 플레이스쿼드 "슈퍼마켓 카오스 기본 플레이" 후원 연동 (https://playsquad.gg/ko/game/supermarket-chaos/content/spc-vanilla/)
  - 플레이스쿼드도 **사용자 PC에 설치하는 모드** 방식. 효과 발동 확률을 스트리머가 정하는 랜덤박스, 채팅한 시청자가 손님으로 등장(머리 위 채팅), 멀티 지원, '매장 초기화'는 싱글에서만.
- 사용 방식: **2인 멀티**, 두 사람이 **각자 자기 치지직 채널**로 방송, **방송하는 사람 중 한 명이 방장(호스트)**.

## 구조

```
치지직 채팅 WebSocket ──▶ connector/connector.mjs (Node 22, 의존성 없음)
                              금액·키워드·랜덤박스 → 효과
                              POST http://127.0.0.1:8765/effect
                                     │
                                     ▼
                          mod/ (BepInEx 5 플러그인, netstandard2.1)
                          HttpListener → 메인 스레드 큐 → EffectManager
```

### mod/ (C#)
- `Plugin.cs` — BaseUnityPlugin. 설정(포트 8765, ProductComponentNames, SpeedFieldKeywords, SlowFactor 0.5, DumpKey F8, 오버레이). Update에서 큐 처리.
- `CommandServer.cs` — `POST /effect {id,duration,count,user,message}`, `GET /effect?id=..`, `GET /status`, `GET /dump`.
- `GameRefs.cs` — 게임 코드 모르는 상태의 **임시 탐색**: 플레이어 = CharacterController → "Player" 태그 → 카메라 루트. 상품 = 설정한 컴포넌트 이름, 없으면 "작은 Rigidbody 물체". 든 물건 = 카메라/플레이어 자식의 Rigidbody.
- `EffectManager.cs` — 효과 구현 + 오버레이 + `notice`(알림만 표시, 멀티용).
- `Dumper.cs` — F8 → `BepInEx/ChaosDonation_dump.txt`: 플레이어·카메라·조준 대상 구조, Assembly-CSharp 전체 클래스/필드/메서드 목록.
- `ChaosDonation.csproj` — 게임 폴더의 `*_Data/Managed/UnityEngine*.dll`, `BepInEx/core/BepInEx.dll` 참조, 빌드 후 plugins로 복사. `-p:GameDir=` 로 경로 지정.

### connector/
- `config.json` — `role`(solo/host/client), `chzzkChannelId`, `partnerChannelId`, `partnerName`, `modPort`, `rules`(금액표 + 랜덤박스 `box`/`weight`).
- `connector.mjs` — 비공식 치지직 채팅 접속(live-status → chatChannelId → access-token → `wss://kr-ss{n}.chat.naver.com/chat`), cmd 93102/93101(msgTypeCode 10) 후원 파싱.
  - 키워드(`!기름손`)+금액≥가격이면 그 효과, 아니면 금액 정확히 일치.
  - 랜덤박스는 후원 정보(채널|msgTime|uid|금액|메시지)로 **시드 난수** → 두 PC가 같은 결과.
  - 명령: `list`, `test <금액> [메시지]`, `test-partner ...`, `effect <id>`.

## 멀티 라우팅 (결정 사항)

| 효과 | 실행 PC |
|---|---|
| 개인: slow, oil_hands, leaky_bag, pickpocket, magnet | 후원 받은 사람 PC |
| 매장: prank, villain_pro, villain, chaos, chaos_plus, store_reset, robot_vacuum(+) | **항상 방장 PC** (방장 connector가 상대 채널도 구독) |

다른 PC에서 실행되는 효과는 `notice`로 알림만 표시. 포트포워딩 불필요.

## 효과 목록 (플레이스쿼드 원래 설명 → 현재 구현)

| ID | 이름 | 원래 설명 | 현재 |
|---|---|---|---|
| clean_fairy | 청소 요정 | 바닥의 정리 안 된 물건 최대 20개 정리 | ⏳ 미구현 (게임 함수 필요) |
| magnet | 자석 | 든 물건과 같은 물건을 가방/주변으로 끌어옴, 없으면 바닥 무작위 | 🟡 바닥의 같은 물건 10개를 플레이어 앞으로 순간이동 |
| tidy_helper | 정리 보조+ | 90초 하이라이트, 근처 가면 자동 습득·정렬 | ⏳ |
| autopilot | 오토파일럿 | 45초 자동 정리, 방향키로 잠시 조작 | ⏳ |
| oil_hands | 기름손 | 30초 동안 든 물건을 종종 놓침 | ✅ 2초마다 60% 확률로 떨어뜨림 |
| leaky_bag | 구멍난 가방 | 30초 동안 가방 속 물건(든 것 제외)이 떨어짐 | 🟡 임시: 든 물건 낙하 |
| prank | 나쁜 장난 | 선반 물건 최대 20개 흩뿌림 | ✅ 물리로 튕김 |
| slow | 이동속도 감소 | 30초 절반 | ✅ 플레이어 스크립트의 speed 계열 float 필드 리플렉션 |
| robot_vacuum / _plus | 로봇청소기 / + | 45초 / 90초 정리 돕는 청소 로봇 | 🟡 원기둥 로봇이 바닥 물건을 주워 플레이어 앞에 모음 |
| villain_pro | 숙련된 진상 | 30초 진상 듀오 | 🟡 NPC 없이 흩뿌리기 |
| pickpocket | 소매치기 | 45초 따라다니며 훔쳐 달아남 | 🟡 4초마다 든/주변 물건 멀리 던짐 |
| villain | 빌런 | 45초 정리한 물건 흩뿌리는 진상 | 🟡 NPC 없이 |
| chaos / chaos_plus | 진상 무리 / + | 30초 / 45초 매장 헤집기 | 🟡 NPC 없이 넓게 |
| store_reset | 매장 초기화 | 15초 물건의 비, 진열 물건 전부 바닥 (싱글만) | 🟡 물리로 전부 띄워 떨어뜨림 |

## 현재 금액표 (config.json)

1000 이동속도 감소 · 1500 자석 · 2000 기름손 · 2500 구멍난 가방 · 3000 나쁜 장난 · 4000 로봇청소기 · 5000 소매치기 · 7000 숙련된 진상 · 8000 빌런 · 10000 로봇청소기+ · 15000 진상 무리 · 30000 진상 무리+ · 50000 매장 초기화 · 3333 방해 랜덤박스 · 2222 도움 랜덤박스

## 확인된 것 / 안 된 것

- ✅ connector: 문법 검사, 가짜 모드 서버로 host/client/solo 라우팅, 랜덤박스, 시드 결정성 테스트 완료.
- ❌ **C# 모드는 한 번도 빌드해 보지 못함** (그 환경에 .NET 없음). 첫 빌드 오류 가능성 있음.
- ❌ 실제 치지직 접속은 테스트 못 함 (비공식 방식이라 구조 변경 시 수정 필요).
- ❓ 방장 PC에서 물리로 움직인 물건이 참가자 화면에 동기화되는지 모름 → 게임 네트워크 방식 확인 필요.
- ❓ 게임 클래스/메서드 이름은 **아직 모름**. 플레이어·상품·진열대·가방·손님 NPC·정리 진행도 모두 위의 임시 탐색에 의존.

## 다음 단계

1. 게임의 `<게임>_Data/Managed/Assembly-CSharp.dll`(또는 F8 덤프)을 받아 플레이어/상품/선반/가방/손님/정리 진행도 클래스와 네트워크 라이브러리(Mirror/NGO/Photon/FishNet 등) 파악.
2. 흩뿌리기를 게임 함수로 바꿔 정리 진행도 반영 + 멀티 동기화.
3. 청소 요정·정리 보조+·오토파일럿, 진짜 진상 NPC, 구멍난 가방(실제 가방) 구현.
4. 채팅 손님(채팅한 시청자가 손님으로 등장, 머리 위 채팅) — connector는 이미 채팅을 받으므로 모드에 `chat` 명령 추가 필요.
