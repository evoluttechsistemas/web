namespace EvolutCRM.Models;

public sealed class RecuperacaoLead
{
    public static IReadOnlyDictionary<string, string> Situacoes { get; } = new Dictionary<string, string>
    {
        ["Pendente"] = "A contatar",
        ["Revisar"] = "Revisar antes",
        ["Aguardando"] = "Aguardando resposta",
        ["Retomar"] = "Retomar depois",
        ["Reaberta"] = "Reaberta",
        ["Encerrada"] = "Encerrada"
    };

    public int Codigo { get; set; }
    public string Nome { get; set; } = "";
    public string Responsavel { get; set; } = "";
    public string Celular { get; set; } = "";
    public string TelefoneWhatsApp { get; set; } = "";
    public string Funil { get; set; } = "";
    public string StatusCard { get; set; } = "";
    public string MotivoPerdido { get; set; } = "";
    public DateTime? DataPerda { get; set; }
    public string UltimaResposta { get; set; } = "";
    public DateTime? DataUltimaResposta { get; set; }
    public string Situacao { get; set; } = "Pendente";
    public string ProximoPasso { get; set; } = "";
    public DateTime? DataRetorno { get; set; }
    public DateTime? AlteradoEm { get; set; }
    public string? AlteradoPor { get; set; }
    public byte[]? Versao { get; set; }
}
