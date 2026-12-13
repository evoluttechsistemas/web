# wa-node-call-ba

Harness em **Node.js + TypeScript** para **fazer e receber chamadas de voz do WhatsApp** de forma nativa (áudio real, bidirecional), usando a biblioteca **[Baileys](https://github.com/WhiskeySockets/Baileys)** para a sinalização e um transporte de mídia próprio (codec **MLow**, SRTP e relays SCTP sobre WebRTC).

Serve como base de testes antes de integrar chamadas de voz a um projeto maior.

> ⚠️ **Aviso:** projeto de estudo/engenharia reversa do protocolo de chamadas do WhatsApp. Use apenas com contas próprias e de forma responsável. Não é afiliado ao WhatsApp/Meta.

---

## O que já funciona

- ✅ Conexão ao WhatsApp via **QR Code** (com reconexão automática).
- ✅ **Receber** chamada de voz e atender (áudio bidirecional).
- ✅ **Fazer** chamada de voz (áudio bidirecional).
- ✅ Dois modos de teste: **terminal (CLI)** e **página web**.
- ✅ Tocar um arquivo de áudio na chamada (atendimento automático com um tom de teste).

---

## Requisitos

| Requisito | Observação |
|-----------|------------|
| **Node.js 18+** (testado no 22) | https://nodejs.org |
| **ffmpeg** no PATH | Necessário para decodificar áudio (`ffmpeg -version` deve funcionar). Windows: https://www.gyan.dev/ffmpeg/builds/ |
| **Git** | Para clonar |
| Uma conta de **WhatsApp** | Para parear via QR (use "Aparelhos conectados") |

As bibliotecas nativas do codec MLow (`opus_mlow`) já vêm no repositório na pasta [`native/`](native/) para **Windows (x64)**, **Linux (x64/arm64)** e **macOS (universal)**. Se necessário, aponte para outro binário com a variável `MLOW_LIB_PATH`.

Principais dependências (instaladas via `npm install`): `baileys`, `@roamhq/wrtc` (WebRTC/SCTP), `koffi` (FFI para o codec nativo), `fluent-ffmpeg`, `pino`, `ws`, `express`, `qrcode-terminal`, `node-cache`.

---

## Instalação

```bash
git clone https://github.com/paulohsilvestre/wa-node-call-ba.git
cd wa-node-call-ba
npm install
```

Não há passo de build: o projeto roda direto em TypeScript com **[tsx](https://github.com/privatenumber/tsx)**.

---

## Primeiro uso: conectar ao WhatsApp (QR Code)

Rode **qualquer** um dos modos (CLI ou web). Na primeira execução, um **QR Code é desenhado no terminal**:

```bash
npm start
```

No celular:

1. Abra o **WhatsApp** → **Configurações** → **Aparelhos conectados**.
2. Toque em **Conectar um aparelho**.
3. **Escaneie o QR Code** que apareceu no terminal.

Você verá, em sequência (é **normal** o WhatsApp derrubar a conexão uma vez logo após o pareamento — o app reconecta sozinho):

```
QR Code recebido — escaneie no WhatsApp (Aparelhos conectados):
█▀▀▀▀▀█ ... (QR)
Desconectado {statusCode: 515, reason: "restartRequired"}
Reconectando...
Conectado ao WhatsApp!
```

A sessão fica salva em **`baileys_auth_info/`** — nas próximas vezes **não** pede QR de novo.

> 🔒 A pasta `baileys_auth_info/` contém as **credenciais da sua sessão** do WhatsApp. Ela está no `.gitignore` e **nunca** deve ser commitada/compartilhada. Para desconectar/trocar de conta, apague essa pasta e reconecte.

> ⚠️ **Rode apenas UMA instância por vez** com a mesma sessão (ou CLI **ou** web, e sem o WhatsApp Web aberto no navegador). Duas instâncias na mesma sessão causam conflito (`connectionReplaced / 440`) e o app para.

---

## Modo 1 — Terminal (CLI)

```bash
npm start
```

Depois de `Conectado ao WhatsApp!`, digite comandos **direto no terminal**:

| Comando | Ação |
|---------|------|
| `ligar <numero>` | Liga para um número (DDI+DDD+numero, só dígitos). Ex.: `ligar 5511999998888` |
| `desligar` | Encerra a chamada atual |
| `mutar` / `desmutar` | Silencia / reativa o microfone (áudio enviado) |
| `info` | Mostra o estado da chamada atual |
| `audio <caminho>` | Carrega um áudio (mp3/wav/…) que será enviado na chamada |
| `ajuda` | Lista os comandos |
| `sair` | Encerra o programa |

**Receber:** ligue de outro número para a conta conectada — o app **auto-atende** e toca um **tom de teste** (arpejo), gerado automaticamente em `assets/test-tone.wav`. Quem ligou deve ouvir o tom (valida o envio de áudio). No CLI o áudio recebido é decodificado, mas **não sai no alto-falante** (para ouvir/conversar de verdade, use o modo web abaixo).

---

## Modo 2 — Página Web (ligar e conversar) ⭐

Este é o modo para **conversar de verdade** (seu microfone ↔ WhatsApp):

```bash
npm run web
```

Você verá:

```
Página web em: http://localhost:3000
Conectado ao WhatsApp!
```

Abra **http://localhost:3000** no navegador (Chrome/Edge recomendados). A página faz a **ponte de áudio**: captura o microfone do navegador (16 kHz mono) e toca o áudio recebido do WhatsApp.

### Fazer uma chamada (ligar)
1. Digite o **número** (DDI+DDD, ex.: `5511999998888`) ou um JID.
2. Clique **📞 Ligar** — o navegador pede permissão do **microfone** (permita).
3. Quando atenderem, **fale e ouça**. As barras 🎙️ (mic) e 🔊 (alto-falante) mostram os níveis.
4. **🔴 Desligar** encerra; **🔇 Mutar** silencia o mic.

### Receber uma chamada (atender)
1. Ligue do celular para a conta conectada.
2. Na página aparece **✅ Atender** — clique para entrar na chamada e conversar.

> Requisitos do navegador: o microfone só é liberado em **localhost** ou **HTTPS**. `http://localhost:3000` já é considerado seguro pelo navegador. Se aparecer no log `Aviso: navegador usou 48000Hz`, avise — significa que o navegador não respeitou os 16 kHz.

---

## Variáveis de ambiente

| Variável | Uso |
|----------|-----|
| `PORT` | Porta do servidor web (padrão `3000`) |
| `MLOW_LIB_PATH` | Caminho absoluto para a lib nativa `opus_mlow` (se a detecção automática falhar) |
| `LOG_FILE` | Caminho do arquivo de log (padrão `voip.log` na raiz) |
| `NO_WA=1` | Sobe **só o servidor web**, sem conectar ao WhatsApp (útil para testar a UI) |

Todo o stdout/stderr é espelhado para **`voip.log`** automaticamente ([`filelog.ts`](filelog.ts)) — ótimo para depurar chamadas sem depender do terminal.

---

## Scripts

| Script | O que faz |
|--------|-----------|
| `npm start` | Modo CLI (`tsx example.ts`) |
| `npm run dev` | Igual ao start, com reload (`tsx watch`) |
| `npm run web` | Servidor web + ponte de áudio (`tsx server.ts`) |
| `npm run typecheck` | Checagem de tipos (`tsc --noEmit`) |

---

## Como funciona (visão geral)

- **Sinalização:** [Baileys](https://github.com/WhiskeySockets/Baileys) para conectar, receber/enviar os stanzas de chamada (`offer`, `preaccept`, `accept`, `transport`, `terminate`, etc.).
- **Mídia:** áudio 16 kHz mono → codec **MLow** (opus_mlow nativo via `koffi`) → **SRTP** (chaves derivadas por JID a partir da `call_key`) → **relays** do WhatsApp via **SCTP/DataChannel (WebRTC, `@roamhq/wrtc`)** com SDP "mungido" para falar direto com o relay.
- **Web:** microfone do navegador → WebSocket → `feedLiveAudio()`; e evento `call:audio` → WebSocket → playback no navegador.

### Arquivos principais
- [`example.ts`](example.ts) — modo CLI + reconexão + console de comandos.
- [`server.ts`](server.ts) — servidor HTTP/WebSocket + ponte de áudio.
- [`public/index.html`](public/index.html) — interface web (WebAudio 16 kHz).
- [`src/call-manager.ts`](src/call-manager.ts) — coração das chamadas (estado, SRTP, SSRC, relays).
- [`src/sctp-relay.ts`](src/sctp-relay.ts) — conexão aos relays via WebRTC/SCTP.
- [`src/mlow-codec.ts`](src/mlow-codec.ts) — codec MLow via FFI.
- [`tone.ts`](tone.ts) — gera o tom de teste do atendimento automático.

---

## Solução de problemas

- **Cai logo após ler o QR:** é o `restartRequired (515)` — normal. O app reconecta sozinho; aguarde `Conectado ao WhatsApp!`.
- **`Conexão SUBSTITUÍDA (440)`:** há outra instância/WhatsApp Web usando a mesma sessão. Feche as outras e rode só uma.
- **`native lib ... not found`:** o binário do codec não foi encontrado — confira a pasta `native/` ou defina `MLOW_LIB_PATH`.
- **Sem áudio no navegador:** confirme a permissão do microfone e use `localhost`/HTTPS.
- **Chamada conecta mas "falo e não me ouvem" ou "ouço e não me ouvem":** normalmente é rota de relay; veja os logs `[SEND]`/`[RECV]`/`CALL-STATS` no `voip.log`.

---

## Créditos

- **[@w3nder](https://github.com/w3nder)** — disponibilizou os arquivos base que serviram de ponto de partida para melhorar.
- **[JotaDev66/WaCalls](https://github.com/JotaDev66/WaCalls)** — implementação de referência (Go) do protocolo de chamadas do WhatsApp, usada para conferir os passos corretos da mídia/relay.
- Sinalização: [Baileys / WhiskeySockets](https://github.com/WhiskeySockets/Baileys).

Uso educacional/experimental.
