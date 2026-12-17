'use strict';
const $=s=>document.querySelector(s), root=$('#app'), modal=$('dialog');
const esc=x=>String(x??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const icon=n=>'<svg viewBox="0 0 24 24" aria-hidden="true"><path d="'+({
 lock:'M5 10h14v11H5zM8 10V7a4 4 0 0 1 8 0v3M12 14v3',
 clock:'M12 2a10 10 0 1 0 .1 0M12 6v6l4 2',
 card:'M2 5h20v14H2zM6 9h4v5H6zM14 10h4m-4 4h3',
 check:'M4 12l5 5L20 6',go:'M3 12h17m-6-6 6 6-6 6',back:'M21 12H4m6-6-6 6 6 6',
 home:'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7z',
 users:'M9 3a4 4 0 1 0 .1 0M2 21v-3a7 5 0 0 1 14 0v3M16 4q7 4 0 8M18 14q4 1 4 6',
 edit:'M3 17l13-13 4 4-13 13H3zM14 6l4 4M12 21h9',
 report:'M5 3h14v18H5zM9 8h6M9 12h6M9 16h4',
 pc:'M2 4h20v13H2zM12 17v4M7 21h10',x:'M5 5l14 14M5 19L19 5'
})[n]+'"/></svg>';
const logo='<div class="brand"><img src="/ponto.svg" alt=""><div>Evolut<span>Ponto</span></div></div>';
const btn=(txt,act,ic='',cl='')=>`<button type="button" data-act="${act}" class="${cl}">${ic?icon(ic):''}${txt}</button>`;
const input=(lab,key,val='',type='text',extra='')=>`<label>${lab}<input name="${key}" value="${esc(val)}" type="${type}" ${extra}></label>`;
const send=txt=>`<button class="primary" type="submit">${txt}</button>`;
const error='<div role="alert" class="erro"></div>';
const data=f=>Object.fromEntries(new FormData(f)), fmt=s=>s?.slice(0,10).split('-').reverse().join('/')||'—';
const hm=n=>n==null?'—':(n<0?'−':'')+String(Math.floor(Math.abs(n)/60)).padStart(2,'0')+':'+String(Math.abs(n)%60).padStart(2,'0');
const situacao=s=>`<span class="tag ${['Em jornada','Registrado','Ativo','Vinculado'].includes(s)?'':'warn'}">${esc(s)}</span>`;
let loja,token='',administrador='',tab='',lista=[],inicio=0,relogio=0,versao='',exibicao=0,pendente,alarme,adminExpira,ultimaConsulta,ajusteAtual;
const hoje=()=>new Date(relogio+Date.now()-inicio).toISOString().slice(0,10);
function msg(s,erro=false){
 const el=$('#alerta');clearTimeout(alarme);el.className=erro?'erro':'success';el.textContent=s;el.hidden=false;alarme=setTimeout(()=>el.hidden=true,6500);
}
function falha(e){
 if(e.status===409){location.reload();return}
 if(e.status===401){modal.close();login();msg(e.message,true);return}
 if(e.status===403&&token){terminal();msg(e.message,true);return}
 const el=modal.open?$('dialog .erro'):$('#app .erro');
 if(el)el.textContent=e.message;else msg(e.message,true);
}
async function api(op,d={}){
 const seq=sequencia;
 const headers={'Content-Type':'application/json','X-Ponto':'1'};
 if(loja)headers['X-Terminal']=loja.id;
 if(token)headers['X-Admin']=token;
 let r;
 try{r=await fetch('/api/'+op,{method:'POST',headers,body:JSON.stringify(d),signal:AbortSignal.timeout(40000)})}
 catch{throw Error('Sem confirmação do servidor. Confira a conexão e tente novamente.')}
 if(seq!==sequencia)throw Error("Tela alterada.");
 if(r.ok&&op==='excel')return r.blob();
 const json=await r.json().catch(()=>({}));
 if(!r.ok)throw Object.assign(Error(json.erro||(r.status===429?'Muitas tentativas. Aguarde um minuto.':'Não foi possível concluir a operação.')),{status:r.status});
 return json;
}
function ligaForm(seletor,fn){
 const form=$(seletor);
 form.onsubmit=async e=>{
  e.preventDefault();if(form.dataset.busy)return;
  const botao=form.querySelector('[type=submit]');form.dataset.busy='1';if(botao)botao.disabled=true;
  const alerta=form.querySelector('.erro');if(alerta)alerta.textContent='';
  try{await fn(data(form),form)}catch(err){falha(err)}
  finally{delete form.dataset.busy;if(botao)botao.disabled=false}
 }
}
const camposLogin=()=>input('Usuário','usuario','','text','autocomplete="username" required maxlength="150"')+input('Senha','senha','','password','required maxlength="256" autocomplete="current-password"');
function login(){
 ++sequencia;clearTimeout(exibicao);pendente=null;
 clearTimeout(adminExpira);token='';tab='';loja=null;lista=[];modal.close();
 root.innerHTML=`<main class="screen"><div class="login"><div class="intro">${logo}<div><div class="heroicon">${icon('card')}</div><h1>Seu ponto,<br>no computador<br>da empresa.</h1><p>Ative o terminal uma vez. Depois, cada colaborador registra a entrada ou a saída com o crachá.</p></div><small class="row">${icon('lock')} Administração com acesso separado</small></div>
 <form class="stack" id="login"><h2>Ativar terminal</h2><p>Use um usuário ativo do Comercial desta empresa. Depois da ativação, basta informar o crachá.</p>
 ${input('CNPJ da empresa','cnpj','','text','inputmode="numeric" maxlength="18" placeholder="00.000.000/0000-00" required')}
 ${input('Nome do computador','terminal','','text','maxlength="60" placeholder="Ex. Recepção" required')}${camposLogin()}
 <label class="inline"><input type="checkbox" name="lembrar" checked>Manter conectado por 1 ano</label>${error}${send('Ativar neste computador '+icon('go'))}</form></div></main>`;
 const cnpj=$('#login [name=cnpj]');
 cnpj.oninput=()=>{
  const pos=cnpj.value.slice(0,cnpj.selectionStart).replace(/\D/g,'').length;
  const numeros=cnpj.value.replace(/\D/g,'').slice(0,14);
  const separadores={2:'.',5:'.',8:'/',12:'-'};
  cnpj.value=Array.from(numeros,(n,i)=>(separadores[i]||'')+n).join('');
  const cursor=Math.min(pos+(pos>2)+(pos>5)+(pos>8)+(pos>12),cnpj.value.length);
  cnpj.setSelectionRange(cursor,cursor);
 };
 ligaForm('#login',async d=>{
  d.lembrar=!!d.lembrar;
  let r=await api('login',d);
  if(r.preparar){
   if(!confirm('Primeiro acesso de '+r.empresa+'. Criar as tabelas complementares do Ponto Web neste banco?'))return;
   await api('login',{...d,preparar:true});
  }
  await carregar();
 });
}
function topo(acao){return `<header class="top">${logo}<div class="company">${esc(loja.empresa)}</div>${acao}</header>`}
function tick(){
 const tempo=$('#hora');if(!tempo)return;
 const d=new Date(relogio+Date.now()-inicio);
 tempo.textContent=d.toISOString().slice(11,19);
 $('#data').textContent=d.toLocaleDateString('pt-BR',{dateStyle:'full',timeZone:'UTC'});
}
async function carregar(){
 try{loja=await api('estado');relogio=Date.parse(loja.agora.slice(0,19)+'Z');inicio=Date.now();terminal()}
 catch(e){if(e.status===401)login();else{root.innerHTML='<main class="screen"><div class="card stack">'+logo+'<h2>Terminal indisponível</h2><p>'+esc(e.message)+'</p>'+btn('Tentar novamente','recarregar')+btn('Ativar outro terminal','login')+'</div></main>'}}
}
function terminal(){
 ++sequencia;
 clearTimeout(adminExpira);clearTimeout(exibicao);token='';administrador='';tab='';lista=[];ajusteAtual=null;ultimaConsulta=null;modal.close();modal.innerHTML='';
 root.innerHTML=topo(btn('Administração','admin','lock'))+`<main class="terminal"><section class="card clockbox"><div class="clock"><small>${esc(loja.terminal)}</small><div><time id="hora"></time></div><p id="data"></p></div><div id="batida"></div><footer class="between"><span id="sinal" class="tag">Terminal conectado</span><small>Horário do servidor da empresa</small></footer></section></main>`;
 tick();cracha();
}
function cracha(){
 if(!$("#batida"))return;
 clearTimeout(exibicao);
 $('#batida').innerHTML=`<form id="marcar" class="stack"><h1>Informe seu crachá</h1><input type="password" aria-label="Crachá" name="cracha" maxlength="50" autocomplete="off" required placeholder="Aproxime o cartão ou digite o número">${error}${send(icon('clock')+' Registrar ponto')}<small>Pressione Enter para confirmar</small></form>`;
 const campo=$('#marcar input');campo.focus();
 ligaForm('#marcar',async d=>{
  if(!pendente||pendente.cracha!==d.cracha)pendente={cracha:d.cracha,evento:crypto.randomUUID()};
  campo.readOnly=true;
  try{
   const r=await api('marcar',pendente);
   pendente=null;
   if(!$('#batida'))return;
   $('#batida').innerHTML=`<section class="receipt"><div class="heroicon">${icon('check')}</div><h2>Ponto registrado</h2><strong>${esc(r.nome)}</strong><h1>${esc(r.movimento)} · ${esc(r.hora)}</h1><p>${fmt(r.dia)} · ${esc(loja.empresa)}</p><small>Protocolo ${esc(r.evento)}</small><div class="buttons">${btn('Imprimir','imprimir')}${btn('Próximo crachá','cracha','go','primary')}</div></section>`;
   exibicao=setTimeout(cracha,8000);
  }catch(e){campo.readOnly=false;campo.select();if(e.status===400)pendente=null;throw e}
 });
}
function abrir(titulo,corpo,pequeno=false){
 modal.className=pequeno?'small':'';
 modal.innerHTML=`<div class="stack"><div class="between"><h2>${titulo}</h2>${btn('Fechar','fechar','x')}</div>${corpo}</div>`;
 modal.showModal();
}
function admin(){
 if($('#marcar')?.dataset.busy)return;
 abrir('Administração',`<form id="adm" class="stack"><p>${esc(loja.empresa)}</p>${camposLogin()}${error}${send('Entrar')}</form>`,true);
 $('#adm input').focus();
 ligaForm('#adm',async d=>{
   const gen=++sequencia;
   const r=await api('admin',d);if(!modal.open||sequencia!==gen)return;
   token=r.token;administrador=r.nome;modal.close();modal.innerHTML='';clearTimeout(exibicao);
   adminExpira=setTimeout(()=>{terminal();msg('Sessão administrativa encerrada.')},20*60000);
   await navegar('resumo');
 });
}
let sequencia=0;
const abas={resumo:['Visão geral','home'],pessoas:['Colaboradores','users'],ajustes:['Ajustes e ocorrências','edit'],escala:['Escalas','clock'],relatorio:['Relatórios','report'],historico:['Histórico','clock'],terminais:['Terminais','pc']};
async function navegar(id,codigo=0){
 const req=++sequencia;
 tab=id;ultimaConsulta=null;ajusteAtual=null;
 root.innerHTML=topo('<strong>'+esc(administrador)+'</strong>'+btn('Voltar ao ponto','voltar','back'))+`<main class="admin"><nav class="nav">${Object.entries(abas).map(([k,[t,i]])=>btn(t,k,i,id===k?'active':'')).join('')}</nav><div class="title between"><h1>${abas[id][0]}</h1><small>${esc(loja.empresa)} · ${fmt(hoje())}</small></div><div id="area"><p>Consultando a loja…</p></div></main>`;
 if(id!=='terminais'){const items=await api('pessoas');if(req!==sequencia||!token)return;lista=items}
 await ({resumo,pessoas,ajustes:()=>ajustes(codigo),escala,relatorio:()=>relatorio(false),historico:()=>relatorio(true),terminais})[id]();
}
function tabela(titulos,corpo){
 return `<div class="scroll" tabindex="0"><table><thead><tr>${titulos.map(t=>'<th>'+t+'</th>').join('')}</tr></thead><tbody>${corpo.map(c=>'<tr>'+c.map((v,i)=>'<td class="'+(['Marcações','Antes','Depois','Motivo','Horários'].includes(titulos[i])?'long':'')+'">'+v+'</td>').join('')+'</tr>').join('')||'<tr><td colspan="'+titulos.length+'">Nenhum registro encontrado.</td></tr>'}</tbody></table></div>`;
}
const stats=itens=>'<div class="stats">'+itens.map(([n,v])=>'<div class="stat card">'+n+'<b>'+esc(v)+'</b></div>').join('')+'</div>';
async function resumo(){
 const d=hoje(),r=await api('relatorio',{inicio:d,fim:d});if(tab!=='resumo')return;
 $('#area').innerHTML=stats([['Colaboradores ativos',lista.filter(x=>x.inativo!=='S').length],['Em jornada',r.filter(x=>x.situacao==='Em jornada').length],['Com marcação',r.filter(x=>x.horas.length).length],['Horas em pares fechados',hm(r.reduce((s,x)=>s+x.total,0))]])+
 '<section class="card"><div class="between"><h2>Movimento de hoje</h2>'+btn('Atualizar','resumo','clock')+'</div>'+tabela(['Colaborador','Situação','Marcações','Previsto','Trabalhado',''],r.map(x=>[esc(x.nome),situacao(x.situacao),esc(x.horas.join(' · '))||'—',hm(x.previsto),hm(x.total),btn('Ver dia','dia-'+x.codigo)]))+'</section>';
}
function pessoas(){
 $('#area').innerHTML='<section class="card"><div class="between"><div class="row"><input type="search" id="busca" placeholder="Nome, código ou crachá" aria-label="Localizar colaborador"></div>'+btn('Novo colaborador','editar-0','users','primary')+'</div><div id="itens"></div></section>';
 const filtrar=()=>$('#itens').innerHTML=tabela(['Código','Nome','Crachá','Carga diária','Situação',''],lista.filter(x=>(x.codigo+' '+x.nome+' '+x.cracha).toLowerCase().includes($('#busca').value.toLowerCase())).map(x=>[x.codigo,esc(x.nome),esc(x.cracha),esc(x.horas),situacao(x.inativo==='S'?'Inativo':'Ativo'),btn('Editar','editar-'+x.codigo,'edit')]));
 $('#busca').oninput=filtrar;filtrar();
}
async function editar(codigo){
 const r=codigo?await api('pessoa',{codigo}):{pessoa:{horas:'08:00',dataAdmissao:hoje()}};
 if(tab!=='pessoas')return;
 const x=r.pessoa;
 const campo=(label,key,type='text',regra='')=>input(label,key,type==='date'?x[key]?.slice(0,10):x[key],type,regra);
 abrir(codigo?'Editar colaborador':'Novo colaborador',`<form class="grid" id="cad">
 ${campo('Nome completo','nome','text','required maxlength="100"')}${campo('CPF','cpf','text','required maxlength="14"')}${campo('Crachá','cracha','text','required maxlength="40"')}
 ${campo('Nascimento','dataNascimento','date','required')}${campo('Admissão','dataAdmissao','date','required')}${campo('Carga diária','horas','time','required')}
 ${campo('Celular','celular')}${campo('CEP','cep')}${campo('Endereço','endereco')}${campo('Número','numeroEndereco')}${campo('Bairro','bairro')}${campo('Complemento','complemento')}${campo('Código da cidade','codCidade','number','min="0"')}${campo('UF','uf','text','maxlength="2"')}
 <label class="inline"><input name="ativo" type="checkbox" ${x.inativo!=='S'?'checked':''}>Ativo</label>
 <div class="wide">${error}</div><div class="wide buttons">${send('Salvar cadastro')}</div></form>`);
 ligaForm('#cad',async d=>{
   d.inativo=d.ativo?'N':'S';d.codCidade=Number(d.codCidade);d.codigo=codigo;
   await api('salvar',{pessoa:d,versao:r.versao||''});modal.close();msg('Cadastro salvo.');await navegar('pessoas');
 });
}
const pessoaFiltro=(todos=false,codigo=0)=>'<label>Colaborador<select name="codigo" required>'+(todos?'<option value="0">Todos</option>':'<option value="">Selecione</option>')+lista.map(x=>'<option value="'+x.codigo+'" '+(x.codigo===codigo?'selected':'')+'>'+esc(x.nome)+' · '+x.codigo+'</option>').join('')+'</select></label>';
const motivo=(s='')=>input('Justificativa','motivo',s,'text','required minlength="5" maxlength="400"');
function ajustes(codigo=0){
 $('#area').innerHTML='<form class="filter card" id="filtro">'+pessoaFiltro(false,codigo)+input('Data','inicio',hoje(),'date','required max="'+hoje()+'"')+send('Consultar dia')+'</form><div id="dia"></div>';
 const f=$('#filtro');
 f.onchange=()=>{$('#dia').innerHTML=''};
 ligaForm('#filtro',async d=>{
  const p={codigo:+d.codigo,inicio:d.inicio},r=await api('dia',p);
  if(!f.isConnected||data(f).codigo!==d.codigo||data(f).inicio!==d.inicio)return;
  const occ=r.ocorrencia;
  $('#dia').innerHTML=`<form class="card stack" id="ajuste"><div class="between"><h2>Horários de ${fmt(d.inicio)}</h2>${btn('Adicionar par','par')}</div>
  <div id="pares" class="digits"></div><small>Deixe em branco apenas os horários finais sem registro. As alterações ficam no histórico.</small>
  ${motivo()}<div class="buttons">${send('Salvar ajuste')}</div></form>
  <form class="card stack" id="ocorrencia"><h2>Ocorrência do dia</h2><div class="grid"><label>Tipo<select name="tipo"><option value="">Sem ocorrência</option>${['Folga','Feriado','Férias','Atestado','Abono','Falta'].map(s=>'<option '+(s===occ?.tipo?'selected':'')+'>'+s+'</option>').join('')}</select></label>${motivo(occ?.motivo)}</div><div class="buttons">${send('Salvar ocorrência')}</div></form>`;
  for(let i=0;i<Math.max(6,r.horas.length);i+=2)par(r.horas[i],r.horas[i+1]);
  for(const [id,op] of [['ajuste','ajustar'],['ocorrencia','ocorrencia']])ligaForm('#'+id,async(v,form)=>{
   let horas=Array.from(form.querySelectorAll('[type=time]'),x=>x.value);while(horas.length&&!horas.at(-1))horas.pop();
   if(horas.includes(''))throw Error('Há um intervalo vazio entre as marcações.');
   if(!confirm('Confirmar a alteração para '+f.elements.codigo.selectedOptions[0].text+' em '+fmt(p.inicio)+'?'))return;
   await api(op,{...p,horas,versao:r.versao,motivo:v.motivo,tipo:v.tipo,evento:crypto.randomUUID()});
   msg('Alteração registrada.');if(f.isConnected)f.requestSubmit();
  });
 });
 if(codigo)f.requestSubmit();
}
function par(a='',b=''){
 const n=1+$('#pares').children.length/2;
 $('#pares').insertAdjacentHTML('beforeend',input('Entrada '+n,'e'+n,a,'time')+input('Saída '+n,'s'+n,b,'time'));
}
function escala(){
 const dias=['Domingo','Segunda','Terça','Quarta','Quinta','Sexta','Sábado'];
 $('#area').innerHTML='<form class="card filter" id="vigencia">'+pessoaFiltro()+input('Vigência a partir de','inicio',hoje(),'date','required')+send('Ver escala')+'</form><div id="semana"></div>';
 const f=$('#vigencia');f.onchange=()=>$('#semana').innerHTML='';
 ligaForm('#vigencia',async d=>{
  const p={codigo:+d.codigo,inicio:d.inicio},r=await api('verescala',p);
  if(!f.isConnected||data(f).codigo!==d.codigo||data(f).inicio!==d.inicio)return;
  const carga=lista.find(x=>x.codigo===p.codigo)?.horas?.slice(0,5)||'08:00';
  $('#semana').innerHTML='<form class="card stack" id="esc"><h2>'+(r.inicio?'Escala vigente desde '+fmt(r.inicio):'Sem escala cadastrada · sugestão de segunda a sexta')+'</h2><p>Informe a carga de cada dia. Use 00:00 nas folgas.</p><div class="digits">'+dias.map((x,i)=>input(x,'d'+i,r.minutos?hm(+r.minutos.split(',')[i]):i===0||i===6?'00:00':carga,'time','required')).join('')+'</div>'+motivo()+'<div class="buttons">'+send('Salvar a partir de '+fmt(p.inicio))+'</div></form>';
  ligaForm('#esc',async v=>{
   await api('escala',{...p,horas:dias.map((_,i)=>v['d'+i]),motivo:v.motivo});msg('Escala salva.');if(f.isConnected)f.requestSubmit();
  });
 });
}
function relatorio(hist){
 const tipos={'':'Todos',pendentes:'Pendências',positivas:'Horas positivas',negativas:'Horas negativas',ocorrencias:'Ocorrências','Em jornada':'Em jornada',Falta:'Faltas',Incompleto:'Incompletos',Registrado:'Registrados'};
 $('#area').innerHTML='<form id="filtro" class="card filter">'+pessoaFiltro(true)+input('De','inicio',hoje().slice(0,8)+'01','date','required')+input('Até','fim',hoje(),'date','required')+(hist?'':'<label>Situação<select name="tipo">'+Object.entries(tipos).map(([k,v])=>'<option value="'+k+'">'+v+'</option>').join('')+'</select></label>')+send('Consultar')+'</form><div id="resultado"></div>';
 ligaForm('#filtro',async(d,f)=>{
  const p={...d,codigo:+d.codigo},r=await api(hist?'historico':'relatorio',p);
  if(!f.isConnected)return;ultimaConsulta=p;
  const cab='<div class="between"><h2>'+fmt(d.inicio)+' a '+fmt(d.fim)+' · '+esc(lista.find(x=>x.codigo===p.codigo)?.nome||'Todos')+'</h2><div class="buttons">'+(hist?'':btn('Excel','excel'))+btn('Imprimir / PDF','imprimir','','primary')+'</div></div><p>'+esc(loja.empresa)+' · CNPJ '+esc(loja.cnpj)+' · '+(hist?'Até 500 eventos recentes':tipos[d.tipo])+'</p>';
  const out=$('#resultado');
  if(hist){
   out.innerHTML='<section class="card">'+cab+tabela(['Registro','Dia','Colaborador','Autor','Ação','Antes','Depois','Motivo'],r.map(x=>[fmt(x.instante)+' '+x.instante.slice(11,19),fmt(x.dia),x.nome,x.autor,x.tipo,x.antes,x.depois,x.motivo].map(esc)))+'</section>';return;
  }
  const soma=fn=>hm(r.reduce((s,x)=>s+fn(x),0)),grupos=new Map();
  for(const x of r){
   const g=grupos.get(x.codigo)||[esc(x.nome),0,0,0,0];g[1]+=x.total;g[2]+=Math.max(0,x.saldo);g[3]+=Math.max(0,-x.saldo);g[4]+=x.saldo||0;grupos.set(x.codigo,g);
  }
  out.innerHTML=stats([['Trabalhado',soma(x=>x.total)],['Excedente',soma(x=>Math.max(0,x.saldo))],['Faltante',soma(x=>Math.max(0,-x.saldo))],['Saldo do período',soma(x=>x.saldo||0)]])+
  '<section class="card stack">'+cab+'<small>Saldo calculado em dias com pares completos ou falta. Horas trabalhadas consideram os pares fechados.</small>'+
  tabela(['Dia','Colaborador','Marcações','Situação','Ocorrência','Previsto','Trabalhado','Saldo'],r.map(x=>[fmt(x.dia),esc(x.nome),esc(x.horas.join(' · ')),situacao(x.situacao),esc(x.ocorrencia),hm(x.previsto),hm(x.total),'<b class="'+(x.saldo<0?'neg':'pos')+'">'+hm(x.saldo)+'</b>']))+
  '<h2>Resumo por colaborador</h2>'+tabela(['Nome','Trabalhado','Excedente','Faltante','Saldo'],Array.from(grupos.values(),([n,...v])=>[n,...v.map(hm)]))+(p.codigo?'<p class="printonly"><br><br>________________________________________　 Colaborador　　　　 ________________________________________　 Responsável</p>':'')+'</section>';
 });
 $('#filtro').requestSubmit();
}
async function terminais(){
 const r=await api('terminais');if(tab!=='terminais')return;
 $('#area').innerHTML='<section class="card stack"><h2>Computadores autorizados</h2><p>Ao revogar o acesso, será preciso ativar o terminal novamente.</p>'+tabela(['Computador','Ativação',''],r.map(x=>[esc(x.nome)+(x.id===loja.id?' · Este computador':''),fmt(x.criado)+' '+x.criado.slice(11,16),btn('Revogar','revogar-'+x.id,'','danger')]))+'</section>';
}
document.addEventListener('click',async e=>{
 const b=e.target.closest('[data-act]');if(!b||b.disabled)return;
 const a=b.dataset.act;b.disabled=true;
 try{
  if(Object.hasOwn(abas,a))await navegar(a);
  else if(a==='voltar')terminal();
  else if(a==='fechar'){++sequencia;modal.close()}
  else if(a==='par')par();
  else if(a==='imprimir')window.print();
  else if(a==='excel'){
   const blob=await api('excel',ultimaConsulta),link=document.createElement('a');
   link.href=URL.createObjectURL(blob);link.download='Espelho-de-ponto.xlsx';link.click();setTimeout(()=>URL.revokeObjectURL(link.href),20000);
  }
  else if(a.startsWith('editar-'))await editar(+a.slice(7));
  else if(a.startsWith('dia-'))await navegar('ajustes',+a.slice(4));
  else if(a.startsWith('revogar-')&&confirm('Revogar o acesso deste computador?')){
   const r=await api('revogar',{evento:a.slice(8)});if(r.atual)login();else await terminais();
  }
  else if(['admin','cracha','login','recarregar'].includes(a))await ({admin,cracha,login,recarregar:carregar})[a]();
 }catch(err){falha(err)}finally{b.disabled=false}
});
modal.addEventListener('close',()=>{if(!modal.open){modal.innerHTML='';$('#marcar input')?.focus()}});
setInterval(tick,1000);
setInterval(async()=>{
 if(!loja||token||modal.open||!$('#sinal')||$('#marcar')?.dataset.busy)return;
 const anterior=loja;
 try{
  const r=await api('estado');if(anterior!==loja||token)return;
  if(r.id!==loja.id){location.reload();return}
  relogio=Date.parse(r.agora.slice(0,19)+'Z');inicio=Date.now();$('#sinal').textContent='Terminal conectado';$('#sinal').className='tag';
 }catch(e){
  if(anterior!==loja||token)return;
  if(e.status===409)location.reload();else if(e.status===401)login();else if($('#sinal')){$('#sinal').textContent='Sem confirmação da loja';$('#sinal').className='tag warn'}
 }
},60000);
if(navigator.platform==='MacIntel'&&navigator.maxTouchPoints>1)root.textContent='Acesso exclusivo para computadores.';
else carregar();

