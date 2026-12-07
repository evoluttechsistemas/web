namespace EvolutCRM.Mobile
{
    // ─────────────────────────────────────────────────────────────
    // Agenda do HELP Mobile (/api/mobile/agenda). O app tem uma cópia (HelpMobile/Models/AgendaModels.cs).
    // ─────────────────────────────────────────────────────────────

    public class MobileAgendaOpcoesDto
    {
        public string Eu { get; set; } = "";
        public bool PodeCriar { get; set; }        // AGENDAS_CRIAR
        public bool PodeFinalizar { get; set; }    // AGENDAS_FINALIZAR
        public bool VerTodas { get; set; }         // AGENDAS_VER_TODAS (agenda dos colaboradores)
        public List<string> Usuarios { get; set; } = new();
    }

    public class MobileAgendaItemDto
    {
        /// <summary>Chave única na lista (origem + código + dia: os dias de uma repetição têm o mesmo código).</summary>
        public string Chave { get; set; } = "";
        public int Codigo { get; set; }
        /// <summary>Evolut, CLIENTE, CRM ou TICKET.</summary>
        public string Origem { get; set; } = "";
        public DateTime DataHora { get; set; }
        public string Descricao { get; set; } = "";
        public string Usuario { get; set; } = "";
        public bool Resolvida { get; set; }
        public string? ResolvidoPor { get; set; }
        public DateTime? ResolvidoEm { get; set; }
        public string Cliente { get; set; } = "";
        public string Telefone { get; set; } = "";
        /// <summary>Agenda de ticket: número do ticket (abre a conversa).</summary>
        public int? CodTicket { get; set; }
        /// <summary>Dia de uma repetição (a série continua quando este dia é finalizado).</summary>
        public bool Repeticao { get; set; }
    }

    public class MobileAgendaCriarRequest
    {
        /// <summary>Evolut (interna) ou CLIENTE.</summary>
        public string Tipo { get; set; } = "Evolut";
        public string Descricao { get; set; } = "";
        public DateTime Data { get; set; }
        /// <summary>HH:mm</summary>
        public string Hora { get; set; } = "09:00";
        public List<string> Usuarios { get; set; } = new();
        public int? CodCliente { get; set; }
        public string? NomeCliente { get; set; }
    }

    public class MobileAgendaAcaoRequest
    {
        public string Origem { get; set; } = "";
        public int Codigo { get; set; }
        public DateTime Data { get; set; }
    }

    public class MobileAgendaResultado
    {
        public bool Ok { get; set; }
        public string Mensagem { get; set; } = "";
    }
}
