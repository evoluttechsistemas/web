"use strict";
(() => {
    const $=id=>document.getElementById(id);
    const ios=/iPhone|iPad|iPod/.test(navigator.userAgent) ||
        (navigator.platform==="MacIntel" && navigator.maxTouchPoints>1);
    const android=/Android/i.test(navigator.userAgent);
    const modo=matchMedia("(display-mode: standalone)");
    const instalado=()=>modo.matches||navigator.standalone===true;
    let convite=null, registro=null, chave=null, ativo=false, pronto=false;
    const instalar=$("instalar"), alertas=$("alertas");
    function orientar(texto) {
        $("orientacao").hidden=!texto;
        $("orientacao").textContent=texto;
    }
    function instrucoes() {
        if(ios) return "No Safari, toque em Compartilhar (quadrado com seta para cima), escolha “Adicionar à Tela de Início” e confirme em “Adicionar”. Se aparecer “Abrir como App da Web”, deixe ativado. Depois, abra pelo ícone da loja.";
        if(android) return "No Chrome, abra o menu ⋮ e escolha “Adicionar à tela inicial” ou “Instalar aplicativo”. Se estiver no WhatsApp ou Instagram, abra primeiro este link no Chrome.";
        return "Abra este link no celular ou use a opção de instalar aplicativo no menu do navegador, quando disponível.";
    }
    function atualizarBotoes() {
        instalar.hidden=instalado() || !(ios||android||convite);
        $("acoes").hidden=!pronto || (instalar.hidden && alertas.hidden);
    }
    window.addEventListener("beforeinstallprompt",e=>{
        e.preventDefault(); convite=e; atualizarBotoes();
    });
    window.addEventListener("appinstalled",()=>{
        convite=null; instalar.hidden=true;
        orientar("App instalado. Abra pelo ícone da loja na tela inicial.");
    });
    modo.addEventListener?.("change",atualizarBotoes);
    instalar.onclick=async()=>{
        if(!convite) return orientar(instrucoes());
        const evento=convite; convite=null;
        try {
            await evento.prompt();
            const escolha=await evento.userChoice;
            if(escolha.outcome==="accepted") instalar.hidden=true;
        } catch { orientar(instrucoes()); }
    };

    function mostrarEstado(sim) {
        ativo=sim;
        $("rotuloAlerta").textContent=sim?"Desativar avisos":"Avisar novas ofertas";
        alertas.setAttribute("aria-pressed",String(sim));
    }
    async function alterar(acao,sub) {
        const dados=sub.toJSON();
        const r=await fetch(api+"/avisos",{method:"POST",headers:{"Content-Type":"application/json"},
            body:JSON.stringify({acao,endpoint:dados.endpoint,p256dh:dados.keys.p256dh,auth:dados.keys.auth})});
        if(!r.ok) throw new Error();
        const resultado=await r.json();
        if(acao==="ativar" && !resultado.ativo) throw new Error();
        mostrarEstado(resultado.ativo);
    }
    const bytes=s=>Uint8Array.from(atob(s.replace(/-/g,"+").replace(/_/g,"/")+"=".repeat((4-s.length%4)%4)),c=>c.charCodeAt(0));
    alertas.onclick=async()=>{
        if(ios&&!instalado()) return orientar("Para receber avisos no iPhone, instale o app e abra pelo ícone. "+instrucoes());
        if(!registro||!chave) return orientar("Os avisos não estão disponíveis agora. Reabra o app para tentar novamente.");
        alertas.disabled=true;
        try {
            if(ativo) {
                const sub=await registro.pushManager.getSubscription();
                if(sub) await alterar("desativar",sub);
                mostrarEstado(false);
                orientar("Avisos desta loja desativados neste aparelho.");
                return;
            }
            const permissao=await Notification.requestPermission();
            if(permissao!=="granted") {
                orientar(permissao==="denied"?"Os avisos estão bloqueados. Para receber ofertas, permita notificações nos ajustes do app ou do navegador.":"Avisos não ativados. Você pode tentar de novo quando quiser.");
                return;
            }
            const sub=await registro.pushManager.getSubscription() ||
                await registro.pushManager.subscribe({userVisibleOnly:true,applicationServerKey:bytes(chave)});
            await alterar("ativar",sub);
            orientar("Avisos ativados para esta loja. Você receberá novidades e reduções de preço neste aparelho.");
        } catch {
            orientar("Não foi possível atualizar os avisos. Confira a conexão e as permissões e tente novamente.");
        } finally { alertas.disabled=false; }
    };
    window.prepararCelular=async loja=>{
        pronto=true;
        alertas.hidden=!!loja.demo;
        atualizarBotoes();
        if(!window.isSecureContext || !("serviceWorker" in navigator)) {
            alertas.hidden=true; atualizarBotoes(); return;
        }
        try {
            await navigator.serviceWorker.register("/sw.js",{scope:"/",updateViaCache:"none"});
            if(loja.demo || (ios && !instalado())) return;
            if(!("Notification" in window) || !("PushManager" in window)){
                alertas.hidden=true; atualizarBotoes();return;
            }
            alertas.disabled=true;
            registro=await navigator.serviceWorker.ready;
            const r=await fetch(api+"/avisos");
            if(!r.ok) throw new Error();
            chave=(await r.json()).chave;
            const sub=await registro.pushManager.getSubscription();
            if(sub) await alterar("consultar",sub);
        } catch {
            if(!loja.demo) orientar("Não foi possível consultar os avisos. As ofertas continuam disponíveis.");
        } finally { alertas.disabled=false; }
    };
})();