// Gravação de áudio do ticket e do card.
// Grava direto em OGG/Opus de verdade (opus-recorder, WebAssembly), o formato da mensagem de voz do WhatsApp.
// Antes o navegador gravava WebM e o arquivo ia como se fosse OGG: o iPhone (e hoje também o Android) não abria.
window.ticketAudio = {

    rec: null,
    dados: null,

    suportado() {
        return !!(window.Recorder && Recorder.isRecordingSupported());
    },

    async start() {
        if (!this.suportado())
            throw new Error('Este navegador não consegue gravar o áudio no formato do WhatsApp. Atualize o navegador.');
        if (this.rec) { try { this.rec.close(); } catch (e) { } this.rec = null; }
        this.dados = null;
        this.rec = new Recorder({
            encoderPath: '/js/vendor/opus/encoderWorker.min.js?v=8.0.5',
            numberOfChannels: 1,          // mensagem de voz do WhatsApp é mono
            encoderApplication: 2048,     // voz
            encoderSampleRate: 48000,
            encoderBitRate: 32000,
            maxFramesPerPage: 40,
            mediaTrackConstraints: { echoCancellation: true, noiseSuppression: true, autoGainControl: true }
        });
        this.rec.ondataavailable = (buf) => { this.dados = buf; };
        await this.rec.start();
    },

    stop() {
        return new Promise((resolve, reject) => {
            const r = this.rec;
            if (!r) { reject(new Error('Nenhuma gravação em andamento.')); return; }
            r.onstop = () => {
                this.rec = null;
                const bytes = this.dados instanceof Uint8Array ? this.dados : new Uint8Array(this.dados || []);
                this.dados = null;
                // confere o cabeçalho "OggS": se não for OGG, não deixa enviar
                if (bytes.length < 4 || bytes[0] !== 0x4F || bytes[1] !== 0x67 || bytes[2] !== 0x67 || bytes[3] !== 0x53) {
                    reject(new Error('A gravação não gerou um áudio válido. Tente gravar de novo.'));
                    return;
                }
                let bin = '';
                for (let i = 0; i < bytes.length; i += 0x8000)
                    bin += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
                resolve({ base64: btoa(bin), mimeType: 'audio/ogg; codecs=opus' });
            };
            try { r.stop(); } catch (e) { this.rec = null; reject(e); }
        });
    },

    cancelar() {
        const r = this.rec;
        this.rec = null; this.dados = null;
        if (r) { try { r.onstop = null; r.stop(); } catch (e) { } }
    }
};
