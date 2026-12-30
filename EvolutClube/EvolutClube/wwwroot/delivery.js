"use strict";
window.comprasClube=(()=>{
    const modal=el("pedido"), cesta=new Map(), painel=el("produtos");
    const dinheiro=v=>moeda.format(v);
    const situacoes={P:"Pendente",A:"Aprovado",S:"Em separação",F:"Aguardando finalização",I:"Finalizado",CON:"Finalizado",R:"Reprovado",REP:"Reprovado",C:"Cancelado",CAN:"Cancelado"};
    let ativo=false,somente=false,logado=false,taxa=null,lista=[],requisicao=0,buscaTimer,retomar,pendente,envio=false,demo=false;
    let titulo,chamada;
    const texto=(tag,t)=>{const n=document.createElement(tag); n.textContent=t; return n;};
    function botao(t,acao){const b=texto("button",t); b.type="button"; b.onclick=acao; return b;}
    function feedback(t=""){el("feedback").textContent=t;el("feedback").hidden=!t;if(t) modal.scrollTop=0;}
    function abrir(id,t){
        for(const nome of ["loginClube","historico","revisao","finalizar"]) el(nome).hidden=id!==nome;
        feedback();el("etapa").textContent=t;
        if(!modal.open) modal.showModal();
        modal.scrollTop=0;
    }
    function sessao(ok){logado=ok;el("conta").textContent=ok?"Sair":"Entrar";}
    function login(acao){
        retomar=acao; sessao(false);
        abrir("loginClube","Entrar na loja");
    }
    const post=(url,dados)=>fetch(api+url,{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(dados)});
    el("loginClube").onsubmit=async e=>{
        e.preventDefault();
        const cpf=digitos(el("cpfLogin").value),celular=celularNacional(el("telLogin").value);
        if(!cpfValido(cpf)||!/^\d{2}9\d{8}$/.test(celular)) return feedback("Confira o CPF e o celular com DDD.");
        const b=el("loginClube").querySelector("button");b.disabled=true;
        try{
            const r=await post("/entrar",{cpf,celular});
            if(r.status===401) return feedback("Confira o CPF e o celular cadastrados na loja ou faça seu cadastro.");
            if(!r.ok) throw Error();
            sessao(true);el("loginClube").reset();
            if(modal.open) {modal.close();retomar?.();}
        }catch{feedback("Não foi possível entrar. Tente novamente em um minuto.");}
        finally{b.disabled=false;}
    };
    el("conta").onclick=async()=>{
        if(!logado) return login();
        try{
            if(!(await post("/sair",{})).ok) throw Error();
            sessao(false);cesta.clear();pendente=null;limparCompra();el("historico").replaceChildren();render();
        }catch{alert("Não foi possível sair. Tente novamente.");}
    };
    el("novo").onclick=()=>{
        modal.close();el("participar").click();form.hidden=false;el("estado").hidden=true;
        el("cpf").value=el("cpfLogin").value;el("celular").value=el("telLogin").value;
    };
    el("fechar").onclick=()=>modal.close();
    modal.oncancel=e=>{if(envio)e.preventDefault();};
    const subtotal=()=>[...cesta.values()].reduce((s,i)=>s+Math.round(i.quantidade*1000*Math.round(i.preco*100)/1000),0)/100;
    function sacola(){
        el("sacola").hidden=!cesta.size;
        el("sacola").textContent="Ver carrinho ("+cesta.size+")  ·  "+dinheiro(subtotal());
    }
    function alterar(p,q){
        if(q>0 && (q>p.estoque || q>999 || (!p.fracao&&!Number.isInteger(q)) || Math.round(q*p.preco*100)<1))
            return alert("Confira a quantidade. Disponível até "+Math.min(999,p.estoque)+" "+p.unidade+".");
        if(!cesta.has(p.codigo)&&cesta.size>=100)return alert("Limite de 100 produtos por pedido.");
        if(q>0)cesta.set(p.codigo,{...p,quantidade:q});else cesta.delete(p.codigo);
        render();
    }
    function render(){
        sacola(); if(!ativo)return;
        painel.replaceChildren();
        for(const p of lista){
            const card=el("item").content.firstElementChild.cloneNode(true);
            const img=card.querySelector("img");
            if(p.foto){img.onerror=()=>{img.onerror=null;img.src="/marca.svg";};img.src=api+"/foto/"+p.codigo+"?delivery=true";}
            card.querySelector("h3").textContent=p.nome;
            const selo=card.querySelector("b"),antigo=card.querySelector("s");
            selo.hidden=antigo.hidden=p.preco>=p.normal;
            selo.textContent="Poupe "+dinheiro(p.normal-p.preco);
            antigo.textContent=dinheiro(p.normal);
            card.querySelector("strong").textContent=dinheiro(p.preco);
            card.querySelector("small").textContent="/ "+p.unidade;
            const atual=cesta.get(p.codigo);
            const b=botao(atual?atual.quantidade+" "+p.unidade+" · Editar":"Adicionar",()=>{
                if(atual)return revisar();
                const q=p.fracao?Math.min(1,Math.floor(p.estoque*1000)/1000):1;
                alterar(p,q);if(p.fracao)revisar();
            });
            card.append(b);painel.append(card);
        }
    }
    async function carregarLista(mais=false){
        if(!ativo)return;
        const numero=++requisicao;
        const depois=mais?lista[lista.length-1].codigo:0;
        el("mais").hidden=true;el("aviso").hidden=false;el("aviso").textContent="Consultando produtos…";
        if(!mais){lista=[];render();}
        try{
            const r=await fetch(api+"/delivery?depois="+depois+"&busca="+encodeURIComponent(el("buscar").value.trim()));
            if(!r.ok)throw Error();
            const d=await r.json();if(numero!==requisicao||!ativo)return;
            taxa=d.taxa;sessao(d.logado);lista=lista.concat(d.itens);render();
            el("aviso").hidden=!!lista.length; el("aviso").textContent="Nenhum produto disponível para esta busca.";
            el("mais").hidden=!d.mais;
            el("quantidade").textContent=lista.length+" produto(s)";
            el("hora").textContent=taxa==null?"Somente retirada":"Entrega · "+dinheiro(taxa);
        }catch{if(numero===requisicao)el("aviso").textContent="Não foi possível carregar. Toque em Atualizar.";}
    }
    function alternar(){
        ativo=!ativo;requisicao++;clearTimeout(timer);clearTimeout(buscaTimer);
        el("buscar").value="";el("buscar").placeholder=ativo?"Produto, seção ou código":"Buscar nas ofertas";
        el("modo").textContent=ativo?"Ver ofertas do clube":"Comprar por delivery";
        document.querySelector(".faixa h1").textContent=ativo?"Delivery":titulo;
        el("chamada").textContent=ativo?"Escolha seus produtos e entre para finalizar a compra.":chamada;
        el("mais").hidden=true;el("atualizar").disabled=false;
        el("buscar").oninput=()=>{if(!ativo)return mostrar();clearTimeout(buscaTimer);buscaTimer=setTimeout(()=>carregarLista(),350);};
        el("atualizar").onclick=()=>ativo?carregarLista():atualizar();
        if(ativo)carregarLista();else{mostrar();atualizar();}
    }
    el("mais").onclick=()=>carregarLista(true);
    function revisar(){
        if(!cesta.size)return modal.close();
        abrir("revisao","Seu carrinho");
        const box=el("revisao");box.replaceChildren();
        for(const p of cesta.values()){
            const linha=document.createElement("section");
            const q=document.createElement("input");
            q.type="number";q.inputMode=p.fracao?"decimal":"numeric";q.step=p.fracao?"0.001":"1";
            q.min=q.step;q.max=Math.min(999,p.estoque);q.value=p.quantidade;q.setAttribute("aria-label","Quantidade de "+p.nome);
            q.onchange=()=>{if(q.validity.valid&&q.value)alterar(p,Number(q.value));revisar();};
            const grupo=document.createElement("div");grupo.className="unidades";
            const mudar=n=>{alterar(p,Math.round((p.quantidade+n*(p.fracao?0.1:1))*1000)/1000);revisar();};
            grupo.append(botao("−",()=>mudar(-1)),q,botao("+",()=>mudar(1)),botao("Excluir",()=>{alterar(p,0);revisar();}));
            linha.append(texto("strong",p.nome),texto("p",dinheiro(p.preco)+" / "+p.unidade+" · "+dinheiro(Math.round(p.quantidade*1000*Math.round(p.preco*100)/1000)/100)),grupo);
            box.append(linha);
        }
        box.append(texto("h3","Subtotal "+dinheiro(subtotal())),botao("Continuar",()=>logado?conferir():login(conferir)));
        const voltar=botao("Comprar mais",()=>{modal.close();if(!ativo)alternar();});voltar.className="sec";box.append(voltar);
    }
    el("sacola").onclick=el("editar").onclick=revisar;
    const entrega=()=>el("receber").value==="entregar";
    const frete=()=>entrega()?taxa:0;
    const total=()=>Number((subtotal()+frete()).toFixed(2));
    let enderecoSalvo=null,observacao="";
    function atualizarNota(){
        el("notaResumo").textContent=observacao;
        el("notaResumo").hidden=!observacao;
        el("anotar").textContent=observacao?"Editar observação":"Adicionar observação ao pedido";
    }
    el("obs").oninput=()=>el("contagem").textContent=el("obs").value.length+" / 200";
    el("anotar").onclick=()=>{
        el("obs").value=observacao;
        el("obs").oninput();
        el("recado").returnValue="";
        el("recado").showModal();
        el("obs").focus();
    };
    el("recado").onclose=()=>{
        if(el("recado").returnValue==="salvar"){
            observacao=el("obs").value.trim();
            atualizarNota();
        }
        el("obs").value="";
    };
    const usarSalvo=()=>entrega() && !!enderecoSalvo && el("usarSalvo").checked;
    function prepararEndereco(dados){
        const e=dados.endereco;
        enderecoSalvo=dados.salvo?e:null;
        el("usarSalvo").checked=true;
        el("resumoEndereco").textContent=enderecoSalvo?
            [e.rua+", "+e.numero,e.complemento,e.bairro+" · "+e.cidade+" / "+e.uf,"CEP "+e.cep.slice(0,5)+"-"+e.cep.slice(5)].filter(Boolean).join("\n"):"";
        for(const campo of ["rua","numero","bairro","cidade","cep","uf","complemento"]){
            el(campo).value=enderecoSalvo?"":e?.[campo]||"";
        }
    }
    function limparCompra(){
        el("finalizar").reset();prepararEndereco({});
        observacao="";atualizarNota();
    }
    el("usarSalvo").onchange=el("usarNovo").onchange=()=>totais();
    function totais(){
        el("escolhaEndereco").hidden=!entrega()||!enderecoSalvo;
        el("campoReferencia").hidden=!entrega();
        el("destino").disabled=el("destino").hidden=!entrega()||usarSalvo();
        el("totais").replaceChildren(texto("p","Produtos "+dinheiro(subtotal())+" · Entrega "+dinheiro(frete())),texto("h3","Total "+dinheiro(total())));
    }
    async function conferir(){
        if(!cesta.size || envio)return;
        if(demo)return fecharCompra();
        envio=true;el("fechar").disabled=true;
        abrir("revisao","Conferindo produtos");el("revisao").replaceChildren();
        feedback("Consultando preço e estoque na loja…");
        try{
            const r=await post("/conferir",[...cesta.keys()]);
            if(r.status===401){limparCompra();return login(conferir);}
            if(!r.ok)throw Error();
            const dados=await r.json();
            prepararEndereco(dados);
            const atuais=new Map(dados.itens.map(p=>[p.codigo,p]));
            const avisos=[];
            if(taxa!==dados.taxa)avisos.push("Taxa de entrega atualizada.");
            taxa=dados.taxa;
            for(const [id,item] of cesta){
                const p=atuais.get(id);
                let q=p?Math.min(item.quantidade,p.estoque,999):0;
                if(!p?.fracao)q=Math.floor(q);
                if(!q || p.preco*q<0.005){
                    avisos.push(item.nome+" indisponível. Removido do carrinho.");
                    cesta.delete(id);continue;
                }
                if(q!==item.quantidade)avisos.push(p.nome+" ajustado para "+q.toLocaleString("pt-BR")+" "+p.unidade+".");
                if(p.preco!==item.preco)avisos.push(p.nome+" agora custa "+dinheiro(p.preco)+".");
                cesta.set(id,{...p,quantidade:q});
            }
            sacola();
            if(avisos.length){
                if(ativo)carregarLista();
                if(cesta.size)revisar();
                else {abrir("revisao","Carrinho vazio");el("revisao").replaceChildren(botao("Voltar aos produtos",()=>modal.close()));}
                feedback(avisos.join(" "));return;
            }
            fecharCompra();
        }catch{revisar();feedback("Não conseguimos verificar o estoque. Tente novamente.");}
        finally{envio=false;el("fechar").disabled=false;}
    }
    function fecharCompra(){
        abrir("finalizar","Finalizar compra");
        el("receber").options[1].disabled=taxa==null;
        if(taxa==null)el("receber").value="retirar";
        totais();
    }
    el("receber").onchange=totais;
    const valor=id=>el(id).value.trim();
    el("finalizar").onsubmit=async e=>{
        e.preventDefault();if(envio)return;
        const endereco=usarSalvo()?enderecoSalvo:entrega()?{rua:valor("rua"),numero:valor("numero"),bairro:valor("bairro"),cidade:valor("cidade"),
            cep:valor("cep").replace("-",""),uf:valor("uf").toUpperCase(),complemento:valor("complemento")}:null;
        const dados={avisarPedido:!!el("opcaoAvisoPedido") && !el("opcaoAvisoPedido").hidden && el("avisarPedido").checked,endereco,usarSalvo:usarSalvo(),referencia:entrega()?valor("referencia"):"",pagamento:valor("pagamento"),observacao,taxa:frete(),total:total(),
            itens:[...cesta.values()].map(({codigo,quantidade,preco})=>({codigo,quantidade,preco}))};
        if(!pendente)pendente=crypto.randomUUID();
        envio=true;el("confirmar").disabled=el("fechar").disabled=el("editar").disabled=true;
        try{
            const r=await post("/delivery",{...dados,chave:pendente});
            if(r.status===401){limparCompra();return login(conferir);}
            if(r.status===409){
                pendente=null;revisar();feedback(await r.json()+" Toque em Continuar para conferir novamente.");
                if(ativo)carregarLista();return;
            }
            if(r.status===400)return feedback("Revise os dados de entrega e as quantidades.");
            if(!r.ok)throw Error();
            const d=await r.json();
            pendente=null;cesta.clear();sacola();render();limparCompra();
            abrir("historico","Pedido #"+d.numero);
            el("historico").replaceChildren(texto("h3",demo?"Simulação concluída":"Pedido recebido pela loja"),
                texto("p",dinheiro(d.total)+" · "+(situacoes[d.situacao]||d.situacao)),botao("Meus pedidos",()=>historico()));
            if(!demo && dados.avisarPedido){
                el("historico").append(texto("p",d.avisosAtivos===true
                    ?"Você receberá atualizações deste pedido pelo WhatsApp."
                    :"Não foi possível confirmar os avisos pelo WhatsApp. Acompanhe em Meus pedidos."));
            }
            if(!demo)try{localStorage.setItem("pedidos-"+slug,"1");}catch{}
        }catch{feedback("Não foi possível confirmar. Consulte Meus pedidos antes de repetir o envio.");}
        finally{envio=false;el("confirmar").disabled=el("fechar").disabled=el("editar").disabled=false;}
    };
    let consulta=0;
    async function historico(antes=0,automatico=false){
        const numero=++consulta;
        const posicao=modal.scrollTop;
        const expandidos=new Set([...el("historico").querySelectorAll("details[open]")].map(i=>i.dataset.numero));
        if(!automatico) abrir("historico","Meus pedidos");

        const box=el("historico");
        if(!antes&&!automatico)box.replaceChildren();
        if(!automatico)feedback("Consultando a loja…");
        try{
            const r=await fetch(api+"/pedidos?antes="+antes);
            if(numero!==consulta||!modal.open||box.hidden)return;
            if(r.status===401)return login(()=>historico());
            if(!r.ok)throw Error();
            const d=await r.json();
            if(numero!==consulta||!modal.open||box.hidden)return;
            sessao(true);feedback();
            if(!antes)box.replaceChildren();
            box.dataset.paginado=antes?"sim":"nao";
            box.querySelector(".anteriores")?.remove();
            if(!antes){
                const topo=document.createElement("div");topo.className="listaTopo";
                const atualizarLista=botao("↻ Atualizar",()=>historico());
                topo.append(texto("span","Últimos pedidos"),atualizarLista);
                box.append(topo);
            }
            if(!d.pedidos.length)box.append(texto("p","Quando você fizer uma compra nesta loja, ela aparecerá aqui."));
            for(const p of d.pedidos){
                const item=document.createElement("details");
                item.className="cartaoPedido";
                item.dataset.numero=String(p.numero);item.open=expandidos.has(String(p.numero));
                const cab=document.createElement("summary");
                const identificacao=texto("div","");identificacao.className="numeroPedido";
                identificacao.append(texto("b","Pedido #"+p.numero),texto("time",p.data));
                const selo=texto("span",situacoes[p.situacao]||p.situacao||"Em análise");
                selo.className="situacao";selo.dataset.codigo=p.situacao;
                const resumo=texto("div","");resumo.className="linhaTotal";
                const tipo=p.tipo==="ENTREGA"?"Entrega":"Retirada";
                const qtd=p.itens.length;
                resumo.append(texto("span",tipo+" · "+qtd+(qtd===1?" item":" itens")),texto("b",dinheiro(p.total)));
                const acao=texto("div","");acao.className="detalhar";
                const rotulo=()=>acao.textContent=item.open?"Ocultar detalhes":"Ver detalhes";
                item.ontoggle=rotulo;rotulo();
                cab.append(identificacao,selo,resumo,acao);item.append(cab);
                const detalhe=texto("div","");detalhe.className="itensPedido";
                function linha(descricao,preco){
                    const l=texto("div","");
                    l.append(texto("span",descricao),texto("b",dinheiro(preco)));
                    detalhe.append(l);
                }
                for(const i of p.itens)linha(Number(i.quantidade).toLocaleString("pt-BR")+" "+i.unidade+" · "+i.nome,i.total);
                if(p.tipo==="ENTREGA")linha("Taxa de entrega",p.taxa);
                linha("Total do pedido",p.total);
                item.append(detalhe);box.append(item);
            }
            if(d.antes){const b=botao("Pedidos anteriores",()=>historico(d.antes));b.className="anteriores";box.append(b);}
            if(automatico)modal.scrollTop=posicao;
        }catch{if(numero===consulta&&modal.open&&!box.hidden)feedback("Não foi possível consultar seus pedidos. Tente novamente.");}
    }
    el("pedidos").onclick=()=>historico();
    setInterval(()=>{
        const box=el("historico");
        if(!document.hidden && modal.open && !box.hidden && box.dataset.paginado==="nao" && box.querySelector("details"))
            historico(0,true);
    },30000);
    async function preferenciaWhats(){
        if(!logado)return login(preferenciaWhats);
        abrir("historico","Ofertas por WhatsApp");
        const box=el("historico");box.dataset.paginado="sim";box.replaceChildren();
        feedback("Consultando sua preferência…");
        try{
            const r=await fetch(api+"/preferencia-whatsapp");
            if(r.status===401)return login(preferenciaWhats);
            if(!r.ok)throw Error();
            const {ativo}=await r.json();
            if(!modal.open||box.hidden)return;
            feedback();
            const aviso=texto("p",ativo?"Você autorizou esta loja a enviar ofertas pelo WhatsApp cadastrado.":"Quer receber ofertas desta loja no celular cadastrado? A autorização é opcional e pode ser cancelada aqui a qualquer momento.");
            const acao=botao(ativo?"Desativar ofertas":"Autorizo receber ofertas pelo WhatsApp",async()=>{
                acao.disabled=true;
                try{
                    const retorno=await post("/preferencia-whatsapp",{aceite:!ativo});
                    if(retorno.status===401)return login(preferenciaWhats);
                    if(!retorno.ok)throw Error();
                    box.replaceChildren(texto("p",ativo?"Envio de ofertas desativado.":"Autorização registrada. Você pode desativar o envio nesta mesma tela."),botao("Voltar",()=>modal.close()));
                }catch{feedback("Não foi possível confirmar a alteração.");acao.disabled=false;}
            });
            box.append(aviso,acao);
        }catch{feedback("Não foi possível consultar sua preferência. Tente novamente.");}
    }
    el("preferenciaWhats").onclick=preferenciaWhats;
    function iniciar(loja){
        sessao(!!loja.logado);demo=!!loja.demo;somente=!!loja.somenteDelivery;
        let temHistorico=false;try{temHistorico=!!localStorage.getItem("pedidos-"+slug);}catch{}
        el("preferenciaWhats").hidden=!loja.campanhas;
        if(el("opcaoAvisoPedido"))el("opcaoAvisoPedido").hidden=!loja.delivery || !loja.avisosPedido;
        el("pedidos").hidden=!loja.delivery&&!temHistorico;
        el("compras").hidden=!loja.delivery&&!temHistorico&&!logado&&!loja.campanhas;
        el("modo").hidden=!loja.delivery||somente;
        titulo=document.querySelector(".faixa h1").textContent;chamada=el("chamada").textContent;
        el("modo").onclick=alternar;
        if(somente){
            el("participar").textContent="Cadastrar";
            el("ver").textContent="← Voltar aos produtos";
            document.querySelector(".faixa small").textContent="COMPRAS ONLINE";
            document.querySelector(".intro h1").textContent="Compre pelo celular";
            document.querySelector(".intro p").textContent="Cadastre-se para comprar e acompanhar seus pedidos.";
            document.querySelector(".cartao").hidden=true;
            form.querySelector("h2").textContent="Cadastro da loja";
            form.querySelector("p").textContent="Se já tem cadastro, entre com CPF e celular.";
            form.querySelector(".aceite span").textContent="Concordo com o uso dos dados para cadastro e processamento dos pedidos.";
            form.querySelector("details p:last-child").textContent="Este cadastro não libera compras no crediário.";
            el("enviar").textContent="Cadastrar";
            el("alertas").hidden=true;alternar();
        }
    }
    return {iniciar,get ativo(){return ativo;},get somente(){return somente;}};
})();
