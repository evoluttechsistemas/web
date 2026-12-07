namespace EvolutCRM.Models;

public static class FunilComercial
{
    public static IReadOnlyList<(string Codigo, string Titulo)> Etapas { get; } =
        Array.AsReadOnly<(string Codigo, string Titulo)>(
        [
            ("RA", "Novo Lead"), ("EP", "Contato Feito"),
            ("FU", "Qualificado"), ("NO", "Nutrição"), ("FC", "Fechamento"),
            ("PF", "Pendente Fechamento"), (Implantacao, "Implantação"), ("CC", "Conversa Cliente"),
            ("SC", "Sem Contato"), ("CONCLUIDO", "Concluídos"), ("PERDIDO", "Perdidos")
        ]);

    public const string Implantacao = "IM";

    public static IReadOnlyList<(string Codigo, string Titulo)> EtapasQuadro { get; } =
        Etapas.Where(etapa => etapa.Codigo is not ("CONCLUIDO" or "PERDIDO" or "CC")).ToList().AsReadOnly();

    public static string NomeEtapa(string? codigo)
    {
        var etapa = codigo?.Trim() ?? "";
        return Etapas.FirstOrDefault(x => string.Equals(x.Codigo, etapa, StringComparison.OrdinalIgnoreCase)).Titulo
            ?? etapa;
    }

    public static string ClasseTemperatura(string? faixa) => faixa?.Trim().ToUpperInvariant() switch
    {
        "QUENTE" => "lead-quente",
        "MORNO" => "lead-morno",
        "FRIO" => "lead-frio",
        "MUITO FRIO" or "MUITOFRIO" => "lead-muito-frio",
        _ => ""
    };
}
