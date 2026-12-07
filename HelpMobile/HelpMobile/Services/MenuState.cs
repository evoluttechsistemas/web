namespace HelpMobile.Services
{
    /// <summary>Menu lateral (abre/fecha) e o que o usuário pode ver nele.</summary>
    public class MenuState
    {
        public bool Aberto { get; private set; }

        /// <summary>null = ainda não consultado no HELP.</summary>
        public bool? PodeFinanceiro { get; set; }

        /// <summary>Tela "Acesso remoto" (buscar qualquer cliente). null = ainda não consultado.</summary>
        public bool? PodeAcessoRemoto { get; set; }

        /// <summary>Agenda (minha e dos colaboradores). null = ainda não consultado.</summary>
        public bool? PodeAgenda { get; set; }

        /// <summary>Mensagens não lidas do chat da equipe (menu e topo da lista).</summary>
        public int ChatNaoLidas { get; private set; }

        public void DefinirChatNaoLidas(int qtd)
        {
            if (qtd == ChatNaoLidas) return;
            ChatNaoLidas = qtd;
            Mudou?.Invoke();
        }

        public event Action? Mudou;

        public void Abrir() { Aberto = true; Mudou?.Invoke(); }
        public void Fechar() { if (!Aberto) return; Aberto = false; Mudou?.Invoke(); }
        public void Limpar() { Aberto = false; PodeFinanceiro = null; PodeAcessoRemoto = null; PodeAgenda = null; ChatNaoLidas = 0; Mudou?.Invoke(); }
    }
}
