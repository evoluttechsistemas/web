// Biblioteca de vídeos do HELP: grava a tela (com áudio do computador e microfone misturados) e envia ao
// servidor em pedaços enquanto grava, para não perder tudo se o navegador fechar. Ao finalizar pede o título.
// Atalho: Ctrl+Shift+G inicia / finaliza. A credencial vem do MainLayout (evolutVideos.configurar).
// No HELP Desktop o atalho é global (funciona com outro programa na frente): o aplicativo chama atalhoDesktop().
// Com outro programa na frente, o HELP aparece como uma janelinha no meio da tela só para escolher a tela
// (ou dar nome ao vídeo) e depois volta como estava — a pessoa continua no programa em que estava.
window.evolutVideos = (function () {
    "use strict";

    let cred = null;            // { u, e, x, s }
    let podeEditar = false;     // FFmpeg no servidor
    let pagina = null;          // DotNetObjectReference da tela Vídeos (para recarregar a lista)
    let st = null;              // estado da gravação em andamento

    const PEDACO_MS = 4000;

    function headers(extra) {
        const h = {
            "X-Video-U": encodeURIComponent(cred.u),
            "X-Video-E": String(cred.e),
            "X-Video-X": String(cred.x),
            "X-Video-S": cred.s
        };
        return Object.assign(h, extra || {});
    }

    function toast(texto, tipo) {
        try { if (window.crmToast) { window.crmToast(texto, tipo || "success"); return; } } catch { }
        console.log("[Vídeos]", texto);
    }

    async function api(caminho, opcoes) {
        const r = await fetch(caminho, Object.assign({ method: "POST", cache: "no-store" }, opcoes, { headers: headers(opcoes && opcoes.headers) }));
        if (!r.ok) {
            let msg = "Falha ao falar com o servidor (" + r.status + ").";
            if (r.status === 401) msg = "Sua sessão do HELP venceu. Atualize a página (F5) e grave de novo.";
            try { const j = await r.json(); if (j && j.erro) msg = j.erro; } catch { }
            throw new Error(msg);
        }
        const tipo = r.headers.get("content-type") || "";
        return tipo.includes("json") ? r.json() : null;
    }

    function melhorFormato() {
        const formatos = [
            "video/mp4;codecs=avc1,mp4a.40.2",
            "video/mp4;codecs=avc1,opus",
            "video/mp4",
            "video/webm;codecs=vp9,opus",
            "video/webm;codecs=vp8,opus",
            "video/webm"
        ];
        return formatos.find(f => window.MediaRecorder && MediaRecorder.isTypeSupported(f)) || "";
    }

    // ── Barra flutuante ──
    function css() {
        if (document.getElementById("evv-css")) return;
        const s = document.createElement("style");
        s.id = "evv-css";
        s.textContent = `
.evv-barra{position:fixed;left:50%;bottom:22px;transform:translateX(-50%);z-index:2147483000;display:flex;align-items:center;gap:10px;
  background:#156494;color:#fff;border-radius:999px;padding:8px 10px 8px 16px;box-shadow:0 10px 30px rgba(9,40,60,.35);
  font:600 13px 'Segoe UI',system-ui,sans-serif;user-select:none}
.evv-ponto{width:11px;height:11px;border-radius:50%;background:#ff4d4f;box-shadow:0 0 0 4px rgba(255,77,79,.25);animation:evvPulsa 1.2s infinite}
.evv-barra.pausado .evv-ponto{background:#ffc53d;animation:none;box-shadow:0 0 0 4px rgba(255,197,61,.25)}
@keyframes evvPulsa{50%{opacity:.35}}
.evv-tempo{font-variant-numeric:tabular-nums;min-width:52px}
.evv-envio{font-size:11px;font-weight:500;opacity:.85}
.evv-btn{border:0;border-radius:999px;padding:7px 14px;font:700 12px 'Segoe UI',system-ui,sans-serif;cursor:pointer;background:rgba(255,255,255,.16);color:#fff}
.evv-btn:hover{background:rgba(255,255,255,.28)}
.evv-btn.fim{background:#0196AA}.evv-btn.fim:hover{background:#01aec5}
.evv-fundo{position:fixed;inset:0;z-index:2147483001;background:rgba(9,30,45,.55);display:flex;align-items:center;justify-content:center;font-family:'Segoe UI',system-ui,sans-serif}
.evv-caixa{background:#fff;border-radius:16px;width:min(520px,92vw);box-shadow:0 24px 60px rgba(0,0,0,.3);overflow:hidden}
.evv-cab{background:linear-gradient(135deg,#156494,#0196AA);color:#fff;padding:16px 20px;font:700 16px 'Segoe UI',system-ui,sans-serif}
.evv-corpo{padding:18px 20px;background:#F0FEFD}
.evv-corpo video{width:100%;max-height:260px;border-radius:10px;background:#000;margin-bottom:12px}
.evv-corpo label{display:block;font-size:12px;font-weight:700;color:#156494;margin-bottom:6px}
.evv-corpo input{width:100%;box-sizing:border-box;border:1px solid #9fd3dc;border-radius:10px;padding:10px 12px;font:500 14px 'Segoe UI',system-ui,sans-serif;outline:0}
.evv-corpo input:focus{border-color:#0196AA;box-shadow:0 0 0 3px rgba(1,150,170,.18)}
.evv-info{font-size:12px;color:#4a6b7c;margin-top:8px}
.evv-erro{font-size:12px;color:#b42318;margin-top:8px}
.evv-rod{display:flex;justify-content:flex-end;gap:8px;padding:12px 20px;background:#fff;border-top:1px solid #e3f1f3}
.evv-rod button{border:0;border-radius:10px;padding:9px 16px;font:700 13px 'Segoe UI',system-ui,sans-serif;cursor:pointer}
.evv-sec{background:#eef6f8;color:#156494}.evv-pri{background:#156494;color:#fff}.evv-pri:hover{background:#0196AA}
.evv-pri:disabled{opacity:.6;cursor:default}`;
        document.head.appendChild(s);
    }

    function fmt(seg) {
        seg = Math.max(0, Math.floor(seg));
        const h = Math.floor(seg / 3600), m = Math.floor(seg % 3600 / 60), s = seg % 60;
        return (h ? h + ":" + String(m).padStart(2, "0") : m) + ":" + String(s).padStart(2, "0");
    }

    function segundosGravados() {
        if (!st) return 0;
        let ms = st.acumulado;
        if (st.inicioTrecho) ms += Date.now() - st.inicioTrecho;
        return ms / 1000;
    }

    function montarBarra() {
        css();
        const b = document.createElement("div");
        b.className = "evv-barra";
        b.innerHTML = `<span class="evv-ponto"></span><span class="evv-tempo">0:00</span><span class="evv-envio"></span>
            <button type="button" class="evv-btn" data-a="pausar">Pausar</button>
            <button type="button" class="evv-btn fim" data-a="finalizar" title="Ctrl+Shift+G">Finalizar</button>
            <button type="button" class="evv-btn" data-a="cancelar" title="Descartar a gravação">✕</button>`;
        b.addEventListener("click", e => {
            const a = e.target.closest("button")?.dataset.a;
            if (a === "pausar") pausarRetomar();
            else if (a === "finalizar") finalizar();
            else if (a === "cancelar") cancelar(true);
        });
        document.body.appendChild(b);
        st.barra = b;
        st.relogio = setInterval(() => {
            if (!st) return;
            b.querySelector(".evv-tempo").textContent = fmt(segundosGravados());
            const pend = st.fila.length + (st.enviando ? 1 : 0);
            b.querySelector(".evv-envio").textContent = pend > 2 ? `enviando… (${pend})` : "";
        }, 500);
    }

    // ── Envio em pedaços (em ordem, com nova tentativa) ──
    function enfileirar(blob) {
        st.fila.push({ n: st.proximo++, blob });
        bombear();
    }

    async function bombear() {
        if (!st || st.enviando) return;
        st.enviando = true;
        try {
            while (st && st.fila.length) {
                const p = st.fila[0];
                let erro = null;
                for (let t = 0; t < 5; t++) {
                    try {
                        await api(`/api/videos/gravacao/${st.id}/pedaco?n=${p.n}`, { body: p.blob, headers: { "Content-Type": "application/octet-stream" } });
                        erro = null;
                        break;
                    } catch (e) {
                        erro = e;
                        if (/sessão|tamanho máximo|não encontrada/i.test(e.message)) break;
                        await new Promise(r => setTimeout(r, 1500 * (t + 1)));
                    }
                }
                if (erro) { st.falha = erro.message; break; }
                st.fila.shift();
            }
        } finally {
            if (st) {
                st.enviando = false;
                (st.esperandoFila || []).splice(0).forEach(r => r());
            }
        }
    }

    function aguardarFila() {
        return new Promise(r => {
            if (!st || (!st.enviando && !st.fila.length) || st.falha) return r();
            (st.esperandoFila = st.esperandoFila || []).push(r);
        });
    }

    // Avisa o HELP Desktop (quando o HELP roda dentro dele)
    function avisarDesktop(msg) {
        try { window.chrome && window.chrome.webview && window.chrome.webview.postMessage(msg); } catch { }
    }

    // ── Janelinha do atalho (HELP Desktop) ──
    // O aplicativo encolhe a janela do HELP para um quadro no meio da tela; esta camada cobre o HELP por trás,
    // para aparecer só a escolha da tela (ou o nome do vídeo). fimCompacto avisa o aplicativo para voltar a janela.
    let compacto = false;

    function mostrarCompacto(texto) {
        let c = document.getElementById("evv-compacto");
        if (!c) {
            c = document.createElement("div");
            c.id = "evv-compacto";
            c.style.cssText = "position:fixed;inset:0;z-index:2147482998;background:#F0FEFD;display:flex;flex-direction:column;" +
                "align-items:center;justify-content:center;gap:6px;font-family:'Segoe UI',system-ui,sans-serif;text-align:center;padding:20px";
            c.innerHTML = '<div style="font-size:20px;font-weight:700;color:#156494">🎥 Gravação de tela</div><div data-t style="color:#33505e;font-size:14px"></div>';
            document.body.appendChild(c);
        }
        c.querySelector("[data-t]").textContent = texto || "";
    }

    function fimCompacto(estado, extra) {
        document.getElementById("evv-compacto")?.remove();
        compacto = false;
        avisarDesktop(Object.assign({ type: "gravacao", estado }, extra || {}));
    }

    // ── Gravar ──
    // opcoes.deFora: atalho do HELP Desktop apertado com outro programa na frente — sugere "Tela inteira"
    // e, quando a gravação começa, o aplicativo minimiza o HELP (a pessoa volta ao que estava fazendo)
    async function iniciar(opcoes) {
        if (st) { toast("Já existe uma gravação em andamento.", "warning"); return false; }
        if (!cred) { toast("Aguarde o HELP terminar de carregar e tente de novo.", "warning"); return false; }
        if (!navigator.mediaDevices?.getDisplayMedia || !window.MediaRecorder) {
            toast("Este navegador não permite gravar a tela.", "danger");
            return false;
        }

        let tela, mic = null;
        try {
            const video = { frameRate: { ideal: 30, max: 30 } };
            if (opcoes && opcoes.deFora) video.displaySurface = "monitor";
            tela = await navigator.mediaDevices.getDisplayMedia({ video, audio: true });
        } catch (e) {
            // Chamado pelo atalho do HELP Desktop e o navegador não aceitou abrir a escolha da tela sem um clique:
            // mostra um botão — o clique da pessoa libera a escolha.
            if (e && e.name === "InvalidStateError" && opcoes && opcoes.deFora && !opcoes.cliqueFeito) {
                pedirClique(opcoes);
                return "clique";
            }
            return false; // cancelou a escolha da tela
        }
        try {
            mic = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
        } catch { mic = null; }

        // Mistura áudio do computador + microfone numa trilha só (o gravador só grava uma trilha de áudio)
        let ctx = null;
        const trilhas = [...tela.getVideoTracks()];
        const fontes = [tela, mic].filter(s => s && s.getAudioTracks().length);
        if (fontes.length) {
            try {
                ctx = new AudioContext();
                const destino = ctx.createMediaStreamDestination();
                fontes.forEach(s => ctx.createMediaStreamSource(s).connect(destino));
                trilhas.push(...destino.stream.getAudioTracks());
            } catch {
                trilhas.push(fontes[0].getAudioTracks()[0]);
            }
        }

        const formato = melhorFormato();
        let id;
        try {
            id = (await api("/api/videos/gravacao/iniciar")).id;
        } catch (e) {
            [tela, mic].forEach(s => s && s.getTracks().forEach(t => t.stop()));
            try { ctx && ctx.close(); } catch { }
            toast(e.message, "danger");
            return false;
        }

        const fluxo = new MediaStream(trilhas);
        const rec = new MediaRecorder(fluxo, Object.assign({ videoBitsPerSecond: 2500000 }, formato ? { mimeType: formato } : {}));
        st = {
            id, rec, tela, mic, ctx, fluxo,
            mime: formato || rec.mimeType || "video/webm",
            fila: [], proximo: 0, enviando: false, falha: null,
            acumulado: 0, inicioTrecho: Date.now(), parado: null
        };
        rec.ondataavailable = e => { if (e.data && e.data.size > 0 && st) enfileirar(e.data); };
        // "Parar de compartilhar" do navegador também finaliza
        tela.getVideoTracks()[0].addEventListener("ended", () => { if (st && !st.parado) finalizar(); });
        rec.start(PEDACO_MS);
        montarBarra();
        window.addEventListener("beforeunload", avisoSaida);
        toast("🎥 Gravando a tela. Ctrl+Shift+G ou Finalizar para terminar.", "success");
        fimCompacto("iniciada");
        return true;
    }

    function pedirClique(opcoes) {
        css();
        document.getElementById("evv-clique")?.remove();
        const fundo = document.createElement("div");
        fundo.id = "evv-clique";
        fundo.style.cssText = "position:fixed;inset:0;z-index:2147483600;background:rgba(9,40,60,.45);display:flex;align-items:center;justify-content:center";
        fundo.innerHTML = `
            <div style="background:#F0FEFD;border:2px solid #0196AA;border-radius:16px;padding:22px 24px;max-width:360px;text-align:center;
                        box-shadow:0 14px 40px rgba(9,40,60,.35);font-family:inherit">
              <div style="font-size:17px;font-weight:700;color:#156494;margin-bottom:6px">🎥 Gravar a tela</div>
              <div style="color:#33505e;font-size:14px;margin-bottom:16px">Clique para escolher a tela que vai ser gravada.</div>
              <button data-a="ok" style="background:#0196AA;color:#fff;border:0;border-radius:10px;padding:10px 18px;font-weight:700;cursor:pointer;font-size:14px">Escolher a tela</button>
              <button data-a="nao" style="background:transparent;color:#156494;border:0;padding:10px 12px;cursor:pointer;font-size:14px">Cancelar</button>
            </div>`;
        fundo.addEventListener("click", async ev => {
            const a = ev.target.closest("button")?.dataset.a;
            if (!a && ev.target !== fundo) return;
            fundo.remove();
            if (a === "ok" && await iniciar(Object.assign({}, opcoes, { cliqueFeito: true })) === true) return;
            fimCompacto("nao-iniciada");
        });
        document.body.appendChild(fundo);
        fundo.querySelector('[data-a="ok"]').focus();
    }

    // Atalho global do HELP Desktop. deFora = o atalho foi apertado com outro programa na frente
    // (o aplicativo já trouxe o HELP para a frente, para escolher a tela ou dar nome ao vídeo).
    async function atalhoDesktop(deFora) {
        compacto = !!deFora;
        if (compacto) mostrarCompacto(st ? "Salvando a gravação…" : "Escolha o que vai ser gravado.");
        if (st) return finalizar();
        let r = false;
        try { r = await iniciar({ deFora: compacto }); }
        finally { if (r === false) fimCompacto("nao-iniciada"); }   // cancelou ou deu erro: a janela volta como estava
    }

    function avisoSaida(e) {
        if (!st) return;
        e.preventDefault();
        e.returnValue = "Há uma gravação de vídeo em andamento.";
    }

    function pausarRetomar() {
        if (!st || st.parado) return;
        const btn = st.barra.querySelector('[data-a="pausar"]');
        if (st.rec.state === "recording") {
            st.rec.pause();
            st.acumulado += Date.now() - st.inicioTrecho;
            st.inicioTrecho = null;
            st.barra.classList.add("pausado");
            btn.textContent = "Retomar";
        } else if (st.rec.state === "paused") {
            st.rec.resume();
            st.inicioTrecho = Date.now();
            st.barra.classList.remove("pausado");
            btn.textContent = "Pausar";
        }
    }

    function pararCaptura() {
        if (!st) return Promise.resolve();
        if (st.parado) return st.parado;
        if (st.inicioTrecho) { st.acumulado += Date.now() - st.inicioTrecho; st.inicioTrecho = null; }
        st.parado = new Promise(resolve => {
            if (st.rec.state === "inactive") return resolve();
            st.rec.addEventListener("stop", () => resolve(), { once: true });
            try { st.rec.stop(); } catch { resolve(); }
        });
        return st.parado.then(() => {
            [st.tela, st.mic].forEach(s => s && s.getTracks().forEach(t => t.stop()));
            try { st.ctx && st.ctx.close(); } catch { }
            clearInterval(st.relogio);
            st.barra && st.barra.remove();
        });
    }

    async function cancelar(perguntar) {
        if (!st) return;
        if (perguntar && !await confirmar("Descartar a gravação?", "O que foi gravado até agora será apagado.")) return;
        const atual = st;
        await pararCaptura();
        st = null;
        window.removeEventListener("beforeunload", avisoSaida);
        try { cred && await fetch(`/api/videos/gravacao/${atual.id}/cancelar`, { method: "POST", headers: headers() }); } catch { }
        toast("Gravação descartada.", "warning");
        fimCompacto("descartada");
    }

    async function finalizar() {
        if (!st || st.finalizando) return;
        st.finalizando = true;
        const segundos = Math.round(segundosGravados());
        await pararCaptura();
        const atual = st;

        const titulo = await pedirTitulo(atual, segundos);
        if (titulo === null) {
            st = null;
            window.removeEventListener("beforeunload", avisoSaida);
            try { await fetch(`/api/videos/gravacao/${atual.id}/cancelar`, { method: "POST", headers: headers() }); } catch { }
            toast("Gravação descartada.", "warning");
            fimCompacto("descartada");
        }
    }

    // ── Janela do título ──
    function pedirTitulo(atual, segundos) {
        css();
        return new Promise(resolve => {
            const agora = new Date();
            const padrao = "Gravação de " + agora.toLocaleDateString("pt-BR") + " " + agora.toLocaleTimeString("pt-BR", { hour: "2-digit", minute: "2-digit" });
            const f = document.createElement("div");
            f.className = "evv-fundo";
            f.innerHTML = `<div class="evv-caixa" role="dialog" aria-modal="true">
                <div class="evv-cab">🎬 Salvar vídeo na biblioteca</div>
                <div class="evv-corpo">
                    <label for="evv-titulo">Título do vídeo</label>
                    <input id="evv-titulo" maxlength="200" autocomplete="off" />
                    <div class="evv-info">Duração: ${fmt(segundos)} · fica disponível para toda a equipe na tela Vídeos.</div>
                    <div class="evv-erro" hidden></div>
                </div>
                <div class="evv-rod">
                    <button type="button" class="evv-sec" data-a="descartar">Descartar</button>
                    ${podeEditar ? '<button type="button" class="evv-sec" data-a="editar">✂ Editar e salvar</button>' : ""}
                    <button type="button" class="evv-pri" data-a="salvar">Salvar vídeo</button>
                </div></div>`;
            document.body.appendChild(f);
            const inp = f.querySelector("#evv-titulo");
            const erro = f.querySelector(".evv-erro");
            const btn = f.querySelector('[data-a="salvar"]');
            inp.value = padrao;
            setTimeout(() => { inp.focus(); inp.select(); }, 50);

            const btnEditar = f.querySelector('[data-a="editar"]');
            const salvar = async (comEdicao) => {
                if (btn.disabled) return;
                btn.disabled = true;
                if (btnEditar) btnEditar.disabled = true;
                erro.hidden = true;
                btn.textContent = "Enviando…";
                try {
                    await aguardarFila();
                    if (atual.falha) throw new Error("Parte da gravação não chegou ao servidor: " + atual.falha);
                    const r = await api(`/api/videos/gravacao/${atual.id}/finalizar`, {
                        headers: { "Content-Type": "application/json" },
                        body: JSON.stringify({ titulo: inp.value.trim(), mime: atual.mime, duracaoSeg: segundos })
                    });
                    f.remove();
                    st = null;
                    window.removeEventListener("beforeunload", avisoSaida);
                    if (comEdicao && r.podeEditar) {
                        fimCompacto("finalizada", { editar: true });   // o editor precisa da janela inteira
                        const res = await editar({ codigo: r.codigo, link: r.link, titulo: inp.value.trim(), duracao: segundos });
                        toast(res && res.editado ? "✅ Vídeo editado e salvo na biblioteca." : "✅ Vídeo salvo na biblioteca (sem edição).", "success");
                    } else {
                        toast("✅ Vídeo salvo na biblioteca.", "success");
                        fimCompacto("finalizada");
                    }
                    if (pagina) { try { await pagina.invokeMethodAsync("VideoSalvo", r.codigo); } catch { } }
                    resolve(inp.value.trim());
                } catch (e) {
                    erro.textContent = e.message;
                    erro.hidden = false;
                    btn.disabled = false;
                    if (btnEditar) btnEditar.disabled = false;
                    btn.textContent = "Tentar de novo";
                }
            };
            btn.addEventListener("click", () => salvar(false));
            if (btnEditar) btnEditar.addEventListener("click", () => salvar(true));
            inp.addEventListener("keydown", e => { if (e.key === "Enter") salvar(false); });
            f.querySelector('[data-a="descartar"]').addEventListener("click", async () => {
                if (!await confirmar("Descartar a gravação?", "O vídeo não será salvo.")) return;
                f.remove();
                resolve(null);
            });
        });
    }

    function confirmar(titulo, texto) {
        css();
        return new Promise(resolve => {
            const f = document.createElement("div");
            f.className = "evv-fundo";
            f.style.zIndex = "2147483002";
            f.innerHTML = `<div class="evv-caixa" style="width:min(400px,92vw)">
                <div class="evv-cab"></div><div class="evv-corpo"><div class="evv-info" style="margin:0;font-size:14px"></div></div>
                <div class="evv-rod"><button type="button" class="evv-sec" data-r="0">Voltar</button><button type="button" class="evv-pri" data-r="1">Descartar</button></div></div>`;
            f.querySelector(".evv-cab").textContent = titulo;
            f.querySelector(".evv-info").textContent = texto;
            f.addEventListener("click", e => {
                const r = e.target.closest("button")?.dataset.r;
                if (r === undefined) return;
                f.remove();
                resolve(r === "1");
            });
            document.body.appendChild(f);
        });
    }


    // ── Editor (video-editor.js) ──
    // opcoes: { codigo, link, titulo, duracao, podeSubstituir }  →  { editado, codigo }
    function editar(opcoes) {
        if (!window.evolutVideoEditor) { toast("O editor de vídeo não carregou. Atualize a página (F5).", "danger"); return Promise.resolve({ editado: false }); }
        return window.evolutVideoEditor.abrir(opcoes, { api, headers, toast });
    }

    // ── Enviar vídeos que já estão no computador (botão ou arrastar para a tela Vídeos) ──
    const PEDACO_ARQ = 8 * 1024 * 1024;
    const EXT_VIDEO = /\.(mp4|m4v|mov|webm|mkv|avi|wmv|flv|3gp|mpe?g|ts|mts)$/i;
    let envios = null;

    function cssEnvio() {
        if (document.getElementById("eva-css")) return;
        const s = document.createElement("style");
        s.id = "eva-css";
        s.textContent = `
.eva{position:fixed;right:18px;bottom:18px;z-index:2147483000;width:min(380px,92vw);background:#fff;border-radius:14px;box-shadow:0 16px 40px rgba(9,40,60,.3);overflow:hidden;font-family:'Segoe UI',system-ui,sans-serif;color:#12344c}
.eva-cab{display:flex;align-items:center;gap:8px;padding:11px 14px;background:linear-gradient(135deg,#156494,#0196AA);color:#fff;font-weight:700;font-size:13.5px}
.eva-cab button{margin-left:auto;border:0;background:rgba(255,255,255,.18);color:#fff;border-radius:7px;padding:3px 9px;cursor:pointer;font-weight:700}
.eva-lista{max-height:300px;overflow:auto;padding:8px 12px;background:#F0FEFD;display:flex;flex-direction:column;gap:8px}
.eva-item{display:flex;flex-direction:column;gap:4px;font-size:12.5px}
.eva-item .n{display:flex;gap:8px}.eva-item .n b{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-weight:600}
.eva-item .st{color:#4a6b7c;white-space:nowrap}.eva-item.ok .st{color:#0196AA;font-weight:700}.eva-item.erro .st{color:#b42318;font-weight:700}
.eva-bar{height:6px;border-radius:99px;background:#d8eef2;overflow:hidden}.eva-bar i{display:block;height:100%;width:0;background:linear-gradient(90deg,#156494,#0196AA);transition:width .3s}
.eva-msg{font-size:11.5px;color:#b42318}
.eva-solte{position:fixed;inset:0;z-index:2147482999;background:rgba(1,150,170,.16);border:4px dashed #0196AA;display:none;align-items:center;justify-content:center;pointer-events:none}
.eva-solte span{background:#156494;color:#fff;font:700 18px 'Segoe UI',system-ui,sans-serif;padding:16px 26px;border-radius:14px;box-shadow:0 12px 30px rgba(0,0,0,.25)}`;
        document.head.appendChild(s);
    }

    function tam(b) { return b >= 1073741824 ? (b / 1073741824).toFixed(1).replace(".", ",") + " GB" : (b / 1048576).toFixed(1).replace(".", ",") + " MB"; }

    async function enviarArquivos(lista) {
        if (!cred) { toast("Aguarde o HELP terminar de carregar e tente de novo.", "warning"); return; }
        const todos = [...(lista || [])];
        const arquivos = todos.filter(f => (f.type || "").startsWith("video/") || EXT_VIDEO.test(f.name));
        if (todos.length > arquivos.length) toast(`${todos.length - arquivos.length} arquivo(s) ignorado(s): não são vídeos.`, "warning");
        if (!arquivos.length) return;
        if (arquivos.some(f => f.size > 4 * 1073741824)) { toast("Há vídeo com mais de 4 GB. Esses não são aceitos.", "warning"); }
        cssEnvio();

        if (!envios) {
            const box = document.createElement("div");
            box.className = "eva";
            box.innerHTML = `<div class="eva-cab"><span class="eva-tit">Enviando vídeos</span><button type="button" hidden>Fechar</button></div><div class="eva-lista"></div>`;
            box.querySelector("button").addEventListener("click", () => { box.remove(); envios = null; });
            document.body.appendChild(box);
            envios = { box, fila: [], rodando: false, ok: 0, total: 0 };
        }
        envios.box.querySelector(".eva-cab button").hidden = true;
        for (const f of arquivos) {
            if (f.size > 4 * 1073741824) continue;
            const item = document.createElement("div");
            item.className = "eva-item";
            item.innerHTML = `<div class="n"><b></b><span class="st">na fila · ${tam(f.size)}</span></div><div class="eva-bar"><i></i></div>`;
            item.querySelector("b").textContent = f.name;
            envios.box.querySelector(".eva-lista").appendChild(item);
            envios.fila.push({ f, item });
            envios.total++;
        }
        atualizarTituloEnvio();
        window.addEventListener("beforeunload", avisoEnvio);
        if (!envios.rodando) processarFila();
    }

    function avisoEnvio(e) { if (envios && envios.rodando) { e.preventDefault(); e.returnValue = "Há vídeos sendo enviados."; } }
    function atualizarTituloEnvio() {
        if (!envios) return;
        const t = envios.box.querySelector(".eva-tit");
        t.textContent = envios.rodando || envios.fila.length ? `Enviando vídeos (${envios.ok}/${envios.total})` : `${envios.ok} de ${envios.total} vídeo(s) enviado(s)`;
    }

    async function processarFila() {
        envios.rodando = true;
        while (envios && envios.fila.length) {
            const { f, item } = envios.fila.shift();
            const st = item.querySelector(".st"), barra = item.querySelector("i");
            let id = null;
            try {
                id = (await api("/api/videos/gravacao/iniciar")).id;
                const partes = Math.max(1, Math.ceil(f.size / PEDACO_ARQ));
                for (let n = 0; n < partes; n++) {
                    const pedaco = f.slice(n * PEDACO_ARQ, Math.min(f.size, (n + 1) * PEDACO_ARQ));
                    let erro = null;
                    for (let t = 0; t < 5; t++) {
                        try { await api(`/api/videos/gravacao/${id}/pedaco?n=${n}`, { body: pedaco, headers: { "Content-Type": "application/octet-stream" } }); erro = null; break; }
                        catch (e) { erro = e; if (/sessão|tamanho máximo|não encontrada/i.test(e.message)) break; await new Promise(r => setTimeout(r, 1500 * (t + 1))); }
                    }
                    if (erro) throw erro;
                    const pct = Math.round((n + 1) / partes * 100);
                    barra.style.width = pct + "%";
                    st.textContent = `${pct}% · ${tam(f.size)}`;
                }
                st.textContent = "finalizando…";
                await api(`/api/videos/gravacao/${id}/finalizar`, {
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ nome: f.name, mime: f.type || "" })
                });
                item.classList.add("ok");
                st.textContent = "✓ na biblioteca";
                envios.ok++;
                if (pagina) { try { await pagina.invokeMethodAsync("VideoSalvo", 0); } catch { } }
            } catch (e) {
                item.classList.add("erro");
                st.textContent = "não enviado";
                const m = document.createElement("div"); m.className = "eva-msg"; m.textContent = e.message; item.appendChild(m);
                if (id) { try { await fetch(`/api/videos/gravacao/${id}/cancelar`, { method: "POST", headers: headers() }); } catch { } }
            }
            atualizarTituloEnvio();
        }
        if (!envios) return;
        envios.rodando = false;
        window.removeEventListener("beforeunload", avisoEnvio);
        atualizarTituloEnvio();
        envios.box.querySelector(".eva-cab button").hidden = false;
        toast(`📚 ${envios.ok} de ${envios.total} vídeo(s) enviado(s) para a biblioteca.`, envios.ok === envios.total ? "success" : "warning");
    }

    // Arrastar arquivos para a tela Vídeos
    let solte = null, contaArrasto = 0;
    const temArquivos = e => e.dataTransfer && [...(e.dataTransfer.types || [])].includes("Files");
    window.addEventListener("dragenter", e => {
        if (!pagina || !temArquivos(e)) return;
        contaArrasto++;
        cssEnvio();
        if (!solte) { solte = document.createElement("div"); solte.className = "eva-solte"; solte.innerHTML = "<span>Solte os vídeos para enviar à biblioteca</span>"; document.body.appendChild(solte); }
        solte.style.display = "flex";
    });
    window.addEventListener("dragleave", () => { if (solte && --contaArrasto <= 0) { contaArrasto = 0; solte.style.display = "none"; } });
    window.addEventListener("dragover", e => { if (pagina && temArquivos(e)) e.preventDefault(); });
    window.addEventListener("drop", e => {
        if (!pagina || !temArquivos(e)) return;
        e.preventDefault();
        contaArrasto = 0;
        if (solte) solte.style.display = "none";
        enviarArquivos(e.dataTransfer.files);
    });

    // ── Atalho Ctrl+Shift+G ──
    document.addEventListener("keydown", e => {
        if (!(e.ctrlKey && e.shiftKey && !e.altKey && (e.key === "G" || e.key === "g"))) return;
        e.preventDefault();
        if (st) finalizar(); else iniciar();
    });

    return {
        configurar: (c, editar) => { cred = c; podeEditar = !!editar; },
        podeEditar: () => podeEditar,
        editar,
        iniciar,
        finalizar,
        atalhoDesktop,
        gravando: () => !!st,
        enviarArquivos,
        escolherArquivos: () => {
            const inp = document.createElement("input");
            inp.type = "file"; inp.multiple = true; inp.accept = "video/*,.mkv,.avi,.wmv,.flv,.mov,.mts,.ts";
            inp.addEventListener("change", () => enviarArquivos(inp.files));
            inp.click();
        },
        registrarPagina: ref => { pagina = ref; },
        removerPagina: () => { pagina = null; }
    };
})();
