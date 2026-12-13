// Player de áudio do ticket e do card (só visual): botão play/pause, onda e tempo.
// O <audio> original continua na mensagem; aqui só controlamos ele. Se este arquivo não carregar,
// a classe "tv2-js" não entra e o player padrão do navegador continua aparecendo.
(function () {
    document.documentElement.classList.add('tv2-js');

    const fmt = s => {
        if (!isFinite(s) || s < 0) s = 0;
        s = Math.floor(s);
        return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0');
    };
    const playerDe = el => (el && el.closest) ? el.closest('[data-tv2-player]') : null;
    const audioDe = p => p ? p.querySelector('audio') : null;

    function atualizar(p) {
        const a = audioDe(p);
        if (!a) return;
        const d = a.duration;
        const temDuracao = isFinite(d) && d > 0;
        p.style.setProperty('--tv2-p', (temDuracao ? Math.min(100, a.currentTime / d * 100) : 0) + '%');
        const t = p.querySelector('[data-tv2-tempo]');
        if (t) t.textContent = (a.paused && a.currentTime === 0 && temDuracao) ? fmt(d) : fmt(a.currentTime);
        p.classList.toggle('tocando', !a.paused && !a.ended);
    }

    document.addEventListener('click', e => {
        const alvo = e.target;
        if (!alvo || !alvo.closest) return;

        const btn = alvo.closest('[data-tv2-play]');
        if (btn) {
            const p = playerDe(btn), a = audioDe(p);
            if (!a) return;
            if (a.paused) {
                document.querySelectorAll('[data-tv2-player] audio').forEach(o => { if (o !== a && !o.paused) o.pause(); });
                // a velocidade (1x/1,5x/2x) já é aplicada pela própria tela (ticket ou card) no loadedmetadata
                const r = a.play();
                if (r && r.catch) r.catch(() => { });
            } else {
                a.pause();
            }
            return;
        }

        const onda = alvo.closest('[data-tv2-onda]');
        if (onda) {
            const p = playerDe(onda), a = audioDe(p);
            if (!a) return;
            const box = onda.getBoundingClientRect();
            const frac = Math.max(0, Math.min(1, (e.clientX - box.left) / (box.width || 1)));
            const ir = () => {
                if (isFinite(a.duration) && a.duration > 0) { a.currentTime = frac * a.duration; atualizar(p); }
            };
            if (isFinite(a.duration) && a.duration > 0) ir();
            else { a.addEventListener('loadedmetadata', ir, { once: true }); a.preload = 'metadata'; a.load(); }
        }
    });

    // Eventos de mídia não sobem na árvore: escuta na fase de captura
    ['timeupdate', 'loadedmetadata', 'durationchange', 'play', 'pause', 'emptied'].forEach(ev =>
        document.addEventListener(ev, e => { const p = playerDe(e.target); if (p) atualizar(p); }, true));

    document.addEventListener('ended', e => {
        const p = playerDe(e.target);
        if (!p) return;
        try { e.target.currentTime = 0; } catch { }
        atualizar(p);
    }, true);
})();
