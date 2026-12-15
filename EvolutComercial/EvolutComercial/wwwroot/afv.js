'use strict';
(()=>{
const $=id=>document.getElementById(id), form=$('pedido');
if(!form)return;
const moeda=new Intl.NumberFormat('pt-BR',{style:'currency',currency:'BRL'});
const dinheiro=v=>moeda.format(v), numero=v=>v.toLocaleString('pt-BR',{maximumFractionDigits:3});
const itens=new Map();
let cliente,formas=[],lista,timer,buscaId=0,envio,travado=false;
function el(tag,txt,classe){
    const n=document.createElement(tag);
    if(txt!=null)n.textContent=txt;
    if(classe)n.className=classe;
    return n;
}
function botao(txt,acao,label){
    const b=el('button',txt);
    b.type='button';
    if(label)b.setAttribute('aria-label',label);
    b.onclick=acao;
    return b;
}
function descricao(nome,detalhe){
    const span=el('span');
    span.append(el('b',nome),el('small',detalhe));
    return span;
}
function linha(nome,detalhe,valor){
    const div=el('div',null,'linha');
    div.append(descricao(nome,detalhe),el('strong',valor));
    return div;
}
function url(handler,params={}){
    return location.pathname+'?'+new URLSearchParams({handler,...params});
}
async function api(path,options){
    const r=await fetch(path,options);
    if(r.redirected||r.status===401||r.status===403)throw Error('Sessão ou acesso inválido. Entre novamente e confira seus pedidos.');
    if(r.status===400){
        const msg=await r.text();
        const erro=Error(msg && msg.length<300 && !msg.includes('<')?msg:'Atualize a página e confira os campos.');
        erro.validacao=true;
        throw erro;
    }
    if(!r.ok)throw Error('Não foi possível consultar a loja. Tente novamente.');
    return r.json();
}
const tokenFormulario=()=>form.elements.namedItem('__RequestVerificationToken').value;
const ler=(lista,q='')=>api(url('Busca'),{
    method:'POST',body:new URLSearchParams({lista,q,__RequestVerificationToken:tokenFormulario()})
});
const forma=()=>formas.find(f=>f.codigo===Number($('forma').value));
const condicao=f=>f.nome+(f.parcelas>1?' · '+f.parcelas+'x':'')+(f.tipo==='CRD'?' · '+f.dias+' dias':'');
async function carregar(){
    const campo=$('forma');
    campo.disabled=$('atualizar').disabled=true;
    formas=[];
    campo.replaceChildren(new Option('Consultando…',''));
    try{
        formas=await ler('formas');
        campo.replaceChildren(new Option(formas.length?'Escolha a forma':'Sem formas AFV cadastradas',''));
        for(const f of formas)campo.add(new Option(condicao(f),f.codigo));
        campo.disabled=!formas.length;
    }catch{campo.replaceChildren(new Option('Falha ao buscar. Atualize.',''))}
    finally{$('atualizar').disabled=false}
}
async function recentes(){
    const painel=$('recentes');
    painel.textContent='Consultando…';
    $('reler').disabled=true;
    try{
        const pedidos=await ler('recentes');
        painel.replaceChildren();
        if(!pedidos.length)painel.textContent='Nenhum pedido AFV pelo Comercial Web neste período.';
        for(const p of pedidos)painel.append(linha(p.cliente,'#'+p.numero+' · '+p.data+' · '+(p.situacao==='P'?'Pendente':'Situação '+p.situacao),dinheiro(p.total)));
    }catch(e){painel.textContent=e.message}
    finally{$('reler').disabled=false}
}
function centavos(p){
    return Math.floor((Math.round(p.preco*100)*Math.round(p.quantidade*1000)+500)/1000);
}
const soma=()=>Array.from(itens.values()).reduce((v,p)=>v+centavos(p),0)/100;
function atualizar(){
    $('total').textContent=dinheiro(soma());
    $('contagem').textContent=itens.size?'('+itens.size+')':'';
    $('alerta').textContent='';
}
function desenhar(){
    const area=$('itens');
    area.replaceChildren();
    if(!itens.size)area.textContent='Adicione produtos para montar o pedido.';
    for(const p of itens.values()){
        const l=linha(p.nome,'Cód. '+p.codigo+' · '+dinheiro(p.preco)+' / '+p.unidade,dinheiro(centavos(p)/100));
        const a=el('div',null,'ajuste'),q=el('input');
        q.inputMode=p.fracionado?'decimal':'numeric';
        q.maxLength=10;
        q.setAttribute('aria-label','Quantidade de '+p.nome);
        const preencher=()=>q.value=String(p.quantidade).replace('.',',');
        preencher();
        if(!p.quantidade)q.setCustomValidity('Informe uma quantidade válida.');
        q.onfocus=()=>q.select();
        q.oninput=()=>{
            const valor=q.value.trim().replace(',','.');
            const ok=(p.fracionado?/^\d+(\.\d{1,3})?$/:/^\d+$/).test(valor)&&Number(valor)>0&&Number(valor)<1000000;
            q.setCustomValidity(ok?'':p.fracionado?'Informe uma quantidade positiva com até 3 casas decimais.':'Informe uma quantidade inteira positiva.');
            p.quantidade=ok?Number(valor):0;
            l.lastChild.textContent=dinheiro(centavos(p)/100);
            atualizar();
        };
        function somar(d){
            if(p.quantidade+d<=0||p.quantidade+d>=1000000)return;
            p.quantidade=Math.round((p.quantidade+d)*1000)/1000;
            preencher();q.oninput();
        }
        const remover=botao('Remover',()=>{itens.delete(p.codigo);desenhar()},'Remover '+p.nome);
        remover.className='remover';
        a.append(botao('−',()=>somar(-1),'Diminuir '+p.nome),q,botao('+',()=>somar(1),'Aumentar '+p.nome),remover);
        area.append(l,a);
    }
    atualizar();
}
function escolher(x){
    if(lista==='clientes'){
        cliente=x;
        $('cliente').replaceChildren(descricao(x.nome,[x.apelido,x.telefone,x.endereco].filter(Boolean).join(' · ')));
        $('clientes').textContent='Trocar';
    }else{
        const quantidade=Math.round(((itens.get(x.codigo)?.quantidade||0)+1)*1000)/1000;
        if(quantidade>=1000000||(!itens.has(x.codigo)&&itens.size>=500)){
            $('aviso').textContent='Limite do pedido atingido.';return;
        }
        itens.set(x.codigo,{...x,quantidade});
        desenhar();
    }
    $('busca').close();
    atualizar();
}
function pesquisar(){
    const token=++buscaId,area=$('resultados'),aviso=$('aviso');
    clearTimeout(timer);
    area.replaceChildren();
    aviso.textContent='Consultando…';
    timer=setTimeout(async()=>{
        try{
            const dados=await ler(lista,$('termo').value);
            if(token!==buscaId)return;
            aviso.textContent=dados.length===40?'Primeiros 40 resultados. Refine sua busca.':dados.length?'Selecione para incluir no pedido.':'Nenhum cadastro encontrado.';
            for(const x of dados){
                const b=botao(null,()=>escolher(x));
                b.className='linha';
                if(x.foto){
                    const img=el('img');img.alt='';img.loading='lazy';
                    img.onerror=()=>img.remove();
                    img.src=url('Foto',{codigo:x.codigo});
                    b.append(img);
                }
                const info=lista==='clientes'?[x.apelido,x.endereco,x.telefone]:[x.secao,'Estoque '+numero(x.estoque)+' '+x.unidade];
                b.append(descricao(x.nome,['Cód. '+x.codigo,...info].filter(Boolean).join(' · ')));
                if(lista==='produtos')b.append(el('strong',dinheiro(x.preco)));
                area.append(b);
            }
        }catch(e){if(token===buscaId)aviso.textContent=e.message}
    },220);
}
for(const tipo of ['clientes','produtos'])$(tipo).onclick=()=>{
    lista=tipo;
    $('titulo').textContent=tipo==='clientes'?'Buscar cliente':'Adicionar produto';
    $('termo').placeholder=tipo==='clientes'?'Nome, código ou CPF/CNPJ':'Descrição, código ou EAN';
    $('termo').value='';
    $('busca').showModal();
    $('termo').focus();
    pesquisar();
};
$('termo').oninput=pesquisar;
$('busca').onclose=()=>{clearTimeout(timer);buscaId++};
document.querySelectorAll('[data-fechar]').forEach(b=>b.onclick=()=>b.closest('dialog').close());
form.onsubmit=e=>{
    e.preventDefault();
    if(travado)return;
    const f=forma(),entrega=$('modalidade').value==='E',nota=$('nota').value.trim();
    const alerta=$('alerta');
    if(!cliente||!itens.size||!f){alerta.textContent='Escolha cliente, produtos e pagamento.';return}
    const produtos=Array.from(itens.values());
    if(produtos.some(p=>!centavos(p))){alerta.textContent='Confira as quantidades e os valores.';return}
    const resumo=$('resumo');
    resumo.replaceChildren(el('p',cliente.nome),el('small',entrega?'Entrega · '+cliente.endereco:'Retirada na loja'));
    for(const p of produtos)resumo.append(linha(p.nome,numero(p.quantidade)+' '+p.unidade+' × '+dinheiro(p.preco),dinheiro(centavos(p)/100)));
    if(nota)resumo.append(el('p',nota));
    resumo.append(linha('Total',condicao(f),dinheiro(soma())),el('p','O pedido ficará pendente para importação no PDV.'));
    envio=JSON.stringify({chave:form.dataset.chave,cliente:cliente.codigo,forma:f.codigo,tipo:f.tipo,
        parcelas:f.parcelas,dias:f.dias,entrega,nota,total:soma(),itens:produtos.map(({codigo,quantidade,preco})=>({codigo,quantidade,preco}))});
    $('erro').textContent='';
    $('revisao').showModal();
};
$('revisao').oncancel=e=>{if(travado)e.preventDefault()};
$('confirmar').onclick=async()=>{
    const b=$('confirmar');
    if(b.disabled)return;
    travado=b.disabled=$('editar').disabled=true;
    b.textContent='Enviando…';
    $('erro').textContent='';
    const controle=new AbortController(),tempo=setTimeout(()=>controle.abort(),50000);
    try{
        const pedido=await api(url('Confirmar'),{method:'POST',signal:controle.signal,body:envio,
            headers:{'Content-Type':'application/json',RequestVerificationToken:tokenFormulario()}});
        if(!pedido.numero)throw Error();
        form.hidden=true;
        $('revisao').close();
        $('sucesso').hidden=false;
        $('sucesso').firstElementChild.textContent='Pedido #'+pedido.numero+(pedido.repetido?' já registrado':' enviado');
        $('sucesso').querySelector('p').textContent=cliente.nome+' · '+dinheiro(pedido.total)+(pedido.repetido?' · Confira a situação abaixo.':' · Pendente de importação no PDV.');
        window.scrollTo(0,0);
        recentes();
    }catch(e){
        b.disabled=false;
        if(e.validacao){
            travado=$('editar').disabled=false;
            $('erro').textContent=e.message;
            b.textContent='Enviar ao PDV';
        }else{
            $('erro').textContent='Sem confirmação. Tente novamente com o mesmo pedido. Se a sessão expirou, entre novamente e confira os pedidos recentes antes de criar outro.';
            b.textContent='Tentar novamente';
        }
    }finally{clearTimeout(tempo)}
};
$('atualizar').onclick=carregar;
$('reler').onclick=recentes;
window.addEventListener('pageshow',e=>{if(e.persisted)location.reload()});
desenhar();
carregar();
recentes();
})();
