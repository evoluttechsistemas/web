namespace EvolutCRM.Models;

/// <summary>Documentação na listagem da API pública (/api/docs), sem o conteúdo.</summary>
public class DocPublicaItem
{
    public int Id { get; set; }
    public int CodEmp { get; set; }
    public string Titulo { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Descricao { get; set; } = "";
    public string Categoria { get; set; } = "";
    public string Sistema { get; set; } = "";
    public int Ordem { get; set; }
    /// <summary>Endereço completo da capa (null = sem capa).</summary>
    public string? Imagem { get; set; }
    public DateTime DataCriacao { get; set; }
    public DateTime DataAtualizacao { get; set; }
    /// <summary>Página da documentação na central de ajuda do HELP.</summary>
    public string Url { get; set; } = "";
}

/// <summary>Documentação completa da API pública (/api/docs/{slug}).</summary>
public class DocPublica : DocPublicaItem
{
    /// <summary>HTML pronto para mostrar: já limpo (sem scripts) e com endereços completos.</summary>
    public string Conteudo { get; set; } = "";
}

public class DocCategoria
{
    public string Categoria { get; set; } = "";
    public int Quantidade { get; set; }
}
