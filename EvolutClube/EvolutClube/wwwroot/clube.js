"use strict";
const el = id => document.getElementById(id);
const slug = location.pathname.replace(/^\/|\/$/g, "");
const api = "/api/" + encodeURIComponent(slug);
const digitos = valor => valor.replace(/\D/g, "").slice(0,11);
const celularNacional = valor => valor.replace(/\D/g,"").replace(/^55(?=\d{11}$)/,"");
const form = el("adesao");
function mensagem(titulo, texto, tentar=false) {
    form.hidden=true;
    el("estado").hidden=false;
    el("titulo").textContent=titulo;
    el("texto").textContent=texto;
    el("voltar").hidden=!tentar;
}
el("voltar").onclick=() => location.reload();
el("logo").onerror=()=>{el("logo").onerror=null;el("logo").src="/marca.svg";};
function aplicarTema(escura,clara) {
    if (!escura && !clara) return;
    const raiz=document.documentElement;
    const principal=escura || "#156494", destaque=clara || "#0196AA";
    const rgb=cor=>[1,3,5].map(i=>parseInt(cor.slice(i,i+2),16));
    function luz(cor) {
        const [r,g,b]=rgb(cor).map(x=>x/255).map(x=>x<=0.04045?x/12.92:((x+0.055)/1.055)**2.4);
        return 0.2126*r+0.7152*g+0.0722*b;
    }
    function misturar(a,b,f) {
        const canais=rgb(b);
        return "#"+rgb(a).map((v,i)=>Math.round(v*(1-f)+canais[i]*f).toString(16).padStart(2,"0")).join("");
    }
    const texto=cor=>luz(cor)>0.179?"#000000":"#ffffff";
    let tinta=principal;
    while(luz(tinta)>0.14) tinta=misturar(tinta,"#000000",0.1);
    let fim=misturar(principal,destaque,0.32);
    if (texto(fim)!==texto(principal)) fim=principal;
    const cores={principal,destaque,tinta,fim,contraste:texto(principal),selo:texto(destaque),
        fundo:clara?misturar(clara,"#ffffff",0.93):"#F0FEFD"};
    for(const [nome,cor] of Object.entries(cores)) raiz.style.setProperty("--"+nome,cor);
    raiz.classList.add("personalizado");
    document.querySelector('meta[name="theme-color"]').content=principal;
}
async function carregar() {
    const semLoja=()=>mensagem("Qual é a sua loja?", "Abra o link enviado pelo mercado ou leia o QR Code da loja para fazer seu cadastro.");
    if (!/^[a-z0-9][a-z0-9-]{0,59}$/.test(slug)) return semLoja();
    try {
        const resposta=await fetch(api);
        if (resposta.status===404) return semLoja();
        if (!resposta.ok) throw new Error();
        const loja=await resposta.json();
        aplicarTema(loja.corEscura,loja.corClara);
        document.title=loja.nome+" · EvolutClube";
        el("loja").textContent=loja.nome;
        if (loja.logo) el("logo").src=loja.logo;
        el("demo").hidden=!loja.demo;
        el("estado").hidden=true;
        form.hidden=false;
        el("mercado").textContent=loja.nome;
        el("simulado").hidden=!loja.demo;
        el("logoOfertas").onerror=()=>{el("logoOfertas").src="/marca.svg";el("logoOfertas").onerror=null;};
        if (loja.logo) el("logoOfertas").src=loja.logo;
        el("ver").hidden=false;
        window.prepararCelular(loja);
        el("aceiteWhats").checked=false;
        el("opcaoWhats").hidden=!loja.campanhas || !!loja.somenteDelivery;
        window.comprasClube.iniciar(loja);
        abrirOfertas();
    } catch {
        mensagem("Loja indisponível", "Não conseguimos acessar o cadastro da loja agora. Tente novamente em alguns minutos.",true);
    }
}
function mascara(id, formatar) {
    const campo=el(id);
    campo.oninput=()=>{
        const limpar=id==="celular"?celularNacional:digitos;
        let antes=limpar(campo.value.slice(0,campo.selectionStart)).length;
        campo.value=formatar(limpar(campo.value));
        let i=0;
        while (antes && i<campo.value.length) if (/\d/.test(campo.value[i++])) antes--;
        campo.setSelectionRange(i,i);
    };
}
mascara("cpf",v=>v.replace(/^(\d{3})(\d)/,"$1.$2").replace(/(\d{3})(\d)/,"$1.$2").replace(/(\d{3})(\d)/,"$1-$2"));
mascara("celular",v=>v.replace(/^(\d{2})(\d)/,"($1) $2").replace(/(\d{5})(\d)/,"$1-$2"));
function cpfValido(cpf) {
    if (cpf.length!==11 || new Set(cpf).size===1) return false;
    for(let n=9;n<=10;n++) {
        let soma=0;
        for(let i=0;i<n;i++) soma+=Number(cpf[i])*(n+1-i);
        if ((soma*10%11)%10!==Number(cpf[n])) return false;
    }
    return true;
}
function erro(texto,campo) {
    el("erro").textContent=texto;
    el("erro").hidden=false;
    if (campo) el(campo).focus();
}
form.onsubmit=async e=>{
    e.preventDefault();
    const nome=el("nome").value.trim().replace(/\s+/g," ");
    const cpf=digitos(el("cpf").value), celular=celularNacional(el("celular").value);
    if (!/^\p{L}[\p{L} '’.-]* \p{L}[\p{L} '’.-]*$/u.test(nome)) return erro("Digite seu nome e sobrenome.","nome");
    if (!cpfValido(cpf)) return erro("Confira os números do CPF.","cpf");
    if (!/^[1-9]\d9\d{8}$/.test(celular)) return erro("Informe o DDD e os nove dígitos do celular.","celular");
    el("erro").hidden=true;
    const receberWhatsApp=!el("opcaoWhats").hidden && el("aceiteWhats").checked;
    const botao=el("enviar");
    el("aceiteWhats").disabled=true;
    botao.disabled=true;
    botao.textContent="Ativando…";
    try {
        const resposta=await fetch(api+"/ativar",{method:"POST",headers:{"Content-Type":"application/json"},
            body:JSON.stringify({nome,cpf,celular,aceite:el("aceite").checked,receberWhatsApp})});
        if (resposta.status===409) return erro("Confira o CPF informado. Se estiver correto, procure o atendimento da loja para revisar o cadastro ou a adesão.");
        if (resposta.status===429) return erro("Aguarde um minuto antes de tentar novamente.");
        if (resposta.status===400) return erro("Confira os campos e o aceite para continuar.");
        if (!resposta.ok) throw new Error();
        const dados=await resposta.json();
        if (!dados.ativo && !dados.demo) throw new Error();
        form.reset();
        if(window.comprasClube.somente){
            el("chamada").textContent="Entre com o CPF e o celular cadastrados para comprar.";
        } else if(dados.ativo){
            el("chamada").textContent="Cadastro ativo! Informe seu CPF no caixa para aproveitar as ofertas.";
            el("participar").hidden=true;
        }
        if (dados.demo) mensagem("Simulação concluída","Nenhum dado foi salvo.");
        else if(window.comprasClube.somente) mensagem("Cadastro disponível","Volte aos produtos e entre com seu CPF e celular.");
        else if (dados.jaAtivo) mensagem("Seu cadastro já está ativo!",
            "Você já participa do clube desta loja. Basta informar seu CPF no caixa, mesmo se trocar de aparelho.");
        else mensagem("Cadastro ativo!","Na próxima compra, informe seu CPF no caixa para aproveitar os preços do clube.");
        if(receberWhatsApp && dados.ativo && !dados.demo){
            el("texto").textContent+=dados.whatsAppAtivo===true
                ? " Você autorizou o recebimento de ofertas pelo WhatsApp desta loja."
                : " Não foi possível confirmar as ofertas pelo WhatsApp. Confira seu celular com a loja e tente novamente em “Ofertas por WhatsApp”.";
        }
        el("estado").scrollIntoView({block:"center"});
    } catch {
        erro("Não foi possível confirmar a ativação. Tente novamente em alguns minutos.");
    } finally {
        el("aceiteWhats").disabled=false;
        botao.disabled=false;
        botao.textContent=window.comprasClube.somente?"Cadastrar":"Ativar meu cadastro →";
    }
};
const moeda=new Intl.NumberFormat("pt-BR",{style:"currency",currency:"BRL"});
const chave=t=>t.normalize("NFD").replace(/[\u0300-\u036f]/g,"").toLowerCase();
let ofertas=[], anterior="", ocupado=false, timer;
function mostrar() {
    const filtro=chave(el("buscar").value.trim());
    const itens=ofertas.filter(p=>chave(p.nome).includes(filtro) || String(p.codigo)===filtro);
    el("quantidade").textContent=itens.length+(itens.length===1?" oferta":" ofertas");
    el("aviso").hidden=itens.length>0;
    el("aviso").textContent=ofertas.length?"Nenhuma oferta encontrada para essa busca.":"A loja está sem ofertas do clube no momento.";
    const grupo=document.createDocumentFragment();
    for (const p of itens) {
        const card=el("item").content.firstElementChild.cloneNode(true);
        const foto=card.querySelector("img");
        if(p.foto){
            foto.onerror=()=>{foto.onerror=null;foto.src="/marca.svg";};
            foto.src=api+"/foto/"+p.codigo;
        }
        card.querySelector("b").textContent="Poupe "+moeda.format(p.normal-p.clube);
        card.querySelector("h3").textContent=p.nome;
        card.querySelector("s").textContent=moeda.format(p.normal);
        card.querySelector("strong").textContent=moeda.format(p.clube);
        card.querySelector("small").textContent=p.unidade?"/ "+p.unidade:"";
        grupo.append(card);
    }
    el("produtos").replaceChildren(grupo);
}
async function atualizar() {
    if(window.comprasClube?.ativo) return;
    if(ocupado || document.hidden || el("vitrine").hidden) return;
    clearTimeout(timer);
    ocupado=true;
    el("atualizar").disabled=true;
    const controle=new AbortController();
    const limite=setTimeout(()=>controle.abort(),15000);
    try {
        const r=await fetch(api+"/ofertas",{cache:"no-store",signal:controle.signal});
        if (!r.ok) throw new Error();
        const lista=await r.json();
        if(window.comprasClube.ativo) return;
        const atual=JSON.stringify(lista);
        if (atual!==anterior) {
            ofertas=lista;
            mostrar();
            anterior=atual;
        }
        el("hora").textContent="Atualizado às "+new Date().toLocaleTimeString("pt-BR");
    } catch {
        if(window.comprasClube.ativo) return;
        anterior="";
        ofertas=[];
        el("produtos").replaceChildren();
        el("hora").textContent="";
        el("quantidade").textContent="";
        el("aviso").hidden=false;
        el("aviso").textContent="Preços indisponíveis. Vamos tentar novamente em alguns segundos.";
    } finally {
        clearTimeout(limite);
        ocupado=false;
        el("atualizar").disabled=false;
        timer=setTimeout(atualizar,10000);
    }
}
function abrirOfertas(){
    el("cadastro").hidden=true;
    el("vitrine").hidden=false;
    window.scrollTo(0,0);
    atualizar();
}
el("ver").onclick=abrirOfertas;
el("participar").onclick=()=>{
    el("cadastro").hidden=false;
    el("vitrine").hidden=true;
    window.scrollTo(0,0);
};
el("atualizar").onclick=atualizar;
el("buscar").oninput=()=>{if(anterior) mostrar();};
document.addEventListener("visibilitychange",atualizar);
window.addEventListener("online",atualizar);
navigator.serviceWorker?.addEventListener("message",e=>{
    if(e.data?.acao==="ofertas" && e.data.slug===slug){
        if(!form.hidden && !el("vitrine").hidden) abrirOfertas();
        else if(el("vitrine").hidden) orientarRetorno();
        else abrirOfertas();
    }
});
function orientarRetorno(){
    if(!form.hidden && (el("cpf").value || el("nome").value || el("celular").value)) return;
    abrirOfertas();
}
window.addEventListener('DOMContentLoaded',carregar);
