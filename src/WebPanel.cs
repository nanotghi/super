using System.Linq;
using System.Text;

namespace ChaosDonation
{
    /// <summary>
    /// 브라우저 조작판 (http://127.0.0.1:8765/) — 게임 안 F9 메뉴와 같은 기능.
    /// 게임 안에서 마우스로 누르기 불편할 때 쓰는 용도. 같은 PC 에서만 열림(127.0.0.1).
    /// </summary>
    internal static class WebPanel
    {
        /// <summary>조작판이 1초마다 읽는 현재 상태</summary>
        public static string StateJson(Plugin p)
        {
            var d = p.Donations;
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"version\":\"").Append(Plugin.PluginVersion).Append("\",");
            sb.Append("\"role\":\"").Append(MiniJson.Escape(d.Role)).Append("\",");
            sb.Append("\"currentRole\":\"").Append(MiniJson.Escape(d.CurrentRole)).Append("\",");
            sb.Append("\"roleName\":\"").Append(MiniJson.Escape(d.RoleName)).Append("\",");
            sb.Append("\"myChannelId\":\"").Append(MiniJson.Escape(d.HasMyChannel ? d.MyChannelId : "")).Append("\",");
            sb.Append("\"maxPlayers\":").Append(p.MaxPlayers.Value).Append(',');
            sb.Append("\"partners\":[");
            for (int i = 0; i < d.Partners.Count; i++)
            {
                var pt = d.Partners[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":\"").Append(MiniJson.Escape(pt.Id)).Append("\",\"name\":\"").Append(MiniJson.Escape(pt.Name))
                  .Append("\",\"status\":\"").Append(MiniJson.Escape(pt.Status ?? "")).Append("\"}");
            }
            sb.Append("],");
            sb.Append("\"myStatus\":\"").Append(MiniJson.Escape(d.MyStatus ?? "")).Append("\",");
            sb.Append("\"net\":\"").Append(MiniJson.Escape(NetSync.Status ?? "")).Append("\",");
            sb.Append("\"resetFly\":{\"percent\":").Append(EffectManager.StoreResetFlyPercent).Append(",\"max\":").Append(EffectManager.StoreResetFlyMax).Append("},");

            sb.Append("\"game\":").Append(p.StatusJson).Append(',');

            sb.Append("\"effects\":[");
            bool first = true;
            foreach (var kv in EffectManager.Labels)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"id\":\"").Append(kv.Key).Append("\",\"label\":\"").Append(MiniJson.Escape(kv.Value))
                  .Append("\",\"world\":").Append(DonationService.WorldEffects.Contains(kv.Key) ? "true" : "false")
                  .Append(",\"mode\":\"").Append(d.ModeOf(kv.Key)).Append("\"}");
            }
            sb.Append("],");

            sb.Append("\"history\":[");
            var feed = p.FeedSnapshot();
            for (int i = feed.Count - 1; i >= 0; i--)
            {
                if (i < feed.Count - 1) sb.Append(',');
                sb.Append('"').Append(MiniJson.Escape(feed[i])).Append('"');
            }
            sb.Append("],");

            sb.Append("\"rules\":[");
            first = true;
            foreach (var r in d.Rules.OrderBy(r => r.Amount))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"amount\":").Append(r.Amount)
                  .Append(",\"label\":\"").Append(MiniJson.Escape(r.Label ?? "")).Append('"')
                  .Append(",\"box\":").Append(r.Box != null ? "true" : "false").Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public const string Html = @"<!DOCTYPE html>
<html lang=""ko""><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>ChaosDonation 조작판</title>
<style>
:root{--bg:#101418;--card:#1a2027;--line:#2a323c;--text:#e8edf2;--dim:#9aa7b4;--acc:#00e49a;--warn:#ffb547;--bad:#ff6b6b;--world:#6aa8ff}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.5 'Malgun Gothic','Apple SD Gothic Neo',sans-serif}
header{position:sticky;top:0;z-index:5;background:#0b0e11;border-bottom:1px solid var(--line);padding:12px 20px;display:flex;flex-wrap:wrap;gap:8px 12px;align-items:center}
header b{font-size:17px;margin-right:8px}.pill{padding:3px 10px;border-radius:99px;background:var(--card);border:1px solid var(--line);font-size:13px}
.ok{color:var(--acc)}.wait{color:var(--warn)}.err{color:var(--bad)}
main{max-width:1100px;margin:0 auto;padding:20px;display:grid;grid-template-columns:1fr 1fr;gap:18px}
@media(max-width:860px){main{grid-template-columns:1fr}}
section{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:16px 18px}
section.wide{grid-column:1/-1}h2{margin:0 0 12px;font-size:16px}
label{display:block;font-size:13px;color:var(--dim);margin:10px 0 4px}
input,select{width:100%;padding:9px 10px;border-radius:8px;border:1px solid var(--line);background:#0e1216;color:var(--text);font:inherit}
.row{display:flex;gap:8px;align-items:center}.row>input{flex:1}
button{cursor:pointer;border:1px solid var(--line);background:#232b34;color:var(--text);border-radius:8px;padding:9px 12px;font:inherit;white-space:nowrap}
button:hover{border-color:var(--acc)}button.main{background:var(--acc);color:#04140d;border:none;font-weight:bold;width:100%;margin-top:14px;padding:12px}
button.sm{padding:6px 9px;font-size:13px}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:8px}
.eff{text-align:left;padding:10px;white-space:normal}.eff small{display:block;color:var(--dim);font-size:11px}
.eff.world{border-left:3px solid var(--world)}.eff.personal{border-left:3px solid var(--acc)}
.hint{font-size:12px;color:var(--dim);margin-top:4px}.check{font-size:12px;margin:2px 0 0 26px}
.results .row{margin-top:6px}.results button{text-align:left}
.don{display:flex;gap:6px;align-items:center;margin-top:6px;flex-wrap:wrap}.don span{flex:1;font-size:14px;min-width:160px}
.prow{margin-top:8px}.prow .num{width:18px;color:var(--dim);font-size:13px}.prow .nm{flex:0 0 120px}
#active div{padding:6px 0;border-bottom:1px solid var(--line)}#toast{position:fixed;bottom:20px;left:50%;transform:translateX(-50%);background:#000c;padding:10px 18px;border-radius:8px;display:none}
.seg{display:flex;gap:6px;flex-wrap:wrap}.seg button.on{background:var(--acc);color:#04140d;border-color:var(--acc)}
.legend{font-size:12px;color:var(--dim);margin-bottom:10px}.legend i{display:inline-block;width:10px;height:10px;margin:0 4px 0 10px;border-radius:2px}
</style></head><body>
<header><b>ChaosDonation 조작판</b><span class=""pill"" id=""ver""></span><span class=""pill"" id=""role""></span>
<span class=""pill"">내 채널: <span id=""mys""></span></span><span id=""pts""></span><span class=""pill"" id=""conn""></span></header>
<main>
<section>
<h2>치지직 설정</h2>
<label>내 치지직 채널 (주소를 그대로 붙여넣어도 됩니다)</label>
<input id=""my"" placeholder=""https://chzzk.naver.com/... 또는 32자리 채널 ID"" oninput=""chk('my')""><div class=""check"" id=""my_chk"" style=""margin-left:0""></div>
<label>채널 이름으로 찾기</label>
<div class=""row""><input id=""q"" placeholder=""채널 이름"" onkeydown=""if(event.key=='Enter')search()""><button onclick=""search()"">검색</button></div>
<div class=""results"" id=""results""></div>
<label>같이 하는 사람 채널 (멀티일 때, 최대 4명 · 혼자면 비워 두기)</label>
<div class=""hint"">모두가 ""나를 뺀 나머지 사람"" 채널을 넣으면 됩니다. 왼쪽: 채널 주소/ID · 오른쪽: 이름(알림에 표시)</div>
<div id=""prows""></div>
<label>역할</label>
<div class=""seg"" id=""roles""></div>
<div class=""hint"">자동: 게임에서 방을 만들면 방장, 남의 방에 들어가면 참가자로 알아서 바뀝니다.</div>
<button class=""main"" onclick=""save()"">저장하고 연결</button>
<div class=""hint"">방송이 꺼져 있으면 '방송 대기 중', 방송을 켜면 30초 안에 자동 연결됩니다.</div>
</section>
<section>
<h2>후원 흉내 (금액표·랜덤박스·멀티 처리 그대로)</h2>
<div class=""row""><input id=""amt"" type=""number"" placeholder=""금액"" style=""max-width:130px""><input id=""msg"" placeholder=""후원 메시지 (효과와 상관없음)""></div>
<div class=""don"" id=""freebtn""></div>
<div class=""hint"">금액이 금액표와 <b>정확히 같을 때만</b> 효과가 나와요. 다른 금액은 감사 알림만 떠요.</div>
<div id=""presets"" style=""margin-top:10px""></div>
<div class=""hint"" id=""donhint""></div>
<div class=""row"" style=""margin-top:10px""><button class=sm onclick=""resetRules()"">금액표를 모드 기본값으로 바꾸기</button><span class=hint>채널·역할 설정은 그대로, 이전 파일은 ChaosDonation.json.bak 으로 보관</span></div>
<div class=""row"" style=""margin-top:14px""><button class=sm style=""border-color:#e5484d;color:#ff8b8e"" onclick=""mapReset()"">맵 초기화 (게임 기능)</button><span class=hint>지금 맵의 레벨·진행도·진열을 처음 상태로 되돌림 (되돌릴 수 없음) · 혼자 플레이에서만</span></div>
</section>
<section class=""wide"">
<h2>효과 바로 실행</h2>
<div class=""legend""><i style=""background:var(--world)""></i>매장 효과 (방장 PC에서 실행) <i style=""background:var(--acc)""></i>개인 효과 (이 PC 캐릭터)</div>
<div class=""row"" style=""max-width:360px;margin-bottom:10px""><input id=""dur"" type=""number"" placeholder=""시간(초) — 비우면 기본값""></div>
<div class=""grid"" id=""effects""></div>
</section>
<section class=""wide""><h2>지금 걸린 효과</h2><div id=""active""></div></section>
<section class=""wide""><h2>후원 기록 (모든 채널)</h2><div class=""hint"">내 채널·같이 하는 사람 채널에 들어온 후원과, 그 효과가 어디서 실행됐는지 (최근 100개). 모든 PC가 모든 채널을 듣고 있어서 각자 화면에 똑같이 보여요.</div><div id=""history"" style=""max-height:320px;overflow:auto;font-size:13px;line-height:1.7""></div></section>
<section class=""wide""><h2>효과 실행 방식</h2><div class=""hint""><b>대기열</b>: 앞 효과가 끝나야 시작 · <b>바로 적용</b>: 들어오면 바로 실행, 같은 효과가 이미 돌고 있으면 시간만 합산 · <b>바로 적용 + 대기열 비우기</b>: 바로 실행하고 기다리던 효과를 전부 취소</div><div class=""grid"" id=""modes""></div>
<div class=""row"" style=""margin-top:14px;flex-wrap:wrap""><span>매장 초기화 — 하늘로 날릴 비율</span><input id=""rfp"" type=""number"" min=""0"" max=""100"" style=""max-width:80px"">%<span>최대</span><input id=""rfm"" type=""number"" min=""0"" style=""max-width:90px"">개<button class=sm onclick=""saveResetFly()"">저장</button></div>
<div class=""hint"">시작하자마자 진열된 물건이 전부 '정리 안 됨'(정리 개수 0)이 되고, 그중 이 비율만 하늘로 날아가 바닥에 떨어져요. 나머지는 선반 위 제자리. 100% 면 전부 날림 (멀티 통신 부담 큼).</div></section>
</main><div id=""toast""></div>
<script>
const $=id=>document.getElementById(id);let st=null,inited=false,selRole='auto',lastBtnKey='';
const ROLES=[['auto','자동(추천)'],['solo','혼자'],['host','방장'],['client','참가자']],NP=4;
const esc=s=>String(s==null?'':s).replace(/[&<>""']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','""':'&quot;',""'"":'&#39;'}[c]));
function toast(t){const e=$('toast');e.textContent=t;e.style.display='block';clearTimeout(e._t);e._t=setTimeout(()=>e.style.display='none',2500)}
function cid(s){const m=(s||'').match(/[0-9a-fA-F]{32}/);return m?m[0].toLowerCase():null}
function chk(k){const v=$(k).value.trim(),e=$(k+'_chk');if(!v){e.textContent='';return}const id=cid(v);e.innerHTML=id?'<span class=ok>○ 채널 ID 확인: '+id+'</span>':'<span class=err>× 채널 ID(32자리)를 찾을 수 없어요</span>'}
function cls(s){return /연결됨|완료/.test(s)?'ok':/대기|미설정|연결 중/.test(s)?'wait':s?'err':''}
function setRole(r){selRole=r;drawRoles()}
function drawRoles(){$('roles').innerHTML=ROLES.map(r=>`<button class=""${r[0]==selRole?'on':''}"" onclick=""setRole('${r[0]}')"">${r[1]}</button>`).join('')}
function drawPartnerRows(){let h='';for(let i=1;i<=NP;i++)h+=`<div class=""row prow""><span class=num>${i}.</span><input id=""p${i}"" placeholder=""채널 주소 또는 ID"" oninput=""chk('p${i}')""><input class=nm id=""n${i}"" placeholder=""이름""><button class=sm onclick=""$('p${i}').value='';$('n${i}').value='';chk('p${i}')"">×</button></div><div class=check id=""p${i}_chk""></div>`;$('prows').innerHTML=h}
function firstEmpty(){for(let i=1;i<=NP;i++)if(!$('p'+i).value.trim())return i;return NP}
function pickPartner(id,name){const i=firstEmpty();$('p'+i).value=id;$('n'+i).value=name;chk('p'+i);toast(i+'번 칸에 넣었어요')}
async function get(u){const r=await fetch(u,{cache:'no-store'});return r.json()}
function targets(){const t=[['0','내 채널']];if(st.currentRole=='host')st.partners.forEach((p,i)=>t.push([String(i+1),p.name]));return t}
async function refresh(){
 try{st=await get('/api/state');$('conn').innerHTML='<span class=ok>게임 연결됨</span>'}catch(e){$('conn').innerHTML='<span class=err>게임과 연결 안 됨 (게임이 켜져 있나요?)</span>';return}
 $('ver').textContent='v'+st.version+(st.maxPlayers>4?' · '+st.maxPlayers+'인 멀티':'');$('role').textContent='역할: '+st.roleName;
 $('mys').innerHTML=`<span class=""${cls(st.myStatus)}"">${esc(st.myStatus||'-')}</span>`;
 $('pts').innerHTML=st.partners.map(p=>`<span class=""pill"">${esc(p.name)}: <span class=""${cls(p.status)}"">${esc(p.status||'-')}</span></span>`).join(' ')+(st.net?` <span class=""pill""><span class=""${/응답 없음/.test(st.net)?'err':'ok'}"">${esc(st.net)}</span></span>`:'');
 if(!inited){inited=true;$('my').value=st.myChannelId;chk('my');selRole=st.role;drawRoles();
  for(let i=1;i<=NP;i++){const p=st.partners[i-1];$('p'+i).value=p?p.id:'';$('n'+i).value=p?p.name:'';chk('p'+i)}
  drawModes();
  if(st.resetFly){$('rfp').value=st.resetFly.percent;$('rfm').value=st.resetFly.max}
  $('effects').innerHTML=st.effects.map(e=>`<button class=""eff ${e.world?'world':'personal'}"" onclick=""effect('${e.id}')"">${esc(e.label)}<small>${e.id}</small></button>`).join('');}
 const t=targets(),key=JSON.stringify(t)+st.rules.map(r=>r.amount+r.label).join();
 if(key!=lastBtnKey){lastBtnKey=key;
  $('freebtn').innerHTML=t.map(x=>`<button style=""flex:1"" onclick=""donate(+amt.value,msg.value,${x[0]})"">${x[0]=='0'?'내 채널로 후원':esc(x[1])+' 채널로'}</button>`).join('');
  $('presets').innerHTML=st.rules.map(r=>`<div class=don><span>${r.amount.toLocaleString()}원 · ${esc(r.label)}</span>${t.map(x=>`<button class=sm onclick=""donate(${r.amount},'',${x[0]})"">${x[0]=='0'?'내 채널':esc(x[1])}</button>`).join('')}</div>`).join('');
  $('donhint').textContent=st.currentRole=='host'?'방장 PC: 같이 하는 사람 채널로 들어온 후원도 흉내 낼 수 있어요.':'다른 사람 채널 후원 흉내는 방장 PC에서만 보여요.';}
 const a=(st.game&&st.game.active)||[];const lab=Object.fromEntries(st.effects.map(e=>[e.id,e.label]));
 const wq=(st.game&&st.game.waiting)||[];$('active').innerHTML=(a.length?a.map(x=>`<div>▶ <b>${esc(lab[x.id]||x.id)}</b> ${x.remaining}초 <span style=color:var(--dim)>(${esc(x.user)})</span></div>`).join(''):'<span style=color:var(--dim)>없음</span>')+wq.map((x,i)=>`<div style=color:var(--dim)>⏳ ${i+1}. ${esc(lab[x.id]||x.id)} (${esc(x.user)})</div>`).join('');
 const h=st.history||[];$('history').innerHTML=h.length?h.map(x=>`<div>${esc(x)}</div>`).join(''):'<span style=color:var(--dim)>아직 후원 없음</span>';
}
const MODES=[['queue','대기열'],['stack','바로 적용 (시간 합산)'],['clear','바로 적용 + 대기열 비우기']];
function drawModes(){$('modes').innerHTML=st.effects.filter(e=>e.id!='notice').map(e=>`<label class=""mode"" style=""display:flex;flex-direction:column;gap:4px;font-size:13px"">${esc(e.label)}<select data-id=""${e.id}"" onchange=""saveModes()"">${MODES.map(m=>`<option value=""${m[0]}""${m[0]==e.mode?' selected':''}>${m[1]}</option>`).join('')}</select></label>`).join('')}
async function saveResetFly(){const body=new URLSearchParams({percent:$('rfp').value,max:$('rfm').value});
 const r=await (await fetch('/api/reset-fly',{method:'POST',body})).json();toast(r.ok?'매장 초기화 설정을 저장했어요':'저장 실패: '+(r.error||''))}
async function saveModes(){const body=new URLSearchParams();document.querySelectorAll('#modes select').forEach(s=>body.append(s.dataset.id,s.value));
 const r=await (await fetch('/api/modes',{method:'POST',body})).json();toast(r.ok?'실행 방식을 저장했어요':'저장 실패: '+(r.error||''))}
async function effect(id){const d=$('dur').value;await get('/effect?id='+id+(d?'&duration='+d:'')+'&user='+encodeURIComponent('테스트'));toast('실행: '+id)}
async function donate(a,m,p){if(!a){toast('금액을 넣어 주세요');return}await get('/donate?amount='+a+'&message='+encodeURIComponent(m||'')+(p?'&partner='+p:''));toast((p?(st.partners[p-1]||{name:'상대'}).name+' 채널 ':'')+a.toLocaleString()+'원 후원 흉내')}
let found=[];
async function search(){const q=$('q').value.trim();if(!q)return;$('results').innerHTML='<div class=hint>검색 중...</div>';
 try{const r=await get('/api/search?q='+encodeURIComponent(q));if(!r.ok){$('results').innerHTML='<div class=hint>검색 실패: '+esc(r.error||'')+'</div>';return}
 found=r.items;$('results').innerHTML=found.length?found.map((c,i)=>`<div class=row><button style=""flex:1"" onclick=""$('my').value=found[${i}].id;chk('my')"">${c.live?'🔴 ':''}${esc(c.name)} <small style=color:var(--dim)>팔로워 ${c.followers.toLocaleString()} · 내 채널로</small></button><button onclick=""pickPartner(found[${i}].id,found[${i}].name)"">같이 하는 사람</button></div>`).join(''):'<div class=hint>검색 결과가 없어요</div>'}catch(e){$('results').innerHTML='<div class=hint>검색 실패</div>'}}
async function save(){const my=cid($('my').value);if(!my){toast('내 채널 주소(또는 ID)를 확인해 주세요');return}
 const body=new URLSearchParams({role:selRole,my});
 for(let i=1;i<=NP;i++){const v=$('p'+i).value.trim();if(!v)continue;const id=cid(v);if(!id){toast(i+'번 같이 하는 사람 채널을 확인해 주세요');return}body.append('p'+i,id);body.append('n'+i,$('n'+i).value)}
 const r=await (await fetch('/api/settings',{method:'POST',body})).json();toast(r.ok?'저장했어요. 연결 중...':'저장 실패: '+(r.error||''));inited=false;lastBtnKey='';setTimeout(refresh,800)}
async function mapReset(){if(!confirm('지금 맵을 처음 상태로 초기화할까요?\n레벨·진행도·진열이 모두 처음으로 돌아가고 되돌릴 수 없어요.'))return;if(!confirm('정말 맵을 초기화할까요?'))return;await fetch('/api/map-reset',{method:'POST'});toast('맵 초기화 요청 보냄 · 게임 화면 알림을 확인하세요')}
async function resetRules(){if(!confirm('금액표(후원 금액별 효과)를 모드 기본값으로 바꿀까요?'))return;const r=await (await fetch('/api/reset-rules',{method:'POST'})).json();toast(r.ok?'금액표를 기본값으로 바꿨어요':'실패: '+(r.error||''));lastBtnKey='';setTimeout(refresh,800)}
drawPartnerRows();drawRoles();refresh();setInterval(refresh,1000);
</script></body></html>";
    }
}
