const form = document.querySelector('#login');
if (form) {
    const doc = form.querySelector('#Cnpj');
    const senha = form.querySelector('#senha');
    const mostrar = form.querySelector('#mostrar');
    mostrar.hidden = false;
    const campos = [doc, form.querySelector('#Usuario'), senha];
    campos.forEach((campo, i) => {
        if (i === campos.length - 1) return;
        campo.addEventListener('keydown', event => {
            if (event.key !== 'Enter' || event.isComposing) return;
            event.preventDefault();
            if (campo.reportValidity()) campos[i + 1].focus();
        });
    });
    const ajustar = () => {
        const campo = document.activeElement;
        if (!campos.includes(campo) || !window.visualViewport) return;
        const v = window.visualViewport;
        const rect = campo.getBoundingClientRect();
        if (rect.bottom > v.offsetTop + v.height - 16 || rect.top < v.offsetTop)
            campo.scrollIntoView({block:'center'});
    };
    window.visualViewport?.addEventListener('resize', () => requestAnimationFrame(ajustar));
    mostrar.addEventListener('click', () => {
        const visivel = senha.type === 'password';
        senha.type = visivel ? 'text' : 'password';
        mostrar.setAttribute('aria-pressed', String(visivel));
        mostrar.setAttribute('aria-label', visivel ? 'Ocultar senha' : 'Mostrar senha');
    });
    doc.addEventListener('input', () => {
        const n = doc.value.replace(/\D/g, '').slice(0, 14);
        const pos = doc.selectionStart;
        const fim = pos === doc.value.length;
        doc.value = n.replace(/^(\d{2})(\d)/,'$1.$2')
            .replace(/^(\d{2}\.\d{3})(\d)/,'$1.$2')
            .replace(/\.(\d{3})(\d)/,'.$1/$2').replace(/(\d{4})(\d)/,'$1-$2');
        if (!fim) doc.setSelectionRange(pos,pos);
    });
    const entrar = form.querySelector('.principal');
    form.addEventListener('submit', () => {
        entrar.disabled = true;
        entrar.querySelector('span').textContent = 'Consultando a empresa…';
    });
    window.addEventListener('pageshow', () => {
        senha.type = 'password';
        mostrar.setAttribute('aria-pressed','false');
        mostrar.setAttribute('aria-label','Mostrar senha');
        entrar.disabled = false;
        entrar.querySelector('span').textContent = 'Entrar';
    });
}
