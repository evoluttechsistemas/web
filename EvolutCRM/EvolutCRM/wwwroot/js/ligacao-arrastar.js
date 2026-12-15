// Cartão da ligação (LigacaoPainel): arrastar para qualquer lugar da tela, como a janelinha do WhatsApp.
// - Arrasta segurando em qualquer parte do cartão que não seja botão.
// - A posição fica guardada neste navegador (vale para as próximas ligações).
// - Duplo clique no cartão volta para o lugar padrão (canto de cima, à direita).
// A posição vai em variáveis CSS no <html> (--lg-x / --lg-y), então vale mesmo quando o cartão some e volta.
(function () {
    const CHAVE = "help.ligacao.posicao";
    const raiz = document.documentElement;

    function aplicar(x, y) {
        raiz.style.setProperty("--lg-x", Math.round(x) + "px");
        raiz.style.setProperty("--lg-y", Math.round(y) + "px");
        raiz.classList.add("lg-movida");
    }

    function voltarPadrao() {
        raiz.classList.remove("lg-movida");
        raiz.style.removeProperty("--lg-x");
        raiz.style.removeProperty("--lg-y");
        try { localStorage.removeItem(CHAVE); } catch (e) { }
    }

    try {
        const salvo = JSON.parse(localStorage.getItem(CHAVE) || "null");
        if (salvo && isFinite(salvo.x) && isFinite(salvo.y)) aplicar(salvo.x, salvo.y);
    } catch (e) { }

    const ehControle = el => !!el.closest("button, a, input, textarea, select, [contenteditable]");

    let arr = null; // { id, dx, dy, x0, y0, area, movendo }

    document.addEventListener("pointerdown", e => {
        if (e.button !== 0) return;
        const card = e.target.closest && e.target.closest(".lg-card");
        if (!card || ehControle(e.target)) return;
        const area = card.closest(".lg-area");
        if (!area) return;
        const r = area.getBoundingClientRect();
        arr = { id: e.pointerId, dx: e.clientX - r.left, dy: e.clientY - r.top, x0: e.clientX, y0: e.clientY, area, movendo: false };
    });

    document.addEventListener("pointermove", e => {
        if (!arr || e.pointerId !== arr.id) return;
        if (!arr.movendo) {
            // só começa a arrastar depois de mexer um pouco (clique normal continua sendo clique)
            if (Math.abs(e.clientX - arr.x0) + Math.abs(e.clientY - arr.y0) < 5) return;
            arr.movendo = true;
            raiz.classList.add("lg-arrastando");
        }
        e.preventDefault();
        const r = arr.area.getBoundingClientRect();
        const x = Math.min(Math.max(8, e.clientX - arr.dx), window.innerWidth - r.width - 8);
        const y = Math.min(Math.max(8, e.clientY - arr.dy), Math.max(8, window.innerHeight - r.height - 8)); // cartão inteiro visível
        aplicar(x, y);
    });

    function soltar(e) {
        if (!arr || (e && e.pointerId !== arr.id)) return;
        if (arr.movendo) {
            raiz.classList.remove("lg-arrastando");
            const x = parseFloat(raiz.style.getPropertyValue("--lg-x"));
            const y = parseFloat(raiz.style.getPropertyValue("--lg-y"));
            try { localStorage.setItem(CHAVE, JSON.stringify({ x, y })); } catch (e2) { }
        }
        arr = null;
    }
    document.addEventListener("pointerup", soltar);
    document.addEventListener("pointercancel", soltar);

    document.addEventListener("dblclick", e => {
        const card = e.target.closest && e.target.closest(".lg-card");
        if (card && !ehControle(e.target)) voltarPadrao();
    });
})();
