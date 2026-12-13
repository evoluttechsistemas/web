const busca = document.querySelector('.busca');
if (busca) {
    const campo = busca.querySelector('input');
    const grupos = [...document.querySelectorAll('details')];
    const resultado = document.querySelector('#resultado');
    const atalhos = document.querySelector('.rapidos');
    const normalizar = s => s.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase().trim();
    let anteriores;
    function filtrar() {
        const termo = normalizar(campo.value);
        if (termo && !anteriores) anteriores = new Set(grupos.filter(g => g.open));
        if (atalhos) atalhos.hidden = !!termo;
        let total = 0;
        for (const grupo of grupos) {
            const nome = grupo.querySelector('strong').textContent;
            let quantidade = 0;
            for (const link of grupo.querySelectorAll('a')) {
                link.hidden = !normalizar(nome + ' ' + link.textContent).includes(termo);
                if (!link.hidden) quantidade++;
            }
            grupo.hidden = quantidade === 0;
            grupo.querySelector('small').textContent = quantidade;
            if (anteriores) grupo.open = termo ? !grupo.hidden : anteriores.has(grupo);
            total += quantidade;
        }
        resultado.hidden = !termo;
        resultado.textContent = total ? (total === 1 ? '1 opção encontrada' : total + ' opções encontradas') : 'Nenhuma opção encontrada.';
        if (!termo) anteriores = null;
    }
    busca.hidden = false;
    campo.addEventListener('input', filtrar);
    filtrar();
}
window.addEventListener('pageshow', e => { if (e.persisted) location.reload(); });