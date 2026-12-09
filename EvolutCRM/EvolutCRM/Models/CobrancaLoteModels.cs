namespace EvolutCRM.Models;

/// <summary>Um cliente na prévia da cobrança automática (todos os títulos vencidos dele numa mensagem só).</summary>
public sealed class CobrancaLotePrevia
{
    public int CodCliente { get; set; }
    public string Cliente { get; set; } = "";
    /// <summary>Celular no formato do WhatsApp (vazio quando não tem celular válido).</summary>
    public string Telefone { get; set; } = "";
    /// <summary>E-mail válido do cadastro do cliente (vazio se não tem).</summary>
    public string Email { get; set; } = "";
    /// <summary>WHATSAPP ou EMAIL: a mesma escolha gravada do envio de boletos (padrão WhatsApp).</summary>
    public string Canal { get; set; } = "WHATSAPP";
    /// <summary>O cliente já tem uma escolha gravada.</summary>
    public bool CanalSalvo { get; set; }
    public int Titulos { get; set; }
    /// <summary>Total com multa e juros (mesma regra da tela de cobrança).</summary>
    public decimal Valor { get; set; }
    public int MaiorAtraso { get; set; }
    /// <summary>LEMBRETE (até 5 dias de atraso no título mais atrasado) ou COBRANCA (6 dias ou mais).</summary>
    public string Tipo { get; set; } = "COBRANCA";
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
    /// <summary>WHATSAPP ou EMAIL.</summary>
    public string Canal { get; set; } = "WHATSAPP";
    public string Email { get; set; } = "";
    public int Titulos { get; set; }
    public decimal Valor { get; set; }
    /// <summary>PENDENTE, PROCESSANDO, ENVIADO, PULADO, ERRO ou CANCELADO.</summary>
    public string Status { get; set; } = "";
    public string Mensagem { get; set; } = "";
    public DateTime? ProcessadoEm { get; set; }
    public bool Processado => Status is not ("PENDENTE" or "PROCESSANDO");
}
