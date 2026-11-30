namespace HelpMobile.Models
{
    /// <summary>Acesso remoto do cliente do ticket (só consulta: o código é copiado para abrir no KHelpdesk).</summary>
    public class AcessosRemotosDto
    {
        public int CodCliente { get; set; }
        public string Cliente { get; set; } = "";
        public bool SemCliente { get; set; }
        public bool StatusIndisponivel { get; set; }
        public List<AcessoRemotoDto> Acessos { get; set; } = new();
    }

    public class AcessoRemotoDto
    {
        public string Nome { get; set; } = "";
        public string Codigo { get; set; } = "";
        public bool Online { get; set; }
    }
}
