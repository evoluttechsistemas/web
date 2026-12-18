export async function baixar(stream, nome) {
    const blob = new Blob([await stream.arrayBuffer()], {
        type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'
    });
    const link = document.createElement('a');
    link.href = URL.createObjectURL(blob);
    link.download = nome;
    document.body.appendChild(link);
    try { link.click(); }
    finally {
        link.remove();
        setTimeout(() => URL.revokeObjectURL(link.href), 60000);
    }
}

// ── Sugestões no editor (autocompletar como no Management Studio) ──────────────────────────────
// Tudo acontece aqui no navegador: nenhuma letra vai ao servidor para sugerir (não volta o problema de apagar).
// Tab ou Enter aceita · ↑ ↓ escolhem · Esc fecha · Ctrl+Espaço abre a lista.
// Ao aceitar, dispara "input" para o Blazor (@bind) receber o texto novo.
const PALAVRAS_BASE = ['SELECT', 'TOP', 'FROM', 'WHERE', 'AND', 'LIKE', 'IS NULL', 'IS NOT NULL', 'NULL', 'ORDER BY', 'ASC', 'DESC'];
const ANTES_DE_TABELA = /^(FROM|UPDATE)$/i;

function estilo() {
    if (document.getElementById('qvpn-sug-css')) return;
    const s = document.createElement('style');
    s.id = 'qvpn-sug-css';
    s.textContent = `
.qvpn-sug{position:fixed;z-index:9999;min-width:220px;max-width:360px;max-height:240px;overflow-y:auto;background:#fff;
  border:1px solid #0196AA;border-radius:10px;box-shadow:0 10px 28px rgba(21,100,148,.22);padding:4px;font:13px Consolas,'Cascadia Mono',monospace}
.qvpn-sug[hidden]{display:none}
.qvpn-sug div{display:flex;align-items:center;gap:8px;padding:5px 8px;border-radius:6px;cursor:pointer;color:#0f172a;white-space:nowrap}
.qvpn-sug div.ativo{background:#F0FEFD;color:#156494;box-shadow:inset 3px 0 0 #0196AA}
.qvpn-sug div b{font-weight:800}
.qvpn-sug small{margin-left:auto;font:600 10px 'Segoe UI',Arial,sans-serif;letter-spacing:.04em;text-transform:uppercase;padding:1px 6px;border-radius:999px}
.qvpn-sug small.t{background:#156494;color:#F0FEFD}.qvpn-sug small.c{background:#0196AA;color:#F0FEFD}.qvpn-sug small.p{background:#e2e8f0;color:#475569}
.qvpn-sug .dica{display:block;padding:4px 8px 2px;color:#64748b;font:11px 'Segoe UI',Arial,sans-serif;cursor:default}`;
    document.head.appendChild(s);
}

// Posição do cursor dentro do textarea (cópia invisível com o mesmo estilo)
function posicaoCursor(el, indice) {
    const css = getComputedStyle(el);
    const espelho = document.createElement('div');
    for (const p of ['boxSizing', 'width', 'paddingTop', 'paddingRight', 'paddingBottom', 'paddingLeft', 'borderTopWidth',
        'borderRightWidth', 'borderBottomWidth', 'borderLeftWidth', 'fontFamily', 'fontSize', 'fontWeight', 'lineHeight',
        'letterSpacing', 'tabSize', 'textTransform', 'wordSpacing'])
        espelho.style[p] = css[p];
    Object.assign(espelho.style, { position: 'absolute', visibility: 'hidden', whiteSpace: 'pre-wrap', wordWrap: 'break-word', top: '0', left: '-9999px' });
    espelho.textContent = el.value.slice(0, indice);
    const marca = document.createElement('span');
    marca.textContent = '​';
    espelho.appendChild(marca);
    document.body.appendChild(espelho);
    const r = el.getBoundingClientRect();
    const x = r.left + marca.offsetLeft - el.scrollLeft;
    const y = r.top + marca.offsetTop - el.scrollTop + (parseFloat(css.lineHeight) || parseFloat(css.fontSize) * 1.3);
    espelho.remove();
    return { x, y };
}

function contexto(el) {
    const fim = el.selectionStart;
    const antes = el.value.slice(0, fim);
    const m = /[\p{L}\p{N}_]*$/u.exec(antes);
    const parcial = m ? m[0] : '';
    const inicio = fim - parcial.length;
    // palavra anterior (ignora "dbo." e colchetes)
    const resto = antes.slice(0, inicio).replace(/\[?dbo\]?\s*\.\s*\[?$/i, '').replace(/\[$/, '');
    const anterior = (/([\p{L}_]+)\s*$/u.exec(resto) || [])[1] || '';
    const tabela = (/\b(?:FROM|UPDATE)\s+(?:\[?dbo\]?\s*\.\s*)?\[?([\p{L}_][\p{L}\p{N}_]*)\]?/iu.exec(el.value) || [])[1] || '';
    const dentroDeTexto = ((antes.match(/'/g) || []).length % 2) === 1;
    return { parcial, inicio, fim, anterior, tabela, dentroDeTexto };
}

// pri: ordem de importância na lista (com todas as tabelas da loja liberadas, as colunas são milhares:
// sem isso os comandos e as tabelas ficavam de fora do limite da lista). 0 = comando SQL, 1 = tabela ou
// coluna da tabela do comando, 2 = colunas das outras tabelas.
function candidatos(d, ctx) {
    const lista = [];
    const tabelas = d.colunas && Object.keys(d.colunas).length ? Object.keys(d.colunas) : d.tabelas;
    if (ANTES_DE_TABELA.test(ctx.anterior)) {
        for (const t of tabelas) lista.push({ texto: t, tipo: 't', pri: 1 });
        return lista;
    }
    for (const p of d.palavras) lista.push({ texto: p, tipo: 'p', pri: 0 });
    const chaveTabela = ctx.tabela && d.colunas ? Object.keys(d.colunas).find(t => t.toLowerCase() === ctx.tabela.toLowerCase()) : null;
    if (chaveTabela) for (const c of d.colunas[chaveTabela]) lista.push({ texto: c, tipo: 'c', pri: 1 });
    else if (!ctx.tabela && d.colunas) {
        // ainda sem FROM/UPDATE (ex.: "SELECT Cod"): colunas de todas as tabelas, sem repetir
        const vistas = new Set();
        for (const cols of Object.values(d.colunas))
            for (const c of cols) if (!vistas.has(c.toLowerCase())) { vistas.add(c.toLowerCase()); lista.push({ texto: c, tipo: 'c', pri: 2 }); }
    }
    if (!ctx.tabela) for (const t of tabelas) lista.push({ texto: t, tipo: 't', pri: 1 });
    return lista;
}

function ordenar(a, b) { return a.pri - b.pri || a.texto.length - b.texto.length || a.texto.localeCompare(b.texto); }

function filtrar(lista, parcial, forcado) {
    const p = parcial.toLowerCase();
    if (!p) return forcado ? lista.slice().sort(ordenar).slice(0, 80) : [];
    const comeca = [], contem = [];
    for (const i of lista) {
        const t = i.texto.toLowerCase();
        if (t === p) continue; // já está escrito inteiro
        if (t.startsWith(p)) comeca.push(i); else if (t.includes(p)) contem.push(i);
    }
    return comeca.sort(ordenar).concat(contem.sort(ordenar)).slice(0, 80);
}

export function ativarSugestoes(el, dados) {
    if (!el) return;
    estilo();
    if (el._qvpn) { el._qvpn.dados = { ...el._qvpn.dados, ...dados }; return; }

    // lista de um editor que já foi fechado (voltou para a lista de servidores): remove
    document.querySelectorAll('.qvpn-sug').forEach(c => { if (!c._dono || !c._dono.isConnected) c.remove(); });

    const caixa = document.createElement('div');
    caixa._dono = el;
    caixa.className = 'qvpn-sug';
    caixa.hidden = true;
    caixa.setAttribute('role', 'listbox');
    // Dentro do ticket a Query abre num <dialog> modal (camada do topo): a lista precisa ficar dentro dele,
    // senão fica escondida atrás da janela e parece que nada é sugerido
    (el.closest('dialog') || document.body).appendChild(caixa);

    const st = { dados: { tabelas: [], colunas: null, palavras: PALAVRAS_BASE, ...dados }, itens: [], ativo: 0, ctx: null };
    el._qvpn = st;

    const fechar = () => { caixa.hidden = true; st.itens = []; };
    st.fechar = fechar;

    const desenhar = () => {
        caixa.innerHTML = '';
        st.itens.forEach((it, i) => {
            const linha = document.createElement('div');
            if (i === st.ativo) linha.className = 'ativo';
            const nome = document.createElement('span'); // nome inteiro num só bloco (com a parte digitada em negrito)
            const n = st.ctx.parcial.length, ini = it.texto.toLowerCase().indexOf(st.ctx.parcial.toLowerCase());
            if (n && ini >= 0) {
                nome.append(it.texto.slice(0, ini));
                const b = document.createElement('b'); b.textContent = it.texto.slice(ini, ini + n); nome.append(b);
                nome.append(it.texto.slice(ini + n));
            } else nome.append(it.texto);
            linha.append(nome);
            const tag = document.createElement('small');
            tag.className = it.tipo;
            tag.textContent = it.tipo === 't' ? 'tabela' : it.tipo === 'c' ? 'coluna' : 'sql';
            linha.append(tag);
            linha.addEventListener('mousedown', e => { e.preventDefault(); aceitar(i); });
            caixa.appendChild(linha);
        });
        const dica = document.createElement('span');
        dica.className = 'dica';
        dica.textContent = 'Tab ou Enter para completar · Esc fecha';
        caixa.appendChild(dica);
        const atual = caixa.children[st.ativo];
        if (atual) atual.scrollIntoView({ block: 'nearest' });
    };

    const abrir = (forcado) => {
        if (el.disabled) return fechar();
        const ctx = contexto(el);
        if (ctx.dentroDeTexto || (!forcado && ctx.parcial.length < 1)) return fechar();
        const itens = filtrar(candidatos(st.dados, ctx), ctx.parcial, forcado);
        if (!itens.length) return fechar();
        st.ctx = ctx; st.itens = itens; st.ativo = 0;
        const pos = posicaoCursor(el, ctx.inicio);
        caixa.style.left = Math.min(pos.x, window.innerWidth - 370) + 'px';
        caixa.style.top = Math.min(pos.y + 4, window.innerHeight - 250) + 'px';
        caixa.hidden = false;
        desenhar();
    };

    const aceitar = (i) => {
        const it = st.itens[i];
        if (!it) return;
        const { inicio, fim } = contexto(el);
        el.setRangeText(it.texto, inicio, fim, 'end');
        fechar();
        el.dispatchEvent(new Event('input', { bubbles: true })); // o Blazor (@bind) recebe o texto novo
        el.focus();
    };

    el.addEventListener('input', e => { if (e.isTrusted) abrir(false); });
    el.addEventListener('keydown', e => {
        if (e.ctrlKey && (e.key === ' ' || e.code === 'Space')) { e.preventDefault(); abrir(true); return; }
        if (caixa.hidden) return;
        if (e.key === 'ArrowDown') { e.preventDefault(); st.ativo = (st.ativo + 1) % st.itens.length; desenhar(); }
        else if (e.key === 'ArrowUp') { e.preventDefault(); st.ativo = (st.ativo - 1 + st.itens.length) % st.itens.length; desenhar(); }
        else if (e.key === 'Tab' || e.key === 'Enter') { e.preventDefault(); aceitar(st.ativo); }
        else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); fechar(); }
        else if (e.key === 'ArrowLeft' || e.key === 'ArrowRight' || e.key === 'Home' || e.key === 'End') fechar();
    });
    el.addEventListener('blur', () => setTimeout(fechar, 120));
    el.addEventListener('scroll', fechar);
    window.addEventListener('resize', () => { if (el.isConnected) fechar(); else caixa.remove(); });

}

// ── F5 executa (igual ao Management Studio); Ctrl+E também ─────────────────────────────────────
// Enquanto a tela da Query estiver aberta o F5 não recarrega a página: roda o comando do editor.
export function atalhoExecutar(el, dotnet) {
    if (!el) return;
    if (el._qvpnF5) { el._qvpnF5.dotnet = dotnet; return; }
    const st = { dotnet };
    el._qvpnF5 = st;
    const tecla = e => {
        if (!el.isConnected) { document.removeEventListener('keydown', tecla, true); return; }
        const f5 = e.key === 'F5' && !e.ctrlKey && !e.altKey && !e.shiftKey;
        const ctrlE = e.ctrlKey && !e.altKey && !e.shiftKey && (e.key === 'e' || e.key === 'E');
        if (!f5 && !ctrlE) return;
        e.preventDefault();
        e.stopPropagation();
        if (el.disabled) return;
        el._qvpn?.fechar?.();
        st.dotnet.invokeMethodAsync('ExecutarAtalho').catch(() => { });
    };
    document.addEventListener('keydown', tecla, true);
}
