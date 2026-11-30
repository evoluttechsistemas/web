namespace HelpMobile.Models
{
    // Chat interno da equipe (mesmas conversas da tela Chat Interno do HELP) — /api/mobile/chat/...

    public class ChatConversaDto
    {
        public int Codigo { get; set; }
        public bool Grupo { get; set; }
        public string Titulo { get; set; } = "";
        public List<string> Participantes { get; set; } = new();
        public string Previa { get; set; } = "";
        public string PreviaTipo { get; set; } = "texto"; // texto | imagem | arquivo
        public string PreviaUsuario { get; set; } = "";
        public DateTime? DataHora { get; set; }
        public int NaoLidas { get; set; }
        public bool Online { get; set; }
    }

    public class ChatUsuarioDto
    {
        public string Usuario { get; set; } = "";
        public bool Online { get; set; }
    }

    public class ChatMensagemDto
    {
        public int Codigo { get; set; }
        public string Usuario { get; set; } = "";
        public bool Minha { get; set; }
        public string Tipo { get; set; } = "TEXT"; // TEXT | IMAGE | FILE
        public string Texto { get; set; } = "";
        public DateTime DataHora { get; set; }
        public bool Excluida { get; set; }
        public bool Lida { get; set; }
        public string? ArquivoNome { get; set; }
        public string? ArquivoUrl { get; set; }
        public string? ArquivoMime { get; set; }
        public long? ArquivoTamanho { get; set; }
        public int? RespostaCodigo { get; set; }
        public string? RespostaUsuario { get; set; }
        public string? RespostaTexto { get; set; }
        public Dictionary<string, List<string>> Reacoes { get; set; } = new();

        /// <summary>Só no app: mensagem ainda indo para o servidor (código negativo).</summary>
        public bool Enviando { get; set; }
        public bool Falhou { get; set; }
    }

    public class ChatAbrirDto
    {
        public ChatConversaDto Conversa { get; set; } = new();
        public List<ChatMensagemDto> Mensagens { get; set; } = new();
        public bool TemMais { get; set; }
    }

    public class ChatAtualizacaoDto
    {
        public List<ChatMensagemDto> Mensagens { get; set; } = new();
        public List<string> Digitando { get; set; } = new();
        public bool Ativa { get; set; } = true;
    }

    public class ChatCodigoDto { public int Codigo { get; set; } }

    public class ChatResumoDto { public int NaoLidas { get; set; } }
}
