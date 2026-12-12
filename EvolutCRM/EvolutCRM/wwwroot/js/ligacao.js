// Ligações de WhatsApp no HELP: microfone ↔ /ligacao/audio (PCM 16 bits, 16 kHz, mono)
// Mesmo caminho de áudio da página de teste do serviço, que funcionou nos dois sentidos.
const TAXA = 16000;

let stream = null;      // microfone (pedido antes de ligar/atender)
let ctx = null;
let fonte = null, capta = null, toca = null;
let ws = null;
let dotnet = null;
let mudo = false;
let encerrando = false;
let tentativas = 0;

// Fila do áudio que chega (até ~2 s; se atrasar, descarta o mais antigo)
const FILA = new Float32Array(TAXA * 2);
let ini = 0, fim = 0, qtd = 0;
// Folga antes de tocar: a voz do cliente chega pela internet com pequenos atrasos. Sem folga, cada atraso
// virava um buraco (picotado). Junta ~150 ms antes de tocar e, se esvaziar, junta de novo.
const FOLGA = Math.round(TAXA * 0.15);
let tocando = false;
function enfileirar(f) {
    for (let i = 0; i < f.length; i++) {
        if (qtd >= FILA.length) { ini = (ini + 1) % FILA.length; qtd--; }
        FILA[fim] = f[i]; fim = (fim + 1) % FILA.length; qtd++;
    }
}
function desenfileirar(n) {
    const out = new Float32Array(n);
    if (!tocando) {
        if (qtd < FOLGA) return out;           // ainda juntando a folga: silêncio
        tocando = true;
    }
    if (qtd < n) { tocando = false; return out; }   // esvaziou: silêncio e junta a folga de novo
    for (let i = 0; i < n; i++) {
        if (qtd > 0) { out[i] = FILA[ini]; ini = (ini + 1) % FILA.length; qtd--; }
    }
    return out;
}

// Conversão simples de taxa (só usada se o navegador não aceitar 16 kHz direto)
function reamostrar(entrada, de, para) {
    if (de === para) return entrada;
    const n = Math.max(1, Math.round(entrada.length * para / de));
    const out = new Float32Array(n);
    const passo = (entrada.length - 1) / Math.max(1, n - 1);
    for (let i = 0; i < n; i++) {
        const p = i * passo, a = Math.floor(p), b = Math.min(entrada.length - 1, a + 1), t = p - a;
        out[i] = entrada[a] * (1 - t) + entrada[b] * t;
    }
    return out;
}

export async function prepararMicrofone() {
    try {
        if (!stream || stream.getAudioTracks().every(t => t.readyState === "ended")) {
            stream = await navigator.mediaDevices.getUserMedia({
                audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 }
            });
        }
        return "";
    } catch (e) {
        stream = null;
        if (e && (e.name === "NotAllowedError" || e.name === "SecurityError"))
            return "O navegador bloqueou o microfone. Clique no cadeado da barra de endereço e permita o microfone para o HELP.";
        if (e && e.name === "NotFoundError") return "Nenhum microfone encontrado neste computador.";
        return "Não foi possível abrir o microfone: " + (e?.message || e);
    }
}

function montarAudio() {
    if (ctx) return;
    try { ctx = new AudioContext({ sampleRate: TAXA }); }
    catch { ctx = new AudioContext(); }
    if (ctx.state === "suspended") ctx.resume().catch(() => { });
    const taxaCtx = ctx.sampleRate;

    fonte = ctx.createMediaStreamSource(stream);
    // Pedaços menores (512) = envio mais constante para o serviço (antes 1024, ~64 ms por vez)
    capta = ctx.createScriptProcessor(512, 1, 1);
    capta.onaudioprocess = (ev) => {
        if (mudo || !ws || ws.readyState !== WebSocket.OPEN) return;
        const f = reamostrar(ev.inputBuffer.getChannelData(0), taxaCtx, TAXA);
        const pcm = new Int16Array(f.length);
        for (let i = 0; i < f.length; i++) {
            const s = Math.max(-1, Math.min(1, f[i]));
            pcm[i] = s < 0 ? s * 0x8000 : s * 0x7fff;
        }
        ws.send(pcm.buffer);
    };
    const silencio = ctx.createGain();
    silencio.gain.value = 0;
    fonte.connect(capta);
    capta.connect(silencio).connect(ctx.destination);

    toca = ctx.createScriptProcessor(1024, 1, 1);
    toca.onaudioprocess = (ev) => {
        const out = ev.outputBuffer.getChannelData(0);
        const n16 = Math.max(1, Math.round(out.length * TAXA / taxaCtx));
        const pedaco = reamostrar(desenfileirar(n16), TAXA, taxaCtx);
        for (let i = 0; i < out.length; i++) out[i] = pedaco[i] ?? 0;
    };
    toca.connect(ctx.destination);
}

function abrirSocket(url) {
    ws = new WebSocket(url);
    ws.binaryType = "arraybuffer";
    ws.onopen = () => { tentativas = 0; };
    ws.onmessage = (ev) => {
        if (!(ev.data instanceof ArrayBuffer)) return;
        const i16 = new Int16Array(ev.data);
        const f = new Float32Array(i16.length);
        for (let i = 0; i < i16.length; i++) f[i] = i16[i] / 32768;
        enfileirar(f);
    };
    ws.onclose = async (ev) => {
        ws = null;
        // 1000 = fim normal da ligação; 4004 = ligação já não existe no serviço
        if (encerrando || ev.code === 1000 || ev.code === 4004 || !dotnet) return;
        if (tentativas >= 3) { try { await dotnet.invokeMethodAsync("AudioCaiu"); } catch { } return; }
        tentativas++;
        await new Promise(r => setTimeout(r, 800 * tentativas));
        if (encerrando) return;
        try {
            const nova = await dotnet.invokeMethodAsync("NovoEnderecoAudio");
            if (nova) abrirSocket(nova);
        } catch { }
    };
}

export async function iniciar(url, ref) {
    encerrando = false;
    tentativas = 0;
    dotnet = ref;
    const erro = await prepararMicrofone();
    if (erro) return erro;
    ini = fim = qtd = 0;
    tocando = false;
    montarAudio();
    if (ws) { try { ws.close(1000); } catch { } }
    abrirSocket(url);
    return "";
}

export function mutar(valor) {
    mudo = !!valor;
    if (stream) stream.getAudioTracks().forEach(t => t.enabled = !mudo);
}

export function parar() {
    encerrando = true;
    mudo = false;
    dotnet = null;
    if (ws) { try { ws.close(1000); } catch { } ws = null; }
    try { fonte?.disconnect(); capta?.disconnect(); toca?.disconnect(); } catch { }
    fonte = capta = toca = null;
    if (ctx) { ctx.close().catch(() => { }); ctx = null; }
    if (stream) { stream.getTracks().forEach(t => t.stop()); stream = null; }
    ini = fim = qtd = 0;
}

export function endereco(passe) {
    const u = new URL("ligacao/audio", document.baseURI);
    u.protocol = u.protocol === "https:" ? "wss:" : "ws:";
    u.searchParams.set("p", passe);
    return u.toString();
}

// ---------- Toque de ligação recebida (som de telefone) + aviso do Windows ----------
let ctxToque = null, timerToque = null;
function tocarUmaVez() {
    try {
        if (!ctxToque) ctxToque = new AudioContext();
        if (ctxToque.state === "suspended") ctxToque.resume().catch(() => { });
        const c = ctxToque, t = c.currentTime;
        [0, 0.45].forEach(d => {
            const g = c.createGain();
            g.gain.setValueAtTime(0.0001, t + d);
            g.gain.exponentialRampToValueAtTime(0.08, t + d + 0.02);
            g.gain.setValueAtTime(0.08, t + d + 0.34);
            g.gain.exponentialRampToValueAtTime(0.0001, t + d + 0.4);
            g.connect(c.destination);
            [440, 480].forEach(f => {
                const o = c.createOscillator();
                o.type = "sine"; o.frequency.value = f;
                o.connect(g); o.start(t + d); o.stop(t + d + 0.42);
            });
        });
    } catch { }
}

export function tocar(titulo, corpo) {
    if (!timerToque) { tocarUmaVez(); timerToque = setInterval(tocarUmaVez, 3000); }
    try { window.crmNotifyPopup?.(titulo, corpo, "/images/favicon.ico"); } catch { }
    try { window.crmBlinkStart?.("📞 Ligação de WhatsApp", 30); } catch { }
}

export function pararToque() {
    if (timerToque) clearInterval(timerToque);
    timerToque = null;
    try { window.crmBlinkStop?.(); } catch { }
}
