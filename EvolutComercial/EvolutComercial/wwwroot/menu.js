'use strict';
const $=s=>document.querySelector(s), all=s=>Array.from(document.querySelectorAll(s));
const el=(tag,text)=>{const e=document.createElement(tag);e.textContent=text;return e};
const drawer=$('#drawer');
$('#menu').onclick=()=>drawer.showModal();
for(const d of all('dialog')){
 d.querySelector('[data-close]').onclick=()=>d.close();
 d.addEventListener('click',e=>{
    const r=d.getBoundingClientRect();
    if(e.target===d&&(e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom)) d.close();
 });
}
window.addEventListener('pageshow',e=>{if(e.persisted) location.reload()});
const form=$('#filtros');
if(form) iniciar();
function iniciar(){
 const nome=k=>form.elements.namedItem(k);
 const aviso=$('#status'),modal=$('#modal'),tipo=$('#tipo'),termo=$('#termo');
 const campos=['clientes','produtos','familias','fornecedores'];
 const escolhas=Object.fromEntries(campos.map(k=>[k,new Map()]));
 const colunas=all('thead th').slice(2).map(x=>x.textContent);
 const fmt=(n,d=2)=>Number(n).toLocaleString('pt-BR',{minimumFractionDigits:d,maximumFractionDigits:d});
 const data=s=>s.split('-').reverse().join('/');
 const titulo=k=>tipo.querySelector('option[value="'+k+'"]').textContent;
 const habilitado=k=>(k!=='familias'||nome('detalhe').value==='familia') && (k!=='clientes'||nome('detalhe').value!=='fornecedor');
 let atual,resultado,pagina=0,sequencia=0,buscaId=0,timer,pendente;
 const tamanho=50;
 async function requisicao(url,opcoes={}){
    const resp=await fetch(url,opcoes);
    if(resp.redirected||resp.status===401){location.assign('/login');throw Error('Entre novamente.')}
    if(resp.status===403) throw Error('Acesso não autorizado para este usuário.');
    if(resp.status===429) throw Error('Aguarde um minuto antes de tentar novamente.');
    if(resp.status===400) throw Error((await resp.text()).slice(0,160)||'Confira os filtros e atualize a página.');
    if(!resp.ok) throw Error('Não foi possível consultar a empresa. Tente novamente.');
    return resp;
 }
 const post=(f,modo='',signal)=>requisicao('/Menu?handler=Dados&modo='+modo,{
   method:'POST',signal,headers:{'Content-Type':'application/json',RequestVerificationToken:nome('__RequestVerificationToken').value},body:JSON.stringify(f)
 });
 for(const box of all('.multi')){
    const todos=box.querySelector('.todas'),opcoes=Array.from(box.querySelectorAll('input[name]'));
    const contar=()=>{
       const n=opcoes.filter(c=>c.checked).length;
       todos.checked=n===opcoes.length; todos.indeterminate=n>0&&!todos.checked;
       box.querySelector('b').textContent=todos.checked?'Todas':n+' de '+opcoes.length;
    };
    box.onchange=e=>{if(e.target===todos)opcoes.forEach(c=>c.checked=todos.checked);contar()};
    box.ontoggle=()=>{if(box.open) all('.multi').filter(c=>c!==box).forEach(c=>c.open=false)};
    contar();
    document.addEventListener('click',e=>{if(!box.contains(e.target))box.open=false});
 }
 function chips(){
   for(const destino of [$('#chips'),$('#escolhas')]){
    destino.replaceChildren();
    for(const k of campos.filter(habilitado))for(const [id,text] of escolhas[k]){
       const b=el('button',titulo(k)+' · '+text+' ×');b.type='button';
       b.onclick=()=>{escolhas[k].delete(id);chips();if(modal.open) pesquisar()};
       destino.append(b);
    }
   }
   tipo.querySelector('[value=familias]').hidden=!habilitado('familias');
      tipo.querySelector('[value=clientes]').hidden=!habilitado('clientes');
   $('#fornNota').hidden=habilitado('clientes');
   if(!habilitado(tipo.value))tipo.value=habilitado('clientes')?'clientes':'produtos';
 }
 async function pesquisar(){
    const id=++buscaId,k=tipo.value,lista=$('#sugestoes');
    termo.placeholder=k==='produtos'?'Código, EAN ou descrição':'Código ou nome';
    lista.textContent='Buscando…';
    try{
       const rows=await (await requisicao('/Menu?handler=Busca&tipo='+k+'&termo='+encodeURIComponent(termo.value))).json();
       if(id!==buscaId)return;
       lista.textContent=rows.length?'':'Nenhum cadastro encontrado.';
       for(const x of rows){
          const text=x.id+' - '+x.nome;
          const l=el('label',text),c=document.createElement('input');c.type='checkbox';c.checked=escolhas[k].has(x.id);
          c.onchange=()=>{if(c.checked)escolhas[k].set(x.id,text);else escolhas[k].delete(x.id);chips()};
          l.prepend(c);lista.append(l);
       }
       if(rows.length===60)lista.append(el('p','Refine a pesquisa para ver outros resultados.'));
    }catch(e){if(id===buscaId)lista.textContent=e.message}
 }
 termo.oninput=()=>{clearTimeout(timer);buscaId++;timer=setTimeout(pesquisar,320)};
 tipo.onchange=()=>{termo.value='';pesquisar()};
 $('#extras').onclick=()=>{
   $('#tituloModal').textContent='Filtros adicionais';$('#opcionais').hidden=false;$('#info').hidden=true;
   termo.value='';chips();modal.showModal();pesquisar();
 };
 $('#aplicar').onclick=()=>{modal.close();form.requestSubmit()};
 nome('detalhe').onchange=chips;
 form.onreset=()=>setTimeout(()=>{
   for(const k of campos)escolhas[k].clear();
   nome('de').value=nome('ate').value=form.dataset.hoje;
   nome('detalhe').value='produto';chips();
   all('.multi').forEach(c=>{c.open=false;c.onchange({target:null})});chips();
   pendente?.abort();sequencia++;aviso.textContent='';$('#relatorio').hidden=true;
 },0);
 async function informacoes(l){
    const info=$('#info');info.hidden=false;$('#opcionais').hidden=true;
    $('#tituloModal').textContent=l.nome;info.textContent='Buscando…';modal.showModal();
    const id=++buscaId;
    try{
        const r=await (await post({...atual,produto:l.codigo},'produto')).json();
        if(id!==buscaId)return;
        info.textContent='Empresas selecionadas · '+data(atual.de)+' a '+data(atual.ate);
        for(const [t,rows] of [['Estoque atual',r.estoque],['Quantidade vendida por cliente',r.clientes]]){
            info.append(el('h3',t));
            for(const x of rows){const p=el('p',x.nome);p.append(el('strong',fmt(x.qtd)));info.append(p)}
            if(!rows.length)info.append(el('p','Sem registros.'));
        }
    }catch(e){info.textContent=e.message}
 }
 const numero=(v,i,total=false)=>fmt(v,i>7?0:i===0&&!total?(atual.detalhe==='produto'?1:0):2);
 function linha(l,n,total=false){
    const tr=document.createElement('tr'),td=el('td',l.nome);
    tr.append(el('td',n),td);
    const card=document.createElement('details'),s=el('summary',total?l.nome:n+'. '+l.nome);
    s.append(el('strong','R$ '+fmt(l.valores[5])));card.append(s);
    for(const [i,v] of l.valores.entries()){
       const texto=numero(v,i,total);
       const cell=el('td',texto); if(v<0)cell.className='neg';tr.append(cell);
       const p=el('p',colunas[i]);p.append(el('strong',texto));card.append(p);
    }
    if(l.codigo!=null){
       const link=el('button',l.nome);link.onclick=()=>informacoes(l);td.replaceChildren(link);
       const b=el('button','Estoque e vendas por cliente');b.onclick=link.onclick;card.append(b);
    }
    $(total?'tfoot':'tbody').append(tr);$('#linhas').append(card);
 }
 function render(impressao=false){
    const rows=resultado.linhas;
    $('tbody').replaceChildren();$('tfoot').replaceChildren();$('#linhas').replaceChildren();
    const de=impressao?0:pagina*tamanho;
    const ate=impressao?rows.length:Math.min(de+tamanho,rows.length);
    for(let i=de;i<ate;i++)linha(rows[i],i+1);
    linha({nome:'Total geral',valores:resultado.totais},rows.length,true);
    $('#paginas').hidden=rows.length<=tamanho;$('#anterior').disabled=!pagina;$('#proxima').disabled=ate===rows.length;
    $('#paginas span').textContent=(de+1)+'–'+ate+' de '+rows.length;
    $('.grid').scrollTop=0;
 }
 function paginar(n){pagina+=n;render();$('#relatorio').scrollIntoView()}
 $('#anterior').onclick=()=>paginar(-1);$('#proxima').onclick=()=>paginar(1);
 $('#print').onclick=()=>window.print();
 window.addEventListener('beforeprint',()=>{if(resultado)render(true)});
 window.addEventListener('afterprint',()=>{if(resultado)render()});
 $('#xls').onclick=async()=>{
    const b=$('#xls');b.disabled=true;
    try{
      const resp=await post(atual,'excel');
      const link=document.createElement('a');link.href=URL.createObjectURL(await resp.blob());link.download='ABC-Vendas.xlsx';link.click();
      setTimeout(()=>URL.revokeObjectURL(link.href),30000);
    }catch(e){aviso.textContent=e.message}finally{b.disabled=false}
 };
 form.onsubmit=async e=>{
   e.preventDefault();all('.multi').forEach(c=>c.open=false);
   const id=++sequencia;
   pendente?.abort();pendente=new AbortController();
   const fd=new FormData(form);
   const f={de:fd.get('de'),ate:fd.get('ate'),detalhe:fd.get('detalhe'),ordem:Number(fd.get('ordem')),desc:fd.has('desc'),
    empresas:fd.getAll('empresas').map(Number),secoes:fd.getAll('secoes').map(Number)};
   for(const k of campos) f[k]=habilitado(k)?Array.from(escolhas[k].keys()):[];
   const nomeDetalhe=nome('detalhe').selectedOptions[0].textContent;
   $('#relatorio').hidden=true;aviso.textContent='Consultando vendas…';
   try{
     if(f.de>f.ate)throw Error('A data inicial deve ser anterior ou igual à final.');
     if(!f.empresas.length||!f.secoes.length)throw Error('Selecione pelo menos uma empresa e uma seção.');
     const dados=await (await post(f,'',pendente.signal)).json();if(id!==sequencia)return;
     resultado=dados;atual=f;pagina=0;
     if(!dados.linhas.length){filtros(true);aviso.textContent='Nenhuma venda encontrada para esses filtros.';return}
     aviso.textContent='';$('#titulo').textContent='ABC de Vendas · '+nomeDetalhe;
     $('#agrupamento').textContent=nomeDetalhe;
     $('#periodo').textContent=data(f.de)+' a '+data(f.ate)+' · '+dados.linhas.length+' registro(s)';
     $('#resumo').replaceChildren();
     for(const i of [5,3,7,8]){
        const a=el('article',['Venda total','Custo total','Lucro total','Margem'][[5,3,7,8].indexOf(i)]);
        a.append(el('strong',i===8?fmt(dados.totais[i],0)+'%':'R$ '+fmt(dados.totais[i])));
        $('#resumo').append(a);
     }
     $('#relatorio').hidden=false;render();if(matchMedia('(max-width:760px)').matches)filtros(false);
   }catch(e){if(id===sequencia){filtros(true);aviso.textContent=e.message}}
 };
 const botao=$('#mostrarFiltros');
 function filtros(aberto){
    form.classList.toggle('recolhido',!aberto);
    botao.setAttribute('aria-expanded',String(aberto));
    botao.textContent=aberto?'Ocultar filtros':'Mostrar filtros';
 }
 botao.onclick=()=>filtros(form.classList.contains('recolhido'));
 chips();form.requestSubmit();
}
