namespace HelpMobile.Models
{
    // Cópia dos DTOs da agenda do HELP (EvolutCRM/Mobile/MobileAgendaModels.cs). Mantenha os dois iguais.

    public class MobileAgendaOpcoesDto
    {
        public string Eu { get; set; } = "";
        public bool PodeCriar { get; set; }
        public bool PodeFinalizar { get; set; }
        public bool VerTodas { get; set; }
        public List<string> Usuarios { get; set; } = new();
    }

    public class MobileAgendaItemDto
    {
        public string Chave { get; set; } = "";
        public int Codigo { get; set; }
        public string Origem { get; set; } = "";
        public DateTime DataHora { get; set; }
        public string Descricao { get; set; } = "";
        public string Usuario { get; set; } = "";
        public bool Resolvida { get; set; }
        public string? ResolvidoPor { get; set; }
        public DateTime? ResolvidoEm { get; set; }
        public string Cliente { get; set; } = "";
        public string Telefone { get; set; } = "";
        public int? CodTicket { get; set; }
        public bool Repeticao { get; set; }
    }

    public class MobileAgendaCriarRequest
    {
        public string Tipo { get; set; } = "Evolut";
        public string Descricao { get; set; } = "";
        public DateTime Data { get; set; }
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
