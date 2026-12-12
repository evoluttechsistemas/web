// Gravação de áudio do Chat Interno (página e janelinha).
// iniciar() -> "" ou a mensagem de erro; finalizar() -> { base64, mime, ms } ou null; cancelar() descarta.
// Grava em OGG/Opus (opus-recorder): o WebM do Chrome rodava mudo no iPhone.
// Instância própria do chat: não usa nem altera o gravador dos tickets/cards (ticketAudio.js).
window.chatAudio = (function () {
    let rec = null, dados = null, inicio = 0;           // gravador OGG (opus-recorder)
    let mr = null, chunks = [], stream = null;          // reserva: MediaRecorder, se o opus-recorder não existir

    const temOgg = () => !!(window.Recorder && Recorder.isRecordingSupported());

    function liberarMicrofone() {
        try { if (stream) stream.getTracks().forEach(t => t.stop()); } catch (e) { }
        stream = null;
    }

    function erroMicrofone(e) {
        return e && (e.name === "NotAllowedError" || e.name === "SecurityError")
            ? "Permita o uso do microfone no navegador para gravar áudio."
            : "Não foi possível acessar o microfone.";
    }

    function paraBase64(bytes) {
        let bin = "";
        for (let i = 0; i < bytes.length; i += 0x8000)
            bin += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
        return btoa(bin);
    }

    return {
        async iniciar() {
            if (rec || mr) return "";
            if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia)
                return "Este navegador não permite gravar áudio.";

            if (temOgg()) {
                dados = null;
                const r = new Recorder({
                    encoderPath: "/js/vendor/opus/encoderWorker.min.js?v=8.0.5",
                    numberOfChannels: 1,
                    encoderApplication: 2048,
                    encoderSampleRate: 48000,
                    encoderBitRate: 32000,
                    maxFramesPerPage: 40,
                    mediaTrackConstraints: { echoCancellation: true, noiseSuppression: true, autoGainControl: true }
                });
                r.ondataavailable = buf => { dados = buf; };
                try { await r.start(); }
                catch (e) { try { r.close(); } catch (x) { } return erroMicrofone(e); }
                rec = r;
                inicio = Date.now();
                return "";
            }

            if (!window.MediaRecorder) return "Este navegador não permite gravar áudio.";
            try { stream = await navigator.mediaDevices.getUserMedia({ audio: true }); }
            catch (e) { return erroMicrofone(e); }
            const mime = ["audio/ogg;codecs=opus", "audio/mp4", "audio/webm;codecs=opus", "audio/webm"]
                .find(m => MediaRecorder.isTypeSupported(m)) || "";
            chunks = [];
            mr = new MediaRecorder(stream, mime ? { mimeType: mime } : {});
            mr.ondataavailable = e => { if (e.data && e.data.size > 0) chunks.push(e.data); };
            mr.start(250);
            inicio = Date.now();
            return "";
        },

        finalizar() {
            return new Promise(resolve => {
                const ms = Date.now() - inicio;

                if (rec) {
                    const r = rec; rec = null;
                    r.onstop = () => {
                        const bytes = dados instanceof Uint8Array ? dados : new Uint8Array(dados || []);
                        dados = null;
                        try { r.close(); } catch (e) { }
                        // só envia se for OGG de verdade (cabeçalho "OggS")
                        if (bytes.length < 4 || bytes[0] !== 0x4F || bytes[1] !== 0x67 || bytes[2] !== 0x67 || bytes[3] !== 0x53) {
                            resolve(null); return;
                        }
                        resolve({ base64: paraBase64(bytes), mime: "audio/ogg", ms: ms });
                    };
                    try { r.stop(); } catch (e) { try { r.close(); } catch (x) { } dados = null; resolve(null); }
                    return;
                }

                if (!mr) { resolve(null); return; }
                const m = mr; mr = null;
                m.onstop = () => {
                    const mime = (m.mimeType || "audio/webm").split(";")[0];
                    const blob = new Blob(chunks, { type: mime });
                    chunks = [];
                    liberarMicrofone();
                    if (blob.size === 0) { resolve(null); return; }
                    const fr = new FileReader();
                    fr.onload = () => {
                        const s = String(fr.result);
                        resolve({ base64: s.substring(s.indexOf(",") + 1), mime: mime, ms: ms });
                    };
                    fr.onerror = () => resolve(null);
                    fr.readAsDataURL(blob);
                };
                try { m.stop(); } catch (e) { liberarMicrofone(); resolve(null); }
            });
        },

        cancelar() {
            if (rec) {
                const r = rec; rec = null;
                try { r.onstop = null; r.ondataavailable = null; r.stop(); } catch (e) { }
                try { r.close(); } catch (e) { }
            }
            dados = null;
            if (mr) { try { mr.onstop = null; mr.stop(); } catch (e) { } mr = null; }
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
