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
