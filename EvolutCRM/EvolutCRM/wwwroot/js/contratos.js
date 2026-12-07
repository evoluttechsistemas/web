// =====================================================================
// Contratos do HELP — editor do modelo (administração) e ações da página pública
// =====================================================================

// ---------- Editor (contenteditable) ----------
export function editorDefinir(id, html) {
    const el = document.getElementById(id);
    if (el) el.innerHTML = html || "<p><br></p>";
}

export function editorObter(id) {
    return document.getElementById(id)?.innerHTML ?? "";
}

export function comando(id, cmd, valor) {
    const el = document.getElementById(id);
    if (!el) return;
    el.focus();
    try { document.execCommand(cmd, false, valor ?? null); } catch { }
}

// Insere {{variavel}} onde está o cursor (ou no fim, se o cursor não estiver no editor)
export function inserirVariavel(id, chave) {
    const el = document.getElementById(id);
    if (!el) return;
    const texto = "{{" + chave + "}}";
    const sel = window.getSelection();
    const dentro = sel && sel.rangeCount && el.contains(sel.getRangeAt(0).commonAncestorContainer);
    if (!dentro) {
        el.focus();
        const r = document.createRange();
        r.selectNodeContents(el);
        r.collapse(false);
        sel.removeAllRanges();
        sel.addRange(r);
    }
    document.execCommand("insertText", false, texto);
}

// Colar sem formatação estranha do Word/PDF: mantém só o texto e as quebras
export function ligarColagemLimpa(id) {
    const el = document.getElementById(id);
    if (!el || el.dataset.colagem) return;
    el.dataset.colagem = "1";
    el.addEventListener("paste", ev => {
        const html = ev.clipboardData?.getData("text/html");
        const texto = ev.clipboardData?.getData("text/plain");
        if (html) return;            // HTML de outra página: o servidor limpa ao salvar
        if (!texto) return;
        ev.preventDefault();
        const partes = texto.replace(/\r/g, "").split(/\n{2,}/).map(p =>
            "<p>" + p.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/\n/g, "<br>") + "</p>");
        document.execCommand("insertHTML", false, partes.join(""));
    });
}

export async function copiar(texto) {
    try { await navigator.clipboard.writeText(texto); return true; }
    catch {
        const t = document.createElement("textarea");
        t.value = texto; document.body.appendChild(t); t.select();
        let ok = false; try { ok = document.execCommand("copy"); } catch { }
        t.remove(); return ok;
    }
}

export function abrir(url) { window.open(url, "_blank", "noopener"); }
export function imprimir() { window.print(); }

// ---------- Página pública ----------
async function post(token, acao, corpo) {
    const resp = await fetch(`/api/contratos/publico/${encodeURIComponent(token)}/${acao}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: corpo ? JSON.stringify(corpo) : "{}"
    });
    if (!resp.ok) return { ok: false, mensagem: "Não foi possível falar com o servidor. Tente de novo." };
    try { return await resp.json(); } catch { return { ok: true, mensagem: "" }; }
}

export async function publicoVisualizado(token) {
    try { await post(token, "visualizado"); } catch { }
}

export async function publicoCodigo(token) {
    try { return await post(token, "codigo"); }
    catch { return { ok: false, mensagem: "Sem conexão. Confira a internet e tente de novo." }; }
}

export async function publicoAssinar(token, nome, documento, codigo, aceite) {
    try { return await post(token, "assinar", { nome, documento, codigo, aceite }); }
    catch { return { ok: false, mensagem: "Sem conexão. Confira a internet e tente de novo." }; }
}
