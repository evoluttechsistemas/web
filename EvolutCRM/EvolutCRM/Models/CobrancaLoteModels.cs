namespace EvolutCRM.Models;

/// <summary>Um cliente na prévia da cobrança automática (todos os títulos vencidos dele numa mensagem só).</summary>
public sealed class CobrancaLotePrevia
{
    public int CodCliente { get; set; }
    public string Cliente { get; set; } = "";
    /// <summary>Celular no formato do WhatsApp (vazio quando não tem celular válido).</summary>
    public string Telefone { get; set; } = "";
    public int Titulos { get; set; }
    /// <summary>Total com multa e juros (mesma regra da tela de cobrança).</summary>
    public decimal Valor { get; set; }
    public int MaiorAtraso { get; set; }
    /// <summary>Texto que vai para o cliente (é montado de novo, com os valores do dia, na hora do envio).</summary>
    public string Mensagem { get; set; } = "";
    /// <summary>ENVIAR ou PULAR.</summary>
    public string Acao { get; set; } = "";
    public string Motivo { get; set; } = "";
    public bool ClienteNaLista { get; set; }
    /// <summary>PIX ou BOLETO (cadastro do cliente: Emite boleto = S).</summary>
    public string FormaPagamento { get; set; } = "PIX";
    /// <summary>Títulos vencidos deste cliente que já têm o PDF do boleto salvo no HELP.</summary>
    public int BoletosComPdf { get; set; }
}

public sealed class CobrancaLote
{
    public int Codigo { get; set; }
    /// <summary>ATIVO, PAUSADO, CANCELADO ou CONCLUIDO.</summary>
    public string Status { get; set; } = "";
    public string Motivo { get; set; } = "";
    public string Usuario { get; set; } = "";
    public string Instancia { get; set; } = "";
    public int DiasMinimo { get; set; }
    /// <summary>Envia junto a forma de pagamento: link PIX (clientes PIX) ou PDF do boleto (clientes boleto).</summary>
    public bool ComPagamento { get; set; }
    public DateTime CriadoEm { get; set; }
    public DateTime? ProximoEm { get; set; }
    public List<CobrancaLoteItem> Itens { get; set; } = new();
    public int Total => Itens.Count;
    public int Feitos => Itens.Count(i => i.Processado);
    public int Enviados => Itens.Count(i => i.Status == "ENVIADO");
    public int Erros => Itens.Count(i => i.Status == "ERRO");
    public int Pendentes => Itens.Count(i => i.Status is "PENDENTE" or "PROCESSANDO");
}

public sealed class CobrancaLoteItem
{
    public int CodCliente { get; set; }
    public string Cliente { get; set; } = "";
    public string Telefone { get; set; } = "";
    public int Titulos { get; set; }
    public decimal Valor { get; set; }
    /// <summary>PENDENTE, PROCESSANDO, ENVIADO, PULADO, ERRO ou CANCELADO.</summary>
    public string Status { get; set; } = "";
    public string Mensagem { get; set; } = "";
    public DateTime? ProcessadoEm { get; set; }
    public bool Processado => Status is not ("PENDENTE" or "PROCESSANDO");
}
