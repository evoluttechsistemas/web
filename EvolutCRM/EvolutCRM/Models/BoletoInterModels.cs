namespace EvolutCRM.Models;

public sealed record BoletoInterOpcao(int Codigo, string Descricao);
public sealed record BoletoWhatsAppOpcao(int Codigo, string Nome);
public sealed record BoletoPdfArquivo(byte[] Conteudo, string Nome);
public sealed record BoletoInterResultado(bool PdfDisponivel, string Mensagem);

public sealed class BoletoInterTitulo
{
    public int Codigo { get; set; }
    public int CodCliente { get; set; }
    public string Cliente { get; set; } = "";
    public string Telefone { get; set; } = "";
    /// <summary>E-mail do cadastro do cliente (Cliente.Email).</summary>
    public string Email { get; set; } = "";
    public decimal Valor { get; set; }
    public DateTime? Vencimento { get; set; }
    public bool Pago { get; set; }
    public string CodigoSolicitacao { get; set; } = "";
    public string Estado { get; set; } = "";
    public string SituacaoBanco { get; set; } = "";
    public string LinhaDigitavel { get; set; } = "";
    public bool TemPdf { get; set; }
    public bool TemVinculo { get; set; }
    public string Erro { get; set; } = "";
    /// <summary>Etapa do boleto: nao-emitido, vinculo, pdf-pendente, conferir, erp, pdf-salvo, enviado.</summary>
    public string Etapa { get; set; } = "";
    /// <summary>Último envio do PDF por WhatsApp ou e-mail (registrado no log financeiro).</summary>
    public DateTime? UltimoEnvio { get; set; }
    /// <summary>Último envio do PDF por e-mail (se for igual a UltimoEnvio, o último envio foi por e-mail).</summary>
    public DateTime? UltimoEnvioEmail { get; set; }
    public bool PodeEmitir => !Pago && !TemVinculo && string.IsNullOrEmpty(Estado);
}

internal sealed class BoletoInterDados
{
    public int Codigo { get; set; }
    public int CodCliente { get; set; }
    public int CodEmp { get; set; }
    public int Configuracao { get; set; }
    public decimal Valor { get; set; }
    public DateTime Vencimento { get; set; }
    public bool Pago { get; set; }
    public string TipoPagamento { get; set; } = "";
    public string CodigoSolicitacao { get; set; } = "";
    public string Estado { get; set; } = "";
    public string NossoNumero { get; set; } = "";
    public string Pix { get; set; } = "";
    public string Nome { get; set; } = "";
    public string Cpf { get; set; } = "";
    public string Email { get; set; } = "";
    public string Endereco { get; set; } = "";
    public string Numero { get; set; } = "";
    public string Complemento { get; set; } = "";
    public string Bairro { get; set; } = "";
    public string Cidade { get; set; } = "";
    public string Uf { get; set; } = "";
    public string Cep { get; set; } = "";
    public string EmiteBoleto { get; set; } = "N";
}

internal sealed record BoletoInterConfig(int Codigo, string ClientId, string ClientSecret,
    string Scope, string Crt, string Key, string Instrucao, decimal Mora, decimal Multa,
    string ContaCorrente);

// ── Emissão e envio em lote (1 título por minuto, no servidor) ──

/// <summary>O que o lote vai fazer com cada título do período (prévia antes de iniciar).</summary>
public sealed class BoletoLotePrevia
{
    public int Codigo { get; set; }
    public int CodCliente { get; set; }
    /// <summary>Cliente está na lista "não emitir nem enviar automático".</summary>
    public bool ClienteNaLista { get; set; }
    public string Cliente { get; set; } = "";
    public decimal Valor { get; set; }
    public DateTime? Vencimento { get; set; }
    /// <summary>EMITIR (emitir e enviar), RECUPERAR (recuperar PDF e enviar), ENVIAR (só enviar) ou PULAR.</summary>
    public string Acao { get; set; } = "";
    /// <summary>Celular válido para WhatsApp (vazio se o cadastro não tem).</summary>
    public string Telefone { get; set; } = "";
    /// <summary>E-mail válido do cadastro do cliente (vazio se não tem).</summary>
    public string Email { get; set; } = "";
    /// <summary>Por onde enviar: WHATSAPP ou EMAIL. Vem da escolha gravada do cliente (padrão WhatsApp).</summary>
    public string Canal { get; set; } = "WHATSAPP";
    /// <summary>O cliente já tem uma escolha gravada (de um envio anterior).</summary>
    public bool CanalSalvo { get; set; }
    public string Motivo { get; set; } = "";
}

/// <summary>Escolha da tela, por cliente, ao iniciar o lote: WhatsApp ou e-mail (e o e-mail digitado, se o cadastro não tem).</summary>
public sealed record BoletoLoteEnvioCliente(int CodCliente, string Canal, string Email);

public sealed class BoletoLote
{
    public int Codigo { get; set; }
    /// <summary>ATIVO, PAUSADO, CANCELADO ou CONCLUIDO.</summary>
    public string Status { get; set; } = "";
    public string Motivo { get; set; } = "";
    public string Usuario { get; set; } = "";
    public string Instancia { get; set; } = "";
    public DateTime Inicio { get; set; }
    public DateTime Fim { get; set; }
    public DateTime CriadoEm { get; set; }
    public DateTime? ProximoEm { get; set; }
    public List<BoletoLoteItem> Itens { get; set; } = new();
    public int Total => Itens.Count;
    public int Feitos => Itens.Count(i => i.Processado);
    public int Enviados => Itens.Count(i => i.Status == "ENVIADO");
    public int Erros => Itens.Count(i => i.Status == "ERRO");
    public int Pendentes => Itens.Count(i => i.Status is "PENDENTE" or "AGUARDANDO_PDF" or "PROCESSANDO");
}

public sealed class BoletoLoteItem
{
    public int CodTitulo { get; set; }
    public string Cliente { get; set; } = "";
    public string Acao { get; set; } = "";
    public string Telefone { get; set; } = "";
    /// <summary>WHATSAPP ou EMAIL.</summary>
    public string Canal { get; set; } = "WHATSAPP";
    public string Email { get; set; } = "";
    /// <summary>PENDENTE, PROCESSANDO, AGUARDANDO_PDF, ENVIADO, PULADO, ERRO ou CANCELADO.</summary>
    public string Status { get; set; } = "";
    public string Mensagem { get; set; } = "";
    public DateTime? ProcessadoEm { get; set; }
    public bool Processado => Status is not ("PENDENTE" or "PROCESSANDO" or "AGUARDANDO_PDF");
}

/// <summary>Cliente que fica fora da emissão e do envio automático (vale para todos os próximos lotes).</summary>
public sealed class BoletoClienteExcluido
{
    public int CodCliente { get; set; }
    public string Nome { get; set; } = "";
    public string Usuario { get; set; } = "";
    public DateTime CriadoEm { get; set; }
}

public sealed class BoletoClienteBusca
{
    public int Codigo { get; set; }
    public string Nome { get; set; } = "";
    public string Documento { get; set; } = "";
}
