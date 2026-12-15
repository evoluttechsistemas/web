export function mostrar(dialog) {
    if (!dialog.isConnected || dialog.open) return;
    dialog.addEventListener('cancel', event => {
        event.preventDefault();
        // O botão da Query fica desabilitado durante operações em curso.
        dialog.querySelector('.td-sair, .queryvpn > .qbarra button')?.click();
    });
    dialog.addEventListener('click', event => {
        if (event.target !== dialog || !dialog.querySelector('.td-sair')) return;
        const area = dialog.getBoundingClientRect();
        if (event.clientX < area.left || event.clientX > area.right ||
            event.clientY < area.top || event.clientY > area.bottom)
            dialog.querySelector('.td-sair').click();
    });
    dialog.showModal();
}
