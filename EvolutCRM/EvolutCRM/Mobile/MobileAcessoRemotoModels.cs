namespace EvolutCRM.Mobile
{
    /// <summary>Computadores do cliente cadastrados no acesso remoto (mesma lista do botão "Acesso remoto" do ticket).</summary>
    public class MobileAcessosRemotosDto
    {
        public int CodCliente { get; set; }
        public string Cliente { get; set; } = "";
        public bool SemCliente { get; set; }
        /// <summary>Não foi possível consultar no KHelpdesk quem está online agora.</summary>
        public bool StatusIndisponivel { get; set; }
        public List<MobileAcessoRemotoDto> Acessos { get; set; } = new();
    }

    public class MobileAcessoCopiadoRequest
    {
        public int CodCliente { get; set; }
        public string Codigo { get; set; } = "";
    }

    public class MobileAcessoRemotoDto
    {
        public string Nome { get; set; } = "";
        public string Codigo { get; set; } = "";
        public bool Online { get; set; }
    }
}
