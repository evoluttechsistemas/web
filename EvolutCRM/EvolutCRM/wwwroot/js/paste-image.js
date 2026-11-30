window.enablePasteImage = (textareaId, dotnetRef) => {
    console.log("[PasteImage] Inicializando para:", textareaId);

    const el = document.getElementById(textareaId);

    if (!el) {
        console.warn("[PasteImage] Textarea não encontrado:", textareaId);
        return;
    }

    // Guarda quem recebe imagem: o print do HelpDesktop (Ctrl+Alt+P) vai para o ticket visível
    window.__pasteTargets = window.__pasteTargets || {};
    window.__pasteTargets[textareaId] = dotnetRef;

    el.addEventListener("paste", async (e) => {
        if (!e.clipboardData) return;

        const items = e.clipboardData.items;

        for (const item of items) {
            if (item.type.startsWith("image/")) {
                e.preventDefault();

                const file = item.getAsFile();

                el.style.opacity = "0.5";
                el.disabled = true;

                const reader = new FileReader();

                reader.onload = async () => {
                    try {
                        await dotnetRef.invokeMethodAsync(
                            "OnImagemColada",
                            reader.result,
                            file.type
                        );
                    } catch (err) {
                        console.error("[PasteImage] Erro ao enviar imagem:", err);
                    } finally {
                        el.style.opacity = "1";
                        el.disabled = false;
                        setTimeout(() => el.focus(), 50);
                    }
                };

                reader.onerror = () => {
                    console.error("[PasteImage] Erro ao ler arquivo");
                    el.style.opacity = "1";
                    el.disabled = false;
                };

                reader.readAsDataURL(file);
                return;
            }
        }
    });
};

// Print do HelpDesktop: entrega a imagem ao campo de mensagem que está na tela (aba ativa)
window.crmColarImagemNoTicket = async (dataUrl) => {
    if (!dataUrl || typeof dataUrl !== "string" || !dataUrl.startsWith("data:image/")) return false;
    const alvos = Object.entries(window.__pasteTargets || {}).reverse();
    for (const [id, ref] of alvos) {
        const el = document.getElementById(id);
        if (!el) { delete window.__pasteTargets[id]; continue; }
        if (el.offsetParent === null || el.disabled) continue;   // aba escondida
        try {
            await ref.invokeMethodAsync("OnImagemColada", dataUrl, "image/png");
            setTimeout(() => el.focus(), 50);
            return true;
        } catch (err) {
            console.warn("[PasteImage] Print não entregue em", id, err);
        }
    }
    return false;
};

// Colar print (Ctrl+V) nos chats da equipe: MiniChat (quadrinho) e Chat interno.
// Os componentes chamam a cada render; o evento é ligado UMA vez por campo (o .NET ref é atualizado).
// Chama o método .NET [JSInvokable] informado com (dataUrl, nomeArquivo).
window.ligarColarImagemChat = (inputId, dotnetRef, metodo) => {
    const el = document.getElementById(inputId);
    if (!el || !dotnetRef || !metodo) return false;

    el.__colarChat = { ref: dotnetRef, metodo: metodo };
    if (el.__colarChatLigado) return true;
    el.__colarChatLigado = true;

    el.addEventListener("paste", (e) => {
        const dados = e.clipboardData;
        if (!dados) return;

        // Pega a primeira imagem do que foi colado (print, imagem copiada do navegador ou arquivo de imagem)
        let arquivo = null;
        for (const item of Array.from(dados.items || [])) {
            if (item.kind === "file" && item.type && item.type.startsWith("image/")) {
                arquivo = item.getAsFile();
                if (arquivo) break;
            }
        }
        if (!arquivo && dados.files && dados.files.length) {
            arquivo = Array.from(dados.files).find(f => f.type && f.type.startsWith("image/")) || null;
        }
        if (!arquivo) return;               // texto comum: deixa colar normalmente

        e.preventDefault();
        if (arquivo.size > 15 * 1024 * 1024) {
            if (window.crmToast) window.crmToast("Imagem muito grande para colar (máximo 15 MB).", "warning");
            return;
        }

        const alvo = el.__colarChat;
        const reader = new FileReader();
        el.style.opacity = "0.6";
        reader.onload = async () => {
            try {
                const nome = arquivo.name && arquivo.name !== "image.png" ? arquivo.name : "print";
                await alvo.ref.invokeMethodAsync(alvo.metodo, reader.result, nome);
            } catch (err) {
                console.error("[ColarChat] Erro ao enviar imagem:", err);
                if (window.crmToast) window.crmToast("Não foi possível enviar a imagem colada.", "danger");
            } finally {
                el.style.opacity = "";
                setTimeout(() => el.focus(), 50);
            }
        };
        reader.onerror = () => {
            el.style.opacity = "";
            console.error("[ColarChat] Erro ao ler a imagem colada.");
        };
        reader.readAsDataURL(arquivo);
    });
    return true;
};
