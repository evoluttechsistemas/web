export function abrir(painel) {
    painel.oncancel = evento => evento.preventDefault();
    if (!painel.open) painel.showModal();
    painel.querySelector(".cc-scroll").scrollTop = 0;
    painel.querySelector("#cc-Nome:not(:disabled)")?.focus();
}
export function fechar(painel) { painel.close(); }
export function revisar(painel) {
    requestAnimationFrame(() => painel.querySelector(".invalid")?.focus());
}