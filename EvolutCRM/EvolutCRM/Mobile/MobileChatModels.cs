namespace EvolutCRM.Mobile
{
    // ── Chat interno da equipe no HELP Mobile (MobileChatEndpoints.cs) ──
    // Mesmas tabelas da tela Chat Interno do HELP (ChatInternoC / ChatInternoD).

    public class MobileChatConversaDto
    {
        public int Codigo { get; set; }
        public bool Grupo { get; set; }
        /// <summary>Individual: nome do colega. Grupo: nome do grupo.</summary>
        public string Titulo { get; set; } = "";
        public List<string> Participantes { get; set; } = new();
        public string Previa { get; set; } = "";
        /// <summary>texto | imagem | arquivo</summary>
        public string PreviaTipo { get; set; } = "texto";
        public string PreviaUsuario { get; set; } = "";
        public DateTime? DataHora { get; set; }
        public int NaoLidas { get; set; }
        /// <summary>Individual: o colega está com o HELP aberto agora.</summary>
        public bool Online { get; set; }
    }

    public class MobileChatUsuarioDto
    {
        public string Usuario { get; set; } = "";
        public bool Online { get; set; }
    }

    public class MobileChatMensagemDto
    {
        public int Codigo { get; set; }
        public string Usuario { get; set; } = "";
        public bool Minha { get; set; }
        /// <summary>TEXT | IMAGE | FILE</summary>
        public string Tipo { get; set; } = "TEXT";
        public string Texto { get; set; } = "";
        public DateTime DataHora { get; set; }
        public bool Excluida { get; set; }
        /// <summary>Minha mensagem: alguém já leu. Dos outros: eu já li.</summary>
        public bool Lida { get; set; }
        public string? ArquivoNome { get; set; }
        public string? ArquivoUrl { get; set; }
        public string? ArquivoMime { get; set; }
        public long? ArquivoTamanho { get; set; }
        public int? RespostaCodigo { get; set; }
        public string? RespostaUsuario { get; set; }
        public string? RespostaTexto { get; set; }
        /// <summary>emoji → quem reagiu</summary>
        public Dictionary<string, List<string>> Reacoes { get; set; } = new();
    }

    public class MobileChatAbrirDto
    {
        public MobileChatConversaDto Conversa { get; set; } = new();
        public List<MobileChatMensagemDto> Mensagens { get; set; } = new();
        public bool TemMais { get; set; }
    }

    public class MobileChatAtualizacaoDto
    {
        /// <summary>Mensagens a partir da mais antiga que o app tem (novas + leitura/reações/exclusão).</summary>
        public List<MobileChatMensagemDto> Mensagens { get; set; } = new();
        public List<string> Digitando { get; set; } = new();
        /// <summary>false = a conversa foi finalizada ou você saiu dela.</summary>
        public bool Ativa { get; set; } = true;
    }

    public class MobileChatNovaConversaRequest { public string Usuario { get; set; } = ""; }

    public class MobileChatGrupoRequest
    {
        public string Nome { get; set; } = "";
        public List<string> Usuarios { get; set; } = new();
    }

    public class MobileChatEnviarRequest
    {
        public string Texto { get; set; } = "";
        public int? RespostaCodigo { get; set; }
    }

    public class MobileChatReagirRequest { public string Emoji { get; set; } = ""; }

    public class MobileChatDigitandoRequest { public bool Digitando { get; set; } }

    public class MobileChatCodigoDto { public int Codigo { get; set; } }

    public class MobileChatResumoDto { public int NaoLidas { get; set; } }
}
