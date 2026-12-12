/**
 * HelpLigacao — serviço de ligações de voz do WhatsApp para o HELP.
 *
 * - Roda SEPARADO do BaileysHelp: cada número entra como mais um "aparelho conectado".
 *   Se este serviço travar, as mensagens do BaileysHelp continuam funcionando.
 * - Só aceita conexão do próprio computador (127.0.0.1) e com o token do config.json.
 * - O HELP conecta em /controle (comandos + eventos, JSON) e em /audio (áudio da ligação, PCM 16 kHz).
 *
 * Motor de chamada: vendor/callnode (wa-node-call-ba, commit f9db8e52 — ver vendor/callnode/ORIGEM.txt).
 */
import makeWASocket, {
  type BinaryNode,
  type WASocket,
  useMultiFileAuthState,
  jidEncode,
  jidDecode,
  fetchLatestBaileysVersion,
  makeCacheableSignalKeyStore,
  DisconnectReason,
  type CacheStore,
} from "baileys";
import type { Boom } from "@hapi/boom";
import http from "http";
import fs from "fs";
import path from "path";
import crypto from "crypto";
import { fileURLToPath } from "url";
import P from "pino";
import NodeCache from "node-cache";
import QRCode from "qrcode";
import { WebSocketServer, WebSocket } from "ws";
import {
  NativeCallManager,
  createCallAck,
  extractNodeInfo,
  buildRejectStanza,
  EndCallReason,
  CallDirection,
} from "../vendor/callnode/src/index.js";
import { registrar } from "./log.js";

const RAIZ = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const ARQ_CONFIG = path.join(RAIZ, "config.json");
const ARQ_SESSOES = path.join(RAIZ, "sessoes.json");
const PASTA_AUTH = path.join(RAIZ, "auth");

// ===================== Configuração =====================
interface Config {
  porta: number;
  token: string;
}

function carregarConfig(): Config {
  let cfg: Partial<Config> = {};
  if (fs.existsSync(ARQ_CONFIG)) {
    try {
      cfg = JSON.parse(fs.readFileSync(ARQ_CONFIG, "utf8"));
    } catch (e) {
      registrar(`ERRO: config.json inválido (${(e as Error).message})`);
      process.exit(1);
    }
  }
  let mudou = false;
  if (!cfg.porta) {
    cfg.porta = 3340;
    mudou = true;
  }
  if (!cfg.token || cfg.token.length < 24) {
    cfg.token = crypto.randomBytes(24).toString("hex");
    mudou = true;
    registrar("Token novo gerado em config.json. Copie para o appsettings do HELP em Ligacao:Token.");
  }
  if (mudou) fs.writeFileSync(ARQ_CONFIG, JSON.stringify(cfg, null, 2));
  return cfg as Config;
}

const config = carregarConfig();

function tokenValido(recebido: string | string[] | undefined): boolean {
  const r = Buffer.from(String(Array.isArray(recebido) ? recebido[0] : recebido ?? ""));
  const t = Buffer.from(config.token);
  return r.length === t.length && crypto.timingSafeEqual(r, t);
}

// ===================== Sessões (uma por número) =====================
interface SessaoSalva {
  instancia: number;
  nome: string;
}

type StatusSessao = "iniciando" | "qr" | "conectado" | "desconectado" | "erro";

interface Sessao {
  instancia: number;
  nome: string;
  status: StatusSessao;
  numero: string;
  qr: string | null; // data URL (PNG)
  erro: string;
  sock: WASocket | null;
  cm: NativeCallManager | null;
  donos: Set<string>; // partes "user" do nosso próprio número (PN e LID) — para saber o que veio do nosso celular
  chamadaId: string | null; // ligação atual desta sessão
  telefoneChamada: string;
  motivoFim: string; // motivo a informar quando a ligação atual terminar
  timerTimeout: NodeJS.Timeout | null;
  audio: WebSocket | null; // ponte de áudio do HELP para a ligação atual
  parando: boolean;
  tentativas: number;
}

const sessoes = new Map<number, Sessao>();
const logger = P({ level: "silent" });
const msgRetryCounterCache = new NodeCache() as CacheStore;
let versaoWa: [number, number, number] | undefined;

function lerSessoesSalvas(): SessaoSalva[] {
  try {
    if (fs.existsSync(ARQ_SESSOES)) return JSON.parse(fs.readFileSync(ARQ_SESSOES, "utf8"));
  } catch (e) {
    registrar(`AVISO: sessoes.json inválido (${(e as Error).message})`);
  }
  return [];
}

function salvarSessoes(): void {
  const lista: SessaoSalva[] = [...sessoes.values()].map((s) => ({ instancia: s.instancia, nome: s.nome }));
  fs.writeFileSync(ARQ_SESSOES, JSON.stringify(lista, null, 2));
}

function resumoSessoes() {
  return [...sessoes.values()].map((s) => ({
    instancia: s.instancia,
    nome: s.nome,
    status: s.status,
    numero: s.numero,
    qr: s.status === "qr" ? s.qr : null,
    erro: s.erro,
    emLigacao: !!s.chamadaId,
  }));
}

function avisarSessoes(): void {
  enviarEvento({ t: "sessoes", lista: resumoSessoes() });
}

function soDigitos(v: string | undefined | null): string {
  return String(v ?? "").replace(/\D/g, "");
}

function parteUser(jid: string | undefined): string {
  if (!jid) return "";
  const d = jidDecode(jid);
  return d?.user ?? jid.split("@")[0]!.split(":")[0]!;
}

async function iniciarSessao(inst: number, nome: string): Promise<Sessao> {
  let s = sessoes.get(inst);
  if (!s) {
    s = {
      instancia: inst,
      nome,
      status: "iniciando",
      numero: "",
      qr: null,
      erro: "",
      sock: null,
      cm: null,
      donos: new Set(),
      chamadaId: null,
      telefoneChamada: "",
      motivoFim: "",
      timerTimeout: null,
      audio: null,
      parando: false,
      tentativas: 0,
    };
    sessoes.set(inst, s);
    salvarSessoes();
  } else if (nome) {
    s.nome = nome;
  }
  if (s.sock && (s.status === "conectado" || s.status === "qr" || s.status === "iniciando")) return s;
  s.parando = false;
  await abrirSocket(s);
  return s;
}

async function abrirSocket(s: Sessao): Promise<void> {
  const pasta = path.join(PASTA_AUTH, `inst_${s.instancia}`);
  fs.mkdirSync(pasta, { recursive: true });
  const { state, saveCreds } = await useMultiFileAuthState(pasta);
  if (!versaoWa) {
    try {
      versaoWa = (await fetchLatestBaileysVersion()).version as [number, number, number];
    } catch {
      /* usa a versão embutida no Baileys */
    }
  }

  s.status = "iniciando";
  s.erro = "";
  avisarSessoes();

  const sock = makeWASocket({
    version: versaoWa,
    logger,
    auth: { creds: state.creds, keys: makeCacheableSignalKeyStore(state.keys, logger) },
    msgRetryCounterCache,
    markOnlineOnConnect: false, // não muda o "online" do número para os clientes
    syncFullHistory: false,
    shouldSyncHistoryMessage: () => false,
  });
  s.sock = sock;

  const cm = new NativeCallManager({ sock, debug: process.env.LIGACAO_DEBUG === "1" });
  s.cm = cm;
  cm.on("call:state", (call: any) => {
    if (call.callId !== s.chamadaId) return;
    enviarEvento({ t: "estado", instancia: s.instancia, callId: call.callId, estado: call.stateData?.state });
    if (call.stateData?.state === "active" && s.timerTimeout) {
      clearTimeout(s.timerTimeout);
      s.timerTimeout = null;
    }
  });
  cm.on("call:ended", (call: any) => finalizarChamada(s, call?.callId, call?.stateData?.endReason));
  cm.on("call:error", (err: Error) => {
    registrar(`[inst ${s.instancia}] erro na ligação: ${err?.message || err}`);
    enviarEvento({ t: "erro", instancia: s.instancia, callId: s.chamadaId, msg: err?.message || String(err) });
  });
  // Áudio do cliente → HELP (Float32 16 kHz → PCM16)
  cm.on("call:audio", (data: Float32Array) => {
    const ws = s.audio;
    if (!ws || ws.readyState !== WebSocket.OPEN) return;
    const pcm = Buffer.alloc(data.length * 2);
    for (let i = 0; i < data.length; i++) {
      const v = Math.max(-1, Math.min(1, data[i]!));
      pcm.writeInt16LE(Math.round(v * 32767), i * 2);
    }
    ws.send(pcm, { binary: true });
  });

  sock.ev.on("creds.update", saveCreds);
  sock.ev.on("connection.update", async (u) => {
    if (sock !== s.sock) return; // socket antigo
    const { connection, lastDisconnect, qr } = u;
    if (qr) {
      s.status = "qr";
      try {
        s.qr = await QRCode.toDataURL(qr, { margin: 1, width: 260 });
      } catch {
        s.qr = null;
      }
      avisarSessoes();
    }
    if (connection === "open") {
      s.status = "conectado";
      s.qr = null;
      s.erro = "";
      s.tentativas = 0;
      const id = sock.user?.id ?? "";
      s.numero = soDigitos(parteUser(id));
      s.donos = new Set([parteUser(id), parteUser((sock.user as any)?.lid)].filter(Boolean));
      registrar(`[inst ${s.instancia}] conectado (${s.numero})`);
      avisarSessoes();
    }
    if (connection === "close") {
      const code = (lastDisconnect?.error as Boom)?.output?.statusCode;
      registrar(`[inst ${s.instancia}] desconectado: ${code} ${DisconnectReason[code as number] ?? ""}`);
      if (s.chamadaId) finalizarChamada(s, s.chamadaId, "falha_conexao");
      s.sock = null;
      s.cm?.destroy?.();
      s.cm = null;
      if (s.parando) return;
      if (code === DisconnectReason.loggedOut) {
        s.status = "desconectado";
        s.erro = "O aparelho foi desconectado no celular. Ative as ligações de novo para ler um QR.";
        apagarAuth(s.instancia);
        avisarSessoes();
        return;
      }
      if (code === DisconnectReason.connectionReplaced) {
        s.status = "erro";
        s.erro = "Esta sessão foi aberta em outro lugar (440). Rode só um serviço de ligações por número.";
        avisarSessoes();
        setTimeout(() => !s.parando && !s.sock && abrirSocket(s).catch(() => {}), 60_000);
        return;
      }
      s.status = "iniciando";
      avisarSessoes();
      s.tentativas++;
      const espera = code === DisconnectReason.restartRequired ? 500 : Math.min(30_000, 2000 * s.tentativas);
      setTimeout(() => !s.parando && !s.sock && abrirSocket(s).catch((e) => registrar(`[inst ${s.instancia}] falha ao reconectar: ${e}`)), espera);
    }
  });

  // Captura o telefone de quem liga (vem na própria chamada) e trata a sinalização
  const ligar = () => {
    if (!sock.ws) return void setTimeout(ligar, 500);
    sock.ws.on("CB:call", (node: BinaryNode) => tratarNoChamada(s, sock, node).catch((e) => registrar(`[inst ${s.instancia}] CB:call: ${e?.message || e}`)));

    // Baileys 7.0.0-rc13 pede ao WhatsApp só UM lote (100) das pendências guardadas enquanto o aparelho
    // estava fora (defeito #2954, corrigido no 7.2.0). Este aparelho recebe cópia de toda mensagem do número,
    // então em qualquer reconexão passa de 100; o WhatsApp segura o resto, inclusive as ligações novas:
    // o serviço fica "conectado" mas a chamada não chega. Pede os lotes até o WhatsApp avisar que acabou.
    // (Mesmo ajuste feito no BaileysHelp.)
    let timerLotes: ReturnType<typeof setInterval> | null = null;
    const pararLotes = () => {
      if (timerLotes) { clearInterval(timerLotes); timerLotes = null; }
    };
    sock.ws.on("CB:ib,,offline_preview", (node: BinaryNode) => {
      pararLotes();
      registrar(`[inst ${s.instancia}] pendências do WhatsApp: ${JSON.stringify(node?.attrs ?? {})}`);
      let pedidos = 0;
      timerLotes = setInterval(() => {
        if (sock !== s.sock || pedidos++ >= 200 || !(sock.ws as any)?.isOpen) return pararLotes();
        sock.sendNode({ tag: "ib", attrs: {}, content: [{ tag: "offline_batch", attrs: { count: "100" } }] }).catch(() => {});
      }, 3000);
    });
    sock.ws.on("CB:ib,,offline", (node: BinaryNode) => {
      pararLotes();
      const filho = Array.isArray(node?.content) ? (node.content as BinaryNode[]).find((c) => c.tag === "offline") : undefined;
      registrar(`[inst ${s.instancia}] pendências do WhatsApp recebidas por completo (${filho?.attrs?.count ?? "?"})`);
    });
    sock.ws.on("close", pararLotes);
    sock.ws.on("CB:ack,class:call", async (node: BinaryNode) => {
      if (sock !== s.sock || !s.cm) return;
      try {
        await s.cm.handleCallAck(node);
      } catch (e: any) {
        registrar(`[inst ${s.instancia}] ack: ${e?.message || e}`);
      }
    });
    sock.ws.on("CB:receipt", async (node: BinaryNode) => {
      if (!node.content || !Array.isArray(node.content)) return;
      const inner = node.content[0] as BinaryNode;
      if (!inner || typeof inner !== "object") return;
      if (!["offer", "accept", "preaccept", "terminate", "transport"].includes(inner.tag)) return;
      await sock
        .sendNode({
          tag: "ack",
          attrs: { id: node.attrs.id as string, to: node.attrs.from as string, class: "receipt", type: (node.attrs.type as string) || "retry" },
        })
        .catch(() => {});
    });
  };
  ligar();
}

async function tratarNoChamada(s: Sessao, sock: WASocket, node: BinaryNode): Promise<void> {
  if (sock !== s.sock || !s.cm) return;
  const inner = Array.isArray(node.content) ? (node.content[0] as BinaryNode) : null;
  if (!inner) return;
  const tag = inner.tag;
  const de = node.attrs.from as string;
  await sock.sendNode(createCallAck(node.attrs.id as string, de, tag)).catch(() => {});
  const d = jidDecode(de);
  const njid = d ? jidEncode(d.user, d.server, d.device) : de;
  const callId = String(inner.attrs?.["call-id"] ?? extractNodeInfo(node)?.callId ?? "");
  const cm = s.cm;
  const atual = cm.getCurrentCall();
  const temAtual = !!atual && !atual.isEnded;
  const ehAtual = temAtual && atual!.callId === callId;
  const doNossoCelular = s.donos.has(parteUser(de));

  if (tag === "offer") {
    // Oferta atrasada: chegou junto com as pendências (o aparelho estava fora ou o WhatsApp segurou)
    // ou já passou do tempo de tocar. O cliente já desligou: não toca no HELP nem responde "ocupado".
    const enviadaEm = Number(node.attrs.t ?? 0);
    const idade = enviadaEm > 0 ? Math.floor(Date.now() / 1000) - enviadaEm : 0;
    if (node.attrs.offline !== undefined || idade > 90) {
      const tel = await telefoneDe(s, sock, inner, njid);
      registrar(`[inst ${s.instancia}] ligação antiga ignorada ${callId} de ${tel || njid} (feita há ${idade}s)`);
      return;
    }
    if (temAtual && !ehAtual) {
      // Já tem ligação neste número: recusa como ocupado e avisa o HELP (fica como perdida)
      const criador = (inner.attrs?.["call-creator"] as string) || njid;
      sock.query(buildRejectStanza(njid, callId, criador)).catch(() => {});
      const tel = await telefoneDe(s, sock, inner, njid);
      registrar(`[inst ${s.instancia}] ocupado: recusou ${callId} de ${tel || njid}`);
      enviarEvento({ t: "ocupado", instancia: s.instancia, callId, jid: njid, telefone: tel });
      return;
    }
    if (ehAtual) return; // oferta repetida
    const tel = await telefoneDe(s, sock, inner, njid);
    await cm.handleCallOffer(node, njid);
    const nova = cm.getCurrentCall();
    if (!nova || nova.callId !== callId) return;
    s.chamadaId = callId;
    s.telefoneChamada = tel;
    s.motivoFim = "";
    if (s.timerTimeout) clearTimeout(s.timerTimeout);
    // Segurança: se ninguém atender nem o cliente desistir, encerra em 90 s
    s.timerTimeout = setTimeout(() => {
      const c = cm.getCurrentCall();
      if (c && c.callId === callId && !c.isEnded && !c.isActive) {
        s.motivoFim = "sem_resposta";
        cm.rejectCall(callId, EndCallReason.Timeout).catch(() => {});
        finalizarChamada(s, callId, "sem_resposta");
      }
    }, 90_000);
    registrar(`[inst ${s.instancia}] recebida ${callId} de ${tel || njid}`);
    enviarEvento({ t: "recebida", instancia: s.instancia, callId, jid: njid, telefone: tel });
    avisarSessoes();
    return;
  }

  // Tudo que não é da ligação atual é ignorado (ex.: encerramento da ligação recusada por ocupado)
  if (!ehAtual) return;

  const entrada = atual!.direction === CallDirection.Incoming;
  switch (tag) {
    case "preaccept":
      await cm.handleCallPreaccept(node, njid);
      break;
    case "accept":
      if (entrada) {
        // Uma ligação recebida aceita por outro aparelho nosso (o celular): o HELP para de tocar
        if (doNossoCelular) {
          s.motivoFim = "atendida_no_celular";
          enviarEvento({ t: "atendida_celular", instancia: s.instancia, callId });
        }
        break;
      }
      await cm.handleCallAccept(node, njid);
      break;
    case "reject":
      if (entrada) {
        if (doNossoCelular) s.motivoFim = "recusada_no_celular";
        break; // o encerramento chega em seguida
      }
      // Ligação feita pelo HELP e o cliente recusou
      s.motivoFim = "cliente_recusou";
      await cm.endCall(EndCallReason.Declined);
      break;
    case "transport":
      await cm.handleCallTransport(node, njid);
      break;
    case "terminate":
      cm.handleCallTerminate(node);
      break;
    case "relaylatency":
      await cm.handleCallRelaylatency(node, njid);
      break;
    case "mute_v2":
      await cm.handleCallMuteV2(node, njid);
      break;
    case "relay_election":
      cm.handleRelayElection(node);
      break;
  }
}

async function telefoneDe(s: Sessao, sock: WASocket, inner: BinaryNode, jid: string): Promise<string> {
  const pn = inner.attrs?.["caller_pn"] as string | undefined;
  if (pn) return soDigitos(parteUser(pn));
  if (jid.endsWith("@s.whatsapp.net")) return soDigitos(parteUser(jid));
  try {
    const achado = await (sock as any).signalRepository?.lidMapping?.getPNForLID?.(jid);
    if (achado) return soDigitos(parteUser(achado));
  } catch {
    /* sem mapeamento */
  }
  return "";
}

function finalizarChamada(s: Sessao, callId: string | undefined, motivoMotor: string | undefined): void {
  if (!callId || callId !== s.chamadaId) return;
  const motivo = s.motivoFim || motivoMotor || "encerrada";
  s.chamadaId = null;
  s.telefoneChamada = "";
  s.motivoFim = "";
  if (s.timerTimeout) {
    clearTimeout(s.timerTimeout);
    s.timerTimeout = null;
  }
  if (s.audio && s.audio.readyState === WebSocket.OPEN) {
    try {
      s.audio.close(1000, "fim");
    } catch {}
  }
  s.audio = null;
  registrar(`[inst ${s.instancia}] encerrada ${callId} (${motivo})`);
  enviarEvento({ t: "encerrada", instancia: s.instancia, callId, motivo });
  avisarSessoes();
}

function apagarAuth(inst: number): void {
  try {
    fs.rmSync(path.join(PASTA_AUTH, `inst_${inst}`), { recursive: true, force: true });
  } catch {}
}

async function pararSessao(inst: number, deslogar: boolean): Promise<void> {
  const s = sessoes.get(inst);
  if (!s) return;
  s.parando = true;
  if (s.chamadaId) {
    try {
      await s.cm?.endCall();
    } catch {}
    finalizarChamada(s, s.chamadaId, "servico_parado");
  }
  try {
    if (deslogar) await s.sock?.logout();
    else s.sock?.end(undefined);
  } catch {}
  s.cm?.destroy?.();
  s.sock = null;
  s.cm = null;
  if (deslogar) {
    apagarAuth(inst);
    sessoes.delete(inst);
    salvarSessoes();
  }
  avisarSessoes();
}

// ===================== Comandos do HELP =====================
function sessaoPronta(inst: number): Sessao {
  const s = sessoes.get(Number(inst));
  if (!s) throw new Error("Ligações não ativadas para esta conexão.");
  if (s.status !== "conectado" || !s.sock || !s.cm) throw new Error("O WhatsApp de ligações desta conexão não está conectado.");
  return s;
}

async function executar(cmd: any): Promise<unknown> {
  switch (cmd.t) {
    case "sessoes":
      return resumoSessoes();
    case "conectar": {
      const inst = Number(cmd.instancia);
      if (!inst) throw new Error("Instância inválida.");
      await iniciarSessao(inst, String(cmd.nome ?? ""));
      return resumoSessoes();
    }
    case "desconectar":
      await pararSessao(Number(cmd.instancia), true);
      return resumoSessoes();
    case "ligar": {
      const s = sessaoPronta(cmd.instancia);
      const atual = s.cm!.getCurrentCall();
      if (s.chamadaId || (atual && !atual.isEnded)) throw new Error("Já existe uma ligação em andamento neste número.");
      const numero = soDigitos(cmd.numero);
      if (numero.length < 10) throw new Error("Número inválido.");
      s.cm!.setExternalAudioMode(true);
      const callId = await s.cm!.startCall({ peerJid: `${numero}@s.whatsapp.net`, isVideo: false });
      s.chamadaId = callId;
      s.telefoneChamada = numero;
      s.motivoFim = "";
      if (s.timerTimeout) clearTimeout(s.timerTimeout);
      // Cliente não atendeu em 60 s: encerra (igual ao WhatsApp)
      s.timerTimeout = setTimeout(() => {
        const c = s.cm?.getCurrentCall();
        if (c && c.callId === callId && !c.isEnded && !c.isActive) {
          s.motivoFim = "nao_atendeu";
          s.cm?.endCall(EndCallReason.Timeout).catch(() => {});
        }
      }, 60_000);
      registrar(`[inst ${s.instancia}] ligando ${callId} para ${numero}`);
      avisarSessoes();
      return { callId };
    }
    case "atender": {
      const s = sessaoPronta(cmd.instancia);
      if (s.chamadaId !== cmd.callId) throw new Error("Essa ligação não está mais tocando.");
      const c = s.cm!.getCurrentCall();
      if (!c || c.isEnded || !c.canAccept) throw new Error("Essa ligação não pode mais ser atendida.");
      s.cm!.setExternalAudioMode(true);
      await s.cm!.acceptCall(cmd.callId);
      if (s.timerTimeout) {
        clearTimeout(s.timerTimeout);
        s.timerTimeout = null;
      }
      return { ok: true };
    }
    case "recusar": {
      const s = sessaoPronta(cmd.instancia);
      if (s.chamadaId !== cmd.callId) return { ok: true };
      s.motivoFim = "recusada";
      await s.cm!.rejectCall(cmd.callId, EndCallReason.Declined);
      finalizarChamada(s, cmd.callId, "recusada");
      return { ok: true };
    }
    case "desligar": {
      const s = sessoes.get(Number(cmd.instancia));
      if (!s || s.chamadaId !== cmd.callId) return { ok: true };
      const c = s.cm?.getCurrentCall();
      if (!s.motivoFim) s.motivoFim = c && !c.isActive ? "cancelada" : "desligada_help";
      await s.cm?.endCall(EndCallReason.UserEnded);
      finalizarChamada(s, cmd.callId, s.motivoFim);
      return { ok: true };
    }
    case "mutar": {
      const s = sessaoPronta(cmd.instancia);
      if (s.chamadaId === cmd.callId) s.cm!.setMute(!!cmd.valor);
      return { ok: true };
    }
    default:
      throw new Error(`Comando desconhecido: ${cmd.t}`);
  }
}

// ===================== Servidor (só 127.0.0.1) =====================
const controles = new Set<WebSocket>();

function enviarEvento(obj: unknown): void {
  const txt = JSON.stringify(obj);
  for (const ws of controles) if (ws.readyState === WebSocket.OPEN) ws.send(txt);
}

const server = http.createServer((req, res) => {
  if (req.url === "/saude") {
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ ok: true, sessoes: resumoSessoes().map(({ qr, ...x }) => x) }));
    return;
  }
  res.writeHead(404);
  res.end();
});

const wssControle = new WebSocketServer({ noServer: true });
const wssAudio = new WebSocketServer({ noServer: true });

server.on("upgrade", (req, socket, head) => {
  const url = new URL(req.url ?? "/", "http://127.0.0.1");
  if (!tokenValido(req.headers["x-help-token"])) {
    socket.write("HTTP/1.1 401 Unauthorized\r\n\r\n");
    socket.destroy();
    return;
  }
  if (url.pathname === "/controle") {
    wssControle.handleUpgrade(req, socket, head, (ws) => wssControle.emit("connection", ws, req));
  } else if (url.pathname === "/audio") {
    wssAudio.handleUpgrade(req, socket, head, (ws) => wssAudio.emit("connection", ws, req, url));
  } else {
    socket.write("HTTP/1.1 404 Not Found\r\n\r\n");
    socket.destroy();
  }
});

wssControle.on("connection", (ws: WebSocket) => {
  controles.add(ws);
  registrar("HELP conectado ao canal de controle");
  ws.send(JSON.stringify({ t: "sessoes", lista: resumoSessoes() }));
  ws.on("message", async (data) => {
    let cmd: any;
    try {
      cmd = JSON.parse(data.toString());
    } catch {
      return;
    }
    try {
      const dados = await executar(cmd);
      ws.send(JSON.stringify({ t: "resposta", id: cmd.id, ok: true, dados }));
    } catch (e: any) {
      ws.send(JSON.stringify({ t: "resposta", id: cmd.id, ok: false, erro: e?.message || String(e) }));
    }
  });
  ws.on("close", () => {
    controles.delete(ws);
    registrar("HELP desconectou do canal de controle");
  });
});

wssAudio.on("connection", (ws: WebSocket, _req: http.IncomingMessage, url: URL) => {
  const inst = Number(url.searchParams.get("instancia"));
  const callId = url.searchParams.get("callId") ?? "";
  const s = sessoes.get(inst);
  if (!s || !callId || s.chamadaId !== callId) {
    ws.close(4004, "ligacao_inexistente");
    return;
  }
  if (s.audio && s.audio !== ws) {
    try {
      s.audio.close(4001, "substituido");
    } catch {}
  }
  s.audio = ws;
  ws.on("message", (data: Buffer, binario: boolean) => {
    if (!binario || s.audio !== ws || s.chamadaId !== callId || !s.cm) return;
    const n = Math.floor(data.length / 2);
    const f = new Float32Array(n);
    for (let i = 0; i < n; i++) f[i] = data.readInt16LE(i * 2) / 32768;
    try {
      s.cm.feedLiveAudio(f);
    } catch {}
  });
  ws.on("close", () => {
    if (s.audio === ws) s.audio = null;
  });
});

server.listen(config.porta, "127.0.0.1", () => {
  registrar(`HelpLigacao ouvindo em 127.0.0.1:${config.porta}`);
  for (const salva of lerSessoesSalvas()) {
    iniciarSessao(salva.instancia, salva.nome).catch((e) => registrar(`[inst ${salva.instancia}] não iniciou: ${e?.message || e}`));
  }
});

// Encerramento limpo (NSSM / Ctrl+C): desliga ligações em andamento sem deslogar os números
async function encerrar(): Promise<void> {
  registrar("Encerrando serviço...");
  for (const s of sessoes.values()) await pararSessao(s.instancia, false).catch(() => {});
  process.exit(0);
}
process.on("SIGINT", encerrar);
process.on("SIGTERM", encerrar);
process.on("uncaughtException", (e) => registrar(`ERRO não tratado: ${e?.stack || e}`));
process.on("unhandledRejection", (e: any) => registrar(`Promessa rejeitada: ${e?.stack || e}`));
