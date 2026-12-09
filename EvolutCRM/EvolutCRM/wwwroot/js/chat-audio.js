// Gravação de áudio do Chat Interno (página e janelinha).
// iniciar() -> "" ou a mensagem de erro; finalizar() -> { base64, mime, ms } ou null; cancelar() descarta.
window.chatAudio = (function () {
    let rec = null, chunks = [], stream = null, inicio = 0;

    function liberarMicrofone() {
        try { if (stream) stream.getTracks().forEach(t => t.stop()); } catch (e) { }
        stream = null;
    }

    return {
        async iniciar() {
            if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia || !window.MediaRecorder)
                return "Este navegador não permite gravar áudio.";
            if (rec) return "";
            try {
                stream = await navigator.mediaDevices.getUserMedia({ audio: true });
            } catch (e) {
                return e && e.name === "NotAllowedError"
                    ? "Permita o uso do microfone no navegador para gravar áudio."
                    : "Não foi possível acessar o microfone.";
            }
            const mime = ["audio/webm;codecs=opus", "audio/webm", "audio/ogg;codecs=opus", "audio/mp4"]
                .find(m => MediaRecorder.isTypeSupported(m)) || "";
            chunks = [];
            rec = new MediaRecorder(stream, mime ? { mimeType: mime } : {});
            rec.ondataavailable = e => { if (e.data && e.data.size > 0) chunks.push(e.data); };
            rec.start(250);
            inicio = Date.now();
            return "";
        },

        finalizar() {
            return new Promise(resolve => {
                if (!rec) { resolve(null); return; }
                const r = rec; rec = null;
                r.onstop = () => {
                    const mime = (r.mimeType || "audio/webm").split(";")[0];
                    const blob = new Blob(chunks, { type: mime });
                    chunks = [];
                    liberarMicrofone();
                    if (blob.size === 0) { resolve(null); return; }
                    const ms = Date.now() - inicio;
                    const fr = new FileReader();
                    fr.onload = () => {
                        const s = String(fr.result);
                        resolve({ base64: s.substring(s.indexOf(",") + 1), mime: mime, ms: ms });
                    };
                    fr.onerror = () => resolve(null);
                    fr.readAsDataURL(blob);
                };
                try { r.stop(); } catch (e) { liberarMicrofone(); resolve(null); }
            });
        },

        cancelar() {
            if (rec) { try { rec.onstop = null; rec.stop(); } catch (e) { } rec = null; }
            chunks = [];
            liberarMicrofone();
        }
    };
})();

// Velocidade dos áudios do chat interno: botão 1x → 1,5x → 2x ao lado do player.
// A escolha vale para todos os áudios e fica guardada neste navegador.
(function () {
    // Estilo do botão (vale para a página do chat e para a janelinha)
    const estilo = document.createElement("style");
    estilo.textContent = `.chat-audio-player { display: flex; align-items: center; gap: 6px; max-width: 100%; }
.chat-audio-player audio { min-width: 0; flex: 1 1 auto; }
.chat-audio-vel {
    flex: none; min-width: 44px; height: 28px; padding: 0 8px;
    border: 1px solid rgba(100, 116, 139, .35); border-radius: 999px;
    background: rgba(255, 255, 255, .85); color: #334155;
    font: inherit; font-size: 12px; font-weight: 700; line-height: 1; cursor: pointer;
}
.chat-audio-vel:hover { background: #fff; border-color: #2563eb; color: #1d4ed8; }
.chat-audio-vel.rapido { background: #2563eb; border-color: #2563eb; color: #fff; }
.chat-audio-vel:focus-visible { outline: 2px solid #2563eb; outline-offset: 2px; }
`;
    document.head.appendChild(estilo);

    const VELOCIDADES = [1, 1.5, 2];
    const CHAVE = "help.chatAudio.velocidade";
    let atual = 1;
    try {
        const salva = parseFloat(localStorage.getItem(CHAVE));
        if (VELOCIDADES.includes(salva)) atual = salva;
    } catch (e) { }

    const texto = v => v === 1 ? "1x" : v === 1.5 ? "1,5x" : "2x";

    function atualizarBotao(b) {
        if (b.textContent !== texto(atual)) b.textContent = texto(atual);
        b.setAttribute("aria-label", "Velocidade do áudio: " + texto(atual) + ". Clique para mudar");
        b.classList.toggle("rapido", atual !== 1);
    }

    function aplicar(audio) {
        if (!audio) return;
        audio.defaultPlaybackRate = atual;
        audio.playbackRate = atual;
    }

    function atualizarTudo() {
        document.querySelectorAll("[data-chat-velocidade]").forEach(atualizarBotao);
        document.querySelectorAll(".chat-audio-player audio").forEach(aplicar);
    }

    // Captura: não deixa o clique no botão abrir/selecionar a mensagem
    document.addEventListener("click", e => {
        const b = e.target.closest && e.target.closest("[data-chat-velocidade]");
        if (!b) return;
        e.preventDefault();
        e.stopPropagation();
        atual = VELOCIDADES[(VELOCIDADES.indexOf(atual) + 1) % VELOCIDADES.length];
        try { localStorage.setItem(CHAVE, String(atual)); } catch (err) { }
        atualizarTudo();
    }, true);

    // Áudio que começa a tocar já vai na velocidade escolhida
    document.addEventListener("play", e => {
        if (e.target && e.target.closest && e.target.closest(".chat-audio-player")) aplicar(e.target);
    }, true);

    // Players novos (mensagens que chegam / trocar de conversa) já mostram a velocidade escolhida
    let agendado = false;
    new MutationObserver(() => {
        if (agendado) return;
        agendado = true;
        requestAnimationFrame(() => { agendado = false; atualizarTudo(); });
    }).observe(document.documentElement, { childList: true, subtree: true });
})();
