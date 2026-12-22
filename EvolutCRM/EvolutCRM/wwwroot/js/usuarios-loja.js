// Crachá do usuário da loja (mesmo tamanho do Comercial desktop: 86x54 mm em 300 dpi = 1016x638 px)
// "barras": larguras barra/espaço do Code 128 geradas no servidor (sem o texto do código embaixo)
export function baixarCracha(nome, barras) {
    const W = 1016, H = 638;
    const c = document.createElement('canvas');
    c.width = W; c.height = H;
    const g = c.getContext('2d');
    g.fillStyle = '#ffffff'; g.fillRect(0, 0, W, H);
    g.strokeStyle = '#cce4ed'; g.lineWidth = 4; g.strokeRect(6, 6, W - 12, H - 12);
    g.fillStyle = '#156494'; g.fillRect(0, 0, W, 110);
    g.fillStyle = '#0196AA'; g.fillRect(0, 110, W, 8);
    g.textAlign = 'center'; g.textBaseline = 'middle';
    g.fillStyle = '#ffffff'; g.font = 'bold 44px Arial'; g.fillText('CRACHÁ DE ACESSO', W / 2, 55);
    g.fillStyle = '#156494'; g.font = 'bold 54px Arial';
    g.fillText(String(nome || '').toUpperCase(), W / 2, 195, W - 80);
    const modulos = [...String(barras)].reduce((s, d) => s + Number(d), 0) + 20; // + zona de silêncio
    const largura = Math.floor(W * 0.82), modulo = Math.max(1, Math.floor(largura / modulos));
    const totalPx = modulo * modulos, alt = 170;
    let x = Math.floor((W - totalPx) / 2) + modulo * 10;
    const y = H - alt - 120;
    g.fillStyle = '#000000';
    [...String(barras)].forEach((d, i) => {
        const w = Number(d) * modulo;
        if (i % 2 === 0) g.fillRect(x, y, w, alt);
        x += w;
    });
    g.fillStyle = '#517087'; g.font = '20px Arial';
    g.fillText('Passe o crachá no leitor para autenticação', W / 2, H - 45);
    c.toBlob(blob => {
        const link = document.createElement('a');
        link.href = URL.createObjectURL(blob);
        link.download = 'Cracha_' + String(nome || 'usuario').replace(/[^\w.-]+/g, '_') + '.png';
        document.body.appendChild(link);
        try { link.click(); } finally { link.remove(); setTimeout(() => URL.revokeObjectURL(link.href), 60000); }
    }, 'image/png');
}
