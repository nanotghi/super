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
            sb.Append("\"partnerChannelId\":\"").Append(MiniJson.Escape(d.PartnerChannelId ?? "")).Append("\",");
            sb.Append("\"partnerName\":\"").Append(MiniJson.Escape(d.PartnerName ?? "")).Append("\",");
            sb.Append("\"myStatus\":\"").Append(MiniJson.Escape(d.MyStatus ?? "")).Append("\",");
            sb.Append("\"partnerStatus\":\"").Append(MiniJson.Escape(d.PartnerStatus ?? "")).Append("\",");
            sb.Append("\"game\":").Append(p.StatusJson).Append(',');

            sb.Append("\"effects\":[");
            bool first = true;
            foreach (var kv in EffectManager.Labels)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"id\":\"").Append(kv.Key).Append("\",\"label\":\"").Append(MiniJson.Escape(kv.Value))
                  .Append("\",\"world\":").Append(DonationService.WorldEffects.Contains(kv.Key) ? "true" : "false").Append('}');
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
                  .Append(",\"keyword\":\"").Append(MiniJson.Escape(r.Keyword ?? "")).Append('"')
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
header{position:sticky;top:0;z-index:5;background:#0b0e11;border-bottom:1px solid var(--line);padding:12px 20px;display:flex;flex-wrap:wrap;gap:8px 20px;align-items:center}
header b{font-size:17px}.pill{padding:3px 10px;border-radius:99px;background:var(--card);border:1px solid var(--line);font-size:13px}
.ok{color:var(--acc)}.wait{color:var(--warn)}.err{color:var(--bad)}
main{max-width:1100px;margin:0 auto;padding:20px;display:grid;grid-template-columns:1fr 1fr;gap:18px}
@media(max-width:860px){main{grid-template-columns:1fr}}
section{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:16px 18px}
section.wide{grid-column:1/-1}h2{margin:0 0 12px;font-size:16px}
label{display:block;font-size:13px;color:var(--dim);margin:10px 0 4px}
input,select{width:100%;padding:9px 10px;border-radius:8px;border:1px solid var(--line);background:#0e1216;color:var(--text);font:inherit}
.row{display:flex;gap:8px}.row>input{flex:1}
button{cursor:pointer;border:1px solid var(--line);background:#232b34;color:var(--text);border-radius:8px;padding:9px 12px;font:inherit}
button:hover{border-color:var(--acc)}button.main{background:var(--acc);color:#04140d;border:none;font-weight:bold;width:100%;margin-top:14px;padding:12px}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:8px}
.eff{text-align:left;padding:10px}.eff small{display:block;color:var(--dim);font-size:11px}
.eff.world{border-left:3px solid var(--world)}.eff.personal{border-left:3px solid var(--acc)}
.hint{font-size:12px;color:var(--dim);margin-top:4px}.check{font-size:12px;margin-top:4px}
.results button{text-align:left;margin-top:6px;white-space:nowrap}
.don{display:flex;gap:6px;align-items:center;margin-top:6px}.don span{flex:1;font-size:14px}
#active div{padding:6px 0;border-bottom:1px solid var(--line)}#toast{position:fixed;bottom:20px;left:50%;transform:translateX(-50%);background:#000c;padding:10px 18px;border-radius:8px;display:none}
.seg{display:flex;gap:6px;flex-wrap:wrap}.seg button.on{background:var(--acc);color:#04140d;border-color:var(--acc)}
.legend{font-size:12px;color:var(--dim);margin-bottom:10px}.legend i{display:inline-block;width:10px;height:10px;margin:0 4px 0 10px;border-radius:2px}
</style></head><body>
<header><b>ChaosDonation 조작판</b><span class=""pill"" id=""ver""></span><span class=""pill"" id=""role""></span>
<span class=""pill"">내 채널: <span id=""mys""></span></span><span class=""pill"" id=""ptbox"">상대: <span id=""pts""></span></span>
<span class=""pill"" id=""conn""></span></header>
<main>
<section>
<h2>치지직 설정</h2>
<label>내 치지직 채널 (주소를 그대로 붙여넣어도 됩니다)</label>
<input id=""my"" placeholder=""https://chzzk.naver.com/... 또는 32자리 채널 ID"" oninput=""chk('my')""><div class=""check"" id=""my_chk""></div>
<label>채널 이름으로 찾기</label>
<div class=""row""><input id=""q"" placeholder=""채널 이름"" onkeydown=""if(event.key=='Enter')search()""><button onclick=""search()"">검색</button></div>
<div class=""results"" id=""results""></div>
<label>같이 하는 사람 채널 (2인 멀티일 때만, 혼자면 비워 두기)</label>
<input id=""pt"" placeholder=""상대 채널 주소 또는 ID"" oninput=""chk('pt')""><div class=""check"" id=""pt_chk""></div>
<label>상대 이름 (알림에 표시)</label><input id=""ptn"">
<label>역할</label>
<div class=""seg"" id=""roles""></div>
<div class=""hint"">자동: 게임에서 방을 만들면 방장, 남의 방에 들어가면 참가자로 알아서 바뀝니다.</div>
<button class=""main"" onclick=""save()"">저장하고 연결</button>
<div class=""hint"">방송이 꺼져 있으면 '방송 대기 중', 방송을 켜면 30초 안에 자동 연결됩니다.</div>
</section>
<section>
<h2>후원 흉내 (금액표·랜덤박스·멀티 처리 그대로)</h2>
<div class=""row""><input id=""amt"" type=""number"" placeholder=""금액"" style=""max-width:130px""><input id=""msg"" placeholder=""메시지 (예: !기름손)""></div>
<div class=""row"" style=""margin-top:8px""><button style=""flex:1"" onclick=""donate(+amt.value,msg.value,0)"">내 채널로 후원</button><button style=""flex:1"" id=""ptdon"" onclick=""donate(+amt.value,msg.value,1)"">상대 채널로 후원</button></div>
<div id=""presets"" style=""margin-top:10px""></div>
</section>
<section class=""wide"">
<h2>효과 바로 실행</h2>
<div class=""legend""><i style=""background:var(--world)""></i>매장 효과 (방장 PC에서 실행) <i style=""background:var(--acc)""></i>개인 효과 (이 PC 캐릭터)</div>
<div class=""row"" style=""max-width:360px;margin-bottom:10px""><input id=""dur"" type=""number"" placeholder=""시간(초) — 비우면 기본값""></div>
<div class=""grid"" id=""effects""></div>
</section>
<section class=""wide""><h2>지금 걸린 효과</h2><div id=""active""></div></section>
</main><div id=""toast""></div>
<script>
const $=id=>document.getElementById(id);let st=null,inited=false,role='auto';
const ROLES=[['auto','자동(추천)'],['solo','혼자'],['host','방장'],['client','참가자']];
function toast(t){const e=$('toast');e.textContent=t;e.style.display='block';clearTimeout(e._t);e._t=setTimeout(()=>e.style.display='none',2500)}
function cid(s){const m=(s||'').match(/[0-9a-fA-F]{32}/);return m?m[0].toLowerCase():null}
function chk(k){const v=$(k).value.trim(),e=$(k+'_chk');if(!v){e.textContent='';return}const id=cid(v);e.innerHTML=id?'<span class=ok>○ 채널 ID 확인: '+id+'</span>':'<span class=err>× 채널 ID(32자리)를 찾을 수 없어요</span>'}
function cls(s){return /연결됨|완료/.test(s)?'ok':/대기|미설정|연결 중/.test(s)?'wait':s?'err':''}
function drawRoles(){$('roles').innerHTML=ROLES.map(r=>`<button class=""${r[0]==role?'on':''}"" onclick=""role='${r[0]}';drawRoles()"">${r[1]}</button>`).join('')}
async function get(u){const r=await fetch(u,{cache:'no-store'});return r.json()}
async function refresh(){
 try{st=await get('/api/state');$('conn').innerHTML='<span class=ok>게임 연결됨</span>'}catch(e){$('conn').innerHTML='<span class=err>게임과 연결 안 됨 (게임이 켜져 있나요?)</span>';return}
 $('ver').textContent='v'+st.version;$('role').textContent='역할: '+st.roleName;
 $('mys').innerHTML=`<span class=""${cls(st.myStatus)}"">${st.myStatus||'-'}</span>`;
 $('ptbox').style.display=st.partnerStatus?'':'none';$('pts').innerHTML=`${st.partnerName}: <span class=""${cls(st.partnerStatus)}"">${st.partnerStatus}</span>`;
 $('ptdon').style.display=st.currentRole=='host'?'':'none';
 if(!inited){inited=true;$('my').value=st.myChannelId;$('pt').value=st.partnerChannelId;$('ptn').value=st.partnerName;role=st.role;drawRoles();chk('my');chk('pt');
  $('effects').innerHTML=st.effects.map(e=>`<button class=""eff ${e.world?'world':'personal'}"" onclick=""effect('${e.id}')"">${e.label}<small>${e.id}</small></button>`).join('');}
 $('presets').innerHTML=st.rules.map(r=>`<div class=don><span>${r.amount.toLocaleString()}원 · ${r.label}${r.keyword?' <small style=color:var(--dim)>'+r.keyword+'</small>':''}</span><button onclick=""donate(${r.amount},'',0)"">내 채널</button>${st.currentRole=='host'?`<button onclick=""donate(${r.amount},'',1)"">상대</button>`:''}</div>`).join('');
 const a=(st.game&&st.game.active)||[];const lab=Object.fromEntries(st.effects.map(e=>[e.id,e.label]));
 $('active').innerHTML=a.length?a.map(x=>`<div>▶ <b>${lab[x.id]||x.id}</b> ${x.remaining}초 <span style=color:var(--dim)>(${x.user})</span></div>`).join(''):'<span style=color:var(--dim)>없음</span>';
}
async function effect(id){const d=$('dur').value;await get('/effect?id='+id+(d?'&duration='+d:'')+'&user='+encodeURIComponent('테스트'));toast('실행: '+id)}
async function donate(a,m,p){if(!a){toast('금액을 넣어 주세요');return}await get('/donate?amount='+a+'&message='+encodeURIComponent(m||'')+(p?'&partner=1':''));toast((p?'상대 채널 ':'')+a.toLocaleString()+'원 후원 흉내')}
async function search(){const q=$('q').value.trim();if(!q)return;$('results').innerHTML='<div class=hint>검색 중...</div>';
 try{const r=await get('/api/search?q='+encodeURIComponent(q));if(!r.ok){$('results').innerHTML='<div class=hint>검색 실패: '+(r.error||'')+'</div>';return}
 $('results').innerHTML=r.items.length?r.items.map(c=>`<div class=row><button style=""flex:1"" onclick=""$('my').value='${c.id}';chk('my')"">${c.live?'🔴 ':''}${c.name.replace(/</g,'&lt;')} <small style=color:var(--dim)>팔로워 ${c.followers.toLocaleString()} · 내 채널로</small></button><button onclick=""$('pt').value='${c.id}';$('ptn').value=${JSON.stringify(c.name).replace(/""/g,'&quot;')};chk('pt')"">상대로</button></div>`).join(''):'<div class=hint>검색 결과가 없어요</div>'}catch(e){$('results').innerHTML='<div class=hint>검색 실패</div>'}}
async function save(){const my=cid($('my').value),pt=$('pt').value.trim(),ptid=cid(pt);
 if(!my){toast('내 채널 주소(또는 ID)를 확인해 주세요');return}if(pt&&!ptid){toast('상대 채널 주소(또는 ID)를 확인해 주세요');return}
 const body=new URLSearchParams({role,my,partner:ptid||'',partnerName:$('ptn').value});
 const r=await (await fetch('/api/settings',{method:'POST',body})).json();toast(r.ok?'저장했어요. 연결 중...':'저장 실패: '+(r.error||''));inited=false;setTimeout(refresh,800)}
drawRoles();refresh();setInterval(refresh,1000);
</script></body></html>";
    }
}
