using System.Data;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using EvolutCRM.Models;

namespace EvolutCRM.Services;

/// <summary>
/// Contratos: modelos (texto com variáveis), geração para um cliente, envio do link pelo WhatsApp
/// e assinatura eletrônica pelo cliente na página pública /contrato/{token}.
///
/// Assinatura eletrônica simples (Lei 14.063/2020 e MP 2.200-2/2001, art. 10 §2º). A prova fica em:
///   • nome + CPF/CNPJ digitados pelo cliente e o aceite expresso;
///   • código de 6 dígitos enviado ao WhatsApp do cliente (confirma que é o dono do número);
///   • data/hora, IP e navegador de cada passo (trilha em ContratoEvento);
///   • hash SHA-256 do texto exato que foi assinado (o texto fica congelado ao gerar o contrato).
/// </summary>
public sealed class ContratoService(
    IConfiguration configuration, UserState userState, AdminService admin,
    BoletoInterService whatsApp, ILogger<ContratoService> logger)
{
    public const string Permissao = "CONTRATOS_GERENCIAR";
    private const int DiasValidade = 30;
    private const int MinutosCodigo = 10;
    private const int MaxTentativasCodigo = 5;
    private const int MaxCodigosEnviados = 8;
    private static volatile bool _tabelasOk;

    private static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

    private SqlConnection Conexao() => new(configuration.GetConnectionString("Connection")
        ?? configuration["Connection"] ?? throw new InvalidOperationException("Conexão Connection não configurada."));

    private string UrlPublica => (configuration["Contratos:UrlPublica"] ?? "https://help.evoluttech.com").TrimEnd('/');
    public string Link(string token) => $"{UrlPublica}/contrato/{token}";

    /// <summary>Variáveis aceitas no modelo (aparecem como botões no editor).</summary>
    public static readonly (string Chave, string Descricao)[] Variaveis =
    {
        ("cliente_nome", "Razão social / nome"),
        ("cliente_fantasia", "Nome fantasia"),
        ("cliente_documento", "CNPJ ou CPF"),
        ("cliente_endereco", "Endereço completo"),
        ("cliente_cidade", "Cidade"),
        ("cliente_uf", "UF"),
        ("cliente_cep", "CEP"),
        ("cliente_email", "E-mail"),
        ("cliente_telefone", "Telefone"),
        ("valor_mensalidade", "Mensalidade (R$)"),
        ("valor_mensalidade_extenso", "Mensalidade por extenso"),
        ("dia_vencimento", "Dia de vencimento"),
        ("data_inicio_vigencia", "Início da vigência"),
        ("data_primeiro_pagamento", "Data do 1º pagamento"),
        ("data_hoje", "Data de hoje"),
        ("data_extenso", "Data por extenso"),
        ("empresa_nome", "Nome da EvolutTech")
    };

    /// <summary>Contrato padrão da EvolutTech: abre preenchido em "Novo modelo" (revise e salve).</summary>
    public const string TituloModeloPadrao = "Contrato de licença de uso do sistema EvolutTech e suporte técnico";
    public const string ModeloPadrao = """
<h2 style="text-align:center">CONTRATO DE LICENÇA DE USO DO SISTEMA EVOLUTTECH E SUPORTE TÉCNICO</h2>
<p><b>CONTRATADA</b> — M L DA SILVA SISTEMAS, empresário individual que atua sob o nome fantasia EVOLUTTECH, inscrito no CNPJ sob nº 39.397.657/0001-70, com sede na Rua 7B, nº 213, bairro C.R. Aniceto Carlos Nogueira, Guaíra/SP, CEP 14793-276, neste ato por seu titular Marcelo Luiz da Silva, doravante denominada CONTRATADA. E-mail para notificações contratuais: evoluttechsistemas@gmail.com.</p>
<p><b>CONTRATANTE</b> — {{cliente_nome}}, inscrita no CNPJ/CPF sob nº {{cliente_documento}}, com sede em {{cliente_endereco}}, {{cliente_cidade}}/{{cliente_uf}}, CEP {{cliente_cep}}, neste ato representada pela pessoa identificada no comprovante de assinatura eletrônica deste contrato, doravante denominada CONTRATANTE. E-mail para notificações contratuais: {{cliente_email}}.</p>
<p>As partes celebram este contrato nas condições abaixo.</p>
<h3>CLÁUSULA 1 — OBJETO</h3>
<p>A CONTRATADA concede à CONTRATANTE licença de uso do sistema EvolutTech durante a vigência deste contrato e prestará suporte técnico relacionado ao funcionamento e à utilização do sistema, conforme a Cláusula 4. O Anexo I integra este contrato.</p>
<h3>CLÁUSULA 2 — OBRIGAÇÕES DAS PARTES</h3>
<p>2.1. A CONTRATADA disponibilizará o sistema, prestará suporte nos canais e horários previstos neste contrato e comunicará à CONTRATANTE as ocorrências de que tiver conhecimento e que possam afetar a prestação do serviço.</p>
<p>2.2. A CONTRATANTE efetuará os pagamentos nas datas acordadas, limitará o acesso ao sistema a usuários autorizados, manterá as credenciais sob sigilo e fornecerá as informações necessárias à análise das solicitações de suporte.</p>
<h3>CLÁUSULA 3 — MENSALIDADE, PAGAMENTO E BLOQUEIO POR ATRASO</h3>
<p>3.1. <b>Forma de pagamento.</b> A CONTRATANTE pagará a mensalidade por Pix ou boleto bancário, conforme as instruções fornecidas pela CONTRATADA. A CONTRATADA poderá alterar a forma de pagamento conforme sua necessidade, mediante aviso prévio por escrito ao e-mail contratual da CONTRATANTE. O aviso indicará a nova forma de pagamento e o primeiro vencimento em que ela será aplicada.</p>
<p>3.2. <b>Valor e vencimentos.</b> O valor da mensalidade, a data do primeiro pagamento e o dia de vencimento das mensalidades seguintes constam do Anexo I. A CONTRATADA emitirá o documento fiscal aplicável.</p>
<p>3.3. <b>Serviços adicionais.</b> Serviços e despesas fora do escopo deste contrato dependerão de aprovação prévia por escrito da CONTRATANTE.</p>
<p>3.4. <b>Prazo para pagamento após o vencimento.</b> A CONTRATANTE terá 5 (cinco) dias corridos para pagar a mensalidade em atraso, contados a partir do dia seguinte ao vencimento. O bloqueio por atraso dessa mensalidade só ocorrerá após esse prazo.</p>
<p>3.5. <b>Bloqueio automático.</b> Se a mensalidade permanecer em aberto ao final do quinto dia corrido, o sistema EvolutTech será bloqueado automaticamente a partir do sexto dia corrido após o vencimento. O bloqueio impedirá todos os usuários da CONTRATANTE de acessar e usar qualquer funcionalidade do sistema. O acesso será restabelecido após a confirmação do pagamento das mensalidades vencidas, desde que o contrato esteja vigente.</p>
<h3>CLÁUSULA 4 — CANAIS E HORÁRIOS DE SUPORTE</h3>
<p>4.1. O suporte será prestado pelo WhatsApp da EvolutTech e pelo canal oficial de suporte do sistema EvolutTech, identificados no Anexo I.</p>
<p>4.2. O atendimento regular será prestado de segunda a sexta-feira, das 08h às 18h, e aos sábados, das 08h às 12h, sempre no horário de Brasília.</p>
<p>4.3. Fora desses horários, o atendimento será destinado a dúvidas pontuais sobre o uso do sistema, conforme a disponibilidade da equipe. As solicitações de suporte regular recebidas fora desses horários serão tratadas no próximo período de atendimento regular.</p>
<h3>CLÁUSULA 5 — CONFIDENCIALIDADE</h3>
<p>As partes usarão as informações confidenciais recebidas exclusivamente para executar este contrato e limitarão o acesso às pessoas que precisem conhecê-las. O dever de sigilo continuará após o encerramento enquanto as informações mantiverem caráter confidencial, observadas as obrigações legais de divulgação.</p>
<h3>CLÁUSULA 6 — PROTEÇÃO DE DADOS PESSOAIS</h3>
<p>6.1. Cada parte cumprirá a Lei Geral de Proteção de Dados Pessoais (LGPD) conforme o papel que desempenhar em cada atividade de tratamento e adotará medidas de segurança adequadas aos dados sob sua responsabilidade.</p>
<p>6.2. Quando atuar como operadora, a CONTRATADA tratará os dados pessoais conforme as instruções documentadas da CONTRATANTE, nos limites necessários à execução deste contrato. A CONTRATADA comunicará à CONTRATANTE, sem demora indevida, os incidentes de segurança que possam afetar esses dados e fornecerá as informações disponíveis para apoiar a apuração e as providências cabíveis.</p>
<p>6.3. No encerramento do contrato, as partes observarão as obrigações legais aplicáveis à guarda, à devolução e à eliminação de dados pessoais.</p>
<h3>CLÁUSULA 7 — LICENÇA DE USO E PROPRIEDADE INTELECTUAL</h3>
<p>7.1. A licença é concedida à CONTRATANTE para uso em suas atividades durante a vigência do contrato. A CONTRATANTE poderá permitir o uso do sistema por seus usuários autorizados e deverá obter autorização prévia e escrita da CONTRATADA para transferir ou sublicenciar o acesso a terceiros.</p>
<p>7.2. Os direitos de propriedade intelectual sobre o sistema permanecem com os respectivos titulares. A licença abrange o uso do sistema pelos meios de acesso disponibilizados pela CONTRATADA.</p>
<h3>CLÁUSULA 8 — VIGÊNCIA, RENOVAÇÃO E CANCELAMENTO</h3>
<p>8.1. <b>Vigência e renovação.</b> O contrato terá vigência inicial de 12 (doze) meses, contados da data indicada no Anexo I, e será renovado automaticamente por períodos sucessivos de 12 (doze) meses. Para encerrar o contrato ao fim do período vigente, a parte interessada deverá comunicar o cancelamento com antecedência mínima de 1 (um) mês, conforme a Cláusula 8.2.</p>
<p>8.2. <b>Cancelamento por qualquer das partes.</b> A CONTRATANTE ou a CONTRATADA poderá cancelar o contrato a qualquer momento, sem indicar motivo, desde que as mensalidades vencidas estejam quitadas na data do aviso. A parte que solicitar o cancelamento deverá comunicar a outra por escrito, pelo e-mail contratual, com antecedência mínima de 1 (um) mês, contada do recebimento da comunicação. Essa condição vale durante a vigência inicial e em qualquer período de renovação.</p>
<p>8.3. <b>Última mensalidade.</b> A CONTRATANTE pagará integralmente, no vencimento habitual, a mensalidade referente ao mês em que a outra parte receber o aviso, independentemente de quem solicitar o cancelamento. Essa será a última mensalidade, ainda que o aviso prévio termine no mês seguinte. A CONTRATADA manterá o suporte contratado até o fim do aviso prévio. O acesso ao sistema será mantido até essa mesma data, sujeito ao bloqueio por atraso previsto nas cláusulas 3.4 e 3.5.</p>
<p>8.4. <b>Encerramento por descumprimento.</b> Em caso de descumprimento contratual, a parte prejudicada poderá adotar as medidas previstas na legislação aplicável, inclusive pedir o encerramento do contrato quando cabível.</p>
<h3>CLÁUSULA 9 — RESPONSABILIDADE</h3>
<p>Cada parte responderá pelos danos decorrentes do descumprimento de suas obrigações, conforme a legislação aplicável.</p>
<h3>CLÁUSULA 10 — COMUNICAÇÕES, FORO E ASSINATURA</h3>
<p>10.1. As notificações contratuais, inclusive as de cancelamento e de alteração da forma de pagamento, serão enviadas aos e-mails informados na identificação das partes. Cada parte comunicará à outra qualquer alteração de seu endereço eletrônico.</p>
<p>10.2. Fica eleito o Foro da Comarca de Guaíra, Estado de São Paulo, para dirimir controvérsias decorrentes deste contrato, observadas as regras legais de competência.</p>
<p>10.3. As partes poderão assinar este contrato eletronicamente por meio que permita verificar a autoria e a integridade do documento.</p>
<p>Guaíra/SP, {{data_extenso}}.</p>
<p><br></p>
<p style="text-align:center"><b>M L DA SILVA SISTEMAS — EVOLUTTECH</b><br>Marcelo Luiz da Silva — Titular<br>CONTRATADA</p>
<p><br></p>
<p style="text-align:center"><b>{{cliente_nome}}</b><br>Assinado eletronicamente pela pessoa identificada no comprovante de assinatura<br>CONTRATANTE</p>
<p><br></p>
<h3>ANEXO I — CONDIÇÕES DA CONTRATAÇÃO</h3>
<p><b>Serviço contratado:</b> licença de uso do sistema EvolutTech e suporte técnico.</p>
<p><b>Início da vigência:</b> {{data_inicio_vigencia}}.</p>
<p><b>Valor da mensalidade:</b> {{valor_mensalidade}} ({{valor_mensalidade_extenso}}).</p>
<p><b>Data do primeiro pagamento:</b> {{data_primeiro_pagamento}}.</p>
<p><b>Vencimento das mensalidades seguintes:</b> dia {{dia_vencimento}} de cada mês.</p>
<p><b>Forma de pagamento:</b> Pix ou boleto bancário, com possibilidade de alteração mediante aviso prévio, conforme a Cláusula 3.1.</p>
<p><b>Bloqueio por atraso:</b> bloqueio integral e automático a partir do sexto dia corrido após o vencimento, conforme as cláusulas 3.4 e 3.5.</p>
<p><b>Canais de suporte:</b> WhatsApp da EvolutTech (17) 99164-2275 e canal oficial de suporte do sistema EvolutTech, disponível no próprio sistema.</p>
<p><b>Vigência, renovação e cancelamento:</b> 12 meses, com renovação automática por períodos de 12 meses e cancelamento conforme a Cláusula 8.</p>
""";

    // =====================================================================
    // Acesso
    // =====================================================================
    private sealed record Ctx(int Empresa, string Usuario, string NomeEmpresa);

    public async Task<bool> TemPermissaoAsync()
    {
        if (!userState.IsReady || string.IsNullOrWhiteSpace(userState.CurrentUser)) return false;
        try { return (await admin.GetPermissoesUsuarioAsync(userState.CurrentUser.Trim().ToUpperInvariant())).Contains(Permissao); }
        catch { return false; }
    }

    private async Task<Ctx> AutorizarAsync()
    {
        if (!userState.IsReady || userState.CurrentCompanyId <= 0 || string.IsNullOrWhiteSpace(userState.CurrentUser))
            throw new InvalidOperationException("Aguarde a identificação do usuário ou entre novamente no HELP.");
        if (!await TemPermissaoAsync())
            throw new UnauthorizedAccessException("Você não tem permissão para gerenciar contratos.");
        await GarantirTabelasAsync();
        return new Ctx(userState.CurrentCompanyId, userState.CurrentUser.Trim(), userState.CurrentCompany ?? "");
    }

    // =====================================================================
    // Modelos
    // =====================================================================
    public async Task<List<ContratoModelo>> ListarModelosAsync(bool incluirInativos = true)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        return (await conn.QueryAsync<ContratoModelo>("""
            SELECT M.Codigo, M.Titulo, M.Conteudo, CAST(CASE WHEN M.Ativo = 'S' THEN 1 ELSE 0 END AS BIT) Ativo,
                   M.DataHora, M.Usuario, M.DataHoraAlteracao, M.UsuarioAlteracao,
                   (SELECT COUNT(*) FROM dbo.Contrato C WHERE C.CodModelo = M.Codigo) QtdContratos
            FROM dbo.ContratoModelo M
            WHERE M.CodEmp = @Empresa AND (@Todos = 1 OR M.Ativo = 'S')
            ORDER BY CASE WHEN M.Ativo = 'S' THEN 0 ELSE 1 END, M.Titulo;
            """, new { ctx.Empresa, Todos = incluirInativos ? 1 : 0 })).ToList();
    }

    public async Task<int> SalvarModeloAsync(ContratoModelo modelo)
    {
        var ctx = await AutorizarAsync();
        var titulo = (modelo.Titulo ?? "").Trim();
        if (titulo.Length < 3) throw new InvalidOperationException("Informe o título do modelo.");
        if (titulo.Length > 200) titulo = titulo[..200];
        var conteudo = HtmlSeguro.Limpar(modelo.Conteudo);
        if (string.IsNullOrWhiteSpace(Texto(conteudo))) throw new InvalidOperationException("O texto do contrato está vazio.");

        await using var conn = Conexao();
        if (modelo.Codigo <= 0)
        {
            return await conn.ExecuteScalarAsync<int>("""
                INSERT INTO dbo.ContratoModelo (CodEmp, Titulo, Conteudo, Ativo, Usuario)
                OUTPUT INSERTED.Codigo
                VALUES (@Empresa, @Titulo, @Conteudo, @Ativo, @Usuario);
                """, new { ctx.Empresa, Titulo = titulo, Conteudo = conteudo, Ativo = modelo.Ativo ? "S" : "N", ctx.Usuario });
        }

        // Contratos já gerados não mudam: eles guardam uma cópia do texto do momento em que foram gerados
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.ContratoModelo
               SET Titulo = @Titulo, Conteudo = @Conteudo, Ativo = @Ativo,
                   DataHoraAlteracao = GETDATE(), UsuarioAlteracao = @Usuario
             WHERE Codigo = @Codigo AND CodEmp = @Empresa;
            """, new { modelo.Codigo, ctx.Empresa, Titulo = titulo, Conteudo = conteudo, Ativo = modelo.Ativo ? "S" : "N", ctx.Usuario });
        if (n == 0) throw new InvalidOperationException("Modelo não encontrado.");
        return modelo.Codigo;
    }

    // =====================================================================
    // Geração
    // =====================================================================
    public async Task<List<ContratoClienteBusca>> BuscarClientesAsync(string termo)
    {
        var ctx = await AutorizarAsync();
        termo = (termo ?? "").Trim();
        if (termo.Length < 2) return new();
        var digitos = ContratoTexto.SoNumeros(termo);
        var numero = digitos.Length is > 0 and <= 9 && int.TryParse(digitos, out var num) ? num : 0;
        await using var conn = Conexao();
        return (await conn.QueryAsync<ContratoClienteBusca>("""
            SELECT TOP 20 C.Codigo, C.Nome, C.Apelido,
                   COALESCE(NULLIF(LTRIM(RTRIM(C.Cnpj)), ''), NULLIF(LTRIM(RTRIM(C.Cpf)), '')) Documento,
                   ISNULL(C.ValorMensalidade, 0) ValorMensalidade, C.Celular, C.Telefone, C.DiaVencimentoPadrao
            FROM Cliente C
            WHERE C.CodEmp = @Empresa AND ISNULL(C.Inativo, 'N') <> 'S'
              AND (C.Nome LIKE @Like OR C.Apelido LIKE @Like
                   OR (@Dig <> '' AND (REPLACE(REPLACE(REPLACE(ISNULL(C.Cnpj,''),'.',''),'/',''),'-','') LIKE @DigLike
                                    OR REPLACE(REPLACE(REPLACE(ISNULL(C.Cpf,''),'.',''),'/',''),'-','') LIKE @DigLike))
                   OR (@Num > 0 AND C.Codigo = @Num))
            ORDER BY C.Nome;
            """, new
            {
                ctx.Empresa, Like = $"%{termo}%", Dig = digitos, DigLike = $"%{digitos}%",
                Num = numero
            })).ToList();
    }

    public async Task<List<ContratoInstancia>> ListarInstanciasAsync()
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        return (await conn.QueryAsync<ContratoInstancia>("""
            SELECT Codigo, Nome FROM WhatsAppInstancia
            WHERE CodEmp = @Empresa AND Status = 'conectado' ORDER BY Nome;
            """, new { ctx.Empresa })).ToList();
    }

    /// <summary>Texto do modelo com os dados do cliente (para a prévia e para gerar).</summary>
    public async Task<(string Titulo, string Html, decimal Mensalidade)> MontarAsync(int codModelo, int codCliente,
        DateTime? inicioVigencia = null, DateTime? primeiroPagamento = null)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        return await MontarInternoAsync(conn, ctx, codModelo, codCliente, inicioVigencia, primeiroPagamento);
    }

    /// <summary>Próximo dia de vencimento depois do início (ex.: início 10/12, vencimento dia 5 → 05/01).</summary>
    public static DateTime SugerirPrimeiroPagamento(DateTime inicio, int? diaVencimento)
    {
        if (diaVencimento is not (>= 1 and <= 31)) return inicio.Date.AddMonths(1);
        DateTime NoMes(DateTime mes) => new(mes.Year, mes.Month, Math.Min(diaVencimento.Value, DateTime.DaysInMonth(mes.Year, mes.Month)));
        var data = NoMes(inicio.Date);
        return data > inicio.Date ? data : NoMes(inicio.Date.AddMonths(1));
    }

    private async Task<(string Titulo, string Html, decimal Mensalidade)> MontarInternoAsync(SqlConnection conn, Ctx ctx, int codModelo, int codCliente,
        DateTime? inicioVigencia, DateTime? primeiroPagamento)
    {
        var modelo = await conn.QuerySingleOrDefaultAsync<(string Titulo, string Conteudo)>("""
            SELECT Titulo, Conteudo FROM dbo.ContratoModelo WHERE Codigo = @Codigo AND CodEmp = @Empresa AND Ativo = 'S';
            """, new { Codigo = codModelo, ctx.Empresa });
        if (string.IsNullOrWhiteSpace(modelo.Conteudo)) throw new InvalidOperationException("Escolha um modelo de contrato ativo.");

        var c = await conn.QuerySingleOrDefaultAsync<ClienteDados>("""
            SELECT Codigo, Nome, Apelido, Cnpj, Cpf, Endereco, NumeroEndereco, ComplementoEndereco, Bairro,
                   COALESCE(NULLIF(NomeCidade, ''), Cidade) Cidade, UF, CEP, Email, Celular, Telefone,
                   ISNULL(ValorMensalidade, 0) ValorMensalidade, DiaVencimentoPadrao
            FROM Cliente WHERE Codigo = @Codigo AND CodEmp = @Empresa;
            """, new { Codigo = codCliente, ctx.Empresa })
            ?? throw new InvalidOperationException("Cliente não encontrado.");

        var hoje = DateTime.Now;
        var inicio = (inicioVigencia ?? hoje).Date;
        var primeiro = (primeiroPagamento ?? SugerirPrimeiroPagamento(inicio, c.DiaVencimentoPadrao)).Date;
        var endereco = string.Join(", ", new[]
        {
            Juntar(c.Endereco, c.NumeroEndereco), c.ComplementoEndereco, c.Bairro
        }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));

        var valores = new Dictionary<string, string>
        {
            ["cliente_nome"] = c.Nome ?? "",
            ["cliente_fantasia"] = string.IsNullOrWhiteSpace(c.Apelido) ? c.Nome ?? "" : c.Apelido!,
            ["cliente_documento"] = ContratoTexto.FormatarDocumento(DocumentoCadastro(c)),
            ["cliente_endereco"] = endereco,
            ["cliente_cidade"] = c.Cidade ?? "",
            ["cliente_uf"] = c.UF ?? "",
            ["cliente_cep"] = c.CEP ?? "",
            ["cliente_email"] = c.Email ?? "",
            ["cliente_telefone"] = (string.IsNullOrWhiteSpace(c.Celular) ? c.Telefone : c.Celular) ?? "",
            ["valor_mensalidade"] = c.ValorMensalidade.ToString("C", Br),
            ["valor_mensalidade_extenso"] = ContratoTexto.ValorPorExtenso(c.ValorMensalidade),
            ["dia_vencimento"] = c.DiaVencimentoPadrao is > 0 ? c.DiaVencimentoPadrao.Value.ToString() : "",
            ["data_inicio_vigencia"] = inicio.ToString("dd/MM/yyyy"),
            ["data_primeiro_pagamento"] = primeiro.ToString("dd/MM/yyyy"),
            ["data_hoje"] = hoje.ToString("dd/MM/yyyy"),
            ["data_extenso"] = hoje.ToString("d 'de' MMMM 'de' yyyy", Br),
            ["empresa_nome"] = string.IsNullOrWhiteSpace(ctx.NomeEmpresa) ? "EvolutTech" : ctx.NomeEmpresa
        };

        var html = modelo.Conteudo;
        foreach (var (chave, valor) in valores)
            html = html.Replace("{{" + chave + "}}", WebUtility.HtmlEncode(valor.Trim()), StringComparison.OrdinalIgnoreCase);
        return (modelo.Titulo, HtmlSeguro.Limpar(html), c.ValorMensalidade);
    }

    private sealed class ClienteDados
    {
        public int Codigo { get; set; }
        public string? Nome { get; set; }
        public string? Apelido { get; set; }
        public string? Cnpj { get; set; }
        public string? Cpf { get; set; }
        public string? Endereco { get; set; }
        public string? NumeroEndereco { get; set; }
        public string? ComplementoEndereco { get; set; }
        public string? Bairro { get; set; }
        public string? Cidade { get; set; }
        public string? UF { get; set; }
        public string? CEP { get; set; }
        public string? Email { get; set; }
        public string? Celular { get; set; }
        public string? Telefone { get; set; }
        public decimal ValorMensalidade { get; set; }
        public int? DiaVencimentoPadrao { get; set; }
    }

    private static string DocumentoCadastro(ClienteDados c)
    {
        var cnpj = ContratoTexto.SoNumeros(c.Cnpj);
        return cnpj.Length is 11 or 14 ? cnpj : ContratoTexto.SoNumeros(c.Cpf);
    }

    private static string Juntar(string? a, string? b) =>
        string.IsNullOrWhiteSpace(b) ? (a ?? "").Trim() : $"{(a ?? "").Trim()}, {b.Trim()}";

    /// <summary>Gera o contrato (texto congelado + hash) e, se pedido, manda o link pelo WhatsApp.</summary>
    public async Task<ContratoCriado> CriarAsync(int codModelo, int codCliente, string telefone, int instancia, bool enviarWhatsApp,
        DateTime? inicioVigencia = null, DateTime? primeiroPagamento = null)
    {
        var ctx = await AutorizarAsync();
        var fone = ContratoTexto.SoNumeros(telefone);
        if (fone.Length < 10) throw new InvalidOperationException("Informe o WhatsApp do cliente (com DDD). É para lá que vai o código de assinatura.");
        if (string.IsNullOrEmpty(BoletoInterService.PreverNumeroWhatsApp(fone)))
            throw new InvalidOperationException("O número de WhatsApp informado não é válido.");
        if (instancia <= 0) throw new InvalidOperationException("Escolha o WhatsApp (Suporte ou Comercial) que vai enviar o link e o código.");

        await using var conn = Conexao();
        if (inicioVigencia is { } ini && primeiroPagamento is { } pri && pri.Date < ini.Date)
            throw new InvalidOperationException("O primeiro pagamento não pode ser antes do início da vigência.");
        var (titulo, html, mensalidade) = await MontarInternoAsync(conn, ctx, codModelo, codCliente, inicioVigencia, primeiroPagamento);
        var docCadastro = await conn.ExecuteScalarAsync<string?>("""
            SELECT COALESCE(NULLIF(LTRIM(RTRIM(Cnpj)), ''), NULLIF(LTRIM(RTRIM(Cpf)), '')) FROM Cliente WHERE Codigo = @Codigo AND CodEmp = @Empresa;
            """, new { Codigo = codCliente, ctx.Empresa });

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var codigo = await conn.ExecuteScalarAsync<int>("""
            INSERT INTO dbo.Contrato
                (CodEmp, CodModelo, CodCliente, Titulo, Conteudo, HashDocumento, Token, Status, ValorMensalidade,
                 Telefone, CodInstancia, UsuarioCriacao, ExpiraEm, DocumentoCadastro)
            OUTPUT INSERTED.Codigo
            VALUES (@Empresa, @Modelo, @Cliente, @Titulo, @Conteudo, @Hash, @Token, 'PENDENTE', @Mensalidade,
                    @Telefone, @Instancia, @Usuario, DATEADD(DAY, @Dias, GETDATE()), @DocCadastro);
            """, new
            {
                ctx.Empresa, Modelo = codModelo, Cliente = codCliente, Titulo = titulo, Conteudo = html, Hash = Sha256(html),
                Token = token, Mensalidade = mensalidade, Telefone = fone, Instancia = instancia, ctx.Usuario, Dias = DiasValidade,
                DocCadastro = ContratoTexto.SoNumeros(docCadastro)
            });
        await EventoAsync(conn, codigo, "CRIADO", $"Gerado por {ctx.Usuario}. Mensalidade {mensalidade.ToString("C", Br)}.", null, null);

        string? aviso = null;
        var enviado = false;
        if (enviarWhatsApp)
        {
            try { await EnviarLinkAsync(conn, ctx, codigo); enviado = true; }
            catch (Exception ex) { aviso = ex.Message; }
        }
        return new ContratoCriado(codigo, Link(token), enviado, aviso);
    }

    public async Task ReenviarAsync(int codigo)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        await EnviarLinkAsync(conn, ctx, codigo);
    }

    private async Task EnviarLinkAsync(SqlConnection conn, Ctx ctx, int codigo)
    {
        var c = await conn.QuerySingleOrDefaultAsync<ContratoDetalhe>("""
            SELECT C.Codigo, C.Titulo, C.Token, C.Telefone, C.CodInstancia, C.Status, C.ExpiraEm, CL.Nome NomeCliente
            FROM dbo.Contrato C LEFT JOIN Cliente CL ON CL.Codigo = C.CodCliente AND CL.CodEmp = C.CodEmp
            WHERE C.Codigo = @Codigo AND C.CodEmp = @Empresa;
            """, new { Codigo = codigo, ctx.Empresa }) ?? throw new InvalidOperationException("Contrato não encontrado.");
        if (c.Status != "PENDENTE") throw new InvalidOperationException("Só dá para enviar contrato pendente.");
        if (c.ExpiraEm < DateTime.Now) throw new InvalidOperationException("Este link venceu. Gere um contrato novo.");

        var nome = PrimeiroNome(c.NomeCliente);
        var texto = $"Olá{(nome.Length > 0 ? ", " + nome : "")}! 👋\n\n" +
                    $"Segue o contrato *{c.Titulo}* da EvolutTech para assinatura digital:\n{Link(c.Token)}\n\n" +
                    "É rápido: abra o link, confira o contrato e confirme com o código que vamos enviar aqui no WhatsApp.";
        await whatsApp.EnviarTextoSistemaAsync(ctx.Empresa, c.CodInstancia, c.Telefone, texto);
        await conn.ExecuteAsync("UPDATE dbo.Contrato SET DataEnvio = GETDATE() WHERE Codigo = @Codigo;", new { Codigo = codigo });
        await EventoAsync(conn, codigo, "ENVIADO", $"Link enviado pelo WhatsApp para {ContratoTexto.MascararTelefone(c.Telefone)} por {ctx.Usuario}.", null, null);
    }

    public async Task CancelarAsync(int codigo, string motivo)
    {
        var ctx = await AutorizarAsync();
        motivo = (motivo ?? "").Trim();
        if (motivo.Length > 300) motivo = motivo[..300];
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.Contrato SET Status = 'CANCELADO', DataCancelamento = GETDATE(), UsuarioCancelamento = @Usuario,
                   MotivoCancelamento = @Motivo, CodigoHash = NULL
             WHERE Codigo = @Codigo AND CodEmp = @Empresa AND Status = 'PENDENTE';
            """, new { Codigo = codigo, ctx.Empresa, ctx.Usuario, Motivo = motivo });
        if (n == 0) throw new InvalidOperationException("Só dá para cancelar contrato pendente.");
        await EventoAsync(conn, codigo, "CANCELADO", $"Cancelado por {ctx.Usuario}{(motivo.Length > 0 ? ": " + motivo : "")}", null, null);
    }

    // =====================================================================
    // Lista / detalhe (administração)
    // =====================================================================
    public async Task<List<ContratoResumo>> ListarAsync(string? busca)
    {
        var ctx = await AutorizarAsync();
        busca = (busca ?? "").Trim();
        await using var conn = Conexao();
        return (await conn.QueryAsync<ContratoResumo>("""
            SELECT TOP 500 C.Codigo, C.CodCliente, ISNULL(CL.Nome, '') NomeCliente, C.Titulo, C.Status, C.ValorMensalidade,
                   C.Telefone, C.Token, C.DataCriacao, C.UsuarioCriacao, C.DataEnvio, C.DataVisualizacao, C.DataAssinatura,
                   C.ExpiraEm, C.AssinanteNome, C.AssinanteDocumento, C.DocumentoCadastro
            FROM dbo.Contrato C
            LEFT JOIN Cliente CL ON CL.Codigo = C.CodCliente AND CL.CodEmp = C.CodEmp
            WHERE C.CodEmp = @Empresa
              AND (@Busca = '' OR CL.Nome LIKE @Like OR CL.Apelido LIKE @Like OR C.Titulo LIKE @Like
                   OR C.AssinanteNome LIKE @Like OR CAST(C.Codigo AS VARCHAR(12)) = @Busca)
            ORDER BY C.Codigo DESC;
            """, new { ctx.Empresa, Busca = busca, Like = $"%{busca}%" })).ToList();
    }

    public async Task<ContratoDetalhe?> ObterAsync(int codigo)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var c = await conn.QuerySingleOrDefaultAsync<ContratoDetalhe>(SqlDetalhe + " WHERE C.Codigo = @Codigo AND C.CodEmp = @Empresa;",
            new { Codigo = codigo, ctx.Empresa });
        if (c != null) c.Eventos = await EventosAsync(conn, c.Codigo);
        return c;
    }

    private const string SqlDetalhe = """
        SELECT C.Codigo, C.CodEmp, C.CodCliente, ISNULL(CL.Nome, '') NomeCliente, C.Titulo, C.Conteudo, C.HashDocumento,
               C.Status, C.ValorMensalidade, C.Telefone, C.CodInstancia, C.Token, C.DataCriacao, C.UsuarioCriacao,
               C.DataEnvio, C.DataVisualizacao, C.ExpiraEm, C.DataAssinatura, C.AssinanteNome, C.AssinanteDocumento,
               C.AssinanteIp, C.AssinanteNavegador, C.DocumentoCadastro, C.DataCancelamento, C.UsuarioCancelamento,
               C.MotivoCancelamento
        FROM dbo.Contrato C
        LEFT JOIN Cliente CL ON CL.Codigo = C.CodCliente AND CL.CodEmp = C.CodEmp
        """;

    private static async Task<List<ContratoEvento>> EventosAsync(SqlConnection conn, int codigo) =>
        (await conn.QueryAsync<ContratoEvento>("""
            SELECT DataHora, Tipo, Detalhe, Ip, Navegador FROM dbo.ContratoEvento WHERE CodContrato = @Codigo ORDER BY Codigo;
            """, new { Codigo = codigo })).ToList();

    // =====================================================================
    // Página pública (sem login: o token de 48 caracteres é a chave)
    // =====================================================================
    public async Task<ContratoDetalhe?> ObterPublicoAsync(string token)
    {
        if (!TokenValido(token)) return null;
        await GarantirTabelasAsync();
        await using var conn = Conexao();
        var c = await conn.QuerySingleOrDefaultAsync<ContratoDetalhe>(SqlDetalhe + " WHERE C.Token = @Token;", new { Token = token });
        if (c == null) return null;
        if (c.Status == "ASSINADO") c.Eventos = await EventosAsync(conn, c.Codigo);
        return c;
    }

    public async Task RegistrarVisualizacaoAsync(string token, string? ip, string? navegador)
    {
        if (!TokenValido(token)) return;
        await GarantirTabelasAsync();
        await using var conn = Conexao();
        var cod = await conn.ExecuteScalarAsync<int?>("SELECT Codigo FROM dbo.Contrato WHERE Token = @Token AND Status = 'PENDENTE';", new { Token = token });
        if (cod is not > 0) return;
        // Uma linha de "aberto" por IP a cada 30 min (o cliente pode recarregar a página várias vezes)
        var recente = await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.ContratoEvento
            WHERE CodContrato = @Codigo AND Tipo = 'VISUALIZADO' AND ISNULL(Ip, '') = @Ip AND DataHora > DATEADD(MINUTE, -30, GETDATE());
            """, new { Codigo = cod, Ip = ip ?? "" });
        if (recente > 0) return;
        await conn.ExecuteAsync("UPDATE dbo.Contrato SET DataVisualizacao = ISNULL(DataVisualizacao, GETDATE()) WHERE Codigo = @Codigo;", new { Codigo = cod });
        await EventoAsync(conn, cod.Value, "VISUALIZADO", "Contrato aberto pelo link.", ip, navegador);
    }

    public async Task<ContratoResultado> EnviarCodigoAsync(string token, string? ip, string? navegador)
    {
        if (!TokenValido(token)) return new(false, "Link inválido.");
        await GarantirTabelasAsync();
        await using var conn = Conexao();
        var c = await conn.QuerySingleOrDefaultAsync<CodigoEstado>("""
            SELECT Codigo, CodEmp, Status, ExpiraEm, Telefone, CodInstancia, Titulo, CodigosEnviados, DataUltimoCodigo
            FROM dbo.Contrato WHERE Token = @Token;
            """, new { Token = token });
        if (c == null) return new(false, "Link inválido.");
        if (c.Status != "PENDENTE") return new(false, c.Status == "ASSINADO" ? "Este contrato já foi assinado." : "Este contrato foi cancelado.");
        if (c.ExpiraEm < DateTime.Now) return new(false, "Este link venceu. Peça um novo à EvolutTech.");
        if (c.CodigosEnviados >= MaxCodigosEnviados) return new(false, "Limite de códigos atingido. Fale com a EvolutTech para receber um novo link.");
        if (c.DataUltimoCodigo is { } ultimo && (DateTime.Now - ultimo).TotalSeconds < 60)
            return new(false, $"Aguarde {60 - (int)(DateTime.Now - ultimo).TotalSeconds}s para pedir outro código.");

        var codigoOtp = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        await conn.ExecuteAsync("""
            UPDATE dbo.Contrato SET CodigoHash = @Hash, CodigoExpira = DATEADD(MINUTE, @Min, GETDATE()), CodigoTentativas = 0,
                   CodigosEnviados = CodigosEnviados + 1, DataUltimoCodigo = GETDATE()
             WHERE Codigo = @Codigo AND Status = 'PENDENTE';
            """, new { Hash = HashCodigo(token, codigoOtp), Min = MinutosCodigo, c.Codigo });

        try
        {
            await whatsApp.EnviarTextoSistemaAsync(c.CodEmp, c.CodInstancia, c.Telefone,
                $"Seu código para assinar o contrato *{c.Titulo}* é: *{codigoOtp}*\n\nEle vale por {MinutosCodigo} minutos. Não passe este código para ninguém.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[CONTRATO] Falha ao enviar código do contrato {Codigo}", c.Codigo);
            await conn.ExecuteAsync("UPDATE dbo.Contrato SET CodigoHash = NULL, DataUltimoCodigo = NULL, CodigosEnviados = CodigosEnviados - 1 WHERE Codigo = @Codigo;",
                new { c.Codigo });
            await EventoAsync(conn, c.Codigo, "CODIGO_FALHOU", Cortar(ex.Message, 400), ip, navegador);
            return new(false, "Não conseguimos enviar o código agora. Tente novamente em alguns minutos.");
        }

        await EventoAsync(conn, c.Codigo, "CODIGO_ENVIADO", $"Código enviado pelo WhatsApp para {ContratoTexto.MascararTelefone(c.Telefone)}.", ip, navegador);
        return new(true, $"Enviamos um código de 6 dígitos para o WhatsApp {ContratoTexto.MascararTelefone(c.Telefone)}.");
    }

    private sealed class CodigoEstado
    {
        public int Codigo { get; set; }
        public int CodEmp { get; set; }
        public string Status { get; set; } = "";
        public DateTime ExpiraEm { get; set; }
        public string Telefone { get; set; } = "";
        public int CodInstancia { get; set; }
        public string Titulo { get; set; } = "";
        public int CodigosEnviados { get; set; }
        public DateTime? DataUltimoCodigo { get; set; }
        public string? CodigoHash { get; set; }
        public DateTime? CodigoExpira { get; set; }
        public int CodigoTentativas { get; set; }
        public string Conteudo { get; set; } = "";
        public string HashDocumento { get; set; } = "";
    }

    public async Task<ContratoResultado> AssinarAsync(string token, string? nome, string? documento, string? codigoOtp, bool aceite,
        string? ip, string? navegador)
    {
        if (!TokenValido(token)) return new(false, "Link inválido.");
        nome = string.Join(' ', (nome ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var doc = ContratoTexto.SoNumeros(documento);
        codigoOtp = ContratoTexto.SoNumeros(codigoOtp);

        if (nome.Length < 5 || !nome.Contains(' ')) return new(false, "Digite seu nome completo.");
        if (nome.Length > 150) nome = nome[..150];
        if (!ContratoTexto.DocumentoValido(doc)) return new(false, "CPF ou CNPJ inválido. Confira os números.");
        if (!aceite) return new(false, "Marque que leu e concorda com o contrato.");
        if (codigoOtp.Length != 6) return new(false, "Digite o código de 6 dígitos que chegou no WhatsApp.");

        await GarantirTabelasAsync();
        await using var conn = Conexao();
        var c = await conn.QuerySingleOrDefaultAsync<CodigoEstado>("""
            SELECT Codigo, CodEmp, Status, ExpiraEm, Telefone, CodInstancia, Titulo, CodigoHash, CodigoExpira, CodigoTentativas,
                   Conteudo, HashDocumento
            FROM dbo.Contrato WHERE Token = @Token;
            """, new { Token = token });
        if (c == null) return new(false, "Link inválido.");
        if (c.Status != "PENDENTE") return new(false, c.Status == "ASSINADO" ? "Este contrato já foi assinado." : "Este contrato foi cancelado.");
        if (c.ExpiraEm < DateTime.Now) return new(false, "Este link venceu. Peça um novo à EvolutTech.");
        if (string.IsNullOrEmpty(c.CodigoHash) || c.CodigoExpira is null || c.CodigoExpira < DateTime.Now)
            return new(false, "O código venceu ou ainda não foi pedido. Clique em \"Receber código\".");
        if (c.CodigoTentativas >= MaxTentativasCodigo)
            return new(false, "Muitas tentativas. Peça um novo código.");

        var ok = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(c.CodigoHash), Encoding.ASCII.GetBytes(HashCodigo(token, codigoOtp)));
        if (!ok)
        {
            await conn.ExecuteAsync("""
                UPDATE dbo.Contrato SET CodigoTentativas = CodigoTentativas + 1,
                       CodigoHash = CASE WHEN CodigoTentativas + 1 >= @Max THEN NULL ELSE CodigoHash END
                 WHERE Codigo = @Codigo;
                """, new { c.Codigo, Max = MaxTentativasCodigo });
            await EventoAsync(conn, c.Codigo, "CODIGO_INCORRETO", "Código digitado não confere.", ip, navegador);
            var restam = MaxTentativasCodigo - c.CodigoTentativas - 1;
            return new(false, restam > 0 ? $"Código incorreto. Você tem mais {restam} tentativa(s)." : "Código incorreto. Peça um novo código.");
        }

        // O texto não pode ter mudado desde que foi gerado (é ele que está sendo assinado)
        if (!string.Equals(Sha256(c.Conteudo), c.HashDocumento, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogError("[CONTRATO] Hash não confere no contrato {Codigo}", c.Codigo);
            return new(false, "Não foi possível assinar: o documento não confere. Fale com a EvolutTech.");
        }

        navegador = Cortar(navegador, 400);
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.Contrato
               SET Status = 'ASSINADO', DataAssinatura = GETDATE(), AssinanteNome = @Nome, AssinanteDocumento = @Doc,
                   AssinanteIp = @Ip, AssinanteNavegador = @Nav, CodigoHash = NULL
             WHERE Codigo = @Codigo AND Status = 'PENDENTE';
            """, new { c.Codigo, Nome = nome, Doc = doc, Ip = Cortar(ip, 60), Nav = navegador });
        if (n == 0) return new(false, "Este contrato não está mais pendente.");

        await EventoAsync(conn, c.Codigo, "ASSINADO",
            $"Assinado por {nome} ({ContratoTexto.FormatarDocumento(doc)}), código confirmado no WhatsApp {ContratoTexto.MascararTelefone(c.Telefone)}. " +
            $"Hash SHA-256 do documento: {c.HashDocumento}", ip, navegador);

        try
        {
            await whatsApp.EnviarTextoSistemaAsync(c.CodEmp, c.CodInstancia, c.Telefone,
                $"✅ Contrato *{c.Titulo}* assinado em {DateTime.Now:dd/MM/yyyy 'às' HH:mm}.\n\nO contrato e o comprovante da assinatura ficam neste link:\n{Link(token)}");
        }
        catch (Exception ex) { logger.LogWarning(ex, "[CONTRATO] Assinado, mas a confirmação não foi enviada ({Codigo})", c.Codigo); }

        return new(true, "Contrato assinado com sucesso.");
    }

    // =====================================================================
    // Auxiliares
    // =====================================================================
    private static bool TokenValido(string? token) =>
        !string.IsNullOrEmpty(token) && token.Length == 48 && token.All(Uri.IsHexDigit);

    public static string Sha256(string texto) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(texto ?? ""))).ToLowerInvariant();

    private static string HashCodigo(string token, string codigo) => Sha256(token + ":" + codigo);

    private static string Texto(string html) =>
        System.Text.RegularExpressions.Regex.Replace(html ?? "", "<[^>]+>", " ").Trim();

    private static string PrimeiroNome(string? nome)
    {
        var p = (nome ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length == 0) return "";
        var n = p[0].ToLowerInvariant();
        return char.ToUpper(n[0]) + n[1..];
    }

    private static string? Cortar(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];

    private static Task EventoAsync(SqlConnection conn, int codigo, string tipo, string? detalhe, string? ip, string? navegador) =>
        conn.ExecuteAsync("""
            INSERT INTO dbo.ContratoEvento (CodContrato, Tipo, Detalhe, Ip, Navegador) VALUES (@Codigo, @Tipo, @Detalhe, @Ip, @Nav);
            """, new { Codigo = codigo, Tipo = tipo, Detalhe = Cortar(detalhe, 500), Ip = Cortar(ip, 60), Nav = Cortar(navegador, 400) });

    private async Task GarantirTabelasAsync()
    {
        if (_tabelasOk) return;
        await using var conn = Conexao();
        await conn.ExecuteAsync("""
            IF OBJECT_ID('dbo.ContratoModelo', 'U') IS NULL
            CREATE TABLE dbo.ContratoModelo
            (
                Codigo            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ContratoModelo PRIMARY KEY,
                CodEmp            INT            NOT NULL,
                Titulo            NVARCHAR(200)  NOT NULL,
                Conteudo          NVARCHAR(MAX)  NOT NULL,
                Ativo             CHAR(1)        NOT NULL CONSTRAINT DF_ContratoModelo_Ativo DEFAULT ('S'),
                DataHora          DATETIME       NOT NULL CONSTRAINT DF_ContratoModelo_Data DEFAULT (GETDATE()),
                Usuario           NVARCHAR(100)  NOT NULL,
                DataHoraAlteracao DATETIME       NULL,
                UsuarioAlteracao  NVARCHAR(100)  NULL
            );

            IF OBJECT_ID('dbo.Contrato', 'U') IS NULL
            CREATE TABLE dbo.Contrato
            (
                Codigo              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Contrato PRIMARY KEY,
                CodEmp              INT            NOT NULL,
                CodModelo           INT            NOT NULL,
                CodCliente          INT            NOT NULL,
                Titulo              NVARCHAR(200)  NOT NULL,
                Conteudo            NVARCHAR(MAX)  NOT NULL,          -- texto congelado no momento em que foi gerado
                HashDocumento       CHAR(64)       NOT NULL,          -- SHA-256 do Conteudo
                Token               CHAR(48)       NOT NULL,
                Status              VARCHAR(12)    NOT NULL,          -- PENDENTE, ASSINADO, CANCELADO
                ValorMensalidade    MONEY          NOT NULL CONSTRAINT DF_Contrato_Valor DEFAULT (0),
                Telefone            VARCHAR(20)    NOT NULL,          -- WhatsApp que recebe o link e o código
                CodInstancia        INT            NOT NULL,          -- WhatsApp (Suporte/Comercial) que envia
                DataCriacao         DATETIME       NOT NULL CONSTRAINT DF_Contrato_Criacao DEFAULT (GETDATE()),
                UsuarioCriacao      NVARCHAR(100)  NOT NULL,
                DataEnvio           DATETIME       NULL,
                DataVisualizacao    DATETIME       NULL,
                ExpiraEm            DATETIME       NOT NULL,
                CodigoHash          CHAR(64)       NULL,
                CodigoExpira        DATETIME       NULL,
                CodigoTentativas    INT            NOT NULL CONSTRAINT DF_Contrato_Tent DEFAULT (0),
                CodigosEnviados     INT            NOT NULL CONSTRAINT DF_Contrato_Env DEFAULT (0),
                DataUltimoCodigo    DATETIME       NULL,
                DataAssinatura      DATETIME       NULL,
                AssinanteNome       NVARCHAR(150)  NULL,
                AssinanteDocumento  VARCHAR(14)    NULL,
                AssinanteIp         VARCHAR(60)    NULL,
                AssinanteNavegador  NVARCHAR(400)  NULL,
                DocumentoCadastro   VARCHAR(14)    NULL,
                DataCancelamento    DATETIME       NULL,
                UsuarioCancelamento NVARCHAR(100)  NULL,
                MotivoCancelamento  NVARCHAR(300)  NULL
            );
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_Contrato_Token')
                CREATE UNIQUE INDEX UX_Contrato_Token ON dbo.Contrato (Token);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Contrato_Emp_Status')
                CREATE INDEX IX_Contrato_Emp_Status ON dbo.Contrato (CodEmp, Status) INCLUDE (CodCliente, DataCriacao);

            IF OBJECT_ID('dbo.ContratoEvento', 'U') IS NULL
            CREATE TABLE dbo.ContratoEvento
            (
                Codigo      INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ContratoEvento PRIMARY KEY,
                CodContrato INT            NOT NULL,
                DataHora    DATETIME       NOT NULL CONSTRAINT DF_ContratoEvento_Data DEFAULT (GETDATE()),
                Tipo        VARCHAR(30)    NOT NULL,
                Detalhe     NVARCHAR(500)  NULL,
                Ip          VARCHAR(60)    NULL,
                Navegador   NVARCHAR(400)  NULL
            );
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ContratoEvento_Contrato')
                CREATE INDEX IX_ContratoEvento_Contrato ON dbo.ContratoEvento (CodContrato);
            """);
        _tabelasOk = true;
    }
}
