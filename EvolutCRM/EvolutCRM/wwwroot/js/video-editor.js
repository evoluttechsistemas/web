// Editor de vídeo do HELP (biblioteca de vídeos).
// Linha do tempo com zoom, miniaturas e forma de onda; seleção de trecho + Delete (o espaço se fecha sozinho);
// dividir, aparar, velocidade e mudo por clipe; textos, destaques e áreas borradas; volume e transições;
// desfazer/refazer. A prévia roda no navegador; o vídeo final é gerado pelo FFmpeg no servidor.
// Uso: evolutVideoEditor.abrir({ codigo, link, titulo, duracao, podeSubstituir }, { api, headers, toast }) → { editado, codigo }
window.evolutVideoEditor = (function () {
    "use strict";

    const AZUL = "#156494", TURQ = "#0196AA";
    const VELS = [0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3, 4];
    const CORES = [["#ffffff", "Branco"], ["#12344c", "Escuro"], [AZUL, "Azul"], [TURQ, "Turquesa"], ["#ffd43b", "Amarelo"], ["#e5484d", "Vermelho"]];
    const FUNDOS = [["", "Sem fundo"], ["rgba(10,30,45,0.8)", "Escuro"], ["rgba(21,100,148,0.92)", "Azul"], ["rgba(1,150,170,0.92)", "Turquesa"], ["rgba(255,255,255,0.94)", "Claro"]];
    const R_H = 28, V_Y = 34, V_H = 62, A_Y = 102, A_H = 46, C_H = 154, LANE_H = 26;
    let uid = 1;

    function fmt(t, dec) {
        t = Math.max(0, Math.round((t || 0) * 1000) / 1000);
        const h = Math.floor(t / 3600), m = Math.floor(t % 3600 / 60), s = t % 60;
        const ss = dec ? s.toFixed(1).padStart(4, "0") : String(Math.floor(s)).padStart(2, "0");
        return (h ? h + ":" + String(m).padStart(2, "0") : m) + ":" + ss;
    }
    const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
    const clamp = (v, a, b) => Math.min(b, Math.max(a, v));

    function css() {
        if (document.getElementById("ved-css")) return;
        const s = document.createElement("style");
        s.id = "ved-css";
        s.textContent = `
.ved-fundo{position:fixed;inset:0;z-index:2147483005;background:rgba(6,22,33,.72);display:flex;align-items:stretch;justify-content:center;padding:14px;font-family:'Segoe UI',system-ui,sans-serif}
.ved{flex:1;max-width:1700px;display:flex;flex-direction:column;background:#F0FEFD;border-radius:14px;overflow:hidden;box-shadow:0 30px 80px rgba(0,0,0,.45);color:#12344c;min-height:0}
.ved button{font-family:inherit}
.ved-top{display:flex;align-items:center;gap:12px;padding:9px 14px;background:linear-gradient(135deg,#156494,#0196AA);color:#fff}
.ved-tit{display:flex;align-items:center;gap:10px;flex:1;min-width:0}
.ved-tit b{font-size:15px;white-space:nowrap}
.ved-nome{font-size:13px;opacity:.9;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.ved-top-acoes{display:flex;align-items:center;gap:6px}
.ved-ic{border:0;background:rgba(255,255,255,.16);color:#fff;width:34px;height:32px;border-radius:8px;cursor:pointer;font-size:16px;line-height:1}
.ved-ic:hover:not(:disabled){background:rgba(255,255,255,.3)}.ved-ic:disabled{opacity:.4;cursor:default}
.ved-bt{border:0;border-radius:9px;padding:8px 15px;font-weight:700;font-size:13px;cursor:pointer}
.ved-bt.sec{background:rgba(255,255,255,.16);color:#fff}.ved-bt.sec:hover{background:rgba(255,255,255,.28)}
.ved-bt.pri{background:#fff;color:#156494}.ved-bt.pri:hover{color:#0196AA}
.ved-meio{flex:1;display:flex;min-height:0}
.ved-visu{flex:1;display:flex;flex-direction:column;min-width:0;background:#0a2433}
.ved-palco-wrap{flex:1;display:flex;align-items:center;justify-content:center;min-height:160px;padding:12px;position:relative}
.ved-palco{position:relative;background:#000;box-shadow:0 8px 30px rgba(0,0,0,.4)}
.ved-palco video{position:absolute;inset:0;width:100%;height:100%;display:block}
.ved-fade{position:absolute;inset:0;background:#000;opacity:0;pointer-events:none}
.ved-ovs{position:absolute;inset:0}
.ved-ov{position:absolute;cursor:move;user-select:none}
.ved-ov.borrar{backdrop-filter:blur(14px);-webkit-backdrop-filter:blur(14px);background:rgba(255,255,255,.04)}
.ved-ov.texto{white-space:pre;font-weight:700;line-height:1.25;padding:.3em .55em;border-radius:.25em;font-family:'Segoe UI',Arial,sans-serif}
.ved-ov.sel{outline:2px dashed #3fe0f0;outline-offset:2px}
.ved-ov.inativo{opacity:.35}
.ved-ov .alca{position:absolute;right:-7px;bottom:-7px;width:14px;height:14px;border-radius:50%;background:#0196AA;border:2px solid #fff;cursor:nwse-resize}
.ved-ov .rot{position:absolute;left:0;top:-20px;background:#0196AA;color:#fff;font:700 10px 'Segoe UI',sans-serif;border-radius:4px;padding:2px 6px;white-space:nowrap;pointer-events:none}
.ved-transp{display:flex;align-items:center;gap:6px;padding:8px 12px;background:#0d2c3e;color:#cfe7ef;flex-wrap:wrap}
.ved-tb{border:0;background:rgba(255,255,255,.08);color:#e7f6fa;min-width:34px;height:32px;border-radius:8px;cursor:pointer;font-size:14px;padding:0 9px}
.ved-tb:hover{background:rgba(255,255,255,.16)}
.ved-tb.play{background:#0196AA;color:#fff;min-width:44px;font-size:15px}.ved-tb.play:hover{background:#01aec5}
.ved-tempo{font:600 14px 'Segoe UI',sans-serif;font-variant-numeric:tabular-nums;margin-left:8px}
.ved-tempo b{color:#fff;font-size:16px}
.ved-esp{flex:1}
.ved-painel{width:330px;flex:none;display:flex;flex-direction:column;background:#fff;border-left:1px solid #d6ecf0;min-height:0}
.ved-abas{display:flex;border-bottom:1px solid #d6ecf0;background:#F0FEFD}
.ved-abas button{flex:1;border:0;background:transparent;padding:10px 4px;font-weight:700;font-size:12px;color:#4a6b7c;cursor:pointer;border-bottom:3px solid transparent}
.ved-abas button.on{color:#156494;border-bottom-color:#0196AA;background:#fff}
.ved-pc{flex:1;overflow:auto;padding:14px;display:flex;flex-direction:column;gap:12px;font-size:13px}
.ved-pc h4{margin:0;font-size:13px;color:#156494}
.ved-pc p{margin:0;color:#4a6b7c;line-height:1.45}
.ved-pc .muted{color:#6b8796;font-size:12px}
.ved-grupo{display:flex;flex-direction:column;gap:7px;padding:11px;border:1px solid #dcefF3;border-radius:10px;background:#fbfffe}
.ved-lin{display:flex;align-items:center;gap:6px;flex-wrap:wrap}
.ved-chip{border:1px solid #b9e0e6;background:#fff;color:#156494;border-radius:8px;padding:6px 10px;font-weight:700;font-size:12px;cursor:pointer}
.ved-chip:hover{border-color:#0196AA;color:#0196AA}
.ved-chip.on{background:#156494;border-color:#156494;color:#fff}
.ved-acao{border:0;border-radius:9px;padding:9px 12px;font-weight:700;font-size:13px;cursor:pointer;background:#156494;color:#fff;text-align:left}
.ved-acao:hover{background:#0196AA}
.ved-acao.leve{background:#e8f5f8;color:#156494}.ved-acao.leve:hover{background:#d5eef3}
.ved-acao.perigo{background:#fdecec;color:#b42318}.ved-acao.perigo:hover{background:#fbdada}
.ved-cor{width:26px;height:26px;border-radius:7px;border:2px solid #fff;box-shadow:0 0 0 1px #b9d6de;cursor:pointer}
.ved-cor.on{box-shadow:0 0 0 2px #0196AA}
.ved-pc textarea{width:100%;box-sizing:border-box;min-height:64px;border:1px solid #b9e0e6;border-radius:9px;padding:8px 10px;font:600 14px 'Segoe UI',sans-serif;resize:vertical;outline:0}
.ved-pc textarea:focus,.ved-pc select:focus{border-color:#0196AA;box-shadow:0 0 0 3px rgba(1,150,170,.15)}
.ved-pc input[type=range]{width:100%;accent-color:#0196AA}
.ved-pc select{border:1px solid #b9e0e6;border-radius:8px;padding:6px 8px;font:600 13px 'Segoe UI',sans-serif;color:#12344c}
.ved-kv{display:grid;grid-template-columns:auto 1fr;gap:4px 10px;font-size:12.5px}
.ved-kv span{color:#6b8796}.ved-kv b{color:#12344c;font-variant-numeric:tabular-nums}
.ved-item{display:flex;align-items:center;gap:8px;padding:7px 9px;border:1px solid #dcefF3;border-radius:9px;cursor:pointer;background:#fff}
.ved-item:hover{border-color:#0196AA}.ved-item.on{border-color:#0196AA;background:#e9f8fa}
.ved-item small{margin-left:auto;color:#6b8796;font-variant-numeric:tabular-nums}
.ved-tl{flex:none;background:#0c2b3d;color:#cfe7ef;border-top:1px solid #0b3b52}
.ved-tl-barra{display:flex;align-items:center;gap:6px;padding:7px 10px;flex-wrap:wrap;border-bottom:1px solid #0b3b52}
.ved-tl-barra .ved-tb{height:30px;font-size:12.5px;font-weight:700}
.ved-tl-barra .ved-tb.on{background:#0196AA;color:#fff}
.ved-tl-barra input[type=range]{width:150px;accent-color:#0196AA}
.ved-selinfo{font-size:12px;color:#9fd6e2;margin-left:6px}
.ved-selinfo b{color:#fff}
.ved-tl-corpo{display:flex;max-height:300px}
.ved-rots{width:78px;flex:none;background:#0a2433;font-size:11px;font-weight:700;color:#8fb7c7;border-right:1px solid #0b3b52}
.ved-rots div{display:flex;align-items:center;padding-left:10px}
.ved-scroll{flex:1;overflow:auto;position:relative}
.ved-inner{position:relative;min-height:100%}
.ved-inner canvas{position:sticky;left:0;display:block}
.ved-lanes{position:relative}
.ved-lane{position:relative;height:${LANE_H}px;border-bottom:1px solid rgba(255,255,255,.04)}
.ved-bar{position:absolute;top:3px;height:${LANE_H - 6}px;border-radius:6px;font:700 11px 'Segoe UI',sans-serif;color:#fff;display:flex;align-items:center;padding:0 8px;overflow:hidden;white-space:nowrap;cursor:grab;box-sizing:border-box}
.ved-bar.texto{background:#2d7fb4}.ved-bar.borrar{background:repeating-linear-gradient(135deg,#0196AA 0 6px,#0a8396 6px 12px)}.ved-bar.destaque{background:#c99a12}
.ved-bar.sel{box-shadow:0 0 0 2px #fff inset}
.ved-bar .h{position:absolute;top:0;bottom:0;width:8px;cursor:ew-resize;background:rgba(255,255,255,.25)}
.ved-bar .h.i{left:0}.ved-bar .h.f{right:0}
.ved-vazio{position:absolute;left:10px;top:5px;font-size:11.5px;color:#6f98aa;white-space:nowrap}
.ved-cab{position:absolute;top:0;bottom:0;width:2px;margin-left:-1px;background:#e5484d;pointer-events:none;z-index:3}
.ved-cab i{position:absolute;top:0;left:-6px;width:14px;height:14px;background:#e5484d;clip-path:polygon(0 0,100% 0,50% 100%);pointer-events:auto;cursor:ew-resize}
.ved-faixa{position:absolute;top:0;bottom:0;background:rgba(1,150,170,.22);border-left:2px solid #3fe0f0;border-right:2px solid #3fe0f0;pointer-events:none;z-index:2}
.ved-ocup{position:absolute;inset:0;background:rgba(240,254,253,.92);z-index:20;display:flex;align-items:center;justify-content:center}
.ved-ocup .cx{width:min(420px,90%);background:#fff;border-radius:14px;padding:22px;box-shadow:0 14px 40px rgba(0,0,0,.18);display:flex;flex-direction:column;gap:12px}
.ved-ocup b{color:#156494;font-size:16px}
.ved-prog{height:10px;border-radius:99px;background:#e3f1f3;overflow:hidden}.ved-prog i{display:block;height:100%;width:0;background:linear-gradient(90deg,#156494,#0196AA);transition:width .4s}
.ved-ocup .erro{color:#b42318;font-weight:600;font-size:13px}
.ved-ajuda{display:grid;grid-template-columns:auto 1fr;gap:6px 14px;font-size:13px}
.ved-ajuda kbd{background:#e8f5f8;border:1px solid #b9e0e6;border-radius:5px;padding:1px 7px;font:700 12px 'Segoe UI',sans-serif;color:#156494;white-space:nowrap}
@media (max-width:1000px){.ved-painel{width:270px}}`;
        document.head.appendChild(s);
    }

    class Editor {
        constructor(op, ctx, resolve) {
            this.op = op; this.ctx = ctx; this.resolve = resolve;
            this.s = { clipes: [], ov: [], volume: 1, fadeIn: 0, fadeOut: 0, qualidade: "original", copia: op.podeSubstituir === false };
            this.src = { dur: 0, w: 0, h: 0 };
            this.sel = { clipes: new Set(), ov: null, faixa: null };
            this.hist = []; this.fut = [];
            this.zoom = 0; this.t = 0; this.tocando = false; this.ci = 0;
            this.ima = true; this.aba = "clipe";
            this.seq = []; this.total = 0;
            this.sprite = null; this.quadros = null; this.onda = null; this.pps = 20;
            this.alterado = false;
            this.montar();
        }

        // ───────── Estrutura ─────────
        montar() {
            css();
            const f = this.f = document.createElement("div");
            f.className = "ved-fundo";
            f.innerHTML = `<div class="ved" role="dialog" aria-modal="true" tabindex="-1">
  <header class="ved-top">
    <div class="ved-tit"><b>✂ Editor de vídeo</b><span class="ved-nome"></span></div>
    <div class="ved-top-acoes">
      <button type="button" class="ved-ic" data-a="desfazer" title="Desfazer (Ctrl+Z)">↶</button>
      <button type="button" class="ved-ic" data-a="refazer" title="Refazer (Ctrl+Y)">↷</button>
      <button type="button" class="ved-ic" data-a="ajuda" title="Atalhos do teclado">⌨</button>
      <button type="button" class="ved-bt sec" data-a="fechar">Fechar sem salvar</button>
      <button type="button" class="ved-bt pri" data-a="exportar">Exportar vídeo</button>
    </div>
  </header>
  <div class="ved-meio">
    <section class="ved-visu">
      <div class="ved-palco-wrap"><div class="ved-palco"><video preload="auto" playsinline></video><div class="ved-fade"></div><div class="ved-ovs"></div></div></div>
      <div class="ved-transp">
        <button type="button" class="ved-tb" data-a="ir-inicio" title="Início (Home)">⏮</button>
        <button type="button" class="ved-tb" data-a="quadro-ant" title="Quadro anterior (←)">◀▏</button>
        <button type="button" class="ved-tb play" data-a="play" title="Reproduzir / pausar (Espaço)">▶</button>
        <button type="button" class="ved-tb" data-a="quadro-prox" title="Próximo quadro (→)">▕▶</button>
        <button type="button" class="ved-tb" data-a="ir-fim" title="Fim (End)">⏭</button>
        <span class="ved-tempo"><b>0:00.0</b> / 0:00.0</span>
        <span class="ved-esp"></span>
        <span class="ved-selinfo ved-orig"></span>
      </div>
    </section>
    <aside class="ved-painel">
      <nav class="ved-abas">
        <button type="button" data-aba="clipe">Clipe</button><button type="button" data-aba="texto">Texto</button>
        <button type="button" data-aba="efeitos">Efeitos</button><button type="button" data-aba="audio">Áudio</button>
        <button type="button" data-aba="exportar">Exportar</button>
      </nav>
      <div class="ved-pc"></div>
    </aside>
  </div>
  <section class="ved-tl">
    <div class="ved-tl-barra">
      <button type="button" class="ved-tb" data-a="dividir" title="Divide o clipe no cursor (S)">✂ Dividir</button>
      <button type="button" class="ved-tb" data-a="excluir" title="Remove a seleção e junta o espaço (Delete)">🗑 Excluir</button>
      <button type="button" class="ved-tb" data-a="marca-i" title="Início da seleção no cursor (I)">⟦ Entrada</button>
      <button type="button" class="ved-tb" data-a="marca-o" title="Fim da seleção no cursor (O)">Saída ⟧</button>
      <button type="button" class="ved-tb" data-a="limpar-sel" title="Limpar seleção (Esc)">Limpar seleção</button>
      <button type="button" class="ved-tb on" data-a="ima" title="Encaixar nas bordas dos clipes e no cursor">🧲 Ímã</button>
      <span class="ved-selinfo ved-info"></span>
      <span class="ved-esp"></span>
      <button type="button" class="ved-tb" data-a="zoom-menos" title="Diminuir zoom (−)">−</button>
      <input type="range" class="ved-zoom" min="0" max="1000" value="0" title="Zoom da linha do tempo (Ctrl + roda do mouse)" />
      <button type="button" class="ved-tb" data-a="zoom-mais" title="Aumentar zoom (+)">+</button>
      <button type="button" class="ved-tb" data-a="ajustar" title="Mostrar o vídeo inteiro (Ctrl+0)">Ajustar</button>
    </div>
    <div class="ved-tl-corpo">
      <div class="ved-rots">
        <div style="height:${R_H}px"></div><div style="height:${V_Y - R_H}px"></div>
        <div style="height:${V_H}px">🎞 Vídeo</div><div style="height:${A_Y - V_Y - V_H}px"></div>
        <div style="height:${A_H}px">🔊 Áudio</div><div style="height:${C_H - A_Y - A_H}px"></div>
        <div class="ved-rot-ef" style="height:${LANE_H}px">✨ Efeitos</div>
      </div>
      <div class="ved-scroll"><div class="ved-inner"><canvas></canvas><div class="ved-lanes"></div><div class="ved-faixa" hidden></div><div class="ved-cab"><i></i></div></div></div>
    </div>
  </section>
</div>`;
            document.body.appendChild(f);
            const $ = q => f.querySelector(q);
            this.el = {
                raiz: $(".ved"), nome: $(".ved-nome"), v: $("video"), palco: $(".ved-palco"), wrap: $(".ved-palco-wrap"), fade: $(".ved-fade"),
                ovs: $(".ved-ovs"), tempo: $(".ved-tempo"), play: $('[data-a="play"]'), pc: $(".ved-pc"), abas: $(".ved-abas"),
                scroll: $(".ved-scroll"), inner: $(".ved-inner"), cv: $("canvas"), lanes: $(".ved-lanes"), cab: $(".ved-cab"),
                faixa: $(".ved-faixa"), zoom: $(".ved-zoom"), info: $(".ved-info"), orig: $(".ved-orig"), rotEf: $(".ved-rot-ef"),
                desfazer: $('[data-a="desfazer"]'), refazer: $('[data-a="refazer"]'), ima: $('[data-a="ima"]')
            };
            this.el.nome.textContent = this.op.titulo || "";
            this.ligar();
            this.carregar();
            setTimeout(() => this.el.raiz.focus(), 30);
        }

        ligar() {
            const el = this.el, v = el.v;
            this.f.addEventListener("click", e => this.clique(e));
            el.abas.addEventListener("click", e => { const a = e.target.closest("[data-aba]"); if (a) { this.aba = a.dataset.aba; this.painel(); } });
            el.pc.addEventListener("input", e => this.entradaPainel(e));
            el.pc.addEventListener("change", e => this.entradaPainel(e, true));
            el.zoom.addEventListener("input", () => this.definirZoom(this.zoomDoSlider(+el.zoom.value), el.scroll.clientWidth / 2));
            el.scroll.addEventListener("scroll", () => this.desenhar());
            el.scroll.addEventListener("wheel", e => {
                if (e.ctrlKey || e.metaKey) {
                    e.preventDefault();
                    const r = el.scroll.getBoundingClientRect();
                    this.definirZoom(this.zoom * (e.deltaY < 0 ? 1.25 : 0.8), e.clientX - r.left);
                } else if (!e.shiftKey && Math.abs(e.deltaY) > Math.abs(e.deltaX)) {
                    e.preventDefault();
                    el.scroll.scrollLeft += e.deltaY;
                }
            }, { passive: false });
            el.cv.addEventListener("pointerdown", e => this.cvDown(e));
            el.cv.addEventListener("pointermove", e => this.cvMove(e));
            el.cv.addEventListener("pointerup", e => this.cvUp(e));
            el.cab.querySelector("i").addEventListener("pointerdown", e => {
                e.preventDefault(); this.pausar();
                const mover = ev => this.buscar(this.tempoX(ev.clientX));
                const soltar = () => { window.removeEventListener("pointermove", mover); window.removeEventListener("pointerup", soltar); };
                window.addEventListener("pointermove", mover); window.addEventListener("pointerup", soltar);
            });
            el.lanes.addEventListener("pointerdown", e => this.barraDown(e));
            el.ovs.addEventListener("pointerdown", e => this.ovDown(e));
            el.palco.addEventListener("pointerdown", e => { if (e.target === el.ovs || e.target === v) { this.sel.ov = null; this.render(); this.painel(); } });

            this.teclas = e => this.tecla(e);
            document.addEventListener("keydown", this.teclas, true);
            this.redim = () => { this.ajustarPalco(); this.desenhar(); };
            window.addEventListener("resize", this.redim);
            this.ro = new ResizeObserver(() => this.redim());
            this.ro.observe(el.wrap); this.ro.observe(el.scroll);

            v.addEventListener("loadedmetadata", () => {
                this.ajustarPalco();
                if (isFinite(v.duration) && v.duration > 0) this.definirDuracao(v.duration);
                else v.currentTime = 1e101; // gravação sem índice: força o navegador a descobrir a duração
            });
            v.addEventListener("durationchange", () => {
                if (isFinite(v.duration) && v.duration > 0 && !this.src.dur) { this.definirDuracao(v.duration); v.currentTime = 0; }
            });
            v.addEventListener("error", () => this.ctx.toast && this.ctx.toast("Não foi possível abrir o vídeo no editor.", "danger"));
        }

        async carregar() {
            this.el.v.src = this.op.link;
            // Miniaturas e onda do áudio (o servidor prepara na primeira vez)
            for (let i = 0; i < 240 && this.f.isConnected; i++) {
                try {
                    const r = await fetch(`/api/videos/${this.op.codigo}/analise`, { headers: this.ctx.headers(), cache: "no-store" });
                    if (r.ok) {
                        const a = await r.json();
                        if (a.duracao > 0 && !this.src.dur) this.definirDuracao(a.duracao);
                        if (a.largura) { this.src.w = a.largura; this.src.h = a.altura; }
                        if (a.pronto) {
                            if (a.onda) {
                                const b = atob(a.onda); const arr = new Uint8Array(b.length);
                                for (let k = 0; k < b.length; k++) arr[k] = b.charCodeAt(k);
                                this.onda = arr; this.pps = a.pontosPorSeg || 20;
                            }
                            if (a.quadros) {
                                const img = new Image();
                                img.onload = () => { this.sprite = img; this.desenhar(); };
                                img.src = a.quadros.link;
                                this.quadros = a.quadros;
                            }
                            this.desenhar();
                            break;
                        }
                    }
                } catch { /* tenta de novo */ }
                await new Promise(r => setTimeout(r, 1500));
            }
        }

        definirDuracao(d) {
            if (this.src.dur) return;
            this.src.dur = d;
            if (!this.s.clipes.length) this.s.clipes = [{ id: uid++, ini: 0, fim: d, vel: 1, mudo: false }];
            this.layout();
            this.zoomMin = Math.max(0.5, (this.el.scroll.clientWidth - 30) / Math.max(1, this.total));
            this.definirZoom(this.zoomMin, 0);
            this.painel();
            this.render();
        }

        ajustarPalco() {
            const v = this.el.v, w = this.el.wrap;
            const r = v.videoWidth && v.videoHeight ? v.videoWidth / v.videoHeight : 16 / 9;
            if (!this.src.w && v.videoWidth) { this.src.w = v.videoWidth; this.src.h = v.videoHeight; }
            const mw = Math.max(100, w.clientWidth - 24), mh = Math.max(100, w.clientHeight - 24);
            const larg = Math.min(mw, mh * r);
            this.el.palco.style.width = larg + "px";
            this.el.palco.style.height = larg / r + "px";
            this.renderOvs();
        }

        // ───────── Sequência ─────────
        layout() {
            let s = 0;
            this.seq = this.s.clipes.map(c => { const len = (c.fim - c.ini) / c.vel; const o = { c, s0: s, s1: s + len }; s += len; return o; });
            this.total = s;
            if (this.t > this.total) this.t = this.total;
            const vazio = this.el.inner;
            vazio.style.width = Math.max(this.el.scroll.clientWidth, this.total * this.zoom + 160) + "px";
        }
        segEm(t) {
            const q = this.seq;
            for (let i = 0; i < q.length; i++) if (t < q[i].s1 - 1e-6 || i === q.length - 1) return i;
            return -1;
        }
        fonte(t) {
            const i = this.segEm(t); if (i < 0) return null;
            const g = this.seq[i]; return { i, g, src: g.c.ini + (clamp(t, g.s0, g.s1) - g.s0) * g.c.vel };
        }

        snapshot() { return JSON.stringify({ c: this.s.clipes, o: this.s.ov, v: this.s.volume, fi: this.s.fadeIn, fo: this.s.fadeOut }); }
        restaurar(j) {
            const d = JSON.parse(j);
            this.s.clipes = d.c; this.s.ov = d.o; this.s.volume = d.v; this.s.fadeIn = d.fi; this.s.fadeOut = d.fo;
            this.sel.clipes.clear(); if (this.sel.ov && !this.s.ov.some(o => o.id === this.sel.ov)) this.sel.ov = null;
            this.layout(); this.buscar(Math.min(this.t, this.total)); this.painel();
        }
        commit(fn) {
            this.pausar();
            const antes = this.snapshot();
            fn();
            if (this.snapshot() === antes) return;
            this.hist.push(antes); if (this.hist.length > 200) this.hist.shift();
            this.fut = []; this.alterado = true;
            this.layout(); this.render(); this.painel();
        }
        desfazer() { if (!this.hist.length) return; this.pausar(); this.fut.push(this.snapshot()); this.restaurar(this.hist.pop()); this.alterado = true; }
        refazer() { if (!this.fut.length) return; this.pausar(); this.hist.push(this.snapshot()); this.restaurar(this.fut.pop()); this.alterado = true; }

        // Ajusta os efeitos quando um trecho [a,b] da sequência some (o que vem depois anda para a esquerda)
        removerTempo(a, b) {
            const L = b - a, f = x => x <= a ? x : x >= b ? x - L : a;
            this.s.ov = this.s.ov.map(o => ({ ...o, ini: f(o.ini), fim: f(o.fim) })).filter(o => o.fim - o.ini >= 0.05);
        }
        // Um ponto da sequência ganhou (delta>0) ou perdeu (delta<0) tempo
        deslocarTempo(pos, delta) {
            if (Math.abs(delta) < 1e-6) return;
            if (delta < 0) { this.removerTempo(pos, pos - delta); return; }
            this.s.ov = this.s.ov.map(o => o.ini >= pos - 1e-6 ? { ...o, ini: o.ini + delta, fim: o.fim + delta } : o.fim > pos ? { ...o, fim: o.fim + delta } : o);
        }

        removerFaixa(a, b) {
            a = clamp(a, 0, this.total); b = clamp(b, 0, this.total);
            if (b - a < 0.02) return false;
            if (this.total - (b - a) < 0.3) { this.aviso("O vídeo não pode ficar vazio."); return false; }
            const novos = [];
            for (const g of this.seq) {
                const c = g.c;
                if (g.s1 <= a + 1e-6 || g.s0 >= b - 1e-6) { novos.push(c); continue; }
                if (g.s0 < a) novos.push({ ...c, id: uid++, fim: c.ini + (a - g.s0) * c.vel });
                if (g.s1 > b) novos.push({ ...c, id: uid++, ini: c.ini + (b - g.s0) * c.vel });
            }
            this.s.clipes = novos.filter(c => c.fim - c.ini >= 0.02);
            this.removerTempo(a, b);
            return true;
        }

        excluir() {
            const fx = this.sel.faixa;
            if (fx && fx.b - fx.a >= 0.02) {
                this.commit(() => { if (this.removerFaixa(fx.a, fx.b)) { this.sel.faixa = null; this.t = fx.a; } });
                this.buscar(Math.min(fx.a, this.total));
                return;
            }
            if (this.sel.clipes.size) {
                const ids = this.sel.clipes;
                const ranges = this.seq.filter(g => ids.has(g.c.id)).map(g => [g.s0, g.s1]).sort((x, y) => y[0] - x[0]);
                if (ranges.reduce((s, r) => s + r[1] - r[0], 0) >= this.total - 0.3) { this.aviso("O vídeo não pode ficar vazio."); return; }
                this.commit(() => {
                    for (const [a, b] of ranges) { this.layout(); this.removerFaixa(a, b); }
                    this.sel.clipes.clear();
                });
                this.buscar(Math.min(this.t, this.total));
                return;
            }
            if (this.sel.ov) {
                const id = this.sel.ov;
                this.commit(() => { this.s.ov = this.s.ov.filter(o => o.id !== id); this.sel.ov = null; });
                return;
            }
            this.aviso("Selecione um trecho (arraste na linha do tempo), um clipe ou um efeito e aperte Delete.");
        }

        dividir() {
            const t = this.t, i = this.segEm(t); if (i < 0) return;
            const g = this.seq[i];
            if (t - g.s0 < 0.03 || g.s1 - t < 0.03) { this.aviso("O cursor está na borda do clipe."); return; }
            const c = g.c, corte = c.ini + (t - g.s0) * c.vel;
            this.commit(() => {
                this.s.clipes.splice(i, 1, { ...c, fim: corte }, { ...c, id: uid++, ini: corte });
                this.sel.clipes.clear();
            });
        }

        // ───────── Reprodução (prévia da sequência) ─────────
        buscar(t) {
            if (!this.seq.length) return;
            this.t = clamp(t, 0, this.total);
            const f = this.fonte(this.t); if (!f) return;
            this.ci = f.i;
            const v = this.el.v, c = f.g.c;
            if (Math.abs(v.currentTime - f.src) > 0.005) v.currentTime = Math.min(f.src, c.fim - 0.001);
            v.playbackRate = c.vel;
            this.somClipe(c);
            this.render();
        }
        somClipe(c) { const v = this.el.v; v.muted = c.mudo || this.s.volume <= 0; v.volume = clamp(this.s.volume, 0, 1); }
        tocar() {
            if (!this.seq.length) return;
            if (this.t >= this.total - 0.03) this.buscar(0); else this.buscar(this.t);
            this.tocando = true;
            this.el.play.textContent = "❚❚";
            const p = this.el.v.play(); if (p && p.catch) p.catch(() => this.pausar());
            const loop = () => {
                if (!this.tocando) return;
                const g = this.seq[this.ci], v = this.el.v;
                if (!g) { this.pausar(); return; }
                const src = v.currentTime;
                if (src >= g.c.fim - 0.02 || v.ended) {
                    if (this.ci + 1 >= this.seq.length) { this.t = this.total; this.pausar(); this.render(); return; }
                    this.ci++;
                    const n = this.seq[this.ci].c;
                    v.currentTime = n.ini; v.playbackRate = n.vel; this.somClipe(n);
                    this.t = this.seq[this.ci].s0;
                } else if (src >= g.c.ini - 0.3) {
                    this.t = g.s0 + Math.max(0, src - g.c.ini) / g.c.vel;
                }
                this.seguirCursor();
                this.render();
                this.raf = requestAnimationFrame(loop);
            };
            this.raf = requestAnimationFrame(loop);
        }
        pausar() {
            if (!this.tocando) return;
            this.tocando = false; this.el.v.pause(); this.el.play.textContent = "▶";
            if (this.raf) cancelAnimationFrame(this.raf);
        }
        seguirCursor() {
            const sc = this.el.scroll, x = this.t * this.zoom;
            if (x < sc.scrollLeft + 20 || x > sc.scrollLeft + sc.clientWidth - 40) sc.scrollLeft = x - sc.clientWidth * 0.25;
        }

        // ───────── Zoom ─────────
        zoomDoSlider(v) { const min = this.zoomMin || 1, max = 400; return min * Math.pow(max / min, v / 1000); }
        sliderDoZoom(z) { const min = this.zoomMin || 1, max = 400; return Math.round(Math.log(z / min) / Math.log(max / min) * 1000); }
        definirZoom(z, ancoraPx) {
            const sc = this.el.scroll;
            this.zoomMin = Math.max(0.2, (sc.clientWidth - 30) / Math.max(1, this.total || this.src.dur || 1));
            z = clamp(z, this.zoomMin, 400);
            const tAnc = (sc.scrollLeft + ancoraPx) / (this.zoom || z);
            this.zoom = z;
            this.layout();
            sc.scrollLeft = Math.max(0, tAnc * z - ancoraPx);
            this.el.zoom.value = this.sliderDoZoom(z);
            this.render();
        }
        tempoX(clientX) {
            const r = this.el.scroll.getBoundingClientRect();
            return clamp((clientX - r.left + this.el.scroll.scrollLeft) / this.zoom, 0, this.total);
        }

        // Ímã: encaixa em bordas de clipes, cursor, efeitos e seleção
        imantar(t, ignorar) {
            if (!this.ima) return t;
            const lim = 8 / this.zoom;
            let melhor = t, d = lim;
            const pts = [0, this.total, this.t];
            this.seq.forEach(g => pts.push(g.s0, g.s1));
            this.s.ov.forEach(o => { if (o.id !== ignorar) pts.push(o.ini, o.fim); });
            for (const p of pts) { const dd = Math.abs(p - t); if (dd < d) { d = dd; melhor = p; } }
            return melhor;
        }

        // ───────── Linha do tempo: mouse ─────────
        zona(y) { return y < R_H ? "regua" : y >= V_Y && y < V_Y + V_H ? "video" : y >= A_Y && y < A_Y + A_H ? "audio" : "nada"; }
        // Borda de clipe sob o mouse (entre dois clipes vale o fim do da esquerda)
        bordaEm(x) {
            const X = t => t * this.zoom - this.el.scroll.scrollLeft;
            for (let i = 0; i < this.seq.length; i++) if (Math.abs(x - X(this.seq[i].s1)) <= 6) return { i, lado: "fim" };
            for (let i = 0; i < this.seq.length; i++) if (Math.abs(x - X(this.seq[i].s0)) <= 6) return { i, lado: "ini" };
            return null;
        }
        cvDown(e) {
            if (!this.seq.length) return;
            const r = this.el.cv.getBoundingClientRect(), x = e.clientX - r.left, y = e.clientY - r.top;
            const t = this.tempoX(e.clientX), z = this.zona(y);
            this.el.cv.setPointerCapture(e.pointerId);
            this.pausar();
            if (z === "regua") { this.arr = { modo: "regua", t0: t, x0: e.clientX, movido: false }; this.buscar(t); return; }
            if (z === "video" || z === "audio") {
                const b = this.bordaEm(x);
                if (b) {
                    const g = this.seq[b.i];
                    this.arr = { modo: "aparar", i: b.i, lado: b.lado, x0: e.clientX, orig: { ...g.c }, s0: g.s0, s1: g.s1, antes: this.snapshot() };
                    return;
                }
                this.arr = { modo: "trilha", t0: t, x0: e.clientX, movido: false, shift: e.shiftKey || e.ctrlKey };
                return;
            }
            this.arr = { modo: "trilha", t0: t, x0: e.clientX, movido: false };
        }
        cvMove(e) {
            const r = this.el.cv.getBoundingClientRect();
            const a = this.arr;
            if (!a) {
                const z = this.zona(e.clientY - r.top);
                this.el.cv.style.cursor = (z === "video" || z === "audio") && this.bordaEm(e.clientX - r.left) ? "ew-resize" : z === "regua" ? "pointer" : "default";
                return;
            }
            if (Math.abs(e.clientX - a.x0) > 3) a.movido = true;
            if (a.modo === "regua" || a.modo === "trilha") {
                if (!a.movido) return;
                const t = this.imantar(this.tempoX(e.clientX));
                const t0 = this.imantar(a.t0);
                this.sel.faixa = { a: Math.min(t0, t), b: Math.max(t0, t) };
                this.sel.clipes.clear();
                this.buscar(t);
                this.autoRolar(e.clientX);
            } else if (a.modo === "aparar") {
                const o = a.orig, d = (e.clientX - a.x0) / this.zoom, c = this.s.clipes[a.i];
                if (!c) return;
                if (a.lado === "ini") c.ini = clamp(o.ini + d * o.vel, 0, o.fim - 0.05);
                else {
                    let fimSeq = this.imantar(a.s1 + d);
                    c.fim = clamp(o.ini + (fimSeq - a.s0) * o.vel, o.ini + 0.05, this.src.dur);
                }
                this.layout(); this.render();
                const g = this.seq[a.i];
                this.el.orig.textContent = `Clipe: ${fmt(c.ini, true)} – ${fmt(c.fim, true)} do original (${fmt(g.s1 - g.s0, true)})`;
            }
        }
        cvUp(e) {
            const a = this.arr; this.arr = null;
            if (!a) return;
            if (a.modo === "trilha" && !a.movido) {
                const i = this.segEm(a.t0);
                if (i >= 0) {
                    const id = this.seq[i].c.id;
                    if (a.shift) { this.sel.clipes.has(id) ? this.sel.clipes.delete(id) : this.sel.clipes.add(id); }
                    else { this.sel.clipes.clear(); this.sel.clipes.add(id); }
                    this.sel.faixa = null; this.sel.ov = null;
                    this.aba = "clipe";
                }
                this.buscar(a.t0);
                this.painel();
            } else if (a.modo === "aparar") {
                const c = this.s.clipes[a.i];
                const novoLen = (c.fim - c.ini) / c.vel, velhoLen = a.s1 - a.s0;
                if (Math.abs(novoLen - velhoLen) > 1e-4) {
                    // efeitos depois do clipe acompanham a mudança
                    this.deslocarTempo(a.s1, novoLen - velhoLen);
                    this.hist.push(a.antes); this.fut = []; this.alterado = true;
                }
                this.el.orig.textContent = "";
                this.layout(); this.buscar(this.t); this.painel();
            } else if (a.modo === "regua" || a.modo === "trilha") {
                this.painel();
            }
            this.render();
        }
        autoRolar(clientX) {
            const sc = this.el.scroll, r = sc.getBoundingClientRect();
            if (clientX > r.right - 30) sc.scrollLeft += 18; else if (clientX < r.left + 30) sc.scrollLeft -= 18;
        }

        // Barras de efeitos (mover / esticar no tempo)
        barraDown(e) {
            const b = e.target.closest(".ved-bar");
            if (!b) { this.sel.ov = null; this.render(); this.painel(); return; }
            e.preventDefault(); this.pausar();
            const id = +b.dataset.id, o = this.s.ov.find(x => x.id === id); if (!o) return;
            this.sel.ov = id; this.sel.clipes.clear();
            this.aba = o.tipo === "texto" ? "texto" : "efeitos";
            const lado = e.target.classList.contains("i") ? "ini" : e.target.classList.contains("f") ? "fim" : "mover";
            const x0 = e.clientX, ini = o.ini, fim = o.fim, antes = this.snapshot();
            let movido = false;
            const mover = ev => {
                const d = (ev.clientX - x0) / this.zoom; if (Math.abs(ev.clientX - x0) > 2) movido = true;
                if (lado === "mover") {
                    let ni = clamp(ini + d, 0, this.total - (fim - ini));
                    const si = this.imantar(ni, id), sf = this.imantar(ni + (fim - ini), id);
                    if (si !== ni) ni = si; else if (sf !== ni + (fim - ini)) ni = sf - (fim - ini);
                    o.ini = clamp(ni, 0, this.total); o.fim = clamp(ni + (fim - ini), 0, this.total);
                } else if (lado === "ini") o.ini = clamp(this.imantar(ini + d, id), 0, o.fim - 0.1);
                else o.fim = clamp(this.imantar(fim + d, id), o.ini + 0.1, this.total);
                this.render();
            };
            const soltar = () => {
                window.removeEventListener("pointermove", mover); window.removeEventListener("pointerup", soltar);
                if (movido) { this.hist.push(antes); this.fut = []; this.alterado = true; }
                else if (o.ini > this.t || o.fim < this.t) this.buscar(o.ini + 0.01);
                this.painel(); this.render();
            };
            window.addEventListener("pointermove", mover); window.addEventListener("pointerup", soltar);
            this.painel(); this.render();
        }

        // Efeitos sobre o vídeo (mover / redimensionar)
        ovDown(e) {
            const d = e.target.closest(".ved-ov"); if (!d) return;
            e.preventDefault(); e.stopPropagation(); this.pausar();
            const id = +d.dataset.id, o = this.s.ov.find(x => x.id === id); if (!o) return;
            if (this.sel.ov !== id) { this.sel.ov = id; this.sel.clipes.clear(); this.aba = o.tipo === "texto" ? "texto" : "efeitos"; this.painel(); }
            const pr = this.el.palco.getBoundingClientRect();
            const redim = e.target.classList.contains("alca");
            const x0 = e.clientX, y0 = e.clientY, base = { ...o }, antes = this.snapshot();
            const larg = d.offsetWidth / pr.width, alt = d.offsetHeight / pr.height;
            let movido = false;
            const mover = ev => {
                const dx = (ev.clientX - x0) / pr.width, dy = (ev.clientY - y0) / pr.height;
                if (Math.abs(ev.clientX - x0) + Math.abs(ev.clientY - y0) > 2) movido = true;
                if (redim) {
                    if (o.tipo === "texto") o.tam = clamp(base.tam * (1 + (dy * pr.height) / Math.max(20, d.offsetHeight)), 0.02, 0.2);
                    else { o.w = clamp(base.w + dx, 0.03, 1 - o.x); o.h = clamp(base.h + dy, 0.03, 1 - o.y); }
                } else {
                    const w = o.tipo === "texto" ? larg : o.w, h = o.tipo === "texto" ? alt : o.h;
                    o.x = clamp(base.x + dx, 0, Math.max(0, 1 - w)); o.y = clamp(base.y + dy, 0, Math.max(0, 1 - h));
                }
                this.renderOvs();
            };
            const soltar = () => {
                window.removeEventListener("pointermove", mover); window.removeEventListener("pointerup", soltar);
                if (movido) { this.hist.push(antes); this.fut = []; this.alterado = true; }
                this.painel(); this.render();
            };
            window.addEventListener("pointermove", mover); window.addEventListener("pointerup", soltar);
            this.render();
        }

        novoEfeito(tipo) {
            if (!this.total) return;
            const ini = this.t >= this.total - 0.5 ? 0 : this.t, fim = Math.min(this.total, ini + 5);
            const o = { id: uid++, tipo, ini, fim, x: 0.35, y: 0.38, w: 0.3, h: 0.22 };
            if (tipo === "texto") Object.assign(o, { texto: "Seu texto aqui", tam: 0.065, cor: "#ffffff", fundo: FUNDOS[2][0], x: 0.06, y: 0.8 });
            if (tipo === "destaque") Object.assign(o, { cor: "#ffd43b", esp: 0.008 });
            this.commit(() => { this.s.ov.push(o); this.sel.ov = o.id; this.sel.clipes.clear(); });
            this.aba = tipo === "texto" ? "texto" : "efeitos";
            this.painel();
            if (tipo === "texto") setTimeout(() => { const ta = this.el.pc.querySelector("textarea"); if (ta) { ta.focus(); ta.select(); } }, 30);
        }

        // ───────── Teclado ─────────
        tecla(e) {
            if (!this.f.isConnected) return;
            const alvo = e.target, campo = alvo && (alvo.tagName === "INPUT" && alvo.type !== "range" || alvo.tagName === "TEXTAREA" || alvo.tagName === "SELECT" || alvo.isContentEditable);
            if (campo && e.key !== "Escape") return;
            const k = e.key, ctrl = e.ctrlKey || e.metaKey;
            let feito = true;
            if (ctrl && (k === "z" || k === "Z") && !e.shiftKey) this.desfazer();
            else if (ctrl && (k === "y" || k === "Y" || ((k === "z" || k === "Z") && e.shiftKey))) this.refazer();
            else if (ctrl && k === "0") this.definirZoom(0, 0);
            else if (ctrl) feito = false;
            else if (k === " " || e.code === "Space") this.tocando ? this.pausar() : this.tocar();
            else if (k === "Delete" || k === "Backspace") this.excluir();
            else if (k === "s" || k === "S") this.dividir();
            else if (k === "i" || k === "I") this.marcar("a");
            else if (k === "o" || k === "O") this.marcar("b");
            else if (k === "Escape") { if (this.ajudaAberta) this.fecharAjuda(); else { this.sel.faixa = null; this.sel.clipes.clear(); this.sel.ov = null; this.render(); this.painel(); } }
            else if (k === "ArrowLeft") { this.pausar(); this.buscar(this.t - (e.shiftKey ? 1 : 1 / 30)); this.seguirCursor(); }
            else if (k === "ArrowRight") { this.pausar(); this.buscar(this.t + (e.shiftKey ? 1 : 1 / 30)); this.seguirCursor(); }
            else if (k === "Home") { this.pausar(); this.buscar(0); this.seguirCursor(); }
            else if (k === "End") { this.pausar(); this.buscar(this.total); this.seguirCursor(); }
            else if (k === "+" || k === "=") this.definirZoom(this.zoom * 1.5, this.t * this.zoom - this.el.scroll.scrollLeft);
            else if (k === "-" || k === "_") this.definirZoom(this.zoom / 1.5, this.t * this.zoom - this.el.scroll.scrollLeft);
            else feito = false;
            if (feito) { e.preventDefault(); e.stopPropagation(); }
        }
        marcar(lado) {
            const f = this.sel.faixa || { a: this.t, b: this.t };
            if (lado === "a") f.a = this.t; else f.b = this.t;
            if (f.a > f.b) [f.a, f.b] = [f.b, f.a];
            this.sel.faixa = f; this.sel.clipes.clear(); this.render(); this.painel();
        }

        // ───────── Cliques ─────────
        clique(e) {
            const b = e.target.closest("[data-a]"); if (!b) return;
            const a = b.dataset.a, o = this.ovSel(), c = this.clipeSel();
            switch (a) {
                case "play": this.tocando ? this.pausar() : this.tocar(); break;
                case "ir-inicio": this.pausar(); this.buscar(0); this.seguirCursor(); break;
                case "ir-fim": this.pausar(); this.buscar(this.total); this.seguirCursor(); break;
                case "quadro-ant": this.pausar(); this.buscar(this.t - 1 / 30); break;
                case "quadro-prox": this.pausar(); this.buscar(this.t + 1 / 30); break;
                case "desfazer": this.desfazer(); break;
                case "refazer": this.refazer(); break;
                case "dividir": this.dividir(); break;
                case "excluir": this.excluir(); break;
                case "marca-i": this.marcar("a"); break;
                case "marca-o": this.marcar("b"); break;
                case "limpar-sel": this.sel.faixa = null; this.sel.clipes.clear(); this.render(); this.painel(); break;
                case "ima": this.ima = !this.ima; this.el.ima.classList.toggle("on", this.ima); break;
                case "zoom-mais": this.definirZoom(this.zoom * 1.5, this.t * this.zoom - this.el.scroll.scrollLeft); break;
                case "zoom-menos": this.definirZoom(this.zoom / 1.5, this.t * this.zoom - this.el.scroll.scrollLeft); break;
                case "ajustar": this.definirZoom(0, 0); break;
                case "ajuda": this.ajuda(); break;
                case "fechar-ajuda": this.fecharAjuda(); break;
                case "fechar": this.fechar(); break;
                case "exportar": this.exportar(); break;
                case "add-texto": this.novoEfeito("texto"); break;
                case "add-borrar": this.novoEfeito("borrar"); break;
                case "add-destaque": this.novoEfeito("destaque"); break;
                case "vel": if (c) this.commit(() => this.mudarVel(c, +b.dataset.v)); break;
                case "mudo": if (c) { this.commit(() => { c.mudo = !c.mudo; }); this.somClipe(c); } break;
                case "excluir-clipe": this.excluir(); break;
                case "cor": if (o) this.commit(() => { o.cor = b.dataset.v; }); break;
                case "fundo": if (o) this.commit(() => { o.fundo = b.dataset.v; }); break;
                case "pos": if (o) this.commit(() => this.posicionar(o, b.dataset.v)); break;
                case "ov-ini": if (o) this.commit(() => { o.ini = Math.min(this.t, o.fim - 0.1); }); break;
                case "ov-fim": if (o) this.commit(() => { o.fim = Math.max(this.t, o.ini + 0.1); }); break;
                case "ov-tudo": if (o) this.commit(() => { o.ini = 0; o.fim = this.total; }); break;
                case "ov-sel": if (o && this.sel.faixa) this.commit(() => { o.ini = this.sel.faixa.a; o.fim = this.sel.faixa.b; }); break;
                case "ov-excluir": if (o) this.commit(() => { this.s.ov = this.s.ov.filter(x => x !== o); this.sel.ov = null; }); break;
                case "ov-ir": { const x = this.s.ov.find(z => z.id === +b.dataset.id); if (x) { this.sel.ov = x.id; this.buscar(x.ini + 0.01); this.seguirCursor(); this.painel(); } break; }
                case "qual": this.s.qualidade = b.dataset.v; this.painel(); break;
                case "copia": this.s.copia = !this.s.copia; this.painel(); break;
                case "aba": this.aba = b.dataset.v; this.painel(); break;
            }
        }
        mudarVel(c, nova) {
            const g = this.seq.find(x => x.c === c); if (!g) return;
            const velho = g.s1 - g.s0, novo = (c.fim - c.ini) / nova;
            c.vel = nova;
            this.deslocarTempo(g.s1, novo - velho);
        }
        posicionar(o, p) {
            const pr = this.el.palco.getBoundingClientRect();
            const d = this.el.ovs.querySelector(`[data-id="${o.id}"]`);
            const w = d ? d.offsetWidth / pr.width : 0.4, h = d ? d.offsetHeight / pr.height : 0.1, m = 0.04;
            const pos = { "topo-esq": [m, m], "topo": [(1 - w) / 2, m], "centro": [(1 - w) / 2, (1 - h) / 2], "rodape": [(1 - w) / 2, 1 - h - m], "rodape-esq": [m, 1 - h - m], "topo-dir": [1 - w - m, m], "rodape-dir": [1 - w - m, 1 - h - m] }[p];
            if (pos) { o.x = clamp(pos[0], 0, 1); o.y = clamp(pos[1], 0, 1); }
        }
        ovSel() { return this.s.ov.find(o => o.id === this.sel.ov) || null; }
        clipeSel() { if (this.sel.clipes.size !== 1) return null; const id = [...this.sel.clipes][0]; return this.s.clipes.find(c => c.id === id) || null; }

        entradaPainel(e, fim) {
            const el = e.target, k = el.dataset.k; if (!k) return;
            const o = this.ovSel();
            if (k === "texto" && o) { if (!this._txtAntes) this._txtAntes = this.snapshot(); o.texto = el.value; this.renderOvs(); if (fim) this.fecharEdicaoTexto(); return; }
            if (k === "tam" && o) { if (!this._txtAntes) this._txtAntes = this.snapshot(); o.tam = +el.value / 1000; this.renderOvs(); if (fim) this.fecharEdicaoTexto(); return; }
            if (k === "esp" && o) { if (!this._txtAntes) this._txtAntes = this.snapshot(); o.esp = +el.value / 1000; this.renderOvs(); if (fim) this.fecharEdicaoTexto(); return; }
            if (k === "volume" || k === "fadeIn" || k === "fadeOut") {
                if (!this._txtAntes) this._txtAntes = this.snapshot();
                this.s[k] = k === "volume" ? +el.value / 100 : +el.value / 10;
                const lbl = this.el.pc.querySelector(`[data-l="${k}"]`);
                if (lbl) lbl.textContent = k === "volume" ? Math.round(this.s.volume * 100) + "%" : this.s[k].toFixed(1) + " s";
                if (k === "volume") this.somClipe(this.seq[this.ci]?.c || { mudo: false });
                this.render();
                if (fim) this.fecharEdicaoTexto();
            }
        }
        fecharEdicaoTexto() {
            if (this._txtAntes && this._txtAntes !== this.snapshot()) { this.hist.push(this._txtAntes); this.fut = []; this.alterado = true; }
            this._txtAntes = null; this.render();
        }

        // ───────── Desenho ─────────
        render() {
            if (this._raf) return;
            this._raf = requestAnimationFrame(() => { this._raf = 0; this.desenharAgora(); });
        }
        desenhar() { this.render(); }
        desenharAgora() {
            const el = this.el;
            el.tempo.innerHTML = `<b>${fmt(this.t, true)}</b> / ${fmt(this.total, true)}`;
            el.desfazer.disabled = !this.hist.length; el.refazer.disabled = !this.fut.length;
            const fx = this.sel.faixa;
            if (fx && fx.b - fx.a >= 0.02) el.info.innerHTML = `Seleção <b>${fmt(fx.a, true)} – ${fmt(fx.b, true)}</b> (${(fx.b - fx.a).toFixed(1).replace(".", ",")} s) · <b>Delete</b> remove e junta`;
            else if (this.sel.clipes.size) el.info.innerHTML = `<b>${this.sel.clipes.size}</b> clipe(s) selecionado(s) · <b>Delete</b> remove`;
            else if (this.sel.ov) el.info.innerHTML = `Efeito selecionado · <b>Delete</b> remove`;
            else el.info.textContent = "Arraste na linha do tempo para selecionar um trecho";
            this.canvas();
            this.lanes();
            el.cab.style.left = this.t * this.zoom + "px";
            if (fx && fx.b - fx.a >= 0.005) { el.faixa.hidden = false; el.faixa.style.left = fx.a * this.zoom + "px"; el.faixa.style.width = Math.max(2, (fx.b - fx.a) * this.zoom) + "px"; }
            else el.faixa.hidden = true;
            this.renderOvs();
            // transições na prévia
            let op = 0;
            if (this.s.fadeIn > 0 && this.t < this.s.fadeIn) op = 1 - this.t / this.s.fadeIn;
            if (this.s.fadeOut > 0 && this.t > this.total - this.s.fadeOut) op = Math.max(op, 1 - (this.total - this.t) / this.s.fadeOut);
            el.fade.style.opacity = clamp(op, 0, 1);
        }

        canvas() {
            const cv = this.el.cv, sc = this.el.scroll, dpr = window.devicePixelRatio || 1;
            const W = sc.clientWidth;
            if (cv.width !== Math.round(W * dpr) || cv.height !== Math.round(C_H * dpr)) {
                cv.width = Math.round(W * dpr); cv.height = Math.round(C_H * dpr);
                cv.style.width = W + "px"; cv.style.height = C_H + "px";
            }
            const g = cv.getContext("2d");
            g.setTransform(dpr, 0, 0, dpr, 0, 0);
            g.clearRect(0, 0, W, C_H);
            const z = this.zoom, sl = sc.scrollLeft, X = t => t * z - sl;
            // régua
            g.fillStyle = "#0a2433"; g.fillRect(0, 0, W, R_H);
            const passos = [1 / 30, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600];
            const passo = passos.find(p => p * z >= 85) || 3600, menor = passo / 5;
            const k0 = Math.floor(sl / z / menor), k1 = Math.ceil((sl + W) / z / menor);
            g.strokeStyle = "#3a6477"; g.fillStyle = "#9fc4d4"; g.font = "600 10.5px 'Segoe UI',sans-serif"; g.textBaseline = "top";
            for (let k = k0; k <= k1; k++) {
                const t = k * menor, x = Math.round(X(t)) + 0.5, maior = k % 5 === 0;
                g.beginPath(); g.moveTo(x, maior ? 12 : 20); g.lineTo(x, R_H); g.stroke();
                if (maior && t <= this.total + 1e-6) g.fillText(fmt(t, passo < 1), x + 3, 3);
            }
            g.fillStyle = "#081c28"; g.fillRect(0, R_H, W, C_H - R_H);
            if (!this.seq.length) return;
            // fim da sequência
            const xf = X(this.total);
            if (xf < W) { g.fillStyle = "rgba(0,0,0,.25)"; g.fillRect(Math.max(0, xf), R_H, W, C_H - R_H); }

            const q = this.quadros, spr = this.sprite;
            for (const s of this.seq) {
                const x0 = X(s.s0), x1 = X(s.s1); if (x1 < 0 || x0 > W) continue;
                const c = s.c, sel = this.sel.clipes.has(c.id), larg = Math.max(1, x1 - x0);
                // vídeo
                g.save(); g.beginPath(); g.roundRect(x0 + 1, V_Y, Math.max(0.5, larg - 2), V_H, 6); g.clip();
                g.fillStyle = "#14445f"; g.fillRect(x0, V_Y, larg, V_H);
                if (spr && q) {
                    const th = V_H, tw = th * q.l / q.a;
                    const ini = Math.max(x0, -tw), fimx = Math.min(x1, W + tw);
                    for (let px = ini - ((ini - x0) % tw); px < fimx; px += tw) {
                        const tm = clamp((px + tw / 2 + sl) / z, s.s0, s.s1), src = c.ini + (tm - s.s0) * c.vel;
                        const idx = clamp(Math.floor(src / q.intervalo), 0, q.qtd - 1);
                        g.drawImage(spr, (idx % q.colunas) * q.l, Math.floor(idx / q.colunas) * q.a, q.l, q.a, px, V_Y, tw, th);
                    }
                    g.fillStyle = "rgba(8,28,40,.18)"; g.fillRect(x0, V_Y, larg, V_H);
                }
                if (sel) { g.fillStyle = "rgba(1,150,170,.28)"; g.fillRect(x0, V_Y, larg, V_H); }
                // rótulos
                if (larg > 34) {
                    const et = [];
                    if (c.vel !== 1) et.push(String(c.vel).replace(".", ",") + "×");
                    if (c.mudo) et.push("🔇");
                    if (et.length) { g.font = "700 11px 'Segoe UI',sans-serif"; const tx = et.join(" "), tw2 = g.measureText(tx).width + 10; g.fillStyle = "rgba(10,36,51,.85)"; g.fillRect(x0 + 5, V_Y + 5, tw2, 17); g.fillStyle = "#fff"; g.fillText(tx, x0 + 10, V_Y + 8); }
                }
                g.restore();
                g.strokeStyle = sel ? "#3fe0f0" : "rgba(255,255,255,.55)"; g.lineWidth = sel ? 2.5 : 1;
                g.beginPath(); g.roundRect(x0 + 1, V_Y + 0.5, Math.max(0.5, larg - 2), V_H - 1, 6); g.stroke();
                // áudio
                g.save(); g.beginPath(); g.roundRect(x0 + 1, A_Y, Math.max(0.5, larg - 2), A_H, 6); g.clip();
                g.fillStyle = c.mudo ? "#1b3644" : "#0f4a55"; g.fillRect(x0, A_Y, larg, A_H);
                if (sel) { g.fillStyle = "rgba(1,150,170,.22)"; g.fillRect(x0, A_Y, larg, A_H); }
                const meio = A_Y + A_H / 2, amp = A_H / 2 - 4;
                g.fillStyle = c.mudo ? "#4d6875" : "#2fd0e0";
                if (this.onda) {
                    const on = this.onda, pps = this.pps;
                    for (let px = Math.max(0, Math.floor(x0)); px < Math.min(W, x1); px++) {
                        const ta = (px + sl) / z, tb = (px + 1 + sl) / z;
                        const sa = c.ini + (clamp(ta, s.s0, s.s1) - s.s0) * c.vel, sb = c.ini + (clamp(tb, s.s0, s.s1) - s.s0) * c.vel;
                        let ia = Math.floor(sa * pps), ib = Math.max(ia + 1, Math.ceil(sb * pps)), m = 0;
                        for (let k = ia; k < ib && k < on.length; k++) if (on[k] > m) m = on[k];
                        const h = Math.max(1, m / 255 * amp);
                        g.fillRect(px, meio - h, 1, h * 2);
                    }
                } else { g.fillRect(x0, meio, larg, 1); }
                g.restore();
                g.strokeStyle = sel ? "#3fe0f0" : "rgba(255,255,255,.35)"; g.lineWidth = sel ? 2.5 : 1;
                g.beginPath(); g.roundRect(x0 + 1, A_Y + 0.5, Math.max(0.5, larg - 2), A_H - 1, 6); g.stroke();
            }
        }

        lanes() {
            const el = this.el, z = this.zoom, ovs = this.s.ov;
            const n = Math.max(1, ovs.length);
            el.lanes.style.height = n * LANE_H + "px";
            el.rotEf.style.height = n * LANE_H + "px";
            const nome = o => o.tipo === "texto" ? "T  " + (o.texto || "").split("\n")[0] : o.tipo === "borrar" ? "▦  Área borrada" : "▢  Destaque";
            let h = ovs.length ? "" : `<div class="ved-lane"><span class="ved-vazio">Textos, destaques e áreas borradas aparecem aqui (aba Texto / Efeitos)</span></div>`;
            ovs.forEach(o => {
                h += `<div class="ved-lane"><div class="ved-bar ${o.tipo} ${o.id === this.sel.ov ? "sel" : ""}" data-id="${o.id}" style="left:${o.ini * z}px;width:${Math.max(6, (o.fim - o.ini) * z)}px" title="${esc(nome(o))} (${fmt(o.ini, true)} – ${fmt(o.fim, true)})">
                    <span class="h i"></span>${esc(nome(o))}<span class="h f"></span></div></div>`;
            });
            if (el.lanes._h !== h) { el.lanes.innerHTML = h; el.lanes._h = h; }
        }

        renderOvs() {
            const el = this.el, H = el.palco.clientHeight, t = this.t;
            let h = "";
            for (const o of this.s.ov) {
                const ativo = t >= o.ini - 1e-3 && t <= o.fim + 1e-3, sel = o.id === this.sel.ov;
                if (!ativo && !sel) continue;
                const cls = `ved-ov ${o.tipo} ${sel ? "sel" : ""} ${ativo ? "" : "inativo"}`;
                const alca = sel ? `<span class="alca"></span>` : "";
                const rot = sel ? `<span class="rot">${o.tipo === "texto" ? "Texto" : o.tipo === "borrar" ? "Borrão" : "Destaque"} · ${fmt(o.ini, true)}–${fmt(o.fim, true)}</span>` : "";
                if (o.tipo === "texto") {
                    const fs = o.tam * H;
                    const sombra = o.fundo ? "none" : "0 2px 6px rgba(0,0,0,.65)";
                    h += `<div class="${cls}" data-id="${o.id}" style="left:${o.x * 100}%;top:${o.y * 100}%;font-size:${fs}px;color:${o.cor};background:${o.fundo || "transparent"};text-shadow:${sombra}">${esc(o.texto || " ")}${alca}${rot}</div>`;
                } else if (o.tipo === "borrar") {
                    h += `<div class="${cls}" data-id="${o.id}" style="left:${o.x * 100}%;top:${o.y * 100}%;width:${o.w * 100}%;height:${o.h * 100}%">${alca}${rot}</div>`;
                } else {
                    const lw = Math.max(1, o.esp * H);
                    h += `<div class="${cls}" data-id="${o.id}" style="left:${o.x * 100}%;top:${o.y * 100}%;width:${o.w * 100}%;height:${o.h * 100}%;border:${lw}px solid ${o.cor};border-radius:${0.012 * H}px;box-sizing:border-box">${alca}${rot}</div>`;
                }
            }
            if (el.ovs._h !== h) { el.ovs.innerHTML = h; el.ovs._h = h; }
        }

        // ───────── Painel lateral ─────────
        painel() {
            const el = this.el, c = this.clipeSel(), o = this.ovSel(), A = this.aba;
            el.abas.querySelectorAll("[data-aba]").forEach(b => b.classList.toggle("on", b.dataset.aba === A));
            let h = "";
            const tempoOv = x => `<div class="ved-grupo"><h4>Quando aparece</h4>
                <div class="ved-kv"><span>Início</span><b>${fmt(x.ini, true)}</b><span>Fim</span><b>${fmt(x.fim, true)}</b><span>Duração</span><b>${(x.fim - x.ini).toFixed(1).replace(".", ",")} s</b></div>
                <div class="ved-lin"><button class="ved-chip" data-a="ov-ini">Início no cursor</button><button class="ved-chip" data-a="ov-fim">Fim no cursor</button>
                <button class="ved-chip" data-a="ov-tudo">Vídeo todo</button>${this.sel.faixa ? `<button class="ved-chip" data-a="ov-sel">Igual à seleção</button>` : ""}</div>
                <p class="muted">Também dá para arrastar a barra na faixa “Efeitos” e esticar pelas pontas.</p></div>`;
            const lista = tipos => {
                const itens = this.s.ov.filter(x => tipos.includes(x.tipo));
                if (!itens.length) return "";
                return `<div class="ved-grupo"><h4>Neste vídeo</h4>${itens.map(x => `<div class="ved-item ${x.id === this.sel.ov ? "on" : ""}" data-a="ov-ir" data-id="${x.id}">${x.tipo === "texto" ? "T" : x.tipo === "borrar" ? "▦" : "▢"} ${esc(x.tipo === "texto" ? (x.texto || "").split("\n")[0].slice(0, 26) : x.tipo === "borrar" ? "Área borrada" : "Destaque")}<small>${fmt(x.ini)}–${fmt(x.fim)}</small></div>`).join("")}</div>`;
            };

            if (A === "clipe") {
                if (c) {
                    const g = this.seq.find(x => x.c === c), i = this.seq.indexOf(g);
                    h += `<div class="ved-grupo"><h4>Clipe ${i + 1} de ${this.seq.length}</h4>
                        <div class="ved-kv"><span>Do original</span><b>${fmt(c.ini, true)} – ${fmt(c.fim, true)}</b><span>Na edição</span><b>${fmt(g.s0, true)} – ${fmt(g.s1, true)}</b><span>Duração</span><b>${fmt(g.s1 - g.s0, true)}</b></div></div>
                        <div class="ved-grupo"><h4>Velocidade</h4><div class="ved-lin">${VELS.map(v => `<button class="ved-chip ${c.vel === v ? "on" : ""}" data-a="vel" data-v="${v}">${String(v).replace(".", ",")}×</button>`).join("")}</div>
                        <p class="muted">Use 2× ou 3× para acelerar esperas (carregamentos, telas lentas).</p></div>
                        <div class="ved-grupo"><h4>Som deste clipe</h4><button class="ved-acao leve" data-a="mudo">${c.mudo ? "🔊 Ativar o som" : "🔇 Silenciar este clipe"}</button></div>
                        <div class="ved-grupo"><button class="ved-acao leve" data-a="dividir">✂ Dividir no cursor (S)</button><button class="ved-acao perigo" data-a="excluir-clipe">🗑 Excluir clipe e juntar (Delete)</button></div>`;
                } else if (this.sel.clipes.size > 1) {
                    h += `<div class="ved-grupo"><h4>${this.sel.clipes.size} clipes selecionados</h4><button class="ved-acao perigo" data-a="excluir-clipe">🗑 Excluir os clipes e juntar (Delete)</button></div>`;
                } else {
                    const fx = this.sel.faixa;
                    if (fx && fx.b - fx.a >= 0.02) h += `<div class="ved-grupo"><h4>Trecho selecionado</h4><div class="ved-kv"><span>De</span><b>${fmt(fx.a, true)}</b><span>Até</span><b>${fmt(fx.b, true)}</b><span>Duração</span><b>${(fx.b - fx.a).toFixed(1).replace(".", ",")} s</b></div>
                        <button class="ved-acao perigo" data-a="excluir">🗑 Remover trecho e juntar (Delete)</button><p class="muted">Ajuste as pontas arrastando de novo ou com I / O no cursor. Use o zoom para precisão.</p></div>`;
                    h += `<div class="ved-grupo"><h4>Como editar</h4>
                        <p>• <b>Selecionar um trecho:</b> arraste na régua ou nas faixas. Nada é removido até você apertar <b>Delete</b>; aí o trecho sai e o espaço se fecha sozinho.</p>
                        <p>• <b>Zoom:</b> Ctrl + roda do mouse, o controle no canto ou + / −. A roda sozinha anda na linha do tempo.</p>
                        <p>• <b>Dividir:</b> posicione o cursor e aperte <b>S</b>. Clique num clipe para mudar velocidade ou silenciar.</p>
                        <p>• <b>Aparar:</b> arraste a borda de um clipe.</p>
                        <p>• <b>Desfazer:</b> Ctrl+Z (refazer: Ctrl+Y).</p></div>
                        <div class="ved-grupo"><div class="ved-kv"><span>Clipes</span><b>${this.seq.length}</b><span>Original</span><b>${fmt(this.src.dur, true)}</b><span>Resultado</span><b>${fmt(this.total, true)}</b></div></div>`;
                }
            } else if (A === "texto") {
                h += `<button class="ved-acao" data-a="add-texto">＋ Adicionar texto no cursor</button>`;
                if (o && o.tipo === "texto") {
                    h += `<div class="ved-grupo"><h4>Texto</h4><textarea data-k="texto" maxlength="300">${esc(o.texto)}</textarea>
                        <h4>Tamanho</h4><input type="range" data-k="tam" min="20" max="200" value="${Math.round(o.tam * 1000)}" />
                        <h4>Cor da letra</h4><div class="ved-lin">${CORES.map(([cor, n]) => `<button class="ved-cor ${o.cor === cor ? "on" : ""}" title="${n}" style="background:${cor}" data-a="cor" data-v="${cor}"></button>`).join("")}</div>
                        <h4>Fundo</h4><div class="ved-lin">${FUNDOS.map(([f, n]) => `<button class="ved-chip ${o.fundo === f ? "on" : ""}" data-a="fundo" data-v="${f}">${n}</button>`).join("")}</div>
                        <h4>Posição</h4><div class="ved-lin">${[["topo-esq", "↖"], ["topo", "Topo"], ["topo-dir", "↗"], ["centro", "Centro"], ["rodape-esq", "↙"], ["rodape", "Rodapé"], ["rodape-dir", "↘"]].map(([p, n]) => `<button class="ved-chip" data-a="pos" data-v="${p}">${n}</button>`).join("")}</div>
                        <p class="muted">Arraste o texto no vídeo para posicionar e pela bolinha para aumentar.</p></div>${tempoOv(o)}
                        <button class="ved-acao perigo" data-a="ov-excluir">🗑 Excluir texto</button>`;
                } else h += `<p class="muted">Títulos, legendas e avisos (“Clique aqui”, “Passo 2”…). O texto aparece a partir do cursor por 5 segundos; depois ajuste na faixa “Efeitos”.</p>`;
                h += lista(["texto"]);
            } else if (A === "efeitos") {
                h += `<div class="ved-lin"><button class="ved-acao" data-a="add-borrar">▦ Borrar área</button><button class="ved-acao" data-a="add-destaque">▢ Destaque</button></div>`;
                if (o && o.tipo === "borrar") {
                    h += `<div class="ved-grupo"><h4>Área borrada</h4><p>Esconde senhas, CPF, valores e dados de cliente. Arraste no vídeo para mover e pela bolinha para mudar o tamanho.</p></div>${tempoOv(o)}<button class="ved-acao perigo" data-a="ov-excluir">🗑 Excluir área borrada</button>`;
                } else if (o && o.tipo === "destaque") {
                    h += `<div class="ved-grupo"><h4>Destaque</h4><p>Moldura para chamar atenção para um botão ou campo.</p>
                        <h4>Cor</h4><div class="ved-lin">${CORES.map(([cor, n]) => `<button class="ved-cor ${o.cor === cor ? "on" : ""}" title="${n}" style="background:${cor}" data-a="cor" data-v="${cor}"></button>`).join("")}</div>
                        <h4>Espessura</h4><input type="range" data-k="esp" min="2" max="25" value="${Math.round(o.esp * 1000)}" /></div>${tempoOv(o)}<button class="ved-acao perigo" data-a="ov-excluir">🗑 Excluir destaque</button>`;
                } else h += `<p class="muted">Selecione um efeito no vídeo ou na faixa “Efeitos” para ajustar.</p>`;
                h += lista(["borrar", "destaque"]);
            } else if (A === "audio") {
                h += `<div class="ved-grupo"><h4>Volume geral · <span data-l="volume">${Math.round(this.s.volume * 100)}%</span></h4><input type="range" data-k="volume" min="0" max="200" step="5" value="${Math.round(this.s.volume * 100)}" />
                    <p class="muted">Acima de 100% aumenta o som no vídeo final (a prévia toca no máximo em 100%).</p></div>
                    <div class="ved-grupo"><h4>Transição de entrada · <span data-l="fadeIn">${this.s.fadeIn.toFixed(1)} s</span></h4><input type="range" data-k="fadeIn" min="0" max="30" value="${Math.round(this.s.fadeIn * 10)}" />
                    <h4>Transição de saída · <span data-l="fadeOut">${this.s.fadeOut.toFixed(1)} s</span></h4><input type="range" data-k="fadeOut" min="0" max="30" value="${Math.round(this.s.fadeOut * 10)}" />
                    <p class="muted">Escurece a imagem e abaixa o som no começo/fim do vídeo.</p></div>
                    <div class="ved-grupo"><p>Para silenciar só uma parte: divida (S) nas pontas, clique no clipe e use “Silenciar este clipe” na aba Clipe.</p></div>`;
            } else if (A === "exportar") {
                const nTxt = this.s.ov.filter(x => x.tipo === "texto").length, nBor = this.s.ov.filter(x => x.tipo === "borrar").length, nDes = this.s.ov.filter(x => x.tipo === "destaque").length;
                h += `<div class="ved-grupo"><h4>Resumo</h4><div class="ved-kv"><span>Original</span><b>${fmt(this.src.dur, true)}</b><span>Resultado</span><b>${fmt(this.total, true)}</b>
                    <span>Clipes</span><b>${this.seq.length}</b><span>Textos</span><b>${nTxt}</b><span>Áreas borradas</span><b>${nBor}</b><span>Destaques</span><b>${nDes}</b></div></div>
                    <div class="ved-grupo"><h4>Qualidade</h4><div class="ved-lin">${[["original", "Original"], ["1080", "1080p"], ["720", "720p (menor)"]].map(([v, n]) => `<button class="ved-chip ${this.s.qualidade === v ? "on" : ""}" data-a="qual" data-v="${v}">${n}</button>`).join("")}</div>
                    <p class="muted">720p deixa o arquivo menor para mandar no WhatsApp.</p></div>
                    <div class="ved-grupo"><h4>Onde salvar</h4>${this.op.podeSubstituir === false
                        ? `<p>Como o vídeo é de outra pessoa, a edição será salva como <b>novo vídeo</b> na biblioteca.</p>`
                        : `<button class="ved-chip ${this.s.copia ? "" : "on"}" data-a="copia">Substituir este vídeo</button><button class="ved-chip ${this.s.copia ? "on" : ""}" data-a="copia">Salvar como novo vídeo</button>
                           <p class="muted">${this.s.copia ? "O original continua na biblioteca." : "O original fica guardado por 30 dias no servidor."}</p>`}</div>
                    <button class="ved-acao" data-a="exportar">⬆ Exportar vídeo</button>`;
            }
            if (el.pc._h !== h || el.pc._aba !== A) {
                const foco = document.activeElement && el.pc.contains(document.activeElement) && document.activeElement.tagName === "TEXTAREA";
                if (foco) return; // não apaga o que a pessoa está digitando
                el.pc.innerHTML = h; el.pc._h = h; el.pc._aba = A;
            }
        }

        // ───────── Exportar ─────────
        pngDe(o) {
            const W = this.src.w || this.el.v.videoWidth || 1280, H = this.src.h || this.el.v.videoHeight || 720;
            const cv = document.createElement("canvas"); cv.width = W; cv.height = H;
            const g = cv.getContext("2d");
            if (o.tipo === "texto") {
                const fs = o.tam * H, lh = fs * 1.25, px = fs * 0.55, py = fs * 0.3;
                g.font = `700 ${fs}px 'Segoe UI', Arial, sans-serif`;
                const linhas = (o.texto || "").split("\n");
                const larg = Math.max(...linhas.map(l => g.measureText(l).width)) + px * 2, alt = linhas.length * lh + py * 2;
                const x = o.x * W, y = o.y * H;
                if (o.fundo) { g.fillStyle = o.fundo; g.beginPath(); g.roundRect(x, y, larg, alt, fs * 0.25); g.fill(); }
                else { g.shadowColor = "rgba(0,0,0,.65)"; g.shadowBlur = fs * 0.2; g.shadowOffsetY = fs * 0.06; }
                g.fillStyle = o.cor; g.textBaseline = "middle";
                linhas.forEach((l, i) => g.fillText(l, x + px, y + py + lh * (i + 0.5)));
            } else {
                const lw = Math.max(1, o.esp * H);
                g.strokeStyle = o.cor; g.lineWidth = lw;
                g.beginPath(); g.roundRect(o.x * W + lw / 2, o.y * H + lw / 2, o.w * W - lw, o.h * H - lw, 0.012 * H); g.stroke();
            }
            return cv.toDataURL("image/png");
        }

        async exportar() {
            if (!this.seq.length || this.total < 0.3) return;
            this.pausar();
            const corpo = {
                clipes: this.s.clipes.map(c => ({ ini: +c.ini.toFixed(3), fim: +c.fim.toFixed(3), vel: c.vel, mudo: !!c.mudo })),
                borroes: this.s.ov.filter(o => o.tipo === "borrar").map(o => ({ x: o.x, y: o.y, w: o.w, h: o.h, ini: o.ini, fim: o.fim })),
                imagens: this.s.ov.filter(o => o.tipo !== "borrar").map(o => ({ png: this.pngDe(o), ini: o.ini, fim: o.fim })),
                volume: this.s.volume, fadeIn: this.s.fadeIn, fadeOut: this.s.fadeOut,
                qualidade: this.s.qualidade, copia: !!this.s.copia || this.op.podeSubstituir === false,
                titulo: (this.op.titulo || "Vídeo") + " (editado)"
            };
            const oc = document.createElement("div");
            oc.className = "ved-ocup";
            oc.innerHTML = `<div class="cx"><b>Gerando o vídeo editado…</b><div class="ved-prog"><i></i></div><span class="muted ved-pct">Enviando a edição…</span><div class="erro" hidden></div>
                <div class="ved-lin" style="justify-content:flex-end"><button class="ved-acao leve" data-x="voltar" hidden>Voltar ao editor</button></div></div>`;
            this.el.raiz.style.position = "relative";
            this.el.raiz.appendChild(oc);
            const barra = oc.querySelector("i"), pct = oc.querySelector(".ved-pct"), erro = oc.querySelector(".erro"), voltar = oc.querySelector('[data-x="voltar"]');
            voltar.addEventListener("click", () => oc.remove());
            try {
                await this.ctx.api(`/api/videos/${this.op.codigo}/editar`, { headers: { "Content-Type": "application/json" }, body: JSON.stringify(corpo) });
                let codigo = this.op.codigo;
                for (;;) {
                    await new Promise(r => setTimeout(r, 1000));
                    const r = await fetch(`/api/videos/${this.op.codigo}/edicao`, { headers: this.ctx.headers(), cache: "no-store" });
                    if (!r.ok) throw new Error("Falha ao acompanhar a edição (" + r.status + ").");
                    const e = await r.json();
                    barra.style.width = (e.pct || 0) + "%";
                    pct.textContent = `${e.pct || 0}% · pode levar alguns minutos em vídeos longos`;
                    if (e.erro) throw new Error(e.erro);
                    if (e.concluida) { codigo = e.codigo || codigo; break; }
                }
                this.encerrar({ editado: true, codigo, copia: corpo.copia });
            } catch (e) {
                erro.textContent = e.message; erro.hidden = false; voltar.hidden = false;
                oc.querySelector("b").textContent = "Não deu certo";
                pct.textContent = "";
            }
        }

        // ───────── Ajuda / fechar ─────────
        ajuda() {
            if (this.ajudaAberta) return;
            const d = document.createElement("div");
            d.className = "ved-ocup";
            d.innerHTML = `<div class="cx" style="width:min(520px,92%)"><b>Atalhos do teclado</b><div class="ved-ajuda">
                <kbd>Espaço</kbd><span>Reproduzir / pausar</span><kbd>← →</kbd><span>Um quadro (com Shift: 1 segundo)</span>
                <kbd>Home / End</kbd><span>Início / fim</span><kbd>S</kbd><span>Dividir o clipe no cursor</span>
                <kbd>I / O</kbd><span>Início / fim da seleção no cursor</span><kbd>Delete</kbd><span>Remover seleção, clipe ou efeito (o espaço se fecha)</span>
                <kbd>Esc</kbd><span>Limpar seleção</span><kbd>Ctrl+Z / Ctrl+Y</kbd><span>Desfazer / refazer</span>
                <kbd>Ctrl + roda</kbd><span>Zoom na linha do tempo</span><kbd>+ / −</kbd><span>Zoom no cursor</span><kbd>Ctrl+0</kbd><span>Ver o vídeo inteiro</span>
                <kbd>Shift + clique</kbd><span>Selecionar vários clipes</span></div>
                <div class="ved-lin" style="justify-content:flex-end"><button class="ved-acao" data-a="fechar-ajuda">Entendi</button></div></div>`;
            this.el.raiz.style.position = "relative";
            this.el.raiz.appendChild(d);
            this.ajudaAberta = d;
        }
        fecharAjuda() { if (this.ajudaAberta) { this.ajudaAberta.remove(); this.ajudaAberta = null; } }

        aviso(msg) { if (this.ctx.toast) this.ctx.toast(msg, "warning"); }

        fechar() {
            if (this.alterado && this.hist.length) {
                const d = document.createElement("div");
                d.className = "ved-ocup";
                d.innerHTML = `<div class="cx"><b>Fechar sem salvar?</b><span>As alterações feitas no editor serão perdidas.</span>
                    <div class="ved-lin" style="justify-content:flex-end"><button class="ved-acao leve" data-x="n">Continuar editando</button><button class="ved-acao perigo" data-x="s">Fechar sem salvar</button></div></div>`;
                d.addEventListener("click", e => { const x = e.target.closest("[data-x]"); if (!x) return; d.remove(); if (x.dataset.x === "s") this.encerrar({ editado: false }); });
                this.el.raiz.style.position = "relative";
                this.el.raiz.appendChild(d);
                return;
            }
            this.encerrar({ editado: false });
        }
        encerrar(res) {
            this.pausar();
            try { const v = this.el.v; v.removeAttribute("src"); v.load(); } catch { }
            document.removeEventListener("keydown", this.teclas, true);
            window.removeEventListener("resize", this.redim);
            try { this.ro.disconnect(); } catch { }
            this.f.remove();
            this.resolve(res);
        }
    }

    return {
        abrir: (op, ctx) => new Promise(resolve => new Editor(op, ctx, resolve))
    };
})();
