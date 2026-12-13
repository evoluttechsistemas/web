/**
 * Log do serviço: logs/ligacao-AAAA-MM-DD.log (guarda 15 dias).
 * O motor de chamada escreve muita coisa no console (STUN, pacotes...). Fora do modo
 * LIGACAO_DEBUG=1, só passam para o arquivo as linhas úteis para diagnóstico.
 */
import fs from "fs";
import path from "path";
import { fileURLToPath } from "url";

const PASTA = path.join(path.resolve(path.dirname(fileURLToPath(import.meta.url)), ".."), "logs");
const DEBUG = process.env.LIGACAO_DEBUG === "1";
const UTEIS = /\[CallManager\]|CALL-STATS|\bERRO|\berror\b|Error|FATAL|exception/i;

fs.mkdirSync(PASTA, { recursive: true });

function arquivoDoDia(): string {
  const d = new Date();
  const dia = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
  return path.join(PASTA, `ligacao-${dia}.log`);
}

function hora(): string {
  return new Date().toLocaleTimeString("pt-BR", { hour12: false });
}

function gravar(linha: string): void {
  try {
    fs.appendFileSync(arquivoDoDia(), linha.endsWith("\n") ? linha : linha + "\n");
  } catch {
    /* log nunca derruba o serviço */
  }
}

/** Linha do próprio serviço: sempre vai para o console e para o arquivo. */
export function registrar(msg: string): void {
  const linha = `[${hora()}] ${msg}`;
  origLog(linha);
  gravar(linha);
}

const origLog = console.log.bind(console);
const origErr = console.error.bind(console);

function filtrar(args: unknown[], erro: boolean): void {
  const texto = args.map((a) => (typeof a === "string" ? a : a instanceof Error ? a.stack ?? a.message : safe(a))).join(" ");
  if (DEBUG || erro || UTEIS.test(texto)) {
    const linha = `[${hora()}] ${texto}`;
    (erro ? origErr : origLog)(linha);
    gravar(linha);
  }
}

function safe(v: unknown): string {
  try {
    return JSON.stringify(v);
  } catch {
    return String(v);
  }
}

console.log = (...a: unknown[]) => filtrar(a, false);
console.info = console.log;
console.warn = (...a: unknown[]) => filtrar(a, false);
console.error = (...a: unknown[]) => filtrar(a, true);

// Limpeza: apaga logs com mais de 15 dias
try {
  const limite = Date.now() - 15 * 24 * 3600 * 1000;
  for (const f of fs.readdirSync(PASTA)) {
    const p = path.join(PASTA, f);
    if (f.startsWith("ligacao-") && fs.statSync(p).mtimeMs < limite) fs.rmSync(p, { force: true });
  }
} catch {
  /* sem limpeza */
}
